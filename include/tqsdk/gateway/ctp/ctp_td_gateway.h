#pragma once

#include "tqsdk/base/gateway/trading_gateway.h"
#include "tqsdk/base/util/async_mutex.h"
#include "tqsdk/gateway/ctp/ctp_config.h"
#include "tqsdk/gateway/ctp/ctp_convert.h"
#include "tqsdk/gateway/ctp/ctp_order_store.h"
#include "tqsdk/gateway/ctp/ctp_query_pipeline.h"
#include "tqsdk/gateway/ctp/ctp_spi_impl.h"

#include <boost/asio/steady_timer.hpp>

class CtpFaultInjectionTest;

namespace tqsdk {

/// CTP 交易网关。
///
/// 设计要点：
///   - SPI 回调在 CTP 线程，统一经 CtpTaskQueue 切回 ex（core strand）。
///   - 报单/撤单只返回“柜台是否接受命令”的 ack；订单/成交状态走 TradeEvent::Diff。
///   - 登录/结算确认后查询 instruments/account/positions/orders/trades，发一次
///     TradeEvent::Snapshot；后续成交/报单变化用 200ms debounce 查询并推 diff。
///   - 断线后 CTP API 自动重连，重连成功会重新登录、确认结算、查询并重建快照。
class CtpTdGateway final : public TradingGateway {
public:
    CtpTdGateway(boost::asio::any_io_executor ex, CtpConfig cfg);
    ~CtpTdGateway() override;

    boost::asio::awaitable<void> start() override;
    boost::asio::awaitable<void> stop() override;

    boost::asio::awaitable<CommandAck> insert_order(const InsertOrderReq& req,
                                                    const OrderId&        rid) override;
    boost::asio::awaitable<CommandAck> cancel_order(const CancelOrderReq& req) override;

    nlohmann::json         snapshot() const override;
    bool                   snapshot_ready() const override;
    bool                   needs_price_normalization() const override { return true; }
    TradingCalendar::Phase session_phase() const override;

    Channel<TradeEvent>& event_output() override { return ch_; }
    void register_services(ipc::GatewayServiceRegistry& registry) override;
    asio::awaitable<TradingServiceResult>
    request_service(std::string service,
                    std::string method,
                    nlohmann::json params = nlohmann::json::object(),
                    std::chrono::milliseconds timeout = std::chrono::seconds(15)) override;

    // SPI 回调入口（core strand）。
    void handle_front_connected();
    void handle_front_disconnected(int reason);
    void handle_authenticate(const CThostFtdcRspAuthenticateField* rsp,
                             const CThostFtdcRspInfoField*         info,
                             int                                   request_id,
                             bool                                  is_last);
    void handle_login(const CThostFtdcRspUserLoginField& rsp,
                      const CThostFtdcRspInfoField*      info,
                      int                                request_id,
                      bool                               is_last);
    void handle_settlement(const CThostFtdcSettlementInfoConfirmField* rsp,
                           const CThostFtdcRspInfoField*               info,
                           int                                         request_id,
                           bool                                        is_last);
    void handle_order_insert(const CThostFtdcInputOrderField& input,
                             const CThostFtdcRspInfoField*    info,
                             int                              request_id,
                             bool                             is_last);
    void handle_order_action(const CThostFtdcInputOrderActionField& input,
                             const CThostFtdcRspInfoField*          info,
                             int                                    request_id,
                             bool                                   is_last);
    void handle_err_order_insert(const CThostFtdcInputOrderField& input,
                                 const CThostFtdcRspInfoField&    info);
    void handle_err_order_action(const CThostFtdcOrderActionField& action,
                                 const CThostFtdcRspInfoField&     info);
    void handle_rtn_order(const CThostFtdcOrderField& order);
    void handle_rtn_trade(const CThostFtdcTradeField& trade);
    void handle_qry_order(const CThostFtdcOrderField*   order,
                          const CThostFtdcRspInfoField* info,
                          int                           request_id,
                          bool                          is_last);
    void handle_qry_trade(const CThostFtdcTradeField*   trade,
                          const CThostFtdcRspInfoField* info,
                          int                           request_id,
                          bool                          is_last);
    void handle_qry_position(const CThostFtdcInvestorPositionField* position,
                             const CThostFtdcRspInfoField*          info,
                             int                                    request_id,
                             bool                                   is_last);
    void handle_qry_account(const CThostFtdcTradingAccountField* account,
                            const CThostFtdcRspInfoField*        info,
                            int                                  request_id,
                            bool                                 is_last);
    void handle_qry_instrument(const CThostFtdcInstrumentField* instrument,
                               const CThostFtdcRspInfoField*    info,
                               int                              request_id,
                               bool                             is_last);

private:
    struct CachedOrder {
        nlohmann::json json;
        int            front_id   = 0;
        int            session_id = 0;
        std::string    exchange_id;
        std::string    order_sys_id;
        std::string    instrument_id;
    };

    using QueryKind = ctp::CtpQueryPipeline::Kind;
    using QueryJob  = ctp::CtpQueryPipeline::Job;

