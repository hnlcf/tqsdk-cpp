#pragma once

#include <algorithm>
#include <initializer_list>
#include <stdexcept>
#include <string>
#include <string_view>
#include <utility>

namespace tqsdk::sql {

/// Render a SQL template containing {{name}} slots.
///
/// Slots are intentionally filled by code, not by the build generator: paths,
/// table whitelists and IN-list expressions are runtime values. Callers must
/// pass already-quoted values for SQL literals/identifiers.
inline std::string
render(std::string_view                                                     template_sql,
       std::initializer_list<std::pair<std::string_view, std::string_view>> values) {
    std::string output;
    output.reserve(template_sql.size() + 64);
    std::size_t position = 0;
    while (true) {
        const auto open = template_sql.find("{{", position);
        if (open == std::string_view::npos) {
            output.append(template_sql.substr(position));
            break;
        }
        output.append(template_sql.substr(position, open - position));
        const auto close = template_sql.find("}}", open + 2);
        if (close == std::string_view::npos) {
            throw std::invalid_argument("unterminated SQL template slot");
        }
        const auto name  = template_sql.substr(open + 2, close - open - 2);
        const auto match = std::find_if(values.begin(), values.end(), [name](const auto& value) {
            return value.first == name;
        });
        if (match == values.end()) {
            throw std::invalid_argument("unknown SQL template slot: " + std::string(name));
        }
        output.append(match->second);
        position = close + 2;
    }
    return output;
}

} // namespace tqsdk::sql
