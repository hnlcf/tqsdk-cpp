#include "tqsdk/gateway/ctp/ctp_spi_impl.h"

namespace asio = boost::asio;

namespace tqsdk {
namespace ctp {

namespace {

template <typename T>
std::shared_ptr<T> copy_opt(const T* p) {
    return p == nullptr ? nullptr : std::make_shared<T>(*p);
}

} // namespace

std::shared_ptr<MdCallbacks> CtpMdSpi::callbacks() const {
    std::lock_guard<std::mutex> lock(state_->cb_mu);
    return state_->callbacks;
}

void CtpMdSpi::OnFrontConnected() {
    auto cb = callbacks();
    if (!cb) {
        return;
    }
    auto state = state_;
    state->queue->push_high([state, cb]() {
        if (state->alive.load(std::memory_order_acquire) && cb->front_connected) {
            cb->front_connected();
        }
    });
}

void CtpMdSpi::OnFrontDisconnected(int nReason) {
    auto cb = callbacks();
    if (!cb) {
        return;
    }
    auto state = state_;
    state->queue->push_high([state, cb, nReason]() {
        if (state->alive.load(std::memory_order_acquire) && cb->front_disconnected) {
            cb->front_disconnected(nReason);
        }
    });
}

void CtpMdSpi::OnRspUserLogin(CThostFtdcRspUserLoginField* pRspUserLogin,
                              CThostFtdcRspInfoField*      pRspInfo,
                              int                          nRequestID,
                              bool                         bIsLast) {
    auto cb = callbacks();
    if (!cb) {
        return;
    }
    auto state = state_;
    auto login = copy_opt(pRspUserLogin);
    auto info  = copy_opt(pRspInfo);
    state->queue->push_high([state, cb, login, info, nRequestID, bIsLast]() {
        if (state->alive.load(std::memory_order_acquire) && cb->login && login) {
            cb->login(*login, info.get(), nRequestID, bIsLast);
        }
    });
}

void CtpMdSpi::OnRspSubMarketData(CThostFtdcSpecificInstrumentField* pSpecificInstrument,
                                  CThostFtdcRspInfoField*            pRspInfo,
                                  int                                nRequestID,
                                  bool                               bIsLast) {
    auto cb = callbacks();
    if (!cb) {
        return;
    }
    auto state = state_;
    auto spec  = copy_opt(pSpecificInstrument);
    auto info  = copy_opt(pRspInfo);
    state->queue->push_high([state, cb, spec, info, nRequestID, bIsLast]() {
        if (state->alive.load(std::memory_order_acquire) && cb->sub_market) {
            cb->sub_market(spec.get(), info.get(), nRequestID, bIsLast);
        }
    });
}

void CtpMdSpi::OnRtnDepthMarketData(CThostFtdcDepthMarketDataField* pDepthMarketData) {
    auto cb = callbacks();
    if (!cb || pDepthMarketData == nullptr) {
        return;
    }
    auto state = state_;
    auto data  = std::make_shared<CThostFtdcDepthMarketDataField>(*pDepthMarketData);
    state->queue->push_high([state, cb, data]() {
        if (state->alive.load(std::memory_order_acquire) && cb->depth) {
            cb->depth(*data);
        }
    });
}

// ============================================================================
// Trader SPI
// ============================================================================

std::shared_ptr<TdCallbacks> CtpTdSpi::callbacks() const {
    std::lock_guard<std::mutex> lock(state_->cb_mu);
    return state_->callbacks;
}

void CtpTdSpi::OnFrontConnected() {
    auto cb = callbacks();
    if (!cb) {
        return;
    }
    auto state = state_;
    state->queue->push_high([state, cb]() {
        if (state->alive.load(std::memory_order_acquire) && cb->front_connected) {
            cb->front_connected();
        }
    });
}

void CtpTdSpi::OnFrontDisconnected(int nReason) {
    auto cb = callbacks();
    if (!cb) {
        return;
    }
    auto state = state_;
    state->queue->push_high([state, cb, nReason]() {
        if (state->alive.load(std::memory_order_acquire) && cb->front_disconnected) {
            cb->front_disconnected(nReason);
        }
    });
}

void CtpTdSpi::OnRspAuthenticate(CThostFtdcRspAuthenticateField* pRspAuthenticateField,
                                 CThostFtdcRspInfoField*         pRspInfo,
                                 int                             nRequestID,
                                 bool                            bIsLast) {
    auto cb = callbacks();
    if (!cb) {
        return;
    }
    auto state = state_;
    auto rsp   = copy_opt(pRspAuthenticateField);
    auto info  = copy_opt(pRspInfo);
    state->queue->push_high([state, cb, rsp, info, nRequestID, bIsLast]() {
        if (state->alive.load(std::memory_order_acquire) && cb->authenticate) {
            cb->authenticate(rsp.get(), info.get(), nRequestID, bIsLast);
        }
    });
}

void CtpTdSpi::OnRspUserLogin(CThostFtdcRspUserLoginField* pRspUserLogin,
                              CThostFtdcRspInfoField*      pRspInfo,
                              int                          nRequestID,
                              bool                         bIsLast) {
    auto cb = callbacks();
    if (!cb) {
        return;
    }
    auto state = state_;
    auto login = copy_opt(pRspUserLogin);
    auto info  = copy_opt(pRspInfo);
    state->queue->push_high([state, cb, login, info, nRequestID, bIsLast]() {
        if (state->alive.load(std::memory_order_acquire) && cb->login && login) {
            cb->login(*login, info.get(), nRequestID, bIsLast);
        }
    });
}

void CtpTdSpi::OnRspSettlementInfoConfirm(
    CThostFtdcSettlementInfoConfirmField* pSettlementInfoConfirm,
    CThostFtdcRspInfoField*               pRspInfo,
    int                                   nRequestID,
    bool                                  bIsLast) {
    auto cb = callbacks();
    if (!cb) {
        return;
    }
    auto state = state_;
    auto rsp   = copy_opt(pSettlementInfoConfirm);
    auto info  = copy_opt(pRspInfo);
    state->queue->push_high([state, cb, rsp, info, nRequestID, bIsLast]() {
        if (state->alive.load(std::memory_order_acquire) && cb->settlement) {
            cb->settlement(rsp.get(), info.get(), nRequestID, bIsLast);
        }
    });
}

void CtpTdSpi::OnRspOrderInsert(CThostFtdcInputOrderField* pInputOrder,
                                CThostFtdcRspInfoField*    pRspInfo,
                                int                        nRequestID,
                                bool                       bIsLast) {
    auto cb = callbacks();
    if (!cb) {
        return;
    }
    auto state = state_;
    auto input = copy_opt(pInputOrder);
    auto info  = copy_opt(pRspInfo);
    state->queue->push_high([state, cb, input, info, nRequestID, bIsLast]() {
        if (state->alive.load(std::memory_order_acquire) && cb->order_insert && input) {
            cb->order_insert(*input, info.get(), nRequestID, bIsLast);
        }
    });
}

void CtpTdSpi::OnRspOrderAction(CThostFtdcInputOrderActionField* pInputOrderAction,
                                CThostFtdcRspInfoField*          pRspInfo,
                                int                              nRequestID,
                                bool                             bIsLast) {
    auto cb = callbacks();
    if (!cb) {
        return;
    }
    auto state = state_;
    auto input = copy_opt(pInputOrderAction);
    auto info  = copy_opt(pRspInfo);
    state->queue->push_high([state, cb, input, info, nRequestID, bIsLast]() {
        if (state->alive.load(std::memory_order_acquire) && cb->order_action && input) {
            cb->order_action(*input, info.get(), nRequestID, bIsLast);
        }
    });
}

void CtpTdSpi::OnErrRtnOrderInsert(CThostFtdcInputOrderField* pInputOrder,
                                   CThostFtdcRspInfoField*    pRspInfo) {
    auto cb = callbacks();
    if (!cb || pInputOrder == nullptr || pRspInfo == nullptr) {
        return;
    }
    auto state = state_;
    auto input = std::make_shared<CThostFtdcInputOrderField>(*pInputOrder);
    auto info  = std::make_shared<CThostFtdcRspInfoField>(*pRspInfo);
    state->queue->push_high([state, cb, input, info]() {
        if (state->alive.load(std::memory_order_acquire) && cb->err_order_insert) {
            cb->err_order_insert(*input, *info);
        }
    });
}

void CtpTdSpi::OnErrRtnOrderAction(CThostFtdcOrderActionField* pOrderAction,
                                   CThostFtdcRspInfoField*     pRspInfo) {
    auto cb = callbacks();
    if (!cb || pOrderAction == nullptr || pRspInfo == nullptr) {
        return;
    }
    auto state  = state_;
    auto action = std::make_shared<CThostFtdcOrderActionField>(*pOrderAction);
    auto info   = std::make_shared<CThostFtdcRspInfoField>(*pRspInfo);
    state->queue->push_high([state, cb, action, info]() {
        if (state->alive.load(std::memory_order_acquire) && cb->err_order_action) {
            cb->err_order_action(*action, *info);
        }
    });
}

void CtpTdSpi::OnRtnOrder(CThostFtdcOrderField* pOrder) {
    auto cb = callbacks();
    if (!cb || pOrder == nullptr) {
        return;
    }
    auto state = state_;
    auto order = std::make_shared<CThostFtdcOrderField>(*pOrder);
    state->queue->push_high([state, cb, order]() {
        if (state->alive.load(std::memory_order_acquire) && cb->rtn_order) {
            cb->rtn_order(*order);
        }
    });
}

void CtpTdSpi::OnRtnTrade(CThostFtdcTradeField* pTrade) {
    auto cb = callbacks();
    if (!cb || pTrade == nullptr) {
        return;
    }
    auto state = state_;
    auto trade = std::make_shared<CThostFtdcTradeField>(*pTrade);
    state->queue->push_high([state, cb, trade]() {
        if (state->alive.load(std::memory_order_acquire) && cb->rtn_trade) {
            cb->rtn_trade(*trade);
        }
    });
}

void CtpTdSpi::OnRspQryOrder(CThostFtdcOrderField*   pOrder,
                             CThostFtdcRspInfoField* pRspInfo,
                             int                     nRequestID,
                             bool                    bIsLast) {
    auto cb = callbacks();
    if (!cb) {
        return;
    }
    auto state = state_;
    auto order = copy_opt(pOrder);
    auto info  = copy_opt(pRspInfo);
    state->queue->push([state, cb, order, info, nRequestID, bIsLast]() {
        if (state->alive.load(std::memory_order_acquire) && cb->qry_order) {
            cb->qry_order(order.get(), info.get(), nRequestID, bIsLast);
        }
    });
}

void CtpTdSpi::OnRspQryTrade(CThostFtdcTradeField*   pTrade,
                             CThostFtdcRspInfoField* pRspInfo,
                             int                     nRequestID,
                             bool                    bIsLast) {
    auto cb = callbacks();
    if (!cb) {
        return;
    }
    auto state = state_;
    auto trade = copy_opt(pTrade);
    auto info  = copy_opt(pRspInfo);
    state->queue->push([state, cb, trade, info, nRequestID, bIsLast]() {
        if (state->alive.load(std::memory_order_acquire) && cb->qry_trade) {
            cb->qry_trade(trade.get(), info.get(), nRequestID, bIsLast);
        }
    });
}

void CtpTdSpi::OnRspQryInvestorPosition(CThostFtdcInvestorPositionField* pInvestorPosition,
                                        CThostFtdcRspInfoField*          pRspInfo,
                                        int                              nRequestID,
                                        bool                             bIsLast) {
    auto cb = callbacks();
    if (!cb) {
        return;
    }
    auto state = state_;
    auto pos   = copy_opt(pInvestorPosition);
    auto info  = copy_opt(pRspInfo);
    state->queue->push([state, cb, pos, info, nRequestID, bIsLast]() {
        if (state->alive.load(std::memory_order_acquire) && cb->qry_position) {
            cb->qry_position(pos.get(), info.get(), nRequestID, bIsLast);
        }
    });
}

void CtpTdSpi::OnRspQryTradingAccount(CThostFtdcTradingAccountField* pTradingAccount,
                                      CThostFtdcRspInfoField*        pRspInfo,
                                      int                            nRequestID,
                                      bool                           bIsLast) {
    auto cb = callbacks();
    if (!cb) {
        return;
    }
    auto state = state_;
    auto acct  = copy_opt(pTradingAccount);
    auto info  = copy_opt(pRspInfo);
    state->queue->push([state, cb, acct, info, nRequestID, bIsLast]() {
        if (state->alive.load(std::memory_order_acquire) && cb->qry_account) {
            cb->qry_account(acct.get(), info.get(), nRequestID, bIsLast);
        }
    });
}

void CtpTdSpi::OnRspQryInstrument(CThostFtdcInstrumentField* pInstrument,
                                  CThostFtdcRspInfoField*    pRspInfo,
                                  int                        nRequestID,
                                  bool                       bIsLast) {
    auto cb = callbacks();
    if (!cb) {
        return;
    }
    auto state = state_;
    auto inst  = copy_opt(pInstrument);
    auto info  = copy_opt(pRspInfo);
    state->queue->push([state, cb, inst, info, nRequestID, bIsLast]() {
        if (state->alive.load(std::memory_order_acquire) && cb->qry_instrument) {
            cb->qry_instrument(inst.get(), info.get(), nRequestID, bIsLast);
        }
    });
}


void CtpTdSpi::OnRspQrySettlementInfo(CThostFtdcSettlementInfoField* pSettlementInfo,
                                      CThostFtdcRspInfoField*        pRspInfo,
                                      int                            nRequestID,
                                      bool                           bIsLast) {
    auto cb = callbacks();
    if (!cb) return;
    auto state = state_;
    auto row   = copy_opt(pSettlementInfo);
    auto info  = copy_opt(pRspInfo);
    state->queue->push([state, cb, row, info, nRequestID, bIsLast]() {
        if (state->alive.load(std::memory_order_acquire) && cb->qry_settlement) {
            cb->qry_settlement(row.get(), info.get(), nRequestID, bIsLast);
        }
    });
}

void CtpTdSpi::OnRspQrySettlementInfoConfirm(
    CThostFtdcSettlementInfoConfirmField* pSettlementInfoConfirm,
    CThostFtdcRspInfoField*               pRspInfo,
    int                                   nRequestID,
    bool                                  bIsLast) {
    auto cb = callbacks();
    if (!cb) return;
    auto state = state_;
    auto row   = copy_opt(pSettlementInfoConfirm);
    auto info  = copy_opt(pRspInfo);
    state->queue->push([state, cb, row, info, nRequestID, bIsLast]() {
        if (state->alive.load(std::memory_order_acquire) && cb->qry_settlement_confirm) {
            cb->qry_settlement_confirm(row.get(), info.get(), nRequestID, bIsLast);
        }
    });
}

void CtpTdSpi::OnRspQryTransferBank(CThostFtdcTransferBankField* pTransferBank,
                                    CThostFtdcRspInfoField*      pRspInfo,
                                    int                          nRequestID,
                                    bool                         bIsLast) {
    auto cb = callbacks();
    if (!cb) return;
    auto state = state_;
    auto row   = copy_opt(pTransferBank);
    auto info  = copy_opt(pRspInfo);
    state->queue->push([state, cb, row, info, nRequestID, bIsLast]() {
        if (state->alive.load(std::memory_order_acquire) && cb->qry_transfer_bank) {
            cb->qry_transfer_bank(row.get(), info.get(), nRequestID, bIsLast);
        }
    });
}

void CtpTdSpi::OnRspQryTransferSerial(CThostFtdcTransferSerialField* pTransferSerial,
                                      CThostFtdcRspInfoField*        pRspInfo,
                                      int                            nRequestID,
                                      bool                           bIsLast) {
    auto cb = callbacks();
    if (!cb) return;
    auto state = state_;
    auto row   = copy_opt(pTransferSerial);
    auto info  = copy_opt(pRspInfo);
    state->queue->push([state, cb, row, info, nRequestID, bIsLast]() {
        if (state->alive.load(std::memory_order_acquire) && cb->qry_transfer_serial) {
            cb->qry_transfer_serial(row.get(), info.get(), nRequestID, bIsLast);
        }
    });
}

void CtpTdSpi::OnRspQryAccountregister(CThostFtdcAccountregisterField* pAccountregister,
                                       CThostFtdcRspInfoField*          pRspInfo,
                                       int                              nRequestID,
                                       bool                             bIsLast) {
    auto cb = callbacks();
    if (!cb) return;
    auto state = state_;
    auto row   = copy_opt(pAccountregister);
    auto info  = copy_opt(pRspInfo);
    state->queue->push([state, cb, row, info, nRequestID, bIsLast]() {
        if (state->alive.load(std::memory_order_acquire) && cb->qry_account_register) {
            cb->qry_account_register(row.get(), info.get(), nRequestID, bIsLast);
        }
    });
}

void CtpTdSpi::OnRtnQueryBankBalanceByFuture(
    CThostFtdcNotifyQueryAccountField* pNotifyQueryAccount) {
    auto cb = callbacks();
    if (!cb || pNotifyQueryAccount == nullptr) return;
    auto state = state_;
    auto row   = std::make_shared<CThostFtdcNotifyQueryAccountField>(*pNotifyQueryAccount);
    state->queue->push_high([state, cb, row]() {
        if (state->alive.load(std::memory_order_acquire) && cb->rtn_bank_balance) {
            cb->rtn_bank_balance(row.get());
        }
    });
}

void CtpTdSpi::OnRspFromBankToFutureByFuture(CThostFtdcReqTransferField* pReqTransfer,
                                             CThostFtdcRspInfoField*     pRspInfo,
                                             int                         nRequestID,
                                             bool                        bIsLast) {
    auto cb = callbacks();
    if (!cb) return;
    auto state = state_;
    auto row   = copy_opt(pReqTransfer);
    auto info  = copy_opt(pRspInfo);
    state->queue->push_high([state, cb, row, info, nRequestID, bIsLast]() {
        if (state->alive.load(std::memory_order_acquire) && cb->transfer_result) {
            cb->transfer_result(row.get(), info.get(), nRequestID, bIsLast, true);
        }
    });
}

void CtpTdSpi::OnRspFromFutureToBankByFuture(CThostFtdcReqTransferField* pReqTransfer,
                                             CThostFtdcRspInfoField*     pRspInfo,
                                             int                         nRequestID,
                                             bool                        bIsLast) {
    auto cb = callbacks();
    if (!cb) return;
    auto state = state_;
    auto row   = copy_opt(pReqTransfer);
    auto info  = copy_opt(pRspInfo);
    state->queue->push_high([state, cb, row, info, nRequestID, bIsLast]() {
        if (state->alive.load(std::memory_order_acquire) && cb->transfer_result) {
            cb->transfer_result(row.get(), info.get(), nRequestID, bIsLast, false);
        }
    });
}

void CtpTdSpi::OnErrRtnBankToFutureByFuture(CThostFtdcReqTransferField* pReqTransfer,
                                            CThostFtdcRspInfoField*     pRspInfo) {
    auto cb = callbacks();
    if (!cb || pReqTransfer == nullptr || pRspInfo == nullptr) return;
    auto state = state_;
    auto row   = std::make_shared<CThostFtdcReqTransferField>(*pReqTransfer);
    auto info  = std::make_shared<CThostFtdcRspInfoField>(*pRspInfo);
    state->queue->push_high([state, cb, row, info]() {
        if (state->alive.load(std::memory_order_acquire) && cb->transfer_error) {
            cb->transfer_error(row.get(), info.get(), true);
        }
    });
}

void CtpTdSpi::OnErrRtnFutureToBankByFuture(CThostFtdcReqTransferField* pReqTransfer,
                                            CThostFtdcRspInfoField*     pRspInfo) {
    auto cb = callbacks();
    if (!cb || pReqTransfer == nullptr || pRspInfo == nullptr) return;
    auto state = state_;
    auto row   = std::make_shared<CThostFtdcReqTransferField>(*pReqTransfer);
    auto info  = std::make_shared<CThostFtdcRspInfoField>(*pRspInfo);
    state->queue->push_high([state, cb, row, info]() {
        if (state->alive.load(std::memory_order_acquire) && cb->transfer_error) {
            cb->transfer_error(row.get(), info.get(), false);
        }
    });
}

void CtpTdSpi::OnErrRtnQueryBankBalanceByFuture(
    CThostFtdcReqQueryAccountField* pReqQueryAccount,
    CThostFtdcRspInfoField*         pRspInfo) {
    auto cb = callbacks();
    if (!cb || pRspInfo == nullptr) return;
    auto state = state_;
    auto info  = std::make_shared<CThostFtdcRspInfoField>(*pRspInfo);
    const int request_id = pReqQueryAccount != nullptr ? pReqQueryAccount->RequestID : 0;
    state->queue->push_high([state, cb, info, request_id]() {
        if (state->alive.load(std::memory_order_acquire) && cb->rtn_bank_balance) {
            CThostFtdcNotifyQueryAccountField row{};
            row.RequestID = request_id;
            row.ErrorID   = info->ErrorID;
            std::strncpy(row.ErrorMsg, info->ErrorMsg, sizeof(row.ErrorMsg) - 1);
            cb->rtn_bank_balance(&row);
        }
    });
}

} // namespace ctp
} // namespace tqsdk
