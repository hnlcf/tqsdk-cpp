use std::collections::{BTreeMap, BTreeSet};
use std::fs;
use std::io::Read;
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex, RwLock};
use std::time::Duration;

use serde::{Deserialize, Serialize};
use serde_json::Value;

const SYMBOLS_URL: &str = "https://openmd.shinnytech.com/t/md/symbols/symbol.json";
const CONTINUOUS_URL: &str = "https://files.shinnytech.com/continuous_table.json";
const HOLIDAYS_URL: &str = "https://files.shinnytech.com/shinny_chinese_holiday.json";

#[derive(Debug, Clone)]
pub struct SourceConfig {
    pub enabled: bool,
    pub file: PathBuf,
    pub url: String,
    pub refresh_interval: Duration,
    pub initial_delay: Duration,
}

impl SourceConfig {
    pub fn symbols() -> Self {
        Self {
            enabled: true,
            file: PathBuf::from("symbol.json"),
            url: SYMBOLS_URL.to_string(),
            refresh_interval: Duration::from_secs(6 * 3600),
            initial_delay: Duration::ZERO,
        }
    }

    pub fn continuous() -> Self {
        Self {
            enabled: true,
            file: PathBuf::from("continuous_table.json"),
            url: CONTINUOUS_URL.to_string(),
            refresh_interval: Duration::from_secs(24 * 3600),
            initial_delay: Duration::ZERO,
        }
    }

    pub fn holidays() -> Self {
        Self {
            enabled: true,
            file: PathBuf::from("shinny_chinese_holiday.json"),
            url: HOLIDAYS_URL.to_string(),
            refresh_interval: Duration::from_secs(12 * 3600),
            initial_delay: Duration::ZERO,
        }
    }
}

#[derive(Debug, Clone)]
pub struct CatalogConfig {
    pub symbols: SourceConfig,
    pub continuous: SourceConfig,
    pub holidays: SourceConfig,
}

impl Default for CatalogConfig {
    fn default() -> Self {
        Self {
            symbols: SourceConfig::symbols(),
            continuous: SourceConfig::continuous(),
            holidays: SourceConfig::holidays(),
        }
    }
}

#[derive(Debug, Clone, Deserialize, Serialize, Default)]
pub struct Instrument {
    #[serde(default)]
    pub instrument_id: String,
    #[serde(default, rename = "class")]
    pub class_name: String,
    #[serde(default)]
    pub exchange_id: String,
    #[serde(default)]
    pub ins_id: String,
    #[serde(default)]
    pub name: String,
    #[serde(default)]
    pub product_id: String,
    #[serde(default)]
    pub product_short_name: String,
    #[serde(default)]
    pub underlying_product: String,
    #[serde(default)]
    pub underlying_symbol: String,
    #[serde(default)]
    pub option_class: String,
    #[serde(default, deserialize_with = "de_opt_f64")]
    pub strike_price: Option<f64>,
    #[serde(default, deserialize_with = "de_opt_f64")]
    pub last_price: Option<f64>,
    #[serde(default, deserialize_with = "de_opt_f64")]
    pub pre_volume: Option<f64>,
    #[serde(default, deserialize_with = "de_opt_f64")]
    pub open_interest: Option<f64>,
    #[serde(default, deserialize_with = "de_opt_f64")]
    pub volume_multiple: Option<f64>,
    #[serde(default, deserialize_with = "de_opt_f64")]
    pub price_tick: Option<f64>,
    #[serde(default, deserialize_with = "de_opt_f64")]
    pub margin: Option<f64>,
    #[serde(default, deserialize_with = "de_opt_f64")]
    pub commission: Option<f64>,
    #[serde(default, deserialize_with = "de_opt_f64")]
    pub margin_rate: Option<f64>,
    #[serde(default, deserialize_with = "de_opt_f64")]
    pub commission_rate: Option<f64>,
    #[serde(default)]
    pub price_decs: i32,
    #[serde(default)]
    pub delivery_year: i32,
    #[serde(default)]
    pub delivery_month: i32,
    #[serde(default, deserialize_with = "de_opt_f64")]
    pub expire_datetime: Option<f64>,
    #[serde(default)]
    pub expired: bool,
    #[serde(flatten)]
    pub extra: BTreeMap<String, Value>,
}

