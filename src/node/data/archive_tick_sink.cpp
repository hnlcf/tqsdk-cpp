#include "tqsdk/node/data/archive_tick_sink.h"

#include "tqsdk/archive/archive_http_client.h"
#include "tqsdk/base/pch.h"

#include <boost/asio/io_context.hpp>
#include <boost/asio/local/stream_protocol.hpp>

#include <condition_variable>
#include <deque>
#include <mutex>
#include <set>
#include <thread>

namespace tqsdk {
namespace asio = boost::asio;
namespace {

std::string make_idempotency_key(uint64_t sequence) {
    static const auto started_ns = std::chrono::duration_cast<std::chrono::nanoseconds>(
                                       std::chrono::system_clock::now().time_since_epoch())
                                       .count();
    return fmt::format("node-{}-{}", started_ns, sequence);
}

bool post_unix(const std::string& path, const std::string& body, std::string& error) {
    try {
        asio::io_context                     io;
        asio::local::stream_protocol::socket socket(io);
        socket.connect(asio::local::stream_protocol::endpoint(path));
        const auto payload = body + "\n";
        asio::write(socket, asio::buffer(payload));
        boost::asio::streambuf    buffer;
        boost::system::error_code ec;
        asio::read_until(socket, buffer, '\n', ec);
        if (ec) {
            error = ec.message();
            return false;
        }
        std::istream input(&buffer);
        std::string  line;
        std::getline(input, line);
        auto response = nlohmann::json::parse(line, nullptr, false);
        if (response.is_discarded() || !response.value("ok", false)) {
            error = response.is_discarded() ? "invalid UDS response" : line;
            return false;
        }
        return true;
    } catch (const std::exception& e) {
        error = e.what();
        return false;
    }
}

} // namespace

struct ArchiveTickSink::Impl {
    Options                                     options;
    bool                                        unix_socket = false;
    std::string                                 socket_path;
    std::unique_ptr<archive::ArchiveHttpClient> http;
    mutable std::mutex                          mutex;
    std::condition_variable                     cv;
    std::deque<Tick>                            queue;
    std::atomic<bool>                           stopping{false};
    std::atomic<uint64_t>                       sent{0};
    std::atomic<uint64_t>                       dropped{0};
    std::atomic<uint64_t>                       errors{0};
    std::atomic<uint64_t>                       batches{0};
    uint64_t                                    sequence = 0;
    std::set<std::string>                       recent_keys;
    std::deque<std::string>                     recent_order;
    std::atomic<uint64_t>                       duplicates{0};
    std::thread                                 worker;

    explicit Impl(Options value)
        : options(std::move(value)) {
        constexpr std::string_view unix_prefix = "unix://";
        if (options.endpoint.starts_with(unix_prefix)) {
            unix_socket = true;
            socket_path = options.endpoint.substr(unix_prefix.size());
        } else {
            http =
                std::make_unique<archive::ArchiveHttpClient>(options.endpoint, options.token, 10);
        }
        worker = std::thread([this] { run(); });
    }

    ~Impl() { stop(); }

    void on_tick(const Tick& tick) {
        std::lock_guard lock(mutex);
        if (stopping.load()) {
            return;
        }
        const auto key = tick.instrument_id + "|" + tick.datetime;
        if (recent_keys.contains(key)) {
            ++duplicates;
            return;
        }
        recent_keys.insert(key);
        recent_order.push_back(key);
        while (recent_order.size() > 200000) {
            recent_keys.erase(recent_order.front());
            recent_order.pop_front();
        }
        if (options.max_queue > 0 && queue.size() >= options.max_queue) {
            queue.pop_front();
            ++dropped;
        }
        queue.push_back(tick);
        if (queue.size() >= std::max<std::size_t>(1, options.batch_size)) {
            cv.notify_one();
        }
    }

    std::vector<Tick> take_batch(std::unique_lock<std::mutex>& lock) {
        const auto batch_size = std::max<std::size_t>(1, options.batch_size);
        const auto wait_for   = std::chrono::milliseconds(std::max(10, options.flush_interval_ms));
        cv.wait_for(lock, wait_for, [this] {
            return stopping.load() || queue.size() >= std::max<std::size_t>(1, options.batch_size);
        });
        std::vector<Tick> batch;
        const auto        count = std::min(queue.size(), batch_size);
        batch.reserve(count);
        for (std::size_t i = 0; i < count; ++i) {
            batch.push_back(std::move(queue.front()));
            queue.pop_front();
        }
        return batch;
    }

    bool post_batch(const std::vector<Tick>& batch, std::string& error) {
        const auto     key = make_idempotency_key(++sequence);
        nlohmann::json body{{"idempotency_key", key}, {"ticks", batch}};
        if (unix_socket) {
            return post_unix(socket_path, body.dump(), error);
        }
        const auto response =
            http->post("/v1/ticks/ingest", body.dump(), {{"Idempotency-Key", key}});
        if (response.status == 0) {
            error = response.error;
            return false;
        }
        if (!response.ok()) {
            error = fmt::format("archive tick ingest HTTP {}: {}", response.status, response.body);
            return false;
        }
        return true;
    }

    void run() {
        while (true) {
            std::unique_lock lock(mutex);
            if (stopping.load() && queue.empty()) {
                break;
            }
            auto batch = take_batch(lock);
            lock.unlock();
            if (batch.empty()) {
                if (stopping.load()) {
                    break;
                }
                continue;
            }
            ++batches;
            std::string error;
            if (post_batch(batch, error)) {
                sent += batch.size();
                SPDLOG_DEBUG("[tick-sink] sent {} ticks", batch.size());
            } else {
                ++errors;
                SPDLOG_WARN("[tick-sink] archive ingest failed: {}", error);
            }
        }
    }

    void stop() {
        if (stopping.exchange(true)) {
            if (worker.joinable()) {
                worker.join();
            }
            return;
        }
        cv.notify_all();
        if (worker.joinable()) {
            worker.join();
        }
    }
};

ArchiveTickSink::ArchiveTickSink(Options options)
    : impl_(std::make_unique<Impl>(options)) {}

ArchiveTickSink::~ArchiveTickSink() = default;

void ArchiveTickSink::on_tick(const Tick& tick) {
    impl_->on_tick(tick);
}

void ArchiveTickSink::stop() {
    impl_->stop();
}

nlohmann::json ArchiveTickSink::metrics() const {
    std::lock_guard lock(impl_->mutex);
    return nlohmann::json{{"kind", "archive_tick_sink"},
                          {"transport", impl_->unix_socket ? "unix" : "http"},
                          {"endpoint", impl_->options.endpoint},
                          {"sent", impl_->sent.load()},
                          {"dropped", impl_->dropped.load()},
                          {"errors", impl_->errors.load()},
                          {"duplicates", impl_->duplicates.load()},
                          {"batches", impl_->batches.load()},
                          {"queued", impl_->queue.size()}};
}

} // namespace tqsdk
