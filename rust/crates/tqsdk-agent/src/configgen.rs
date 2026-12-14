use std::path::Path;

use sha1::{Digest, Sha1};
use toml::Value;

use crate::config::valid_id;
use crate::model::{
    CtpSpec, GatewayEndpoint, GatewayIpcSpec, ManagedGatewaySpec, TqMdSpec, TqTdSpec,
};

#[derive(Debug, Clone)]
pub struct GeneratedGatewayConfig {
    pub toml: String,
    pub endpoint: GatewayEndpoint,
    pub config_hash: String,
}

pub fn validate_spec(spec: &ManagedGatewaySpec) -> Result<(), String> {
    if !valid_id(&spec.id) {
        return Err(format!(
            "gateway id '{}' must match [A-Za-z0-9_.-]+ and be at most 64 chars",
            spec.id
        ));
    }
    let md_kind = effective_md_kind(spec);
    let td_kind = effective_td_kind(spec);
    validate_kind("md", &md_kind, &["none", "tq", "ctp", "mock"])?;
    validate_kind("td", &td_kind, &["none", "ctp", "sim", "tq"])?;
    if spec.role.includes_md() && md_kind == "none" {
        return Err("role includes md but md_kind is none".to_string());
    }
    if !spec.role.includes_md() && md_kind != "none" {
        return Err(format!(
            "role '{}' does not include md but md_kind is '{md_kind}'",
            spec.role.as_str()
        ));
    }
    if spec.role.includes_td() && td_kind == "none" {
        return Err("role includes td but td_kind is none".to_string());
    }
    if !spec.role.includes_td() && td_kind != "none" {
        return Err(format!(
            "role '{}' does not include td but td_kind is '{td_kind}'",
            spec.role.as_str()
        ));
    }
    if md_kind == "ctp" || td_kind == "ctp" {
        let ctp = spec
            .ctp
            .as_ref()
            .ok_or_else(|| "ctp_kind requires [ctp] account configuration".to_string())?;
        validate_ctp(ctp)?;
    }
    if let Some(ipc) = &spec.ipc {
        validate_ipc(ipc)?;
    }
    if let Some(controller) = &spec.controller_id
        && !controller.is_empty()
        && controller.len() > 128
    {
        return Err("controller_id is too long".to_string());
    }
    Ok(())
}

fn effective_md_kind(spec: &ManagedGatewaySpec) -> String {
    spec.md_kind
        .clone()
        .unwrap_or_else(|| {
            if spec.role.includes_md() {
                "ctp".to_string()
            } else {
                "none".to_string()
            }
        })
        .to_ascii_lowercase()
}

fn effective_td_kind(spec: &ManagedGatewaySpec) -> String {
    spec.td_kind
        .clone()
        .unwrap_or_else(|| {
            if spec.role.includes_td() {
                "ctp".to_string()
            } else {
                "none".to_string()
            }
        })
        .to_ascii_lowercase()
}

fn validate_kind(which: &str, kind: &str, allowed: &[&str]) -> Result<(), String> {
    if allowed.contains(&kind) {
        Ok(())
    } else {
        Err(format!(
            "unsupported {which}_kind '{kind}'; expected one of {}",
            allowed.join(", ")
        ))
    }
}

fn validate_ctp(ctp: &CtpSpec) -> Result<(), String> {
    for (name, value) in [
        ("broker_id", ctp.broker_id.as_str()),
        ("user_id", ctp.user_id.as_str()),
        ("password", ctp.password.as_str()),
        ("md_front", ctp.md_front.as_str()),
        ("td_front", ctp.td_front.as_str()),
    ] {
        if value.trim().is_empty() {
            return Err(format!("ctp.{name} is required"));
        }
    }
    Ok(())
}

fn validate_ipc(ipc: &GatewayIpcSpec) -> Result<(), String> {
    let transport = ipc
        .transport
        .clone()
        .unwrap_or_else(|| "uds".to_string())
        .to_ascii_lowercase();
    if !matches!(transport.as_str(), "uds" | "tcp") {
        return Err(format!(
            "ipc.transport must be 'uds' or 'tcp', got '{transport}'"
        ));
    }
    if let Some(encoding) = &ipc.encoding
        && !matches!(encoding.to_ascii_lowercase().as_str(), "json" | "msgpack")
    {
        return Err(format!(
            "ipc.encoding must be json or msgpack, got '{encoding}'"
        ));
    }
    if transport == "tcp" && ipc.tcp_port.is_none() {
        return Err("ipc.tcp_port is required for tcp transport".to_string());
    }
    if transport == "uds" && ipc.tls.as_ref().is_some_and(|tls| tls.is_enabled()) {
        return Err("ipc.tls is only supported with tcp transport".to_string());
    }
    if let Some(tls) = &ipc.tls
        && tls.is_enabled()
        && (tls.ca_file.is_empty() || tls.cert_file.is_empty() || tls.key_file.is_empty())
    {
        return Err("ipc.tls requires ca_file, cert_file and key_file".to_string());
    }
    Ok(())
}

