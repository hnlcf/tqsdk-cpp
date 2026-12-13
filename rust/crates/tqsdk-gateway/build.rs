use std::path::PathBuf;

fn main() {
    println!("cargo:rerun-if-env-changed=TQSDK_CTP_BRIDGE_LIB_DIR");
    let manifest = PathBuf::from(std::env::var("CARGO_MANIFEST_DIR").expect("manifest dir"));
    let root = manifest.join("../../..");
    let dir = std::env::var_os("TQSDK_CTP_BRIDGE_LIB_DIR")
        .map(PathBuf::from)
        .or_else(|| {
            [root.join("build-ctp2"), root.join("build-ctp"), root.join("build")]
                .into_iter()
                .find(|path| path.join("libtqsdk_ctp_bridge.so").is_file())
        })
        .unwrap_or_else(|| {
            panic!("libtqsdk_ctp_bridge.so not found; build CTP bridge first or set TQSDK_CTP_BRIDGE_LIB_DIR")
        });
    println!("cargo:rustc-link-search=native={}", dir.display());
    println!("cargo:rustc-link-lib=tqsdk_ctp_bridge");
    println!("cargo:rustc-link-arg=-Wl,-rpath,{}", dir.display());
}
