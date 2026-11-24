#pragma once

#include "archive_job_store.h"
#include "archive_tick_writer.h"

#include "tqsdk/archive/archive_config.h"
#include "tqsdk/archive/archive_db.h"
#include "tqsdk/archive/archive_jobs.h"
#include "tqsdk/archive/period.h"
#include "tqsdk/archive/symbol_universe.h"

#include <boost/asio/redirect_error.hpp>
#include <boost/asio/steady_timer.hpp>
#include <boost/asio/use_awaitable.hpp>
#include <fstream>

namespace tqsdk::archive::detail {

namespace asio = boost::asio;

/// 一次性 job 执行器。JobStore 负责队列/状态，本类只负责串行执行。
class JobRunner {
public:
    JobRunner(asio::io_context&         io,
              ArchiveDb&                db,
              const ArchiveConfig&      cfg,
              std::shared_ptr<JobStore> jobs,
              ArchiveTickWriter*        tick_writer = nullptr)
        : io_(io),
          db_(db),
          cfg_(cfg),
          jobs_(std::move(jobs)),
          tick_writer_(tick_writer),
          timer_(std::make_shared<asio::steady_timer>(io)) {}

    asio::awaitable<void> run(std::atomic<bool>& stopping) {
        while (!stopping.load()) {
            auto job = jobs_->take_queued();
            if (!job) {
                timer_->expires_after(std::chrono::milliseconds(100));
                boost::system::error_code ec;
                co_await timer_->async_wait(asio::redirect_error(asio::use_awaitable, ec));
                continue;
            }
            const auto started = std::chrono::steady_clock::now();
            SPDLOG_INFO("[archive] job {} {} start {}", job->id, job->kind, describe_job(*job));
            try {
                auto       result    = co_await execute(*job);
                const bool result_ok = !result.is_object() || result.value("ok", true);
                const auto state =
                    job->cancel.load() ? "cancelled" : (result_ok ? "succeeded" : "failed");
                std::string error;
                if (!result_ok && !job->cancel.load()) {
                    if (result.contains("error") && result["error"].is_string()) {
                        error = result["error"].get<std::string>();
                    } else {
                        error =
                            fmt::format("job result not ok (failed={})", result.value("failed", 0));
                    }
                }
                const auto summary = result_summary(result);
                jobs_->finish(job->id, state, std::move(result), std::move(error));
                SPDLOG_INFO("[archive] job {} {} {} elapsed_ms={} {}",
                            job->id,
                            job->kind,
                            state,
                            std::chrono::duration_cast<std::chrono::milliseconds>(
                                std::chrono::steady_clock::now() - started)
                                .count(),
                            summary);
            } catch (const std::exception& e) {
                jobs_->finish(job->id, "failed", nlohmann::json::object(), e.what());
                SPDLOG_ERROR("[archive] job {} {} failed elapsed_ms={}: {}",
                             job->id,
                             job->kind,
                             std::chrono::duration_cast<std::chrono::milliseconds>(
                                 std::chrono::steady_clock::now() - started)
                                 .count(),
                             e.what());
            }
        }
    }

    void stop() {
        timer_->cancel();
        if (jobs_) {
            jobs_->cancel_running();
        }
    }

    nlohmann::json status() const { return nlohmann::json{{"kind", "job_runner"}}; }

private:
public:
    static std::string describe_job(const DaemonJob& job) {
        std::size_t symbols = 0;
        if (auto it = job.params.find("symbols"); it != job.params.end() && it->is_array()) {
            symbols = it->size();
        } else if (auto it = job.params.find("symbol"); it != job.params.end()) {
            if (it->is_string()) {
                symbols = 1;
            } else if (it->is_array()) {
                symbols = it->size();
            }
        }
        return fmt::format("priority={} all={} symbols={} workers={} refresh={} max_pages={}",
                           job.priority,
                           job.params.value("all", false),
                           symbols,
                           job.params.value("workers", 0),
                           job.params.value("refresh", false),
                           job.params.value("max_pages", 0));
    }

