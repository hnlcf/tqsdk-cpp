use rand::RngCore;
use serde::Serialize;
use std::fs::{self, File};
use std::io::{Read, Write};
use std::net::{SocketAddr, TcpListener, TcpStream};
use std::path::{Path, PathBuf};
use std::process::{Child, Command, Stdio};
use std::time::{Duration, Instant};

const DEFAULT_READY_TIMEOUT: Duration = Duration::from_secs(30);

#[derive(Debug, thiserror::Error)]
pub enum SupervisorError {
    #[error("io: {0}")]
    Io(#[from] std::io::Error),
    #[error("resource is missing: {0}")]
    MissingResource(String),
    #[error("sidecar failed to start: {0}")]
    Start(String),
    #[error("sidecar did not become reachable within {0:?}")]
    NotReady(Duration),
}

#[derive(Debug, Clone)]
pub struct RuntimePaths {
    pub resource_dir: PathBuf,
    pub data_dir: PathBuf,
    pub config_dir: Option<PathBuf>,
}

#[derive(Debug, Clone, Serialize)]
pub struct RuntimeStatus {
    pub mode: String,
    pub api_base: String,
    pub http_port: u16,
    pub ipc_port: u16,
    pub gw_pid: Option<u32>,
    pub node_pid: Option<u32>,
    pub phase: String,
    pub expected_disconnect: bool,
    pub log_dir: String,
}

pub struct Supervisor {
    paths: RuntimePaths,
    token: String,
    ipc_port: u16,
    http_port: u16,
    gw: Option<Child>,
    node: Option<Child>,
    config_dir: PathBuf,
    log_dir: PathBuf,
}

fn executable_name(base: &str) -> String {
    if cfg!(windows) {
        format!("{base}.exe")
    } else {
        base.to_string()
    }
}

fn env_path(name: &str) -> Option<PathBuf> {
    std::env::var_os(name)
        .filter(|value| !value.is_empty())
        .map(PathBuf::from)
}

fn resource_root(resource_dir: &Path) -> PathBuf {
    let nested = resource_dir.join("resources");
    if nested.is_dir() {
        nested
    } else {
        resource_dir.to_path_buf()
    }
}

fn configure_library_path(command: &mut Command, resource_dir: &Path) {
    let bin = resource_root(resource_dir).join("bin");
    let key = if cfg!(target_os = "macos") {
        "DYLD_LIBRARY_PATH"
    } else if cfg!(windows) {
        "PATH"
    } else {
        "LD_LIBRARY_PATH"
    };
    let existing = std::env::var(key).unwrap_or_default();
    let value = if existing.is_empty() {
        bin.display().to_string()
    } else {
        format!("{}:{existing}", bin.display())
    };
    command.env(key, value);
}

fn candidate_binary(
    paths: &RuntimePaths,
    base: &str,
    env_name: &str,
) -> Result<PathBuf, SupervisorError> {
    if let Some(path) = env_path(env_name) {
        if path.is_file() {
            return Ok(path);
        }
        return Err(SupervisorError::MissingResource(format!(
            "{env_name} points to missing file {}",
            path.display()
        )));
    }
    let name = executable_name(base);
    let root = resource_root(&paths.resource_dir);
    for candidate in [
        root.join("bin").join(&name),
        root.join(&name),
        paths.data_dir.join("bin").join(&name),
    ] {
        if candidate.is_file() {
            return Ok(candidate);
        }
    }
    Err(SupervisorError::MissingResource(format!(
        "{} (set {env_name} or bundle it in resources/bin)",
        name
    )))
}

fn parse_u16_assignment(text: &str, key: &str) -> Option<u16> {
    for line in text.lines() {
        let line = line.split('#').next().unwrap_or("").trim();
        let Some((name, value)) = line.split_once('=') else {
            continue;
        };
        if name.trim() == key {
            return value.trim().parse::<u16>().ok();
        }
    }
    None
}

fn parse_external_ports(gw: &str, node: &str) -> Result<(u16, u16), SupervisorError> {
    let ipc_port = parse_u16_assignment(gw, "tcp_port")
        .or_else(|| parse_u16_assignment(node, "tcp_port"))
        .ok_or_else(|| SupervisorError::MissingResource("tcp_port in desktop config".into()))?;
    let node_serve = node
        .split("[serve]")
        .nth(1)
        .unwrap_or_default()
        .split("\n[")
        .next()
        .unwrap_or_default();
    let http_port = parse_u16_assignment(node_serve, "port")
        .ok_or_else(|| SupervisorError::MissingResource("[serve].port in desktop config".into()))?;
    Ok((ipc_port, http_port))
}

fn free_port() -> Result<u16, SupervisorError> {
    let listener = TcpListener::bind(("127.0.0.1", 0))?;
    Ok(listener.local_addr()?.port())
}

fn http_status(port: u16, path: &str, token: &str, timeout: Duration) -> Option<u16> {
    let address: SocketAddr = format!("127.0.0.1:{port}").parse().ok()?;
    let mut stream = TcpStream::connect_timeout(&address, timeout).ok()?;
    let _ = stream.set_read_timeout(Some(timeout));
    let _ = stream.set_write_timeout(Some(timeout));
    write!(
        stream,
        "GET {path} HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nAuthorization: Bearer {token}\r\nConnection: close\r\n\r\n"
    )
    .ok()?;
    let mut response = [0u8; 64];
    let read = stream.read(&mut response).ok()?;
    let head = String::from_utf8_lossy(&response[..read]);
    let mut parts = head.split_whitespace();
    let _http = parts.next()?;
    parts.next()?.parse().ok()
}

fn wait_http(port: u16, token: &str, timeout: Duration) -> Result<u16, SupervisorError> {
    let deadline = Instant::now() + timeout;
    while Instant::now() < deadline {
        // /healthz is exempt from auth and proves the HTTP listener is up.
        // (A settlement-time /readyz may return 503; status() reports that
        // separately.)
        if let Some(status) = http_status(port, "/healthz", token, Duration::from_millis(300)) {
            if status == 200 || status == 503 {
                return Ok(status);
            }
        }
        std::thread::sleep(Duration::from_millis(100));
    }
    Err(SupervisorError::NotReady(timeout))
}

fn render_template(
    template: &str,
    ipc_port: u16,
    http_port: u16,
) -> Result<String, SupervisorError> {
    // The gateway template only needs IPC_PORT; the node template uses both.
    Ok(template
        .replace("{{IPC_PORT}}", &ipc_port.to_string())
        .replace("{{HTTP_PORT}}", &http_port.to_string()))
}

fn copy_or_render(
    template_path: &Path,
    target: &Path,
    ipc_port: u16,
    http_port: u16,
) -> Result<(), SupervisorError> {
    let template = fs::read_to_string(template_path)
        .map_err(|_| SupervisorError::MissingResource(template_path.display().to_string()))?;
    let rendered = render_template(&template, ipc_port, http_port)?;
    fs::write(target, rendered)?;
    Ok(())
}

impl Supervisor {
    pub fn start(paths: RuntimePaths) -> Result<Self, SupervisorError> {
        let mut ipc_port = free_port()?;
        let mut http_port = free_port()?;
        if http_port == ipc_port {
            http_port = free_port()?;
        }
        let mut token_bytes = [0u8; 32];
        rand::thread_rng().fill_bytes(&mut token_bytes);
        let token = hex::encode(token_bytes);
        fs::create_dir_all(&paths.data_dir)?;
        let log_dir = paths.data_dir.join("logs");
        let config_dir = paths
            .config_dir
            .clone()
            .unwrap_or_else(|| paths.data_dir.join("config"));
        fs::create_dir_all(&log_dir)?;
        fs::create_dir_all(&config_dir)?;

        let gw_config = config_dir.join("gw.toml");
        let node_config = config_dir.join("node.toml");
        if paths.config_dir.is_none() {
            let resource_config = resource_root(&paths.resource_dir).join("config");
            copy_or_render(
                &resource_config.join("gw.toml"),
                &gw_config,
                ipc_port,
                http_port,
            )?;
            copy_or_render(
                &resource_config.join("node.toml"),
                &node_config,
                ipc_port,
                http_port,
            )?;
        } else {
            for path in [&gw_config, &node_config] {
                if !path.is_file() {
                    return Err(SupervisorError::MissingResource(path.display().to_string()));
                }
            }
            // An externally managed config owns its ports. Keep the
            // supervisor's readiness/API endpoint in sync with those values.
            let gw_text = fs::read_to_string(&gw_config)?;
            let node_text = fs::read_to_string(&node_config)?;
            (ipc_port, http_port) = parse_external_ports(&gw_text, &node_text)?;
        }

        let gw_bin = candidate_binary(&paths, "tqsdk-gw", "TQSDK_GW_BIN")?;
        let node_bin = candidate_binary(&paths, "tqsdk-node", "TQSDK_NODE_BIN")?;
        let gw_log = File::create(log_dir.join("gw.log"))?;
        let node_log = File::create(log_dir.join("node.log"))?;

        let mut gw_command = Command::new(&gw_bin);
        gw_command
            .arg("-c")
            .arg(&gw_config)
            .env("TQSDK_SERVE_TOKEN", &token)
            .stdout(Stdio::from(gw_log))
            .stderr(Stdio::null());
        configure_library_path(&mut gw_command, &paths.resource_dir);
        let mut gw = gw_command
            .spawn()
            .map_err(|error| SupervisorError::Start(format!("{}: {error}", gw_bin.display())))?;

        std::thread::sleep(Duration::from_millis(250));
        let mut node_command = Command::new(&node_bin);
        node_command
            .arg("-c")
            .arg(&node_config)
            .env("TQSDK_SERVE_TOKEN", &token)
            .stdout(Stdio::from(node_log))
            .stderr(Stdio::null());
        configure_library_path(&mut node_command, &paths.resource_dir);
        let node = node_command.spawn();

        let mut node = match node {
            Ok(node) => node,
            Err(error) => {
                let _ = gw.kill();
                let _ = gw.wait();
                return Err(SupervisorError::Start(format!(
                    "{}: {error}",
                    node_bin.display()
                )));
            }
        };

        // Wait for the node. If it exits immediately, report its status instead
        // of leaving a blank desktop window.
        if let Err(error) = wait_http(http_port, &token, DEFAULT_READY_TIMEOUT) {
            let _ = node.kill();
            let _ = node.wait();
            let _ = gw.kill();
            let _ = gw.wait();
            return Err(error);
        }

        Ok(Self {
            paths,
            token,
            ipc_port,
            http_port,
            gw: Some(gw),
            node: Some(node),
            config_dir,
            log_dir,
        })
    }

