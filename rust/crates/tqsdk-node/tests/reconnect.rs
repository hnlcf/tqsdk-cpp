use std::time::Duration;

use serde_json::{Value, json};
use tokio::io::AsyncWriteExt;
use tokio::net::{TcpListener, TcpStream};
use tokio::sync::{mpsc, oneshot};
use tqsdk_ipc::{
    FrameEncoding, FrameType, HeartbeatBody, HelloAckBody, HelloBody, ResumeAckBody, ResumeBody,
    SubscribeBody, decode_body, read_frame, write_body,
};
use tqsdk_node::config::IpcRuntimeConfig;
use tqsdk_node::runtime::run_ipc;
use tqsdk_serve::{ActorHandle, ServeSettings};

fn settings() -> ServeSettings {
    ServeSettings {
        account_ids: vec!["default".to_string()],
        primary_account: "default".to_string(),
        default_account: "default".to_string(),
        symbols: vec!["SHFE.rb2701".to_string()],
        archive_url: "http://127.0.0.1:1".to_string(),
        ..ServeSettings::default()
    }
}

fn node_ipc(port: u16) -> IpcRuntimeConfig {
    IpcRuntimeConfig {
        transport: tqsdk_ipc::Transport::Tcp {
            host: "127.0.0.1".to_string(),
            port,
        },
        encoding: FrameEncoding::MessagePack,
        handshake_timeout: Duration::from_secs(2),
        heartbeat_interval: Duration::from_millis(30),
        heartbeat_timeout: Duration::from_secs(2),
        name: "reconnect-node".to_string(),
        tls: None,
        controller_id: String::new(),
        gateway_id: String::new(),
    }
}

async fn send_frame<T: serde::Serialize>(
    stream: &mut TcpStream,
    frame_type: FrameType,
    body: &T,
) -> Result<(), String> {
    write_body(stream, frame_type, FrameEncoding::MessagePack, body)
        .await
        .map_err(|error| format!("write {frame_type:?}: {error}"))
}

async fn recv_frame(stream: &mut TcpStream) -> Result<tqsdk_ipc::Frame, String> {
    tokio::time::timeout(Duration::from_secs(2), read_frame(stream))
        .await
        .map_err(|_| "frame read timeout".to_string())?
        .map_err(|error| format!("frame read: {error}"))
}

async fn gateway_hello(stream: &mut TcpStream) -> Result<(), String> {
    send_frame(
        stream,
        FrameType::Hello,
        &HelloBody {
            version: 1,
            role: "Gateway".to_string(),
            name: "mock-gateway".to_string(),
            ..Default::default()
        },
    )
    .await
}

async fn read_until_resume(
    stream: &mut TcpStream,
) -> Result<(ResumeBody, Option<SubscribeBody>), String> {
    let mut subscription: Option<SubscribeBody> = None;
    for _ in 0..32 {
        let frame = recv_frame(stream).await?;
        match frame.frame_type {
            FrameType::Hello => {
                let hello: HelloBody = decode_body(&frame).map_err(|error| error.to_string())?;
                assert_eq!(hello.role, "Node");
                assert_eq!(hello.version, 1);
            }
            FrameType::HelloAck => {
                let ack: HelloAckBody = decode_body(&frame).map_err(|error| error.to_string())?;
                assert!(ack.ok);
            }
            FrameType::Subscribe => {
                let body: SubscribeBody = decode_body(&frame).map_err(|error| error.to_string())?;
                assert!(!body.release, "initial sync must not be a release");
                let entry = subscription.get_or_insert_with(|| SubscribeBody {
                    symbols: Vec::new(),
                    klines: Vec::new(),
                    release: false,
                });
                entry.symbols.extend(body.symbols);
                entry.symbols.sort();
                entry.symbols.dedup();
                entry.klines.extend(body.klines);
            }
            FrameType::Resume => {
                return decode_body(&frame)
                    .map(|resume| (resume, subscription))
                    .map_err(|error| error.to_string());
            }
            FrameType::Heartbeat => {
                send_frame(stream, FrameType::HeartbeatAck, &HeartbeatBody {}).await?;
            }
            other => return Err(format!("unexpected handshake frame {other:?}")),
        }
    }
    Err("resume not received".to_string())
}

fn has_both_symbols(body: &SubscribeBody) -> bool {
    body.symbols.iter().any(|symbol| symbol == "SHFE.ag2701")
        && body.symbols.iter().any(|symbol| symbol == "SHFE.rb2701")
}

