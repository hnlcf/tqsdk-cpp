#pragma once

#include "tqsdk/adapters/tq/tq_md_gateway.h"
#include "tqsdk/archive/archive_config.h"
#include "tqsdk/archive/archive_db.h"
#include "tqsdk/base/constants.h"
#include "tqsdk/base/domain/tick.h"

#include <fmt/format.h>

#include <boost/asio/co_spawn.hpp>
#include <boost/asio/redirect_error.hpp>
#include <boost/asio/steady_timer.hpp>
#include <boost/asio/use_awaitable.hpp>
#include <boost/asio/use_future.hpp>

namespace tqsdk::archive::detail {

namespace asio = boost::asio;

using json = nlohmann::json;

std::string now_datetime_cst() {
    const auto now = std::chrono::system_clock::now() + std::chrono::hours(8);
    const auto t   = std::chrono::system_clock::to_time_t(now);
    std::tm    tm{};
    ::gmtime_r(&t, &tm);
    char out[32]{};
    std::strftime(out, sizeof(out), "%Y-%m-%d %H:%M:%S", &tm);
    return out;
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

double quote_number(const json& quote, const char* key) {
    auto it = quote.find(key);
    if (it == quote.end() || it->is_null() || !it->is_number()) {
        return kUnknownDouble;
    }
    return it->get<double>();
}

uint64_t quote_unsigned(const json& quote, const char* key) {
    auto it = quote.find(key);
    if (it == quote.end() || it->is_null() || !it->is_number()) {
        return 0;
    }
    return it->get<uint64_t>();
}

Tick tick_from_quote_json(const std::string& symbol, const json& quote) {
    Tick tick;
    tick.instrument_id  = symbol;
    tick.datetime       = quote.value("datetime", std::string{});
    tick.last_price     = quote_number(quote, "last_price");
    tick.highest        = quote_number(quote, "highest");
    tick.lowest         = quote_number(quote, "lowest");
    tick.open           = quote_number(quote, "open");
    tick.close          = quote_number(quote, "close");
    tick.pre_close      = quote_number(quote, "pre_close");
    tick.pre_settlement = quote_number(quote, "pre_settlement");
    tick.average        = quote_number(quote, "average");
    tick.turnover       = quote_number(quote, "turnover");
    tick.open_interest  = quote_number(quote, "open_interest");
    tick.volume         = quote_unsigned(quote, "volume");
    for (int i = 0; i < 5; ++i) {
        auto bid_price     = fmt::format("bid_price{}", i + 1);
        auto ask_price     = fmt::format("ask_price{}", i + 1);
        auto bid_vol       = fmt::format("bid_volume{}", i + 1);
        auto ask_vol       = fmt::format("ask_volume{}", i + 1);
        tick.bid_price[i]  = quote_number(quote, bid_price.c_str());
        tick.ask_price[i]  = quote_number(quote, ask_price.c_str());
        tick.bid_volume[i] = quote_unsigned(quote, bid_vol.c_str());
        tick.ask_volume[i] = quote_unsigned(quote, ask_vol.c_str());
    }
    return tick;
}

std::filesystem::path tick_partition_dir(const ArchiveConfig& cfg, const Tick& tick) {
    const std::string datetime = tick.datetime.size() >= 10 ? tick.datetime : now_datetime_cst();
    const std::string year     = datetime.substr(0, 4);
    const std::string month    = datetime.substr(5, 2);
    return cfg.ticks_dir / fmt::format("exchange={}", exchange_from_symbol(tick.instrument_id)) /
           fmt::format("year={}", year) / fmt::format("month={}", month);
}

struct TickBatch {
    std::vector<Tick> ticks;
    std::size_t       flushed = 0;
    uint64_t          seq     = 0;
};

bool flush_ticks(ArchiveDb& db, const ArchiveConfig& cfg, TickBatch& batch, std::string& error) {
    if (batch.ticks.empty()) {
        return true;
    }
    std::map<std::filesystem::path, std::vector<Tick>> groups;
    for (const auto& tick : batch.ticks) {
        groups[tick_partition_dir(cfg, tick)].push_back(tick);
    }
    const auto stamp = std::chrono::duration_cast<std::chrono::microseconds>(
                           std::chrono::system_clock::now().time_since_epoch())
                           .count();
    for (auto& [dir, ticks] : groups) {
        const auto path = dir / fmt::format("part-{}-{:06}.parquet", stamp, batch.seq++);
        if (!db.write_ticks_parquet(ticks, path, error)) {
            return false;
        }
        batch.flushed += ticks.size();
    }
    batch.ticks.clear();
    return true;
}

struct TickSettings {
    int batch_size        = 2000;
    int flush_interval_ms = 5000;
    int subscribe_chunk   = 200;
};

asio::awaitable<json> collect_ticks_coro(TqMdGateway&             md,
                                         ArchiveDb&               db,
                                         const ArchiveConfig&     cfg,
                                         std::vector<std::string> symbols,
                                         TickSettings             settings,
                                         std::atomic<bool>&       cancel) {
    TickBatch   batch;
    std::string flush_error;
    co_await md.start();
    const auto chunk_size = static_cast<std::size_t>(std::max(1, settings.subscribe_chunk));
    for (std::size_t begin = 0; begin < symbols.size(); begin += chunk_size) {
        const auto               end = std::min(symbols.size(), begin + chunk_size);
        std::vector<std::string> chunk(symbols.begin() + static_cast<std::ptrdiff_t>(begin),
                                       symbols.begin() + static_cast<std::ptrdiff_t>(end));
        co_await md.subscribe(chunk);
    }
    const auto flush_interval =
        std::chrono::milliseconds(std::max(100, settings.flush_interval_ms));
    auto last_flush = std::chrono::steady_clock::now();
    while (!cancel.load()) {
        auto event = co_await md.output().async_receive();
        if (!event) {
            break;
        }
        if (event->kind == tqsdk::MarketDataEvent::Kind::Error) {
            SPDLOG_WARN("[archive] tick collector md error: {}", event->error_msg);
            continue;
        }
        if (event->kind != tqsdk::MarketDataEvent::Kind::Diff ||
            !event->payload.contains("quotes") || !event->payload["quotes"].is_object()) {
            continue;
        }
        for (const auto& [symbol, quote] : event->payload["quotes"].items()) {
            if (!quote.is_object()) {
                continue;
            }
            auto tick = tick_from_quote_json(symbol, quote);
            if (tick.datetime.empty()) {
                tick.datetime = now_datetime_cst();
            }
            batch.ticks.push_back(std::move(tick));
        }
        const auto now = std::chrono::steady_clock::now();
        if (batch.ticks.size() >= static_cast<std::size_t>(std::max(1, settings.batch_size)) ||
            now - last_flush >= flush_interval) {
            if (!flush_ticks(db, cfg, batch, flush_error)) {
                SPDLOG_ERROR("[archive] tick flush failed: {}", flush_error);
                break;
            }
            last_flush = now;
            SPDLOG_INFO("[archive] tick flushed total={}", batch.flushed);
        }
    }
    if (!flush_ticks(db, cfg, batch, flush_error)) {
        SPDLOG_ERROR("[archive] final tick flush failed: {}", flush_error);
    }
    co_await md.stop();
    co_return json{{"ok", true},
                   {"symbols", symbols.size()},
                   {"ticks", batch.flushed},
                   {"flushed", batch.flushed}};
}

struct TickRuntime {
    std::atomic<bool>  desired{false};
    std::atomic<bool>  running{false};
    std::atomic<bool>  cancel{false};
    mutable std::mutex mutex;
    std::string        last_error;
    int64_t            started_ns = 0;

    // 只在 daemon io_context 线程访问；HTTP 状态只读原子/互斥字段。
    std::unique_ptr<TqMdGateway> md;
    std::future<json>            future;

    json status() const {
        std::lock_guard lock(mutex);
        return json{{"enabled", desired.load()},
                    {"running", running.load()},
                    {"started_ns", started_ns},
                    {"last_error", last_error}};
    }
};

inline int64_t tick_now_ns() {
    return std::chrono::duration_cast<std::chrono::nanoseconds>(
               std::chrono::system_clock::now().time_since_epoch())
        .count();
}

/// tick 长期服务。控制面只切换 desired；本类负责启动/停止/回收 TQ MD 协程。
class ArchiveTickService {
public:
    ArchiveTickService(asio::io_context&            io,
                       const ArchiveConfig&         cfg,
                       std::vector<std::string>     symbols,
                       std::shared_ptr<TickRuntime> state)
        : io_(io),
          cfg_(cfg),
          symbols_(std::move(symbols)),
          state_(std::move(state)),
          timer_(std::make_shared<asio::steady_timer>(io)) {}

    void request_stop() {
        if (state_) {
            state_->desired = false;
            state_->cancel  = true;
        }
        timer_->cancel();
    }

    nlohmann::json status() const { return state_ ? state_->status() : nlohmann::json::object(); }

    asio::awaitable<void> run(ArchiveDb& db, std::atomic<bool>& stopping) {
        TickSettings settings;
        settings.batch_size        = cfg_.tick.batch_size;
        settings.flush_interval_ms = cfg_.tick.flush_interval_ms;
        settings.subscribe_chunk   = cfg_.tick.subscribe_chunk;
        auto state                 = state_;
        while (!stopping.load()) {
            if (state->desired.load() && !state->running.load()) {
                state->cancel  = false;
                state->running = true;
                state->md      = std::make_unique<TqMdGateway>(
                    io_.get_executor(), cfg_.tq_host, cfg_.tq_port, cfg_.tq_path, cfg_.tq_ca_file);
                {
                    std::lock_guard lock(state->mutex);
                    state->started_ns = tick_now_ns();
                    state->last_error.clear();
                }
                state->future = asio::co_spawn(
                    io_,
                    [state, settings, db = &db, cfg = &cfg_, symbols = symbols_]()
                        -> asio::awaitable<json> {
                        co_return co_await collect_ticks_coro(
                            *state->md, *db, *cfg, symbols, settings, state->cancel);
                    },
                    asio::use_future);
            }
            if (!state->desired.load() && state->running.load() && state->md) {
                state->cancel = true;
                co_await state->md->stop();
            }
            if (state->future.valid() &&
                state->future.wait_for(std::chrono::seconds(0)) == std::future_status::ready) {
                try {
                    state->future.get();
                } catch (const std::exception& e) {
                    {
                        std::lock_guard lock(state->mutex);
                        state->last_error = e.what();
                    }
                    state->desired = false;
                }
                state->running = false;
                state->md.reset();
            }
            timer_->expires_after(std::chrono::milliseconds(200));
            boost::system::error_code ec;
            co_await timer_->async_wait(asio::redirect_error(asio::use_awaitable, ec));
        }
        state->desired = false;
        state->cancel  = true;
        if (state->md) {
            co_await state->md->stop();
        }
        while (state->future.valid() &&
               state->future.wait_for(std::chrono::seconds(0)) != std::future_status::ready) {
            timer_->expires_after(std::chrono::milliseconds(50));
            boost::system::error_code ec;
            co_await timer_->async_wait(asio::redirect_error(asio::use_awaitable, ec));
        }
        if (state->future.valid()) {
            try {
                state->future.get();
            } catch (const std::exception& e) {
                std::lock_guard lock(state->mutex);
                state->last_error = e.what();
            }
        }
        state->running = false;
        state->md.reset();
    }

private:
    asio::io_context&                   io_;
    const ArchiveConfig&                cfg_;
    std::vector<std::string>            symbols_;
    std::shared_ptr<TickRuntime>        state_;
    std::shared_ptr<asio::steady_timer> timer_;
};

} // namespace tqsdk::archive::detail
