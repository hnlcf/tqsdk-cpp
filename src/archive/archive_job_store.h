#pragma once

#include "tqsdk/base/db/sqlite.h"
#include "tqsdk/base/pch.h"

#include <fmt/format.h>

namespace tqsdk::archive::detail {

inline int64_t job_now_ns() {
    return std::chrono::duration_cast<std::chrono::nanoseconds>(
               std::chrono::system_clock::now().time_since_epoch())
        .count();
}

struct DaemonJob {
    std::string       id;
    std::string       kind;
    nlohmann::json    params;
    std::string       state = "queued";
    nlohmann::json    result;
    std::string       error;
    std::string       stage = "queued";
    std::atomic<bool> cancel{false};
    int               priority    = 0;
    int               progress    = 0;
    int64_t           created_ns  = 0;
    int64_t           started_ns  = 0;
    int64_t           finished_ns = 0;
};

/// daemon job 队列 + SQLite journal。
///
/// 队列本身在内存中；状态变化同步写 jobs.sqlite3。重启时 queued/running 的
/// 未完成任务会重新入队；running 任务按幂等 upsert 语义重放。
class JobStore {
public:
    explicit JobStore(int max_queued = 64, std::filesystem::path journal = {})
        : max_queued_(max_queued),
          journal_path_(std::move(journal)) {
        if (!journal_path_.empty()) {
            try {
                db_ = std::make_unique<db::Sqlite>(journal_path_);
                db_->configure_writer();
                db_->exec(R"SQL(
CREATE TABLE IF NOT EXISTS jobs (
    id TEXT PRIMARY KEY,
    kind TEXT NOT NULL,
    params TEXT NOT NULL,
    state TEXT NOT NULL,
    stage TEXT NOT NULL,
    priority INTEGER NOT NULL DEFAULT 0,
    progress INTEGER NOT NULL DEFAULT 0,
    cancel INTEGER NOT NULL DEFAULT 0,
    result TEXT NOT NULL DEFAULT '{}',
    error TEXT NOT NULL DEFAULT '',
    created_ns INTEGER NOT NULL,
    started_ns INTEGER NOT NULL DEFAULT 0,
    finished_ns INTEGER NOT NULL DEFAULT 0
);
CREATE INDEX IF NOT EXISTS idx_jobs_state ON jobs(state);
)SQL");
                load();
            } catch (const std::exception& e) {
                SPDLOG_ERROR(
                    "[archive] job journal open failed {}: {}", journal_path_.string(), e.what());
                db_.reset();
            }
        }
    }

    std::string submit(std::string kind, nlohmann::json params, int priority = 0) {
        std::lock_guard lock(mutex_);
        return submit_locked(std::move(kind), std::move(params), priority);
    }

    /// 相同 kind + params 已有 queued/running 时不再重复入队。
    ///
    /// update scheduler 使用它，避免周期任务在慢更新时堆满队列并把 backfill
    /// 永久压在后面。
    std::optional<std::string>
    submit_unique(std::string kind, nlohmann::json params, int priority = 0) {
        std::lock_guard lock(mutex_);
        for (const auto& job : jobs_) {
            if ((job->state == "queued" || job->state == "running") && job->kind == kind &&
                job->params == params) {
                return std::nullopt;
            }
        }
        return submit_locked(std::move(kind), std::move(params), priority);
    }

    /// 启动恢复时清掉重复的 queued job：running 的同参数任务保留，queued 的
    /// 同参数副本只保留最早一个。避免旧 journal 里堆积的 update 饿死 backfill。
    int cancel_duplicate_queued() {
        std::lock_guard       lock(mutex_);
        std::set<std::string> active;
        for (const auto& job : jobs_) {
            if (job->state == "running") {
                active.insert(job_key(*job));
            }
        }
        std::set<std::string> kept;
        int                   cancelled = 0;
        for (auto& job : jobs_) {
            if (job->state != "queued") {
                continue;
            }
            const auto key = job_key(*job);
            if (active.contains(key) || !kept.insert(key).second) {
                job->cancel      = true;
                job->state       = "cancelled";
                job->stage       = "cancelled";
                job->finished_ns = job_now_ns();
                if (db_) {
                    persist(*job);
                }
                ++cancelled;
            }
        }
        if (cancelled > 0) {
            SPDLOG_INFO("[archive] cancelled {} duplicate queued jobs", cancelled);
        }
        return cancelled;
    }

