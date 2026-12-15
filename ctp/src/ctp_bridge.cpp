#include "tqsdk/ctp_bridge.h"
#include "order_state.h"

#include <ThostFtdcMdApi.h>
#include <ThostFtdcTraderApi.h>
#include <ThostFtdcUserApiStruct.h>

#include <nlohmann/json.hpp>

#include <atomic>
#include <cctype>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <iconv.h>
#include <string_view>
#include <chrono>
#include <map>
#include <mutex>
#include <unordered_set>
#include <set>
#include <string>
#include <thread>
#include <utility>
#include <vector>

using json = nlohmann::json;

namespace {
struct Config {
    std::string broker_id;
    std::string user_id;
    std::string password;
    std::string auth_code;
    std::string app_id;
    std::string td_front;
    std::string md_front;
    std::string flow_path = "/tmp/tqsdk_ctp";
    bool enable_md = true;
    bool enable_td = true;
    int order_interval_ms = 100;
};

bool valid_utf8(std::string_view value) {
    std::size_t index = 0;
    while (index < value.size()) {
        const auto byte = static_cast<unsigned char>(value[index]);
        if (byte < 0x80) {
            ++index;
            continue;
        }
        std::size_t width = 0;
        if ((byte & 0xE0) == 0xC0) {
            width = 2;
        } else if ((byte & 0xF0) == 0xE0) {
            width = 3;
        } else if ((byte & 0xF8) == 0xF0) {
            width = 4;
        } else {
            return false;
        }
        if (index + width > value.size()) {
            return false;
        }
        for (std::size_t offset = 1; offset < width; ++offset) {
            if ((static_cast<unsigned char>(value[index + offset]) & 0xC0) != 0x80) {
                return false;
            }
        }
        index += width;
    }
    return true;
}

std::string gb18030_to_utf8(const char* data, std::size_t size) {
    iconv_t converter = iconv_open("UTF-8", "GB18030");
    if (converter == reinterpret_cast<iconv_t>(-1)) {
        return std::string(data, size);
    }
    std::string output(size * 4 + 8, '\0');
    char* input = const_cast<char*>(data);
    std::size_t input_left = size;
    char* target = output.data();
    std::size_t target_left = output.size();
    const auto result = iconv(converter, &input, &input_left, &target, &target_left);
    iconv_close(converter);
    if (result == static_cast<std::size_t>(-1) && input_left != 0) {
        std::string safe(data, size);
        for (auto& byte : safe) {
            if (static_cast<unsigned char>(byte) >= 0x80) {
                byte = '?';
            }
        }
        return safe;
    }
    output.resize(output.size() - target_left);
    return output;
}

std::string text(const char* value) {
    if (value == nullptr) {
        return {};
    }
    const std::size_t size = ::strnlen(value, 4096);
    if (size == 0) {
        return {};
    }
    const std::string raw(value, size);
    if (valid_utf8(raw)) {
        return raw;
    }
    return gb18030_to_utf8(value, size);
}

void set_field(char* destination, std::size_t size, const std::string& value) {
    if (destination == nullptr || size == 0) {
        return;
    }
    std::memset(destination, 0, size);
    std::memcpy(destination, value.data(), std::min(size - 1, value.size()));
}

std::string digits_only(const char* value) {
    if (value == nullptr) {
        return {};
    }
    std::string output;
    for (const auto* cursor = reinterpret_cast<const unsigned char*>(value);
         *cursor != '\0'; ++cursor) {
        if (std::isdigit(*cursor) != 0) {
            output.push_back(static_cast<char>(*cursor));
        }
    }
    return output;
}

int64_t days_from_civil(int year, unsigned month, unsigned day) {
    year -= month <= 2U ? 1 : 0;
    const int era = (year >= 0 ? year : year - 399) / 400;
    const unsigned yoe = static_cast<unsigned>(year - era * 400);
    const int month_value = static_cast<int>(month);
    const unsigned doy = static_cast<unsigned>(
        (153 * (month_value + (month_value > 2 ? -3 : 9)) + 2) / 5 +
        static_cast<int>(day) - 1);
    const unsigned doe = yoe * 365U + yoe / 4U - yoe / 100U + doy;
    return static_cast<int64_t>(era) * 146097LL + static_cast<int64_t>(doe) - 719468LL;
}

// CTP exchange timestamps are China Standard Time (UTC+8, no DST) and are
// serialized by TQ conventions as nanoseconds since the Unix epoch.
int64_t ctp_datetime_ns(const char* date_value, const char* time_value,
                        const char* fallback_date = nullptr) {
    std::string date = digits_only(date_value);
    if (date.size() != 8) {
        const std::string fallback = digits_only(fallback_date);
        if (fallback.size() == 8) {
            date = fallback;
        }
    }
    const std::string time = digits_only(time_value);
    if (date.size() != 8 || time.size() < 6) {
        return 0;
    }
    const int year = std::stoi(date.substr(0, 4));
    const int month = std::stoi(date.substr(4, 2));
    const int day = std::stoi(date.substr(6, 2));
    const int hour = std::stoi(time.substr(0, 2));
    const int minute = std::stoi(time.substr(2, 2));
    const int second = std::stoi(time.substr(4, 2));
    if (year < 2000 || year > 2200 || month < 1 || month > 12 || day < 1 || day > 31 ||
        hour < 0 || hour > 23 || minute < 0 || minute > 59 || second < 0 || second > 60) {
        return 0;
    }
    const int64_t days =
        days_from_civil(year, static_cast<unsigned>(month), static_cast<unsigned>(day));
    const int64_t seconds =
        days * 86400LL + hour * 3600LL + minute * 60LL + second - 8LL * 3600LL;
    return seconds * 1'000'000'000LL;
}

json nullable_price(double value) {
    return std::isfinite(value) && value < 1e100 ? json(value) : json(nullptr);
}

std::string split_exchange(const std::string& symbol) {
    const auto dot = symbol.find('.');
    return dot == std::string::npos ? std::string{} : symbol.substr(0, dot);
}

std::string split_instrument(const std::string& symbol) {
    const auto dot = symbol.find('.');
    return dot == std::string::npos ? symbol : symbol.substr(dot + 1);
}

std::string full_symbol(const std::string& exchange, const std::string& instrument) {
    if (instrument.find('.') != std::string::npos || exchange.empty()) {
        return instrument;
    }
    return exchange + "." + instrument;
}

json zero_position_fields(const std::string& symbol) {
    return {
        {"instrument_id", symbol},
        {"exchange_id", split_exchange(symbol)},
        {"volume_long", 0},
        {"volume_long_today", 0},
        {"volume_long_his", 0},
        {"volume_long_frozen_today", 0},
        {"volume_long_frozen_his", 0},
        {"volume_short", 0},
        {"volume_short_today", 0},
        {"volume_short_his", 0},
        {"volume_short_frozen_today", 0},
        {"volume_short_frozen_his", 0},
        {"order_volume_buy_open", 0},
        {"order_volume_buy_close", 0},
        {"order_volume_sell_open", 0},
        {"order_volume_sell_close", 0},
        {"open_price_long", nullptr},
        {"open_price_short", nullptr},
        {"position_price_long", nullptr},
        {"position_price_short", nullptr},
        {"open_cost_long", 0.0},
        {"open_cost_short", 0.0},
        {"position_cost_long", 0.0},
        {"position_cost_short", 0.0},
        {"margin_long", 0.0},
        {"margin_short", 0.0},
        {"margin", 0.0},
        {"float_profit_long", 0.0},
        {"float_profit_short", 0.0},
        {"float_profit", 0.0},
        {"position_profit_long", 0.0},
        {"position_profit_short", 0.0},
        {"position_profit", 0.0},
        {"last_price", nullptr},
    };
}

// CTP InvestorPositionField.OpenCost is the total open notional for the
// position record (price * volume * contract multiplier), not a per-unit
// average price. Emit it as open_cost_* and leave open_price_* unset so
// consumers can derive the average price with the contract multiplier.
void merge_position_record(json& item, const CThostFtdcInvestorPositionField& position) {
    if (position.Position <= 0) {
        return;
    }
    const bool is_long = position.PosiDirection == THOST_FTDC_PD_Long;
    const std::string side = is_long ? "long" : "short";
    auto add_volume = [&](const std::string& key, int value) {
        item[key] = item.value(key, 0) + value;
    };
    auto add_money = [&](const std::string& key, double value) {
        if (std::isfinite(value)) {
            item[key] = item.value(key, 0.0) + value;
        }
    };
    add_volume("volume_" + side, position.Position);
    add_volume("volume_" + side + "_today", position.TodayPosition);
    add_volume("volume_" + side + "_his", position.YdPosition);
    add_volume("volume_" + side + "_frozen_today",
               is_long ? position.LongFrozen : position.ShortFrozen);
    add_money("open_cost_" + side, position.OpenCost);
    add_money("position_cost_" + side, position.PositionCost);
    add_money("margin_" + side, position.UseMargin);
    add_money("float_profit_" + side, position.PositionProfit);
    add_money("position_profit_" + side, position.PositionProfit);
}

void finalize_position(json& item) {
    item["margin"] = item.value("margin_long", 0.0) + item.value("margin_short", 0.0);
    item["float_profit"] =
        item.value("float_profit_long", 0.0) + item.value("float_profit_short", 0.0);
    item["position_profit"] =
        item.value("position_profit_long", 0.0) + item.value("position_profit_short", 0.0);
}

// CTP often leaves ExchangeID empty in depth market data. The public tqsdk
// symbol always carries the exchange, so resolve against the symbols this
// bridge was asked to subscribe before falling back to the CTP fields.
std::string resolve_subscribed_symbol(const std::set<std::string>& known,
                                      const std::string& exchange,
                                      const std::string& instrument) {
    if (instrument.find('.') != std::string::npos) {
        return instrument;
    }
    for (const auto& symbol : known) {
        if (split_instrument(symbol) == instrument) {
            return symbol;
        }
    }
    return full_symbol(exchange, instrument);
}

std::string direction(char value) {
    return value == THOST_FTDC_D_Sell ? "SELL" : "BUY";
}

std::string offset(char value) {
    switch (value) {
    case THOST_FTDC_OF_Close:
        return "CLOSE";
    case THOST_FTDC_OF_CloseToday:
        return "CLOSETODAY";
    case THOST_FTDC_OF_CloseYesterday:
        return "CLOSEYESTERDAY";
    default:
        return "OPEN";
    }
}

std::string order_status(char value) {
    switch (value) {
    case THOST_FTDC_OST_AllTraded:
    case THOST_FTDC_OST_Canceled:
    case THOST_FTDC_OST_NoTradeNotQueueing:
        return "FINISHED";
    case THOST_FTDC_OST_PartTradedQueueing:
    case THOST_FTDC_OST_PartTradedNotQueueing:
        return "PARTTRADED";
    default:
        return "ALIVE";
    }
}

bool order_dead(char value) {
    return value == THOST_FTDC_OST_AllTraded || value == THOST_FTDC_OST_Canceled;
}

std::string transfer_direction_from_code(const CThostFtdcReqTransferField* req) {
    const std::string code = req == nullptr ? std::string{} : text(req->TradeCode);
    if (code == "202002") {
        return "future_to_bank";
    }
    return "bank_to_future";
}

json transfer_request_result(const CThostFtdcReqTransferField* req,
                             const std::string& direction) {
    json result = {
        {"direction", direction},
        {"trade_code", req == nullptr ? std::string{} : text(req->TradeCode)},
        {"bank_id", req == nullptr ? std::string{} : text(req->BankID)},
        {"bank_branch_id", req == nullptr ? std::string{} : text(req->BankBranchID)},
        {"bank_account", req == nullptr ? std::string{} : text(req->BankAccount)},
        {"bank_serial", req == nullptr ? std::string{} : text(req->BankSerial)},
        {"trade_date", req == nullptr ? std::string{} : text(req->TradeDate)},
        {"trade_time", req == nullptr ? std::string{} : text(req->TradeTime)},
        {"trading_day", req == nullptr ? std::string{} : text(req->TradingDay)},
        {"currency_id", req == nullptr ? std::string{} : text(req->CurrencyID)},
        {"trade_amount", req == nullptr ? 0.0 : req->TradeAmount},
        {"future_fetch_amount", req == nullptr ? 0.0 : req->FutureFetchAmount},
        {"plate_serial", req == nullptr ? 0 : req->PlateSerial},
        {"future_serial", req == nullptr ? 0 : req->FutureSerial},
        {"request_id", req == nullptr ? 0 : req->RequestID},
    };
    return result;
}

json transfer_response_result(const CThostFtdcRspTransferField* rsp,
                              const std::string& direction) {
    json result = transfer_request_result(nullptr, direction);
    if (rsp != nullptr) {
        result["trade_code"] = text(rsp->TradeCode);
        result["bank_id"] = text(rsp->BankID);
        result["bank_branch_id"] = text(rsp->BankBranchID);
        result["bank_account"] = text(rsp->BankAccount);
        result["bank_serial"] = text(rsp->BankSerial);
        result["trade_date"] = text(rsp->TradeDate);
        result["trade_time"] = text(rsp->TradeTime);
        result["trading_day"] = text(rsp->TradingDay);
        result["currency_id"] = text(rsp->CurrencyID);
        result["trade_amount"] = rsp->TradeAmount;
        result["future_fetch_amount"] = rsp->FutureFetchAmount;
        result["plate_serial"] = rsp->PlateSerial;
        result["future_serial"] = rsp->FutureSerial;
        result["request_id"] = rsp->RequestID;
        result["transfer_status"] = static_cast<int>(rsp->TransferStatus);
        result["error_id"] = rsp->ErrorID;
        result["error_msg"] = text(rsp->ErrorMsg);
    }
    return result;
}

json account_fields(const CThostFtdcTradingAccountField& account) {
    return {
        {"currency", "CNY"},
        {"balance", account.Balance},
        {"available", account.Available},
        {"margin", account.CurrMargin},
        {"frozen_margin", account.FrozenMargin},
        {"risk_ratio", account.Balance > 0.0
                           ? 1.0 - account.Available / account.Balance
                           : 0.0},
    };
}
} // namespace

