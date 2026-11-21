use serde::Serialize;
use std::path::Path;
use tqsdk_wasm_abi::{MAX_BARS, Tqw1Header};
use wasmtime::{Config, Engine, Instance, Memory, Module, Store};

#[derive(Debug, thiserror::Error)]
pub enum SandboxError {
    #[error("load wasm: {0}")]
    Load(String),
    #[error("instantiate: {0}")]
    Instantiate(String),
    #[error("extensions must not import host functions")]
    ImportsNotAllowed,
    #[error("missing or invalid export {0}")]
    Export(String),
    #[error("plugin compute failed with code {0}")]
    Compute(i32),
    #[error("input exceeds limits")]
    Limit,
    #[error("memory operation failed")]
    Memory,
    #[error("extension integrity is not verified")]
    Integrity,
}

#[derive(Debug, Clone)]
pub struct SandboxLimits {
    pub max_fuel: u64,
    pub max_epoch_ms: u64,
}

impl Default for SandboxLimits {
    fn default() -> Self {
        Self {
            max_fuel: 50_000_000,
            max_epoch_ms: 500,
        }
    }
}

pub struct WasmIndicatorHost {
    engine: Engine,
    module: Module,
    limits: SandboxLimits,
}

fn read_f64(bytes: &[u8], offset: usize) -> f64 {
    f64::from_le_bytes(bytes[offset..offset + 8].try_into().unwrap())
}

impl WasmIndicatorHost {
    pub fn load(path: &Path, limits: SandboxLimits) -> Result<Self, SandboxError> {
        let mut config = Config::new();
        config.consume_fuel(true);
        config.epoch_interruption(true);
        let engine = Engine::new(&config).map_err(|error| SandboxError::Load(error.to_string()))?;
        let module = Module::from_file(&engine, path)
            .map_err(|error| SandboxError::Load(error.to_string()))?;
        if module.imports().next().is_some() {
            return Err(SandboxError::ImportsNotAllowed);
        }
        Ok(Self {
            engine,
            module,
            limits,
        })
    }

    /// Execute the existing TQW1 indicator ABI. The returned channels are
    /// always aligned to the input bar count and are copied out of WASM memory.
    pub fn compute(
        &self,
        bars: &[[f64; 5]],
        params: &[f64],
        output_count: usize,
    ) -> Result<Vec<Vec<f64>>, SandboxError> {
        if bars.is_empty() || bars.len() > MAX_BARS || output_count == 0 || output_count > 16 {
            return Err(SandboxError::Limit);
        }
        let mut input = Tqw1Header {
            bars: bars.len() as u32,
            params: params.len() as u32,
            outputs: output_count as u32,
        }
        .encode();
        for value in params {
            input.extend_from_slice(&value.to_le_bytes());
        }
        for field in 0..5 {
            for bar in bars {
                input.extend_from_slice(&bar[field].to_le_bytes());
            }
        }
        let output_bytes = output_count * bars.len() * 8;
        let mut store = Store::new(&self.engine, ());
        store
            .set_fuel(self.limits.max_fuel)
            .map_err(|_| SandboxError::Instantiate("fuel is unavailable".into()))?;
        store.set_epoch_deadline((self.limits.max_epoch_ms / 10).max(1));
        let instance = Instance::new(&mut store, &self.module, &[])
            .map_err(|error| SandboxError::Instantiate(error.to_string()))?;
        let memory: Memory = instance
            .get_memory(&mut store, "memory")
            .ok_or_else(|| SandboxError::Export("memory".into()))?;
        let alloc = instance
            .get_typed_func::<u32, u32>(&mut store, "alloc")
            .map_err(|_| SandboxError::Export("alloc".into()))?;
        let dealloc = instance
            .get_typed_func::<(u32, u32), ()>(&mut store, "dealloc")
            .map_err(|_| SandboxError::Export("dealloc".into()))?;
        let run = instance
            .get_typed_func::<(u32, u32, u32, u32), i32>(&mut store, "run")
            .map_err(|_| SandboxError::Export("run".into()))?;
        let input_ptr = alloc
            .call(&mut store, input.len() as u32)
            .map_err(|error| SandboxError::Instantiate(error.to_string()))?;
        let output_ptr = alloc
            .call(&mut store, output_bytes as u32)
            .map_err(|error| SandboxError::Instantiate(error.to_string()))?;
        if input_ptr == 0 || (output_bytes > 0 && output_ptr == 0) {
            return Err(SandboxError::Memory);
        }
        memory
            .write(&mut store, input_ptr as usize, &input)
            .map_err(|_| SandboxError::Memory)?;
        let written = run
            .call(
                &mut store,
                (
                    input_ptr,
                    input.len() as u32,
                    output_ptr,
                    output_bytes as u32,
                ),
            )
            .map_err(|error| SandboxError::Instantiate(error.to_string()))?;
        if written != output_bytes as i32 {
            return Err(SandboxError::Compute(written));
        }
        let data = memory.data(&store);
        let start = output_ptr as usize;
        let end = start
            .checked_add(output_bytes)
            .ok_or(SandboxError::Memory)?;
        if end > data.len() {
            return Err(SandboxError::Memory);
        }
        let flat = &data[start..end];
        let mut result = Vec::with_capacity(output_count);
        for channel in 0..output_count {
            let mut values = Vec::with_capacity(bars.len());
            let offset = channel * bars.len() * 8;
            for index in 0..bars.len() {
                values.push(read_f64(flat, offset + index * 8));
            }
            result.push(values);
        }
        let _ = dealloc.call(&mut store, (input_ptr, input.len() as u32));
        let _ = dealloc.call(&mut store, (output_ptr, output_bytes as u32));
        Ok(result)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn loads_existing_ema6_plugin_and_computes() {
        let path = std::path::Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("../../../../apps/web/public/plugins/ema6/ema6.wasm");
        if !path.is_file() {
            return;
        }
        let host = WasmIndicatorHost::load(&path, SandboxLimits::default()).unwrap();
        let bars = (0..20)
            .map(|index| {
                let price = 100.0 + index as f64;
                [price, price + 1.0, price - 1.0, price + 0.5, 100.0]
            })
            .collect::<Vec<_>>();
        let out = host
            .compute(
                &bars,
                &[5.0, 10.0, 20.0, 60.0, 120.0, 200.0, 250.0, 500.0],
                8,
            )
            .unwrap();
        assert_eq!(out.len(), 8);
        assert_eq!(out[0].len(), 20);
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize)]
pub struct StrategyAction {
    pub kind: u32,
    pub payload: Vec<u8>,
}

pub struct WasmStrategyHost {
    engine: Engine,
    module: Module,
    limits: SandboxLimits,
}

impl WasmStrategyHost {
    pub fn load(path: &Path, limits: SandboxLimits) -> Result<Self, SandboxError> {
        let mut config = Config::new();
        config.consume_fuel(true);
        config.epoch_interruption(true);
        let engine = Engine::new(&config).map_err(|error| SandboxError::Load(error.to_string()))?;
        let module = Module::from_file(&engine, path)
            .map_err(|error| SandboxError::Load(error.to_string()))?;
        if module.imports().next().is_some() {
            return Err(SandboxError::ImportsNotAllowed);
        }
        Ok(Self {
            engine,
            module,
            limits,
        })
    }

