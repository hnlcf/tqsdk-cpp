use std::ffi::{CStr, CString, c_char, c_void};

use tokio::sync::mpsc;

type CallbackFn = unsafe extern "C" fn(*mut c_void, *const c_char);

#[link(name = "tqsdk_ctp_bridge")]
unsafe extern "C" {
    fn tq_ctp_abi_version() -> i32;
    fn tq_ctp_create(config_json: *const c_char) -> *mut c_void;
    fn tq_ctp_set_callback(bridge: *mut c_void, callback: Option<CallbackFn>, user: *mut c_void);
    fn tq_ctp_start(bridge: *mut c_void) -> i32;
    fn tq_ctp_stop(bridge: *mut c_void);
    fn tq_ctp_destroy(bridge: *mut c_void);
    fn tq_ctp_subscribe_quotes(bridge: *mut c_void, symbols_json: *const c_char) -> i32;
    fn tq_ctp_release_quotes(bridge: *mut c_void, symbols_json: *const c_char) -> i32;
    fn tq_ctp_insert_order(bridge: *mut c_void, request_json: *const c_char) -> i32;
    fn tq_ctp_cancel_order(bridge: *mut c_void, request_json: *const c_char) -> i32;
    fn tq_ctp_request_snapshot(bridge: *mut c_void) -> i32;
    fn tq_ctp_request_service(bridge: *mut c_void, request_json: *const c_char) -> i32;
}

struct Sink {
    tx: mpsc::UnboundedSender<String>,
}

unsafe extern "C" fn event_trampoline(user: *mut c_void, event: *const c_char) {
    if user.is_null() || event.is_null() {
        return;
    }
    let sink = unsafe { &*(user as *const Sink) };
    let text = unsafe { CStr::from_ptr(event) }
        .to_string_lossy()
        .into_owned();
    let _ = sink.tx.send(text);
}

pub struct CtpFfiBridge {
    bridge: *mut c_void,
    sink: *mut Sink,
    rx: mpsc::UnboundedReceiver<String>,
}

unsafe impl Send for CtpFfiBridge {}

impl CtpFfiBridge {
    pub fn open(config: &str) -> Result<Self, String> {
        // SAFETY: version check only calls a side-effect-free ABI function.
        if unsafe { tq_ctp_abi_version() } != 1 {
            return Err("unsupported CTP bridge ABI version".to_string());
        }
        let config = CString::new(config).map_err(|error| error.to_string())?;
        let (tx, rx) = mpsc::unbounded_channel();
        let sink = Box::into_raw(Box::new(Sink { tx }));
        unsafe {
            let bridge = tq_ctp_create(config.as_ptr());
            if bridge.is_null() {
                drop(Box::from_raw(sink));
                return Err("tq_ctp_create returned null".to_string());
            }
            tq_ctp_set_callback(bridge, Some(event_trampoline), sink.cast());
            if tq_ctp_start(bridge) != 0 {
                tq_ctp_set_callback(bridge, None, std::ptr::null_mut());
                tq_ctp_destroy(bridge);
                drop(Box::from_raw(sink));
                return Err("tq_ctp_start failed".to_string());
            }
            Ok(Self { bridge, sink, rx })
        }
    }

    /// Stop the CTP bridge on a blocking thread so async runtime workers are
    /// not stalled while CTP API `Release()` waits for its threads.
    pub async fn close(self) {
        let _ = tokio::task::spawn_blocking(move || drop(self)).await;
    }

    pub async fn recv(&mut self) -> Option<String> {
        self.rx.recv().await
    }

    pub fn subscribe(&self, symbols: &[String]) -> Result<(), String> {
        self.call(tq_ctp_subscribe_quotes, &serde_json::json!(symbols))
    }

    pub fn release(&self, symbols: &[String]) -> Result<(), String> {
        self.call(tq_ctp_release_quotes, &serde_json::json!(symbols))
    }

    pub fn insert_order(&self, rid: &str, order: &serde_json::Value) -> Result<(), String> {
        self.call(
            tq_ctp_insert_order,
            &serde_json::json!({"rid": rid, "order": order}),
        )
    }

    pub fn cancel_order(&self, cancel: &serde_json::Value) -> Result<(), String> {
        self.call(tq_ctp_cancel_order, cancel)
    }

    pub fn request_snapshot(&self) -> Result<(), String> {
        if unsafe { tq_ctp_request_snapshot(self.bridge) } == 0 {
            Ok(())
        } else {
            Err("tq_ctp_request_snapshot failed".to_string())
        }
    }

    pub fn request_service(&self, request: &serde_json::Value) -> Result<(), String> {
        self.call(tq_ctp_request_service, request)
    }

    fn call(
        &self,
        function: unsafe extern "C" fn(*mut c_void, *const c_char) -> i32,
        value: &serde_json::Value,
    ) -> Result<(), String> {
        let text = serde_json::to_string(value).map_err(|error| error.to_string())?;
        let text = CString::new(text).map_err(|error| error.to_string())?;
        if unsafe { function(self.bridge, text.as_ptr()) } == 0 {
            Ok(())
        } else {
            Err("CTP bridge command rejected".to_string())
        }
    }
}

impl Drop for CtpFfiBridge {
    fn drop(&mut self) {
        unsafe {
            tq_ctp_stop(self.bridge);
            tq_ctp_destroy(self.bridge);
            drop(Box::from_raw(self.sink));
        }
    }
}
