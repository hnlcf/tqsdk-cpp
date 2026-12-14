use std::collections::BTreeMap;
use std::net::IpAddr;
use std::sync::{Arc, RwLock};
use std::time::Duration;

use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use thiserror::Error;
use tokio::sync::{Mutex, mpsc};
use tokio::task::JoinHandle;
use tqsdk_agent::config::valid_id;
use tqsdk_agent::runtime::validate_gateway_id;
use tqsdk_agent::{AgentClient, AgentGatewayStatus, GatewayRole, ManagedGatewaySpec};
use tqsdk_ipc::{FrameEncoding, SubscribeBody, TlsOptions, Transport};

use crate::config::{LoadedConfig, parse_external_endpoint};
use crate::registry::{
    AccountRecord, ClientTlsConfig, GatewayOwnership, GatewayRecord, HostRecord, Registry,
};
use crate::runtime::{DesiredSubscriptions, MdRuntimeState, run_md_ipc, run_td_ipc};
use tqsdk_serve::{
    AccountSubscription, ActorHandle, MarketInbound, ReadRequest, ServeSettings, StatusUpdate,
};

#[derive(Debug, Error)]
pub enum ManagerError {
    #[error("{0}")]
    BadRequest(String),
    #[error("{0}")]
    NotFound(String),
    #[error("{0}")]
    Conflict(String),
    #[error("{0}")]
    Upstream(String),
    #[error("{0}")]
    Internal(String),
}

