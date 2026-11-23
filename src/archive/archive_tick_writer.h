#pragma once

#include "tqsdk/archive/archive_db.h"
#include "tqsdk/base/pch.h"

#include <deque>
#include <mutex>
#include <set>
#include <thread>

namespace tqsdk::archive::detail {

struct TickIngestResult {
    std::size_t accepted   = 0;
    std::size_t duplicate  = 0;
    std::size_t invalid    = 0;
    std::size_t files      = 0;
    bool        duplicated = false;
};

/// tick 写入服务：HTTP/UDS 只入队，后台按 flush_interval 落 Parquet。
///
/// - 有界队列，满时拒绝新批次，向调用方返回背压；
/// - 按 exchange/year/month 分区，文件名带小时；
/// - 每个批次用 idempotency key 去重（进程内 LRU，重启后由 compact 去重）；
/// - `compact()` 把同目录多个分片合并成一个，供 compact_ticks job 调用。
class ArchiveTickWriter {
public:
    ArchiveTickWriter(ArchiveDb&                   db,
                      const std::filesystem::path& ticks_dir,
                      int                          flush_interval_ms = 1000,
                      int64_t                      rotation_bytes    = 256LL * 1024 * 1024,
                      std::size_t                  max_queue         = 100000,
                      std::size_t                  idempotency_cap   = 20000)
        : db_(db),
          ticks_dir_(ticks_dir),
          flush_interval_ms_(std::max(10, flush_interval_ms)),
          rotation_bytes_(std::max<int64_t>(0, rotation_bytes)),
          max_queue_(std::max<std::size_t>(1, max_queue)),
          idempotency_cap_(std::max<std::size_t>(1, idempotency_cap)) {}

    ~ArchiveTickWriter() { stop(); }

    void start() {
        if (running_.exchange(true)) {
            return;
        }
        worker_ = std::thread([this] { run(); });
    }

    void stop() {
        if (!running_.exchange(false)) {
            return;
        }
        cv_.notify_all();
        if (worker_.joinable()) {
            worker_.join();
        }
        flush();
    }

    TickIngestResult ingest_json(const nlohmann::json& request, std::string& error) {
        TickIngestResult result;
        if (!request.contains("ticks") || !request["ticks"].is_array()) {
            error = "ticks array is required";
            return result;
        }
        std::vector<Tick> ticks;
        ticks.reserve(request["ticks"].size());
        for (const auto& item : request["ticks"]) {
            try {
                auto tick = item.get<Tick>();
                if (tick.instrument_id.empty() || tick.datetime.empty()) {
                    ++result.invalid;
                    continue;
                }
                ticks.push_back(std::move(tick));
            } catch (...) {
                ++result.invalid;
            }
        }
        if (ticks.empty()) {
            return result;
        }

        std::string key;
        if (request.contains("idempotency_key") && request["idempotency_key"].is_string()) {
            key = request["idempotency_key"].get<std::string>();
        }

        std::lock_guard lock(mutex_);
        if (!key.empty() && seen_keys_.contains(key)) {
            result.duplicate  = ticks.size();
            result.duplicated = true;
            ++duplicates_;
            return result;
        }
        if (queue_.size() + ticks.size() > max_queue_) {
            error = "tick ingest queue full";
            return result;
        }
        if (!key.empty()) {
            remember_key(key);
        }
        queue_.insert(queue_.end(), ticks.begin(), ticks.end());
        result.accepted = ticks.size();
        cv_.notify_one();
        return result;
    }

    /// 合并 ticks_dir 下同目录的 Parquet 分片；输出文件写成功后才删除输入。
    std::size_t compact(std::string& error) {
        std::lock_guard lock(mutex_);
        if (!std::filesystem::exists(ticks_dir_)) {
            return 0;
        }
        std::map<std::filesystem::path, std::vector<std::filesystem::path>> groups;
        for (const auto& entry : std::filesystem::recursive_directory_iterator(ticks_dir_)) {
            if (entry.is_regular_file() && entry.path().extension() == ".parquet") {
                groups[entry.path().parent_path()].push_back(entry.path());
            }
        }
        std::size_t merged = 0;
        for (auto& [dir, files] : groups) {
            if (files.size() < 2) {
                continue;
            }
            std::sort(files.begin(), files.end());
            const auto  output = dir / fmt::format("part-compacted-{}.parquet", job_timestamp());
            std::string merge_error;
            if (!db_.merge_tick_parquet(files, output, merge_error)) {
                error = merge_error;
                return merged;
            }
            for (const auto& file : files) {
                std::error_code ec;
                std::filesystem::remove(file, ec);
            }
            ++merged;
        }
        return merged;
    }

