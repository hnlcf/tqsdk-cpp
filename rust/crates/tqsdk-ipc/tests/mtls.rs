use std::path::{Path, PathBuf};
use std::sync::Arc;
use std::time::Duration;

use tokio::net::TcpListener;
use tokio_rustls::TlsAcceptor;
use tqsdk_ipc::{
    ConnectOptions, FrameEncoding, FrameType, HelloAckBody, HelloBody, IpcConnection, TlsOptions,
    decode_body, read_frame, write_body,
};

fn fixture(name: &str) -> PathBuf {
    Path::new(env!("CARGO_MANIFEST_DIR"))
        .join("tests/fixtures/tls")
        .join(name)
}

fn server_tls(require_client_cert: bool) -> TlsOptions {
    TlsOptions {
        ca_file: fixture("ca.pem"),
        cert_file: fixture("server.pem"),
        key_file: fixture("server.key"),
        server_name: "localhost".to_string(),
        verify_peer: true,
        require_client_cert,
    }
}

fn client_tls(cert: Option<(&str, &str)>, server_name: &str) -> TlsOptions {
    let (cert_file, key_file) = cert.unwrap_or(("client.pem", "client.key"));
    TlsOptions {
        ca_file: fixture("ca.pem"),
        cert_file: fixture(cert_file),
        key_file: fixture(key_file),
        server_name: server_name.to_string(),
        verify_peer: true,
        require_client_cert: false,
    }
}

async fn spawn_server(
    require_client_cert: bool,
) -> (
    std::net::SocketAddr,
    tokio::task::JoinHandle<Result<(), String>>,
) {
    let acceptor = TlsAcceptor::from(Arc::new(
        server_tls(require_client_cert)
            .server_config()
            .expect("server config"),
    ));
    let listener = TcpListener::bind("127.0.0.1:0").await.expect("listener");
    let addr = listener.local_addr().expect("addr");
    let task = tokio::spawn(async move {
        let (tcp, _) = listener
            .accept()
            .await
            .map_err(|error| format!("accept: {error}"))?;
        let mut stream = acceptor
            .accept(tcp)
            .await
            .map_err(|error| format!("tls accept: {error}"))?;
        let frame = tokio::time::timeout(Duration::from_secs(3), read_frame(&mut stream))
            .await
            .map_err(|_| "server read timeout".to_string())?
            .map_err(|error| format!("server read: {error}"))?;
        if frame.frame_type != FrameType::Hello {
            return Err(format!("unexpected frame {:?}", frame.frame_type));
        }
        let hello: HelloBody =
            decode_body(&frame).map_err(|error| format!("decode hello: {error}"))?;
        if hello.role != "Node" {
            return Err(format!("unexpected role {}", hello.role));
        }
        write_body(
            &mut stream,
            FrameType::HelloAck,
            FrameEncoding::MessagePack,
            &HelloAckBody {
                ok: true,
                error: String::new(),
                ..Default::default()
            },
        )
        .await
        .map_err(|error| format!("server write: {error}"))?;
        Ok(())
    });
    (addr, task)
}

async fn connect_client(
    addr: std::net::SocketAddr,
    tls: TlsOptions,
) -> Result<IpcConnection, String> {
    IpcConnection::connect(&ConnectOptions {
        transport: tqsdk_ipc::Transport::Tcp {
            host: "127.0.0.1".to_string(),
            port: addr.port(),
        },
        encoding: FrameEncoding::MessagePack,
        tls: Some(tls),
    })
    .await
    .map_err(|error| error.to_string())
}

#[tokio::test]
async fn mtls_handshake_authenticates_both_peers_and_exchanges_frames() {
    let (addr, server) = spawn_server(true).await;
    let mut client = connect_client(addr, client_tls(None, "localhost"))
        .await
        .expect("mtls connect");
    client
        .send(
            FrameType::Hello,
            &HelloBody {
                version: 1,
                role: "Node".to_string(),
                name: "mtls-test-node".to_string(),
                ..Default::default()
            },
        )
        .await
        .expect("send hello");
    let frame = tokio::time::timeout(Duration::from_secs(3), client.recv())
        .await
        .expect("recv timeout")
        .expect("recv hello ack");
    assert_eq!(frame.frame_type, FrameType::HelloAck);
    let ack: HelloAckBody = decode_body(&frame).expect("decode ack");
    assert!(ack.ok);
    server.await.expect("server task").expect("server flow");
}

#[tokio::test]
async fn mtls_server_rejects_client_signed_by_untrusted_ca() {
    let (addr, server) = spawn_server(true).await;
    let result = connect_client(
        addr,
        client_tls(Some(("rogue_client.pem", "rogue_client.key")), "localhost"),
    )
    .await;
    let server_result = tokio::time::timeout(Duration::from_secs(3), server)
        .await
        .expect("server timeout")
        .expect("server join");
    assert!(
        server_result.is_err(),
        "server must reject untrusted client"
    );
    if let Ok(mut connection) = result {
        // Some TLS 1.3 stacks only surface the alert when application data is
        // exchanged; the connection must still fail before any response.
        let send = connection
            .send(
                FrameType::Hello,
                &HelloBody {
                    version: 1,
                    role: "Node".to_string(),
                    name: "rogue".to_string(),
                    ..Default::default()
                },
            )
            .await;
        let recv = tokio::time::timeout(Duration::from_secs(2), connection.recv()).await;
        assert!(
            send.is_err() || matches!(recv, Ok(Err(_)) | Err(_)),
            "rogue connection must not complete a frame exchange"
        );
    }
}

#[tokio::test]
async fn mtls_client_rejects_unexpected_server_name() {
    let (addr, server) = spawn_server(true).await;
    let result = connect_client(addr, client_tls(None, "wrong.example")).await;
    assert!(result.is_err(), "client must verify server identity");
    let server_result = tokio::time::timeout(Duration::from_secs(3), server)
        .await
        .expect("server timeout")
        .expect("server join");
    assert!(server_result.is_err(), "server flow must fail");
}