    static std::string result_summary(const nlohmann::json& result) {
        if (!result.is_object()) {
            return {};
        }
        const auto processed = result.value("processed", result.value("batches", 0));
        return fmt::format("processed={}/{} jobs={} failed={} changed={}",
                           processed,
                           result.value("batches", 0),
                           result.value("jobs", 0),
                           result.value("failed", 0),
                           result.value("changed", 0));
    }

    static std::vector<std::string> load_symbols(const ArchiveConfig&  cfg,
                                                 bool                  all,
                                                 bool                  priority,
                                                 int                   max_symbols,
                                                 const nlohmann::json& params) {
        std::vector<std::string> symbols       = cfg.universe.symbols;
        const auto*              symbol_params = params.contains("symbols")  ? &params["symbols"]
                                                 : params.contains("symbol") ? &params["symbol"]
                                                                             : nullptr;
        if (symbol_params != nullptr) {
            std::vector<std::string> requested;
            if (symbol_params->is_string()) {
                requested.push_back(symbol_params->get<std::string>());
            } else if (symbol_params->is_array()) {
                for (const auto& item : *symbol_params) {
                    if (item.is_string()) {
                        requested.push_back(item.get<std::string>());
                    }
                }
            }
            if (!requested.empty()) {
                symbols = std::move(requested);
            }
        }
        if (all || symbols.empty()) {
            auto universe = load_symbol_universe(cfg.symbols_file);
            if (!universe) {
                throw std::runtime_error(universe.error());
            }
            for (const auto& contract : *universe) {
                if (priority && contract.kind != "FUTURE_CONT" && contract.kind != "FUTURE_INDEX") {
                    continue;
                }
                symbols.push_back(contract.symbol);
                if (max_symbols > 0 && symbols.size() >= static_cast<std::size_t>(max_symbols)) {
                    break;
                }
            }
        }
        std::vector<std::string> unique;
        unique.reserve(symbols.size());
        for (auto& symbol : symbols) {
            if (std::find(unique.begin(), unique.end(), symbol) == unique.end()) {
                unique.push_back(std::move(symbol));
            }
        }
        return unique;
    }

    static std::vector<UpdatePeriod>
    load_periods(const ArchiveConfig& cfg, const nlohmann::json& params, bool fallback_all) {
        std::vector<std::string> skip = cfg.universe.skip_periods;
        if (params.contains("skip_periods") && params["skip_periods"].is_array()) {
            skip.clear();
            for (const auto& item : params["skip_periods"]) {
                if (item.is_string()) {
                    skip.push_back(item.get<std::string>());
                }
            }
        }
        auto skipped = [&](std::string_view id) {
            return std::find(skip.begin(), skip.end(), id) != skip.end();
        };
        std::vector<UpdatePeriod> periods;
        if (params.contains("periods") && params["periods"].is_array()) {
            for (const auto& item : params["periods"]) {
                if (!item.is_string()) {
                    continue;
                }
                const auto id       = item.get<std::string>();
                const auto duration = period_duration(id);
                if (duration != 0 && !skipped(id)) {
                    periods.push_back({id, duration});
                }
            }
            return periods;
        }
        if (params.contains("period") && params["period"].is_string()) {
            const auto id       = params["period"].get<std::string>();
            const auto duration = period_duration(id);
            if (duration == 0) {
                throw std::runtime_error("unknown period " + id);
            }
            if (!skipped(id)) {
                periods.push_back({id, duration});
            }
            return periods;
        }
        if (!fallback_all) {
            return periods;
        }
        for (const auto& period : kArchivePeriods) {
            if (period.native && !skipped(period.id)) {
                periods.push_back({std::string(period.id), period.duration_ns});
            }
        }
        return periods;
    }

