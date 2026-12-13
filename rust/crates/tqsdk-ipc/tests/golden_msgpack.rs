use std::path::{Path, PathBuf};

use serde_json::Value;
use tqsdk_ipc::{FrameEncoding, FrameType, encode_full_frame, msgpack};

fn repo_root() -> PathBuf {
    Path::new(env!("CARGO_MANIFEST_DIR"))
        .join("../../..")
        .canonicalize()
        .expect("repo root")
}

fn unhex(text: &str) -> Vec<u8> {
    assert!(text.len().is_multiple_of(2), "hex length must be even");
    (0..text.len())
        .step_by(2)
        .map(|index| u8::from_str_radix(&text[index..index + 2], 16).expect("hex"))
        .collect()
}

#[test]
fn decodes_every_cpp_msgpack_golden_frame() {
    let path = repo_root().join("contracts/golden/ipc/frames.jsonl");
    let text = std::fs::read_to_string(&path).expect("frames corpus");
    let mut checked = 0;
    for line in text.lines().filter(|line| !line.trim().is_empty()) {
        let record: Value = serde_json::from_str(line).expect("record json");
        if record["encoding"] != "msgpack" {
            continue;
        }
        let payload = unhex(record["payload_hex"].as_str().expect("payload_hex"));
        let decoded = msgpack::decode(&payload).unwrap_or_else(|error| {
            panic!("decode {} failed: {error}", record["case_id"]);
        });
        assert_eq!(
            decoded, record["decoded"],
            "decoded body mismatch for {}",
            record["case_id"]
        );
        let reencoded = msgpack::encode(&decoded);
        let roundtrip = msgpack::decode(&reencoded).expect("re-encoded msgpack");
        assert_eq!(roundtrip, decoded, "roundtrip mismatch");
        checked += 1;
    }
    assert_eq!(checked, 25, "expected 25 MessagePack golden frames");
}

#[test]
fn frame_header_roundtrips_the_golden_layout() {
    let payload = b"hello";
    let bytes = encode_full_frame(FrameType::Hello, FrameEncoding::Json, payload);
    assert_eq!(&bytes[0..4], &[0, 0, 0, 7]);
    assert_eq!(bytes[4], FrameType::Hello as u8);
    assert_eq!(bytes[5], FrameEncoding::Json as u8);
    assert_eq!(&bytes[6..], payload);
}

#[test]
fn rejects_truncated_msgpack() {
    assert!(msgpack::decode(&[0x82, 0xa1]).is_err());
}

#[test]
fn command_bodies_roundtrip_through_typed_model() {
    let path = repo_root().join("contracts/golden/ipc/frames.jsonl");
    let text = std::fs::read_to_string(&path).expect("frames corpus");
    let mut checked = 0;
    for line in text.lines().filter(|line| !line.trim().is_empty()) {
        let record: Value = serde_json::from_str(line).expect("record json");
        let case_id = record["case_id"].as_str().unwrap_or("");
        if !(case_id.starts_with("ipc.command_insert") || case_id.starts_with("ipc.command_cancel"))
            || record["encoding"] != "json"
        {
            continue;
        }
        let decoded = record["decoded"].clone();
        let body: tqsdk_ipc::CommandBody =
            serde_json::from_value(decoded.clone()).expect("typed command");
        let reencoded = serde_json::to_value(body).expect("command json");
        assert_eq!(reencoded, decoded, "typed command mismatch for {case_id}");
        checked += 1;
    }
    assert!(checked >= 2, "expected command golden cases");
}