struct TqCtpBridge {
    Config config;
    TqCtpEventCallback callback = nullptr;
    void* user = nullptr;
    std::recursive_mutex mutex;
    std::atomic<bool> started{false};
    CThostFtdcMdApi* md_api = nullptr;
    CThostFtdcTraderApi* td_api = nullptr;
    class MdSpi* md_spi = nullptr;
    class TdSpi* td_spi = nullptr;
    std::atomic<bool> md_logged_in{false};
    std::atomic<bool> td_logged_in{false};
    std::atomic<bool> snapshot_retry{false};
    std::thread retry_thread;
    std::set<std::string> symbols;
    std::map<std::string, CThostFtdcInputOrderField> cached_inputs;
    std::map<std::string, CThostFtdcOrderField> cached_orders;
    json account = json::object();
    json positions = json::object();
    json orders = json::object();
    json trades = json::object();
    std::set<std::string> pending_queries;
    std::string front_id;
    int session_id = 0;
    int request_id = 0;
    bool settlement_confirmed = false;
    std::string settlement_text;
    json settlement_meta = json::object();
    std::map<int, std::string> service_requests;
    std::map<int, json> service_accum;
    tqsdk::ctp::PendingAcks pending_acks;
    std::chrono::steady_clock::time_point last_order{};
    std::atomic<bool> positions_refresh_requested{false};
    int position_refresh_request = 0;
    bool position_refresh_in_flight = false;
    json position_refresh = json::object();
    std::chrono::steady_clock::time_point last_position_refresh{};
    std::atomic<bool> account_refresh_requested{false};
    int account_refresh_request = 0;
    bool account_refresh_in_flight = false;
    json account_refresh = json::object();
    std::chrono::steady_clock::time_point last_account_refresh{};
    // CTP trader APIs throttle query requests; serialize refresh queries and
    // leave a small gap between a position query and the follow-up account
    // query so post-trade cash/position updates are not dropped.
    std::chrono::steady_clock::time_point next_refresh_query{};
    bool td_front_connected = false;
    bool td_login_in_flight = false;
    bool td_session_active = false;
    std::chrono::steady_clock::time_point last_td_login_attempt{};
    std::chrono::milliseconds td_login_retry_delay{2000};

    void emit(const json& value) {
        std::lock_guard<std::recursive_mutex> lock(mutex);
        if (callback == nullptr) {
            return;
        }
        const std::string text = value.dump();
        callback(user, text.c_str());
    }

    void finish_service(int request_id, CThostFtdcRspInfoField* rsp,
                        const json& result) {
        const auto found = service_requests.find(request_id);
        if (found == service_requests.end()) {
            return;
        }
        const std::string rid = found->second;
        service_requests.erase(found);
        service_accum.erase(request_id);
        emit({{"type", "service"},
              {"rid", rid},
              {"ok", rsp == nullptr || rsp->ErrorID == 0},
              {"result", result},
              {"error", rsp == nullptr ? std::string{} : text(rsp->ErrorMsg)}});
    }

    void reject_service(int request_id, const std::string& rid,
                        const std::string& message) {
        service_requests.erase(request_id);
        service_accum.erase(request_id);
        emit({{"type", "service"},
              {"rid", rid},
              {"ok", false},
              {"result", json::object()},
              {"error", message}});
    }

    void emit_error(const std::string& message) {
        emit({{"type", "error"}, {"error", message}});
    }

    json trade_payload() const {
        json user = json::object();
        user["accounts"] = {{"CNY", account}};
        user["orders"] = orders;
        user["trades"] = trades;
        user["positions"] = positions;
        json data = json::object();
        data["trade"][config.user_id]["user"] = user;
        return data;
    }

    json order_json(const CThostFtdcOrderField& order) const {
        const std::string symbol = full_symbol(text(order.ExchangeID), text(order.InstrumentID));
        const std::string rid = text(order.OrderRef);
        const int64_t insert_ns =
            ctp_datetime_ns(order.InsertDate, order.InsertTime, order.TradingDay);
        return {{"order_id", rid},
                {"instrument_id", symbol},
                {"exchange_id", text(order.ExchangeID)},
                {"exchange_order_id", text(order.OrderSysID)},
                {"direction", direction(order.Direction)},
                {"offset", offset(order.CombOffsetFlag[0])},
                {"price_type", order.OrderPriceType == THOST_FTDC_OPT_AnyPrice ? "ANY" : "LIMIT"},
                {"limit_price", nullable_price(order.LimitPrice)},
                {"volume_orign", order.VolumeTotalOriginal},
                {"volume_left", order.VolumeTotalOriginal - order.VolumeTraded},
                {"status", order_status(order.OrderStatus)},
                {"is_dead", order_dead(order.OrderStatus)},
                {"is_error", false},
                {"last_msg", text(order.StatusMsg)},
                {"order_type", "TRADE"},
                {"advanced", "NONE"},
                {"insert_date_time", insert_ns}};
    }

    json trade_json(const CThostFtdcTradeField& trade) const {
        const int64_t trade_ns =
            ctp_datetime_ns(trade.TradeDate, trade.TradeTime, trade.TradingDay);
        return {{"trade_id", text(trade.TradeID)},
                {"order_id", text(trade.OrderRef)},
                {"exchange_id", text(trade.ExchangeID)},
                {"exchange_trade_id", text(trade.TradeID)},
                {"instrument_id", full_symbol(text(trade.ExchangeID), text(trade.InstrumentID))},
                {"direction", direction(trade.Direction)},
                {"offset", offset(trade.OffsetFlag)},
                {"price", nullable_price(trade.Price)},
                {"volume", trade.Volume},
                {"trade_date_time", trade_ns}};
    }
};

class MdSpi final : public CThostFtdcMdSpi {
public:
    explicit MdSpi(TqCtpBridge* bridge) : bridge_(bridge) {}

    void OnFrontConnected() override {
        std::lock_guard<std::recursive_mutex> lock(bridge_->mutex);
        bridge_->emit({{"type", "md"}, {"kind", "connected"}, {"data", json::object()}});
        CThostFtdcReqUserLoginField request{};
        set_field(request.BrokerID, sizeof(request.BrokerID), bridge_->config.broker_id);
        set_field(request.UserID, sizeof(request.UserID), bridge_->config.user_id);
        set_field(request.Password, sizeof(request.Password), bridge_->config.password);
        bridge_->md_api->ReqUserLogin(&request, ++bridge_->request_id);
    }

    void OnFrontDisconnected(int reason) override {
        std::lock_guard<std::recursive_mutex> lock(bridge_->mutex);
        bridge_->md_logged_in = false;
        bridge_->emit({{"type", "md"}, {"kind", "disconnected"}, {"error", reason}});
    }

    void OnRspUserLogin(CThostFtdcRspUserLoginField*,
                        CThostFtdcRspInfoField* info,
                        int,
                        bool) override {
        std::lock_guard<std::recursive_mutex> lock(bridge_->mutex);
        if (info != nullptr && info->ErrorID != 0) {
            bridge_->emit({{"type", "md"}, {"kind", "error"}, {"error", text(info->ErrorMsg)}});
            return;
        }
        bridge_->md_logged_in = true;
        bridge_->emit({{"type", "md"}, {"kind", "login"}, {"data", json::object()}});
        for (const auto& symbol : bridge_->symbols) {
            const std::string value = split_instrument(symbol);
            char* values[] = {const_cast<char*>(value.c_str())};
            bridge_->md_api->SubscribeMarketData(values, 1);
        }
    }