#[derive(Debug, Clone, Deserialize, Serialize)]
pub struct Roll {
    pub date: String,
    pub contract: String,
}

#[derive(Debug, Default)]
struct Data {
    instruments: BTreeMap<String, Instrument>,
    continuous: BTreeMap<String, Vec<Roll>>,
    holidays: BTreeSet<String>,
    symbol_source: String,
    continuous_source: String,
    holiday_source: String,
    last_error: String,
}

fn de_opt_f64<'de, D>(deserializer: D) -> Result<Option<f64>, D::Error>
where
    D: serde::Deserializer<'de>,
{
    let value = Value::deserialize(deserializer)?;
    Ok(match value {
        Value::Number(number) => number.as_f64(),
        Value::String(text) => text.parse::<f64>().ok(),
        _ => None,
    })
}

#[derive(Debug, thiserror::Error)]
pub enum CatalogError {
    #[error("io: {0}")]
    Io(#[from] std::io::Error),
    #[error("json: {0}")]
    Json(#[from] serde_json::Error),
    #[error("http: {0}")]
    Http(String),
    #[error("catalog: {0}")]
    Invalid(String),
}

pub struct Catalog {
    config: CatalogConfig,
    data: RwLock<Data>,
    refresh_lock: Mutex<()>,
    agent: ureq::Agent,
}

impl Catalog {
    pub fn new(config: CatalogConfig) -> Arc<Self> {
        Arc::new(Self {
            config,
            data: RwLock::new(Data::default()),
            refresh_lock: Mutex::new(()),
            agent: agent(),
        })
    }

    pub fn config(&self) -> &CatalogConfig {
        &self.config
    }

    pub fn load_local(&self) -> Result<(), CatalogError> {
        tracing::debug!(
            symbols = %self.config.symbols.file.display(),
            continuous = %self.config.continuous.file.display(),
            holidays = %self.config.holidays.file.display(),
            "loading catalog from local cache"
        );
        let mut data = self.data.write().expect("catalog lock");
        if self.config.symbols.enabled {
            match load_instruments(&self.config.symbols.file) {
                Ok((items, source)) => {
                    data.instruments = items;
                    data.symbol_source = source;
                }
                Err(error) => data.last_error = error.to_string(),
            }
        }
        if self.config.continuous.enabled
            && let Ok((items, source)) = load_continuous(&self.config.continuous.file)
        {
            data.continuous = items;
            data.continuous_source = source;
        }
        if self.config.holidays.enabled
            && let Ok((items, source)) = load_holidays(&self.config.holidays.file)
        {
            data.holidays = items;
            data.holiday_source = source;
        }
        tracing::info!(
            instruments = data.instruments.len(),
            continuous_products = data.continuous.len(),
            holidays = data.holidays.len(),
            last_error = %data.last_error,
            "catalog local cache loaded"
        );
        Ok(())
    }

    /// Download all enabled sources, validate every payload, write files
    /// atomically and only then swap the in-memory snapshot in one lock.
    pub fn refresh_blocking(&self) -> Result<(), CatalogError> {
        let _guard = self
            .refresh_lock
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner());
        tracing::debug!("catalog refresh started");
        let symbols = if self.config.symbols.enabled {
            Some(fetch_json(&self.agent, &self.config.symbols.url)?)
        } else {
            None
        };
        let continuous = if self.config.continuous.enabled {
            Some(fetch_json(&self.agent, &self.config.continuous.url)?)
        } else {
            None
        };
        let holidays = if self.config.holidays.enabled {
            Some(fetch_json(&self.agent, &self.config.holidays.url)?)
        } else {
            None
        };

        let instruments = symbols.as_ref().map(parse_instruments).transpose()?;
        let continuous_table = continuous.as_ref().map(parse_continuous).transpose()?;
        let holiday_dates = holidays.as_ref().map(parse_holidays).transpose()?;

        if let (Some(value), Some(_)) = (&symbols, &instruments) {
            write_atomic(&self.config.symbols.file, value.to_string().as_bytes())?;
        }
        if let (Some(value), Some(_)) = (&continuous, &continuous_table) {
            write_atomic(&self.config.continuous.file, value.to_string().as_bytes())?;
        }
        if let (Some(value), Some(_)) = (&holidays, &holiday_dates) {
            write_atomic(&self.config.holidays.file, value.to_string().as_bytes())?;
        }

        let mut data = self.data.write().expect("catalog lock");
        if let Some(instruments) = instruments {
            tracing::info!(
                url = %self.config.symbols.url,
                instruments = instruments.len(),
                "catalog symbols downloaded"
            );
            data.instruments = instruments;
            data.symbol_source = self.config.symbols.url.clone();
        }
        if let Some(table) = continuous_table {
            tracing::info!(
                url = %self.config.continuous.url,
                products = table.len(),
                "catalog continuous table downloaded"
            );
            data.continuous = table;
            data.continuous_source = self.config.continuous.url.clone();
        }
        if let Some(dates) = holiday_dates {
            tracing::info!(
                url = %self.config.holidays.url,
                dates = dates.len(),
                "catalog holiday calendar downloaded"
            );
            data.holidays = dates;
            data.holiday_source = self.config.holidays.url.clone();
        }
        data.last_error.clear();
        tracing::debug!("catalog refresh finished");
        Ok(())
    }

    fn refresh_symbols(&self) -> Result<(), CatalogError> {
        if !self.config.symbols.enabled {
            return Ok(());
        }
        let _guard = self
            .refresh_lock
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner());
        tracing::debug!(url = %self.config.symbols.url, "catalog symbols refresh started");
        let value = fetch_json(&self.agent, &self.config.symbols.url)?;
        let instruments = parse_instruments(&value)?;
        write_atomic(&self.config.symbols.file, value.to_string().as_bytes())?;
        let mut data = self.data.write().expect("catalog lock");
        data.instruments = instruments;
        data.symbol_source = self.config.symbols.url.clone();
        data.last_error.clear();
        tracing::info!(
            instruments = data.instruments.len(),
            "catalog symbols refreshed"
        );
        Ok(())
    }

