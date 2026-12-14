use std::collections::BTreeMap;
use std::path::PathBuf;
use std::time::{SystemTime, UNIX_EPOCH};

use tqsdk_agent::configgen::render_gateway_config;
use tqsdk_agent::model::{
    CtpSpec, GatewayRole, ManagedGatewaySpec, MockMdSpec, SimSpec, SimTdSpec, TqMdSpec,
};
use tqsdk_gateway::config::{MdRuntimeConfig, TdRuntimeConfig, load};

fn temp_root(name: &str) -> PathBuf {
    let stamp = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .expect("clock")
        .as_nanos();
    let root = std::env::temp_dir().join(format!(
        "tqsdk-agent-configgen-{name}-{}-{stamp}",
        std::process::id()
    ));
    std::fs::create_dir_all(&root).expect("temp");
    root
}

fn write_and_load(
    root: &std::path::Path,
    spec: &ManagedGatewaySpec,
) -> tqsdk_gateway::config::LoadedGatewayConfig {
    let generated = render_gateway_config(spec, root).expect("render gateway config");
    let path = root.join(format!("{}.toml", spec.id));
    std::fs::write(&path, generated.toml).expect("write gateway config");
    load(&path).unwrap_or_else(|error| panic!("gateway rejected generated config: {error}"))
}

#[test]
fn generated_gateway_configs_are_accepted_by_real_gateway_loader() {
    let root = temp_root("loader");

    let ctp = ManagedGatewaySpec {
        id: "ctp-a-td".to_string(),
        role: GatewayRole::Td,
        td_kind: Some("ctp".to_string()),
        ctp: Some(CtpSpec {
            md_front: "tcp://md.example:1".to_string(),
            td_front: "tcp://td.example:2".to_string(),
            broker_id: "9999".to_string(),
            user_id: "123456".to_string(),
            password: "secret".to_string(),
            app_id: "app".to_string(),
            ..Default::default()
        }),
        controller_id: Some("node-test".to_string()),
        ipc: Some(tqsdk_agent::GatewayIpcSpec {
            transport: Some("tcp".to_string()),
            tcp_host: Some("0.0.0.0".to_string()),
            tcp_port: Some(15555),
            advertise_host: Some("10.0.0.2".to_string()),
            tls: Some(tqsdk_agent::GatewayTlsSpec {
                enabled: Some(true),
                ca_file: "/tmp/ca.pem".to_string(),
                cert_file: "/tmp/gw.pem".to_string(),
                key_file: "/tmp/gw.key".to_string(),
                server_name: "gw.internal".to_string(),
                verify_peer: Some(true),
                require_client_cert: Some(true),
            }),
            ..Default::default()
        }),
        ..Default::default()
    };
    let loaded = write_and_load(&root, &ctp);
    assert!(matches!(loaded.md, MdRuntimeConfig::None));
    assert!(matches!(loaded.td, TdRuntimeConfig::Ctp(_)));
    assert_eq!(loaded.gateway_id, "ctp-a-td");
    assert_eq!(loaded.required_controller_id, "node-test");
    let endpoint = render_gateway_config(&ctp, &root)
        .expect("endpoint")
        .endpoint;
    assert_eq!(endpoint.transport, "tcp");
    assert_eq!(endpoint.host.as_deref(), Some("10.0.0.2"));
    assert_eq!(endpoint.port, Some(15555));
    assert!(endpoint.tls);

    let md = ManagedGatewaySpec {
        id: "md-tq".to_string(),
        role: GatewayRole::Md,
        md_kind: Some("tq".to_string()),
        tq_md: Some(TqMdSpec {
            host: "openmd.example".to_string(),
            port: "443".to_string(),
            path: "/t/md/front/mobile".to_string(),
        }),
        ..Default::default()
    };
    let loaded = write_and_load(&root, &md);
    assert!(matches!(loaded.md, MdRuntimeConfig::Tq(_)));
    assert!(matches!(loaded.td, TdRuntimeConfig::None));

    let mut specs = BTreeMap::new();
    specs.insert(
        "SHFE.rb2701".to_string(),
        SimSpec {
            volume_multiple: Some(10.0),
            price_tick: Some(1.0),
            margin_rate: Some(0.1),
        },
    );
    let mut last_prices = BTreeMap::new();
    last_prices.insert("SHFE.rb2701".to_string(), 3800.0);
    let sim = ManagedGatewaySpec {
        id: "sim-both".to_string(),
        role: GatewayRole::Both,
        md_kind: Some("mock".to_string()),
        td_kind: Some("sim".to_string()),
        mock_md: Some(MockMdSpec {
            symbol: Some("SHFE.rb2701".to_string()),
            price: Some(3800.0),
            interval_ms: Some(50),
            volume: Some(42),
        }),
        sim_td: Some(SimTdSpec {
            initial_balance: Some(1_000_000.0),
            specs,
            last_prices,
        }),
        ..Default::default()
    };
    let loaded = write_and_load(&root, &sim);
    assert!(matches!(loaded.md, MdRuntimeConfig::Mock(_)));
    assert!(matches!(loaded.td, TdRuntimeConfig::Sim(_)));
}
