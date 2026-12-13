use std::fs;
use std::path::{Path, PathBuf};
use std::sync::Arc;

use base64::Engine;
use rustls::pki_types::{CertificateDer, PrivateKeyDer, ServerName};
use rustls::{ClientConfig, RootCertStore, ServerConfig};
use tokio_rustls::rustls::server::WebPkiClientVerifier;

use crate::error::{IpcError, Result};

#[derive(Debug, Clone)]
pub struct TlsOptions {
    pub ca_file: PathBuf,
    pub cert_file: PathBuf,
    pub key_file: PathBuf,
    pub server_name: String,
    pub verify_peer: bool,
    pub require_client_cert: bool,
}

impl TlsOptions {
    pub fn client_config(&self) -> Result<ClientConfig> {
        install_provider();
        let mut roots = RootCertStore::empty();
        if self.verify_peer {
            for cert in load_certs(&self.ca_file)? {
                roots.add(cert).map_err(|error| {
                    IpcError::Protocol(format!("invalid IPC TLS CA certificate: {error}"))
                })?;
            }
        }
        let builder = ClientConfig::builder().with_root_certificates(roots);
        let certs = load_certs(&self.cert_file)?;
        let key = load_key(&self.key_file)?;
        if certs.is_empty() {
            return Ok(builder.with_no_client_auth());
        }
        builder.with_client_auth_cert(certs, key).map_err(|error| {
            IpcError::Protocol(format!("invalid IPC TLS client identity: {error}"))
        })
    }

    pub fn server_config(&self) -> Result<ServerConfig> {
        install_provider();
        let certs = load_certs(&self.cert_file)?;
        let key = load_key(&self.key_file)?;
        if certs.is_empty() {
            return Err(IpcError::Protocol(
                "IPC TLS server certificate is empty".into(),
            ));
        }
        let builder = ServerConfig::builder();
        let builder = if self.require_client_cert {
            let mut roots = RootCertStore::empty();
            for cert in load_certs(&self.ca_file)? {
                roots.add(cert).map_err(|error| {
                    IpcError::Protocol(format!("invalid IPC TLS client CA: {error}"))
                })?;
            }
            let verifier = WebPkiClientVerifier::builder(Arc::new(roots))
                .build()
                .map_err(|error| IpcError::Protocol(format!("client verifier: {error}")))?;
            builder.with_client_cert_verifier(verifier)
        } else {
            builder.with_no_client_auth()
        };
        builder.with_single_cert(certs, key).map_err(|error| {
            IpcError::Protocol(format!("invalid IPC TLS server identity: {error}"))
        })
    }

    pub fn server_name(&self) -> Result<ServerName<'static>> {
        ServerName::try_from(self.server_name.clone())
            .map_err(|error| IpcError::Protocol(format!("invalid IPC TLS server name: {error}")))
    }
}

#[allow(deprecated)]
fn install_provider() {
    let _ = rustls::crypto::ring::default_provider().install_default();
}

fn load_certs(path: &Path) -> Result<Vec<CertificateDer<'static>>> {
    let bytes = fs::read(path).map_err(IpcError::Io)?;
    let text = String::from_utf8(bytes)
        .map_err(|error| IpcError::Protocol(format!("{} is not PEM: {error}", path.display())))?;
    let mut certs = Vec::new();
    for block in pem_blocks(&text, &["CERTIFICATE"]) {
        certs.push(CertificateDer::from(block));
    }
    if certs.is_empty() {
        return Err(IpcError::Protocol(format!(
            "{} contains no CERTIFICATE block",
            path.display()
        )));
    }
    Ok(certs)
}

fn load_key(path: &Path) -> Result<PrivateKeyDer<'static>> {
    let text = fs::read_to_string(path).map_err(IpcError::Io)?;
    let labels = ["PRIVATE KEY", "RSA PRIVATE KEY", "EC PRIVATE KEY"];
    let block = pem_blocks(&text, &labels)
        .into_iter()
        .next()
        .ok_or_else(|| IpcError::Protocol(format!("{} contains no private key", path.display())))?;
    PrivateKeyDer::try_from(block)
        .map_err(|error| IpcError::Protocol(format!("invalid private key: {error}")))
}

fn pem_blocks(text: &str, labels: &[&str]) -> Vec<Vec<u8>> {
    let mut out = Vec::new();
    for label in labels {
        let begin = format!("-----BEGIN {label}-----");
        let end = format!("-----END {label}-----");
        let mut rest = text;
        while let Some(start) = rest.find(&begin) {
            let body_start = start + begin.len();
            let Some(finish) = rest[body_start..].find(&end) else {
                break;
            };
            let body = &rest[body_start..body_start + finish];
            let encoded: String = body.chars().filter(|ch| !ch.is_whitespace()).collect();
            if let Ok(bytes) = base64::engine::general_purpose::STANDARD.decode(encoded) {
                out.push(bytes);
            }
            rest = &rest[body_start + finish + end.len()..];
        }
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn missing_certificate_is_reported() {
        let options = TlsOptions {
            ca_file: PathBuf::from("/definitely/missing/ca.pem"),
            cert_file: PathBuf::from("/definitely/missing/client.pem"),
            key_file: PathBuf::from("/definitely/missing/client.key"),
            server_name: "localhost".to_string(),
            verify_peer: true,
            require_client_cert: true,
        };
        assert!(options.client_config().is_err());
        assert!(options.server_name().is_ok());
    }
}
