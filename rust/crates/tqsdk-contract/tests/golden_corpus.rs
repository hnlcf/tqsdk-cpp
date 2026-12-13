use serde_json::json;
use std::collections::BTreeSet;
use std::path::{Path, PathBuf};
use tqsdk_contract::{CompareMode, ContractError, Corpus, Inventory, mask_volatile, shape_of};

fn repo_root() -> PathBuf {
    Path::new(env!("CARGO_MANIFEST_DIR"))
        .join("../../..")
        .canonicalize()
        .expect("repository root must resolve")
}

#[test]
fn golden_corpus_loads_and_self_diff_is_clean() {
    let corpus = Corpus::load(repo_root().join("contracts/golden")).expect("corpus loads");
    assert!(corpus.records.len() >= 100, "expected a substantial corpus");
    let report = corpus.self_diff();
    assert!(report.is_clean(), "{}", report.summary());
    assert_eq!(report.compared, corpus.records.len());
}

#[test]
fn inventory_counts_and_surfaces_validate() {
    let inventory =
        Inventory::load(repo_root().join("contracts/inventory")).expect("inventory loads");
    inventory.validate().expect("inventory counts match");
    let rest = inventory.rest_node().unwrap();
    assert_eq!(rest.routes.len(), 55);
    let corpus = Corpus::load(repo_root().join("contracts/golden")).expect("corpus loads");
    let case_ids: BTreeSet<&str> = corpus
        .records
        .iter()
        .map(|record| record.case_id.as_str())
        .collect();
    for route in &rest.routes {
        for case_id in &route.golden_cases {
            assert!(
                case_ids.contains(case_id.as_str()),
                "{} references missing golden case {case_id}",
                route.id
            );
        }
    }
    assert_eq!(inventory.rest_archive().unwrap().routes.len(), 17);
    assert_eq!(inventory.ipc().unwrap().frame_types.len(), 21);
    let ws = inventory.ws().unwrap();
    assert_eq!(ws.client_messages.len(), 3);
    assert_eq!(ws.server_messages.len(), 7);
    assert_eq!(inventory.config().unwrap().groups.len(), 3);
    assert_eq!(inventory.db().unwrap().databases.len(), 5);
    assert_eq!(
        inventory.serialization().unwrap().schema_version,
        tqsdk_contract::CONTRACT_SCHEMA_VERSION
    );
}

#[test]
fn pre_insert_single_element_array_quirk_is_frozen() {
    let corpus = Corpus::load(repo_root().join("contracts/golden")).expect("corpus loads");
    let record = corpus.record("rest.pre_insert").expect("case exists");
    let body = &record.fields["body"];
    let array = body
        .as_array()
        .expect("v0.5.1 /pre-insert returns an array");
    assert_eq!(array.len(), 1);
    assert_eq!(array[0]["ok"], json!(true));
    assert!(array[0].get("max_volume").is_some());
}

#[test]
fn unknown_price_roundtrip_keeps_null_on_wire_and_asserts_nonfinite() {
    let corpus = Corpus::load(repo_root().join("contracts/golden")).expect("corpus loads");
    for encoding in ["json", "msgpack"] {
        let case_id = format!("ipc.command_insert_unknown_price.{encoding}");
        let record = corpus.record(&case_id).expect("case exists");
        assert_eq!(
            record.fields["assertions"]["limit_price_nonfinite"],
            json!(true)
        );
        assert!(record.fields["decoded"]["insert"]["limit_price"].is_null());
        assert_eq!(record.compare, CompareMode::Exact);
    }
}

#[test]
fn ws_live_flow_has_four_canonical_messages() {
    let corpus = Corpus::load(repo_root().join("contracts/golden")).expect("corpus loads");
    let record = corpus.record("ws.live.quote_flow").expect("case exists");
    let messages = record.fields["messages"]
        .as_array()
        .expect("messages array exists");
    assert_eq!(messages.len(), 4);
    assert_eq!(messages[0]["message_type"], json!("welcome"));
    assert_eq!(messages[1]["message_type"], json!("subscribed"));
    assert_eq!(messages[2]["message_type"], json!("snapshot"));
    assert_eq!(messages[3]["message_type"], json!("diff"));
    assert_eq!(messages[3]["decoded"]["timestamp_ns"], json!(0));
}

#[test]
fn volatile_masking_is_stable() {
    let mut baseline = json!({"timestamp_ns": 1, "process": {"pid": 42, "value": 1}});
    let mut candidate = json!({"timestamp_ns": 2, "process": {"pid": 99, "value": 1}});
    let paths = vec!["timestamp_ns".to_string(), "process.pid".to_string()];
    mask_volatile(&mut baseline, &paths);
    mask_volatile(&mut candidate, &paths);
    assert_eq!(baseline, candidate);
    assert_eq!(baseline["process"]["value"], json!(1));
}

#[test]
fn volatile_masking_falls_back_to_nested_field_names() {
    let mut value = json!({
        "messages": [
            {"decoded": {"timestamp_ns": 123, "type": "diff"}},
            {"decoded": {"timestamp_ns": 456, "type": "pong"}}
        ]
    });
    mask_volatile(&mut value, &["timestamp_ns".to_string()]);
    assert_eq!(
        value["messages"][0]["decoded"]["timestamp_ns"],
        json!("<volatile>")
    );
    assert_eq!(
        value["messages"][1]["decoded"]["timestamp_ns"],
        json!("<volatile>")
    );
    assert_eq!(value["messages"][0]["decoded"]["type"], json!("diff"));
}

#[test]
fn shape_projection_matches_cpp() {
    assert_eq!(shape_of(&json!(null)), json!("null"));
    assert_eq!(shape_of(&json!(true)), json!("boolean"));
    assert_eq!(shape_of(&json!(1)), json!("number"));
    assert_eq!(shape_of(&json!("x")), json!("string"));
    assert_eq!(
        shape_of(&json!({"a": [1, "x"], "b": {"c": 1}})),
        json!({
            "a": {"$type": "array", "len": 2, "items": ["number", "string"]},
            "b": {"c": "number"}
        })
    );
}

#[test]
fn missing_corpus_is_a_typed_error() {
    let error = Corpus::load(repo_root().join("contracts/does-not-exist")).unwrap_err();
    assert!(matches!(error, ContractError::Io { .. }));
}
