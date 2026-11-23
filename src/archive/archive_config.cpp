#include "tqsdk/archive/archive_config.h"

#include <toml++/toml.hpp>

namespace tqsdk::archive {

std::expected<ArchiveConfig, std::string> load_archive_config(const std::filesystem::path& file) {
    toml::table root;
    try {
        root = toml::parse_file(file.string());
    } catch (const toml::parse_error& e) {
        return std::unexpected("parse archive config failed: " + std::string(e.description()));
    }

    auto* archive = root["archive"].as_table();
    if (archive == nullptr) {
        return std::unexpected("archive config requires [archive] table");
    }

    ArchiveConfig cfg;
    if (auto value = (*archive)["db"].value<std::string>(); value.has_value()) {
        cfg.db = *value;
    }
    if (auto value = (*archive)["symbols_file"].value<std::string>(); value.has_value()) {
        cfg.symbols_file = *value;
    }
    if (auto value = (*archive)["ticks_dir"].value<std::string>(); value.has_value()) {
        cfg.ticks_dir = *value;
    }
    if (auto value = (*archive)["page_limit"].value<int64_t>(); value.has_value()) {
        cfg.page_limit = static_cast<int>(std::clamp<int64_t>(*value, 1, 5000));
    }
    if (auto value = (*archive)["request_interval_ms"].value<int64_t>(); value.has_value()) {
        cfg.request_interval_ms = static_cast<int>(std::clamp<int64_t>(*value, 0, 60000));
    }
    if (auto value = (*archive)["kline_run_at"].value<std::string>(); value.has_value()) {
        cfg.kline_run_at = *value;
    }
    if (auto* tq = (*archive)["tq"].as_table(); tq != nullptr) {
        if (auto value = (*tq)["host"].value<std::string>(); value.has_value()) {
            cfg.tq_host = *value;
        }
        if (auto value = (*tq)["port"].value<std::string>(); value.has_value()) {
            cfg.tq_port = *value;
        }
        if (auto value = (*tq)["path"].value<std::string>(); value.has_value()) {
            cfg.tq_path = *value;
        }
        if (auto value = (*tq)["ca_file"].value<std::string>(); value.has_value()) {
            cfg.tq_ca_file = *value;
        }
        if (auto value = (*tq)["reconnect_after"].value<int64_t>(); value.has_value()) {
            cfg.tq_reconnect_after = static_cast<int>(std::clamp<int64_t>(*value, 1, 100000));
        }
        if (auto value = (*tq)["read_timeout_seconds"].value<int64_t>(); value.has_value()) {
            cfg.tq_read_timeout_seconds = static_cast<int>(std::clamp<int64_t>(*value, 5, 300));
        }
        if (auto* hosts = (*tq)["fallback_hosts"].as_array(); hosts != nullptr) {
            for (const auto& host : *hosts) {
                if (auto value = host.value<std::string>(); value.has_value() && !value->empty()) {
                    cfg.tq_fallback_hosts.push_back(*value);
                }
            }
        }
    }

    if (auto* proxy = (*archive)["proxy"].as_table(); proxy != nullptr) {
        bool enabled = false;
        if (auto value = (*proxy)["enabled"].value<bool>(); value.has_value()) {
            enabled = *value;
        }
        ArchiveProxyConfig base;
        if (auto value = (*proxy)["name"].value<std::string>(); value.has_value()) {
            base.name = *value;
        }
        if (auto value = (*proxy)["type"].value<std::string>(); value.has_value()) {
            base.type = *value;
        }
        if (auto value = (*proxy)["host"].value<std::string>(); value.has_value()) {
            base.host = *value;
        }
        if (auto value = (*proxy)["port"].value<int64_t>(); value.has_value()) {
            base.port = static_cast<int>(*value);
        }
        if (auto value = (*proxy)["username"].value<std::string>(); value.has_value()) {
            base.username = *value;
        }
        if (auto value = (*proxy)["password"].value<std::string>(); value.has_value()) {
            base.password = *value;
        }

        auto parse_entry = [](const toml::table& table, ArchiveProxyConfig entry) {
            if (auto value = table["name"].value<std::string>(); value.has_value()) {
                entry.name = *value;
            }
            if (auto value = table["type"].value<std::string>(); value.has_value()) {
                entry.type = *value;
            }
            if (auto value = table["host"].value<std::string>(); value.has_value()) {
                entry.host = *value;
            }
            if (auto value = table["port"].value<int64_t>(); value.has_value()) {
                entry.port = static_cast<int>(*value);
            }
            if (auto value = table["username"].value<std::string>(); value.has_value()) {
                entry.username = *value;
            }
            if (auto value = table["password"].value<std::string>(); value.has_value()) {
                entry.password = *value;
            }
            return entry;
        };

        if (auto* pool = (*proxy)["pool"].as_array(); pool != nullptr) {
            int index = 0;
            for (const auto& item : *pool) {
                if (auto* table = item.as_table(); table != nullptr) {
                    auto entry = parse_entry(*table, base);
                    if (entry.name.empty()) {
                        entry.name = fmt::format("proxy-{}", ++index);
                    }
                    cfg.tq_proxies.push_back(std::move(entry));
                }
            }
        } else if (enabled) {
            if (base.name.empty()) {
                base.name = "proxy";
            }
            cfg.tq_proxies.push_back(std::move(base));
        }

        if (enabled) {
            if (cfg.tq_proxies.empty()) {
                return std::unexpected("archive.proxy.enabled requires proxy host/port or a pool");
            }
            for (const auto& entry : cfg.tq_proxies) {
                if (entry.host.empty() || entry.port <= 0 || entry.port > 65535) {
                    return std::unexpected("archive.proxy has invalid host/port");
                }
                if (entry.type.empty()) {
                    return std::unexpected("archive.proxy.type must not be empty");
                }
            }
            cfg.tq_proxy_enabled = true;
        }
    }

    if (auto* control = (*archive)["control"].as_table(); control != nullptr) {
        if (auto value = (*control)["pid_file"].value<std::string>(); value.has_value()) {
            cfg.control_pid_file = *value;
        }
        if (auto value = (*control)["socket"].value<std::string>(); value.has_value()) {
            cfg.control_socket = *value;
        }
    }

    if (auto* http = (*archive)["http"].as_table(); http != nullptr) {
        if (auto value = (*http)["bind"].value<std::string>(); value.has_value()) {
            cfg.bind = *value;
        }
        if (auto value = (*http)["port"].value<int64_t>(); value.has_value()) {
            cfg.port = static_cast<int>(std::clamp<int64_t>(*value, 1, 65535));
        }
        if (auto value = (*http)["token"].value<std::string>(); value.has_value()) {
            cfg.token = *value;
        }
    }

    if (cfg.db.empty() || cfg.ticks_dir.empty()) {
        return std::unexpected("archive.db and archive.ticks_dir must not be empty");
    }
    return cfg;
}

} // namespace tqsdk::archive
