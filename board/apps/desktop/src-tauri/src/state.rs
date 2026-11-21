use crate::bootstrap::{BootstrapResponse, StartedRuntime};
use std::sync::Mutex;

#[derive(Default)]
pub struct DesktopState {
    runtime: Mutex<Option<StartedRuntime>>,
    /// A remote node origin explicitly registered by the WebView. The REST
    /// bridge only forwards to loopback or this origin, keeping the command
    /// from becoming an unrestricted SSRF proxy.
    allowed_remote_origin: Mutex<Option<String>>,
}

pub fn endpoint_origin(raw: &str) -> Option<String> {
    let value = raw.trim();
    let (scheme, rest) = value.split_once("://")?;
    let scheme = scheme.to_ascii_lowercase();
    if scheme != "http" && scheme != "https" {
        return None;
    }
    let authority = rest.split(['/', '?', '#']).next()?.trim();
    if authority.is_empty() || authority.contains('@') || authority.chars().any(char::is_whitespace) {
        return None;
    }
    Some(format!("{scheme}://{authority}"))
}

fn is_loopback(origin: &str) -> bool {
    let Some((_, rest)) = origin.split_once("://") else {
        return false;
    };
    let authority = rest.split('/').next().unwrap_or(rest);
    let host = if authority.starts_with('[') {
        // IPv6 literals are not used by the local supervisor, but keep parsing
        // conservative instead of treating them as loopback implicitly.
        return false;
    } else {
        authority.split(':').next().unwrap_or(authority)
    };
    host == "127.0.0.1" || host == "localhost"
}

impl DesktopState {
    pub fn current(&self) -> Result<Option<BootstrapResponse>, String> {
        let mut guard = self
            .runtime
            .lock()
            .map_err(|_| "runtime lock poisoned".to_string())?;
        let Some(runtime) = guard.as_mut() else {
            return Ok(None);
        };
        Ok(Some(runtime.response()))
    }

    pub fn store(&self, runtime: StartedRuntime) -> Result<(), String> {
        let mut guard = self
            .runtime
            .lock()
            .map_err(|_| "runtime lock poisoned".to_string())?;
        if guard.is_some() {
            return Err("runtime is already running".into());
        }
        *guard = Some(runtime);
        Ok(())
    }

    pub fn status(&self) -> Result<crate::supervisor::RuntimeStatus, String> {
        let mut guard = self
            .runtime
            .lock()
            .map_err(|_| "runtime lock poisoned".to_string())?;
        guard
            .as_mut()
            .map(|runtime| runtime.response().runtime)
            .ok_or_else(|| "runtime is not running".into())
    }

    pub fn register_allowed_endpoint(&self, url: &str) -> Result<(), String> {
        let origin = endpoint_origin(url).ok_or_else(|| "invalid http(s) endpoint".to_string())?;
        let mut guard = self
            .allowed_remote_origin
            .lock()
            .map_err(|_| "endpoint lock poisoned".to_string())?;
        *guard = Some(origin);
        Ok(())
    }

    pub fn endpoint_allowed(&self, url: &str) -> bool {
        let Some(origin) = endpoint_origin(url) else {
            return false;
        };
        if is_loopback(&origin) {
            return true;
        }
        self.allowed_remote_origin
            .lock()
            .map(|guard| guard.as_deref() == Some(origin.as_str()))
            .unwrap_or(false)
    }

    pub fn shutdown(&self) {
        if let Ok(mut guard) = self.runtime.lock() {
            if let Some(mut runtime) = guard.take() {
                runtime.shutdown();
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_http_origin_and_rejects_credentials() {
        assert_eq!(
            endpoint_origin("http://192.168.1.4:18081/api?x=1"),
            Some("http://192.168.1.4:18081".into())
        );
        assert_eq!(endpoint_origin("https://node.example.com"), Some("https://node.example.com".into()));
        assert_eq!(endpoint_origin("file:///etc/passwd"), None);
        assert_eq!(endpoint_origin("http://user:pass@host:1"), None);
    }

    #[test]
    fn bridge_allowlist_is_scoped() {
        let state = DesktopState::default();
        assert!(state.endpoint_allowed("http://127.0.0.1:1234/healthz"));
        assert!(!state.endpoint_allowed("http://192.168.1.9:18081/healthz"));
        state
            .register_allowed_endpoint("http://192.168.1.9:18081")
            .unwrap();
        assert!(state.endpoint_allowed("http://192.168.1.9:18081/accounts"));
        assert!(!state.endpoint_allowed("http://192.168.1.9:18082/accounts"));
    }
}
