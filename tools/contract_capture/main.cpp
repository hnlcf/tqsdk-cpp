#include "common.h"
#include "ipc_capture.h"
#include "rest_capture.h"
#include "ws_capture.h"

#include <iostream>
#include <string_view>

namespace {

using capture::json;

struct Options {
    std::filesystem::path out   = "contracts/golden";
    bool                  check = false;
    bool                  ipc   = true;
    bool                  ws    = true;
    bool                  rest  = true;
    bool                  all   = true;
};

void print_usage() {
    std::cout << "tqsdk-contract-capture - Phase 0 golden corpus producer\n\n"
              << "Usage: tqsdk-contract-capture [--out DIR] [--check] [--only ipc|ws|rest|all]\n\n"
              << "  --out DIR   corpus root (default: contracts/golden)\n"
              << "  --check     regenerate in memory and compare; never writes\n"
              << "  --only X    capture one surface; default all\n";
}

bool parse_only(Options& options, std::string_view value) {
    options.all = false;
    options.ipc = options.ws = options.rest = false;
    if (value == "all") {
        options.all  = true;
        options.ipc  = true;
        options.ws   = true;
        options.rest = true;
        return true;
    }
    if (value == "ipc") {
        options.ipc = true;
        return true;
    }
    if (value == "ws") {
        options.ws = true;
        return true;
    }
    if (value == "rest") {
        options.rest = true;
        return true;
    }
    return false;
}

bool emit_file(const Options&               options,
               const std::filesystem::path& relative_path,
               std::string_view             text,
               std::vector<std::string>&    failures) {
    const auto  path = options.out / relative_path;
    std::string error;
    if (options.check) {
        if (!capture::compare_text_file(path, text, error)) {
            failures.push_back(std::move(error));
            return false;
        }
        return true;
    }
    if (!capture::write_text_file(path, text, error)) {
        failures.push_back(std::move(error));
        return false;
    }
    return true;
}

json make_manifest(const std::vector<json>& ipc_records,
                   const std::vector<json>& ws_records,
                   const std::vector<json>& parse_records,
                   const std::vector<json>& live_records,
                   const std::vector<json>& rest_records) {
    auto entry = [](std::string id,
                    std::string file,
                    std::string kind,
                    std::string key,
                    std::string category,
                    std::size_t records) {
        return json{{"id", std::move(id)},
                    {"file", std::move(file)},
                    {"kind", std::move(kind)},
                    {"key", std::move(key)},
                    {"category", std::move(category)},
                    {"records", records}};
    };
    return json{
        {"schema_version", 1},
        {"corpus", "tqsdk-backend-v0.5.1"},
        {"phase", "phase-0"},
        {"generated_by", "tools/contract_capture"},
        {"baseline",
         {{"git_commit", "7b75da12ee8ca599de87e219e5c9769b10f7c401"}, {"version", "0.5.1"}}},
        {"cases",
         json::array(
             {entry(
                  "ipc.frames", "ipc/frames.jsonl", "jsonl", "case_id", "ipc", ipc_records.size()),
              entry(
                  "ws.messages", "ws/messages.jsonl", "jsonl", "case_id", "ws", ws_records.size()),
              entry("ws.parse_errors",
                    "ws/parse_errors.jsonl",
                    "jsonl",
                    "case_id",
                    "ws_parse_error",
                    parse_records.size()),
              entry("ws.live.quote_flow",
                    "ws/live_quote_flow.jsonl",
                    "jsonl",
                    "case_id",
                    "ws_live",
                    live_records.size()),
              entry("rest.http",
                    "rest/http.jsonl",
                    "jsonl",
                    "case_id",
                    "rest",
                    rest_records.size())})},
    };
}

} // namespace

int main(int argc, char** argv) {
    Options options;
    for (int i = 1; i < argc; ++i) {
        const std::string_view arg = argv[i];
        if (arg == "--help" || arg == "-h") {
            print_usage();
            return 0;
        }
        if (arg == "--check") {
            options.check = true;
            continue;
        }
        if (arg == "--out") {
            if (i + 1 >= argc) {
                std::cerr << "--out requires a directory\n";
                return 2;
            }
            options.out = argv[++i];
            continue;
        }
        if (arg == "--only") {
            if (i + 1 >= argc || !parse_only(options, argv[++i])) {
                std::cerr << "--only requires ipc|ws|rest|all\n";
                return 2;
            }
            continue;
        }
        std::cerr << "unknown argument: " << arg << "\n";
        print_usage();
        return 2;
    }

    std::vector<json>        ipc_records;
    std::vector<json>        ws_records;
    std::vector<json>        parse_records;
    std::vector<json>        live_records;
    std::vector<json>        rest_records;
    std::string              error;
    std::vector<std::string> failures;

    if (options.ipc && !capture::capture_ipc(ipc_records, error)) {
        std::cerr << error << "\n";
        return 1;
    }
    if (options.ws) {
        if (!capture::capture_ws_messages(ws_records, error) ||
            !capture::capture_ws_parse_errors(parse_records, error) ||
            !capture::capture_ws_live_quote_flow(live_records, error)) {
            std::cerr << error << "\n";
            return 1;
        }
    }
    if (options.rest && !capture::capture_rest(rest_records, error)) {
        std::cerr << error << "\n";
        return 1;
    }

    if (options.ipc) {
        emit_file(options, "ipc/frames.jsonl", capture::jsonl(ipc_records), failures);
    }
    if (options.ws) {
        emit_file(options, "ws/messages.jsonl", capture::jsonl(ws_records), failures);
        emit_file(options, "ws/parse_errors.jsonl", capture::jsonl(parse_records), failures);
        emit_file(options, "ws/live_quote_flow.jsonl", capture::jsonl(live_records), failures);
    }
    if (options.rest) {
        emit_file(options, "rest/http.jsonl", capture::jsonl(rest_records), failures);
    }
    if (options.all) {
        const auto manifest =
            make_manifest(ipc_records, ws_records, parse_records, live_records, rest_records);
        emit_file(options, "manifest.json", manifest.dump(2) + "\n", failures);
    }

    if (!failures.empty()) {
        for (const auto& failure : failures) {
            std::cerr << "FAIL: " << failure << "\n";
        }
        return 1;
    }

    if (options.check) {
        std::cout << "Golden corpus OK: ipc=" << ipc_records.size() << " ws=" << ws_records.size()
                  << " ws_parse=" << parse_records.size() << " ws_live=" << live_records.size()
                  << " rest=" << rest_records.size() << "\n";
    } else {
        std::cout << "Wrote golden corpus to " << options.out << " (ipc=" << ipc_records.size()
                  << " ws=" << ws_records.size() << " ws_parse=" << parse_records.size()
                  << " ws_live=" << live_records.size() << " rest=" << rest_records.size() << ")\n";
    }
    return 0;
}
