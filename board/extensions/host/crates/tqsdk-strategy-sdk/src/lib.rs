//! Rust SDK for TQSDK strategy WebAssembly extensions.
//!
//! Strategy extensions use the same no-import, linear-memory ABI as indicator
//! extensions. The host sends one TQW2 event buffer and receives one TQW2
//! action buffer. This keeps live trading and deterministic backtests on the
//! same interface; the host owns time, account state and order submission.

use tqsdk_wasm_abi::{TQW2_HEADER_BYTES, Tqw2Header};

pub struct Context<'a> {
    event_kind: u32,
    event_payload: &'a [u8],
    output: &'a mut [u8],
    written: usize,
}

impl<'a> Context<'a> {
    pub fn event_kind(&self) -> u32 {
        self.event_kind
    }

    pub fn payload(&self) -> &'a [u8] {
        self.event_payload
    }

    /// Append an opaque action payload. Strategy code can use JSON or a
    /// protocol-specific compact encoding; the host validates size and origin.
    pub fn emit(&mut self, action_kind: u32, payload: &[u8]) -> bool {
        let needed = 8 + payload.len();
        if self.written + needed > self.output.len() {
            return false;
        }
        self.output[self.written..self.written + 4].copy_from_slice(&action_kind.to_le_bytes());
        self.output[self.written + 4..self.written + 8]
            .copy_from_slice(&(payload.len() as u32).to_le_bytes());
        self.output[self.written + 8..self.written + 8 + payload.len()].copy_from_slice(payload);
        self.written += needed;
        true
    }

    pub fn emit_log(&mut self, level: u32, message: &str) -> bool {
        let mut payload = Vec::with_capacity(4 + message.len());
        payload.extend_from_slice(&level.to_le_bytes());
        payload.extend_from_slice(message.as_bytes());
        self.emit(100, &payload)
    }
}

/// Parse TQW2 input, call the plugin entry and return the number of action
/// bytes written, or a negative error code. This is the common implementation
/// behind `export_strategy!`.
/// # Safety
///
/// The caller must provide valid, aligned input/output buffers for the entire
/// call. The generated `run` export is the only intended caller; plugin
/// authors should use `export_strategy!` rather than calling this directly.
pub unsafe fn execute(
    input_ptr: *const u8,
    input_len: usize,
    output_ptr: *mut u8,
    output_capacity: usize,
    entry: fn(&mut Context<'_>) -> i32,
) -> i32 {
    if input_ptr.is_null() || output_ptr.is_null() || input_len < TQW2_HEADER_BYTES {
        return -1;
    }
    let input = unsafe { std::slice::from_raw_parts(input_ptr, input_len) };
    let header = match Tqw2Header::decode(input) {
        Ok(header) => header,
        Err(_) => return -2,
    };
    if header.kind == 0 {
        return -3;
    }
    let output = unsafe { std::slice::from_raw_parts_mut(output_ptr, output_capacity) };
    let mut context = Context {
        event_kind: header.kind,
        event_payload: &input[TQW2_HEADER_BYTES..],
        output,
        written: 0,
    };
    if entry(&mut context) != 0 {
        return -4;
    }
    context.written as i32
}

/// Export the ABI used by the Tauri/wasmtime host.
#[macro_export]
macro_rules! export_strategy {
    ($entry:path) => {
        #[no_mangle]
        pub extern "C" fn alloc(size: u32) -> *mut u8 {
            let layout = std::alloc::Layout::from_size_align(size.max(1) as usize, 8).unwrap();
            unsafe { std::alloc::alloc(layout) }
        }

        #[no_mangle]
        pub extern "C" fn dealloc(ptr: *mut u8, size: u32) {
            if ptr.is_null() {
                return;
            }
            if let Ok(layout) = std::alloc::Layout::from_size_align(size.max(1) as usize, 8) {
                unsafe {
                    std::alloc::dealloc(ptr, layout);
                }
            }
        }

        #[no_mangle]
        pub extern "C" fn run(
            input_ptr: *const u8,
            input_len: usize,
            output_ptr: *mut u8,
            output_capacity: usize,
        ) -> i32 {
            unsafe { $crate::execute(input_ptr, input_len, output_ptr, output_capacity, $entry) }
        }
    };
}

#[cfg(test)]
mod tests {
    use super::*;

    fn strategy(ctx: &mut Context<'_>) -> i32 {
        assert_eq!(ctx.event_kind(), tqsdk_wasm_abi::strategy::BAR);
        ctx.emit_log(1, "bar");
        0
    }

    #[test]
    fn event_roundtrip_and_action_append() {
        let input = Tqw2Header {
            kind: tqsdk_wasm_abi::strategy::BAR,
            payload_len: 2,
            flags: 0,
            reserved: 0,
        }
        .encode(&[1, 2])
        .unwrap();
        let mut output = [0u8; 64];
        let written = unsafe {
            execute(
                input.as_ptr(),
                input.len(),
                output.as_mut_ptr(),
                output.len(),
                strategy,
            )
        };
        assert!(written > 8);
        assert_eq!(u32::from_le_bytes(output[0..4].try_into().unwrap()), 100);
    }
}