    /// 旧版 scheduler 用 priority=100 提交周期 update，会让用户 backfill
    /// 长期排队；升级后启动时把这些遗留 update 降回 FIFO 优先级。
    int normalize_update_priorities(int from_priority = 100, int to_priority = 0) {
        std::lock_guard lock(mutex_);
        int             changed = 0;
        for (auto& job : jobs_) {
            if (job->kind == "update" && (job->state == "queued" || job->state == "running") &&
                job->priority == from_priority) {
                job->priority = to_priority;
                if (db_) {
                    persist(*job);
                }
                ++changed;
            }
        }
        if (changed > 0) {
            SPDLOG_INFO("[archive] normalized {} legacy update priority {} -> {}",
                        changed,
                        from_priority,
                        to_priority);
        }
        return changed;
    }

    std::shared_ptr<DaemonJob> take_queued() {
        std::lock_guard            lock(mutex_);
        std::shared_ptr<DaemonJob> best;
        for (auto& job : jobs_) {
            if (job->state != "queued") {
                continue;
            }
            if (!best || job->priority > best->priority ||
                (job->priority == best->priority && job->created_ns < best->created_ns)) {
                best = job;
            }
        }
        if (best) {
            best->state      = "running";
            best->stage      = "running";
            best->started_ns = job_now_ns();
            if (db_) {
                persist(*best);
            }
        }
        return best;
    }

    void
    finish(const std::string& id, std::string state, nlohmann::json result, std::string error) {
        std::lock_guard lock(mutex_);
        for (auto& job : jobs_) {
            if (job->id == id) {
                job->state  = std::move(state);
                job->stage  = job->state;
                job->result = std::move(result);
                job->error  = std::move(error);
                if (job->state == "succeeded") {
                    job->progress = 100;
                }
                job->finished_ns = job_now_ns();
                if (db_) {
                    persist(*job);
                }
                return;
            }
        }
    }

    void set_progress(const std::string& id, int progress) {
        std::lock_guard lock(mutex_);
        for (auto& job : jobs_) {
            if (job->id == id) {
                const int next = std::clamp(progress, 0, 100);
                if (next == job->progress) {
                    return;
                }
                job->progress = next;
                if (db_) {
                    persist(*job);
                }
                return;
            }
        }
    }

    bool cancel(const std::string& id) {
        std::lock_guard lock(mutex_);
        for (auto& job : jobs_) {
            if (job->id == id) {
                job->cancel = true;
                if (job->state == "queued") {
                    job->state       = "cancelled";
                    job->stage       = "cancelled";
                    job->finished_ns = job_now_ns();
                }
                if (db_) {
                    persist(*job);
                }
                return true;
            }
        }
        return false;
    }

    /// 关机时只取消正在执行的 job；queued job 必须保留，重启后继续执行。
    int cancel_running() {
        std::lock_guard lock(mutex_);
        int             cancelled = 0;
        for (auto& job : jobs_) {
            if (job->state == "running") {
                job->cancel = true;
                if (db_) {
                    persist(*job);
                }
                ++cancelled;
            }
        }
        return cancelled;
    }

    /// 显式取消所有 queued/running job；仅用于用户主动清空，不用于关机。
    void cancel_all() {
        std::lock_guard lock(mutex_);
        for (auto& job : jobs_) {
            if (job->state == "running" || job->state == "queued") {
                job->cancel = true;
                if (db_) {
                    persist(*job);
                }
            }
        }
    }

