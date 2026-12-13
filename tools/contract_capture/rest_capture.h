#pragma once

#include "common.h"

namespace capture {

/// In-process REST capture: MockMdGateway + SimTdGateway + HttpServer.
bool capture_rest(std::vector<json>& records, std::string& error);

} // namespace capture