    asio::awaitable<nlohmann::json> execute(DaemonJob& job) {
        nlohmann::json result;
        if (job.kind == "compact_ticks") {
            if (tick_writer_ == nullptr) {
                throw std::runtime_error("compact_ticks is unavailable");
            }
            std::string error;
            const auto  merged = tick_writer_->compact(error);
            if (!error.empty()) {
                throw std::runtime_error(error);
            }
            co_return nlohmann::json{{"ok", true}, {"merged_partitions", merged}};
        }
        const auto all         = job.params.value("all", cfg_.universe.all);
        const auto pri         = job.params.value("priority", cfg_.universe.priority);
        const auto max_symbols = job.params.value("max_symbols", 0);
        auto       job_symbols = load_symbols(cfg_, all, pri, max_symbols, job.params);
        auto       periods     = load_periods(cfg_, job.params, true);

        if (job.kind == "update") {
            TqHistoryClient client(io_.get_executor(), tq_options_from_config(cfg_));
            UpdateOptions   update_options{std::max(1, cfg_.daemon.default_workers) * 20, 3, 5000};
            result = co_await update_latest_batches(
                db_,
                client,
                update_options,
                job_symbols,
                periods,
                &job.cancel,
                [jobs = jobs_, id = job.id](std::size_t done, std::size_t total) {
                    jobs->set_progress(id, total == 0 ? 0 : static_cast<int>(done * 100 / total));
                });
            co_await client.close();
        } else if (job.kind == "backfill") {
            std::vector<BackfillJob> backfill_jobs;
            for (const auto& symbol : job_symbols) {
                for (const auto& period : periods) {
                    backfill_jobs.push_back(BackfillJob{symbol, period.id, period.duration_ns});
                }
            }
            BackfillOptions backfill_options;
            backfill_options.limit     = job.params.value("limit", 1000);
            backfill_options.max_pages = job.params.value("max_pages", 0);
            backfill_options.refresh   = job.params.value("refresh", false);
            backfill_options.retries   = 3;
            backfill_options.workers   = job.params.value("workers", cfg_.daemon.default_workers);
            result                     = co_await run_backfill_jobs(
                io_.get_executor(),
                db_,
                cfg_,
                backfill_options,
                backfill_jobs,
                job.cancel,
                [jobs = jobs_, id = job.id](std::size_t done, std::size_t total) {
                    jobs->set_progress(id, total == 0 ? 0 : static_cast<int>(done * 100 / total));
                });
        } else if (job.kind == "derive") {
            result = derive_all_series(db_, job_symbols, &job.cancel);
        } else if (job.kind == "import") {
            const auto symbol   = job.params.value("symbol", std::string{});
            const auto period   = job.params.value("period", std::string{});
            const auto file     = job.params.value("file", std::string{});
            const auto source   = job.params.value("source", std::string{"imported"});
            const auto duration = period_duration(period);
            if (symbol.empty() || duration == 0 || file.empty()) {
                throw std::runtime_error("import requires symbol, period and file");
            }
            std::ifstream in(file);
            if (!in) {
                throw std::runtime_error("cannot open " + file);
            }
            nlohmann::json root;
            in >> root;
            const nlohmann::json* array = &root;
            if (root.is_object() && root.contains("bars")) {
                array = &root["bars"];
            }
            if (!array->is_array()) {
                throw std::runtime_error("bars must be an array or {bars:[...]}");
            }
            std::vector<KlineBar> bars;
            bars.reserve(array->size());
            for (const auto& item : *array) {
                bars.push_back(item.get<KlineBar>());
            }
            std::sort(bars.begin(), bars.end(), [](const auto& a, const auto& b) {
                return a.datetime < b.datetime;
            });
            std::string write_error;
            if (!db_.upsert_bars(symbol, duration, bars, source, write_error)) {
                throw std::runtime_error(write_error);
            }
            ArchiveSeriesState state;
            state.symbol      = symbol;
            state.duration_ns = duration;
            state.earliest_ns = bars.empty() ? 0 : bars.front().datetime;
            state.latest_ns   = bars.empty() ? 0 : bars.back().datetime;
            state.status      = "ok";
            state.last_run_ns = job_now_ns();
            if (!db_.upsert_state(state, write_error)) {
                throw std::runtime_error(write_error);
            }
            result = nlohmann::json{{"ok", true},
                                    {"symbol", symbol},
                                    {"duration_ns", duration},
                                    {"bars", bars.size()},
                                    {"source", source}};
        }
        co_return result;
    }

    asio::io_context&                   io_;
    ArchiveDb&                          db_;
    const ArchiveConfig&                cfg_;
    std::shared_ptr<JobStore>           jobs_;
    ArchiveTickWriter*                  tick_writer_ = nullptr;
    std::shared_ptr<asio::steady_timer> timer_;
};

} // namespace tqsdk::archive::detail