    void OnRtnDepthMarketData(CThostFtdcDepthMarketDataField* depth) override {
        std::lock_guard<std::recursive_mutex> lock(bridge_->mutex);
        if (depth == nullptr) {
            return;
        }
        const std::string symbol = resolve_subscribed_symbol(
            bridge_->symbols, text(depth->ExchangeID), text(depth->InstrumentID));
        json quote = {
            {"instrument_id", symbol},
            {"datetime", text(depth->TradingDay) + " " + text(depth->UpdateTime)},
            {"last_price", nullable_price(depth->LastPrice)},
            {"highest", nullable_price(depth->HighestPrice)},
            {"lowest", nullable_price(depth->LowestPrice)},
            {"open", nullable_price(depth->OpenPrice)},
            {"close", nullable_price(depth->ClosePrice)},
            {"pre_close", nullable_price(depth->PreClosePrice)},
            {"pre_settlement", nullable_price(depth->PreSettlementPrice)},
            {"average", nullable_price(depth->AveragePrice)},
            {"turnover", nullable_price(depth->Turnover)},
            {"open_interest", nullable_price(depth->OpenInterest)},
            {"volume", depth->Volume},
            {"upper_limit", nullable_price(depth->UpperLimitPrice)},
            {"lower_limit", nullable_price(depth->LowerLimitPrice)},
            {"bid_price1", nullable_price(depth->BidPrice1)},
            {"ask_price1", nullable_price(depth->AskPrice1)},
            {"bid_volume1", depth->BidVolume1},
            {"ask_volume1", depth->AskVolume1},
        };
        bridge_->emit({{"type", "md"},
                       {"kind", "diff"},
                       {"data", {{"quotes", {{symbol, quote}}}}}});
    }

private:
    TqCtpBridge* bridge_;
};

class TdSpi final : public CThostFtdcTraderSpi {
public:
    explicit TdSpi(TqCtpBridge* bridge) : bridge_(bridge) {}

    void begin_connect_auth() {
        if (bridge_->td_api == nullptr || bridge_->td_login_in_flight) {
            return;
        }
        bridge_->td_login_in_flight = true;
        bridge_->last_td_login_attempt = std::chrono::steady_clock::now();
        if (!bridge_->config.auth_code.empty()) {
            CThostFtdcReqAuthenticateField request{};
            set_field(request.BrokerID, sizeof(request.BrokerID), bridge_->config.broker_id);
            set_field(request.UserID, sizeof(request.UserID), bridge_->config.user_id);
            set_field(request.AuthCode, sizeof(request.AuthCode), bridge_->config.auth_code);
            set_field(request.AppID, sizeof(request.AppID), bridge_->config.app_id);
            bridge_->td_api->ReqAuthenticate(&request, ++bridge_->request_id);
        } else {
            login();
        }
    }

    void send_login_request() {
        bridge_->td_login_in_flight = true;
        bridge_->last_td_login_attempt = std::chrono::steady_clock::now();
        login();
    }

    void OnFrontConnected() override {
        std::lock_guard<std::recursive_mutex> lock(bridge_->mutex);
        bridge_->td_front_connected = true;
        bridge_->td_login_in_flight = false;
        bridge_->td_session_active = false;
        bridge_->td_logged_in = false;
        bridge_->td_login_retry_delay = std::chrono::milliseconds(2000);
        bridge_->emit({{"type", "td"}, {"kind", "connected"}, {"data", json::object()}});
        begin_connect_auth();
    }

    void OnFrontDisconnected(int reason) override {
        std::lock_guard<std::recursive_mutex> lock(bridge_->mutex);
        bridge_->td_front_connected = false;
        bridge_->td_login_in_flight = false;
        bridge_->td_session_active = false;
        bridge_->td_logged_in = false;
        bridge_->emit({{"type", "td"}, {"kind", "disconnected"}, {"error", reason}});
    }

    void OnRspAuthenticate(CThostFtdcRspAuthenticateField*,
                           CThostFtdcRspInfoField* info,
                           int,
                           bool) override {
        std::lock_guard<std::recursive_mutex> lock(bridge_->mutex);
        bridge_->td_login_in_flight = false;
        if (info != nullptr && info->ErrorID != 0) {
            bridge_->emit({{"type", "td"}, {"kind", "error"}, {"error", text(info->ErrorMsg)}});
            return;
        }
        send_login_request();
    }

    void OnRspError(CThostFtdcRspInfoField* info, int request_id, bool) override {
        std::lock_guard<std::recursive_mutex> lock(bridge_->mutex);
        bridge_->emit({{"type", "td"},
                       {"kind", "error"},
                       {"data",
                        {{"error", info == nullptr ? "unknown CTP error" : text(info->ErrorMsg)},
                         {"error_id", info == nullptr ? 0 : info->ErrorID},
                         {"request_id", request_id}}}});
    }

    void OnRspUserLogin(CThostFtdcRspUserLoginField* login,
                        CThostFtdcRspInfoField* info,
                        int,
                        bool) override {
        std::lock_guard<std::recursive_mutex> lock(bridge_->mutex);
        bridge_->td_login_in_flight = false;
        if (info != nullptr && info->ErrorID != 0) {
            bridge_->td_session_active = false;
            bridge_->emit({{"type", "td"}, {"kind", "error"}, {"error", text(info->ErrorMsg)}});
            return;
        }
        bridge_->td_session_active = true;
        bridge_->td_login_retry_delay = std::chrono::milliseconds(2000);
        if (login != nullptr) {
            bridge_->front_id = std::to_string(login->FrontID);
            bridge_->session_id = login->SessionID;
        }
        bridge_->settlement_confirmed = false;
        CThostFtdcSettlementInfoConfirmField request{};
        set_field(request.BrokerID, sizeof(request.BrokerID), bridge_->config.broker_id);
        set_field(request.InvestorID, sizeof(request.InvestorID), bridge_->config.user_id);
        bridge_->td_api->ReqSettlementInfoConfirm(&request, ++bridge_->request_id);
    }

    json confirm_fields(const CThostFtdcSettlementInfoConfirmField* confirm) const {
        json result = json::object();
        if (confirm != nullptr) {
            result["broker_id"] = text(confirm->BrokerID);
            result["investor_id"] = text(confirm->InvestorID);
            result["confirm_date"] = text(confirm->ConfirmDate);
            result["confirm_time"] = text(confirm->ConfirmTime);
            result["settlement_id"] = confirm->SettlementID;
            result["account_id"] = text(confirm->AccountID);
            result["currency"] = text(confirm->CurrencyID);
        }
        return result;
    }

    void OnRspSettlementInfoConfirm(CThostFtdcSettlementInfoConfirmField* confirm,
                                    CThostFtdcRspInfoField* info,
                                    int request_id,
                                    bool) override {
        std::lock_guard<std::recursive_mutex> lock(bridge_->mutex);
        const bool ok = info == nullptr || info->ErrorID == 0;
        json fields = confirm_fields(confirm);
        fields["confirmed"] = ok;
        if (ok) {
            bridge_->settlement_confirmed = true;
        }
        // Explicit `settlement.confirm` RPCs carry a service request id and
        // must complete that waiter instead of re-running login/snapshot.
        if (bridge_->service_requests.count(request_id) != 0) {
            bridge_->finish_service(request_id, info, fields);
            return;
        }
        if (!ok) {
            bridge_->td_session_active = false;
            bridge_->emit({{"type", "td"}, {"kind", "error"}, {"error", text(info->ErrorMsg)}});
            return;
        }
        // Every CTP login (including overnight reconnect) automatically
        // confirms the current day's settlement statement, then marks TD
        // logged in and refreshes the full account/order/position snapshot.
        if (bridge_->td_logged_in.exchange(true)) {
            return;
        }
        bridge_->emit({{"type", "td"}, {"kind", "login"}, {"data", json::object()}});
        query_snapshot();
    }

    void OnRspQrySettlementInfo(CThostFtdcSettlementInfoField* info,
                                CThostFtdcRspInfoField* rsp,
                                int request_id,
                                bool last) override {
        std::lock_guard<std::recursive_mutex> lock(bridge_->mutex);
        if (info != nullptr) {
            // Accumulate raw GB18030 bytes across CTP fragments; a multibyte
            // character may be split across Content chunks, so decode once.
            bridge_->settlement_text.append(
                info->Content, ::strnlen(info->Content, sizeof(info->Content)));
            if (!bridge_->settlement_meta.is_object()) {
                bridge_->settlement_meta = json::object();
            }
            auto merge_text = [&](const char* key, const char* value) {
                const std::string converted = text(value);
                if (!converted.empty()) {
                    bridge_->settlement_meta[key] = converted;
                }
            };
            merge_text("trading_day", info->TradingDay);
            merge_text("broker_id", info->BrokerID);
            merge_text("investor_id", info->InvestorID);
            merge_text("account_id", info->AccountID);
            merge_text("currency", info->CurrencyID);
            if (info->SettlementID > 0) {
                bridge_->settlement_meta["settlement_id"] = info->SettlementID;
            }
        }
        if (last) {
            json result = bridge_->settlement_meta.is_object()
                              ? bridge_->settlement_meta
                              : json::object();
            const std::string& raw = bridge_->settlement_text;
            result["content"] =
                valid_utf8(raw) ? raw : gb18030_to_utf8(raw.data(), raw.size());
            bridge_->finish_service(request_id, rsp, result);
            bridge_->settlement_text.clear();
            bridge_->settlement_meta = json::object();
        }
    }

    void OnRspQrySettlementInfoConfirm(CThostFtdcSettlementInfoConfirmField* confirm,
                                       CThostFtdcRspInfoField* rsp,
                                       int request_id,
                                       bool last) override {
        std::lock_guard<std::recursive_mutex> lock(bridge_->mutex);
        if (!last) {
            return;
        }
        const bool ok = rsp == nullptr || rsp->ErrorID == 0;
        const bool has_record =
            confirm != nullptr &&
            (confirm->ConfirmDate[0] != '\0' || confirm->SettlementID > 0);
        bridge_->settlement_confirmed = ok && has_record;
        json result = confirm_fields(confirm);
        result["confirmed"] = bridge_->settlement_confirmed;
        bridge_->finish_service(request_id, rsp, result);
    }