    fn refresh_continuous(&self) -> Result<(), CatalogError> {
        if !self.config.continuous.enabled {
            return Ok(());
        }
        let _guard = self
            .refresh_lock
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner());
        tracing::debug!(url = %self.config.continuous.url, "catalog continuous refresh started");
        let value = fetch_json(&self.agent, &self.config.continuous.url)?;
        let table = parse_continuous(&value)?;
        write_atomic(&self.config.continuous.file, value.to_string().as_bytes())?;
        let mut data = self.data.write().expect("catalog lock");
        data.continuous = table;
        data.continuous_source = self.config.continuous.url.clone();
        data.last_error.clear();
        tracing::info!(
            products = data.continuous.len(),
            "catalog continuous refreshed"
        );
        Ok(())
    }

    fn refresh_holidays(&self) -> Result<(), CatalogError> {
        if !self.config.holidays.enabled {
            return Ok(());
        }
        let _guard = self
            .refresh_lock
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner());
        tracing::debug!(url = %self.config.holidays.url, "catalog holiday refresh started");
        let value = fetch_json(&self.agent, &self.config.holidays.url)?;
        let dates = parse_holidays(&value)?;
        write_atomic(&self.config.holidays.file, value.to_string().as_bytes())?;
        let mut data = self.data.write().expect("catalog lock");
        data.holidays = dates;
        data.holiday_source = self.config.holidays.url.clone();
        data.last_error.clear();
        tracing::info!(dates = data.holidays.len(), "catalog holidays refreshed");
        Ok(())
    }

    pub fn start_background_refresh(self: &Arc<Self>) {
        tracing::info!("starting catalog background refresh");
        if let Err(error) = self.load_local() {
            tracing::warn!(%error, "catalog local load failed");
        }
        if self.config.symbols.enabled {
            spawn_source_refresh(self.clone(), SourceKind::Symbols);
        }
        if self.config.continuous.enabled {
            spawn_source_refresh(self.clone(), SourceKind::Continuous);
        }
        if self.config.holidays.enabled {
            spawn_source_refresh(self.clone(), SourceKind::Holidays);
        }
    }

    pub fn status_json(&self) -> Value {
        let data = self.data.read().expect("catalog lock");
        serde_json::json!({
            "loaded": !data.instruments.is_empty(),
            "instruments": data.instruments.len(),
            "continuous_products": data.continuous.len(),
            "holidays": data.holidays.len(),
            "symbols_source": data.symbol_source,
            "continuous_source": data.continuous_source,
            "holiday_source": data.holiday_source,
            "last_error": data.last_error,
        })
    }

    pub fn instruments(&self) -> Vec<Instrument> {
        self.data
            .read()
            .expect("catalog lock")
            .instruments
            .values()
            .cloned()
            .collect()
    }

    pub fn instrument(&self, id: &str) -> Option<Instrument> {
        self.data
            .read()
            .expect("catalog lock")
            .instruments
            .get(id)
            .cloned()
    }

    pub fn option_products(&self) -> Vec<Value> {
        let data = self.data.read().expect("catalog lock");
        let now = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .map(|duration| duration.as_secs_f64())
            .unwrap_or(0.0);
        let mut grouped: BTreeMap<String, Vec<&Instrument>> = BTreeMap::new();
        for instrument in data.instruments.values() {
            if !matches!(instrument.class_name.as_str(), "FUTURE_OPTION" | "OPTION")
                || instrument.expired
            {
                continue;
            }
            let underlying = if instrument.underlying_symbol.is_empty() {
                instrument.instrument_id.clone()
            } else {
                instrument.underlying_symbol.clone()
            };
            grouped.entry(underlying).or_default().push(instrument);
        }
        let mut products = Vec::with_capacity(grouped.len());
        for (underlying, items) in grouped {
            let mut expiries: Vec<f64> = items
                .iter()
                .filter_map(|item| item.expire_datetime)
                .filter(|value| value.is_finite() && *value > 0.0)
                .collect();
            expiries.sort_by(|a, b| a.total_cmp(b));
            expiries.dedup_by(|a, b| (*a - *b).abs() < 1e-3);
            let nearest = expiries
                .iter()
                .copied()
                .find(|expire| *expire > now)
                .or_else(|| expiries.first().copied());
            let selected: Vec<&Instrument> = items
                .iter()
                .copied()
                .filter(|item| match (nearest, item.expire_datetime) {
                    (Some(expire), Some(item_expire)) => (expire - item_expire).abs() < 1.0,
                    (None, _) => true,
                    _ => false,
                })
                .collect();
            if selected.is_empty() {
                continue;
            }
            let calls = selected
                .iter()
                .filter(|item| item.option_class.eq_ignore_ascii_case("CALL"))
                .count();
            let puts = selected
                .iter()
                .filter(|item| item.option_class.eq_ignore_ascii_case("PUT"))
                .count();
            let sample = selected[0];
            let product_id = sample.product_id.trim_end_matches("_o").to_string();
            let product = if product_id.is_empty() {
                sample.product_id.clone()
            } else {
                product_id
            };
            products.push(serde_json::json!({
                "exchange": sample.exchange_id,
                "exchange_id": sample.exchange_id,
                "product": product,
                "product_name": sample.product_short_name,
                "underlying_symbol": underlying,
                "expire_datetime": nearest,
                "calls": calls,
                "puts": puts,
                "expiries": expiries,
            }));
        }
        products
    }

    pub fn option_chain(&self, underlying: &str) -> Vec<Instrument> {
        self.data
            .read()
            .expect("catalog lock")
            .instruments
            .values()
            .filter(|item| item.underlying_symbol == underlying)
            .cloned()
            .collect()
    }

    pub fn continuous_table(&self) -> BTreeMap<String, Vec<Roll>> {
        self.data.read().expect("catalog lock").continuous.clone()
    }

    pub fn holidays(&self) -> BTreeSet<String> {
        self.data.read().expect("catalog lock").holidays.clone()
    }

    pub fn is_holiday(&self, date: &str) -> bool {
        self.data
            .read()
            .expect("catalog lock")
            .holidays
            .contains(date)
    }
}

