#include "tqsdk/node/data/archive_tick_sink.h"

#include "tqsdk/base/pch.h"

#include <boost/asio/io_context.hpp>
#include <boost/asio/ip/tcp.hpp>
#include <boost/beast/core.hpp>
#include <boost/beast/http.hpp>

#include <condition_variable>
#include <deque>
#include <mutex>
#include <thread>

namespace beast = boost::beast;
namespace http  = beast::http;
namespace asio  = boost::asio;
using tcp       = asio::ip::tcp;

namespace tqsdk {
namespace {

struct Endpoint {
    std::string host = "127.0.0.1";
    std::string port = "80";
    std::string path = "/";
};

Endpoint parse_endpoint(const std::string& endpoint) {
    Endpoint                   out;
    std::string_view           view   = endpoint;
    constexpr std::string_view prefix = "http://";
    if (view.starts_with(prefix)) {
        view.remove_prefix(prefix.size());
    }
    const auto slash     = view.find('/');
    const auto authority = view.substr(0, slash);
    if (slash != std::string_view::npos) {
        out.path = std::string(view.substr(slash));
    }
    const auto colon = authority.rfind(':');
    if (colon != std::string_view::npos) {
        out.host = std::string(authority.substr(0, colon));
        out.port = std::string(authority.substr(colon + 1));
    } else if (!authority.empty()) {
        out.host = std::string(authority);
    }
    return out;
}

bool post_ticks(const Endpoint&          endpoint,
                const std::string&       token,
                const std::vector<Tick>& ticks,
                std::string&             error) {
    try {
        nlohmann::json    body{{"ticks", ticks}};
        asio::io_context  io;
        tcp::resolver     resolver(io);
        const auto        results = resolver.resolve(endpoint.host, endpoint.port);
        beast::tcp_stream stream(io);
        stream.expires_after(std::chrono::seconds(10));
        stream.connect(results);

        std::string target = endpoint.path;
        if (target == "/") {
            target.clear();
        }
        while (!target.empty() && target.back() == '/') {
            target.pop_back();
        }
        target += "/v1/ticks/ingest";
        http::request<http::string_body> request{http::verb::post, target, 11};
        request.set(http::field::host, endpoint.host);
        request.set(http::field::content_type, "application/json");
        request.set(http::field::accept, "application/json");
        if (!token.empty()) {
            request.set(http::field::authorization, "Bearer " + token);
        }
        request.body() = body.dump();
        request.prepare_payload();
        http::write(stream, request);

        beast::flat_buffer                buffer;
        http::response<http::string_body> response;
        http::read(stream, buffer, response);
        boost::system::error_code ec;
        stream.socket().shutdown(tcp::socket::shutdown_both, ec);
        if (response.result_int() < 200 || response.result_int() >= 300) {
            error = fmt::format(
                "archive tick ingest HTTP {}: {}", response.result_int(), response.body());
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
    Options                 options;
    Endpoint                endpoint;
    mutable std::mutex      mutex;
    std::condition_variable cv;
    std::deque<Tick>        queue;
    std::atomic<bool>       stopping{false};
    std::atomic<uint64_t>   sent{0};
    std::atomic<uint64_t>   dropped{0};
    std::atomic<uint64_t>   errors{0};
    std::atomic<uint64_t>   batches{0};
    std::thread             worker;

    explicit Impl(Options value)
        : options(std::move(value)),
          endpoint(parse_endpoint(options.endpoint)) {
        worker = std::thread([this] { run(); });
    }

    ~Impl() { stop(); }

    void on_tick(const Tick& tick) {
        std::lock_guard lock(mutex);
        if (stopping.load()) {
            return;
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
            if (post_ticks(endpoint, options.token, batch, error)) {
                sent += batch.size();
                SPDLOG_DEBUG("[tick-sink] sent {} ticks to archive", batch.size());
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
                          {"sent", impl_->sent.load()},
                          {"dropped", impl_->dropped.load()},
                          {"errors", impl_->errors.load()},
                          {"batches", impl_->batches.load()},
                          {"queued", impl_->queue.size()}};
}

} // namespace tqsdk
