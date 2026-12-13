use std::ffi::{CStr, CString, c_char, c_void};
use std::path::{Path, PathBuf};

use libloading::Library;
use tokio::sync::mpsc;

type CreateFn = unsafe extern "C" fn(*const c_char) -> *mut c_void;
type SetCallbackFn = unsafe extern "C" fn(*mut c_void, Option<CallbackFn>, *mut c_void);
type StartFn = unsafe extern "C" fn(*mut c_void) -> i32;
type StopFn = unsafe extern "C" fn(*mut c_void);
type DestroyFn = unsafe extern "C" fn(*mut c_void);
type StrFn = unsafe extern "C" fn(*mut c_void, *const c_char) -> i32;
type NoArgFn = unsafe extern "C" fn(*mut c_void) -> i32;
type CallbackFn = unsafe extern "C" fn(*mut c_void, *const c_char);

struct Sink {
    tx: mpsc::UnboundedSender<String>,
}

unsafe extern "C" fn event_trampoline(user: *mut c_void, event: *const c_char) {
    if user.is_null() || event.is_null() {
        return;
    }
    // SAFETY: `user` is the Box<Sink> kept alive by CtpFfiBridge.
    let sink = unsafe { &*(user as *const Sink) };
    let text = unsafe { CStr::from_ptr(event) }
        .to_string_lossy()
        .into_owned();
    let _ = sink.tx.send(text);
}

pub struct CtpFfiBridge {
    _library: Library,
    bridge: *mut c_void,
    sink: *mut Sink,
    rx: mpsc::UnboundedReceiver<String>,
    stop: StopFn,
    destroy: DestroyFn,
    subscribe: StrFn,
    release: StrFn,
    insert: StrFn,
    cancel: StrFn,
    snapshot: NoArgFn,
    service: StrFn,
}

impl CtpFfiBridge {
    #[allow(clippy::drop_non_drop)]
    pub fn open(config: &str) -> Result<Self, String> {
        let path = library_path();
        // SAFETY: loading a user-specified native library is inherently unsafe;
        // the path is configuration, not untrusted network input.
        let library = unsafe { Library::new(&path) }
            .map_err(|error| format!("load {}: {error}", path.display()))?;
        unsafe {
            let create: libloading::Symbol<CreateFn> = library
                .get(b"tq_ctp_create")
                .map_err(|error| format!("symbol tq_ctp_create: {error}"))?;
            let set_callback: libloading::Symbol<SetCallbackFn> = library
                .get(b"tq_ctp_set_callback")
                .map_err(|error| format!("symbol tq_ctp_set_callback: {error}"))?;
            let start: libloading::Symbol<StartFn> = library
                .get(b"tq_ctp_start")
                .map_err(|error| format!("symbol tq_ctp_start: {error}"))?;
            let stop: libloading::Symbol<StopFn> = library
                .get(b"tq_ctp_stop")
                .map_err(|error| format!("symbol tq_ctp_stop: {error}"))?;
            let destroy: libloading::Symbol<DestroyFn> = library
                .get(b"tq_ctp_destroy")
                .map_err(|error| format!("symbol tq_ctp_destroy: {error}"))?;
            let subscribe: libloading::Symbol<StrFn> = library
                .get(b"tq_ctp_subscribe_quotes")
                .map_err(|error| format!("symbol tq_ctp_subscribe_quotes: {error}"))?;
            let release: libloading::Symbol<StrFn> = library
                .get(b"tq_ctp_release_quotes")
                .map_err(|error| format!("symbol tq_ctp_release_quotes: {error}"))?;
            let insert: libloading::Symbol<StrFn> = library
                .get(b"tq_ctp_insert_order")
                .map_err(|error| format!("symbol tq_ctp_insert_order: {error}"))?;
            let cancel: libloading::Symbol<StrFn> = library
                .get(b"tq_ctp_cancel_order")
                .map_err(|error| format!("symbol tq_ctp_cancel_order: {error}"))?;
            let snapshot: libloading::Symbol<NoArgFn> = library
                .get(b"tq_ctp_request_snapshot")
                .map_err(|error| format!("symbol tq_ctp_request_snapshot: {error}"))?;
            let service: libloading::Symbol<StrFn> = library
                .get(b"tq_ctp_request_service")
                .map_err(|error| format!("symbol tq_ctp_request_service: {error}"))?;

            let config = CString::new(config).map_err(|error| error.to_string())?;
            let bridge = create(config.as_ptr());
            if bridge.is_null() {
                return Err("tq_ctp_create returned null".to_string());
            }
            let (tx, rx) = mpsc::unbounded_channel();
            let sink = Box::into_raw(Box::new(Sink { tx }));
            set_callback(bridge, Some(event_trampoline), sink.cast());
            if start(bridge) != 0 {
                destroy(bridge);
                drop(Box::from_raw(sink));
                return Err("tq_ctp_start failed".to_string());
            }
            let stop_fn = *stop;
            let destroy_fn = *destroy;
            let subscribe_fn = *subscribe;
            let release_fn = *release;
            let insert_fn = *insert;
            let cancel_fn = *cancel;
            let snapshot_fn = *snapshot;
            let service_fn = *service;
            drop(create);
            drop(set_callback);
            drop(start);
            drop(stop);
            drop(destroy);
            drop(subscribe);
            drop(release);
            drop(insert);
            drop(cancel);
            drop(snapshot);
            drop(service);
            Ok(Self {
                _library: library,
                bridge,
                sink,
                rx,
                stop: stop_fn,
                destroy: destroy_fn,
                subscribe: subscribe_fn,
                release: release_fn,
                insert: insert_fn,
                cancel: cancel_fn,
                snapshot: snapshot_fn,
                service: service_fn,
            })
        }
    }

