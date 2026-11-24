#pragma once

#include "archive_tick_writer.h"

#include <boost/asio.hpp>

#include <atomic>
#include <thread>

namespace tqsdk::archive::detail {

using namespace boost;

/// 本地 tick UDS JSON 服务。协议为一行一个 JSON：
/// {"idempotency_key":"...","ticks":[...]}\n
/// 响应一行 {"accepted":..,"duplicate":..,...}\n
class ArchiveTickSocketServer {
public:
    ArchiveTickSocketServer(std::filesystem::path path, ArchiveTickWriter& writer)
        : path_(std::move(path)),
          writer_(writer),
          acceptor_(io_) {}

    ~ArchiveTickSocketServer() { stop(); }

    bool listen(std::string& error) {
        try {
            std::error_code fs_ec;
            std::filesystem::create_directories(path_.parent_path(), fs_ec);
            std::filesystem::remove(path_, fs_ec);
            boost::system::error_code ec;
            acceptor_.open(asio::local::stream_protocol(), ec);
            if (ec) {
                error = ec.message();
                return false;
            }
            acceptor_.bind(asio::local::stream_protocol::endpoint(path_.string()), ec);
            if (ec) {
                error = ec.message();
                return false;
            }
            acceptor_.listen(asio::socket_base::max_listen_connections, ec);
            if (ec) {
                error = ec.message();
                return false;
            }
            return true;
        } catch (const std::exception& e) {
            error = e.what();
            return false;
        }
    }

    void run() {
        running_ = true;
        boost::system::error_code ec;
        acceptor_.non_blocking(true, ec);
        while (running_.load()) {
            asio::local::stream_protocol::socket socket(io_);
            acceptor_.accept(socket, ec);
            if (ec) {
                std::this_thread::sleep_for(std::chrono::milliseconds(50));
                continue;
            }
            handle(socket);
        }
        // acceptor 只能由 run 线程 close，避免与 accept 并发修改内部状态。
        acceptor_.close(ec);
        std::filesystem::remove(path_, ec);
    }

    void stop() { running_ = false; }

    const std::filesystem::path& path() const { return path_; }

private:
    void handle(asio::local::stream_protocol::socket& socket) {
        try {
            boost::asio::streambuf    buffer;
            boost::system::error_code ec;
            asio::read_until(socket, buffer, '\n', ec);
            if (ec) {
                return;
            }
            std::istream input(&buffer);
            std::string  line;
            std::getline(input, line);
            auto           request = nlohmann::json::parse(line);
            std::string    error;
            const auto     result   = writer_.ingest_json(request, error);
            nlohmann::json response = error.empty()
                                          ? nlohmann::json{{"ok", true},
                                                           {"accepted", result.accepted},
                                                           {"duplicate", result.duplicate},
                                                           {"invalid", result.invalid},
                                                           {"duplicated", result.duplicated}}
                                          : nlohmann::json{{"ok", false}, {"error", error}};
            const auto     text     = response.dump() + "\n";
            asio::write(socket, asio::buffer(text), ec);
        } catch (const std::exception& e) {
            boost::system::error_code ignored;
            const auto text = nlohmann::json{{"ok", false}, {"error", e.what()}}.dump() + "\n";
            asio::write(socket, asio::buffer(text), ignored);
        }
    }

    std::filesystem::path                  path_;
    ArchiveTickWriter&                     writer_;
    asio::io_context                       io_;
    asio::local::stream_protocol::acceptor acceptor_;
    std::atomic<bool>                      running_{false};
};

} // namespace tqsdk::archive::detail
