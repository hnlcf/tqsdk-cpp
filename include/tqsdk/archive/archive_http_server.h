#pragma once

#include "tqsdk/archive/archive_db.h"
#include "tqsdk/base/pch.h"

#include <atomic>

namespace tqsdk::archive {

namespace asio = boost::asio;
namespace detail {
class ArchiveTickWriter;
} // namespace detail

/// 简单的 archive 本地查询服务。
///
/// 该服务与 ArchiveDb 同进程，持有唯一 DuckDB 所有权；gw 通过 HTTP 查询，
/// 不直接打开 archive.duckdb。
class ArchiveHttpServer {
public:
    using ControlHandler = std::function<std::pair<unsigned, std::string>(
        std::string_view method, std::string_view target, std::string_view body)>;

    ArchiveHttpServer(ArchiveDb&               db,
                      std::string              bind_address,
                      int                      port,
                      std::string              token            = {},
                      std::filesystem::path    ticks_dir        = {},
                      ControlHandler           control          = {},
                      std::vector<std::string> allowed_prefixes = {},
                      bool                     allow_ingest     = true);
    ~ArchiveHttpServer();

    ArchiveHttpServer(const ArchiveHttpServer&)            = delete;
    ArchiveHttpServer& operator=(const ArchiveHttpServer&) = delete;

    bool listen(std::string& error);
    /// Accept/process exactly one HTTP request. Primarily useful for tests and
    /// one-shot maintenance requests; the daemon uses run().
    void run_one();
    void run();
    void stop();

    std::uint16_t port() const;

    /// 注入 TickWriter 后 ingest 先入队再由 writer 异步落盘；为空时
    /// 保留同步直写行为（主要供单测/兼容）。
    void set_tick_writer(detail::ArchiveTickWriter* writer) { tick_writer_ = writer; }

private:
    std::pair<unsigned, std::string>         handle_request(std::string_view method,
                                                            std::string_view target,
                                                            std::string_view authorization,
                                                            std::string_view body);
    ArchiveDb&                               db_;
    std::string                              bind_;
    int                                      requested_port_;
    std::string                              token_;
    std::filesystem::path                    ticks_dir_;
    ControlHandler                           control_;
    std::vector<std::string>                 allowed_prefixes_;
    detail::ArchiveTickWriter*               tick_writer_  = nullptr;
    bool                                     allow_ingest_ = true;
    asio::io_context                         io_;
    std::unique_ptr<asio::ip::tcp::acceptor> acceptor_;
    std::atomic_bool                         running_{false};
};

} // namespace tqsdk::archive