    pub fn token(&self) -> &str {
        &self.token
    }

    pub fn api_base(&self) -> String {
        format!("http://127.0.0.1:{}", self.http_port)
    }

    pub fn status(&mut self) -> RuntimeStatus {
        let gw_pid = self.gw.as_mut().and_then(|child| {
            if matches!(child.try_wait(), Ok(None)) {
                Some(child.id())
            } else {
                None
            }
        });
        let node_pid = self.node.as_mut().and_then(|child| {
            if matches!(child.try_wait(), Ok(None)) {
                Some(child.id())
            } else {
                None
            }
        });
        let phase = http_status(
            self.http_port,
            "/readyz",
            &self.token,
            Duration::from_millis(300),
        )
        .map(|status| format!("http-{status}"))
        .unwrap_or_else(|| "unreachable".into());
        RuntimeStatus {
            mode: "local".into(),
            api_base: self.api_base(),
            http_port: self.http_port,
            ipc_port: self.ipc_port,
            gw_pid,
            node_pid,
            phase,
            expected_disconnect: false,
            log_dir: self.log_dir.display().to_string(),
        }
    }

    pub fn shutdown(&mut self) {
        for child in [self.node.as_mut(), self.gw.as_mut()].into_iter().flatten() {
            let _ = child.kill();
            let _ = child.wait();
        }
        self.node = None;
        self.gw = None;
        let _ = &self.paths;
        let _ = &self.config_dir;
    }
}

impl Drop for Supervisor {
    fn drop(&mut self) {
        self.shutdown();
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn template_replaces_only_present_placeholders() {
        let gw = render_template("tcp_port = {{IPC_PORT}}", 1234, 18080).unwrap();
        assert_eq!(gw, "tcp_port = 1234");
        let node =
            render_template("tcp_port={{IPC_PORT}}\nport={{HTTP_PORT}}", 1234, 18080).unwrap();
        assert!(node.contains("1234"));
        assert!(node.contains("18080"));
    }

    #[test]
    fn parses_external_serve_port() {
        let gw = "[ipc.desktop]\ntcp_port = 4321\n";
        let node = "[ipc.desktop]\ntcp_port = 4321\n[serve]\nport = 18081\n";
        assert_eq!(parse_external_ports(gw, node).unwrap(), (4321, 18081));
    }

    #[test]
    fn free_port_is_loopback() {
        assert!(free_port().unwrap() > 0);
    }
}