    /// Send one TQW2 event to a strategy. The plugin returns an action stream
    /// of `(kind:u32, length:u32, payload)` records. The host validates the
    /// stream and never executes an action without policy checks.
    pub fn run_event(
        &self,
        event_kind: u32,
        payload: &[u8],
        output_capacity: usize,
    ) -> Result<Vec<StrategyAction>, SandboxError> {
        if payload.len() > tqsdk_wasm_abi::MAX_EVENT_BYTES
            || output_capacity == 0
            || output_capacity > tqsdk_wasm_abi::MAX_ACTION_BYTES
        {
            return Err(SandboxError::Limit);
        }
        let input = tqsdk_wasm_abi::Tqw2Header {
            kind: event_kind,
            payload_len: payload.len() as u32,
            flags: 0,
            reserved: 0,
        }
        .encode(payload)
        .map_err(|_| SandboxError::Limit)?;
        let mut store = Store::new(&self.engine, ());
        store
            .set_fuel(self.limits.max_fuel)
            .map_err(|_| SandboxError::Instantiate("fuel is unavailable".into()))?;
        store.set_epoch_deadline((self.limits.max_epoch_ms / 10).max(1));
        let instance = Instance::new(&mut store, &self.module, &[])
            .map_err(|error| SandboxError::Instantiate(error.to_string()))?;
        let memory = instance
            .get_memory(&mut store, "memory")
            .ok_or_else(|| SandboxError::Export("memory".into()))?;
        let alloc = instance
            .get_typed_func::<u32, u32>(&mut store, "alloc")
            .map_err(|_| SandboxError::Export("alloc".into()))?;
        let dealloc = instance
            .get_typed_func::<(u32, u32), ()>(&mut store, "dealloc")
            .map_err(|_| SandboxError::Export("dealloc".into()))?;
        let run = instance
            .get_typed_func::<(u32, u32, u32, u32), i32>(&mut store, "run")
            .map_err(|_| SandboxError::Export("run".into()))?;
        let input_ptr = alloc
            .call(&mut store, input.len() as u32)
            .map_err(|error| SandboxError::Instantiate(error.to_string()))?;
        let output_ptr = alloc
            .call(&mut store, output_capacity as u32)
            .map_err(|error| SandboxError::Instantiate(error.to_string()))?;
        if input_ptr == 0 || output_ptr == 0 {
            return Err(SandboxError::Memory);
        }
        memory
            .write(&mut store, input_ptr as usize, &input)
            .map_err(|_| SandboxError::Memory)?;
        let written = run
            .call(
                &mut store,
                (
                    input_ptr,
                    input.len() as u32,
                    output_ptr,
                    output_capacity as u32,
                ),
            )
            .map_err(|error| SandboxError::Instantiate(error.to_string()))?;
        if written < 0 || written as usize > output_capacity {
            return Err(SandboxError::Compute(written));
        }
        let data = memory.data(&store);
        let start = output_ptr as usize;
        let end = start
            .checked_add(written as usize)
            .ok_or(SandboxError::Memory)?;
        if end > data.len() {
            return Err(SandboxError::Memory);
        }
        let mut actions = Vec::new();
        let mut cursor = start;
        while cursor < end {
            if cursor + 8 > end {
                return Err(SandboxError::Memory);
            }
            let kind = u32::from_le_bytes(data[cursor..cursor + 4].try_into().unwrap());
            let len = u32::from_le_bytes(data[cursor + 4..cursor + 8].try_into().unwrap()) as usize;
            cursor += 8;
            if cursor + len > end {
                return Err(SandboxError::Memory);
            }
            actions.push(StrategyAction {
                kind,
                payload: data[cursor..cursor + len].to_vec(),
            });
            cursor += len;
        }
        let _ = dealloc.call(&mut store, (input_ptr, input.len() as u32));
        let _ = dealloc.call(&mut store, (output_ptr, output_capacity as u32));
        Ok(actions)
    }
}
