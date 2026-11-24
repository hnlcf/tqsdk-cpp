#pragma once

#include "tqsdk/archive/period.h"
#include "tqsdk/base/domain/kline.h"
#include "tqsdk/base/domain/tick.h"
#include "tqsdk/base/pch.h"

#include <mutex>

namespace tqsdk::archive {

struct ArchiveSeriesState {
    std::string symbol;
    int64_t     duration_ns        = 0;
    int64_t     earliest_ns        = 0;
    int64_t     latest_ns          = 0;
    int64_t     complete_before_ns = 0;
    bool        history_complete   = false;
    int64_t     last_probe_ns      = 0;
    std::string status;
    std::string last_error;
    int64_t     last_run_ns = 0;
};

struct ArchiveBarPage {
    std::vector<KlineBar> bars;
    bool                  has_more = false;
};

/// archive 的唯一 DuckDB 所有者。所有写操作/查询都经由本对象串行化。
///
/// tqsdk-archived 进程独占该对象；gw 不直接打开 DuckDB，只通过 archive HTTP
/// 服务访问。DuckDB 的跨进程模型不支持“一个进程读写、另一个进程只读”。
class ArchiveDb {
public:
    explicit ArchiveDb(const std::filesystem::path& path);
    ~ArchiveDb();

    ArchiveDb(const ArchiveDb&)            = delete;
    ArchiveDb& operator=(const ArchiveDb&) = delete;

    bool open(std::string& error);
    bool initialize(std::string& error);
    /// 应用 DuckDB 内存/临时目录上限；必须在 open() 后调用。
    bool apply_runtime_limits(const std::string&           memory_limit,
                              const std::filesystem::path& temp_directory,
                              const std::string&           max_temp_directory_size,
                              std::string&                 error);

    bool upsert_bars(const std::string&           symbol,
                     int64_t                      duration_ns,
                     const std::vector<KlineBar>& bars,
                     std::string_view             source,
                     std::string&                 error);

    std::expected<ArchiveBarPage, std::string>
    page_before(const std::string& symbol, int64_t duration_ns, int64_t before_ns, int limit);

    std::expected<std::vector<KlineBar>, std::string> page_range(const std::string& symbol,
                                                                 int64_t            duration_ns,
                                                                 int64_t            start_ns,
                                                                 int64_t            end_ns,
                                                                 int                limit);

    /// 读取一个 series 的全部 bar，供派生周期和 compact 使用。
    std::expected<std::vector<KlineBar>, std::string> all_bars(const std::string& symbol,
                                                               int64_t            duration_ns);

    bool upsert_state(const ArchiveSeriesState& state, std::string& error);
    std::expected<ArchiveSeriesState, std::string> series_state(const std::string& symbol,
                                                                int64_t            duration_ns);

    /// detailed=true 会扫描大表统计行数；HTTP /v1/status 使用 detailed=false。
    nlohmann::json status_json(bool detailed = true) const;

    /// 将一批 tick 写成独立 Parquet 文件。调用方负责分片文件名，不能追加到
    /// 已有 Parquet；分片文件由 archive 查询层用 read_parquet(glob) 统一读取。
    bool write_ticks_parquet(const std::vector<Tick>&     ticks,
                             const std::filesystem::path& file,
                             std::string&                 error);

    /// 从 ticks_dir 下的 Parquet 分片读取一个合约最近的 tick。
    std::expected<std::vector<Tick>, std::string>
    read_ticks(const std::filesystem::path& ticks_dir, const std::string& symbol, int limit);

    /// 将多个 tick Parquet 分片合并为一个文件；调用方负责删除旧文件。
    bool merge_tick_parquet(const std::vector<std::filesystem::path>& inputs,
                            const std::filesystem::path&              output,
                            std::string&                              error);

    const std::filesystem::path& path() const { return path_; }

private:
    struct Impl;

    std::filesystem::path path_;
    std::unique_ptr<Impl> impl_;
    mutable std::mutex    mutex_;
    mutable std::mutex    read_mutex_;
};

} // namespace tqsdk::archive
