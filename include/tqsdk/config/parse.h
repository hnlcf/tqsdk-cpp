#pragma once

#include "tqsdk/config/config_error.h"
#include "tqsdk/config/model.h"

#include <string>
#include <string_view>

namespace tqsdk {

/// 从 TOML 文本解析网关配置；IPC 组需内联在 [ipc.<key>]。
config::ConfigResult<GatewayConfig> parse_gw_config(std::string_view toml_text) noexcept;
config::ConfigResult<GatewayConfig> try_parse_gw_config(std::string_view toml_text) noexcept;

/// 从 TOML 文本解析 node 配置；账户 IPC 组需内联。
config::ConfigResult<NodeConfig> parse_node_config(std::string_view toml_text) noexcept;
config::ConfigResult<NodeConfig> try_parse_node_config(std::string_view toml_text) noexcept;

/// 从目录或单文件加载；IPC 组优先从 `<config>/ipc/<key>.toml` 解析。
config::ConfigResult<GatewayConfig> load_gw_config(const std::string& path) noexcept;
config::ConfigResult<NodeConfig>    load_node_config(const std::string& path) noexcept;

} // namespace tqsdk