    void OnRspQryTradingAccount(CThostFtdcTradingAccountField* account,
                                CThostFtdcRspInfoField* info,
                                int request_id,
                                bool last) override {
        std::lock_guard<std::recursive_mutex> lock(bridge_->mutex);
        const bool ok = info == nullptr || info->ErrorID == 0;
        if (bridge_->account_refresh_request != 0 &&
            request_id == bridge_->account_refresh_request) {
            if (account != nullptr && ok) {
                bridge_->account_refresh = account_fields(*account);
            }
            if (!last) {
                return;
            }
            bridge_->account_refresh_request = 0;
            bridge_->account_refresh_in_flight = false;
            if (!ok || bridge_->account_refresh.empty()) {
                return;
            }
            bridge_->account = bridge_->account_refresh;
            bridge_->last_account_refresh = std::chrono::steady_clock::now();
            json data = json::object();
            data["trade"][bridge_->config.user_id]["user"]["accounts"] = {
                {"CNY", bridge_->account}};
            bridge_->emit({{"type", "td"}, {"kind", "diff"}, {"data", data}});
            return;
        }
        if (account != nullptr && ok) {
            bridge_->account = account_fields(*account);
        }
        finish("account", last);
    }

    void OnRspQryInvestorPosition(CThostFtdcInvestorPositionField* position,
                                  CThostFtdcRspInfoField* info,
                                  int request_id,
                                  bool last) override {
        std::lock_guard<std::recursive_mutex> lock(bridge_->mutex);
        const bool ok = info == nullptr || info->ErrorID == 0;
        if (bridge_->position_refresh_request != 0 &&
            request_id == bridge_->position_refresh_request) {
            if (position != nullptr && ok && position->Position > 0) {
                const std::string symbol =
                    full_symbol(text(position->ExchangeID), text(position->InstrumentID));
                auto& item = bridge_->position_refresh[symbol];
                if (!item.is_object()) {
                    item = zero_position_fields(symbol);
                }
                merge_position_record(item, *position);
            }
            if (!last) {
                return;
            }
            bridge_->position_refresh_request = 0;
            bridge_->position_refresh_in_flight = false;
            if (!ok) {
                return;
            }
            for (auto& entry : bridge_->position_refresh.items()) {
                finalize_position(entry.value());
            }
            json diff_positions = bridge_->position_refresh;
            for (auto& entry : bridge_->positions.items()) {
                if (diff_positions.find(entry.key()) == diff_positions.end()) {
                    diff_positions[entry.key()] = zero_position_fields(entry.key());
                }
            }
            bridge_->positions = bridge_->position_refresh;
            json data = json::object();
            data["trade"][bridge_->config.user_id]["user"]["positions"] = diff_positions;
            bridge_->emit({{"type", "td"}, {"kind", "diff"}, {"data", data}});
            return;
        }
        if (position != nullptr && ok && position->Position > 0) {
            const std::string symbol =
                full_symbol(text(position->ExchangeID), text(position->InstrumentID));
            auto& item = bridge_->positions[symbol];
            if (!item.is_object()) {
                item = zero_position_fields(symbol);
            }
            merge_position_record(item, *position);
        }
        if (last) {
            for (auto& entry : bridge_->positions.items()) {
                finalize_position(entry.value());
            }
        }
        finish("positions", last);
    }

    void OnRspQryOrder(CThostFtdcOrderField* order,
                       CThostFtdcRspInfoField*,
                       int,
                       bool last) override {
        std::lock_guard<std::recursive_mutex> lock(bridge_->mutex);
        if (order != nullptr) {
            const std::string rid = text(order->OrderRef);
            bridge_->cached_orders[rid] = *order;
            bridge_->orders[rid] = bridge_->order_json(*order);
        }
        finish("orders", last);
    }

    void OnRspQryTrade(CThostFtdcTradeField* trade,
                       CThostFtdcRspInfoField*,
                       int,
                       bool last) override {
        std::lock_guard<std::recursive_mutex> lock(bridge_->mutex);
        if (trade != nullptr) {
            bridge_->trades[text(trade->TradeID)] = bridge_->trade_json(*trade);
        }
        finish("trades", last);
    }

    void OnRtnOrder(CThostFtdcOrderField* order) override {
        std::lock_guard<std::recursive_mutex> lock(bridge_->mutex);
        if (order == nullptr) {
            return;
        }
        const std::string rid = text(order->OrderRef);
        bridge_->cached_orders[rid] = *order;
        bridge_->orders[rid] = bridge_->order_json(*order);
        const bool ack_order = bridge_->pending_acks.take_order_ack(rid);
        const bool ack_cancel = bridge_->pending_acks.take_cancel_ack(rid);
        json data = json::object();
        data["trade"][bridge_->config.user_id]["user"]["orders"][rid] = bridge_->orders[rid];
        bridge_->emit({{"type", "td"}, {"kind", "diff"}, {"data", data}});
        bridge_->account_refresh_requested.store(true);
        if (order_dead(order->OrderStatus)) {
            bridge_->positions_refresh_requested.store(true);
        }
        if (ack_order) {
            const bool success = tqsdk::ctp::order_insert_ack_success(order->OrderStatus);
            bridge_->emit({{"type", "ack"},
                           {"rid", rid},
                           {"success", success},
                           {"order_id", rid},
                           {"error_msg", success ? std::string{} : text(order->StatusMsg)}});
        }
        if (ack_cancel) {
            bridge_->emit({{"type", "ack"},
                           {"rid", rid},
                           {"success", true},
                           {"order_id", rid},
                           {"error_msg", std::string{}}});
        }
    }

    void OnRtnTrade(CThostFtdcTradeField* trade) override {
        std::lock_guard<std::recursive_mutex> lock(bridge_->mutex);
        if (trade == nullptr) {
            return;
        }
        const std::string id = text(trade->TradeID);
        bridge_->trades[id] = bridge_->trade_json(*trade);
        json data = json::object();
        data["trade"][bridge_->config.user_id]["user"]["trades"][id] = bridge_->trades[id];
        bridge_->emit({{"type", "td"}, {"kind", "diff"}, {"data", data}});
        // CTP has no position/account push callback; refresh both after fills
        // so the node/UI receives updated quantities, costs and cash without
        // waiting for the next login snapshot.
        bridge_->positions_refresh_requested.store(true);
        bridge_->account_refresh_requested.store(true);
    }

    void OnRspOrderInsert(CThostFtdcInputOrderField* input,
                          CThostFtdcRspInfoField* info,
                          int request_id,
                          bool) override {
        std::lock_guard<std::recursive_mutex> lock(bridge_->mutex);
        std::string rid = input == nullptr ? std::string{} : text(input->OrderRef);
        rid = bridge_->pending_acks.resolve_insert_rid(rid, request_id);
        if (rid.empty()) {
            return;
        }
        if (!bridge_->pending_acks.take_order_ack(rid)) {
            return;
        }
        bridge_->emit({{"type", "ack"},
                       {"rid", rid},
                       {"success", info == nullptr || info->ErrorID == 0},
                       {"order_id", rid},
                       {"error_msg", info == nullptr ? std::string{} : text(info->ErrorMsg)}});
    }

    void OnErrRtnOrderInsert(CThostFtdcInputOrderField* input,
                             CThostFtdcRspInfoField* info) override {
        std::lock_guard<std::recursive_mutex> lock(bridge_->mutex);
        std::string rid = input == nullptr ? std::string{} : text(input->OrderRef);
        if (rid.empty()) {
            rid = bridge_->pending_acks.last_order_rid;
        }
        if (rid.empty() || !bridge_->pending_acks.take_order_ack(rid)) {
            return;
        }
        bridge_->emit({{"type", "ack"},
                       {"rid", rid},
                       {"success", false},
                       {"order_id", rid},
                       {"error_msg", info == nullptr ? std::string{} : text(info->ErrorMsg)}});
    }

    void OnRspOrderAction(CThostFtdcInputOrderActionField* action,
                          CThostFtdcRspInfoField* info,
                          int,
                          bool) override {
        std::lock_guard<std::recursive_mutex> lock(bridge_->mutex);
        const std::string rid = action == nullptr ? std::string{} : text(action->OrderRef);
        if (!bridge_->pending_acks.take_cancel_ack(rid)) {
            return;
        }
        bridge_->emit({{"type", "ack"},
                       {"rid", rid},
                       {"success", info == nullptr || info->ErrorID == 0},
                       {"order_id", rid},
                       {"error_msg", info == nullptr ? std::string{} : text(info->ErrorMsg)}});
    }

    void OnErrRtnOrderAction(CThostFtdcOrderActionField* action,
                             CThostFtdcRspInfoField* info) override {
        std::lock_guard<std::recursive_mutex> lock(bridge_->mutex);
        const std::string rid = action == nullptr ? std::string{} : text(action->OrderRef);
        if (!bridge_->pending_acks.take_cancel_ack(rid)) {
            return;
        }
        bridge_->emit({{"type", "ack"},
                       {"rid", rid},
                       {"success", false},
                       {"order_id", rid},
                       {"error_msg", info == nullptr ? std::string{} : text(info->ErrorMsg)}});
    }

    void OnRspQryContractBank(CThostFtdcContractBankField* bank,
                              CThostFtdcRspInfoField* info,
                              int request_id,
                              bool last) override {
        std::lock_guard<std::recursive_mutex> lock(bridge_->mutex);
        if (bridge_->service_requests.count(request_id) == 0) {
            return;
        }
        auto& accum = bridge_->service_accum[request_id];
        if (!accum.contains("banks") || !accum["banks"].is_array()) {
            accum["banks"] = json::array();
        }
        if (bank != nullptr) {
            accum["banks"].push_back({
                {"bank_id", text(bank->BankID)},
                {"bank_branch_id", text(bank->BankBrchID)},
                {"bank_name", text(bank->BankName)},
            });
        }
        if (!last) {
            return;
        }
        const std::string kind = accum.value("kind", "banks");
        json result;
        if (kind == "registration") {
            result = {
                {"bank_id", accum.value("bank_id", std::string{})},
                {"registered", !accum["banks"].empty()},
                {"banks", accum["banks"]},
            };
        } else {
            result = {{"banks", accum["banks"]}};
        }
        bridge_->finish_service(request_id, info, result);
    }

    void OnRspQryTransferBank(CThostFtdcTransferBankField* bank,
                              CThostFtdcRspInfoField* info,
                              int request_id,
                              bool last) override {
        std::lock_guard<std::recursive_mutex> lock(bridge_->mutex);
        if (bridge_->service_requests.count(request_id) == 0) {
            return;
        }
        auto& accum = bridge_->service_accum[request_id];
        if (!accum.contains("banks") || !accum["banks"].is_array()) {
            accum["banks"] = json::array();
        }
        if (bank != nullptr) {
            accum["banks"].push_back({
                {"bank_id", text(bank->BankID)},
                {"bank_branch_id", text(bank->BankBrchID)},
                {"bank_name", text(bank->BankName)},
                {"active", bank->IsActive != 0},
            });
        }
        if (!last) {
            return;
        }
        const std::string kind = accum.value("kind", "banks");
        json result;
        if (kind == "registration") {
            result = {
                {"bank_id", accum.value("bank_id", std::string{})},
                {"registered", !accum["banks"].empty()},
                {"banks", accum["banks"]},
            };
        } else {
            result = {{"banks", accum["banks"]}};
        }
        bridge_->finish_service(request_id, info, result);
    }