impl ManagerError {
    pub fn status_code(&self) -> u16 {
        match self {
            Self::BadRequest(_) => 400,
            Self::NotFound(_) => 404,
            Self::Conflict(_) => 409,
            Self::Upstream(_) => 502,
            Self::Internal(_) => 500,
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct HostUpsertRequest {
    pub id: String,
    #[serde(default)]
    pub socket: String,
    #[serde(default)]
    pub url: String,
    #[serde(default)]
    pub token: String,
    #[serde(default)]
    pub agent_tls: Option<ClientTlsConfig>,
    #[serde(default)]
    pub gateway_tls: Option<ClientTlsConfig>,
}

impl HostUpsertRequest {
    fn into_record(self) -> HostRecord {
        HostRecord {
            id: self.id,
            socket: self.socket,
            url: self.url,
            token: self.token,
            agent_tls: self.agent_tls,
            gateway_tls: self.gateway_tls,
        }
    }
}

#[derive(Debug, Clone, Deserialize)]
#[serde(tag = "mode", rename_all = "lowercase")]
pub enum GatewayUpsertRequest {
    Managed {
        host: String,
        spec: Box<ManagedGatewaySpec>,
    },
    External {
        id: String,
        #[serde(default)]
        host: String,
        role: GatewayRole,
        endpoint: String,
        #[serde(default)]
        data_tls: Option<ClientTlsConfig>,
        #[serde(default)]
        gateway_kind: Option<String>,
    },
}

impl GatewayUpsertRequest {
    pub fn id(&self) -> &str {
        match self {
            Self::Managed { spec, .. } => &spec.id,
            Self::External { id, .. } => id,
        }
    }

    pub fn set_id_if_empty(&mut self, id: &str) {
        match self {
            Self::Managed { spec, .. } => {
                if spec.id.is_empty() {
                    spec.id = id.to_string();
                }
            }
            Self::External { id: existing, .. } => {
                if existing.is_empty() {
                    *existing = id.to_string();
                }
            }
        }
    }
}

#[derive(Debug, Clone, Deserialize)]
pub struct AccountCreateRequest {
    pub id: String,
    #[serde(default)]
    pub td_gateway: String,
    #[serde(default)]
    pub md_gateway: String,
    #[serde(default)]
    pub label: String,
    #[serde(default)]
    pub gateway: Option<GatewayUpsertRequest>,
}

#[derive(Debug, Clone, Deserialize)]
pub struct SharedMdRequest {
    #[serde(default)]
    pub gateway: String,
}

enum DispatchCommand {
    SetTarget(Option<mpsc::UnboundedSender<MarketInbound>>),
}

struct AccountRuntimeHandle {
    actor: ActorHandle,
    td_task: Option<JoinHandle<()>>,
    td_gateway: String,
    md_gateway: String,
    label: String,
}

struct MdRuntimeHandle {
    task: JoinHandle<()>,
    gateway_id: String,
}

struct ManagerInner {
    router: ActorHandle,
    registry: Mutex<Registry>,
    registry_path: std::path::PathBuf,
    ops_lock: Mutex<()>,
    accounts: Mutex<BTreeMap<String, AccountRuntimeHandle>>,
    md_task: Mutex<Option<MdRuntimeHandle>>,
    md_state: MdRuntimeState,
    market_tx: mpsc::UnboundedSender<MarketInbound>,
    dispatch_tx: mpsc::UnboundedSender<DispatchCommand>,
    base_serve: ServeSettings,
    controller_id: String,
    primary_account: RwLock<String>,
    admin_token: Option<String>,
    archive_url: String,
    archive_token: Option<String>,
    archive_tls: Option<TlsOptions>,
    gateway_errors: RwLock<BTreeMap<String, String>>,
    account_errors: RwLock<BTreeMap<String, String>>,
}

#[derive(Clone)]
pub struct NodeManager {
    inner: Arc<ManagerInner>,
}

impl NodeManager {
    pub async fn start(loaded: LoadedConfig) -> Result<Self, ManagerError> {
        let registry_path = loaded.manager.registry_file.clone();
        let mut registry = Registry::load(&registry_path)
            .map_err(ManagerError::Internal)?
            .unwrap_or_default();
        for host in &loaded.hosts {
            registry.hosts.insert(host.id.clone(), host.clone());
        }
        for gateway in &loaded.gateways {
            registry
                .gateways
                .insert(gateway.id.clone(), gateway.clone());
        }
        for account in &loaded.accounts {
            if account.td_gateway.is_empty() {
                return Err(ManagerError::BadRequest(format!(
                    "legacy account '{}' cannot be used in manager mode; configure td_gateway",
                    account.id
                )));
            }
            registry.accounts.insert(
                account.id.clone(),
                AccountRecord {
                    id: account.id.clone(),
                    td_gateway: account.td_gateway.clone(),
                    md_gateway: account.md_gateway.clone(),
                    label: account.label.clone(),
                },
            );
        }
        if !loaded.manager.shared_md_gateway.is_empty() {
            registry.shared_md_gateway = loaded.manager.shared_md_gateway.clone();
        }
        normalize_registry(&mut registry);
        validate_registry(&registry)?;
        registry
            .save(&registry_path)
            .map_err(ManagerError::Internal)?;

        let controller_id = if loaded.manager.controller_id.is_empty() {
            loaded.serve.node_name.clone()
        } else {
            loaded.manager.controller_id.clone()
        };
        let primary_account = if registry.accounts.contains_key(&loaded.primary_account) {
            loaded.primary_account.clone()
        } else if loaded.primary_account.is_empty() && loaded.accounts.is_empty() {
            registry
                .accounts
                .keys()
                .next()
                .cloned()
                .unwrap_or_else(|| "default".to_string())
        } else {
            registry
                .accounts
                .keys()
                .next()
                .cloned()
                .unwrap_or_else(|| loaded.primary_account.clone())
        };

        let (market_tx, market_rx) = mpsc::unbounded_channel();
        let (dispatch_tx, dispatch_rx) = mpsc::unbounded_channel();
        tokio::spawn(run_market_dispatcher(market_rx, dispatch_rx));

        let mut router_settings = loaded.serve.clone();
        router_settings.primary_account = primary_account.clone();
        router_settings.default_account = primary_account.clone();
        router_settings.symbols = Vec::new();
        router_settings.account_ids.clear();
        let (router_ipc, router_rx) = tqsdk_ipc::channel();
        drop(router_rx);
        let router = ActorHandle::spawn_split(router_settings, router_ipc, market_tx.clone());

        let admin_token = if loaded.admin.enabled {
            Some(loaded.admin.token.clone())
        } else {
            None
        };
        let base_serve = loaded.serve.clone();
        let inner = ManagerInner {
            router,
            registry: Mutex::new(registry),
            registry_path,
            ops_lock: Mutex::new(()),
            accounts: Mutex::new(BTreeMap::new()),
            md_task: Mutex::new(None),
            md_state: MdRuntimeState::default(),
            market_tx,
            dispatch_tx,
            base_serve: base_serve.clone(),
            controller_id,
            primary_account: RwLock::new(primary_account),
            admin_token,
            archive_url: base_serve.archive_url.clone(),
            archive_token: base_serve.archive_token.clone(),
            archive_tls: base_serve.archive_tls.clone(),
            gateway_errors: RwLock::new(BTreeMap::new()),
            account_errors: RwLock::new(BTreeMap::new()),
        };
        let manager = Self {
            inner: Arc::new(inner),
        };

        manager.refresh_managed_gateways().await;
        if let Err(error) = manager.start_shared_md().await {
            tracing::warn!(%error, "shared market-data runtime did not start");
        }

        let account_records: Vec<AccountRecord> = manager
            .inner
            .registry
            .lock()
            .await
            .accounts
            .values()
            .cloned()
            .collect();
        for record in account_records {
            if let Err(error) = manager.spawn_account_internal(record.clone()).await {
                tracing::error!(account = %record.id, %error, "account runtime failed to start");
                manager
                    .inner
                    .account_errors
                    .write()
                    .unwrap_or_else(|e| e.into_inner())
                    .insert(record.id, error.to_string());
            }
        }
        Ok(manager)
    }

    pub fn router(&self) -> ActorHandle {
        self.inner.router.clone()
    }

    pub fn admin_token(&self) -> Option<String> {
        self.inner.admin_token.clone()
    }

    pub fn archive_endpoint(&self) -> (String, Option<String>, Option<TlsOptions>) {
        (
            self.inner.archive_url.clone(),
            self.inner.archive_token.clone(),
            self.inner.archive_tls.clone(),
        )
    }

    fn primary_account(&self) -> String {
        self.inner
            .primary_account
            .read()
            .unwrap_or_else(|error| error.into_inner())
            .clone()
    }

    async fn host_client(&self, host_id: &str) -> Result<AgentClient, ManagerError> {
        let record = {
            let registry = self.inner.registry.lock().await;
            registry
                .hosts
                .get(host_id)
                .cloned()
                .ok_or_else(|| ManagerError::NotFound(format!("host '{host_id}' not found")))?
        };
        build_agent_client(&record)
    }

    async fn refresh_managed_gateways(&self) {
        let managed: Vec<GatewayRecord> = {
            let registry = self.inner.registry.lock().await;
            registry
                .gateways
                .values()
                .filter(|gateway| gateway.ownership == GatewayOwnership::Managed)
                .cloned()
                .collect()
        };
        for gateway in managed {
            let result = async {
                let client = self.host_client(&gateway.host).await?;
                client
                    .gateway(&gateway.id)
                    .await
                    .map_err(ManagerError::Upstream)
            }
            .await;
            match result {
                Ok(status) => {
                    self.inner
                        .gateway_errors
                        .write()
                        .unwrap_or_else(|error| error.into_inner())
                        .remove(&gateway.id);
                    if let Some(endpoint) = status.endpoint
                        && gateway.endpoint.as_ref() != Some(&endpoint)
                    {
                        let mut registry = self.inner.registry.lock().await;
                        if let Some(record) = registry.gateways.get_mut(&gateway.id) {
                            record.endpoint = Some(endpoint);
                        }
                        if let Err(error) = registry.save(&self.inner.registry_path) {
                            tracing::warn!(%error, "failed to persist refreshed gateway endpoint");
                        }
                    }
                }
                Err(error) => {
                    tracing::warn!(gateway = %gateway.id, %error, "managed gateway probe failed");
                    self.inner
                        .gateway_errors
                        .write()
                        .unwrap_or_else(|error| error.into_inner())
                        .insert(gateway.id.clone(), error.to_string());
                }
            }
        }
    }

    async fn start_shared_md(&self) -> Result<(), ManagerError> {
        let old = { self.inner.md_task.lock().await.take() };
        if let Some(old) = old {
            old.task.abort();
            let _ = old.task.await;
        }
        let (shared_id, config) = {
            let registry = self.inner.registry.lock().await;
            let shared_id = registry.shared_md_gateway.clone();
            if shared_id.is_empty() {
                (shared_id, None)
            } else {
                let gateway = registry.gateways.get(&shared_id).cloned().ok_or_else(|| {
                    ManagerError::NotFound(format!("shared MD gateway '{shared_id}' not found"))
                })?;
                if !gateway.role.includes_md() {
                    return Err(ManagerError::BadRequest(format!(
                        "gateway '{shared_id}' does not provide market data"
                    )));
                }
                let config =
                    build_gateway_ipc_config(&registry, &self.inner.controller_id, &gateway)?;
                (shared_id, Some(config))
            }
        };
        let Some(config) = config else {
            let _ = self
                .inner
                .dispatch_tx
                .send(DispatchCommand::SetTarget(None));
            self.inner
                .md_state
                .mark_disconnected("no shared market-data gateway configured");
            self.broadcast_actor_status(StatusUpdate::MdDisconnected {
                error: "no shared market-data gateway configured".to_string(),
            })
            .await;
            return Ok(());
        };
        let (gen_tx, gen_rx) = mpsc::unbounded_channel();
        let _ = self
            .inner
            .dispatch_tx
            .send(DispatchCommand::SetTarget(Some(gen_tx)));
        let accounts = self.inner.router.accounts_registry();
        let state = self.inner.md_state.clone();
        let task = tokio::spawn(async move {
            run_md_ipc(config, accounts, gen_rx, state).await;
        });
        *self.inner.md_task.lock().await = Some(MdRuntimeHandle {
            task,
            gateway_id: shared_id,
        });
        Ok(())
    }

    async fn ensure_shared_md_running(&self) -> Result<(), ManagerError> {
        let desired = { self.inner.registry.lock().await.shared_md_gateway.clone() };
        let current = {
            self.inner
                .md_task
                .lock()
                .await
                .as_ref()
                .map(|handle| handle.gateway_id.clone())
        };
        if desired.is_empty() {
            if current.is_some() {
                self.start_shared_md().await?;
            }
            return Ok(());
        }
        if current.as_deref() != Some(desired.as_str()) {
            self.start_shared_md().await?;
        }
        Ok(())
    }

    async fn broadcast_actor_status(&self, update: StatusUpdate) {
        let handles = self.inner.router.account_handles();
        for (_, actor) in handles {
            let _ = actor.status(update.clone()).await;
        }
    }

    async fn spawn_account_internal(&self, record: AccountRecord) -> Result<(), ManagerError> {
        let registry_snapshot = self.inner.registry.lock().await.clone();
        let mut runtime = self
            .spawn_account_runtime(&record, &registry_snapshot)
            .await?;
        self.inner
            .router
            .register_account(record.id.clone(), runtime.actor.clone());
        self.inner
            .account_errors
            .write()
            .unwrap_or_else(|error| error.into_inner())
            .remove(&record.id);
        runtime.td_gateway = record.td_gateway.clone();
        runtime.md_gateway = effective_md_gateway(&registry_snapshot, &record);
        runtime.label = record.label.clone();
        self.inner
            .accounts
            .lock()
            .await
            .insert(record.id.clone(), runtime);
        Ok(())
    }

    async fn spawn_account_runtime(
        &self,
        record: &AccountRecord,
        registry: &Registry,
    ) -> Result<AccountRuntimeHandle, ManagerError> {
        let gateway = registry.gateways.get(&record.td_gateway).ok_or_else(|| {
            ManagerError::NotFound(format!("TD gateway '{}' not found", record.td_gateway))
        })?;
        if !gateway.role.includes_td() {
            return Err(ManagerError::BadRequest(format!(
                "gateway '{}' does not provide trading",
                record.td_gateway
            )));
        }
        let ipc_config = build_gateway_ipc_config(registry, &self.inner.controller_id, gateway)?;
        let mut settings = self.inner.base_serve.clone();
        settings.primary_account = record.id.clone();
        settings.default_account = record.id.clone();
        settings.account_ids = if registry.accounts.is_empty() {
            vec![record.id.clone()]
        } else {
            registry.accounts.keys().cloned().collect()
        };
        let (td_ipc, td_rx) = tqsdk_ipc::channel();
        let actor = ActorHandle::spawn_split(settings, td_ipc, self.inner.market_tx.clone());
        let task_actor = actor.clone();
        let td_task = tokio::spawn(async move {
            run_td_ipc(ipc_config, task_actor, td_rx).await;
        });
        let md_snapshot = self.inner.md_state.snapshot();
        actor
            .status(StatusUpdate::MdState {
                ready: md_snapshot.ready,
                connected: md_snapshot.connected,
                seq: md_snapshot.seq,
                error: md_snapshot.error,
            })
            .await
            .ok();
        Ok(AccountRuntimeHandle {
            actor,
            td_task: Some(td_task),
            td_gateway: record.td_gateway.clone(),
            md_gateway: effective_md_gateway(registry, record),
            label: record.label.clone(),
        })
    }

    async fn cleanup_account_runtime(&self, id: &str, runtime: AccountRuntimeHandle) {
        self.inner.router.unregister_account(id);
        let _ = self.inner.market_tx.send(MarketInbound::RemoveAccount {
            account: id.to_string(),
        });
        let _ = runtime.actor.shutdown_account().await;
        if let Some(task) = runtime.td_task {
            task.abort();
            let _ = task.await;
        }
    }

    async fn restart_account_td(&self, account_id: &str) -> Result<(), ManagerError> {
        let (actor, td_gateway) = {
            let accounts = self.inner.accounts.lock().await;
            let runtime = accounts.get(account_id).ok_or_else(|| {
                ManagerError::NotFound(format!("account '{account_id}' runtime not active"))
            })?;
            (runtime.actor.clone(), runtime.td_gateway.clone())
        };
        let registry = self.inner.registry.lock().await.clone();
        let gateway = registry.gateways.get(&td_gateway).ok_or_else(|| {
            ManagerError::NotFound(format!("TD gateway '{td_gateway}' not found"))
        })?;
        let ipc_config = build_gateway_ipc_config(&registry, &self.inner.controller_id, gateway)?;
        let (new_ipc, new_rx) = tqsdk_ipc::channel();
        actor.replace_ipc(new_ipc);
        let old_task = {
            let mut accounts = self.inner.accounts.lock().await;
            accounts
                .get_mut(account_id)
                .and_then(|runtime| runtime.td_task.take())
        };
        if let Some(task) = old_task {
            task.abort();
            let _ = task.await;
        }
        let task_actor = actor.clone();
        let new_task = tokio::spawn(async move {
            run_td_ipc(ipc_config, task_actor, new_rx).await;
        });
        if let Some(runtime) = self.inner.accounts.lock().await.get_mut(account_id) {
            runtime.td_task = Some(new_task);
        } else {
            new_task.abort();
        }
        Ok(())
    }

    async fn reconcile_gateway_after_change(&self, gateway_id: &str) -> Result<(), ManagerError> {
        let (is_shared_md, account_ids) = {
            let registry = self.inner.registry.lock().await;
            (
                registry.shared_md_gateway == gateway_id,
                registry
                    .accounts
                    .values()
                    .filter(|account| account.td_gateway == gateway_id)
                    .map(|account| account.id.clone())
                    .collect::<Vec<_>>(),
            )
        };
        if is_shared_md {
            self.start_shared_md().await?;
        }
        for account_id in account_ids {
            let active = self.inner.accounts.lock().await.contains_key(&account_id);
            if active {
                self.restart_account_td(&account_id).await?;
            } else {
                let record = self
                    .inner
                    .registry
                    .lock()
                    .await
                    .accounts
                    .get(&account_id)
                    .cloned();
                if let Some(record) = record {
                    self.spawn_account_internal(record).await?;
                }
            }
        }
        Ok(())
    }

    // ---------------------------------------------------------------------
    // Hosts
    // ---------------------------------------------------------------------

    pub async fn list_hosts_json(&self) -> Value {
        let hosts: Vec<Value> = self
            .inner
            .registry
            .lock()
            .await
            .hosts
            .values()
            .map(HostRecord::redacted_json)
            .collect();
        json!({"hosts": hosts})
    }

    pub async fn add_host(&self, request: HostUpsertRequest) -> Result<Value, ManagerError> {
        let _ops = self.inner.ops_lock.lock().await;
        let record = request.into_record();
        validate_host_record(&record)?;
        let client = build_agent_client(&record)?;
        client.info().await.map_err(|error| {
            ManagerError::Upstream(format!("agent host '{}' probe failed: {error}", record.id))
        })?;
        let redacted = record.redacted_json();
        let mut registry = self.inner.registry.lock().await;
        registry.hosts.insert(record.id.clone(), record);
        registry
            .save(&self.inner.registry_path)
            .map_err(ManagerError::Internal)?;
        Ok(redacted)
    }

    pub async fn delete_host(&self, id: &str) -> Result<(), ManagerError> {
        let _ops = self.inner.ops_lock.lock().await;
        let mut registry = self.inner.registry.lock().await;
        if !registry.hosts.contains_key(id) {
            return Err(ManagerError::NotFound(format!("host '{id}' not found")));
        }
        if let Some(gateway) = registry
            .gateways
            .values()
            .find(|gateway| gateway.ownership == GatewayOwnership::Managed && gateway.host == id)
        {
            return Err(ManagerError::Conflict(format!(
                "host '{id}' still owns managed gateway '{}'",
                gateway.id
            )));
        }
        registry.hosts.remove(id);
        registry
            .save(&self.inner.registry_path)
            .map_err(ManagerError::Internal)?;
        Ok(())
    }

    // ---------------------------------------------------------------------
    // Gateways
    // ---------------------------------------------------------------------

    pub async fn list_gateways_json(&self) -> Result<Value, ManagerError> {
        let records: Vec<GatewayRecord> = self
            .inner
            .registry
            .lock()
            .await
            .gateways
            .values()
            .cloned()
            .collect();
        let mut gateways = Vec::with_capacity(records.len());
        for record in records {
            gateways.push(self.gateway_json_for(&record).await);
        }
        Ok(json!({"gateways": gateways}))
    }

    pub async fn gateway_json(&self, id: &str) -> Result<Value, ManagerError> {
        let record = self
            .inner
            .registry
            .lock()
            .await
            .gateways
            .get(id)
            .cloned()
            .ok_or_else(|| ManagerError::NotFound(format!("gateway '{id}' not found")))?;
        Ok(self.gateway_json_for(&record).await)
    }

    async fn gateway_json_for(&self, record: &GatewayRecord) -> Value {
        let mut value = json!({
            "id": record.id,
            "role": record.role,
            "ownership": record.ownership,
            "host": record.host,
            "gateway_kind": record.gateway_kind,
            "endpoint": record.endpoint,
            "config_tls": record.data_tls.is_some(),
            "state": if record.ownership == GatewayOwnership::External { "external" } else { "unknown" },
        });
        if record.ownership == GatewayOwnership::Managed {
            match self.host_client(&record.host).await {
                Ok(client) => match client.gateway(&record.id).await {
                    Ok(status) => merge_agent_status(&mut value, &status),
                    Err(error) => {
                        value["state"] = json!("unreachable");
                        value["message"] = json!(error);
                    }
                },
                Err(error) => {
                    value["state"] = json!("unreachable");
                    value["message"] = json!(error.to_string());
                }
            }
        }
        if let Some(error) = self
            .inner
            .gateway_errors
            .read()
            .unwrap_or_else(|error| error.into_inner())
            .get(&record.id)
        {
            value["last_error"] = json!(error);
        }
        let (shared_md, bound_account) = {
            let registry = self.inner.registry.lock().await;
            (
                registry.shared_md_gateway == record.id,
                registry
                    .accounts
                    .values()
                    .find(|account| account.td_gateway == record.id)
                    .map(|account| account.id.clone()),
            )
        };
        if shared_md {
            value["md"] = json!({
                "shared": true,
                "status": self.inner.md_state.snapshot(),
            });
        }
        if let Some(account_id) = bound_account {
            value["account_id"] = json!(account_id);
            if let Some(actor) = self.account_actor(&account_id).await
                && let Ok(status) = actor.read(ReadRequest::Status).await
            {
                value["td"] = status.get("td").cloned().unwrap_or(Value::Null);
            }
        }
        value
    }

    pub async fn upsert_gateway(
        &self,
        mut request: GatewayUpsertRequest,
    ) -> Result<Value, ManagerError> {
        let _ops = self.inner.ops_lock.lock().await;
        let request_id = request.id().to_string();
        request.set_id_if_empty(&request_id);
        self.upsert_gateway_inner(request).await
    }

    async fn upsert_gateway_inner(
        &self,
        request: GatewayUpsertRequest,
    ) -> Result<Value, ManagerError> {
        match request {
            GatewayUpsertRequest::Managed { host, spec } => {
                let mut spec = *spec;
                if spec.role.includes_td()
                    && spec
                        .controller_id
                        .as_deref()
                        .is_none_or(|value| value.trim().is_empty())
                {
                    spec.controller_id = Some(self.inner.controller_id.clone());
                }
                validate_gateway_id(&spec.id).map_err(ManagerError::BadRequest)?;
                tqsdk_agent::configgen::validate_spec(&spec).map_err(ManagerError::BadRequest)?;
                if spec.id.is_empty() {
                    return Err(ManagerError::BadRequest(
                        "managed gateway requires spec.id".to_string(),
                    ));
                }
                {
                    let registry = self.inner.registry.lock().await;
                    if !registry.hosts.contains_key(&host) {
                        return Err(ManagerError::NotFound(format!("host '{host}' not found")));
                    }
                    if let Some(existing) = registry.gateways.get(&spec.id)
                        && existing.ownership != GatewayOwnership::Managed
                    {
                        return Err(ManagerError::Conflict(format!(
                            "gateway '{}' already exists as external",
                            spec.id
                        )));
                    }
                }
                let client = self.host_client(&host).await?;
                let status = client.put_gateway(&spec).await.map_err(|error| {
                    ManagerError::Upstream(format!(
                        "agent '{}' failed to apply gateway '{}': {error}",
                        host, spec.id
                    ))
                })?;
                let endpoint = status.endpoint.clone().ok_or_else(|| {
                    ManagerError::Upstream("agent did not return a gateway endpoint".to_string())
                })?;
                let record = GatewayRecord {
                    id: spec.id.clone(),
                    role: spec.role,
                    ownership: GatewayOwnership::Managed,
                    host,
                    endpoint: Some(endpoint),
                    data_tls: None,
                    gateway_kind: None,
                };
                let mut registry = self.inner.registry.lock().await;
                let mut candidate = registry.clone();
                let record_id = record.id.clone();
                candidate.gateways.insert(record.id.clone(), record);
                normalize_registry(&mut candidate);
                if let Err(error) = validate_registry(&candidate) {
                    drop(registry);
                    let _ = client.delete_gateway(&spec.id).await;
                    return Err(error);
                }
                if let Err(error) = validate_gateway_runtime(
                    &candidate,
                    &self.inner.controller_id,
                    candidate
                        .gateways
                        .get(&record_id)
                        .expect("gateway inserted"),
                ) {
                    drop(registry);
                    let _ = client.delete_gateway(&spec.id).await;
                    return Err(error);
                }
                candidate
                    .save(&self.inner.registry_path)
                    .map_err(ManagerError::Internal)?;
                *registry = candidate;
                drop(registry);
                self.invalidate_gateway_error(&spec.id);
                self.reconcile_gateway_after_change(&spec.id).await?;
                return self.gateway_json(&spec.id).await;
            }
            GatewayUpsertRequest::External {
                id,
                host,
                role,
                endpoint,
                data_tls,
                gateway_kind,
            } => {
                validate_gateway_id(&id).map_err(ManagerError::BadRequest)?;
                if !host.is_empty() {
                    validate_host_id(&host).map_err(ManagerError::BadRequest)?;
                }
                let mut parsed = parse_external_endpoint(&endpoint)
                    .map_err(|error| ManagerError::BadRequest(error.to_string()))?;
                if data_tls.is_some() {
                    parsed.tls = true;
                }
                if parsed.transport == "tcp"
                    && !parsed.tls
                    && !parsed
                        .host
                        .as_deref()
                        .map(is_loopback_host)
                        .unwrap_or(false)
                {
                    return Err(ManagerError::BadRequest(
                        "non-loopback external gateway requires TLS (data_tls)".to_string(),
                    ));
                }
                let record = GatewayRecord {
                    id,
                    role,
                    ownership: GatewayOwnership::External,
                    host,
                    endpoint: Some(parsed),
                    data_tls,
                    gateway_kind,
                };
                let mut registry = self.inner.registry.lock().await;
                if let Some(existing) = registry.gateways.get(&record.id)
                    && existing.ownership != GatewayOwnership::External
                {
                    return Err(ManagerError::Conflict(format!(
                        "gateway '{}' already exists as managed",
                        record.id
                    )));
                }
                let mut candidate = registry.clone();
                let gateway_id = record.id.clone();
                candidate.gateways.insert(record.id.clone(), record);
                normalize_registry(&mut candidate);
                validate_registry(&candidate)?;
                validate_gateway_runtime(
                    &candidate,
                    &self.inner.controller_id,
                    candidate
                        .gateways
                        .get(&gateway_id)
                        .expect("gateway inserted"),
                )?;
                candidate
                    .save(&self.inner.registry_path)
                    .map_err(ManagerError::Internal)?;
                *registry = candidate;
                drop(registry);
                self.invalidate_gateway_error(&gateway_id);
                self.reconcile_gateway_after_change(&gateway_id).await?;
                return self.gateway_json(&gateway_id).await;
            }
        }
    }

    pub async fn restart_gateway(&self, id: &str) -> Result<Value, ManagerError> {
        let _ops = self.inner.ops_lock.lock().await;
        let record = self
            .inner
            .registry
            .lock()
            .await
            .gateways
            .get(id)
            .cloned()
            .ok_or_else(|| ManagerError::NotFound(format!("gateway '{id}' not found")))?;
        if record.ownership == GatewayOwnership::Managed {
            let client = self.host_client(&record.host).await?;
            let status = client
                .restart_gateway(id)
                .await
                .map_err(ManagerError::Upstream)?;
            if let Some(endpoint) = status.endpoint {
                let mut registry = self.inner.registry.lock().await;
                if let Some(record) = registry.gateways.get_mut(id) {
                    record.endpoint = Some(endpoint);
                }
                registry
                    .save(&self.inner.registry_path)
                    .map_err(ManagerError::Internal)?;
            }
        }
        self.reconcile_gateway_after_change(id).await?;
        self.gateway_json(id).await
    }

    pub async fn delete_gateway(&self, id: &str, force: bool) -> Result<(), ManagerError> {
        let _ops = self.inner.ops_lock.lock().await;
        self.delete_gateway_inner(id, force).await
    }

    async fn delete_gateway_inner(&self, id: &str, force: bool) -> Result<(), ManagerError> {
        let (record, shared, account_refs) = {
            let registry = self.inner.registry.lock().await;
            let record = registry
                .gateways
                .get(id)
                .cloned()
                .ok_or_else(|| ManagerError::NotFound(format!("gateway '{id}' not found")))?;
            let account_refs: Vec<String> = registry
                .accounts
                .values()
                .filter(|account| account.td_gateway == id || account.md_gateway == id)
                .map(|account| account.id.clone())
                .collect();
            (record, registry.shared_md_gateway == id, account_refs)
        };
        if !account_refs.is_empty() {
            return Err(ManagerError::Conflict(format!(
                "gateway '{id}' is referenced by account(s): {}",
                account_refs.join(", ")
            )));
        }
        if shared && !force {
            return Err(ManagerError::Conflict(format!(
                "gateway '{id}' is the shared market-data gateway; use force=true to remove"
            )));
        }
        if record.ownership == GatewayOwnership::Managed {
            let client = self.host_client(&record.host).await;
            match client {
                Ok(client) => match client.delete_gateway(id).await {
                    Ok(_) => {}
                    Err(error) if force => {
                        tracing::warn!(%id, %error, "agent gateway delete failed in force mode");
                    }
                    Err(error) => {
                        return Err(ManagerError::Upstream(format!(
                            "agent failed to delete gateway '{id}': {error}"
                        )));
                    }
                },
                Err(error) if force => {
                    tracing::warn!(%id, %error, "agent host unavailable in force delete");
                }
                Err(error) => return Err(error),
            }
        }
        let mut registry = self.inner.registry.lock().await;
        registry.gateways.remove(id);
        if registry.shared_md_gateway == id {
            registry.shared_md_gateway.clear();
        }
        registry
            .save(&self.inner.registry_path)
            .map_err(ManagerError::Internal)?;
        drop(registry);
        self.invalidate_gateway_error(id);
        if shared {
            self.start_shared_md().await?;
        }
        Ok(())
    }

    pub async fn set_shared_md(&self, request: SharedMdRequest) -> Result<Value, ManagerError> {
        let _ops = self.inner.ops_lock.lock().await;
        let mut registry = self.inner.registry.lock().await;
        if !request.gateway.is_empty() {
            let gateway = registry.gateways.get(&request.gateway).ok_or_else(|| {
                ManagerError::NotFound(format!("gateway '{}' not found", request.gateway))
            })?;
            if !gateway.role.includes_md() {
                return Err(ManagerError::BadRequest(format!(
                    "gateway '{}' does not provide market data",
                    request.gateway
                )));
            }
        }
        registry.shared_md_gateway = request.gateway;
        registry
            .save(&self.inner.registry_path)
            .map_err(ManagerError::Internal)?;
        drop(registry);
        self.start_shared_md().await?;
        Ok(json!({
            "shared_md_gateway": self.inner.registry.lock().await.shared_md_gateway,
            "status": self.inner.md_state.snapshot(),
        }))
    }

    // ---------------------------------------------------------------------
    // Accounts
    // ---------------------------------------------------------------------

    async fn account_actor(&self, id: &str) -> Option<ActorHandle> {
        self.inner
            .accounts
            .lock()
            .await
            .get(id)
            .map(|runtime| runtime.actor.clone())
    }

    pub async fn list_accounts_json(&self) -> Result<Value, ManagerError> {
        let registry = self.inner.registry.lock().await.clone();
        let primary = self.primary_account();
        let active: BTreeMap<String, ActorHandle> = self
            .inner
            .accounts
            .lock()
            .await
            .iter()
            .map(|(id, runtime)| (id.clone(), runtime.actor.clone()))
            .collect();
        let mut accounts = Vec::new();
        for (id, record) in &registry.accounts {
            let mut value = json!({
                "id": id,
                "label": record.label,
                "td_gateway": record.td_gateway,
                "md_gateway": effective_md_gateway(&registry, record),
                "primary": id == &primary,
                "active": active.contains_key(id),
            });
            if let Some(actor) = active.get(id)
                && let Ok(status) = actor.read(ReadRequest::Status).await
            {
                value["ready"] = status["ready"].clone();
                value["md_ready"] = status["md"]["ready"].clone();
                value["td_ready"] = status["td"]["ready"].clone();
                value["phase"] = status["td"]["phase"].clone();
                value["expected_disconnect"] = status["td"]["expected_disconnect"].clone();
            }
            if let Some(error) = self
                .inner
                .account_errors
                .read()
                .unwrap_or_else(|error| error.into_inner())
                .get(id)
            {
                value["error"] = json!(error);
            }
            accounts.push(value);
        }
        Ok(json!({
            "default": primary,
            "shared_md_gateway": registry.shared_md_gateway,
            "accounts": accounts,
        }))
    }

    pub async fn add_account(&self, request: AccountCreateRequest) -> Result<Value, ManagerError> {
        let _ops = self.inner.ops_lock.lock().await;
        if !valid_id(&request.id) {
            return Err(ManagerError::BadRequest(format!(
                "invalid account id '{}'",
                request.id
            )));
        }
        if self
            .inner
            .registry
            .lock()
            .await
            .accounts
            .contains_key(&request.id)
        {
            return Err(ManagerError::Conflict(format!(
                "account '{}' already exists",
                request.id
            )));
        }
        let mut created_gateway = None;
        if let Some(gateway_request) = request.gateway.clone() {
            let gateway_id = gateway_request.id().to_string();
            let existed = self
                .inner
                .registry
                .lock()
                .await
                .gateways
                .contains_key(&gateway_id);
            self.upsert_gateway_inner(gateway_request).await?;
            if !existed {
                created_gateway = Some(gateway_id);
            }
        }
        let result = self.add_account_inner(request.clone()).await;
        if let Err(error) = &result
            && let Some(gateway_id) = created_gateway
        {
            let _ = self.delete_gateway_inner(&gateway_id, true).await;
            let _ = error;
        }
        result
    }

    async fn add_account_inner(
        &self,
        request: AccountCreateRequest,
    ) -> Result<Value, ManagerError> {
        let mut registry = self.inner.registry.lock().await.clone();
        let td_gateway_id = if request.td_gateway.is_empty() {
            match &request.gateway {
                Some(GatewayUpsertRequest::Managed { spec, .. }) if spec.role.includes_td() => {
                    spec.id.clone()
                }
                Some(GatewayUpsertRequest::External { id, role, .. }) if role.includes_td() => {
                    id.clone()
                }
                _ => {
                    return Err(ManagerError::BadRequest(
                        "account requires td_gateway or an embedded TD gateway".to_string(),
                    ));
                }
            }
        } else {
            request.td_gateway.clone()
        };
        let gateway = registry
            .gateways
            .get(&td_gateway_id)
            .cloned()
            .ok_or_else(|| {
                ManagerError::NotFound(format!("TD gateway '{td_gateway_id}' not found"))
            })?;
        if !gateway.role.includes_td() {
            return Err(ManagerError::BadRequest(format!(
                "gateway '{td_gateway_id}' does not provide trading"
            )));
        }
        if let Some(account) = registry
            .accounts
            .values()
            .find(|account| account.td_gateway == td_gateway_id)
        {
            return Err(ManagerError::Conflict(format!(
                "TD gateway '{td_gateway_id}' is already bound to account '{}'",
                account.id
            )));
        }
        if !request.md_gateway.is_empty() {
            if !registry.shared_md_gateway.is_empty()
                && request.md_gateway != registry.shared_md_gateway
            {
                return Err(ManagerError::BadRequest(
                    "per-account md_gateway override is not supported in shared-MD mode"
                        .to_string(),
                ));
            }
            let md_gateway = registry.gateways.get(&request.md_gateway).ok_or_else(|| {
                ManagerError::NotFound(format!("MD gateway '{}' not found", request.md_gateway))
            })?;
            if !md_gateway.role.includes_md() {
                return Err(ManagerError::BadRequest(format!(
                    "gateway '{}' does not provide market data",
                    request.md_gateway
                )));
            }
        }
        let record = AccountRecord {
            id: request.id.clone(),
            td_gateway: td_gateway_id.clone(),
            md_gateway: request.md_gateway.clone(),
            label: request.label.clone(),
        };
        registry.accounts.insert(record.id.clone(), record.clone());
        normalize_registry(&mut registry);
        validate_registry(&registry)?;
        self.ensure_shared_md_running().await?;
        let runtime = self.spawn_account_runtime(&record, &registry).await?;
        self.inner
            .router
            .register_account(record.id.clone(), runtime.actor.clone());
        self.inner
            .account_errors
            .write()
            .unwrap_or_else(|error| error.into_inner())
            .remove(&record.id);
        self.inner
            .accounts
            .lock()
            .await
            .insert(record.id.clone(), runtime);

        let was_empty = self.inner.registry.lock().await.accounts.is_empty();
        {
            let mut current = self.inner.registry.lock().await;
            *current = registry;
            if let Err(error) = current.save(&self.inner.registry_path) {
                drop(current);
                if let Some(runtime) = self.inner.accounts.lock().await.remove(&record.id) {
                    self.cleanup_account_runtime(&record.id, runtime).await;
                }
                return Err(ManagerError::Internal(error));
            }
        }
        if was_empty {
            *self
                .inner
                .primary_account
                .write()
                .unwrap_or_else(|error| error.into_inner()) = record.id.clone();
            self.inner.router.update_route_defaults(&record.id);
        }
        let value = self
            .list_accounts_json()
            .await?
            .get("accounts")
            .and_then(Value::as_array)
            .and_then(|accounts| {
                accounts
                    .iter()
                    .find(|item| item["id"] == record.id.as_str())
                    .cloned()
            })
            .unwrap_or_else(|| json!({"id": record.id}));
        Ok(value)
    }

    pub async fn delete_account(&self, id: &str, force: bool) -> Result<(), ManagerError> {
        let _ops = self.inner.ops_lock.lock().await;
        let record = self
            .inner
            .registry
            .lock()
            .await
            .accounts
            .get(id)
            .cloned()
            .ok_or_else(|| ManagerError::NotFound(format!("account '{id}' not found")))?;
        let actor = self.account_actor(id).await;
        if let Some(actor) = &actor
            && !force
            && let Ok(snapshot) = actor.read(ReadRequest::TradingSnapshot).await
            && has_open_trading_exposure(&snapshot)
        {
            return Err(ManagerError::Conflict(format!(
                "account {id} has open orders or positions; use force=true to remove"
            )));
        }
        let runtime = self.inner.accounts.lock().await.remove(id);
        if let Some(runtime) = runtime {
            self.cleanup_account_runtime(id, runtime).await;
        }
        let mut registry = self.inner.registry.lock().await;
        registry.accounts.remove(id);
        let new_primary = if registry.accounts.is_empty() {
            if self.primary_account() == id {
                "default".to_string()
            } else {
                self.primary_account()
            }
        } else if self.primary_account() == id {
            registry
                .accounts
                .keys()
                .next()
                .cloned()
                .unwrap_or_else(|| "default".to_string())
        } else {
            self.primary_account()
        };
        registry
            .save(&self.inner.registry_path)
            .map_err(ManagerError::Internal)?;
        drop(registry);
        if new_primary != self.primary_account() {
            *self
                .inner
                .primary_account
                .write()
                .unwrap_or_else(|error| error.into_inner()) = new_primary.clone();
            self.inner.router.update_route_defaults(&new_primary);
        }
        self.inner
            .account_errors
            .write()
            .unwrap_or_else(|error| error.into_inner())
            .remove(id);
        let _ = record;
        Ok(())
    }

    pub async fn admin_status_json(&self) -> Result<Value, ManagerError> {
        let registry = self.inner.registry.lock().await.clone();
        let md = self.inner.md_state.snapshot();
        let accounts: Vec<Value> = self
            .inner
            .accounts
            .lock()
            .await
            .keys()
            .cloned()
            .map(Value::String)
            .collect();
        Ok(json!({
            "ok": true,
            "controller_id": self.inner.controller_id,
            "primary_account": self.primary_account(),
            "shared_md_gateway": registry.shared_md_gateway,
            "md": md,
            "hosts": registry.hosts.len(),
            "gateways": registry.gateways.len(),
            "accounts": accounts,
            "archive_url": self.inner.archive_url,
        }))
    }

    pub async fn shutdown(&self) {
        if let Some(handle) = self.inner.md_task.lock().await.take() {
            handle.task.abort();
            let _ = handle.task.await;
        }
        let _ = self
            .inner
            .dispatch_tx
            .send(DispatchCommand::SetTarget(None));
        let runtimes: Vec<(String, AccountRuntimeHandle)> = {
            let mut accounts = self.inner.accounts.lock().await;
            std::mem::take(&mut *accounts).into_iter().collect()
        };
        for (id, runtime) in runtimes {
            self.inner.router.unregister_account(&id);
            let _ = runtime.actor.shutdown_account().await;
            if let Some(task) = runtime.td_task {
                task.abort();
                let _ = task.await;
            }
        }
    }
}

fn effective_md_gateway(registry: &Registry, record: &AccountRecord) -> String {
    if !record.md_gateway.is_empty() {
        record.md_gateway.clone()
    } else {
        registry.shared_md_gateway.clone()
    }
}

fn has_open_trading_exposure(snapshot: &Value) -> bool {
    if let Some(positions) = snapshot.get("positions").and_then(Value::as_object) {
        for position in positions.values() {
            let long = position
                .get("volume_long")
                .and_then(Value::as_f64)
                .unwrap_or(0.0);
            let short = position
                .get("volume_short")
                .and_then(Value::as_f64)
                .unwrap_or(0.0);
            if long > 0.0 || short > 0.0 {
                return true;
            }
        }
    }
    if let Some(orders) = snapshot.get("orders").and_then(Value::as_object) {
        for order in orders.values() {
            let dead = order
                .get("is_dead")
                .and_then(Value::as_bool)
                .unwrap_or(false);
            let error = order
                .get("is_error")
                .and_then(Value::as_bool)
                .unwrap_or(false);
            if !dead && !error {
                return true;
            }
        }
    }
    false
}

fn merge_agent_status(value: &mut Value, status: &AgentGatewayStatus) {
    value["state"] = json!(status.state);
    value["pid"] = json!(status.pid);
    value["config_version"] = json!(status.config_version);
    value["config_hash"] = json!(status.config_hash);
    value["message"] = json!(status.message);
    value["restarts"] = json!(status.restarts);
    value["updated_at_ms"] = json!(status.updated_at_ms);
    if let Some(endpoint) = &status.endpoint {
        value["endpoint"] = json!(endpoint);
    }
}

impl NodeManager {
    fn invalidate_gateway_error(&self, id: &str) {
        self.inner
            .gateway_errors
            .write()
            .unwrap_or_else(|error| error.into_inner())
            .remove(id);
    }
}

fn normalize_registry(registry: &mut Registry) {
    if registry.shared_md_gateway.is_empty()
        && let Some(gateway) = registry
            .gateways
            .values()
            .find(|gateway| gateway.role.includes_md())
    {
        registry.shared_md_gateway = gateway.id.clone();
    }
}

pub(crate) fn validate_host_id(id: &str) -> Result<(), String> {
    if valid_id(id) {
        Ok(())
    } else {
        Err(format!("invalid host id '{id}'"))
    }
}

fn validate_host_record(record: &HostRecord) -> Result<(), ManagerError> {
    validate_host_id(&record.id).map_err(ManagerError::BadRequest)?;
    if record.socket.is_empty() == record.url.is_empty() {
        return Err(ManagerError::BadRequest(format!(
            "host '{}' requires exactly one of socket or url",
            record.id
        )));
    }
    if record.url.starts_with("https://") && record.agent_tls.is_none() {
        return Err(ManagerError::BadRequest(format!(
            "host '{}' uses https url and requires agent_tls",
            record.id
        )));
    }
    if let Some(tls) = &record.agent_tls {
        tls.to_tls_options().map_err(ManagerError::BadRequest)?;
    }
    if let Some(tls) = &record.gateway_tls {
        tls.to_tls_options().map_err(ManagerError::BadRequest)?;
    }
    Ok(())
}

fn validate_registry(registry: &Registry) -> Result<(), ManagerError> {
    for (key, host) in &registry.hosts {
        if key != &host.id {
            return Err(ManagerError::BadRequest(format!(
                "host map key '{key}' does not match id '{}'",
                host.id
            )));
        }
        validate_host_record(host).map_err(|error| ManagerError::BadRequest(error.to_string()))?;
    }
    for (key, gateway) in &registry.gateways {
        if key != &gateway.id {
            return Err(ManagerError::BadRequest(format!(
                "gateway map key '{key}' does not match id '{}'",
                gateway.id
            )));
        }
        validate_gateway_id(&gateway.id).map_err(ManagerError::BadRequest)?;
        match gateway.ownership {
            GatewayOwnership::Managed => {
                if gateway.host.is_empty() || !registry.hosts.contains_key(&gateway.host) {
                    return Err(ManagerError::BadRequest(format!(
                        "managed gateway '{}' references unknown host '{}'",
                        gateway.id, gateway.host
                    )));
                }
                if gateway.endpoint.is_none() {
                    return Err(ManagerError::BadRequest(format!(
                        "managed gateway '{}' has no endpoint yet",
                        gateway.id
                    )));
                }
            }
            GatewayOwnership::External => {
                if gateway.endpoint.is_none() {
                    return Err(ManagerError::BadRequest(format!(
                        "external gateway '{}' requires endpoint",
                        gateway.id
                    )));
                }
            }
        }
    }
    if !registry.shared_md_gateway.is_empty() {
        let gateway = registry
            .gateways
            .get(&registry.shared_md_gateway)
            .ok_or_else(|| {
                ManagerError::BadRequest(format!(
                    "shared_md_gateway '{}' not found",
                    registry.shared_md_gateway
                ))
            })?;
        if !gateway.role.includes_md() {
            return Err(ManagerError::BadRequest(format!(
                "shared_md_gateway '{}' does not provide market data",
                gateway.id
            )));
        }
    }
    let mut td_bindings = BTreeMap::new();
    for (key, account) in &registry.accounts {
        if key != &account.id {
            return Err(ManagerError::BadRequest(format!(
                "account map key '{key}' does not match id '{}'",
                account.id
            )));
        }
        if !valid_id(&account.id) {
            return Err(ManagerError::BadRequest(format!(
                "invalid account id '{}'",
                account.id
            )));
        }
        let td = registry.gateways.get(&account.td_gateway).ok_or_else(|| {
            ManagerError::BadRequest(format!(
                "account '{}' references unknown TD gateway '{}'",
                account.id, account.td_gateway
            ))
        })?;
        if !td.role.includes_td() {
            return Err(ManagerError::BadRequest(format!(
                "gateway '{}' does not provide trading",
                td.id
            )));
        }
        if let Some(existing) = td_bindings.insert(account.td_gateway.clone(), account.id.clone()) {
            return Err(ManagerError::Conflict(format!(
                "TD gateway '{}' is bound to both '{existing}' and '{}'",
                account.td_gateway, account.id
            )));
        }
        if !account.md_gateway.is_empty() {
            if account.md_gateway != registry.shared_md_gateway {
                return Err(ManagerError::BadRequest(
                    "per-account md_gateway override is not supported; configure the node shared_md_gateway"
                        .to_string(),
                ));
            }
            let md = registry.gateways.get(&account.md_gateway).ok_or_else(|| {
                ManagerError::BadRequest(format!(
                    "account '{}' references unknown MD gateway '{}'",
                    account.id, account.md_gateway
                ))
            })?;
            if !md.role.includes_md() {
                return Err(ManagerError::BadRequest(format!(
                    "gateway '{}' does not provide market data",
                    md.id
                )));
            }
        }
    }
    Ok(())
}

fn validate_gateway_runtime(
    registry: &Registry,
    controller_id: &str,
    gateway: &GatewayRecord,
) -> Result<(), ManagerError> {
    build_gateway_ipc_config(registry, controller_id, gateway).map(|_| ())
}

pub(crate) fn build_agent_client(record: &HostRecord) -> Result<AgentClient, ManagerError> {
    if !record.socket.is_empty() {
        return Ok(AgentClient::new_uds(
            record.socket.clone(),
            record.token.clone(),
        ));
    }
    if record.url.is_empty() {
        return Err(ManagerError::BadRequest(format!(
            "host '{}' has neither socket nor url",
            record.id
        )));
    }
    let tls = match &record.agent_tls {
        Some(config) => config.to_tls_options().map_err(ManagerError::BadRequest)?,
        None => None,
    };
    if record.url.starts_with("https://") && tls.is_none() {
        return Err(ManagerError::BadRequest(format!(
            "host '{}' requires agent_tls for https",
            record.id
        )));
    }
    AgentClient::new_http(record.url.clone(), record.token.clone(), tls.as_ref())
        .map_err(ManagerError::BadRequest)
}

fn build_gateway_ipc_config(
    registry: &Registry,
    controller_id: &str,
    gateway: &GatewayRecord,
) -> Result<crate::config::IpcRuntimeConfig, ManagerError> {
    let endpoint = gateway.endpoint.clone().ok_or_else(|| {
        ManagerError::Conflict(format!("gateway '{}' has no endpoint", gateway.id))
    })?;
    let transport = match endpoint.transport.as_str() {
        "uds" => {
            let socket = endpoint.socket.clone().ok_or_else(|| {
                ManagerError::BadRequest(format!(
                    "gateway '{}' uds endpoint missing socket",
                    gateway.id
                ))
            })?;
            if endpoint.tls {
                return Err(ManagerError::BadRequest(format!(
                    "gateway '{}' uds endpoint cannot use TLS",
                    gateway.id
                )));
            }
            Transport::Uds {
                socket: std::path::PathBuf::from(socket),
            }
        }
        "tcp" => {
            let host = endpoint.host.clone().ok_or_else(|| {
                ManagerError::BadRequest(format!(
                    "gateway '{}' tcp endpoint missing host",
                    gateway.id
                ))
            })?;
            let port = endpoint.port.ok_or_else(|| {
                ManagerError::BadRequest(format!(
                    "gateway '{}' tcp endpoint missing port",
                    gateway.id
                ))
            })?;
            Transport::Tcp { host, port }
        }
        other => {
            return Err(ManagerError::BadRequest(format!(
                "gateway '{}' has unsupported endpoint transport '{other}'",
                gateway.id
            )));
        }
    };
    let tls_client = match gateway.ownership {
        GatewayOwnership::Managed => registry
            .hosts
            .get(&gateway.host)
            .and_then(|host| host.gateway_tls.clone()),
        GatewayOwnership::External => gateway.data_tls.clone(),
    };
    let tls = if endpoint.tls {
        let config = tls_client.ok_or_else(|| {
            ManagerError::BadRequest(format!(
                "gateway '{}' uses TLS but no client TLS config is configured",
                gateway.id
            ))
        })?;
        let options: TlsOptions = config
            .to_tls_options()
            .map_err(ManagerError::BadRequest)?
            .ok_or_else(|| {
                ManagerError::BadRequest(format!("gateway '{}' TLS config is empty", gateway.id))
            })?;
        Some(options)
    } else {
        if let Transport::Tcp { host, .. } = &transport
            && !is_loopback_host(host)
        {
            return Err(ManagerError::BadRequest(format!(
                "non-loopback gateway '{}' requires TLS",
                gateway.id
            )));
        }
        None
    };
    Ok(crate::config::IpcRuntimeConfig {
        transport,
        encoding: FrameEncoding::MessagePack,
        handshake_timeout: Duration::from_secs(5),
        heartbeat_interval: Duration::from_secs(5),
        heartbeat_timeout: Duration::from_secs(15),
        name: format!("node-{controller_id}-{}", gateway.id),
        tls,
        controller_id: controller_id.to_string(),
        gateway_id: gateway.id.clone(),
    })
}

fn is_loopback_host(host: &str) -> bool {
    host.eq_ignore_ascii_case("localhost")
        || host
            .parse::<IpAddr>()
            .map(|address| address.is_loopback())
            .unwrap_or(false)
}

// -------------------------------------------------------------------------
// Market-data shared subscription dispatcher
// -------------------------------------------------------------------------

#[derive(Default)]
struct MarketDesiredTracker {
    per_account: BTreeMap<String, DesiredSubscriptions>,
}

impl MarketDesiredTracker {
    fn apply(&mut self, msg: &MarketInbound) {
        match msg {
            MarketInbound::Subscribe(update) => {
                self.per_account
                    .entry(update.account.clone())
                    .or_default()
                    .apply(update.body.clone());
            }
            MarketInbound::RemoveAccount { account } => {
                self.per_account.remove(account);
            }
        }
    }

    fn replay(&self) -> Vec<(String, SubscribeBody)> {
        self.per_account
            .iter()
            .map(|(account, desired)| (account.clone(), desired.body()))
            .collect()
    }
}

async fn run_market_dispatcher(
    mut inbound: mpsc::UnboundedReceiver<MarketInbound>,
    mut commands: mpsc::UnboundedReceiver<DispatchCommand>,
) {
    let mut tracker = MarketDesiredTracker::default();
    let mut target: Option<mpsc::UnboundedSender<MarketInbound>> = None;
    loop {
        tokio::select! {
            command = commands.recv() => {
                let Some(command) = command else { return; };
                match command {
                    DispatchCommand::SetTarget(next) => {
                        target = next;
                        if let Some(tx) = &target {
                            for (account, body) in tracker.replay() {
                                if body.symbols.is_empty() && body.klines.is_empty() {
                                    continue;
                                }
                                let _ = tx.send(MarketInbound::Subscribe(AccountSubscription {
                                    account,
                                    body,
                                }));
                            }
                        }
                    }
                }
            }
            message = inbound.recv() => {
                let Some(message) = message else { return; };
                tracker.apply(&message);
                if let Some(tx) = &target {
                    let _ = tx.send(message);
                }
            }
        }
    }
}
