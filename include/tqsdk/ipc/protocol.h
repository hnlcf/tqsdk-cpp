#pragma once

#include "tqsdk/base/pch.h"

#include "tqsdk/base/gateway/trading_gateway.h" // InsertOrderReq / CancelOrderReq / CommandAck
#include "codec.h"                              // 序列化抽象（JSON / MessagePack ...）
#include "frame.h"

namespace tqsdk {
namespace ipc {

using json = ::nlohmann::json;

// ---------------------------------------------------------------------------
// 非有限 double 的兼容序列化
// ---------------------------------------------------------------------------
// JSON 无法表示 NaN/Inf：nlohmann 会把它们序列化为 null。语义上"未知价格"
// （kUnknownDouble = NaN）等价于"无值"，故约定：
//   编码：非有限 -> null；有限 -> 数值
//   解码：null / 缺省 -> NaN(kUnknownDouble)；数值 -> 该值
// 用于 limit_price 等"可能未知"的价格字段，避免 null -> double 抛异常。
inline json to_json_opt_double(double v, double unknown = kUnknownDouble) {
    if (!std::isfinite(v)) {
        return json(nullptr);
    }
    return json(v);
}
inline double
from_json_opt_double(const json& j, const char* key, double unknown = kUnknownDouble) {
    if (!j.contains(key) || j.at(key).is_null()) {
        return unknown;
    }
    return j.at(key).get<double>();
}

// ============================================================================
// IPC 协议消息体（body）定义
// ----------------------------------------------------------------------------
// 帧格式固定为 [len u32 BE][type u8][encoding u8][payload]，payload 为下面对应
// FrameType 的 JSON 编码。本文件定义每类帧的 body 结构，并提供：
//   - 各字段的 to_json / from_json
//   - encode_frame(type, ...) 构造 JSON 字符串/字节
//   - decode_frame(ReceivedFrame) 校验 type/encoding 后解析出结构
//
// 设计约定：
//   * 握手/订阅/命令/心跳/关闭等"控制面"消息有强类型 body；
//   * MarketDataPush / TradePush 的 body 是"网关内部 diff JSON"（与天勤 rtn_data
//     同构），用 json::object 直接承载，不在此处细化字段；
//   * 尚未落地的帧（Snapshot/Diff/GatewayEvent/QueryOrders/QueryOrdersAck）保留
//     定义：用 OpaqueBody{json} 透传，便于未来平滑接入而不改协议头。
// ============================================================================

// ---------------------------------------------------------------------------
// 角色与服务标识
// ---------------------------------------------------------------------------

/// 连接发起方角色，用于 Hello 握手校验。
enum class IpcRole : uint8_t {
    Gateway = 1, ///< 接入进程（gw）
    Node    = 2, ///< 数据服务进程（node: core+serve）
};
DEFINE_ENUM_JSON_SERIALIZE(IpcRole)

/// Hello 默认协议版本；future 不兼容升级时递增。
inline constexpr int kIpcProtocolVersion = 1;

// ---------------------------------------------------------------------------
// 握手
// ---------------------------------------------------------------------------

struct HelloBody {
    int         version = kIpcProtocolVersion;
    IpcRole     role    = IpcRole::Gateway;
    std::string name; ///< 实例名（用于日志/多连接辨识）
};
inline void to_json(json& j, const HelloBody& m) {
    j = json{{"version", m.version}, {"role", m.role}, {"name", m.name}};
}
inline void from_json(const json& j, HelloBody& m) {
    m.version = j.at("version").get<int>();
    m.role    = j.at("role").get<IpcRole>();
    m.name    = j.value("name", std::string{});
}

struct HelloAckBody {
    bool        ok = false;
    std::string error; ///< ok == false 时有效
};
inline void to_json(json& j, const HelloAckBody& m) {
    j = json{{"ok", m.ok}, {"error", m.error}};
}
inline void from_json(const json& j, HelloAckBody& m) {
    m.ok    = j.at("ok").get<bool>();
    m.error = j.value("error", std::string{});
}

// ---------------------------------------------------------------------------
// 订阅
// ---------------------------------------------------------------------------

/// 一个 K 线订阅项。
struct KlineSub {
    InstrumentId symbol      = {};
    int64_t      duration_ns = 0;
    int          view_width  = 0;
};
inline void to_json(json& j, const KlineSub& m) {
    j = json{{"symbol", m.symbol}, {"duration_ns", m.duration_ns}, {"view_width", m.view_width}};
}
inline void from_json(const json& j, KlineSub& m) {
    m.symbol      = j.at("symbol").get<InstrumentId>();
    m.duration_ns = j.at("duration_ns").get<int64_t>();
    m.view_width  = j.at("view_width").get<int>();
}

struct SubscribeBody {
    std::vector<InstrumentId> symbols; ///< 盘口订阅
    std::vector<KlineSub>     klines;  ///< K 线订阅
    /// false=订阅（默认，兼容旧帧）；true=退订 symbols/klines。
    /// 退订用于 WebSocket 下游引用计数归零时向远端网关释放订阅。
    bool release = false;
};
inline void to_json(json& j, const SubscribeBody& m) {
    j = json{{"symbols", m.symbols}, {"klines", m.klines}, {"release", m.release}};
}
inline void from_json(const json& j, SubscribeBody& m) {
    m.symbols = j.value("symbols", std::vector<InstrumentId>{});
    m.klines  = j.value("klines", std::vector<KlineSub>{});
    m.release = j.value("release", false);
}

struct SubscribeAckBody {
    bool        ok = false;
    std::string error;
};
inline void to_json(json& j, const SubscribeAckBody& m) {
    j = json{{"ok", m.ok}, {"error", m.error}};
}
inline void from_json(const json& j, SubscribeAckBody& m) {
    m.ok    = j.at("ok").get<bool>();
    m.error = j.value("error", std::string{});
}

// ---------------------------------------------------------------------------
// 流序号 / 断线恢复
// ---------------------------------------------------------------------------

/// 业务流类别。md 可重建，td 必须对账/重放。
enum class StreamKind : uint8_t {
    Md = 0,
    Td = 1,
};
DEFINE_ENUM_JSON_SERIALIZE(StreamKind)

/// 每条业务流上的单调序号；epoch 标识 gw 侧流实例（重连/重启后变化）。
struct StreamMeta {
    std::string epoch;
    uint64_t    seq = 0;
};
inline void to_json(json& j, const StreamMeta& m) {
    j = json{{"epoch", m.epoch}, {"seq", m.seq}};
}
inline void from_json(const json& j, StreamMeta& m) {
    m.epoch = j.value("epoch", std::string{});
    m.seq   = j.value("seq", uint64_t{0});
}

/// node -> gateway：新连接上请求从指定 seq 继续。
struct ResumeBody {
    std::string epoch;           ///< node 上次看到的 epoch
    uint64_t    md_next_seq = 0; ///< 期望的下一条 md seq；0 表示无历史
    uint64_t    td_next_seq = 0; ///< 期望的下一条 td seq；0 表示无历史
};
inline void to_json(json& j, const ResumeBody& m) {
    j = json{{"epoch", m.epoch}, {"md_next_seq", m.md_next_seq}, {"td_next_seq", m.td_next_seq}};
}
inline void from_json(const json& j, ResumeBody& m) {
    m.epoch       = j.value("epoch", std::string{});
    m.md_next_seq = j.value("md_next_seq", uint64_t{0});
    m.td_next_seq = j.value("td_next_seq", uint64_t{0});
}

/// gateway -> node：每条流是否成功 replay；失败时消费端走 resync/reconcile。
struct ResumeAckBody {
    std::string epoch;
    bool        md_replay            = false;
    bool        td_replay            = false;
    uint64_t    md_from_seq          = 0;
    uint64_t    td_from_seq          = 0;
    bool        td_snapshot_required = false;
    std::string error;
};
inline void to_json(json& j, const ResumeAckBody& m) {
    j = json{{"epoch", m.epoch},
             {"md_replay", m.md_replay},
             {"td_replay", m.td_replay},
             {"md_from_seq", m.md_from_seq},
             {"td_from_seq", m.td_from_seq},
             {"td_snapshot_required", m.td_snapshot_required},
             {"error", m.error}};
}
inline void from_json(const json& j, ResumeAckBody& m) {
    m.epoch                = j.value("epoch", std::string{});
    m.md_replay            = j.value("md_replay", false);
    m.td_replay            = j.value("td_replay", false);
    m.md_from_seq          = j.value("md_from_seq", uint64_t{0});
    m.td_from_seq          = j.value("td_from_seq", uint64_t{0});
    m.td_snapshot_required = j.value("td_snapshot_required", false);
    m.error                = j.value("error", std::string{});
}

// ---------------------------------------------------------------------------
// 行情 / 交易推送（payload 为内部 diff JSON，原样承载）
// ---------------------------------------------------------------------------

/// 行情推送类别：与进程内 MarketDataEvent::Kind 语义对齐，让 RemoteMdGateway
/// 能在对端还原出正确的事件类型（而不只是个 diff）。
enum class MdPushKind : uint8_t {
    Diff  = 0, ///< 普通行情 diff
    Kline = 1, ///< K 线 diff
};
DEFINE_ENUM_JSON_SERIALIZE(MdPushKind)

struct MarketDataPushBody {
    StreamMeta meta;                    ///< epoch + seq（0 表示旧对端未提供）
    MdPushKind kind = MdPushKind::Diff; ///< 事件类别（默认 Diff）
    json       data = json::object();   ///< 与天勤 rtn_data 同构的行情 diff
};
inline void to_json(json& j, const MarketDataPushBody& m) {
    j = json{{"meta", m.meta}, {"kind", m.kind}, {"data", m.data}};
}
inline void from_json(const json& j, MarketDataPushBody& m) {
    // 兼容旧帧：若没有 kind/data 包裹，则整体视作 data（旧格式为裸 diff）。
    if (j.is_object() && j.contains("kind") && j.contains("data")) {
        m.meta = j.value("meta", StreamMeta{});
        m.kind = j.at("kind").get<MdPushKind>();
        m.data = j.at("data");
    } else {
        m.meta = StreamMeta{};
        m.kind = MdPushKind::Diff;
        m.data = j;
    }
}

/// 交易推送类别：对齐 TradeEvent::Kind。
enum class TradePushKind : uint8_t {
    Diff = 0, ///< 订单/成交/账户 diff（含 user.*）
};
DEFINE_ENUM_JSON_SERIALIZE(TradePushKind)

struct TradePushBody {
    StreamMeta    meta; ///< epoch + seq
    TradePushKind kind = TradePushKind::Diff;
    json          data = json::object(); ///< 含 user.orders / user.trades / user.accounts 等
};
inline void to_json(json& j, const TradePushBody& m) {
    j = json{{"meta", m.meta}, {"kind", m.kind}, {"data", m.data}};
}
inline void from_json(const json& j, TradePushBody& m) {
    if (j.is_object() && j.contains("kind") && j.contains("data")) {
        m.meta = j.value("meta", StreamMeta{});
        m.kind = j.at("kind").get<TradePushKind>();
        m.data = j.at("data");
    } else {
        m.meta = StreamMeta{};
        m.kind = TradePushKind::Diff;
        m.data = j;
    }
}

/// gateway -> node：交易状态完整快照（对账失败/新连接时使用）。
/// data 为完整 trade diff，可带 "reset": true 让消费端先清空本地交易实体。
struct TradeSnapshotBody {
    StreamMeta meta; ///< epoch + seq（快照本身也占一个 td seq）
    json       data  = json::object();
    bool       ready = true; ///< false: 网关重连时下发的旧缓存，尚未完成最新查询
};
inline void to_json(json& j, const TradeSnapshotBody& m) {
    j = json{{"meta", m.meta}, {"data", m.data}, {"ready", m.ready}};
}
inline void from_json(const json& j, TradeSnapshotBody& m) {
    m.meta  = j.value("meta", StreamMeta{});
    m.data  = j.value("data", json::object());
    m.ready = j.value("ready", true);
}

// ---------------------------------------------------------------------------
// 网关事件（连接状态 / 错误）：gateway -> core，再转给 strategy
// ---------------------------------------------------------------------------

/// 网关连接状态事件类别。
enum class GatewayEventKind : uint8_t {
    Connected    = 0, ///< 与柜台/服务器已连接
    Disconnected = 1, ///< 与柜台/服务器断开
    Error        = 2, ///< 网关内部错误
};
DEFINE_ENUM_JSON_SERIALIZE(GatewayEventKind)

struct GatewayEventBody {
    GatewayEventKind kind = GatewayEventKind::Connected;
    std::string      text; ///< kind == Error / Disconnected 时的人类可读描述
};
inline void to_json(json& j, const GatewayEventBody& m) {
    j = json{{"kind", m.kind}, {"text", m.text}};
}
inline void from_json(const json& j, GatewayEventBody& m) {
    m.kind = j.at("kind").get<GatewayEventKind>();
    m.text = j.value("text", std::string{});
}

// ---------------------------------------------------------------------------
// 命令（下单 / 撤单）
// ---------------------------------------------------------------------------

/// 命令操作类型。
enum class CommandOp : uint8_t {
    InsertOrder = 1,
    CancelOrder = 2,
};
DEFINE_ENUM_JSON_SERIALIZE(CommandOp)

struct CommandBody {
    CommandOp op = CommandOp::InsertOrder;

