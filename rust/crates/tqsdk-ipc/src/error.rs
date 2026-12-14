use thiserror::Error;

#[derive(Debug, Error)]
pub enum IpcError {
    #[error("io: {0}")]
    Io(#[from] std::io::Error),
    #[error("protocol: {0}")]
    Protocol(String),
    #[error("json: {0}")]
    Json(#[from] serde_json::Error),
    #[error("msgpack: {0}")]
    Msgpack(String),
    #[error("unsupported: {0}")]
    Unsupported(String),
    #[error("closed: {0}")]
    Closed(String),
}

pub type Result<T> = std::result::Result<T, IpcError>;
