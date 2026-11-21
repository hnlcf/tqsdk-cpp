//! Native sandbox and registry for TQSDK WebAssembly extensions.
//!
//! This crate intentionally has no dependency on Tauri. The desktop shell,
//! CLI and future headless daemon all use the same host implementation.

pub mod manifest;
pub mod registry;
pub mod sandbox;

pub use manifest::{ExtensionInfo, ManifestError};
pub use registry::{ExtensionRegistry, RegistryError};
pub use sandbox::{
    SandboxError, SandboxLimits, StrategyAction, WasmIndicatorHost, WasmStrategyHost,
};