    nlohmann::json list() const {
        std::lock_guard lock(mutex_);
        nlohmann::json  out = nlohmann::json::array();
        for (const auto& job : jobs_) {
            out.push_back(to_json(*job));
        }
        return out;
    }

    std::optional<nlohmann::json> get(const std::string& id) const {
        std::lock_guard lock(mutex_);
        for (const auto& job : jobs_) {
            if (job->id == id) {
                return to_json(*job);
            }
        }
        return std::nullopt;
    }

    nlohmann::json summary() const {
        std::lock_guard lock(mutex_);
        nlohmann::json  out = nlohmann::json::object();
        for (const auto& job : jobs_) {
            out[job->state] = out.value(job->state, 0) + 1;
        }
        out["journal"] = journal_path_.empty() ? "" : journal_path_.string();
        return out;
    }

    /// 删除超过保留期的已结束 job，控制内存和 SQLite 历史大小。
    std::size_t prune_finished(int64_t older_than_ns) {
        std::lock_guard lock(mutex_);
        const auto      cutoff  = job_now_ns() - older_than_ns;
        std::size_t     removed = 0;
        for (auto it = jobs_.begin(); it != jobs_.end();) {
            const auto& job  = *it;
            const bool  done = job->state == "succeeded" || job->state == "failed" ||
                               job->state == "cancelled" || job->state == "interrupted";
            if (done && job->finished_ns > 0 && job->finished_ns < cutoff) {
                if (db_) {
                    try {
                        SQLite::Statement stmt(db_->raw(), "DELETE FROM jobs WHERE id = ?");
                        stmt.bind(1, job->id);
                        stmt.exec();
                    } catch (const std::exception& e) {
                        SPDLOG_WARN("[archive] prune job {} failed: {}", job->id, e.what());
                    }
                }
                it = jobs_.erase(it);
                ++removed;
            } else {
                ++it;
            }
        }
        return removed;
    }

private:
    static std::string job_key(const DaemonJob& job) { return job.kind + '\n' + job.params.dump(); }

    /// 调用方必须持有 mutex_。
    std::string submit_locked(std::string kind, nlohmann::json params, int priority) {
        const auto queued = std::count_if(
            jobs_.begin(), jobs_.end(), [](const auto& job) { return job->state == "queued"; });
        if (queued >= max_queued_) {
            throw std::runtime_error("job queue full");
        }
        auto job        = std::make_shared<DaemonJob>();
        job->id         = fmt::format("job-{}", ++next_id_);
        job->kind       = std::move(kind);
        job->params     = std::move(params);
        job->priority   = priority;
        job->created_ns = job_now_ns();
        if (db_) {
            persist(*job);
        }
        SPDLOG_INFO("[archive] job {} {} queued priority={}", job->id, job->kind, job->priority);
        jobs_.push_back(job);
        return job->id;
    }

    static std::string dump_json(const nlohmann::json& value) {
        return value.dump(-1, ' ', false, nlohmann::json::error_handler_t::replace);
    }

    static nlohmann::json parse_json(const std::string& value) {
        if (value.empty()) {
            return nlohmann::json::object();
        }
        auto parsed = nlohmann::json::parse(value, nullptr, false);
        return parsed.is_discarded() ? nlohmann::json::object() : parsed;
    }

