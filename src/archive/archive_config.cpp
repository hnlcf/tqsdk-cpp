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
    if (auto value = (*archive)["jobs_db"].value<std::string>(); value.has_value()) {
        cfg.jobs_db = *value;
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
    if (auto value = (*archive)["memory_limit"].value<std::string>(); value.has_value()) {
        cfg.memory_limit = *value;
    }
    if (auto value = (*archive)["temp_directory"].value<std::string>(); value.has_value()) {
        cfg.temp_directory = *value;
    }
    if (auto value = (*archive)["max_temp_directory_size"].value<std::string>();
        value.has_value()) {
        cfg.max_temp_directory_size = *value;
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

    if (auto* universe = (*archive)["universe"].as_table(); universe != nullptr) {
        cfg.universe.all = (*universe)["all"].value<bool>().value_or(cfg.universe.all);
        cfg.universe.priority =
            (*universe)["priority"].value<bool>().value_or(cfg.universe.priority);
        if (auto* items = (*universe)["symbols"].as_array(); items != nullptr) {
            cfg.universe.symbols.clear();
            for (const auto& item : *items) {
                if (auto value = item.value<std::string>(); value.has_value()) {
                    cfg.universe.symbols.push_back(*value);
                }
            }
        }
        if (auto* items = (*universe)["skip_periods"].as_array(); items != nullptr) {
            cfg.universe.skip_periods.clear();
            for (const auto& item : *items) {
                if (auto value = item.value<std::string>(); value.has_value()) {
                    cfg.universe.skip_periods.push_back(*value);
                }
            }
        }
    }

    if (auto* tick = (*archive)["tick"].as_table(); tick != nullptr) {
        cfg.tick.enabled = (*tick)["enabled"].value<bool>().value_or(cfg.tick.enabled);
        if (auto value = (*tick)["batch_size"].value<int64_t>(); value.has_value()) {
            cfg.tick.batch_size = static_cast<int>(std::max<int64_t>(1, *value));
        }
        if (auto value = (*tick)["flush_interval_ms"].value<int64_t>(); value.has_value()) {
            cfg.tick.flush_interval_ms = static_cast<int>(std::max<int64_t>(100, *value));
        }
        if (auto value = (*tick)["subscribe_chunk"].value<int64_t>(); value.has_value()) {
            cfg.tick.subscribe_chunk = static_cast<int>(std::max<int64_t>(1, *value));
        }
        if (auto value = (*tick)["rotation_bytes"].value<int64_t>(); value.has_value()) {
            cfg.tick.rotation_bytes = std::max<int64_t>(0, *value);
        }
        if (auto value = (*tick)["writer_flush_ms"].value<int64_t>(); value.has_value()) {
            cfg.tick.writer_flush_ms = static_cast<int>(std::clamp<int64_t>(*value, 10, 60000));
        }
        if (auto value = (*tick)["compact_retain_hours"].value<int64_t>(); value.has_value()) {
            cfg.tick.compact_retain_hours =
                static_cast<int>(std::clamp<int64_t>(*value, 1, 24 * 3650));
        }
    }

    if (auto* daemon = (*archive)["daemon"].as_table(); daemon != nullptr) {
        if (auto value = (*daemon)["update_interval_seconds"].value<int64_t>(); value.has_value()) {
            cfg.daemon.update_interval_seconds = static_cast<int>(std::max<int64_t>(0, *value));
        }
        cfg.daemon.initial_update =
            (*daemon)["initial_update"].value<bool>().value_or(cfg.daemon.initial_update);
        if (auto value = (*daemon)["default_workers"].value<int64_t>(); value.has_value()) {
            cfg.daemon.default_workers = static_cast<int>(std::clamp<int64_t>(*value, 1, 32));
        }
        if (auto value = (*daemon)["max_queued_jobs"].value<int64_t>(); value.has_value()) {
            cfg.daemon.max_queued_jobs = static_cast<int>(std::clamp<int64_t>(*value, 1, 10000));
        }
        if (auto value = (*daemon)["job_retention_days"].value<int64_t>(); value.has_value()) {
            cfg.daemon.job_retention_days = static_cast<int>(std::clamp<int64_t>(*value, 0, 3650));
        }
        if (auto value = (*daemon)["jobs_db"].value<std::string>(); value.has_value()) {
            cfg.jobs_db = *value;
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
        if (auto value = (*http)["ingest_enabled"].value<bool>(); value.has_value()) {
            cfg.ingest_enabled = *value;
        }
        if (auto value = (*http)["ingest_bind"].value<std::string>(); value.has_value()) {
            cfg.ingest_bind = *value;
        }
        if (auto value = (*http)["ingest_port"].value<int64_t>(); value.has_value()) {
            cfg.ingest_port = static_cast<int>(std::clamp<int64_t>(*value, 1, 65535));
        }
        if (auto value = (*http)["ingest_token"].value<std::string>(); value.has_value()) {
            cfg.ingest_token = *value;
        }
        if (auto value = (*http)["tick_socket"].value<std::string>(); value.has_value()) {
            cfg.tick_socket = *value;
        }
        if (auto value = (*http)["tick_socket_enabled"].value<bool>(); value.has_value()) {
            cfg.tick_socket_enabled = *value;
        }
    }

    if (cfg.db.empty() || cfg.ticks_dir.empty()) {
        return std::unexpected("archive.db and archive.ticks_dir must not be empty");
    }
    return cfg;
}

} // namespace tqsdk::archive
