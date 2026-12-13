#pragma once

#include "common.h"

namespace capture {

/// Capture canonical IPC bodies in both JSON and MessagePack encodings.
bool capture_ipc(std::vector<json>& records, std::string& error);

} // namespace capture