    void OnRspQryTransferSerial(CThostFtdcTransferSerialField* serial,
                                CThostFtdcRspInfoField* info,
                                int request_id,
                                bool last) override {
        std::lock_guard<std::recursive_mutex> lock(bridge_->mutex);
        if (bridge_->service_requests.count(request_id) == 0) {
            return;
        }
        auto& accum = bridge_->service_accum[request_id];
        if (!accum.contains("transfers") || !accum["transfers"].is_array()) {
            accum["transfers"] = json::array();
        }
        if (serial != nullptr) {
            accum["transfers"].push_back({
                {"plate_serial", serial->PlateSerial},
                {"trade_date", text(serial->TradeDate)},
                {"trading_day", text(serial->TradingDay)},
                {"trade_time", text(serial->TradeTime)},
                {"trade_code", text(serial->TradeCode)},
                {"bank_id", text(serial->BankID)},
                {"bank_branch_id", text(serial->BankBranchID)},
                {"bank_account", text(serial->BankAccount)},
                {"bank_serial", text(serial->BankSerial)},
                {"account_id", text(serial->AccountID)},
                {"future_serial", serial->FutureSerial},
                {"currency_id", text(serial->CurrencyID)},
                {"trade_amount", serial->TradeAmount},
                {"cust_fee", serial->CustFee},
                {"broker_fee", serial->BrokerFee},
                {"availability_flag", std::string(1, serial->AvailabilityFlag)},
                {"error_id", serial->ErrorID},
                {"error_msg", text(serial->ErrorMsg)},
            });
        }
        if (!last) {
            return;
        }
        json result = {
            {"bank_id", accum.value("bank_id", std::string{})},
            {"transfers", accum["transfers"]},
        };
        bridge_->finish_service(request_id, info, result);
    }

    void OnRspFromBankToFutureByFuture(CThostFtdcReqTransferField* req,
                                       CThostFtdcRspInfoField* info,
                                       int request_id,
                                       bool last) override {
        finish_transfer_rsp(req, info, request_id, last, "bank_to_future");
    }

    void OnRspFromFutureToBankByFuture(CThostFtdcReqTransferField* req,
                                       CThostFtdcRspInfoField* info,
                                       int request_id,
                                       bool last) override {
        finish_transfer_rsp(req, info, request_id, last, "future_to_bank");
    }

    void OnRtnFromBankToFutureByFuture(CThostFtdcRspTransferField* rsp) override {
        finish_transfer_rtn(rsp, "bank_to_future");
    }

    void OnRtnFromFutureToBankByFuture(CThostFtdcRspTransferField* rsp) override {
        finish_transfer_rtn(rsp, "future_to_bank");
    }

    void OnErrRtnBankToFutureByFuture(CThostFtdcReqTransferField* req,
                                      CThostFtdcRspInfoField* info) override {
        finish_transfer_err(req, info, "bank_to_future");
    }

    void OnErrRtnFutureToBankByFuture(CThostFtdcReqTransferField* req,
                                      CThostFtdcRspInfoField* info) override {
        finish_transfer_err(req, info, "future_to_bank");
    }

    void OnRspQueryBankAccountMoneyByFuture(CThostFtdcReqQueryAccountField* req,
                                             CThostFtdcRspInfoField* info,
                                             int request_id,
                                             bool last) override {
        std::lock_guard<std::recursive_mutex> lock(bridge_->mutex);
        if (bridge_->service_requests.count(request_id) == 0) {
            return;
        }
        if (info != nullptr && info->ErrorID != 0) {
            auto& accum = bridge_->service_accum[request_id];
            json result = {
                {"bank_id", accum.value("bank_id", std::string{})},
                {"bank_branch_id", accum.value("bank_branch_id", std::string{})},
                {"bank_account", req == nullptr ? std::string{} : text(req->BankAccount)},
                {"currency_id", accum.value("currency_id", std::string{"CNY"})},
                {"error_id", info->ErrorID},
                {"error_msg", text(info->ErrorMsg)},
            };
            bridge_->finish_service(request_id, info, result);
        }
    }

    void OnRtnQueryBankBalanceByFuture(
        CThostFtdcNotifyQueryAccountField* notify) override {
        std::lock_guard<std::recursive_mutex> lock(bridge_->mutex);
        if (notify == nullptr ||
            bridge_->service_requests.count(notify->RequestID) == 0) {
            return;
        }
        json result = {
            {"bank_id", text(notify->BankID)},
            {"bank_branch_id", text(notify->BankBranchID)},
            {"bank_account", text(notify->BankAccount)},
            {"currency_id", text(notify->CurrencyID)},
            {"balance", notify->BankUseAmount},
            {"available", notify->BankUseAmount},
            {"fetchable", notify->BankFetchAmount},
            {"error_id", notify->ErrorID},
            {"error_msg", text(notify->ErrorMsg)},
        };
        CThostFtdcRspInfoField info{};
        info.ErrorID = notify->ErrorID;
        set_field(info.ErrorMsg, sizeof(info.ErrorMsg), text(notify->ErrorMsg));
        bridge_->finish_service(notify->RequestID, &info, result);
    }

    void OnErrRtnQueryBankBalanceByFuture(CThostFtdcReqQueryAccountField* req,
                                          CThostFtdcRspInfoField* info) override {
        std::lock_guard<std::recursive_mutex> lock(bridge_->mutex);
        if (req == nullptr || bridge_->service_requests.count(req->RequestID) == 0) {
            return;
        }
        auto& accum = bridge_->service_accum[req->RequestID];
        json result = {
            {"bank_id", accum.value("bank_id", std::string{})},
            {"bank_branch_id", accum.value("bank_branch_id", std::string{})},
            {"bank_account", text(req->BankAccount)},
            {"currency_id", accum.value("currency_id", std::string{"CNY"})},
            {"error_id", info == nullptr ? 0 : info->ErrorID},
            {"error_msg", info == nullptr ? std::string{} : text(info->ErrorMsg)},
        };
        bridge_->finish_service(req->RequestID, info, result);
    }

public:
    void request_snapshot() {
        query_snapshot();
    }

    void request_position_refresh() {
        std::lock_guard<std::recursive_mutex> lock(bridge_->mutex);
        if (bridge_->td_api == nullptr || bridge_->position_refresh_in_flight ||
            !bridge_->pending_queries.empty()) {
            return;
        }
        bridge_->position_refresh = json::object();
        CThostFtdcQryInvestorPositionField position{};
        set_field(position.BrokerID, sizeof(position.BrokerID), bridge_->config.broker_id);
        set_field(position.InvestorID, sizeof(position.InvestorID), bridge_->config.user_id);
        const int request = ++bridge_->request_id;
        bridge_->position_refresh_request = request;
        bridge_->position_refresh_in_flight = true;
        bridge_->last_position_refresh = std::chrono::steady_clock::now();
        const int result = bridge_->td_api->ReqQryInvestorPosition(&position, request);
        if (result != 0) {
            bridge_->position_refresh_request = 0;
            bridge_->position_refresh_in_flight = false;
        }
    }

    void request_account_refresh() {
        std::lock_guard<std::recursive_mutex> lock(bridge_->mutex);
        if (bridge_->td_api == nullptr || bridge_->account_refresh_in_flight ||
            !bridge_->pending_queries.empty()) {
            return;
        }
        bridge_->account_refresh = json::object();
        CThostFtdcQryTradingAccountField account{};
        set_field(account.BrokerID, sizeof(account.BrokerID), bridge_->config.broker_id);
        set_field(account.InvestorID, sizeof(account.InvestorID), bridge_->config.user_id);
        const int request = ++bridge_->request_id;
        bridge_->account_refresh_request = request;
        bridge_->account_refresh_in_flight = true;
        bridge_->last_account_refresh = std::chrono::steady_clock::now();
        const int result = bridge_->td_api->ReqQryTradingAccount(&account, request);
        if (result != 0) {
            bridge_->account_refresh_request = 0;
            bridge_->account_refresh_in_flight = false;
        }
    }

    void retry_login() {
        std::lock_guard<std::recursive_mutex> lock(bridge_->mutex);
        if (!bridge_->td_front_connected || bridge_->td_session_active ||
            bridge_->td_login_in_flight || bridge_->td_logged_in.load()) {
            return;
        }
        begin_connect_auth();
    }

private:
    void finish_transfer_rsp(CThostFtdcReqTransferField* req,
                             CThostFtdcRspInfoField* info,
                             int request_id,
                             bool last,
                             const char* direction) {
        std::lock_guard<std::recursive_mutex> lock(bridge_->mutex);
        if (bridge_->service_requests.count(request_id) == 0) {
            return;
        }
        const bool ok = info == nullptr || info->ErrorID == 0;
        if (!last && ok) {
            return;
        }
        json result = transfer_request_result(req, direction);
        result["error_id"] = info == nullptr ? 0 : info->ErrorID;
        result["error_msg"] = info == nullptr ? std::string{} : text(info->ErrorMsg);
        bridge_->finish_service(request_id, info, result);
    }

    void finish_transfer_rtn(CThostFtdcRspTransferField* rsp,
                             const char* direction) {
        std::lock_guard<std::recursive_mutex> lock(bridge_->mutex);
        if (rsp == nullptr || bridge_->service_requests.count(rsp->RequestID) == 0) {
            return;
        }
        json result = transfer_response_result(rsp, direction);
        CThostFtdcRspInfoField info{};
        info.ErrorID = rsp->ErrorID;
        set_field(info.ErrorMsg, sizeof(info.ErrorMsg), text(rsp->ErrorMsg));
        bridge_->finish_service(rsp->RequestID, &info, result);
    }

    void finish_transfer_err(CThostFtdcReqTransferField* req,
                             CThostFtdcRspInfoField* info,
                             const char* direction) {
        std::lock_guard<std::recursive_mutex> lock(bridge_->mutex);
        const int request_id = req == nullptr ? 0 : req->RequestID;
        if (request_id == 0 || bridge_->service_requests.count(request_id) == 0) {
            return;
        }
        json result = transfer_request_result(req, direction);
        result["error_id"] = info == nullptr ? 0 : info->ErrorID;
        result["error_msg"] = info == nullptr ? std::string{} : text(info->ErrorMsg);
        bridge_->finish_service(request_id, info, result);
    }

