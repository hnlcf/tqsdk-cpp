#include "tqsdk/archive/archive_config.h"
#include "tqsdk/archive/archive_daemon.h"

#include <CLI/CLI.hpp>

#include <cstdio>

int main(int argc, char** argv) {
    CLI::App    app{"tqsdk-archived: long-lived archive data-center daemon"};
    std::string config = "config/archive.toml";
    app.add_option("-c,--config", config, "Archive TOML config");
    CLI11_PARSE(app, argc, argv);

    auto cfg = tqsdk::archive::load_archive_config(config);
    if (!cfg) {
        std::fprintf(stderr, "tqsdk-archived: %s\n", cfg.error().c_str());
        return 1;
    }
    return tqsdk::archive::run_archive_daemon(*cfg);
}
