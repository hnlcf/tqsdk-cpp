#pragma once

#include "tqsdk/base/pch.h"

#include "tqsdk/base/constants.h"
#include "tqsdk/ipc/protocol.h"

namespace tqsdk {

enum class MdKind {
    None,
    Tq,
    Ctp,
    Remote,
    Mock,
    Archive,
    Composite,
};

enum class TdKind {
    None,
    Sim,
    Ctp,
    Tq,
    Remote,
    Mock,
};

enum class IpcTransport {
    Uds,
    Tcp
};

struct IpcTlsIdentity {
    std::string cert_file;
    std::string key_file;
};

struct IpcTlsConfig {
    bool           enabled = false;
    std::string    ca_file;
    std::string    server_name;
    bool           verify_peer         = true;
    bool           require_client_cert = true;
    std::string    min_version         = "1.3";
    IpcTlsIdentity gateway;
    IpcTlsIdentity node;
};

/// 一组 gw/node IPC 交互的完整配置。
struct IpcConfig {
    std::string        name      = "gw";
    IpcTransport       transport = IpcTransport::Uds;
    std::string        socket    = "/tmp/tqsdk-gw.sock";
    std::string        tcp_host  = "127.0.0.1";
    uint16_t           tcp_port  = 0;
    ipc::FrameEncoding encoding  = ipc::FrameEncoding::MessagePack;
    IpcTlsConfig       tls;

    std::chrono::milliseconds handshake_timeout{std::chrono::seconds(5)};
    std::chrono::milliseconds heartbeat_interval{std::chrono::seconds(5)};
    std::chrono::milliseconds heartbeat_timeout{std::chrono::seconds(15)};
};

struct TqMdConfig {
    std::string host     = "free-openmd.shinnytech.com";
    std::string port     = "443";
    std::string path     = "/t/md/front/mobile";
    bool        auto_url = false;
};

struct ArchiveMdConfig {
    std::string endpoint = "http://127.0.0.1:18093";
    std::string token;
};

struct MdConfig {
    MdKind          kind = MdKind::None;
    TqMdConfig      tq;
    ArchiveMdConfig archive;
    // Composite 只用于 node 的直接引擎：live quote/trade 走 TQ，
    // 历史 K 线由 node HistoryRouter archive-first，gw 不接受 composite。
    bool archive_first = true;
    bool tq_fallback   = true;
};

struct SimSpec {
    std::string symbol;
    double      volume_multiple    = 1.0;
    double      price_tick         = 0.0;
    double      margin_rate        = 0.1;
    double      commission_rate    = 0.0;
    double      commission_per_lot = 0.0;
};

struct SimConfig {
    double                        initial_balance = 1'000'000.0;
    std::vector<SimSpec>          specs;
    std::map<std::string, double> last_prices;
};

struct TqTdConfig {
    std::string broker_name;
    std::string account_id;
    std::string password;
    std::string broker_id;
    std::string front_url;
    std::string td_url;
    std::string account_key;
};

struct TdConfig {
    TdKind                    kind = TdKind::None;
    SimConfig                 sim;
    TqTdConfig                tq;
    bool                      auto_url = false;
    std::chrono::milliseconds ack_timeout{std::chrono::seconds(10)};
    bool                      shfe_market_as_limit = true;
};

/// 行情/交易引擎的共通配置。CTP 前置参数属于 gateway，不再污染 node
/// 的引擎配置；见 gateway_model.h。
struct EngineConfig {
    IpcConfig ipc;
    MdConfig  md;
    TdConfig  td;
};

} // namespace tqsdk
