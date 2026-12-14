pub mod connection;
pub mod error;
pub mod frame;
pub mod handle;
pub mod msgpack;
pub mod protocol;
pub mod tls;

pub use connection::{ConnectOptions, IpcConnection, IpcReader, IpcWriter, Transport};
pub use error::{IpcError, Result};
pub use frame::{
    DEFAULT_ENCODING, Frame, FrameEncoding, FrameType, encode_body, encode_full_frame, read_frame,
    write_body, write_frame,
};
pub use handle::{IpcHandle, IpcOutbound, channel};
pub use protocol::*;
pub use tls::TlsOptions;
