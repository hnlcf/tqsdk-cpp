use std::path::{Path, PathBuf};

use serde::Deserialize;
use thiserror::Error;

pub mod db;
pub mod http;

#[derive(Debug, Error)]
pub enum Error {
    #[error("io: {0}")]
    Io(#[from] std::io::Error),
    #[error("toml: {0}")]
    Toml(#[from] toml::de::Error),
    #[error("http: {0}")]
    Http(String),
}

#[derive(Debug, Clone, Deserialize, Default)]
pub struct ArchiveFile {
    #[serde(default)]
    pub archive: ArchiveSection,
}

#[derive(Debug, Clone, Deserialize)]
pub struct ArchiveSection {
    #[serde(default = "default_bind")]
    pub bind: String,
    #[serde(default = "default_port")]
    pub port: u16,
    #[serde(default)]
    pub token: String,
    #[serde(default)]
    pub db: PathBuf,
    #[serde(default)]
    pub ticks_dir: PathBuf,
    #[serde(default = "default_page_limit")]
    pub page_limit: usize,
    #[serde(default = "default_memory_limit")]
    pub memory_limit: String,
    #[serde(default = "default_temp_directory")]
    pub temp_directory: PathBuf,
    #[serde(default = "default_max_temp")]
    pub max_temp_directory_size: String,
    #[serde(default)]
    pub control: ControlSection,
    #[serde(default)]
    pub http: HttpSection,
}

#[derive(Debug, Clone, Deserialize)]
pub struct HttpSection {
    #[serde(default = "default_bind")]
    pub bind: String,
    #[serde(default = "default_port")]
    pub port: u16,
    #[serde(default)]
    pub token: String,
}

impl Default for HttpSection {
    fn default() -> Self {
        Self {
            bind: default_bind(),
            port: default_port(),
            token: String::new(),
        }
    }
}

#[derive(Debug, Clone, Deserialize)]
pub struct ControlSection {
    #[serde(default = "default_pid_file")]
    pub pid_file: PathBuf,
    #[serde(default)]
    pub socket: PathBuf,
}

fn default_bind() -> String {
    "127.0.0.1".to_string()
}
fn default_port() -> u16 {
    18093
}
fn default_pid_file() -> PathBuf {
    PathBuf::from("run/archived.pid")
}
fn default_page_limit() -> usize {
    1000
}
fn default_memory_limit() -> String {
    "4GB".to_string()
}
fn default_temp_directory() -> PathBuf {
    PathBuf::from("run/archived-tmp")
}
fn default_max_temp() -> String {
    "20GB".to_string()
}

impl Default for ArchiveSection {
    fn default() -> Self {
        Self {
            bind: default_bind(),
            port: default_port(),
            token: String::new(),
            db: PathBuf::new(),
            ticks_dir: PathBuf::new(),
            page_limit: default_page_limit(),
            memory_limit: default_memory_limit(),
            temp_directory: default_temp_directory(),
            max_temp_directory_size: default_max_temp(),
            control: ControlSection::default(),
            http: HttpSection::default(),
        }
    }
}

impl Default for ControlSection {
    fn default() -> Self {
        Self {
            pid_file: default_pid_file(),
            socket: PathBuf::new(),
        }
    }
}

pub fn load(path: impl AsRef<Path>) -> Result<ArchiveFile, Error> {
    let text = std::fs::read_to_string(path)?;
    Ok(toml::from_str(&text)?)
}

impl ArchiveFile {
    pub fn base_url(&self) -> String {
        let bind = if self.archive.http.bind.is_empty() {
            &self.archive.bind
        } else {
            &self.archive.http.bind
        };
        let port = if self.archive.http.port == default_port() {
            self.archive.port
        } else {
            self.archive.http.port
        };
        let host = if bind.is_empty() || bind == "0.0.0.0" {
            "127.0.0.1"
        } else {
            bind
        };
        format!("http://{host}:{port}")
    }
}

pub struct Client {
    base: String,
    token: String,
}

impl Client {
    pub fn new(config: &ArchiveFile) -> Self {
        Self {
            base: config.base_url(),
            token: if config.archive.http.token.is_empty() {
                config.archive.token.clone()
            } else {
                config.archive.http.token.clone()
            },
        }
    }

    pub fn request(
        &self,
        method: &str,
        target: &str,
        body: Option<&str>,
    ) -> Result<(u16, String), Error> {
        let url = format!("{}{}", self.base, target);
        let request = match method {
            "GET" => ureq::get(&url),
            "POST" => ureq::post(&url),
            other => return Err(Error::Http(format!("unsupported method {other}"))),
        };
        let request = if self.token.is_empty() {
            request
        } else {
            request.set("Authorization", &format!("Bearer {}", self.token))
        };
        let result = match body {
            Some(body) => request
                .set("Content-Type", "application/json")
                .send_string(body),
            None => request.call(),
        };
        match result {
            Ok(response) => {
                let status = response.status();
                let text = response
                    .into_string()
                    .map_err(|error| Error::Http(error.to_string()))?;
                Ok((status, text))
            }
            Err(ureq::Error::Status(status, response)) => {
                let text = response.into_string().unwrap_or_default();
                Ok((status, text))
            }
            Err(error) => Err(Error::Http(error.to_string())),
        }
    }

    pub fn print(&self, method: &str, target: &str, body: Option<&str>) -> Result<(), Error> {
        let (status, text) = self.request(method, target, body)?;
        println!("{text}");
        if (200..300).contains(&status) {
            Ok(())
        } else {
            Err(Error::Http(format!("archive HTTP {status}")))
        }
    }

    pub fn health(&self) -> bool {
        self.request("GET", "/healthz", None)
            .map(|(status, _)| status == 200)
            .unwrap_or(false)
    }
}

pub const PERIODS: &[(&str, i64, bool)] = &[
    ("1m", 60_000_000_000, true),
    ("5m", 300_000_000_000, true),
    ("10m", 600_000_000_000, false),
    ("15m", 900_000_000_000, true),
    ("30m", 1_800_000_000_000, true),
    ("1h", 3_600_000_000_000, true),
    ("2h", 7_200_000_000_000, true),
    ("4h", 14_400_000_000_000, true),
    ("1d", 86_400_000_000_000, true),
    ("3d", 259_200_000_000_000, true),
    ("1w", 604_800_000_000_000, true),
    ("2w", 1_209_600_000_000_000, true),
    ("1M", 2_592_000_000_000_000, false),
    ("3M", 7_776_000_000_000_000, false),
    ("12M", 31_104_000_000_000_000, false),
];

pub fn period_duration(period: &str) -> i64 {
    PERIODS
        .iter()
        .find(|(id, _, _)| *id == period)
        .map_or(0, |(_, duration, _)| *duration)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn period_lookup_matches_cpp_catalog() {
        assert_eq!(period_duration("1m"), 60_000_000_000);
        assert_eq!(period_duration("12M"), 31_104_000_000_000_000);
        assert_eq!(period_duration("unknown"), 0);
    }

    #[test]
    fn default_endpoint_uses_localhost() {
        let file = ArchiveFile::default();
        assert_eq!(file.base_url(), "http://127.0.0.1:18093");
    }
}
