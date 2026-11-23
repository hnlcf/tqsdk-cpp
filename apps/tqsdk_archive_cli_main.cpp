#include "tqsdk/archive/archive_config.h"
#include "tqsdk/archive/archive_jobs.h"
#include "tqsdk/archive/period.h"
#include "tqsdk/archive/symbol_universe.h"
#include "tqsdk/archive/tq_history_client.h"

#include <boost/asio/ip/tcp.hpp>
#include <boost/beast/core.hpp>
#include <boost/beast/http.hpp>
#include <fcntl.h>
#include <signal.h>
#include <unistd.h>
#include <CLI/CLI.hpp>
#include <sys/stat.h>
#include <sys/types.h>
#include <sys/wait.h>

#include <algorithm>
#include <cerrno>
#include <chrono>
#include <cstdlib>
#include <cstring>
#include <fstream>
#include <thread>

namespace beast = boost::beast;
namespace http  = beast::http;
namespace asio  = boost::asio;
using tcp       = asio::ip::tcp;
using json      = nlohmann::json;

namespace {

std::string executable_dir() {
    std::error_code ec;
    const auto      self = std::filesystem::read_symlink("/proc/self/exe", ec);
    return ec ? std::string{} : self.parent_path().string();
}

std::string find_archived_binary() {
    if (const char* env = std::getenv("TQSDK_ARCHIVED_BIN"); env != nullptr && *env != '\0') {
        return env;
    }
    for (const auto& candidate : {std::filesystem::path(executable_dir()) / "tqsdk-archived",
                                  std::filesystem::path("/opt/tqsdk-cpp/bin/tqsdk-archived"),
                                  std::filesystem::path("/usr/bin/tqsdk-archived")}) {
        std::error_code ec;
        if (std::filesystem::exists(candidate, ec) && !ec) {
            return candidate.string();
        }
    }
    return "tqsdk-archived";
}

std::string http_host(const tqsdk::archive::ArchiveConfig& cfg) {
    return (cfg.bind.empty() || cfg.bind == "0.0.0.0") ? "127.0.0.1" : cfg.bind;
}

std::pair<int, std::string> http_call(const tqsdk::archive::ArchiveConfig& cfg,
                                      http::verb                           method,
                                      const std::string&                   target,
                                      const std::string&                   body = {}) {
    try {
        asio::io_context  io;
        tcp::resolver     resolver(io);
        const auto        results = resolver.resolve(http_host(cfg), std::to_string(cfg.port));
        beast::tcp_stream stream(io);
        stream.expires_after(std::chrono::seconds(10));
        stream.connect(results);

        http::request<http::string_body> request{method, target, 11};
        request.set(http::field::host, http_host(cfg));
        request.set(http::field::accept, "application/json");
        if (!cfg.token.empty()) {
            request.set(http::field::authorization, "Bearer " + cfg.token);
        }
        if (!body.empty()) {
            request.set(http::field::content_type, "application/json");
            request.body() = body;
            request.prepare_payload();
        }
        http::write(stream, request);

        beast::flat_buffer                buffer;
        http::response<http::string_body> response;
        http::read(stream, buffer, response);
        boost::system::error_code ec;
        stream.socket().shutdown(tcp::socket::shutdown_both, ec);
        return {response.result_int(), response.body()};
    } catch (const std::exception& e) {
        return {0, e.what()};
    }
}

int print_http(const tqsdk::archive::ArchiveConfig& cfg,
               http::verb                           method,
               const std::string&                   target,
               const std::string&                   body = {}) {
    auto [status, text] = http_call(cfg, method, target, body);
    if (status == 0) {
        std::fprintf(stderr, "tqsdk-archive-cli: %s\n", text.c_str());
        return 1;
    }
    std::printf("%s\n", text.c_str());
    return status >= 200 && status < 300 ? 0 : 1;
}

bool pid_alive(pid_t pid) {
    return pid > 0 && kill(pid, 0) == 0;
}

pid_t read_pid(const std::filesystem::path& path) {
    std::ifstream in(path);
    long          pid = 0;
    in >> pid;
    return pid > 0 ? static_cast<pid_t>(pid) : 0;
}

int command_start(const tqsdk::archive::ArchiveConfig& cfg,
                  const std::filesystem::path&         config_file,
                  bool                                 collect_ticks,
                  bool                                 all,
                  bool                                 priority,
                  bool                                 backfill,
                  int                                  update_interval,
                  int                                  workers,
                  const std::vector<std::string>&      skip_periods,
                  const std::vector<std::string>&      symbols,
                  bool                                 skip_initial_update,
                  int                                  wait_seconds) {
    if (auto [health, _] = http_call(cfg, http::verb::get, "/healthz"); health == 200) {
        std::printf("tqsdk-archived already running\n");
        return 0;
    }
    const auto pid_file = cfg.control_pid_file;
    if (const auto pid = read_pid(pid_file); pid_alive(pid)) {
        std::printf("tqsdk-archived already running pid=%d\n", pid);
        return 0;
    }
    std::error_code ec;
    std::filesystem::create_directories(pid_file.parent_path(), ec);
    const auto log_file = pid_file.parent_path() / "archived.log";
    const auto bin      = find_archived_binary();

    std::vector<std::string> args = {bin, "-c", config_file.string()};
    if (collect_ticks) {
        args.push_back("--collect-ticks");
    }
    if (all) {
        args.push_back("--all");
    }
    if (priority) {
        args.push_back("--priority");
    }
    for (const auto& item : symbols) {
        args.push_back("--symbol");
        args.push_back(item);
    }
    if (skip_initial_update) {
        args.push_back("--skip-initial-update");
    }
    if (backfill) {
        args.push_back("--backfill");
    }
    if (update_interval >= 0) {
        args.push_back("--update-interval-seconds");
        args.push_back(std::to_string(update_interval));
    }
    args.push_back("--workers");
    args.push_back(std::to_string(workers));
    for (const auto& period : skip_periods) {
        args.push_back("--skip-period");
        args.push_back(period);
    }

    const pid_t pid = fork();
    if (pid < 0) {
        std::fprintf(stderr, "tqsdk-archive-cli: fork failed: %s\n", std::strerror(errno));
        return 1;
    }
    if (pid == 0) {
        setsid();
        const int fd = open(log_file.c_str(), O_WRONLY | O_CREAT | O_APPEND, 0644);
        if (fd >= 0) {
            dup2(fd, STDOUT_FILENO);
            dup2(fd, STDERR_FILENO);
            if (fd > STDERR_FILENO) {
                close(fd);
            }
        }
        std::vector<char*> argv;
        argv.reserve(args.size() + 1);
        for (auto& arg : args) {
            argv.push_back(arg.data());
        }
        argv.push_back(nullptr);
        execvp(argv.front(), argv.data());
        std::perror("tqsdk-archive-cli: execv tqsdk-archived");
        _exit(127);
    }
    {
        std::ofstream out(pid_file);
        out << pid << "\n";
    }
    for (int i = 0; i < std::max(1, wait_seconds) * 10; ++i) {
        auto [status, body] = http_call(cfg, http::verb::get, "/healthz");
        if (status == 200) {
            std::printf("tqsdk-archived started pid=%d\n", pid);
            return 0;
        }
        if (!pid_alive(pid)) {
            break;
        }
        std::this_thread::sleep_for(std::chrono::milliseconds(100));
    }
    std::fprintf(stderr, "tqsdk-archived did not become ready; see %s\n", log_file.c_str());
    kill(pid, SIGTERM);
    std::filesystem::remove(pid_file, ec);
    return 1;
}

int command_stop(const tqsdk::archive::ArchiveConfig& cfg) {
    const auto pid = read_pid(cfg.control_pid_file);
    if (!pid_alive(pid)) {
        std::printf("tqsdk-archived is not running\n");
        std::error_code ec;
        std::filesystem::remove(cfg.control_pid_file, ec);
        return 0;
    }
    kill(pid, SIGTERM);
    for (int i = 0; i < 50; ++i) {
        if (!pid_alive(pid)) {
            std::printf("tqsdk-archived stopped pid=%d\n", pid);
            std::error_code ec;
            std::filesystem::remove(cfg.control_pid_file, ec);
            return 0;
        }
        std::this_thread::sleep_for(std::chrono::milliseconds(100));
    }
    std::fprintf(stderr, "tqsdk-archived pid=%d did not stop\n", pid);
    return 1;
}

int submit_job(const tqsdk::archive::ArchiveConfig& cfg,
               const std::string&                   kind,
               const nlohmann::json&                params) {
    return print_http(cfg,
                      http::verb::post,
                      "/v1/jobs",
                      nlohmann::json{{"kind", kind}, {"params", params}}.dump());
}

} // namespace

