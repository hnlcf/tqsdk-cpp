#pragma once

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

/// daemon 内部有界 job 队列。控制线程提交，job worker 串行取最高优先级任务。
class JobStore {
public:
    explicit JobStore(int max_queued = 64)
        : max_queued_(max_queued) {}

    std::string submit(std::string kind, nlohmann::json params, int priority = 0) {
        std::lock_guard lock(mutex_);
        const auto      queued = std::count_if(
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
        jobs_.push_back(job);
        return job->id;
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
        }
        return best;
    }

    void
    finish(const std::string& id, std::string state, nlohmann::json result, std::string error) {
        std::lock_guard lock(mutex_);
        for (auto& job : jobs_) {
            if (job->id == id) {
                job->state  = std::move(state);
                job->result = std::move(result);
                job->error  = std::move(error);
                if (job->state == "succeeded") {
                    job->progress = 100;
                }
                job->finished_ns = job_now_ns();
                return;
            }
        }
    }

    void set_progress(const std::string& id, int progress) {
        std::lock_guard lock(mutex_);
        for (auto& job : jobs_) {
            if (job->id == id) {
                job->progress = std::clamp(progress, 0, 100);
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
                return true;
            }
        }
        return false;
    }

    void cancel_all() {
        std::lock_guard lock(mutex_);
        for (auto& job : jobs_) {
            if (job->state == "running" || job->state == "queued") {
                job->cancel = true;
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

private:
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
};

} // namespace tqsdk::archive::detail
