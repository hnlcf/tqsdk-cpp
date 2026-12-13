#include "tqsdk/archive/tq_history_client.h"

#include <boost/asio/co_spawn.hpp>
#include <boost/asio/io_context.hpp>
#include <boost/asio/use_future.hpp>

#include <nlohmann/json.hpp>

#include <cstdlib>
#include <iostream>

int main(int argc, char** argv) {
    if (argc < 5) {
        std::cerr << "usage: tqsdk-archive-history <symbol> <duration_ns> <before_ns> <limit> [host] [port] [path]\n";
        return 2;
    }
    try {
        const std::string symbol = argv[1];
        const int64_t duration = std::stoll(argv[2]);
        const int64_t before = std::stoll(argv[3]);
        const int limit = std::stoi(argv[4]);
        tqsdk::archive::TqHistoryClient::Options options;
        if (argc > 5) options.host = argv[5];
        if (argc > 6) options.port = argv[6];
        if (argc > 7) options.path = argv[7];
        options.request_interval_ms = 0;
        options.reconnect_after = 1;
        options.read_timeout_seconds = 30;
        boost::asio::io_context io;
        tqsdk::archive::TqHistoryClient client(io.get_executor(), options);
        auto future = boost::asio::co_spawn(
            io,
            [&]() -> boost::asio::awaitable<nlohmann::json> {
                auto page = co_await client.fetch(symbol, duration, before, limit);
                if (!page) {
                    co_return nlohmann::json{{"ok", false}, {"error", page.error()}};
                }
                nlohmann::json bars = nlohmann::json::array();
                for (const auto& bar : page->bars) {
                    bars.push_back(bar);
                }
                co_await client.close();
                co_return nlohmann::json{{"ok", true}, {"bars", std::move(bars)}};
            },
            boost::asio::use_future);
        io.run();
        std::cout << future.get().dump() << '\n' << std::flush;
        return 0;
    } catch (const std::exception& error) {
        std::cout << nlohmann::json{{"ok", false}, {"error", error.what()}}.dump() << '\n' << std::flush;
        return 1;
    }
}