#[derive(Clone, Copy)]
enum SourceKind {
    Symbols,
    Continuous,
    Holidays,
}

fn spawn_source_refresh(catalog: Arc<Catalog>, kind: SourceKind) {
    let (source, interval, initial_delay) = match kind {
        SourceKind::Symbols => (
            catalog.config.symbols.clone(),
            catalog.config.symbols.refresh_interval,
            catalog.config.symbols.initial_delay,
        ),
        SourceKind::Continuous => (
            catalog.config.continuous.clone(),
            catalog.config.continuous.refresh_interval,
            catalog.config.continuous.initial_delay,
        ),
        SourceKind::Holidays => (
            catalog.config.holidays.clone(),
            catalog.config.holidays.refresh_interval,
            catalog.config.holidays.initial_delay,
        ),
    };
    tokio::spawn(async move {
        tokio::time::sleep(initial_delay).await;
        loop {
            let catalog_for_task = catalog.clone();
            let result = tokio::task::spawn_blocking(move || match kind {
                SourceKind::Symbols => catalog_for_task.refresh_symbols(),
                SourceKind::Continuous => catalog_for_task.refresh_continuous(),
                SourceKind::Holidays => catalog_for_task.refresh_holidays(),
            })
            .await;
            let success = match result {
                Ok(Ok(())) => true,
                Ok(Err(error)) => {
                    tracing::warn!(
                        source = %source.url,
                        %error,
                        "catalog source refresh failed"
                    );
                    false
                }
                Err(error) => {
                    tracing::warn!(
                        source = %source.url,
                        %error,
                        "catalog source refresh task failed"
                    );
                    false
                }
            };
            let delay = if success {
                interval
            } else {
                interval.min(Duration::from_secs(300))
            };
            tokio::time::sleep(delay.max(Duration::from_secs(60))).await;
        }
    });
}

