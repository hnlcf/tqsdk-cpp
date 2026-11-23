#pragma once

#include "tqsdk/base/domain/tick.h"

#include <memory>

namespace tqsdk {

/// TqApi tick -> archive HTTP 的批量 sink。
///
/// 热路径只把 Tick 放到有界队列，实际 HTTP 发送在独立线程完成；队列满时丢弃
/// 最旧 tick 并计数，避免阻塞行情合并。archive 侧通过
/// `POST /v1/ticks/ingest` 写入 Parquet。
class ArchiveTickSink {
public:
    struct Options {
        std::string endpoint;
        std::string token;
        std::size_t batch_size        = 500;
        int         flush_interval_ms = 1000;
        std::size_t max_queue         = 200000;
    };

    explicit ArchiveTickSink(Options options);
    ~ArchiveTickSink();

    ArchiveTickSink(const ArchiveTickSink&)            = delete;
    ArchiveTickSink& operator=(const ArchiveTickSink&) = delete;

    void on_tick(const Tick& tick);
    /// 停止后台线程并尽力发送剩余队列。
    void stop();

    nlohmann::json metrics() const;

private:
    struct Impl;
    std::unique_ptr<Impl> impl_;
};

} // namespace tqsdk
