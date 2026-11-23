#include "tqsdk/archive/archive_config.h"
#include "tqsdk/archive/archive_daemon.h"

#include <CLI/CLI.hpp>

#include <cstdio>

int main(int argc, char** argv) {
    CLI::App    app{"tqsdk-archived: long-lived archive data-center daemon"};
    std::string config = "config/archive.toml";
    app.add_option("-c,--config", config, "Archive TOML config");

    tqsdk::archive::ArchiveDaemonOptions options;
    app.add_flag("--collect-ticks", options.collect_ticks, "Start realtime tick collection");
    app.add_flag("--all", options.all, "Use all archive universe symbols");
    app.add_flag("--priority", options.priority, "Only cont/index symbols");
    app.add_option("--symbol", options.symbols, "Symbol (repeatable)");
    app.add_option("--update-interval-seconds",
                   options.update_interval_seconds,
                   "Latest K-line update interval; 0 = once/disabled")
        ->default_val(1800);
    app.add_flag("--skip-initial-update", options.skip_initial_update, "Skip first update");
    app.add_option("--workers", options.workers, "History worker count")->default_val(1);
    app.add_option("--skip-period", options.skip_periods, "Native period to skip");
    app.add_option("--batch-size", options.tick_batch_size, "Tick flush batch size")
        ->default_val(2000);
    app.add_option("--flush-interval-ms", options.tick_flush_interval_ms, "Tick flush interval")
        ->default_val(5000);
    app.add_option("--max-ticks", options.tick_max_ticks, "Stop after N ticks");
    app.add_option("--subscribe-chunk", options.tick_subscribe_chunk, "Tick subscribe chunk")
        ->default_val(200);
    CLI11_PARSE(app, argc, argv);

    auto cfg = tqsdk::archive::load_archive_config(config);
    if (!cfg) {
        std::fprintf(stderr, "tqsdk-archived: %s\n", cfg.error().c_str());
        return 1;
    }
    return tqsdk::archive::run_archive_daemon(*cfg, options);
}