    void login() {
        CThostFtdcReqUserLoginField request{};
        set_field(request.BrokerID, sizeof(request.BrokerID), bridge_->config.broker_id);
        set_field(request.UserID, sizeof(request.UserID), bridge_->config.user_id);
        set_field(request.Password, sizeof(request.Password), bridge_->config.password);
        bridge_->td_api->ReqUserLogin(&request, ++bridge_->request_id);
    }

    void query_snapshot() {
        bridge_->pending_queries = {"account", "positions", "orders", "trades"};
        bridge_->account = json::object();
        bridge_->positions = json::object();
        bridge_->orders = json::object();
        bridge_->trades = json::object();
        send_next_query();
    }

    void report_query(const char* kind, int request, int result) {
        if (result == 0) {
            return;
        }
        if (result == -2) {
            bridge_->snapshot_retry = true;
        }
        bridge_->emit({{"type", "td"},
                       {"kind", "error"},
                       {"data",
                        {{"error", "ReqQry" + std::string(kind) + " rejected"},
                         {"request_id", request},
                         {"error_id", result}}}});
    }

    void send_next_query() {
        if (bridge_->pending_queries.count("account") != 0) {
            CThostFtdcQryTradingAccountField account{};
            set_field(account.BrokerID, sizeof(account.BrokerID), bridge_->config.broker_id);
            set_field(account.InvestorID, sizeof(account.InvestorID), bridge_->config.user_id);
            const int request = ++bridge_->request_id;
            report_query("TradingAccount", request,
                         bridge_->td_api->ReqQryTradingAccount(&account, request));
            return;
        }
        if (bridge_->pending_queries.count("positions") != 0) {
            CThostFtdcQryInvestorPositionField position{};
            set_field(position.BrokerID, sizeof(position.BrokerID), bridge_->config.broker_id);
            set_field(position.InvestorID, sizeof(position.InvestorID), bridge_->config.user_id);
            const int request = ++bridge_->request_id;
            report_query("InvestorPosition", request,
                         bridge_->td_api->ReqQryInvestorPosition(&position, request));
            return;
        }
        if (bridge_->pending_queries.count("orders") != 0) {
            CThostFtdcQryOrderField order{};
            set_field(order.BrokerID, sizeof(order.BrokerID), bridge_->config.broker_id);
            set_field(order.InvestorID, sizeof(order.InvestorID), bridge_->config.user_id);
            const int request = ++bridge_->request_id;
            report_query("Order", request, bridge_->td_api->ReqQryOrder(&order, request));
            return;
        }
        if (bridge_->pending_queries.count("trades") != 0) {
            CThostFtdcQryTradeField trade{};
            set_field(trade.BrokerID, sizeof(trade.BrokerID), bridge_->config.broker_id);
            set_field(trade.InvestorID, sizeof(trade.InvestorID), bridge_->config.user_id);
            const int request = ++bridge_->request_id;
            report_query("Trade", request, bridge_->td_api->ReqQryTrade(&trade, request));
        }
    }

    void finish(const char* kind, bool last) {
        if (!last) {
            return;
        }
        bridge_->pending_queries.erase(kind);
        if (bridge_->pending_queries.empty()) {
            const auto now = std::chrono::steady_clock::now();
            bridge_->last_position_refresh = now;
            bridge_->last_account_refresh = now;
            bridge_->positions_refresh_requested.store(false);
            bridge_->account_refresh_requested.store(false);
            bridge_->emit({{"type", "snapshot"},
                           {"ready", true},
                           {"data", bridge_->trade_payload()}});
        } else {
            send_next_query();
        }
    }

    TqCtpBridge* bridge_;
};

extern "C" TqCtpBridge* tq_ctp_create(const char* config_json) {
    if (config_json == nullptr) {
        return nullptr;
    }
    try {
        auto value = json::parse(config_json);
        auto* bridge = new TqCtpBridge();
        bridge->config = {value.value("broker_id", ""), value.value("user_id", ""),
                          value.value("password", ""), value.value("auth_code", ""),
                          value.value("app_id", ""), value.value("td_front", ""),
                          value.value("md_front", ""),
                          value.value("flow_path", "/tmp/tqsdk_ctp"),
                          value.value("enable_md", true),
                          value.value("enable_td", true),
                          value.value("order_interval_ms", 100)};
        return bridge;
    } catch (...) {
        return nullptr;
    }
}

extern "C" void tq_ctp_set_callback(TqCtpBridge* bridge,
                                     TqCtpEventCallback callback,
                                     void* user) {
    if (bridge == nullptr) {
        return;
    }
    std::lock_guard lock(bridge->mutex);
    bridge->callback = callback;
    bridge->user = user;
}

extern "C" int tq_ctp_start(TqCtpBridge* bridge) {
    if (bridge == nullptr || bridge->started.exchange(true)) {
        return bridge == nullptr ? -1 : 0;
    }
    if ((bridge->config.enable_md && bridge->config.md_front.empty()) ||
        (bridge->config.enable_td && bridge->config.td_front.empty())) {
        bridge->emit_error("CTP front is empty");
        bridge->started = false;
        return -1;
    }
    if (bridge->config.enable_md) {
        bridge->md_api = CThostFtdcMdApi::CreateFtdcMdApi(bridge->config.flow_path.c_str());
        if (bridge->md_api == nullptr) {
            bridge->emit_error("CreateFtdcMdApi failed");
            bridge->started = false;
            return -1;
        }
        bridge->md_spi = new MdSpi(bridge);
        bridge->md_api->RegisterSpi(bridge->md_spi);
        bridge->md_api->RegisterFront(const_cast<char*>(bridge->config.md_front.c_str()));
        bridge->md_api->Init();
    }

    if (bridge->config.enable_td) {
        bridge->td_api =
            CThostFtdcTraderApi::CreateFtdcTraderApi(bridge->config.flow_path.c_str());
        if (bridge->td_api == nullptr) {
            bridge->emit_error("CreateFtdcTraderApi failed");
            if (bridge->md_api != nullptr) {
                bridge->md_api->Release();
                bridge->md_api = nullptr;
            }
            bridge->started = false;
            return -1;
        }
        bridge->td_spi = new TdSpi(bridge);
        bridge->td_api->RegisterSpi(bridge->td_spi);
        bridge->td_api->SubscribePrivateTopic(THOST_TERT_QUICK);
        bridge->td_api->RegisterFront(const_cast<char*>(bridge->config.td_front.c_str()));
        bridge->td_api->Init();
        bridge->retry_thread = std::thread([bridge]() {
            while (bridge->started.load()) {
                std::this_thread::sleep_for(std::chrono::milliseconds(250));
                if (!bridge->started.load()) {
                    break;
                }
                std::lock_guard<std::recursive_mutex> lock(bridge->mutex);
                if (bridge->td_api == nullptr || bridge->td_spi == nullptr) {
                    continue;
                }
                const auto now = std::chrono::steady_clock::now();
                if (!bridge->td_logged_in.load()) {
                    const bool attempted =
                        bridge->last_td_login_attempt.time_since_epoch().count() != 0;
                    if (attempted && bridge->td_login_in_flight &&
                        now - bridge->last_td_login_attempt >= std::chrono::seconds(15)) {
                        bridge->td_login_in_flight = false;
                    }
                    if (attempted && bridge->td_session_active &&
                        now - bridge->last_td_login_attempt >= std::chrono::seconds(15)) {
                        bridge->td_session_active = false;
                        bridge->td_login_in_flight = false;
                    }
                    if (!bridge->td_login_in_flight && bridge->td_front_connected &&
                        !bridge->td_session_active &&
                        (!attempted ||
                         now - bridge->last_td_login_attempt >= bridge->td_login_retry_delay)) {
                        bridge->td_spi->retry_login();
                        const auto next = bridge->td_login_retry_delay * 2;
                        bridge->td_login_retry_delay =
                            next > std::chrono::milliseconds(30000)
                                ? std::chrono::milliseconds(30000)
                                : next;
                    }
                    continue;
                }
                bridge->td_login_retry_delay = std::chrono::milliseconds(2000);
                if (bridge->snapshot_retry.exchange(false)) {
                    bridge->td_spi->request_snapshot();
                    continue;
                }
                if (!bridge->pending_queries.empty()) {
                    continue;
                }
                if (bridge->position_refresh_in_flight &&
                    (bridge->last_position_refresh.time_since_epoch().count() == 0 ||
                     now - bridge->last_position_refresh >= std::chrono::seconds(30))) {
                    bridge->position_refresh_request = 0;
                    bridge->position_refresh_in_flight = false;
                }
                if (bridge->account_refresh_in_flight &&
                    (bridge->last_account_refresh.time_since_epoch().count() == 0 ||
                     now - bridge->last_account_refresh >= std::chrono::seconds(30))) {
                    bridge->account_refresh_request = 0;
                    bridge->account_refresh_in_flight = false;
                }
                if (bridge->position_refresh_in_flight || bridge->account_refresh_in_flight) {
                    continue;
                }
                if (now < bridge->next_refresh_query) {
                    continue;
                }
                const bool positions_periodic =
                    bridge->last_position_refresh.time_since_epoch().count() != 0 &&
                    now - bridge->last_position_refresh >= std::chrono::seconds(10);
                const bool account_periodic =
                    bridge->last_account_refresh.time_since_epoch().count() != 0 &&
                    now - bridge->last_account_refresh >= std::chrono::seconds(10);
                const bool want_positions =
                    bridge->positions_refresh_requested.load() || positions_periodic;
                const bool want_account =
                    bridge->account_refresh_requested.load() || account_periodic;
                if (want_positions) {
                    bridge->positions_refresh_requested.store(false);
                    bridge->td_spi->request_position_refresh();
                    if (!bridge->position_refresh_in_flight) {
                        bridge->positions_refresh_requested.store(true);
                        bridge->next_refresh_query = now + std::chrono::milliseconds(250);
                        continue;
                    }
                    // Keep account_refresh_requested pending; the next loop
                    // after this spacing window will issue the account query.
                    bridge->next_refresh_query = now + std::chrono::seconds(1);
                    continue;
                }
                if (want_account) {
                    bridge->account_refresh_requested.store(false);
                    bridge->td_spi->request_account_refresh();
                    if (!bridge->account_refresh_in_flight) {
                        bridge->account_refresh_requested.store(true);
                        bridge->next_refresh_query = now + std::chrono::milliseconds(250);
                        continue;
                    }
                    bridge->next_refresh_query = now + std::chrono::seconds(1);
                }
            }
        });
    }
    return 0;
}