    void persist(const DaemonJob& job) {
        if (!db_) {
            return;
        }
        try {
            SQLite::Statement stmt(
                db_->raw(),
                "INSERT OR REPLACE INTO jobs"
                "(id,kind,params,state,stage,priority,progress,cancel,result,error,"
                "created_ns,started_ns,finished_ns) VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?)");
            stmt.bind(1, job.id);
            stmt.bind(2, job.kind);
            stmt.bind(3, dump_json(job.params));
            stmt.bind(4, job.state);
            stmt.bind(5, job.stage);
            stmt.bind(6, job.priority);
            stmt.bind(7, job.progress);
            stmt.bind(8, job.cancel.load() ? 1 : 0);
            stmt.bind(9, dump_json(job.result));
            stmt.bind(10, job.error);
            stmt.bind(11, job.created_ns);
            stmt.bind(12, job.started_ns);
            stmt.bind(13, job.finished_ns);
            stmt.exec();
        } catch (const std::exception& e) {
            SPDLOG_ERROR("[archive] persist job {} failed: {}", job.id, e.what());
        }
    }

    void load() {
        SQLite::Statement stmt(db_->raw(),
                               "SELECT id,kind,params,state,stage,priority,progress,cancel,"
                               "result,error,created_ns,started_ns,finished_ns "
                               "FROM jobs ORDER BY created_ns ASC, rowid ASC");
        while (stmt.executeStep()) {
            auto job         = std::make_shared<DaemonJob>();
            job->id          = stmt.getColumn(0).getString();
            job->kind        = stmt.getColumn(1).getString();
            job->params      = parse_json(stmt.getColumn(2).getString());
            job->state       = stmt.getColumn(3).getString();
            job->stage       = stmt.getColumn(4).getString();
            job->priority    = stmt.getColumn(5).getInt();
            job->progress    = stmt.getColumn(6).getInt();
            job->cancel      = stmt.getColumn(7).getInt() != 0;
            job->result      = parse_json(stmt.getColumn(8).getString());
            job->error       = stmt.getColumn(9).getString();
            job->created_ns  = stmt.getColumn(10).getInt64();
            job->started_ns  = stmt.getColumn(11).getInt64();
            job->finished_ns = stmt.getColumn(12).getInt64();
            if (job->state == "queued") {
                // queued job 的 cancel 标志只可能来自旧版关机的 cancel_all；
                // 用户主动取消 queued job 时状态会立即变成 cancelled。
                if (job->cancel.load()) {
                    SPDLOG_INFO("[archive] preserved queued job {} across shutdown", job->id);
                    job->cancel = false;
                }
                job->state       = "queued";
                job->stage       = "recovered";
                job->finished_ns = 0;
                persist(*job);
            } else if (job->state == "running") {
                if (job->cancel.load()) {
                    job->state       = "cancelled";
                    job->stage       = "cancelled";
                    job->finished_ns = job_now_ns();
                } else {
                    job->state = "queued";
                    job->stage = "recovered";
                }
                persist(*job);
            }
            if (job->id.starts_with("job-")) {
                try {
                    next_id_ = std::max<uint64_t>(
                        next_id_, static_cast<uint64_t>(std::stoull(job->id.substr(4))));
                } catch (...) {
                    // ignore malformed legacy ids
                }
            }
            jobs_.push_back(std::move(job));
        }
        if (!jobs_.empty()) {
            SPDLOG_INFO(
                "[archive] recovered {} jobs from {}", jobs_.size(), journal_path_.string());
        }
    }

    static nlohmann::json to_json(const DaemonJob& job) {
        return nlohmann::json{{"id", job.id},
                              {"kind", job.kind},
                              {"params", job.params},
                              {"state", job.state},
                              {"stage", job.stage},
                              {"priority", job.priority},
                              {"cancel_requested", job.cancel.load()},
                              {"progress", job.progress},
                              {"result", job.result},
                              {"error", job.error},
                              {"created_ns", job.created_ns},
                              {"started_ns", job.started_ns},
                              {"finished_ns", job.finished_ns}};
    }

    mutable std::mutex                      mutex_;
    std::vector<std::shared_ptr<DaemonJob>> jobs_;
    uint64_t                                next_id_    = 0;
    int                                     max_queued_ = 64;
    std::filesystem::path                   journal_path_;
    std::unique_ptr<db::Sqlite>             db_;
};

} // namespace tqsdk::archive::detail
