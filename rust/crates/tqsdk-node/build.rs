use std::path::PathBuf;

fn library_names() -> &'static [&'static str] {
    match std::env::var("CARGO_CFG_TARGET_OS").as_deref() {
        Ok("windows") => &["tqsdk_ctp_bridge.dll"],
        Ok("macos") | Ok("ios") => &["libtqsdk_ctp_bridge.dylib"],
        _ => &["libtqsdk_ctp_bridge.so"],
    }
}

fn main() {
    // Integration tests link the gateway crate, which in turn links the CTP
    // bridge. Propagate a runtime search path to the node test binaries so
    // plain `cargo test` works as well as builds launched by build_backend.sh.
    println!("cargo:rerun-if-env-changed=TQSDK_CTP_BRIDGE_LIB_DIR");
    println!("cargo:rerun-if-changed=build.rs");
    let manifest = PathBuf::from(std::env::var("CARGO_MANIFEST_DIR").expect("manifest dir"));
    let root = manifest.join("../../..");
    let names = library_names();
    let explicit = std::env::var_os("TQSDK_CTP_BRIDGE_LIB_DIR").map(PathBuf::from);
    let dir = explicit
        .filter(|dir| names.iter().any(|name| dir.join(name).is_file()))
        .or_else(|| {
            [
                root.join("build-backend"),
                root.join("build-ctp2"),
                root.join("build-ctp"),
                root.join("build"),
                root.join("ctp/build-ctp2"),
                root.join("ctp/build"),
            ]
            .into_iter()
            .find(|dir| names.iter().any(|name| dir.join(name).is_file()))
        });
    let Some(dir) = dir else {
        return;
    };
    match std::env::var("CARGO_CFG_TARGET_OS").as_deref() {
        Ok("windows") => {}
        Ok("macos") | Ok("ios") => {
            println!("cargo:rustc-link-arg=-Wl,-rpath,{}", dir.display());
            println!("cargo:rustc-link-arg=-Wl,-rpath,@loader_path/../lib");
        }
        _ => {
            println!("cargo:rustc-link-arg=-Wl,-rpath,{}", dir.display());
            println!("cargo:rustc-link-arg=-Wl,-rpath,$ORIGIN/../lib");
        }
    }
}