extern "C" void tq_ctp_stop(TqCtpBridge* bridge) {
    if (bridge == nullptr) {
        return;
    }
    const bool was_started = bridge->started.exchange(false);
    if (bridge->retry_thread.joinable()) {
        bridge->retry_thread.join();
    }
    // Wait for any in-flight callback to finish, then detach the Rust sink
    // before releasing CTP APIs so late callbacks cannot touch freed memory.
    {
        std::lock_guard<std::recursive_mutex> lock(bridge->mutex);
        bridge->callback = nullptr;
        bridge->user = nullptr;
        bridge->service_requests.clear();
        bridge->service_accum.clear();
    }
    if (!was_started) {
        return;
    }
    if (bridge->md_api != nullptr) {
        bridge->md_api->Release();
        bridge->md_api = nullptr;
    }
    if (bridge->td_api != nullptr) {
        bridge->td_api->Release();
        bridge->td_api = nullptr;
    }
    delete bridge->md_spi;
    bridge->md_spi = nullptr;
    delete bridge->td_spi;
    bridge->td_spi = nullptr;
}

extern "C" void tq_ctp_destroy(TqCtpBridge* bridge) {
    if (bridge == nullptr) {
        return;
    }
    tq_ctp_stop(bridge);
    delete bridge;
}

extern "C" int tq_ctp_subscribe_quotes(TqCtpBridge* bridge, const char* symbols_json) {
    if (bridge == nullptr || symbols_json == nullptr || !bridge->started.load()) {
        return -1;
    }
    try {
        const auto value = json::parse(symbols_json);
        std::vector<std::string> requested;
        if (value.is_string()) {
            requested.push_back(value.get<std::string>());
        } else if (value.is_array()) {
            requested = value.get<std::vector<std::string>>();
        }
        std::vector<std::string> added;
        {
            std::lock_guard<std::recursive_mutex> lock(bridge->mutex);
            for (const auto& symbol : requested) {
                if (bridge->symbols.insert(symbol).second) {
                    added.push_back(symbol);
                }
            }
        }
        if (bridge->md_logged_in.load() && bridge->md_api != nullptr) {
            for (const auto& symbol : added) {
                const std::string instrument = split_instrument(symbol);
                char* values[] = {const_cast<char*>(instrument.c_str())};
                bridge->md_api->SubscribeMarketData(values, 1);
            }
        }
        return 0;
    } catch (...) {
        return -1;
    }
}

extern "C" int tq_ctp_release_quotes(TqCtpBridge* bridge, const char* symbols_json) {
    if (bridge == nullptr || symbols_json == nullptr || !bridge->started.load()) {
        return -1;
    }
    try {
        const auto value = json::parse(symbols_json);
        std::vector<std::string> requested;
        if (value.is_string()) {
            requested.push_back(value.get<std::string>());
        } else if (value.is_array()) {
            requested = value.get<std::vector<std::string>>();
        }
        std::vector<std::string> removed;
        {
            std::lock_guard<std::recursive_mutex> lock(bridge->mutex);
            for (const auto& symbol : requested) {
                if (bridge->symbols.erase(symbol) != 0) {
                    removed.push_back(symbol);
                }
            }
        }
        if (bridge->md_logged_in.load() && bridge->md_api != nullptr) {
            for (const auto& symbol : removed) {
                const std::string instrument = split_instrument(symbol);
                char* values[] = {const_cast<char*>(instrument.c_str())};
                bridge->md_api->UnSubscribeMarketData(values, 1);
            }
        }
        return 0;
    } catch (...) {
        return -1;
    }
}

extern "C" int tq_ctp_insert_order(TqCtpBridge* bridge, const char* request_json) {
    if (bridge == nullptr || request_json == nullptr || !bridge->started.load()) {
        return -1;
    }
    std::lock_guard<std::recursive_mutex> lock(bridge->mutex);
    try {
        const auto request = json::parse(request_json);
        const auto order = request.at("order");
        const std::string rid = request.value("rid", "");
        CThostFtdcInputOrderField input{};
        set_field(input.BrokerID, sizeof(input.BrokerID), bridge->config.broker_id);
        set_field(input.InvestorID, sizeof(input.InvestorID), bridge->config.user_id);
        set_field(input.UserID, sizeof(input.UserID), bridge->config.user_id);
        const std::string symbol = order.value("instrument_id", "");
        set_field(input.InstrumentID, sizeof(input.InstrumentID), split_instrument(symbol));
        set_field(input.ExchangeID, sizeof(input.ExchangeID),
                  order.value("exchange_id", split_exchange(symbol)));
        set_field(input.OrderRef, sizeof(input.OrderRef), rid);
        input.Direction = order.value("direction", "BUY") == "SELL" ? THOST_FTDC_D_Sell
                                                                   : THOST_FTDC_D_Buy;
        const auto offset_text = order.value("offset", "OPEN");
        input.CombOffsetFlag[0] = offset_text == "CLOSE" ? THOST_FTDC_OF_Close
            : offset_text == "CLOSETODAY" ? THOST_FTDC_OF_CloseToday
            : offset_text == "CLOSEYESTERDAY" ? THOST_FTDC_OF_CloseYesterday
            : THOST_FTDC_OF_Open;
        input.CombHedgeFlag[0] = THOST_FTDC_HF_Speculation;
        const auto price_type = order.value("price_type", "LIMIT");
        input.OrderPriceType = price_type == "LIMIT" ? THOST_FTDC_OPT_LimitPrice
            : price_type == "BEST"                  ? THOST_FTDC_OPT_BestPrice
            : price_type == "FIVELEVEL"             ? THOST_FTDC_OPT_FiveLevelPrice
                                                    : THOST_FTDC_OPT_AnyPrice;
        input.LimitPrice = order.value("limit_price", 0.0);
        input.VolumeTotalOriginal = order.value("volume", 0);
        const auto time_cond = order.value("time_cond", "GFD");
        input.TimeCondition = time_cond == "IOC" ? THOST_FTDC_TC_IOC
            : time_cond == "GFS"                 ? THOST_FTDC_TC_GFS
            : time_cond == "GTD"                 ? THOST_FTDC_TC_GTD
            : time_cond == "GTC"                 ? THOST_FTDC_TC_GTC
            : time_cond == "GFA"                 ? THOST_FTDC_TC_GFA
            : time_cond == "FOK"                 ? THOST_FTDC_TC_IOC
                                                 : THOST_FTDC_TC_GFD;
        const auto volume_cond = order.value("volume_cond", "ANY");
        input.VolumeCondition = volume_cond == "ALL" ? THOST_FTDC_VC_CV
            : volume_cond == "MIN"                  ? THOST_FTDC_VC_MV
                                                    : THOST_FTDC_VC_AV;
        input.MinVolume = static_cast<int>(order.value("min_volume", 1));
        if (input.MinVolume <= 0) {
            input.MinVolume = 1;
        }
        const auto advanced = order.value("advanced", "NONE");
        if (advanced == "FAK") {
            input.TimeCondition = THOST_FTDC_TC_IOC;
            input.VolumeCondition = THOST_FTDC_VC_AV;
        } else if (advanced == "FOK") {
            input.TimeCondition = THOST_FTDC_TC_IOC;
            input.VolumeCondition = THOST_FTDC_VC_CV;
        }
        input.ContingentCondition = THOST_FTDC_CC_Immediately;
        input.ForceCloseReason = THOST_FTDC_FCC_NotForceClose;
        input.RequestID = ++bridge->request_id;
        const auto now = std::chrono::steady_clock::now();
        if (bridge->last_order.time_since_epoch().count() != 0 &&
            now - bridge->last_order <
                std::chrono::milliseconds(bridge->config.order_interval_ms)) {
            bridge->emit_error("CTP order rate limit exceeded");
            return -1;
        }
        bridge->last_order = now;
        if (bridge->td_api == nullptr) {
            bridge->emit_error("CTP trader API is disabled");
            return -1;
        }
        bridge->cached_inputs[rid] = input;
        bridge->pending_acks.begin_order(input.RequestID, rid);
        const int result = bridge->td_api->ReqOrderInsert(&input, input.RequestID);
        if (result != 0) {
            bridge->pending_acks.reject_order_request(input.RequestID, rid);
            bridge->emit({{"type", "ack"},
                          {"rid", rid},
                          {"success", false},
                          {"order_id", rid},
                          {"error_msg", "ReqOrderInsert rejected"}});
        }
        return result;
    } catch (...) {
        return -1;
    }
}

extern "C" int tq_ctp_cancel_order(TqCtpBridge* bridge, const char* request_json) {
    if (bridge == nullptr || request_json == nullptr || !bridge->started.load()) {
        return -1;
    }
    std::lock_guard<std::recursive_mutex> lock(bridge->mutex);
    try {
        const auto request = json::parse(request_json);
        const std::string rid = request.value("order_id", "");
        if (bridge->td_api == nullptr) {
            bridge->emit_error("CTP trader API is disabled");
            return -1;
        }
        auto action = tqsdk::ctp::build_cancel_action(
            bridge->config.broker_id, bridge->config.user_id, rid,
            tqsdk::ctp::parse_front_id(bridge->front_id), bridge->session_id,
            bridge->cached_inputs, bridge->cached_orders);
        bridge->pending_acks.begin_cancel(rid);
        const int result =
            bridge->td_api->ReqOrderAction(&action, ++bridge->request_id);
        if (result != 0) {
            bridge->pending_acks.reject_cancel(rid);
            bridge->emit({{"type", "ack"},
                          {"rid", rid},
                          {"success", false},
                          {"order_id", rid},
                          {"error_msg", "ReqOrderAction rejected"}});
        }
        return result;
    } catch (...) {
        return -1;
    }
}

extern "C" int tq_ctp_request_snapshot(TqCtpBridge* bridge) {
    if (bridge == nullptr || !bridge->started.load()) {
        return -1;
    }
    std::lock_guard<std::recursive_mutex> lock(bridge->mutex);
    if (bridge->td_logged_in.load() && bridge->td_spi != nullptr) {
        bridge->td_spi->request_snapshot();
        return 0;
    }
    bridge->emit({{"type", "snapshot"},
                  {"data", bridge->trade_payload()},
                  {"ready", false}});
    return 0;
}