fn agent() -> ureq::Agent {
    ureq::AgentBuilder::new()
        .timeout_connect(Duration::from_secs(10))
        .timeout_read(Duration::from_secs(900))
        .timeout_write(Duration::from_secs(10))
        .build()
}

fn fetch_json(agent: &ureq::Agent, url: &str) -> Result<Value, CatalogError> {
    const ATTEMPTS: usize = 4;
    let mut last_error = None;
    for attempt in 0..ATTEMPTS {
        if attempt > 0 {
            let delay_secs = [2u64, 5, 10][attempt - 1];
            tracing::warn!(
                url,
                attempt,
                retry_in_secs = delay_secs,
                "catalog download failed; retrying"
            );
            std::thread::sleep(Duration::from_secs(delay_secs));
        }
        // The server occasionally returns a truncated gzip stream. On the
        // final attempt ask for identity encoding so ureq does not decompress.
        match fetch_json_once(agent, url, attempt + 1 == ATTEMPTS) {
            Ok(value) => return Ok(value),
            Err(error) => last_error = Some(error),
        }
    }
    Err(last_error.unwrap_or_else(|| CatalogError::Http(format!("GET {url}: no attempts"))))
}

fn fetch_json_once(
    agent: &ureq::Agent,
    url: &str,
    identity_encoding: bool,
) -> Result<Value, CatalogError> {
    let mut request = agent.get(url);
    if identity_encoding {
        request = request.set("accept-encoding", "identity");
    }
    let response = request
        .call()
        .map_err(|error| CatalogError::Http(format!("GET {url}: {error}")))?;
    let mut text = String::new();
    response
        .into_reader()
        .take(64 * 1024 * 1024)
        .read_to_string(&mut text)
        .map_err(|error| CatalogError::Http(format!("read {url}: {error}")))?;
    serde_json::from_str(&text).map_err(CatalogError::Json)
}

fn load_instruments(path: &Path) -> Result<(BTreeMap<String, Instrument>, String), CatalogError> {
    let text = fs::read_to_string(path)?;
    let value: Value = serde_json::from_str(&text)?;
    Ok((parse_instruments(&value)?, path.display().to_string()))
}

fn parse_instruments(value: &Value) -> Result<BTreeMap<String, Instrument>, CatalogError> {
    let object = value
        .as_object()
        .ok_or_else(|| CatalogError::Invalid("symbol.json must be an object".to_string()))?;
    let mut instruments = BTreeMap::new();
    for (id, item) in object {
        let mut instrument: Instrument = serde_json::from_value(item.clone())?;
        instrument.instrument_id = id.clone();
        instruments.insert(id.clone(), instrument);
    }
    Ok(instruments)
}

fn load_continuous(path: &Path) -> Result<(BTreeMap<String, Vec<Roll>>, String), CatalogError> {
    let text = fs::read_to_string(path)?;
    let value: Value = serde_json::from_str(&text)?;
    Ok((parse_continuous(&value)?, path.display().to_string()))
}

