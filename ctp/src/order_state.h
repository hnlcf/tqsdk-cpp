#pragma once

#include <ThostFtdcUserApiStruct.h>

#include <charconv>
#include <cstring>
#include <map>
#include <set>
#include <string>
#include <system_error>

namespace tqsdk::ctp {

inline void copy_ctp_field(char* destination, std::size_t size, const char* source) {
    if (destination == nullptr || size == 0) {
        return;
    }
    std::memset(destination, 0, size);
    if (source == nullptr) {
        return;
    }
    std::size_t length = 0;
    while (length + 1 < size && source[length] != '\0') {
        ++length;
    }
    std::memcpy(destination, source, length);
}

inline int parse_front_id(const std::string& value) {
    int result = 0;
    const auto* begin = value.data();
    const auto* end = begin + value.size();
    const auto parsed = std::from_chars(begin, end, result);
    if (parsed.ec != std::errc{}) {
        return 0;
    }
    return result;
}

/// Tracks the request/order correlation needed to acknowledge CTP order
/// commands exactly once. CTP may report an insert through `OnRtnOrder` instead
/// of `OnRspOrderInsert`; both paths must deduplicate against the same pending
/// set so the Rust gateway receives one command ack.
struct PendingAcks {
    std::map<int, std::string> order_requests;
    std::set<std::string> order_rids;
    std::set<std::string> cancel_rids;
    std::string last_order_rid;

    void begin_order(int request_id, const std::string& rid) {
        order_requests[request_id] = rid;
        order_rids.insert(rid);
        last_order_rid = rid;
    }

    void reject_order_request(int request_id, const std::string& rid) {
        order_requests.erase(request_id);
        order_rids.erase(rid);
    }

    void begin_cancel(const std::string& rid) {
        cancel_rids.insert(rid);
    }

    void reject_cancel(const std::string& rid) {
        cancel_rids.erase(rid);
    }

    /// Resolve the order ref for an insert response when CTP left OrderRef
    /// empty, falling back to the request id map and then the most recent rid.
    std::string resolve_insert_rid(const std::string& rid, int request_id) {
        std::string resolved = rid;
        if (resolved.empty()) {
            const auto found = order_requests.find(request_id);
            if (found != order_requests.end()) {
                resolved = found->second;
            }
        }
        if (resolved.empty()) {
            resolved = last_order_rid;
        }
        for (auto it = order_requests.begin(); it != order_requests.end();) {
            if (it->first == request_id ||
                (!resolved.empty() && it->second == resolved)) {
                it = order_requests.erase(it);
            } else {
                ++it;
            }
        }
        return resolved;
    }

    bool take_order_ack(const std::string& rid) {
        return order_rids.erase(rid) != 0;
    }

    bool take_cancel_ack(const std::string& rid) {
        return cancel_rids.erase(rid) != 0;
    }
};

inline bool order_insert_ack_success(char order_status) {
    return order_status != THOST_FTDC_OST_Canceled;
}

/// Build a cancel action using cached order metadata. Orders loaded by a
/// gateway snapshot have no cached input order, so ExchangeID/InstrumentID/
/// OrderSysID/FrontID/SessionID must come from the cached order.
inline CThostFtdcInputOrderActionField build_cancel_action(
    const std::string& broker_id,
    const std::string& user_id,
    const std::string& rid,
    int default_front_id,
    int default_session_id,
    const std::map<std::string, CThostFtdcInputOrderField>& inputs,
    const std::map<std::string, CThostFtdcOrderField>& orders) {
    CThostFtdcInputOrderActionField action{};
    copy_ctp_field(action.BrokerID, sizeof(action.BrokerID), broker_id.c_str());
    copy_ctp_field(action.InvestorID, sizeof(action.InvestorID), user_id.c_str());
    copy_ctp_field(action.UserID, sizeof(action.UserID), user_id.c_str());
    copy_ctp_field(action.OrderRef, sizeof(action.OrderRef), rid.c_str());
    action.FrontID = default_front_id;
    action.SessionID = default_session_id;
    action.ActionFlag = THOST_FTDC_AF_Delete;
    const auto input = inputs.find(rid);
    if (input != inputs.end()) {
        copy_ctp_field(action.ExchangeID, sizeof(action.ExchangeID),
                       input->second.ExchangeID);
        copy_ctp_field(action.InstrumentID, sizeof(action.InstrumentID),
                       input->second.InstrumentID);
    }
    const auto cached = orders.find(rid);
    if (cached != orders.end()) {
        if (cached->second.ExchangeID[0] != '\0') {
            copy_ctp_field(action.ExchangeID, sizeof(action.ExchangeID),
                           cached->second.ExchangeID);
        }
        if (cached->second.InstrumentID[0] != '\0') {
            copy_ctp_field(action.InstrumentID, sizeof(action.InstrumentID),
                           cached->second.InstrumentID);
        }
        copy_ctp_field(action.OrderSysID, sizeof(action.OrderSysID),
                       cached->second.OrderSysID);
        if (cached->second.FrontID != 0) {
            action.FrontID = cached->second.FrontID;
        }
        if (cached->second.SessionID != 0) {
            action.SessionID = cached->second.SessionID;
        }
    }
    return action;
}

} // namespace tqsdk::ctp