extern "C" int tq_ctp_request_service(TqCtpBridge* bridge, const char* request_json) {
    if (bridge == nullptr || request_json == nullptr || !bridge->started.load()) {
        return -1;
    }
    try {
        const auto request = json::parse(request_json);
        const std::string rid = request.value("rid", "");
        const std::string method = request.value("method", "");
        std::lock_guard<std::recursive_mutex> lock(bridge->mutex);
        if (bridge->td_api == nullptr) {
            bridge->emit_error("CTP trader API is disabled");
            return -1;
        }
        if (method == "settlement.query") {
            CThostFtdcQrySettlementInfoField query{};
            set_field(query.BrokerID, sizeof(query.BrokerID), bridge->config.broker_id);
            set_field(query.InvestorID, sizeof(query.InvestorID), bridge->config.user_id);
            const json params = request.value("params", json::object());
            const std::string trading_day = params.value("trading_day", "");
            set_field(query.TradingDay, sizeof(query.TradingDay), trading_day);
            const int id = ++bridge->request_id;
            bridge->service_requests[id] = rid;
            bridge->settlement_text.clear();
            bridge->settlement_meta = {
                {"trading_day", trading_day},
                {"settlement_id", 0},
                {"broker_id", bridge->config.broker_id},
                {"investor_id", bridge->config.user_id},
                {"account_id", ""},
                {"currency", "CNY"},
            };
            if (bridge->td_api->ReqQrySettlementInfo(&query, id) != 0) {
                bridge->service_requests.erase(id);
                bridge->emit({{"type", "service"}, {"rid", rid}, {"ok", false},
                              {"result", json::object()},
                              {"error", "ReqQrySettlementInfo rejected"}});
                return -1;
            }
            return 0;
        }
        if (method == "settlement.confirm") {
            CThostFtdcSettlementInfoConfirmField confirm{};
            set_field(confirm.BrokerID, sizeof(confirm.BrokerID), bridge->config.broker_id);
            set_field(confirm.InvestorID, sizeof(confirm.InvestorID), bridge->config.user_id);
            const int id = ++bridge->request_id;
            bridge->service_requests[id] = rid;
            if (bridge->td_api->ReqSettlementInfoConfirm(&confirm, id) != 0) {
                bridge->service_requests.erase(id);
                bridge->emit({{"type", "service"}, {"rid", rid}, {"ok", false},
                              {"result", json::object()},
                              {"error", "ReqSettlementInfoConfirm rejected"}});
                return -1;
            }
            return 0;
        }
        if (method == "settlement.confirm_status") {
            CThostFtdcQrySettlementInfoConfirmField query{};
            set_field(query.BrokerID, sizeof(query.BrokerID), bridge->config.broker_id);
            set_field(query.InvestorID, sizeof(query.InvestorID), bridge->config.user_id);
            const int id = ++bridge->request_id;
            bridge->service_requests[id] = rid;
            if (bridge->td_api->ReqQrySettlementInfoConfirm(&query, id) != 0) {
                bridge->service_requests.erase(id);
                bridge->emit({{"type", "service"}, {"rid", rid}, {"ok", false},
                              {"result", json::object()},
                              {"error", "ReqQrySettlementInfoConfirm rejected"}});
                return -1;
            }
            return 0;
        }
        const json params = request.value("params", json::object());
        if (method == "transfer.banks" || method == "transfer.registration") {
            const std::string bank_id = params.value("bank_id", "");
            const std::string bank_branch_id = params.value("bank_branch_id", "");
            CThostFtdcQryContractBankField query{};
            set_field(query.BrokerID, sizeof(query.BrokerID), bridge->config.broker_id);
            set_field(query.BankID, sizeof(query.BankID), bank_id);
            set_field(query.BankBrchID, sizeof(query.BankBrchID), bank_branch_id);
            const int id = ++bridge->request_id;
            bridge->service_requests[id] = rid;
            bridge->service_accum[id] = {
                {"kind", method == "transfer.registration" ? "registration" : "banks"},
                {"bank_id", bank_id},
                {"banks", json::array()},
            };
            int result = bridge->td_api->ReqQryContractBank(&query, id);
            if (result != 0) {
                CThostFtdcQryTransferBankField fallback{};
                set_field(fallback.BankID, sizeof(fallback.BankID), bank_id);
                set_field(fallback.BankBrchID, sizeof(fallback.BankBrchID), bank_branch_id);
                result = bridge->td_api->ReqQryTransferBank(&fallback, id);
            }
            if (result != 0) {
                bridge->reject_service(id, rid, "ReqQryContractBank rejected");
                return -1;
            }
            return 0;
        }
        if (method == "transfer.serial") {
            const std::string bank_id = params.value("bank_id", "");
            CThostFtdcQryTransferSerialField query{};
            set_field(query.BrokerID, sizeof(query.BrokerID), bridge->config.broker_id);
            set_field(query.AccountID, sizeof(query.AccountID), bridge->config.user_id);
            set_field(query.BankID, sizeof(query.BankID), bank_id);
            set_field(query.CurrencyID, sizeof(query.CurrencyID),
                      params.value("currency_id", "CNY"));
            const int id = ++bridge->request_id;
            bridge->service_requests[id] = rid;
            bridge->service_accum[id] = {
                {"kind", "serial"},
                {"bank_id", bank_id},
                {"transfers", json::array()},
            };
            if (bridge->td_api->ReqQryTransferSerial(&query, id) != 0) {
                bridge->reject_service(id, rid, "ReqQryTransferSerial rejected");
                return -1;
            }
            return 0;
        }
        if (method == "transfer.bank_balance") {
            CThostFtdcReqQueryAccountField query{};
            set_field(query.TradeCode, sizeof(query.TradeCode), "204002");
            const std::string bank_id = params.value("bank_id", "");
            const std::string bank_branch_id = params.value("bank_branch_id", "");
            const std::string bank_account = params.value("bank_account", "");
            const std::string bank_password = params.value("bank_password", "");
            const std::string customer_name = params.value("customer_name", "");
            const std::string id_card_type = params.value("id_card_type", "");
            const std::string id_card_no = params.value("id_card_no", "");
            const std::string currency_id = params.value("currency_id", "CNY");
            set_field(query.BankID, sizeof(query.BankID), bank_id);
            set_field(query.BankBranchID, sizeof(query.BankBranchID), bank_branch_id);
            set_field(query.BrokerID, sizeof(query.BrokerID), bridge->config.broker_id);
            set_field(query.CustomerName, sizeof(query.CustomerName), customer_name);
            query.IdCardType = id_card_type.empty() ? '\0' : id_card_type[0];
            set_field(query.IdentifiedCardNo, sizeof(query.IdentifiedCardNo), id_card_no);
            query.CustType = '\0';
            set_field(query.BankAccount, sizeof(query.BankAccount), bank_account);
            set_field(query.BankPassWord, sizeof(query.BankPassWord), bank_password);
            set_field(query.AccountID, sizeof(query.AccountID), bridge->config.user_id);
            set_field(query.Password, sizeof(query.Password), bridge->config.password);
            set_field(query.UserID, sizeof(query.UserID), bridge->config.user_id);
            set_field(query.CurrencyID, sizeof(query.CurrencyID), currency_id);
            set_field(query.DeviceID, sizeof(query.DeviceID), "PC");
            const int id = ++bridge->request_id;
            query.RequestID = id;
            query.FutureSerial = id;
            bridge->service_requests[id] = rid;
            bridge->service_accum[id] = {
                {"kind", "bank_balance"},
                {"bank_id", bank_id},
                {"bank_branch_id", bank_branch_id},
                {"currency_id", currency_id},
            };
            if (bridge->td_api->ReqQueryBankAccountMoneyByFuture(&query, id) != 0) {
                bridge->reject_service(id, rid, "ReqQueryBankAccountMoneyByFuture rejected");
                return -1;
            }
            return 0;
        }
        if (method == "transfer.submit") {
            const std::string direction = params.value("direction", "bank_to_future");
            const bool bank_to_future = direction != "future_to_bank";
            CThostFtdcReqTransferField query{};
            set_field(query.TradeCode, sizeof(query.TradeCode),
                      bank_to_future ? "202001" : "202002");
            const std::string bank_id = params.value("bank_id", "");
            const std::string bank_branch_id = params.value("bank_branch_id", "");
            const std::string bank_account = params.value("bank_account", "");
            const std::string bank_password = params.value("bank_password", "");
            const std::string customer_name = params.value("customer_name", "");
            const std::string id_card_type = params.value("id_card_type", "");
            const std::string id_card_no = params.value("id_card_no", "");
            const std::string currency_id = params.value("currency_id", "CNY");
            const double amount = params.value("amount", 0.0);
            set_field(query.BankID, sizeof(query.BankID), bank_id);
            set_field(query.BankBranchID, sizeof(query.BankBranchID), bank_branch_id);
            set_field(query.BrokerID, sizeof(query.BrokerID), bridge->config.broker_id);
            set_field(query.TradeDate, sizeof(query.TradeDate), "");
            set_field(query.TradeTime, sizeof(query.TradeTime), "");
            set_field(query.BankSerial, sizeof(query.BankSerial), rid);
            set_field(query.TradingDay, sizeof(query.TradingDay), "");
            set_field(query.CustomerName, sizeof(query.CustomerName), customer_name);
            query.IdCardType = id_card_type.empty() ? '\0' : id_card_type[0];
            set_field(query.IdentifiedCardNo, sizeof(query.IdentifiedCardNo), id_card_no);
            query.CustType = '\0';
            set_field(query.BankAccount, sizeof(query.BankAccount), bank_account);
            set_field(query.BankPassWord, sizeof(query.BankPassWord), bank_password);
            set_field(query.AccountID, sizeof(query.AccountID), bridge->config.user_id);
            set_field(query.Password, sizeof(query.Password), bridge->config.password);
            query.InstallID = 0;
            set_field(query.UserID, sizeof(query.UserID), bridge->config.user_id);
            query.VerifyCertNoFlag = '\0';
            set_field(query.CurrencyID, sizeof(query.CurrencyID), currency_id);
            query.TradeAmount = amount;
            query.FutureFetchAmount = bank_to_future ? 0.0 : amount;
            query.FeePayFlag = '\0';
            set_field(query.DeviceID, sizeof(query.DeviceID), "PC");
            query.BankPwdFlag = '\0';
            query.SecuPwdFlag = '\0';
            const int id = ++bridge->request_id;
            query.RequestID = id;
            query.FutureSerial = id;
            query.TransferStatus = '\0';
            bridge->service_requests[id] = rid;
            bridge->service_accum[id] = {
                {"kind", "transfer"},
                {"direction", direction},
            };
            const int result = bank_to_future
                ? bridge->td_api->ReqFromBankToFutureByFuture(&query, id)
                : bridge->td_api->ReqFromFutureToBankByFuture(&query, id);
            if (result != 0) {
                bridge->reject_service(
                    id, rid,
                    bank_to_future ? "ReqFromBankToFutureByFuture rejected"
                                   : "ReqFromFutureToBankByFuture rejected");
                return -1;
            }
            return 0;
        }
        bridge->emit({{"type", "service"},
                      {"rid", rid},
                      {"ok", false},
                      {"result", json::object()},
                      {"error", "CTP service '" + method + "' is not supported"}});
        return -1;
    } catch (...) {
        return -1;
    }
}

extern "C" int tq_ctp_abi_version(void) {
    return 1;
}