pub fn render_gateway_config(
    spec: &ManagedGatewaySpec,
    state_dir: &Path,
) -> Result<GeneratedGatewayConfig, String> {
    validate_spec(spec)?;
    let md_kind = effective_md_kind(spec);
    let td_kind = effective_td_kind(spec);

    let (ipc_table, endpoint) = build_ipc_table(spec, state_dir)?;
    let mut root = toml::Table::new();

    let mut gateway = toml::Table::new();
    gateway.insert("ipc".to_string(), Value::String("agent".to_string()));
    gateway.insert("id".to_string(), Value::String(spec.id.clone()));
    if let Some(controller) = &spec.controller_id
        && !controller.is_empty()
    {
        gateway.insert(
            "controller_id".to_string(),
            Value::String(controller.clone()),
        );
    }
    root.insert("gateway".to_string(), Value::Table(gateway));

    let mut ipc_root = toml::Table::new();
    ipc_root.insert("agent".to_string(), Value::Table(ipc_table));
    root.insert("ipc".to_string(), Value::Table(ipc_root));

    let mut md = toml::Table::new();
    md.insert("kind".to_string(), Value::String(md_kind.clone()));
    match md_kind.as_str() {
        "tq" => {
            if let Some(tq) = &spec.tq_md {
                md.insert("tq".to_string(), Value::Table(tq_md_table(tq)));
            }
        }
        "mock" => {
            if let Some(mock) = &spec.mock_md {
                let mut table = toml::Table::new();
                if let Some(symbol) = &mock.symbol {
                    table.insert("symbol".to_string(), Value::String(symbol.clone()));
                }
                if let Some(price) = mock.price {
                    table.insert("price".to_string(), Value::Float(price));
                }
                if let Some(interval) = mock.interval_ms {
                    table.insert("interval_ms".to_string(), Value::Integer(interval as i64));
                }
                if let Some(volume) = mock.volume {
                    table.insert("volume".to_string(), Value::Integer(volume as i64));
                }
                md.insert("mock".to_string(), Value::Table(table));
            }
        }
        _ => {}
    }
    root.insert("md".to_string(), Value::Table(md));

    let mut td = toml::Table::new();
    td.insert("kind".to_string(), Value::String(td_kind.clone()));
    match td_kind.as_str() {
        "ctp" => {
            let ctp = spec
                .ctp
                .as_ref()
                .ok_or_else(|| "ctp_kind requires ctp config".to_string())?;
            let mut table = ctp_table(ctp, &spec.id, state_dir)?;
            if !ctp.front.trim().is_empty() {
                table.insert("front".to_string(), Value::String(ctp.front.clone()));
            } else {
                table.insert("front".to_string(), Value::String(ctp.td_front.clone()));
            }
            td.insert("ctp".to_string(), Value::Table(table));
        }
        "sim" => {
            if let Some(sim) = &spec.sim_td {
                let mut table = toml::Table::new();
                if let Some(balance) = sim.initial_balance {
                    table.insert("initial_balance".to_string(), Value::Float(balance));
                }
                let mut specs = toml::Table::new();
                for (symbol, item) in &sim.specs {
                    let mut one = toml::Table::new();
                    if let Some(value) = item.volume_multiple {
                        one.insert("volume_multiple".to_string(), Value::Float(value));
                    }
                    if let Some(value) = item.price_tick {
                        one.insert("price_tick".to_string(), Value::Float(value));
                    }
                    if let Some(value) = item.margin_rate {
                        one.insert("margin_rate".to_string(), Value::Float(value));
                    }
                    specs.insert(symbol.clone(), Value::Table(one));
                }
                if !specs.is_empty() {
                    table.insert("specs".to_string(), Value::Table(specs));
                }
                let mut prices = toml::Table::new();
                for (symbol, price) in &sim.last_prices {
                    prices.insert(symbol.clone(), Value::Float(*price));
                }
                if !prices.is_empty() {
                    table.insert("last_prices".to_string(), Value::Table(prices));
                }
                td.insert("sim".to_string(), Value::Table(table));
            }
        }
        "tq" => {
            if let Some(tq) = &spec.tq_td {
                td.insert("tq".to_string(), Value::Table(tq_td_table(tq)));
            }
        }
        _ => {}
    }
    root.insert("td".to_string(), Value::Table(td));

    let toml = toml::to_string(&root)
        .map_err(|error| format!("serialize generated gateway config: {error}"))?;
    let mut hasher = Sha1::new();
    hasher.update(toml.as_bytes());
    let digest = hasher.finalize();
    let config_hash = digest.iter().map(|byte| format!("{byte:02x}")).collect();
    Ok(GeneratedGatewayConfig {
        toml,
        endpoint,
        config_hash,
    })
}

