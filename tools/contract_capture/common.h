#pragma once

#include "tqsdk/base/pch.h"

#include <chrono>
#include <filesystem>
#include <functional>
#include <string>
#include <vector>

namespace capture {

using json = nlohmann::json;

/// Output mode for one golden record.
enum class CompareMode {
    Exact,    ///< values, keys, and types must match
    Shape,    ///< keys and value types must match; values are intentionally erased
    Advisory, ///< recorded for information; text is not a hard compatibility gate
};

std::string compare_mode_name(CompareMode mode);
CompareMode parse_compare_mode(std::string_view name);

/// Convert a JSON value to a stable value shape. Objects keep keys; arrays keep
/// their length and per-element shapes; scalars become type names.
json shape_of(const json& value, int depth = 0);

/// Replace dotted paths with the string "<volatile>". Missing paths are ignored.
void mask_volatile(json& value, const std::vector<std::string>& dotted_paths);

/// Recursively mask a field name anywhere in the tree (used by WS messages).
void mask_field_recursive(json& value, std::string_view key, json replacement);

/// Stable 0x-prefixed or plain lowercase hex.
std::string hex_bytes(const std::vector<uint8_t>& bytes);

/// Canonical single-line JSON (keys are sorted by nlohmann's default object).
std::string dump_json(const json& value);

/// Serialize a vector of records as JSONL, one compact object per line.
std::string jsonl(const std::vector<json>& records);

/// Write text atomically enough for local tooling (write to .tmp then rename).
bool write_text_file(const std::filesystem::path& path, std::string_view text, std::string& error);

/// Compare expected text with an existing file. Returns true on match.
bool compare_text_file(const std::filesystem::path& path,
                       std::string_view             expected,
                       std::string&                 error);

/// Run a coroutine factory on an io_context with a bounded wall-clock timeout.
/// The coroutine must own all of its state; the factory is invoked once.
template <typename Factory>
bool run_coroutine(boost::asio::io_context&  io,
                   Factory&&                 factory,
                   std::chrono::milliseconds timeout,
                   std::string&              error) {
    io.restart();
    bool               done = false;
    std::exception_ptr eptr;
    boost::asio::co_spawn(io, std::forward<Factory>(factory), [&](std::exception_ptr ep) {
        eptr = ep;
        done = true;
    });

    const auto deadline = std::chrono::steady_clock::now() + timeout;
    while (!done) {
        const auto now = std::chrono::steady_clock::now();
        if (now >= deadline) {
            error = "coroutine timed out";
            return false;
        }
        io.restart();
        const auto remaining = deadline - now;
        io.run_for(std::min<std::chrono::steady_clock::duration>(remaining,
                                                                 std::chrono::milliseconds(50)));
    }
    if (eptr) {
        try {
            std::rethrow_exception(eptr);
        } catch (const std::exception& e) {
            error = e.what();
        } catch (...) {
            error = "unknown coroutine exception";
        }
        return false;
    }
    return true;
}

/// Drive pending handlers for a bounded duration without waiting for idle.
void drive_for(boost::asio::io_context& io, std::chrono::milliseconds duration);

} // namespace capture
