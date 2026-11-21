#include "tqsdk/base/pch.h"

#include "http_route_handlers.h"
#include "http_route_helpers.h"

#include "tqsdk/base/constants.h"
#include "tqsdk/base/domain/sentinel.h"
#include "tqsdk/node/data/tick_store.h"
#include "tqsdk/node/serve/json_convert.h"

namespace tqsdk {
namespace serve {
using namespace detail;

asio::awaitable<ServeResult<json>> HttpServer::RouteHandlers::tick_cache_status() {
    if (tick_store_ == nullptr) {
        co_return json{{"enabled", false}, {"ready", false}};
    }
    co_return tick_store_->status_json();
}

asio::awaitable<ServeResult<json>> HttpServer::RouteHandlers::quote(std::string symbol) {
    Quote& quote = api_->get_quote(symbol);
    co_return quote_to_json(quote, catalog_);
}

asio::awaitable<ServeResult<json>> HttpServer::RouteHandlers::quotes(Query<QuoteBatchQuery> query) {
    json out          = json::object();
    out["quotes"]     = json::object();
    std::size_t count = 0;
    std::size_t begin = 0;
    while (begin <= query.value.symbols.size() && count < 500) {
        const auto end  = query.value.symbols.find(',', begin);
        const auto part = query.value.symbols.substr(
            begin, end == std::string::npos ? std::string::npos : end - begin);
        if (!part.empty()) {
            out["quotes"][part] = quote_to_json(api_->get_quote(part), catalog_);
            ++count;
        }
        if (end == std::string::npos) {
            break;
        }
        begin = end + 1;
    }
    co_return out;
}

asio::awaitable<ServeResult<json>> HttpServer::RouteHandlers::ticks(std::string      symbol,
                                                                    Query<TickQuery> query) {
    const std::size_t limit = query_size(query.value.limit, constants::kDefaultTickCapacity, 20000);
    json              ticks = json::array();
    if (query.value.source == "cache" && tick_store_ != nullptr) {
        for (const auto& tick : tick_store_->load_recent(symbol, limit)) {
            ticks.push_back(tick);
        }
        co_return json{{"instrument_id", symbol}, {"source", "cache"}, {"ticks", std::move(ticks)}};
    }
    TickSeries* series = api_->get_tick_serial(symbol, static_cast<int>(limit));
    if (series != nullptr) {
        for (const auto& tick : series->data) {
            ticks.push_back(tick);
        }
    }
    co_return json{{"instrument_id", symbol}, {"source", "memory"}, {"ticks", std::move(ticks)}};
}

namespace {

constexpr std::int64_t kOneDayNs = 86'400'000'000'000LL;

KlineAdjustMode parse_adjust(std::string_view value, bool& valid) {
    valid = true;
    if (value.empty() || value == "none") {
        return KlineAdjustMode::None;
    }
    if (value == "forward") {
        return KlineAdjustMode::Forward;
    }
    if (value == "back") {
        return KlineAdjustMode::Back;
    }
    valid = false;
    return KlineAdjustMode::None;
}

asio::awaitable<std::vector<KlineBar>>
load_contract_daily(TqApi* api, std::string contract, std::int64_t duration_ns) {
    auto* stream = api->get_kline_serial(contract, duration_ns, 200);
    if (stream == nullptr) {
        co_return std::vector<KlineBar>{};
    }
    for (int attempt = 0; attempt < 30 && stream->bars.empty(); ++attempt) {
        asio::steady_timer timer(co_await asio::this_coro::executor);
        timer.expires_after(std::chrono::milliseconds(100));
        co_await timer.async_wait(asio::use_awaitable);
    }
    co_return std::vector<KlineBar>(stream->bars.begin(), stream->bars.end());
}

json make_kline_page(std::string_view      symbol,
                     std::int64_t          duration_ns,
                     std::vector<KlineBar> bars,
                     bool                  has_more,
                     std::string           source,
                     std::size_t           limit) {
    if (bars.size() > limit) {
        bars.erase(bars.begin(), bars.end() - static_cast<std::ptrdiff_t>(limit));
    }
    json out{
        {"symbol", symbol},
        {"duration_ns", duration_ns},
        {"bars", json::array()},
        {"has_more", has_more},
        {"source", std::move(source)},
        {"limit", limit},
    };
    for (const auto& bar : bars) {
        out["bars"].push_back(bar);
    }
    if (!bars.empty()) {
        out["next_before"] = bars.front().datetime;
    }
    return out;
}

} // namespace

asio::awaitable<ServeResult<json>> HttpServer::RouteHandlers::kline(std::string       symbol,
                                                                    std::int64_t      duration_ns,
                                                                    Query<KlineQuery> query) {
    const int         width = static_cast<int>(std::clamp<int64_t>(
        json_value::detail::parse_integer<int64_t>(query.value.width).value_or(200), 200, 5000));
    const std::size_t limit = static_cast<std::size_t>(std::clamp<int64_t>(
        json_value::detail::parse_integer<int64_t>(query.value.limit).value_or(width), 1, 5000));

    bool       valid = false;
    const auto mode  = parse_adjust(query.value.adjust, valid);
    if (!valid) {
        co_return make_serve_error(http::status::bad_request,
                                   json{{"error", "adjust must be none, forward or back"}});
    }

    std::int64_t before_ns = 0;
    if (!query.value.before.empty()) {
        auto parsed = json_value::detail::parse_integer<int64_t>(query.value.before);
        if (!parsed || *parsed <= 0) {
            co_return make_serve_error(http::status::bad_request,
                                       json{{"error", "before must be a positive nanosecond"}});
        }
        before_ns = *parsed;
    }

    if (before_ns > 0) {
        // 分页历史先保持原始价；主连复权跨页需要全序列因子，不能对单页独立复权。
        if (mode != KlineAdjustMode::None) {
            co_return make_serve_error(
                http::status::bad_request,
                json{{"error", "history pagination currently supports adjust=none only"}});
        }
        auto page =
            co_await api_->kline_history(symbol, duration_ns, before_ns, static_cast<int>(limit));
        if (!page) {
            co_return make_serve_error(http::status::service_unavailable,
                                       json{{"error", page.error()}});
        }
        co_return make_kline_page(symbol,
                                  duration_ns,
                                  std::move(page->bars),
                                  page->has_more,
                                  page->source.empty() ? "tq" : page->source,
                                  limit);
    }

    KlineStream* stream = api_->get_kline_serial(symbol, duration_ns, width);
    if (stream == nullptr) {
        co_return make_serve_error(http::status::service_unavailable,
                                   json{{"error", "kline stream unavailable"}});
    }
    // 首次订阅是异步的；给行情一个短暂窗口，避免首次 HTTP 请求返回空 bars。
    for (int attempt = 0; attempt < 30 && stream->bars.empty(); ++attempt) {
        asio::steady_timer timer(co_await asio::this_coro::executor);
        timer.expires_after(std::chrono::milliseconds(100));
        co_await timer.async_wait(asio::use_awaitable);
    }

    if (mode == KlineAdjustMode::None || duration_ns != kOneDayNs || continuous_ == nullptr ||
        !continuous_->ready() || !continuous_->is_main_continuous(symbol)) {
        std::vector<KlineBar> bars(stream->bars.begin(), stream->bars.end());
        // 首帧可能只包含当前 bar；不能据此断言“没有更早历史”。保守地允许
        // 前端尝试一次分页请求，返回空页后再停止。
        const bool has_more = !bars.empty();
        co_return make_kline_page(symbol, duration_ns, std::move(bars), has_more, "stream", limit);
    }

    const std::string product = continuous_->product_of(symbol);
    std::string       first_date;
    std::string       last_date;
    if (!stream->bars.empty()) {
        first_date = ContinuousTable::date_key(stream->bars.front().datetime);
        last_date  = ContinuousTable::date_key(stream->bars.back().datetime);
    }
    const auto rolls = continuous_->rolls_for(product, first_date, last_date);
    if (rolls.empty()) {
        auto out = make_kline_page(symbol,
                                   duration_ns,
                                   std::vector<KlineBar>(stream->bars.begin(), stream->bars.end()),
                                   false,
                                   "stream",
                                   limit);
        out["adjust"]       = (mode == KlineAdjustMode::Forward) ? "forward" : "back";
        out["adjust_error"] = "no roll found for visible bars";
        co_return out;
    }

    std::map<std::string, std::vector<KlineBar>> contract_bars;
    for (const auto& roll : rolls) {
        for (const auto& contract : {roll.from, roll.to}) {
            if (contract_bars.contains(contract)) {
                continue;
            }
            contract_bars[contract] = co_await load_contract_daily(api_, contract, duration_ns);
        }
    }
    auto adjusted = ContinuousTable::adjust_daily(
        std::vector<KlineBar>(stream->bars.begin(), stream->bars.end()),
        rolls,
        contract_bars,
        mode);
    auto out =
        make_kline_page(symbol, duration_ns, std::move(adjusted.bars), false, "stream", limit);
    out["adjust"]          = (mode == KlineAdjustMode::Forward) ? "forward" : "back";
    out["adjusted"]        = adjusted.adjusted;
    out["adjust_warnings"] = adjusted.warnings;
    co_return out;
}

} // namespace serve
} // namespace tqsdk
