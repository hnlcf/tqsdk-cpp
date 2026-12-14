# Manager-mode gateway/account API examples

These JSON files are request bodies for the node admin API
(`POST /admin/gateways`, `POST /admin/accounts`). They contain placeholders,
not real credentials.

Local bring-up order (with `tqsdk-agent` running and `tqsdk-node` in manager
mode using `config/node.manager.toml.example`). You can also drive these calls
with `scripts/tqsdk_admin.py -c config/node.toml ...` or automatically with
`scripts/provision_manager_local.py`; the example JSON files remain useful as
payload templates.

1. Create the shared market-data gateway (first MD gateway is auto-selected as
   `shared_md_gateway`):
   ```bash
   curl -fsS -H "x-tqsdk-admin-token: $ADMIN_TOKEN" \
     -H 'content-type: application/json' \
     -X POST http://127.0.0.1:18084/admin/gateways \
     --data @config/manager/md-gateway.example.json
   ```
2. Create the real CTP trading gateway from `td-ctp-gateway.example.json`
   (replace `password`/`auth_code` and broker/front values locally; node does
   not persist them, the agent stores them under `state_dir` with 0600).
3. Create the local Sim trading gateway from `td-sim-gateway.example.json` for
   safe local multi-account/order-flow tests.
4. Bind accounts:
   ```bash
   curl -fsS -H "x-tqsdk-admin-token: $ADMIN_TOKEN" \
     -H 'content-type: application/json' \
     -X POST http://127.0.0.1:18084/admin/accounts \
     --data @config/manager/account.example.json
   ```
5. Verify:
   ```bash
   curl -fsS -H "x-tqsdk-admin-token: $ADMIN_TOKEN" \
     http://127.0.0.1:18084/admin/status | jq .
   curl -fsS http://127.0.0.1:18081/readyz?account=default | jq .
   curl -fsS http://127.0.0.1:18081/readyz?account=sim-test | jq .
   ```

See `docs/REMOTE_GATEWAYS_GUIDE.md` for full usage, config reference and live
deployment/test procedures.
