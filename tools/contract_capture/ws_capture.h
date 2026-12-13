#pragma once

#include "common.h"

namespace capture {

/// Strongly typed WS message serialization/parse cases.
bool capture_ws_messages(std::vector<json>& records, std::string& error);

/// Parse error behavior for malformed client/server messages.
bool capture_ws_parse_errors(std::vector<json>& records, std::string& error);

/// Live WS flow: welcome -> subscribe -> snapshot -> injected quote diff.
bool capture_ws_live_quote_flow(std::vector<json>& records, std::string& error);

} // namespace capture
