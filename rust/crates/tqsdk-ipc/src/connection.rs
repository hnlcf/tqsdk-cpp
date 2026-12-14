use std::path::PathBuf;
use std::time::Duration;

use serde::Serialize;
use serde_json::Value;
use tokio::io::{AsyncRead, AsyncWrite};
use tokio::io::{ReadHalf, WriteHalf};
use tokio::net::{TcpStream, UnixStream};
use tokio_rustls::TlsConnector;

use crate::error::{IpcError, Result};
use crate::frame::{Frame, FrameEncoding, FrameType, read_frame, write_body};

pub trait AsyncStream: AsyncRead + AsyncWrite + Unpin + Send {}
impl<T: AsyncRead + AsyncWrite + Unpin + Send> AsyncStream for T {}

#[derive(Debug, Clone)]
pub enum Transport {
    Tcp { host: String, port: u16 },
    Uds { socket: PathBuf },
}

#[derive(Debug, Clone)]
pub struct ConnectOptions {
    pub transport: Transport,
    pub encoding: FrameEncoding,
    pub tls: Option<crate::TlsOptions>,
}

pub struct IpcConnection {
    stream: Box<dyn AsyncStream>,
    encoding: FrameEncoding,
}

pub struct IpcReader {
    stream: ReadHalf<Box<dyn AsyncStream>>,
}

pub struct IpcWriter {
    stream: WriteHalf<Box<dyn AsyncStream>>,
    encoding: FrameEncoding,
}

impl IpcConnection {
    pub async fn connect(options: &ConnectOptions) -> Result<Self> {
        let stream: Box<dyn AsyncStream> = match &options.transport {
            Transport::Tcp { host, port } => {
                let stream = tokio::time::timeout(
                    Duration::from_secs(5),
                    TcpStream::connect((host.as_str(), *port)),
                )
                .await
                .map_err(|_| {
                    IpcError::Io(std::io::Error::new(
                        std::io::ErrorKind::TimedOut,
                        "ipc connect timeout",
                    ))
                })??;
                stream.set_nodelay(true).ok();
                if let Some(tls) = &options.tls {
                    let connector = TlsConnector::from(std::sync::Arc::new(tls.client_config()?));
                    let handshake = connector.connect(tls.server_name()?, stream);
                    let stream = tokio::time::timeout(Duration::from_secs(10), handshake)
                        .await
                        .map_err(|_| IpcError::Protocol("IPC TLS handshake timeout".to_string()))?
                        .map_err(|error| {
                            IpcError::Protocol(format!("IPC TLS handshake failed: {error}"))
                        })?;
                    Box::new(stream)
                } else {
                    Box::new(stream)
                }
            }
            Transport::Uds { socket } => Box::new(
                tokio::time::timeout(Duration::from_secs(5), UnixStream::connect(socket))
                    .await
                    .map_err(|_| {
                        IpcError::Io(std::io::Error::new(
                            std::io::ErrorKind::TimedOut,
                            "ipc uds connect timeout",
                        ))
                    })??,
            ),
        };
        Ok(Self {
            stream,
            encoding: options.encoding,
        })
    }

    pub fn encoding(&self) -> FrameEncoding {
        self.encoding
    }

    pub async fn send<T: Serialize>(&mut self, frame_type: FrameType, body: &T) -> Result<()> {
        tracing::trace!(?frame_type, "send IPC frame");
        write_body(&mut self.stream, frame_type, self.encoding, body).await
    }

    pub async fn send_value(&mut self, frame_type: FrameType, body: &Value) -> Result<()> {
        tracing::trace!(?frame_type, "send IPC frame");
        write_body(&mut self.stream, frame_type, self.encoding, body).await
    }

    pub async fn recv(&mut self) -> Result<Frame> {
        let frame = read_frame(&mut self.stream).await?;
        tracing::trace!(frame_type = ?frame.frame_type, encoding = ?frame.encoding, "receive IPC frame");
        Ok(frame)
    }
}

impl IpcConnection {
    pub fn split(self) -> (IpcReader, IpcWriter) {
        let (reader, writer) = tokio::io::split(self.stream);
        (
            IpcReader { stream: reader },
            IpcWriter {
                stream: writer,
                encoding: self.encoding,
            },
        )
    }
}

impl IpcReader {
    pub async fn recv(&mut self) -> Result<Frame> {
        read_frame(&mut self.stream).await
    }
}

impl IpcWriter {
    pub async fn send<T: Serialize>(&mut self, frame_type: FrameType, body: &T) -> Result<()> {
        write_body(&mut self.stream, frame_type, self.encoding, body).await
    }

    pub async fn send_value(&mut self, frame_type: FrameType, body: &Value) -> Result<()> {
        write_body(&mut self.stream, frame_type, self.encoding, body).await
    }
}