int main(int argc, char** argv) {
    CLI::App    app{"tqsdk-archive-cli: control and query the tqsdk archive daemon"};
    std::string config_path = "config/archive.toml";
    app.add_option("-c,--config", config_path, "Archive TOML config");
    app.require_subcommand(1);

    auto*                    start           = app.add_subcommand("start", "Start tqsdk-archived");
    bool                     collect_ticks   = false;
    bool                     all             = false;
    bool                     priority        = false;
    bool                     backfill        = false;
    int                      update_interval = 1800;
    int                      workers         = 1;
    int                      wait_seconds    = 15;
    std::vector<std::string> skip_periods;
    std::vector<std::string> start_symbols;
    bool                     skip_initial_update = false;
    start->add_flag("--collect-ticks", collect_ticks, "Collect realtime ticks");
    start->add_flag("--all", all, "Use all archive symbols");
    start->add_flag("--priority", priority, "Only cont/index symbols");
    start->add_option("--symbol", start_symbols, "Use one symbol (repeatable)");
    start->add_flag("--skip-initial-update", skip_initial_update, "Skip the first update");
    start->add_flag("--backfill", backfill, "Run deep backfill in daemon");
    start->add_option("--update-interval-seconds", update_interval, "Latest update interval")
        ->default_val(1800);
    start->add_option("--workers", workers, "Daemon backfill workers")->default_val(1);
    start->add_option("--skip-period", skip_periods, "Period to skip");
    start->add_option("--wait-seconds", wait_seconds, "Startup wait")->default_val(15);

    auto*       stop     = app.add_subcommand("stop", "Stop tqsdk-archived");
    auto*       status   = app.add_subcommand("status", "Query daemon status");
    auto*       coverage = app.add_subcommand("coverage", "Query archive coverage");
    std::string symbol;
    std::string period;
    int64_t     before = 0;
    int         limit  = 1000;
    coverage->add_option("--symbol", symbol, "Instrument")->required();
    coverage->add_option("--period", period, "Period")->required();

    auto* ticks_cmd = app.add_subcommand("ticks", "Query tqsdk-archived ticks");
    ticks_cmd->alias("query-ticks");
    std::string tick_symbol;
    int         tick_limit = 1000;
    ticks_cmd->add_option("--symbol", tick_symbol, "Instrument")->required();
    ticks_cmd->add_option("--limit", tick_limit, "Limit")->default_val(1000);

    auto* query = app.add_subcommand("query", "Query tqsdk-archived bars");
    query->add_option("--symbol", symbol, "Instrument")->required();
    query->add_option("--period", period, "Period")->required();
    query->add_option("--before-ns", before, "Exclusive cursor");
    query->add_option("--limit", limit, "Limit")->default_val(1000);

    auto* job = app.add_subcommand("job", "Manage daemon jobs");
    job->require_subcommand(1);
    auto*       job_submit = job->add_subcommand("submit", "Submit a job");
    std::string job_kind;
    job_submit->add_option("kind", job_kind, "update|backfill|derive")->required();
    auto*       job_list = job->add_subcommand("list", "List jobs");
    auto*       job_get  = job->add_subcommand("get", "Get one job");
    std::string job_id;
    job_get->add_option("id", job_id, "Job id")->required();
    auto*       job_cancel = job->add_subcommand("cancel", "Cancel a job");
    std::string cancel_id;
    job_cancel->add_option("id", cancel_id, "Job id")->required();

    auto add_job_options = [](CLI::App*                 cmd,
                              bool&                     all,
                              bool&                     priority,
                              std::vector<std::string>& symbols,
                              std::string&              period,
                              std::vector<std::string>& skip_periods,
                              int&                      workers,
                              int&                      max_symbols,
                              bool&                     refresh,
                              int&                      max_pages) {
        cmd->add_flag("--all", all, "Use all archive symbols");
        cmd->add_flag("--priority", priority, "Only cont/index symbols");
        cmd->add_option("--symbol", symbols, "Symbol (repeatable)");
        cmd->add_option("--period", period, "Only one native period");
        cmd->add_option("--skip-period", skip_periods, "Period to skip");
        cmd->add_option("--workers", workers, "History workers")->default_val(1);
        cmd->add_option("--max-symbols", max_symbols, "Limit symbols")->default_val(0);
        cmd->add_flag("--refresh", refresh, "Refresh instead of resuming history");
        cmd->add_option("--max-pages", max_pages, "Maximum pages per series")->default_val(0);
    };

    bool                     b_all = false, b_priority = false, b_refresh = false;
    std::string              b_period;
    std::vector<std::string> b_symbols, b_skip;
    int                      b_workers = 1, b_max_symbols = 0, b_max_pages = 0;
    auto*                    backfill_cmd = app.add_subcommand("backfill", "Submit a backfill job");
    add_job_options(backfill_cmd,
                    b_all,
                    b_priority,
                    b_symbols,
                    b_period,
                    b_skip,
                    b_workers,
                    b_max_symbols,
                    b_refresh,
                    b_max_pages);

    bool                     u_all = false, u_priority = false;
    std::string              u_period;
    std::vector<std::string> u_symbols, u_skip;
    int                      u_workers = 1, u_max_symbols = 0;
    bool                     u_refresh   = false;
    int                      u_max_pages = 0;
    auto*                    update_cmd  = app.add_subcommand("update", "Submit an update job");
    add_job_options(update_cmd,
                    u_all,
                    u_priority,
                    u_symbols,
                    u_period,
                    u_skip,
                    u_workers,
                    u_max_symbols,
                    u_refresh,
                    u_max_pages);

    bool                     d_all = false, d_priority = false;
    std::string              d_period;
    std::vector<std::string> d_symbols, d_skip;
    int                      d_workers = 1, d_max_symbols = 0, d_max_pages = 0;
    bool                     d_refresh  = false;
    auto*                    derive_cmd = app.add_subcommand("derive", "Submit a derive job");
    add_job_options(derive_cmd,
                    d_all,
                    d_priority,
                    d_symbols,
                    d_period,
                    d_skip,
                    d_workers,
                    d_max_symbols,
                    d_refresh,
                    d_max_pages);

    auto*       import_cmd = app.add_subcommand("import", "Import bars through daemon job");
    std::string import_symbol;
    std::string import_period;
    std::string import_file;
    std::string import_source = "imported";
    import_cmd->add_option("--symbol", import_symbol, "Instrument")->required();
    import_cmd->add_option("--period", import_period, "Period")->required();
    import_cmd->add_option("--file", import_file, "JSON array or {bars:[...]}")->required();
    import_cmd->add_option("--source", import_source, "Source label")->default_val("imported");

    auto* plan_cmd = app.add_subcommand("plan", "Show archive universe plan without opening DB");
    plan_cmd->add_flag("--list-symbols", all, "Include symbol list");

    auto*       probe_cmd = app.add_subcommand("probe", "Probe TQ history without opening DB");
    std::string probe_symbol;
    std::string probe_period;
    int64_t     probe_before = 0;
    probe_cmd->add_option("--symbol", probe_symbol, "Instrument")->required();
    probe_cmd->add_option("--period", probe_period, "Period")->required();
    probe_cmd->add_option("--before-ns", probe_before, "History cursor");

    auto* shutdown_cmd = app.add_subcommand("shutdown", "Request daemon shutdown via SIGTERM");

    CLI11_PARSE(app, argc, argv);

    auto loaded = tqsdk::archive::load_archive_config(config_path);
    if (!loaded) {
        std::fprintf(stderr, "tqsdk-archive-cli: %s\n", loaded.error().c_str());
        return 1;
    }
    const auto& cfg = *loaded;

    if (*start) {
        return command_start(cfg,
                             config_path,
                             collect_ticks,
                             all,
                             priority,
                             backfill,
                             update_interval,
                             workers,
                             skip_periods,
                             start_symbols,
                             skip_initial_update,
                             wait_seconds);
    }
    auto job_params = [](bool                            all,
                         bool                            priority,
                         const std::vector<std::string>& symbols,
                         const std::string&              period,
                         const std::vector<std::string>& skip_periods,
                         int                             workers,
                         int                             max_symbols,
                         bool                            refresh,
                         int                             max_pages) {
        json params           = json::object();
        params["all"]         = all;
        params["priority"]    = priority;
        params["symbol"]      = symbols;
        params["workers"]     = workers;
        params["max_symbols"] = max_symbols;
        params["refresh"]     = refresh;
        params["max_pages"]   = max_pages;
        if (!period.empty()) {
            params["period"] = period;
        }
        if (!skip_periods.empty()) {
            params["skip_periods"] = skip_periods;
        }
        return params;
    };

    if (*import_cmd) {
        return submit_job(cfg,
                          "import",
                          json{{"symbol", import_symbol},
                               {"period", import_period},
                               {"file", import_file},
                               {"source", import_source}});
    }
    if (*plan_cmd) {
        auto universe = tqsdk::archive::load_symbol_universe(cfg.symbols_file);
        if (!universe) {
            std::fprintf(stderr, "plan failed: %s\n", universe.error().c_str());
            return 1;
        }
        json out{{"symbols", universe->size()},
                 {"periods", tqsdk::archive::kArchivePeriods.size()}};
        if (all) {
            json items = json::array();
            for (const auto& contract : *universe) {
                items.push_back(json{{"symbol", contract.symbol},
                                     {"kind", contract.kind},
                                     {"exchange", contract.exchange},
                                     {"product", contract.product}});
            }
            out["symbol_list"] = std::move(items);
        }
        std::printf("%s\n", out.dump(2).c_str());
        return 0;
    }

    if (*backfill_cmd) {
        return submit_job(cfg,
                          "backfill",
                          job_params(b_all,
                                     b_priority,
                                     b_symbols,
                                     b_period,
                                     b_skip,
                                     b_workers,
                                     b_max_symbols,
                                     b_refresh,
                                     b_max_pages));
    }
    if (*update_cmd) {
        return submit_job(cfg,
                          "update",
                          job_params(u_all,
                                     u_priority,
                                     u_symbols,
                                     u_period,
                                     u_skip,
                                     u_workers,
                                     u_max_symbols,
                                     u_refresh,
                                     u_max_pages));
    }
    if (*derive_cmd) {
        return submit_job(cfg,
                          "derive",
                          job_params(d_all,
                                     d_priority,
                                     d_symbols,
                                     d_period,
                                     d_skip,
                                     d_workers,
                                     d_max_symbols,
                                     false,
                                     0));
    }
    if (*probe_cmd) {
        const auto duration = tqsdk::archive::period_duration(probe_period);
        if (duration == 0) {
            std::fprintf(stderr, "unknown probe period\n");
            return 1;
        }
        asio::io_context                io;
        tqsdk::archive::TqHistoryClient client(io.get_executor(),
                                               tqsdk::archive::tq_options_from_config(cfg));
        const auto before = probe_before > 0
                                ? probe_before
                                : std::chrono::duration_cast<std::chrono::nanoseconds>(
                                      std::chrono::system_clock::now().time_since_epoch())
                                          .count() +
                                      duration;
        auto       future = asio::co_spawn(
            io,
            [&]() -> asio::awaitable<json> {
                auto page = co_await client.fetch_many({probe_symbol}, duration, before, 2000);
                if (!page) {
                    co_return json{{"ok", false}, {"error", page.error()}};
                }
                size_t bars = 0;
                for (const auto& [_, value] : page->pages) {
                    bars += value.bars.size();
                }
                co_await client.close();
                co_return json{{"ok", true}, {"symbols", page->pages.size()}, {"bars", bars}};
            },
            asio::use_future);
        io.run();
        try {
            const auto result = future.get();
            std::printf("%s\n", result.dump().c_str());
            return result.value("ok", false) ? 0 : 1;
        } catch (const std::exception& e) {
            std::fprintf(stderr, "probe failed: %s\n", e.what());
            return 1;
        }
    }

    if (*stop || *shutdown_cmd) {
        return command_stop(cfg);
    }
    if (*status) {
        return print_http(cfg, http::verb::get, "/v1/status");
    }
    if (*coverage) {
        const auto duration = tqsdk::archive::period_duration(period);
        if (duration == 0) {
            std::fprintf(stderr, "tqsdk-archive-cli: unknown period %s\n", period.c_str());
            return 1;
        }
        return print_http(cfg,
                          http::verb::get,
                          "/v1/coverage?symbol=" + symbol +
                              "&duration_ns=" + std::to_string(duration));
    }
    if (*ticks_cmd) {
        return print_http(cfg,
                          http::verb::get,
                          "/v1/ticks?symbol=" + tick_symbol +
                              "&limit=" + std::to_string(tick_limit));
    }
    if (*query) {
        const auto duration = tqsdk::archive::period_duration(period);
        if (duration == 0) {
            std::fprintf(stderr, "tqsdk-archive-cli: unknown period %s\n", period.c_str());
            return 1;
        }
        std::string target = "/v1/klines?symbol=" + symbol +
                             "&duration_ns=" + std::to_string(duration) +
                             "&limit=" + std::to_string(limit);
        if (before > 0) {
            target += "&before_ns=" + std::to_string(before);
        }
        return print_http(cfg, http::verb::get, target);
    }
    if (*job_submit) {
        return print_http(cfg,
                          http::verb::post,
                          "/v1/jobs",
                          json{{"kind", job_kind}, {"params", json::object()}}.dump());
    }
    if (*job_list) {
        return print_http(cfg, http::verb::get, "/v1/jobs");
    }
    if (*job_get) {
        return print_http(cfg, http::verb::get, "/v1/jobs/" + job_id);
    }
    if (*job_cancel) {
        return print_http(cfg, http::verb::post, "/v1/jobs/" + cancel_id + "/cancel");
    }
    return 0;
}