    void                  install_callbacks();
    void                  stop_impl() noexcept;
    void                  arm_watchdog();
    void                  disarm_watchdog();
    void                  handle_watchdog();
    void                  restart_api();
    void                  do_login();
    void                  do_settlement();
    void                  emit(TradeEvent ev);
    void                  schedule_refresh();
    void                  start_queries(bool initial);
    int                   send_query(QueryJob& job);
    void                  finish_instrument_query();
    std::string           make_order_ref(const OrderId& rid);
    std::string           rid_for_ref(std::string_view ref) const;
    CommandAck            send_insert(const InsertOrderReq& req, const OrderId& rid);
    CommandAck            send_cancel(const CancelOrderReq& req);
    void                  emit_diff(bool initial_snapshot);
    void                  reject_order(std::string_view ref, std::string message);
    void                  rebuild_positions();
    void                  load_persisted_orders();
    void                  persist_order(const OrderId&     rid,
                                        const CachedOrder& order,
                                        std::string        status,
                                        std::string        message);
    void                  persist_cached_order(const OrderId& rid);
    char                  ctp_offset_for_order(std::string_view exchange,
                                               std::string_view instrument,
                                               Direction        direction,
                                               Offset           offset) const;
    asio::awaitable<bool> acquire_order_slot();

    // ---- 低频附属服务：结算单/银期转账（只在 core strand） ----
    struct ServiceWaiter {
        bool                                          done = false;
        bool                                          ok   = false;
        nlohmann::json                                result = nlohmann::json::object();
        std::string                                   error;
        std::shared_ptr<boost::asio::steady_timer>    timer;
    };
    void complete_service(int request_id, bool ok, nlohmann::json result, std::string error);
    void fail_pending_services(std::string_view reason);
    void handle_qry_settlement(const CThostFtdcSettlementInfoField* row,
                               const CThostFtdcRspInfoField*        info,
                               int                                  request_id,
                               bool                                 is_last);
    void handle_qry_settlement_confirm(const CThostFtdcSettlementInfoConfirmField* row,
                                       const CThostFtdcRspInfoField*               info,
                                       int                                         request_id,
                                       bool                                        is_last);
    void handle_qry_transfer_bank(const CThostFtdcTransferBankField* row,
                                  const CThostFtdcRspInfoField*      info,
                                  int                                request_id,
                                  bool                               is_last);
    void handle_qry_transfer_serial(const CThostFtdcTransferSerialField* row,
                                    const CThostFtdcRspInfoField*        info,
                                    int                                  request_id,
                                    bool                                 is_last);
    void handle_qry_account_register(const CThostFtdcAccountregisterField* row,
                                     const CThostFtdcRspInfoField*          info,
                                     int                                    request_id,
                                     bool                                   is_last);
    void handle_rtn_bank_balance(const CThostFtdcNotifyQueryAccountField* row);
    void handle_transfer_result(const CThostFtdcReqTransferField* row,
                                const CThostFtdcRspInfoField*     info,
                                int                               request_id,
                                bool                              is_last,
                                bool                              bank_to_future);
    void handle_transfer_error(const CThostFtdcReqTransferField* row,
                               const CThostFtdcRspInfoField*     info,
                               bool                              bank_to_future);

    boost::asio::any_io_executor   ex_;
    CtpConfig                      cfg_;
    Channel<TradeEvent>            ch_;
    std::shared_ptr<ctp::TdState>  state_;
    std::unique_ptr<ctp::CtpTdSpi> spi_;
    CThostFtdcTraderApi*           api_ = nullptr;

    bool              started_       = false;
    bool              stopped_       = false;
    bool              authenticated_ = false;
    std::atomic<bool> logged_in_{false}; // readiness 可从其他线程读取
    bool              initial_loaded_ = false;

    int             front_id_   = 0;
    int             session_id_ = 0;
    int             request_id_ = 0;
    int             ref_seq_    = 0;
    std::string     trading_day_;
    TradingCalendar calendar_;

    std::map<OrderId, CachedOrder>             orders_;
    std::map<std::string, nlohmann::json>      trades_;
    std::map<std::string, nlohmann::json>      positions_;
    std::map<std::string, ctp::PositionAgg>    pos_agg_;
    std::map<std::string, ctp::InstrumentSpec> instruments_;
    nlohmann::json                             account_ = nlohmann::json::object();

    std::map<std::string, std::string>    ref_to_rid_;
    std::map<std::string, std::string>    rid_to_ref_;
    std::unordered_map<int, std::shared_ptr<ServiceWaiter>> service_waiters_;
    std::unordered_map<int, nlohmann::json>                  service_accum_;
    std::unordered_map<int, std::string>                     service_methods_;
    int                                                       next_service_request_id_ = 100000;
    int                                                       transfer_serial_ = 0;

    std::unique_ptr<ctp::CtpOrderStore>   order_store_;
    bool                                  positions_ready_            = false;
    bool                                  instruments_ready_          = false;
    int                                   pending_instrument_queries_ = 0;
    ctp::CtpQueryPipeline                 query_pipeline_;
    AsyncMutex                            order_mutex_;
    boost::asio::steady_timer             order_timer_;
    std::chrono::steady_clock::time_point next_order_at_;

    // CTP SDK 在部分前置断线场景下会停在“已连接但认证/登录回调不再返回”。
    // watchdog 超时后在进程内重建 CTP API，避免 gw 永久卡在 reconnecting。
    boost::asio::steady_timer          watchdog_timer_;
    std::shared_ptr<std::atomic<bool>> watchdog_alive_ = std::make_shared<std::atomic<bool>>(true);
    std::uint64_t                      watchdog_generation_  = 0;
    bool                               front_connected_      = false;
    bool                               settlement_confirmed_ = false;

    friend class ::CtpFaultInjectionTest;
};

} // namespace tqsdk