    pub fn try_recv(&mut self) -> Option<String> {
        self.rx.try_recv().ok()
    }

    pub async fn recv(&mut self) -> Option<String> {
        self.rx.recv().await
    }

    pub fn subscribe(&self, symbols: &[String]) -> Result<(), String> {
        self.call_str(self.subscribe, &serde_json::json!(symbols))
    }

    pub fn release(&self, symbols: &[String]) -> Result<(), String> {
        self.call_str(self.release, &serde_json::json!(symbols))
    }

    pub fn insert_order(&self, rid: &str, order: &serde_json::Value) -> Result<(), String> {
        self.call_str(
            self.insert,
            &serde_json::json!({"rid": rid, "order": order}),
        )
    }

    pub fn cancel_order(&self, cancel: &serde_json::Value) -> Result<(), String> {
        self.call_str(self.cancel, cancel)
    }

    pub fn request_snapshot(&self) -> Result<(), String> {
        if unsafe { (self.snapshot)(self.bridge) } == 0 {
            Ok(())
        } else {
            Err("tq_ctp_request_snapshot failed".to_string())
        }
    }

    pub fn request_service(&self, request: &serde_json::Value) -> Result<(), String> {
        self.call_str(self.service, request)
    }

    fn call_str(&self, function: StrFn, value: &serde_json::Value) -> Result<(), String> {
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
            (self.stop)(self.bridge);
            (self.destroy)(self.bridge);
            drop(Box::from_raw(self.sink));
        }
    }
}

fn library_path() -> PathBuf {
    if let Some(path) = std::env::var_os("TQSDK_CTP_BRIDGE_LIB") {
        return PathBuf::from(path);
    }
    let manifest = Path::new(env!("CARGO_MANIFEST_DIR"));
    let root = manifest.join("../../..");
    for candidate in [
        root.join("build-ctp/libtqsdk_ctp_bridge.so"),
        root.join("build/libtqsdk_ctp_bridge.so"),
    ] {
        if candidate.is_file() {
            return candidate;
        }
    }
    PathBuf::from("libtqsdk_ctp_bridge.so")
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn library_path_is_never_empty() {
        assert!(!library_path().as_os_str().is_empty());
    }
}
