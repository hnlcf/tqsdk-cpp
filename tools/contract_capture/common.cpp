#include "common.h"

#include <fstream>
#include <sstream>

namespace capture {

std::string compare_mode_name(CompareMode mode) {
    switch (mode) {
    case CompareMode::Exact:
        return "exact";
    case CompareMode::Shape:
        return "shape";
    case CompareMode::Advisory:
        return "advisory";
    }
    return "exact";
}

CompareMode parse_compare_mode(std::string_view name) {
    if (name == "shape") {
        return CompareMode::Shape;
    }
    if (name == "advisory") {
        return CompareMode::Advisory;
    }
    return CompareMode::Exact;
}

namespace {

json shape_of_impl(const json& value, int depth) {
    if (depth > 64) {
        return "depth-limit";
    }
    if (value.is_null()) {
        return "null";
    }
    if (value.is_boolean()) {
        return "boolean";
    }
    if (value.is_number()) {
        return "number";
    }
    if (value.is_string()) {
        return "string";
    }
    if (value.is_array()) {
        json items = json::array();
        for (const auto& item : value) {
            items.push_back(shape_of_impl(item, depth + 1));
        }
        return json{{"$type", "array"}, {"len", value.size()}, {"items", std::move(items)}};
    }
    if (value.is_object()) {
        json out = json::object();
        for (auto it = value.begin(); it != value.end(); ++it) {
            out[it.key()] = shape_of_impl(it.value(), depth + 1);
        }
        return out;
    }
    return "unknown";
}

void mask_path(json& value, const std::vector<std::string>& segments, std::size_t index) {
    if (index >= segments.size()) {
        value = "<volatile>";
        return;
    }
    if (!value.is_object()) {
        return;
    }
    auto it = value.find(segments[index]);
    if (it == value.end()) {
        return;
    }
    if (index + 1 == segments.size()) {
        *it = "<volatile>";
        return;
    }
    mask_path(*it, segments, index + 1);
}

void mask_recursive(json& value, std::string_view key, const json& replacement, int depth) {
    if (depth > 64) {
        return;
    }
    if (value.is_object()) {
        for (auto it = value.begin(); it != value.end(); ++it) {
            if (it.key() == key) {
                *it = replacement;
            } else {
                mask_recursive(*it, key, replacement, depth + 1);
            }
        }
    } else if (value.is_array()) {
        for (auto& item : value) {
            mask_recursive(item, key, replacement, depth + 1);
        }
    }
}

} // namespace

json shape_of(const json& value, int depth) {
    return shape_of_impl(value, depth);
}

void mask_volatile(json& value, const std::vector<std::string>& dotted_paths) {
    for (const auto& path : dotted_paths) {
        std::vector<std::string> segments;
        std::size_t              begin = 0;
        while (begin <= path.size()) {
            const auto end = path.find('.', begin);
            const auto len = end == std::string::npos ? path.size() - begin : end - begin;
            if (len > 0) {
                segments.emplace_back(path.substr(begin, len));
            }
            if (end == std::string::npos) {
                break;
            }
            begin = end + 1;
        }
        if (!segments.empty()) {
            mask_path(value, segments, 0);
        }
    }
}

void mask_field_recursive(json& value, std::string_view key, json replacement) {
    mask_recursive(value, key, replacement, 0);
}

std::string hex_bytes(const std::vector<uint8_t>& bytes) {
    std::string out;
    out.reserve(bytes.size() * 2);
    for (const auto byte : bytes) {
        out += fmt::format("{:02x}", static_cast<unsigned>(byte));
    }
    return out;
}

std::string dump_json(const json& value) {
    return value.dump();
}

std::string jsonl(const std::vector<json>& records) {
    std::string out;
    for (const auto& record : records) {
        out += record.dump();
        out.push_back('\n');
    }
    return out;
}

bool write_text_file(const std::filesystem::path& path, std::string_view text, std::string& error) {
    std::error_code ec;
    if (path.has_parent_path()) {
        std::filesystem::create_directories(path.parent_path(), ec);
        if (ec) {
            error =
                fmt::format("create_directories {}: {}", path.parent_path().string(), ec.message());
            return false;
        }
    }
    const auto temp = path.string() + ".tmp";
    {
        std::ofstream out(temp, std::ios::binary | std::ios::trunc);
        if (!out) {
            error = fmt::format("open {} for write failed", temp);
            return false;
        }
        out.write(text.data(), static_cast<std::streamsize>(text.size()));
        if (!out) {
            error = fmt::format("write {} failed", temp);
            return false;
        }
    }
    std::filesystem::rename(temp, path, ec);
    if (ec) {
        error = fmt::format("rename {} -> {}: {}", temp, path.string(), ec.message());
        return false;
    }
    return true;
}

bool compare_text_file(const std::filesystem::path& path,
                       std::string_view             expected,
                       std::string&                 error) {
    std::ifstream in(path, std::ios::binary);
    if (!in) {
        error = fmt::format("golden file missing: {}", path.string());
        return false;
    }
    std::ostringstream buffer;
    buffer << in.rdbuf();
    const std::string actual = buffer.str();
    if (actual == expected) {
        return true;
    }
    std::size_t line = 1;
    std::size_t pos  = 0;
    while (pos < actual.size() && pos < expected.size() && actual[pos] == expected[pos]) {
        if (actual[pos] == '\n') {
            ++line;
        }
        ++pos;
    }
    const auto actual_line = actual.substr(pos, std::min<std::size_t>(120, actual.size() - pos));
    const auto expected_line =
        expected.substr(pos, std::min<std::size_t>(120, expected.size() - pos));
    error =
        fmt::format("golden mismatch in {} at byte {} (line {}):\n  actual:   {}\n  expected: {}",
                    path.string(),
                    pos,
                    line,
                    actual_line,
                    expected_line);
    return false;
}

void drive_for(boost::asio::io_context& io, std::chrono::milliseconds duration) {
    io.restart();
    io.run_for(duration);
}

} // namespace capture
