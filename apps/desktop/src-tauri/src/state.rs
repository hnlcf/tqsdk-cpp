use crate::bootstrap::{BootstrapResponse, StartedRuntime};
use std::sync::Mutex;

#[derive(Default)]
pub struct DesktopState {
    runtime: Mutex<Option<StartedRuntime>>,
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
        Ok(Some(BootstrapResponse {
            api_base: runtime.supervisor.api_base(),
            token: runtime.supervisor.token().to_string(),
            runtime: runtime.supervisor.status(),
        }))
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
            .map(|runtime| runtime.supervisor.status())
            .ok_or_else(|| "runtime is not running".into())
    }

    pub fn shutdown(&self) {
        if let Ok(mut guard) = self.runtime.lock() {
            if let Some(mut runtime) = guard.take() {
                runtime.supervisor.shutdown();
            }
        }
    }
}
