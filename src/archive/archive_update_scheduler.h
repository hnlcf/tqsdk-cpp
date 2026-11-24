#pragma once

#include "archive_job_store.h"

#include "tqsdk/archive/archive_config.h"

#include <boost/asio/redirect_error.hpp>
#include <boost/asio/steady_timer.hpp>
#include <boost/asio/use_awaitable.hpp>

namespace tqsdk::archive::detail {

namespace asio = boost::asio;

/// 只负责周期性地产生 update job；不直接写 DB。
class UpdateScheduler {
public:
    UpdateScheduler(asio::io_context&         io,
                    const ArchiveConfig&      cfg,
                    std::vector<std::string>  symbols,
                    std::shared_ptr<JobStore> jobs);

    asio::awaitable<void> run(std::atomic<bool>& stopping);
    void                  stop();
    nlohmann::json        status() const;

private:
    asio::io_context&                   io_;
    const ArchiveConfig&                cfg_;
    std::vector<std::string>            symbols_;
    std::shared_ptr<JobStore>           jobs_;
    std::shared_ptr<asio::steady_timer> timer_;
    std::atomic<bool>                   enabled_{true};
};

inline UpdateScheduler::UpdateScheduler(asio::io_context&         io,
                                        const ArchiveConfig&      cfg,
                                        std::vector<std::string>  symbols,
                                        std::shared_ptr<JobStore> jobs)
    : io_(io),
      cfg_(cfg),
      symbols_(std::move(symbols)),
      jobs_(std::move(jobs)),
      timer_(std::make_shared<asio::steady_timer>(io)) {}

inline asio::awaitable<void> UpdateScheduler::run(std::atomic<bool>& stopping) {
    bool first = true;
    while (!stopping.load() && enabled_.load()) {
        if (!first || cfg_.daemon.initial_update) {
            try {
                const auto params = nlohmann::json{{"all", cfg_.universe.all},
                                                   {"priority", cfg_.universe.priority},
                                                   {"symbols", symbols_},
                                                   {"skip_periods", cfg_.universe.skip_periods}};
                // 周期 update 与用户 backfill 走同一 FIFO 优先级，避免慢更新
                // 把队列里的 backfill 永久压住；相同参数已有活跃 job 时不再重复入队。
                if (!jobs_->submit_unique("update", params, 0).has_value()) {
                    SPDLOG_DEBUG("[archive] update already queued/running; scheduler skipped");
                }
            } catch (const std::exception& e) {
                SPDLOG_WARN("[archive] update scheduler skipped: {}", e.what());
            }
        }
        first = false;
        if (cfg_.daemon.update_interval_seconds <= 0) {
            enabled_ = false;
            break;
        }
        timer_->expires_after(
            std::chrono::seconds(std::max(1, cfg_.daemon.update_interval_seconds)));
        boost::system::error_code ec;
        co_await timer_->async_wait(asio::redirect_error(asio::use_awaitable, ec));
        if (ec || stopping.load()) {
            break;
        }
    }
    enabled_ = false;
}

inline void UpdateScheduler::stop() {
    enabled_ = false;
    timer_->cancel();
}

inline nlohmann::json UpdateScheduler::status() const {
    return nlohmann::json{{"enabled", enabled_.load()},
                          {"interval_seconds", cfg_.daemon.update_interval_seconds}};
}

} // namespace tqsdk::archive::detail