fn build_ipc_table(
    spec: &ManagedGatewaySpec,
    state_dir: &Path,
) -> Result<(toml::Table, GatewayEndpoint), String> {
    let ipc = spec.ipc.clone().unwrap_or_default();
    let transport = ipc
        .transport
        .clone()
        .unwrap_or_else(|| "uds".to_string())
        .to_ascii_lowercase();
    let encoding = ipc
        .encoding
        .clone()
        .unwrap_or_else(|| "msgpack".to_string())
        .to_ascii_lowercase();
    let mut table = toml::Table::new();
    table.insert("name".to_string(), Value::String(spec.id.clone()));
    table.insert("transport".to_string(), Value::String(transport.clone()));
    table.insert("encoding".to_string(), Value::String(encoding));
    if let Some(value) = ipc.handshake_timeout_ms {
        table.insert(
            "handshake_timeout_ms".to_string(),
            Value::Integer(value as i64),
        );
    }
    if let Some(value) = ipc.heartbeat_interval_ms {
        table.insert(
            "heartbeat_interval_ms".to_string(),
            Value::Integer(value as i64),
        );
    }
    if let Some(value) = ipc.heartbeat_timeout_ms {
        table.insert(
            "heartbeat_timeout_ms".to_string(),
            Value::Integer(value as i64),
        );
    }

    let endpoint = if transport == "tcp" {
        let bind_host = ipc
            .tcp_host
            .clone()
            .unwrap_or_else(|| "127.0.0.1".to_string());
        let port = ipc
            .tcp_port
            .ok_or_else(|| "ipc.tcp_port is required for tcp transport".to_string())?;
        let advertise = ipc.advertise_host.clone().unwrap_or_else(|| {
            if bind_host == "0.0.0.0" || bind_host == "::" {
                "127.0.0.1".to_string()
            } else {
                bind_host.clone()
            }
        });
        table.insert("tcp_host".to_string(), Value::String(bind_host));
        table.insert("tcp_port".to_string(), Value::Integer(i64::from(port)));
        let tls_enabled = ipc.tls.as_ref().is_some_and(|tls| tls.is_enabled());
        if let Some(tls) = &ipc.tls
            && tls_enabled
        {
            let mut tls_table = toml::Table::new();
            tls_table.insert("enabled".to_string(), Value::Boolean(true));
            tls_table.insert("ca_file".to_string(), Value::String(tls.ca_file.clone()));
            tls_table.insert(
                "cert_file".to_string(),
                Value::String(tls.cert_file.clone()),
            );
            tls_table.insert("key_file".to_string(), Value::String(tls.key_file.clone()));
            tls_table.insert(
                "server_name".to_string(),
                Value::String(if tls.server_name.is_empty() {
                    "localhost".to_string()
                } else {
                    tls.server_name.clone()
                }),
            );
            tls_table.insert(
                "verify_peer".to_string(),
                Value::Boolean(tls.verify_peer.unwrap_or(true)),
            );
            tls_table.insert(
                "require_client_cert".to_string(),
                Value::Boolean(tls.require_client_cert.unwrap_or(true)),
            );
            table.insert("tls".to_string(), Value::Table(tls_table));
        }
        GatewayEndpoint {
            transport: "tcp".to_string(),
            socket: None,
            host: Some(advertise),
            port: Some(port),
            tls: tls_enabled,
        }
    } else {
        let socket = ipc.socket.clone().unwrap_or_else(|| {
            state_dir
                .join("run")
                .join(format!("{}.sock", spec.id))
                .display()
                .to_string()
        });
        if let Some(parent) = Path::new(&socket).parent() {
            ensure_private_dir(parent)?;
        }
        table.insert("socket".to_string(), Value::String(socket.clone()));
        GatewayEndpoint {
            transport: "uds".to_string(),
            socket: Some(socket),
            host: None,
            port: None,
            tls: false,
        }
    };
    Ok((table, endpoint))
}