fn parse_continuous(value: &Value) -> Result<BTreeMap<String, Vec<Roll>>, CatalogError> {
    let object = value
        .as_object()
        .ok_or_else(|| CatalogError::Invalid("continuous table must be an object".to_string()))?;
    let mut out = BTreeMap::new();
    for (product, rows) in object {
        let Some(rows) = rows.as_array() else {
            continue;
        };
        let mut rolls = Vec::new();
        for row in rows {
            let Some(row) = row.as_array() else {
                continue;
            };
            if row.len() < 2 {
                continue;
            }
            if let (Some(date), Some(contract)) = (row[0].as_str(), row[1].as_str()) {
                rolls.push(Roll {
                    date: date.to_string(),
                    contract: contract.to_string(),
                });
            }
        }
        if !rolls.is_empty() {
            out.insert(product.clone(), rolls);
        }
    }
    if out.is_empty() {
        return Err(CatalogError::Invalid(
            "continuous table contains no products".to_string(),
        ));
    }
    Ok(out)
}

fn load_holidays(path: &Path) -> Result<(BTreeSet<String>, String), CatalogError> {
    let text = fs::read_to_string(path)?;
    let value: Value = serde_json::from_str(&text)?;
    Ok((parse_holidays(&value)?, path.display().to_string()))
}

fn parse_holidays(value: &Value) -> Result<BTreeSet<String>, CatalogError> {
    let array = value
        .as_array()
        .ok_or_else(|| CatalogError::Invalid("holiday JSON must be an array".to_string()))?;
    let dates: BTreeSet<String> = array
        .iter()
        .filter_map(Value::as_str)
        .filter(|date| valid_date(date))
        .map(str::to_string)
        .collect();
    if dates.is_empty() {
        return Err(CatalogError::Invalid(
            "holiday JSON contains no valid dates".to_string(),
        ));
    }
    Ok(dates)
}

fn valid_date(value: &str) -> bool {
    value.len() == 10
        && value.as_bytes()[4] == b'-'
        && value.as_bytes()[7] == b'-'
        && value
            .bytes()
            .enumerate()
            .all(|(index, byte)| matches!(index, 4 | 7) || byte.is_ascii_digit())
}

fn write_atomic(path: &Path, bytes: &[u8]) -> Result<(), CatalogError> {
    use std::io::Write;
    if let Some(parent) = path.parent()
        && !parent.as_os_str().is_empty()
    {
        fs::create_dir_all(parent)?;
    }
    static SEQ: std::sync::atomic::AtomicU64 = std::sync::atomic::AtomicU64::new(0);
    let stamp = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|duration| duration.as_nanos())
        .unwrap_or(0);
    let sequence = SEQ.fetch_add(1, std::sync::atomic::Ordering::Relaxed);
    let tmp = path.with_extension(format!("tmp.{}.{}.{}", std::process::id(), stamp, sequence));
    tracing::debug!(path = %path.display(), bytes = bytes.len(), "writing catalog cache");
    let write_result = (|| -> std::io::Result<()> {
        let mut options = fs::OpenOptions::new();
        options.write(true).create_new(true);
        let mut file = options.open(&tmp)?;
        file.write_all(bytes)?;
        file.sync_all()?;
        Ok(())
    })();
    if let Err(error) = write_result {
        let _ = fs::remove_file(&tmp);
        return Err(CatalogError::Io(error));
    }
    fs::rename(&tmp, path).map_err(|error| {
        let _ = fs::remove_file(&tmp);
        CatalogError::Io(error)
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_instruments_continuous_and_holidays() {
        let instruments = parse_instruments(&serde_json::json!({
            "SHFE.rb2701": {"class": "FUTURE", "exchange_id": "SHFE", "name": "rb2701"},
            "DCE.m2701-C-3000": {"class": "FUTURE_OPTION", "underlying_symbol": "DCE.m2701", "option_class": "CALL"}
        }))
        .expect("instruments");
        assert_eq!(instruments["SHFE.rb2701"].exchange_id, "SHFE");
        let continuous = parse_continuous(&serde_json::json!({
            "SHFE.rb": [["20260101", "SHFE.rb2601"], ["20260201", "SHFE.rb2605"]]
        }))
        .expect("continuous");
        assert_eq!(continuous["SHFE.rb"].len(), 2);
        let holidays = parse_holidays(&serde_json::json!(["2026-01-01", "bad"])).expect("holidays");
        assert!(holidays.contains("2026-01-01"));
    }
}