    nlohmann::json metrics() const {
        std::lock_guard lock(mutex_);
        return nlohmann::json{{"queued", queue_.size()},
                              {"written", written_},
                              {"dropped", dropped_},
                              {"files", files_.load()},
                              {"duplicates", duplicates_},
                              {"keys", seen_keys_.size()}};
    }

private:
    static std::string job_timestamp() {
        const auto now = std::chrono::system_clock::now();
        const auto t   = std::chrono::system_clock::to_time_t(now);
        std::tm    tm{};
        localtime_r(&t, &tm);
        char buf[32];
        std::strftime(buf, sizeof(buf), "%Y%m%d%H%M%S", &tm);
        return buf;
    }

    static std::string exchange_from_symbol(const std::string& symbol) {
        const auto dot = symbol.find('.');
        if (dot != std::string::npos && symbol.find('@') == std::string::npos) {
            return symbol.substr(0, dot);
        }
        const auto at = symbol.rfind('@');
        if (at != std::string::npos) {
            const auto exchange_dot = symbol.find('.', at + 1);
            if (exchange_dot != std::string::npos) {
                return symbol.substr(at + 1, exchange_dot - at - 1);
            }
        }
        return "UNKNOWN";
    }

    std::filesystem::path partition_dir(const Tick& tick) const {
        const auto& datetime = tick.datetime;
        const auto  year     = datetime.size() >= 4 ? datetime.substr(0, 4) : "unknown";
        const auto  month    = datetime.size() >= 7 ? datetime.substr(5, 2) : "unknown";
        return ticks_dir_ / fmt::format("exchange={}", exchange_from_symbol(tick.instrument_id)) /
               fmt::format("year={}", year) / fmt::format("month={}", month);
    }

    void remember_key(const std::string& key) {
        seen_keys_.insert(key);
        key_order_.push_back(key);
        while (key_order_.size() > idempotency_cap_) {
            seen_keys_.erase(key_order_.front());
            key_order_.pop_front();
        }
    }

    void run() {
        while (running_.load()) {
            std::unique_lock lock(mutex_);
            cv_.wait_for(lock, std::chrono::milliseconds(flush_interval_ms_), [this] {
                return !running_.load() || !queue_.empty();
            });
            lock.unlock();
            flush();
        }
    }

    void flush() {
        std::map<std::filesystem::path, std::vector<Tick>> batches;
        {
            std::lock_guard lock(mutex_);
            while (!queue_.empty()) {
                auto tick = std::move(queue_.front());
                queue_.pop_front();
                batches[partition_dir(tick)].push_back(std::move(tick));
            }
        }
        if (batches.empty()) {
            return;
        }
        const std::size_t per_file =
            rotation_bytes_ > 0
                ? std::max<std::size_t>(1, static_cast<std::size_t>(rotation_bytes_ / 512))
                : std::numeric_limits<std::size_t>::max();
        for (auto& [dir, ticks] : batches) {
            for (std::size_t offset = 0; offset < ticks.size(); offset += per_file) {
                const auto        count = std::min(per_file, ticks.size() - offset);
                std::vector<Tick> batch(ticks.begin() + offset, ticks.begin() + offset + count);
                const auto        file =
                    dir /
                    fmt::format("part-{}-{:06}.parquet", job_timestamp(), files_.fetch_add(1));
                std::string error;
                if (!db_.write_ticks_parquet(batch, file, error)) {
                    SPDLOG_ERROR("[archive] tick flush failed: {}", error);
                    std::lock_guard lock(mutex_);
                    dropped_ += batch.size();
                    continue;
                }
                {
                    std::lock_guard lock(mutex_);
                    written_ += batch.size();
                }
            }
        }
    }

    ArchiveDb&               db_;
    std::filesystem::path    ticks_dir_;
    int                      flush_interval_ms_;
    int64_t                  rotation_bytes_;
    std::size_t              max_queue_;
    std::size_t              idempotency_cap_;
    mutable std::mutex       mutex_;
    std::condition_variable  cv_;
    std::deque<Tick>         queue_;
    std::set<std::string>    seen_keys_;
    std::deque<std::string>  key_order_;
    std::atomic<bool>        running_{false};
    std::thread              worker_;
    std::size_t              written_ = 0;
    std::size_t              dropped_ = 0;
    std::atomic<std::size_t> files_{0};
    std::size_t              duplicates_ = 0;
};

} // namespace tqsdk::archive::detail