fn ctp_table(ctp: &CtpSpec, id: &str, state_dir: &Path) -> Result<toml::Table, String> {
    let flow_path = if ctp.flow_path.trim().is_empty() {
        let path = state_dir.join("flows").join(id);
        ensure_private_dir(&path)?;
        path.display().to_string()
    } else {
        if let Some(parent) = Path::new(&ctp.flow_path).parent()
            && !parent.as_os_str().is_empty()
        {
            ensure_private_dir(parent)?;
        }
        ctp.flow_path.clone()
    };
    let mut table = toml::Table::new();
    table.insert("md_front".to_string(), Value::String(ctp.md_front.clone()));
    table.insert("td_front".to_string(), Value::String(ctp.td_front.clone()));
    table.insert(
        "broker_id".to_string(),
        Value::String(ctp.broker_id.clone()),
    );
    table.insert("user_id".to_string(), Value::String(ctp.user_id.clone()));
    table.insert("password".to_string(), Value::String(ctp.password.clone()));
    table.insert(
        "auth_code".to_string(),
        Value::String(ctp.auth_code.clone()),
    );
    table.insert("app_id".to_string(), Value::String(ctp.app_id.clone()));
    table.insert("flow_path".to_string(), Value::String(flow_path));
    if let Some(value) = ctp.order_interval_ms {
        table.insert(
            "order_interval_ms".to_string(),
            Value::Integer(value as i64),
        );
    }
    if let Some(value) = ctp.front_timeout_ms {
        table.insert("front_timeout_ms".to_string(), Value::Integer(value as i64));
    }
    Ok(table)
}

fn tq_md_table(tq: &TqMdSpec) -> toml::Table {
    let mut table = toml::Table::new();
    if !tq.host.is_empty() {
        table.insert("host".to_string(), Value::String(tq.host.clone()));
    }
    if !tq.port.is_empty() {
        table.insert("port".to_string(), Value::String(tq.port.clone()));
    }
    if !tq.path.is_empty() {
        table.insert("path".to_string(), Value::String(tq.path.clone()));
    }
    table
}

fn tq_td_table(tq: &TqTdSpec) -> toml::Table {
    let mut table = toml::Table::new();
    for (key, value) in [
        ("broker_name", &tq.broker_name),
        ("account_id", &tq.account_id),
        ("password", &tq.password),
        ("broker_id", &tq.broker_id),
        ("front_url", &tq.front_url),
        ("td_url", &tq.td_url),
    ] {
        if !value.is_empty() {
            table.insert(key.to_string(), Value::String(value.clone()));
        }
    }
    table
}

fn ensure_private_dir(path: &Path) -> Result<(), String> {
    std::fs::create_dir_all(path)
        .map_err(|error| format!("create dir {}: {error}", path.display()))?;
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        std::fs::set_permissions(path, std::fs::Permissions::from_mode(0o700))
            .map_err(|error| format!("chmod dir {}: {error}", path.display()))?;
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::model::{CtpSpec, GatewayRole};

    #[test]
    fn renders_ctp_td_only_gateway_with_private_paths() {
        let root =
            std::env::temp_dir().join(format!("tqsdk-agent-configgen-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&root);
        std::fs::create_dir_all(&root).expect("dir");
        let spec = ManagedGatewaySpec {
            id: "ctp-a-td".to_string(),
            role: GatewayRole::Td,
            ctp: Some(CtpSpec {
                md_front: "tcp://md:1".to_string(),
                td_front: "tcp://td:2".to_string(),
                broker_id: "9999".to_string(),
                user_id: "user".to_string(),
                password: "secret-password".to_string(),
                auth_code: "secret-auth".to_string(),
                app_id: "app".to_string(),
                ..Default::default()
            }),
            ..Default::default()
        };
        let generated = render_gateway_config(&spec, &root).expect("config");
        assert!(generated.toml.contains("kind = \"ctp\""));
        assert!(generated.toml.contains("kind = \"none\""));
        assert!(!generated.toml.contains("controller_id"));
        assert_eq!(generated.endpoint.transport, "uds");
        assert!(
            generated
                .endpoint
                .socket
                .as_deref()
                .unwrap_or("")
                .ends_with("run/ctp-a-td.sock")
        );
        assert!(generated.toml.contains("secret-password"));
    }

    #[test]
    fn rejects_role_kind_mismatch_and_missing_ctp_fields() {
        let spec = ManagedGatewaySpec {
            id: "bad".to_string(),
            role: GatewayRole::Td,
            md_kind: Some("tq".to_string()),
            ..Default::default()
        };
        assert!(validate_spec(&spec).is_err());
        let spec = ManagedGatewaySpec {
            id: "ctp".to_string(),
            role: GatewayRole::Td,
            td_kind: Some("ctp".to_string()),
            ctp: Some(CtpSpec::default()),
            ..Default::default()
        };
        assert!(validate_spec(&spec).is_err());
    }
}