async fn read_subscription_until(
    stream: &mut TcpStream,
    mut satisfied: impl FnMut(&SubscribeBody) -> bool,
) -> Result<SubscribeBody, String> {
    let mut seen: std::collections::BTreeSet<String> = std::collections::BTreeSet::new();
    for _ in 0..64 {
        let frame = recv_frame(stream).await?;
        match frame.frame_type {
            FrameType::Subscribe => {
                let body: SubscribeBody = decode_body(&frame).map_err(|error| error.to_string())?;
                if !body.release {
                    seen.extend(body.symbols.iter().cloned());
                    if satisfied(&SubscribeBody {
                        symbols: seen.iter().cloned().collect(),
                        klines: body.klines.clone(),
                        release: false,
                    }) {
                        return Ok(body);
                    }
                }
            }
            FrameType::Heartbeat => {
                send_frame(stream, FrameType::HeartbeatAck, &HeartbeatBody {}).await?;
            }
            FrameType::HeartbeatAck => {}
            FrameType::Hello | FrameType::HelloAck => {}
            other => return Err(format!("unexpected frame while subscribed {other:?}")),
        }
    }
    Err("expected subscription not received".to_string())
}

#[tokio::test]
async fn node_reconnects_resumes_and_resubscribes_desired_symbols() {
    let listener = TcpListener::bind("127.0.0.1:0").await.expect("bind");
    let addr = listener.local_addr().expect("addr");
    let (resync_tx, mut resync_rx) = mpsc::channel::<SubscribeBody>(4);
    let (done_tx, done_rx) = oneshot::channel::<()>();

    let server = tokio::spawn(async move {
        let (mut first, _) = listener.accept().await.expect("first accept");
        gateway_hello(&mut first).await.expect("gateway hello");
        let (resume, initial_subscription) =
            read_until_resume(&mut first).await.expect("first resume");
        assert_eq!(resume.epoch, "");
        assert_eq!(resume.td_next_seq, 1);
        send_frame(
            &mut first,
            FrameType::ResumeAck,
            &ResumeAckBody {
                epoch: "epoch-1".to_string(),
                md_replay: false,
                td_replay: false,
                md_from_seq: 0,
                td_from_seq: 0,
                td_snapshot_required: false,
                md_reset_required: false,
                error: String::new(),
            },
        )
        .await
        .expect("first resume ack");
        let initial = match initial_subscription {
            Some(body) if has_both_symbols(&body) => body,
            _ => read_subscription_until(&mut first, has_both_symbols)
                .await
                .expect("initial subscriptions"),
        };
        let _ = initial;

        let market: Value = json!({
            "meta": {"epoch": "epoch-1", "seq": 1},
            "data": {"quotes": {"SHFE.rb2701": {"last_price": 3800.0}}}
        });
        send_frame(&mut first, FrameType::MarketDataPush, &market)
            .await
            .expect("market push");
        for _ in 0..8 {
            let frame = recv_frame(&mut first).await.expect("heartbeat frame");
            if frame.frame_type == FrameType::Heartbeat {
                send_frame(&mut first, FrameType::HeartbeatAck, &HeartbeatBody {})
                    .await
                    .expect("heartbeat ack");
                break;
            }
            if frame.frame_type == FrameType::HeartbeatAck {
                continue;
            }
            panic!("unexpected frame before disconnect {:?}", frame.frame_type);
        }
        tokio::time::sleep(Duration::from_millis(80)).await;
        let _ = first.shutdown().await;
        drop(first);

        let (mut second, _) = listener.accept().await.expect("second accept");
        gateway_hello(&mut second).await.expect("gateway hello 2");
        let (resume, resync_subscription) =
            read_until_resume(&mut second).await.expect("second resume");
        assert_eq!(resume.epoch, "epoch-1");
        assert_eq!(resume.md_next_seq, 2);
        send_frame(
            &mut second,
            FrameType::ResumeAck,
            &ResumeAckBody {
                epoch: "epoch-1".to_string(),
                md_replay: false,
                td_replay: false,
                md_from_seq: 0,
                td_from_seq: 0,
                td_snapshot_required: false,
                md_reset_required: false,
                error: String::new(),
            },
        )
        .await
        .expect("second resume ack");
        let resync = match resync_subscription {
            Some(body) if has_both_symbols(&body) => body,
            _ => read_subscription_until(&mut second, has_both_symbols)
                .await
                .expect("resync subscription"),
        };
        resync_tx.send(resync).await.expect("resync event");
        let _ = tokio::time::timeout(Duration::from_secs(2), done_rx).await;
        let _ = second.shutdown().await;
    });

    let (ipc, rx) = tqsdk_ipc::channel();
    let actor = ActorHandle::spawn(settings(), ipc);
    let runtime = tokio::spawn(run_ipc(node_ipc(addr.port()), actor.clone(), rx));
    actor
        .ensure_quotes(vec!["SHFE.ag2701".to_string()])
        .await
        .expect("ensure quotes");

    let resync = tokio::time::timeout(Duration::from_secs(5), resync_rx.recv())
        .await
        .expect("resync timeout")
        .expect("resync channel");
    let symbols: std::collections::BTreeSet<&str> =
        resync.symbols.iter().map(String::as_str).collect();
    assert!(symbols.contains("SHFE.rb2701"), "{symbols:?}");
    assert!(symbols.contains("SHFE.ag2701"), "{symbols:?}");
    assert!(!resync.release);

    let _ = done_tx.send(());
    tokio::time::timeout(Duration::from_secs(2), server)
        .await
        .expect("server timeout")
        .expect("server task");
    runtime.abort();
}
