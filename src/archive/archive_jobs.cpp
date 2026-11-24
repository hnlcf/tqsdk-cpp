#include "tqsdk/archive/archive_jobs.h"

#include "tqsdk/archive/period.h"

namespace tqsdk::archive {

using json = nlohmann::json;

namespace {

int64_t wall_now_ns() {
    return std::chrono::duration_cast<std::chrono::nanoseconds>(
               std::chrono::system_clock::now().time_since_epoch())
        .count();
}

std::string exchange_from_symbol(const std::string& symbol) {
    auto dot = symbol.find('.');
    if (dot != std::string::npos && symbol.find('@') == std::string::npos) {
        return symbol.substr(0, dot);
    }
    auto at = symbol.rfind('@');
    if (at != std::string::npos) {
        auto exchange_dot = symbol.find('.', at + 1);
        if (exchange_dot != std::string::npos) {
            return symbol.substr(at + 1, exchange_dot - at - 1);
        }
    }
    return "UNKNOWN";
}

bool same_bar(const KlineBar& a, const KlineBar& b) {
    return a.datetime == b.datetime && a.open == b.open && a.high == b.high && a.low == b.low &&
           a.close == b.close && a.volume == b.volume && a.open_oi == b.open_oi &&
           a.close_oi == b.close_oi;
}

struct BackfillReport {
    std::string symbol;
    std::string period;
    int64_t     duration_ns      = 0;
    int64_t     earliest_ns      = 0;
    int64_t     latest_ns        = 0;
    std::size_t pages            = 0;
    std::size_t bars             = 0;
    std::size_t changed          = 0;
    bool        skipped          = false;
    bool        history_complete = false;
    std::string status           = "ok";
    std::string error;
};

asio::awaitable<BackfillReport> backfill_series(ArchiveDb&         db,
                                                TqHistoryClient&   client,
                                                std::string        symbol,
                                                std::string        period,
                                                int64_t            duration_ns,
                                                int                limit,
                                                int                max_pages,
                                                bool               refresh,
                                                int                retries,
                                                int                retry_delay_ms,
                                                std::atomic<bool>* cancel) {
    BackfillReport report;
    report.symbol      = std::move(symbol);
    report.period      = std::move(period);
    report.duration_ns = duration_ns;

    auto existing = db.series_state(report.symbol, duration_ns);
    if (!existing) {
        report.status = "error";
        report.error  = existing.error();
        co_return report;
    }
    report.earliest_ns      = existing->earliest_ns;
    report.latest_ns        = existing->latest_ns;
    report.history_complete = existing->history_complete;
    if (!refresh && existing->history_complete) {
        report.skipped = true;
        report.status  = "complete";
        co_return report;
    }

    const int64_t now = wall_now_ns();
    int64_t       before =
        refresh || existing->earliest_ns == 0 ? now + duration_ns : existing->earliest_ns;

    const int effective_max_pages = max_pages > 0 ? max_pages : 100000;
    bool      partial             = false;
    bool      history_complete    = existing->history_complete;
    int       failed_attempts     = 0;
    while (report.pages < static_cast<std::size_t>(effective_max_pages)) {
        if (cancel != nullptr && cancel->load()) {
            report.status = "cancelled";
            break;
        }
        std::expected<TqHistoryClient::Page, std::string> page =
            std::unexpected("empty batch response");
        auto batch = co_await client.fetch_many(
            std::vector<std::string>{report.symbol}, duration_ns, before, limit);
        if (batch) {
            auto found = batch->pages.find(report.symbol);
            if (found != batch->pages.end()) {
                page.emplace(std::move(found->second));
            }
        } else {
            page = std::unexpected(batch.error());
        }
        if (!page) {
            if (failed_attempts < retries) {
                const auto wait_ms =
                    static_cast<int64_t>(retry_delay_ms) * (1LL << std::min(failed_attempts, 6));
                SPDLOG_WARN("[archive] {} {} fetch failed (attempt {}), retry in {} ms: {}",
                            report.symbol,
                            report.period,
                            failed_attempts + 1,
                            wait_ms,
                            page.error());
                ++failed_attempts;
                asio::steady_timer timer(co_await asio::this_coro::executor);
                timer.expires_after(std::chrono::milliseconds(wait_ms));
                co_await timer.async_wait(asio::use_awaitable);
                continue;
            }
            report.status = "error";
            report.error  = page.error();
            break;
        }
        failed_attempts = 0;
        if (page->bars.empty()) {
            if (!refresh) {
                history_complete = true;
            }
            break;
        }

        std::vector<KlineBar> changed;
        changed.reserve(page->bars.size());
        for (const auto& bar : page->bars) {
            changed.push_back(bar);
            if (report.earliest_ns == 0 || bar.datetime < report.earliest_ns) {
                report.earliest_ns = bar.datetime;
            }
            if (bar.datetime > report.latest_ns) {
                report.latest_ns = bar.datetime;
            }
        }
        report.bars += page->bars.size();
        report.changed += changed.size();
        std::string error;
        if (!db.upsert_bars(report.symbol, duration_ns, changed, "tq", error)) {
            report.status = "error";
            report.error  = error;
            break;
        }
        ++report.pages;
        before = page->bars.front().datetime;
        if (!page->has_more) {
            if (!refresh) {
                history_complete = true;
            }
            break;
        }
        if (refresh && changed.empty()) {
            break;
        }
        if (report.pages >= static_cast<std::size_t>(effective_max_pages)) {
            partial = true;
            break;
        }
    }

    ArchiveSeriesState state;
    state.symbol             = report.symbol;
    state.duration_ns        = duration_ns;
    state.earliest_ns        = report.earliest_ns;
    state.latest_ns          = report.latest_ns;
    state.complete_before_ns = before;
    state.history_complete   = history_complete;
    state.last_probe_ns      = wall_now_ns();
    state.status             = report.status == "error"
                                   ? "error"
                                   : (history_complete ? "complete" : (partial ? "partial" : "ok"));
    state.last_error         = report.error;
    state.last_run_ns        = wall_now_ns();
    report.history_complete  = history_complete;
    std::string state_error;
    if (!db.upsert_state(state, state_error) && report.error.empty()) {
        report.status = "error";
        report.error  = "state update failed: " + state_error;
    }
    co_return report;
}

} // namespace

TqHistoryClient::Options tq_options_from_config(const ArchiveConfig& cfg, std::size_t proxy_index) {
    TqHistoryClient::Options options;
    options.host                 = cfg.tq_host;
    options.port                 = cfg.tq_port;
    options.path                 = cfg.tq_path;
    options.ca_file              = cfg.tq_ca_file;
    options.fallback_hosts       = cfg.tq_fallback_hosts;
    options.request_interval_ms  = cfg.request_interval_ms;
    options.reconnect_after      = cfg.tq_reconnect_after;
    options.read_timeout_seconds = cfg.tq_read_timeout_seconds;
    if (cfg.tq_proxy_enabled) {
        for (const auto& proxy : cfg.tq_proxies) {
            options.proxies.push_back(TqHistoryClient::Proxy{proxy.name,
                                                             proxy.type,
                                                             proxy.host,
                                                             static_cast<uint16_t>(proxy.port),
                                                             proxy.username,
                                                             proxy.password});
        }
        if (!options.proxies.empty()) {
            options.proxy_index = proxy_index % options.proxies.size();
        }
    }
    return options;
}

asio::awaitable<nlohmann::json>
update_latest_batches(ArchiveDb&                                    db,
                      TqHistoryClient&                              client,
                      const UpdateOptions&                          options,
                      std::vector<std::string>                      symbols,
                      std::vector<UpdatePeriod>                     periods,
                      std::atomic<bool>*                            cancel,
                      std::function<void(std::size_t, std::size_t)> progress) {
    struct BatchJob {
        std::string              exchange;
        int64_t                  duration_ns = 0;
        std::string              period;
        std::vector<std::string> symbols;
    };
    std::vector<BatchJob> batches;
    for (const auto& period : periods) {
        std::map<std::string, std::vector<std::string>> by_exchange;
        for (const auto& symbol : symbols) {
            by_exchange[exchange_from_symbol(symbol)].push_back(symbol);
        }
        const std::size_t chunk = static_cast<std::size_t>(std::max(1, options.batch_symbols));
        for (auto& [exchange, group] : by_exchange) {
            for (std::size_t begin = 0; begin < group.size(); begin += chunk) {
                const auto end = std::min(group.size(), begin + chunk);
                BatchJob   job;
                job.exchange    = exchange;
                job.duration_ns = period.duration_ns;
                job.period      = period.id;
                job.symbols.assign(group.begin() + static_cast<std::ptrdiff_t>(begin),
                                   group.begin() + static_cast<std::ptrdiff_t>(end));
                batches.push_back(std::move(job));
            }
        }
    }

    const int64_t  now           = wall_now_ns();
    nlohmann::json results       = nlohmann::json::array();
    int            failed        = 0;
    int            changed_total = 0;
    std::size_t    processed     = 0;
    auto           last_log      = std::chrono::steady_clock::now();
    SPDLOG_INFO("[archive] update begin batches={} symbols={} periods={}",
                batches.size(),
                symbols.size(),
                periods.size());
    for (const auto& batch : batches) {
        if (cancel != nullptr && cancel->load()) {
            break;
        }
        std::size_t batch_fetched = 0;
        std::size_t batch_changed = 0;
        std::size_t batch_failed  = 0;
        auto        finish_batch  = [&] {
            ++processed;
            if (progress) {
                progress(processed, batches.size());
            }
            const auto now_log = std::chrono::steady_clock::now();
            if (processed == 1 || processed == batches.size() || processed % 10 == 0 ||
                now_log - last_log >= std::chrono::seconds(30)) {
                SPDLOG_INFO("[archive] update {}/{} period={} exchange={} symbols={} fetched={} "
                            "changed={} batch_failed={} failed_total={}",
                            processed,
                            batches.size(),
                            batch.period,
                            batch.exchange,
                            batch.symbols.size(),
                            batch_fetched,
                            batch_changed,
                            batch_failed,
                            failed);
                last_log = now_log;
            }
        };
        std::expected<TqHistoryClient::BatchPage, std::string> page =
            std::unexpected("not fetched");
        int attempts = 0;
        while (attempts <= options.retries) {
            page = co_await client.fetch_many(
                batch.symbols, batch.duration_ns, now + batch.duration_ns, 2000);
            if (page) {
                break;
            }
            ++attempts;
            SPDLOG_WARN("[archive] update fetch {} {} symbols={} attempt {}/{} failed: {}",
                        batch.period,
                        batch.exchange,
                        batch.symbols.size(),
                        attempts,
                        options.retries + 1,
                        page.error());
            if (attempts > options.retries) {
                break;
            }
            asio::steady_timer timer(co_await asio::this_coro::executor);
            timer.expires_after(std::chrono::milliseconds(
                static_cast<int64_t>(options.retry_delay_ms) * (1LL << std::min(attempts - 1, 6))));
            co_await timer.async_wait(asio::use_awaitable);
        }
        if (!page) {
            batch_failed = batch.symbols.size();
            failed += static_cast<int>(batch_failed);
            for (const auto& symbol : batch.symbols) {
                results.push_back(json{{"symbol", symbol},
                                       {"period", batch.period},
                                       {"ok", false},
                                       {"error", page.error()}});
            }
            finish_batch();
            continue;
        }

        for (const auto& symbol : batch.symbols) {
            auto found = page->pages.find(symbol);
            if (found == page->pages.end()) {
                ++failed;
                ++batch_failed;
                results.push_back(json{{"symbol", symbol},
                                       {"period", batch.period},
                                       {"ok", false},
                                       {"error", "missing symbol in batch response"}});
                continue;
            }
            const auto& remote   = found->second;
            auto        existing = db.series_state(symbol, batch.duration_ns);
            if (!existing) {
                ++failed;
                ++batch_failed;
                results.push_back(json{{"symbol", symbol},
                                       {"period", batch.period},
                                       {"ok", false},
                                       {"error", existing.error()}});
                continue;
            }
            auto local_page =
                db.page_before(symbol, batch.duration_ns, now + batch.duration_ns, 2000);
            if (!local_page) {
                ++failed;
                ++batch_failed;
                results.push_back(json{{"symbol", symbol},
                                       {"period", batch.period},
                                       {"ok", false},
                                       {"error", local_page.error()}});
                continue;
            }
            std::map<int64_t, KlineBar> local;
            for (const auto& bar : local_page->bars) {
                local[bar.datetime] = bar;
            }
            std::vector<KlineBar> changed;
            for (const auto& bar : remote.bars) {
                auto it = local.find(bar.datetime);
                if (it == local.end() || !same_bar(it->second, bar)) {
                    changed.push_back(bar);
                }
            }
            std::string error;
            if (!changed.empty() &&
                !db.upsert_bars(symbol, batch.duration_ns, changed, "tq", error)) {
                ++failed;
                ++batch_failed;
                results.push_back(json{
                    {"symbol", symbol}, {"period", batch.period}, {"ok", false}, {"error", error}});
                continue;
            }

            ArchiveSeriesState state;
            state.symbol      = symbol;
            state.duration_ns = batch.duration_ns;
            state.earliest_ns = existing->earliest_ns;
            state.latest_ns   = existing->latest_ns;
            for (const auto& bar : remote.bars) {
                if (state.earliest_ns == 0 || bar.datetime < state.earliest_ns) {
                    state.earliest_ns = bar.datetime;
                }
                if (bar.datetime > state.latest_ns) {
                    state.latest_ns = bar.datetime;
                }
            }
            state.complete_before_ns = existing->complete_before_ns;
            state.history_complete   = existing->history_complete;
            state.last_probe_ns      = wall_now_ns();
            state.status             = "ok";
            state.last_error.clear();
            state.last_run_ns = wall_now_ns();
            if (!db.upsert_state(state, error)) {
                ++failed;
                ++batch_failed;
                results.push_back(json{
                    {"symbol", symbol}, {"period", batch.period}, {"ok", false}, {"error", error}});
                continue;
            }
            changed_total += static_cast<int>(changed.size());
            batch_fetched += remote.bars.size();
            batch_changed += changed.size();
            results.push_back(json{{"symbol", symbol},
                                   {"period", batch.period},
                                   {"exchange", batch.exchange},
                                   {"fetched", remote.bars.size()},
                                   {"changed", changed.size()},
                                   {"ok", true}});
        }
        finish_batch();
    }
    SPDLOG_INFO("[archive] update done processed={}/{} jobs={} failed={} changed={}",
                processed,
                batches.size(),
                results.size(),
                failed,
                changed_total);
    co_return json{{"ok", failed == 0},
                   {"processed", processed},
                   {"batches", batches.size()},
                   {"jobs", results.size()},
                   {"failed", failed},
                   {"changed", changed_total},
                   {"results", std::move(results)}};
}

asio::awaitable<nlohmann::json>
run_backfill_jobs(asio::any_io_executor                         ex,
                  ArchiveDb&                                    db,
                  const ArchiveConfig&                          cfg,
                  const BackfillOptions&                        options,
                  std::vector<BackfillJob>                      jobs,
                  std::atomic<bool>&                            stopping,
                  std::function<void(std::size_t, std::size_t)> progress) {
    int  worker_count = std::clamp(options.workers, 1, 32);
    auto base_options = tq_options_from_config(cfg);
    if (!base_options.proxies.empty() &&
        worker_count > static_cast<int>(base_options.proxies.size())) {
        worker_count = static_cast<int>(base_options.proxies.size());
    }
    std::atomic<std::size_t>    next_job{0};
    std::atomic<int>            failed{0};
    std::atomic<int>            remaining{worker_count};
    std::atomic<std::size_t>    completed{0};
    std::vector<nlohmann::json> results(jobs.size());
    SPDLOG_INFO("[archive] backfill begin jobs={} workers={} max_pages={} refresh={}",
                jobs.size(),
                worker_count,
                options.max_pages,
                options.refresh);

    for (int worker = 0; worker < worker_count; ++worker) {
        auto worker_options = base_options;
        if (!worker_options.proxies.empty()) {
            worker_options.proxy_index =
                static_cast<std::size_t>(worker) % worker_options.proxies.size();
        }
        asio::co_spawn(
            ex,
            [&, worker_options = std::move(worker_options)]() -> asio::awaitable<void> {
                try {
                    TqHistoryClient client(ex, worker_options);
                    while (!stopping.load()) {
                        const auto index = next_job.fetch_add(1);
                        if (index >= jobs.size()) {
                            break;
                        }
                        const auto& job    = jobs[index];
                        auto        report = co_await backfill_series(db,
                                                                      client,
                                                                      job.symbol,
                                                                      job.period,
                                                                      job.duration_ns,
                                                                      options.limit,
                                                                      options.max_pages,
                                                                      options.refresh,
                                                                      options.retries,
                                                                      options.retry_delay_ms,
                                                                      &stopping);
                        if (report.status == "error") {
                            ++failed;
                        }
                        results[index] = json{{"symbol", report.symbol},
                                              {"period", report.period},
                                              {"pages", report.pages},
                                              {"bars", report.bars},
                                              {"changed", report.changed},
                                              {"skipped", report.skipped},
                                              {"history_complete", report.history_complete},
                                              {"status", report.status},
                                              {"error", report.error}};
                        SPDLOG_INFO("[archive] backfill {} {} pages={} bars={} status={}",
                                    report.symbol,
                                    report.period,
                                    report.pages,
                                    report.bars,
                                    report.status);
                        const auto done = ++completed;
                        if (progress) {
                            progress(done, jobs.size());
                        }
                    }
                    co_await client.close();
                } catch (const std::exception& e) {
                    ++failed;
                    SPDLOG_ERROR("[archive] backfill worker failed: {}", e.what());
                }
                --remaining;
            },
            asio::detached);
    }

    while (remaining.load() > 0) {
        asio::steady_timer timer(ex);
        timer.expires_after(std::chrono::milliseconds(100));
        boost::system::error_code ec;
        co_await timer.async_wait(asio::redirect_error(asio::use_awaitable, ec));
    }

    SPDLOG_INFO("[archive] backfill done completed={}/{} failed={} cancelled={}",
                completed.load(),
                jobs.size(),
                failed.load(),
                stopping.load());
    co_return json{{"ok", failed.load() == 0},
                   {"jobs", jobs.size()},
                   {"failed", failed.load()},
                   {"workers", worker_count},
                   {"results", std::move(results)}};
}

nlohmann::json derive_all_series(ArchiveDb&                      db,
                                 const std::vector<std::string>& symbols,
                                 std::atomic<bool>*              cancel) {
    struct DeriveSpec {
        const char* target;
        const char* source;
    };
    constexpr DeriveSpec specs[] = {{"1M", "1d"}, {"10m", "5m"}, {"3M", "1M"}, {"12M", "1M"}};
    nlohmann::json       results = nlohmann::json::array();
    int                  failed  = 0;
    for (const auto& symbol : symbols) {
        for (const auto& spec : specs) {
            if (cancel != nullptr && cancel->load()) {
                return json{{"ok", false},
                            {"cancelled", true},
                            {"symbols", symbols.size()},
                            {"failed", failed},
                            {"results", std::move(results)}};
            }
            const auto target_duration = period_duration(spec.target);
            const auto source_duration = period_duration(spec.source);
            auto       source          = db.all_bars(symbol, source_duration);
            if (!source) {
                ++failed;
                results.push_back(json{{"symbol", symbol},
                                       {"period", spec.target},
                                       {"ok", false},
                                       {"error", source.error()}});
                continue;
            }
            auto derived = derive_bars(target_duration, *source);
            if (!derived) {
                ++failed;
                results.push_back(json{{"symbol", symbol},
                                       {"period", spec.target},
                                       {"ok", false},
                                       {"error", derived.error()}});
                continue;
            }
            std::string error;
            if (!db.upsert_bars(symbol, target_duration, *derived, "derived", error)) {
                ++failed;
                results.push_back(json{
                    {"symbol", symbol}, {"period", spec.target}, {"ok", false}, {"error", error}});
                continue;
            }
            ArchiveSeriesState state;
            state.symbol      = symbol;
            state.duration_ns = target_duration;
            state.earliest_ns = derived->empty() ? 0 : derived->front().datetime;
            state.latest_ns   = derived->empty() ? 0 : derived->back().datetime;
            state.status      = "ok";
            state.last_run_ns = wall_now_ns();
            if (!db.upsert_state(state, error)) {
                ++failed;
                results.push_back(json{
                    {"symbol", symbol}, {"period", spec.target}, {"ok", false}, {"error", error}});
                continue;
            }
            results.push_back(json{{"symbol", symbol},
                                   {"period", spec.target},
                                   {"source_period", spec.source},
                                   {"source_bars", source->size()},
                                   {"bars", derived->size()},
                                   {"ok", true}});
        }
    }
    return json{{"ok", failed == 0},
                {"symbols", symbols.size()},
                {"failed", failed},
                {"results", std::move(results)}};
}

} // namespace tqsdk::archive
