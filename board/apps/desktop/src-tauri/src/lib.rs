mod bootstrap;
mod commands;
mod extensions;
mod state;
mod supervisor;

use state::DesktopState;
use tauri::{Manager, WebviewUrl, WebviewWindowBuilder};

fn setup_error(message: impl Into<String>) -> tauri::Error {
    let error: Box<dyn std::error::Error> = Box::new(std::io::Error::other(message.into()));
    tauri::Error::Setup(error.into())
}

pub fn run() {
    tauri::Builder::default()
        .plugin(tauri_plugin_single_instance::init(|app, _args, _cwd| {
            if let Some(window) = app.get_webview_window("main") {
                let _ = window.show();
                let _ = window.set_focus();
            }
        }))
        .plugin(tauri_plugin_log::Builder::default().build())
        .plugin(tauri_plugin_dialog::init())
        .plugin(tauri_plugin_shell::init())
        .manage(DesktopState::default())
        .setup(|app| {
            let state = app.state::<DesktopState>();
            let script = match crate::bootstrap::start_runtime(app.handle()) {
                Ok(mut started) => {
                    let bootstrap = started.response();
                    let _ = state.register_allowed_endpoint(&bootstrap.api_base);
                    state
                        .store(started)
                        .map_err(|error| setup_error(format!("runtime state: {error}")))?;
                    format!(
                        "window.__TQSDK_DESKTOP_BOOTSTRAP__ = {};",
                        serde_json::to_string(&bootstrap)
                            .map_err(|error| setup_error(error.to_string()))?
                    )
                }
                Err(error) => {
                    eprintln!("[tqsdk-desktop] runtime bootstrap failed: {error}");
                    if let Ok(data_dir) = app.path().app_data_dir() {
                        let _ = std::fs::create_dir_all(&data_dir);
                        let _ = std::fs::write(
                            data_dir.join("bootstrap-error.txt"),
                            format!("{error}\n"),
                        );
                    }
                    let message = serde_json::to_string(&error.to_string())
                        .map_err(|cause| setup_error(cause.to_string()))?;
                    format!("window.__TQSDK_DESKTOP_ERROR__ = {message};")
                }
            };
            let builder =
                WebviewWindowBuilder::new(app, "main", WebviewUrl::App("index.html".into()))
                    .title("TQSDK Board")
                    .inner_size(1600.0, 960.0)
                    .min_inner_size(1280.0, 800.0)
                    .zoom_hotkeys_enabled(true)
                    .initialization_script(&script);
            let window = builder.build()?;
            // WebKitGTK does not apply a UI scale by itself. A modest zoom keeps
            // the dense layout readable on 1440p/4K panels while CSS px still
            // follow the compositor's device scale factor.
            let _ = window.set_zoom(1.05);
            Ok(())
        })
        .invoke_handler(tauri::generate_handler![
            commands::bootstrap_runtime,
            commands::desktop_http,
            commands::desktop_register_endpoint,
            commands::desktop_probe_endpoint,
            commands::desktop_save_connection,
            commands::desktop_diagnostic,
            commands::runtime_status,
            commands::shutdown_runtime,
            commands::restart_runtime,
            commands::list_extensions,
            commands::validate_extension,
            commands::install_extension,
            commands::compute_indicator,
            commands::run_strategy_event,
        ])
        .on_window_event(|window, event| {
            if matches!(event, tauri::WindowEvent::CloseRequested { .. }) {
                window.state::<DesktopState>().shutdown();
            }
        })
        .run(tauri::generate_context!())
        .expect("error while running TQSDK desktop");
}