    // op == InsertOrder 时有效
    OrderId        rid = {}; ///< 本地订单号（回执关联键）
    InsertOrderReq insert;

    // op == CancelOrder 时有效
    CancelOrderReq cancel;
};
inline void to_json(json& j, const CommandBody& m) {
    j = json{{"op", m.op}};
    // rid 是命令的唯一关联键（回执据此匹配），两种 op 均需携带。
    j["rid"] = m.rid;
    switch (m.op) {
    case CommandOp::InsertOrder:
        j["insert"] = json{{"instrument_id", m.insert.instrument_id},
                           {"exchange_id", m.insert.exchange_id},
                           {"direction", m.insert.direction},
                           {"offset", m.insert.offset},
                           {"price_type", m.insert.price_type},
                           {"limit_price", to_json_opt_double(m.insert.limit_price)},
                           {"time_cond", m.insert.time_cond},
                           {"volume_cond", m.insert.volume_cond},
                           {"advanced", m.insert.advanced},
                           {"offset_leg2", m.insert.offset_leg2},
                           {"volume", m.insert.volume},
                           {"min_volume", m.insert.min_volume}};
        break;
    case CommandOp::CancelOrder:
        j["cancel"] = json{{"order_id", m.cancel.order_id},
                           {"exchange_order_id", m.cancel.exchange_order_id}};
        break;
    }
}
inline void from_json(const json& j, CommandBody& m) {
    m.op  = j.at("op").get<CommandOp>();
    m.rid = j.value("rid", OrderId{});
    switch (m.op) {
    case CommandOp::InsertOrder: {
        const json& ins        = j.at("insert");
        m.insert.instrument_id = ins.at("instrument_id").get<InstrumentId>();
        m.insert.exchange_id   = ins.value("exchange_id", ExchangeId{});
        m.insert.direction     = ins.at("direction").get<Direction>();
        m.insert.offset        = ins.at("offset").get<Offset>();
        m.insert.price_type    = ins.at("price_type").get<PriceType>();
        m.insert.limit_price   = from_json_opt_double(ins, "limit_price");
        m.insert.time_cond     = ins.at("time_cond").get<TimeCondition>();
        m.insert.volume_cond   = ins.at("volume_cond").get<VolumeCondition>();
        m.insert.advanced      = ins.value("advanced", AdvancedOrder::NONE);
        m.insert.offset_leg2   = ins.value("offset_leg2", std::string{});
        m.insert.volume        = ins.at("volume").get<uint64_t>();
        m.insert.min_volume    = ins.value("min_volume", uint64_t{0});
        break;
    }
    case CommandOp::CancelOrder: {
        const json& c              = j.at("cancel");
        m.cancel.order_id          = c.at("order_id").get<OrderId>();
        m.cancel.exchange_order_id = c.value("exchange_order_id", std::string{});
        break;
    }
    }
}

struct CommandAckBody {
    CommandAck ack; ///< 复用 trading_gateway.h 的 CommandAck
};
inline void to_json(json& j, const CommandAckBody& m) {
    j = json{
        {"success", m.ack.success}, {"order_id", m.ack.order_id}, {"error_msg", m.ack.error_msg}};
}
inline void from_json(const json& j, CommandAckBody& m) {
    m.ack.success   = j.at("success").get<bool>();
    m.ack.order_id  = j.value("order_id", OrderId{});
    m.ack.error_msg = j.value("error_msg", std::string{});
}

// ---------------------------------------------------------------------------
// 通用服务调用（TqAuth / 其他网关附属组件）
// ---------------------------------------------------------------------------

/// node -> gateway：按服务名与方法调用网关侧组件。
/// gateway 顶层负责把请求路由到 md/td 之外的 service registry。
struct ServiceRequest {
    uint64_t    rid = 0;
    std::string service;
    std::string method;
    json        params = json::object();
};
inline void to_json(json& j, const ServiceRequest& m) {
    j = json{{"rid", m.rid}, {"service", m.service}, {"method", m.method}, {"params", m.params}};
}
inline void from_json(const json& j, ServiceRequest& m) {
    m.rid     = j.value("rid", uint64_t{0});
    m.service = j.value("service", std::string{});
    m.method  = j.value("method", std::string{});
    m.params  = j.value("params", json::object());
}

struct ServiceResponse {
    uint64_t    rid    = 0;
    bool        ok     = false;
    json        result = json::object();
    std::string error;
};
inline void to_json(json& j, const ServiceResponse& m) {
    j = json{{"rid", m.rid}, {"ok", m.ok}, {"result", m.result}, {"error", m.error}};
}
inline void from_json(const json& j, ServiceResponse& m) {
    m.rid    = j.value("rid", uint64_t{0});
    m.ok     = j.value("ok", false);
    m.result = j.value("result", json::object());
    m.error  = j.value("error", std::string{});
}

// ---------------------------------------------------------------------------
// 心跳 / 关闭
// ---------------------------------------------------------------------------

struct HeartbeatBody {}; ///< 空 body
inline void to_json(json& j, const HeartbeatBody&) {
    j = json::object();
}
inline void from_json(const json& j, HeartbeatBody&) {
    if (!j.is_object() && !j.is_null()) {
        throw std::invalid_argument("Heartbeat body must be object");
    }
}

struct GoodbyeBody {
    std::string reason;
};
inline void to_json(json& j, const GoodbyeBody& m) {
    j = json{{"reason", m.reason}};
}
inline void from_json(const json& j, GoodbyeBody& m) {
    m.reason = j.value("reason", std::string{});
}

// ---------------------------------------------------------------------------
// 保留帧（尚未落地）：统一用 OpaqueBody 透传 raw json
//   Snapshot / Diff / GatewayEvent / QueryOrders / QueryOrdersAck
// ---------------------------------------------------------------------------

struct OpaqueBody {
    json data = json::object();
};
inline void to_json(json& j, const OpaqueBody& m) {
    j = m.data;
}
inline void from_json(const json& j, OpaqueBody& m) {
    m.data = j;
}

// ---------------------------------------------------------------------------
// FrameType -> body 类型映射
// ---------------------------------------------------------------------------

/// 强类型 body 的 variant：覆盖当前已落地的消息类型。
using FrameBody = std::variant<HelloBody,
                               HelloAckBody,
                               SubscribeBody,
                               SubscribeAckBody,
                               MarketDataPushBody,
                               TradePushBody,
                               TradeSnapshotBody,
                               ResumeBody,
                               ResumeAckBody,
                               CommandBody,
                               CommandAckBody,
                               GatewayEventBody,
                               HeartbeatBody,
                               GoodbyeBody,
                               ServiceRequest,
                               ServiceResponse>;

/// 与 FrameType 一一对应的 body 类型（含保留帧用 OpaqueBody）。
template <FrameType T>
struct BodyFor;
template <>
struct BodyFor<FrameType::Hello> {
    using type = HelloBody;
};
template <>
struct BodyFor<FrameType::HelloAck> {
    using type = HelloAckBody;
};
template <>
struct BodyFor<FrameType::Subscribe> {
    using type = SubscribeBody;
};
template <>
struct BodyFor<FrameType::SubscribeAck> {
    using type = SubscribeAckBody;
};
template <>
struct BodyFor<FrameType::MarketDataPush> {
    using type = MarketDataPushBody;
};
template <>
struct BodyFor<FrameType::TradePush> {
    using type = TradePushBody;
};
template <>
struct BodyFor<FrameType::TradeSnapshot> {
    using type = TradeSnapshotBody;
};
template <>
struct BodyFor<FrameType::Resume> {
    using type = ResumeBody;
};
template <>
struct BodyFor<FrameType::ResumeAck> {
    using type = ResumeAckBody;
};
template <>
struct BodyFor<FrameType::Command> {
    using type = CommandBody;
};
template <>
struct BodyFor<FrameType::CommandAck> {
    using type = CommandAckBody;
};
template <>
struct BodyFor<FrameType::Heartbeat> {
    using type = HeartbeatBody;
};
template <>
struct BodyFor<FrameType::HeartbeatAck> {
    using type = HeartbeatBody;
};
template <>
struct BodyFor<FrameType::Goodbye> {
    using type = GoodbyeBody;
};
template <>
struct BodyFor<FrameType::ServiceRequest> {
    using type = ServiceRequest;
};
template <>
struct BodyFor<FrameType::ServiceResponse> {
    using type = ServiceResponse;
};
// 保留帧（尚未落地）：统一 OpaqueBody 透传
template <>
struct BodyFor<FrameType::Snapshot> {
    using type = OpaqueBody;
};
template <>
struct BodyFor<FrameType::Diff> {
    using type = OpaqueBody;
};
template <>
struct BodyFor<FrameType::GatewayEvent> {
    using type = GatewayEventBody;
};
template <>
struct BodyFor<FrameType::QueryOrders> {
    using type = OpaqueBody;
};
template <>
struct BodyFor<FrameType::QueryOrdersAck> {
    using type = OpaqueBody;
};

// ---------------------------------------------------------------------------
// 编解码帮助函数（委托给 ICodec，线上格式可替换：JSON / MessagePack ...）
// ---------------------------------------------------------------------------

/// 把 body 编码成线上字节（默认 JSON）。返回的字节可直接作为
/// IIpcChannel::async_send 的 payload（encoding 需与所用 codec 一致）。
/// body 先经 to_json 变成中性 DOM，再交给 codec 序列化，故与具体格式无关。
template <typename Body>
std::vector<uint8_t> encode_body(const Body& body, FrameEncoding encoding = kDefaultEncoding) {
    nlohmann::json dom = body;
    return codec_for(encoding).encode(dom);
}

/// 按 frame、用与 frame.encoding 一致的 codec 把 payload 还原成 DOM，再 get<Body>。
/// payload 非法 / 字段缺失 / 类型不符 均抛 std::runtime_error。
template <typename Body>
Body decode_body(const ReceivedFrame& frame) {
    nlohmann::json dom = codec_for(frame.encoding).decode(frame.payload);
    try {
        return dom.get<Body>();
    } catch (const nlohmann::json::exception& e) {
        throw std::runtime_error(std::string("decode_body: field mismatch: ") + e.what());
    }
}

/// 便捷：校验 frame.type 后解码成对应 FrameType 的强类型 body。
template <FrameType T>
typename BodyFor<T>::type decode_as(const ReceivedFrame& frame) {
    if (frame.type != T) {
        throw std::runtime_error(fmt::format("decode_as: frame type mismatch (expected {}, got {})",
                                             static_cast<int>(T),
                                             static_cast<int>(frame.type)));
    }
    return decode_body<typename BodyFor<T>::type>(frame);
}

/// 一步到位：给定 FrameType + body 产出 (encoding, payload) 二元组，
/// 供调用方组装 async_send。类型与 FrameType 不匹配时编译期即报错
/// （因为 encode_body 的 Body 由调用方显式给出、T 仅用于校验语义）。
template <FrameType T, typename Body>
std::pair<FrameEncoding, std::vector<uint8_t>>
encode_frame(const Body& body, FrameEncoding encoding = kDefaultEncoding) {
    static_assert(std::is_same_v<Body, typename BodyFor<T>::type>,
                  "encode_frame<T>: Body 与 FrameType 不匹配");
    return {encoding, encode_body(body, encoding)};
}

} // namespace ipc
} // namespace tqsdk
