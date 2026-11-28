# Scripts

本目录只保留当前维护的入口。历史 P0/P6 campaign、一次性 probe 和重复脚本已移除；
需要追溯请使用 Git 历史。

## 构建、测试与 CI

| 脚本 | 用途 |
|---|---|
| `ci_local.sh` | 本地完整回归：构建、CTest、Board、Native Avalonia、WASM ABI、部署检查；`--native-aot` 额外发布 NativeAOT |
| `asan_job.sh` / `tsan_job.sh` / `ubsan_job.sh` | 独立 sanitizer 构建与测试 |
| `sanitizer_job.sh` | sanitizer 公共驱动（离线 vcpkg / CTP 开关 / Python preload） |
| `coverage.sh` | Clang coverage + line coverage gate |
| `clang_tidy.sh` | clang-tidy 静态分析门禁 |
| `format.py` | clang-format 批量格式化/检查 |
| `install_llvm.sh` | 在 Ubuntu CI runner 安装指定 LLVM 版本 |
| `check_component_boundaries.sh` | 校验 gw 不链接 node、node 不链接 gateway/CTP |
| `check_secrets.py` | 检查 tracked 文件中的疑似凭据 |
| `verify_deploy.sh` | systemd/部署模板静态检查 |
| `build_wasm_plugins.sh` | 构建 WASM 指标插件 |
| `publish_native_aot.sh` | 发布 NativeAOT 客户端 + 自包含指标 host/FCS 编译工具 |
| `check_wasm_plugins.mjs` | 校验 WASM 插件 ABI |
| `bench_wasm_plugins.mjs` | WASM 指标基准 |

## Live 运行与诊断

| 脚本 | 用途 |
|---|---|
| `run_live.sh` | 启动 gw/node；默认读取 `config/live.local.env` |
| `run_live_supervisor.sh` | 最小 live supervisor，按退避重启 |
| `run_web.sh` | 启动 gw/node + Vite Board |
| `run_debug.sh` | 日常调试后端：TQ + CTP，隔离 `run/debug`，端口 14340/18091 |
| `run_debug_web.sh` | 日常调试后端 + Vite Board，Web 端口 5180 |
| `live_healthcheck.sh` | `/healthz`、`/readyz`、交易阶段检查 |
| `ctp_week_preflight.sh` | 连续交易周前的只读检查 |

IPC 组在 `config/ipc/<key>.toml`，gw 用 `[gateway].ipc`、node 用
`[[accounts]].ipc` 选择；TQ MD 见 `config/shared/tq_md.toml`，TQ OTG/TqAuth 见
`config/shared/tq.toml`，由 `config/gw.toml` 的 `[include]` 引入；其中
`broker_name`（天勤元数据键 / `req_login.bid`）与可选的 `broker_id`
（前置柜台 id）不是同一个字段。

### 日常调试后端

```bash
./scripts/run_debug.sh --build          # 后端；TQ 行情 + CTP，端口 14340/18091
./scripts/run_debug_web.sh --build      # 后端 + Board，Web http://127.0.0.1:5180
```

- 默认优先读 `config/debug.local.env`，不存在时使用 `config/simnow_b.env`；
- 默认使用 SimNow **B** 账户，避免与 `run/live` 的 SimNow A soak 抢 CTP 登录；
- 运行目录为 `run/debug`，与 `run/live` 的缓存、CTP flow 完全隔离；
- 默认构建目录 `build`（用户 preset `linux-default` / `linux-dev`），可设
  `TQSDK_DEBUG_BUILD_DIR` 覆盖；
- 首次或改代码后用 `--build`，仅重启调试后端不会碰 18081 的生产 soak。

## Soak 与性能

| 脚本 | 用途 |
|---|---|
| `soak_long_job.sh` | 24h/72h 两进程 soak 包装 |
| `soak_two_process.py` | 两进程并发 REST/WS/下单/重连 soak |
| `ctp_session_soak.py` | CTP 交易时段采样，区分预期结算断线 |
| `ctp_week_soak.py` | 连续交易周编排器 |
| `ctp_daily_reconcile.py` | 每日账户/持仓/订单对账快照 |
| `ctp_daily_reconcile_loop.sh` | 长稳期间每日只读对账循环 |
| `bench_http_ws.py` | HTTP/WS 延迟与吞吐基线 |

## 验收

| 脚本 | 用途 |
|---|---|
| `simnow_acceptance.py` | 单 SimNow/CTP 账户只读/限价/撤单验收；结算/闭市自动 SKIP 写操作 |
| `test_simnow_acceptance.py` | `simnow_acceptance.py` 的 hermetic smoke test |
| `simnow_dual_acceptance.py` | 双 SimNow 账户进程级验收 |
| `ctp_trade_matrix.sh` | CTP/SimNow OPEN/CLOSE/CLOSETODAY/CLOSEYESTERDAY 交易矩阵 |
| `ctp_close_position_probe.py` | 显式减仓并验证持仓数量变化 |
| `ctp_stress_probe.py` | 部分成交、撤单竞态、资金/风控拒绝压力测试 |
| `tq_td_simnow_acceptance.py` | TQ TD + SimNow 隔离进程验收 |
| `multi_account_acceptance.py` | 双 Sim gw 多账户路由验收 |
| `ctp_recovery_test.sh` | gateway/node 重启恢复与快照一致性 |

写操作脚本默认要求显式确认，且只在 SimNow/测试账户使用：

```bash
python3 scripts/simnow_acceptance.py --orders --yes
python3 scripts/simnow_dual_acceptance.py --orders --yes --symbol DCE.v2701
```

详细流程见 [docs/SIMNOW_ACCEPTANCE.md](../docs/SIMNOW_ACCEPTANCE.md)、
[docs/SIMNOW_DUAL_ACCOUNT.md](../docs/SIMNOW_DUAL_ACCOUNT.md)。

## 策略与回测

| 脚本 | 用途 |
|---|---|
| `fetch_tq_daily.py` | 下载 KQ.i@ 十年日线数据 |
| `backtest_daily.py` | EMA60/Donchian22/ATR 正式日线回测和报告 |
| `test_backtest_daily.py` | 回测 primitives 单测 |
| `strategy_scan.py` | 4h 策略扫描 |
| `strategy_execute.py` | 评估真实合约并可选提交 TargetPosTask |

## 打包与容器

| 脚本 | 用途 |
|---|---|
| `package_release.sh` | 生成 DEB/RPM/TGZ release 产物 |
| `package_deb.py` | 不依赖 dpkg-deb 的 DEB 构建 |
| `package_rpm.sh` | 从 staging tree 构建 RPM |
| `build_container.sh` | Docker/Podman 镜像构建和 smoke |
| `package_desktop.sh` | 复制 sidecar、构建 Tauri，生成 `/opt/tqsdk-board` DEB/RPM，可选 AppImage |
| `package_plugin_templates.sh` | 生成独立可编译的 C#/F# 指标/策略插件模板 zip（release assets） |
| `check_desktop.sh` | Rust 扩展 host/Tauri 单测、clippy、Board typecheck、字体检查 |
| `../board/scripts/prepare-fonts.sh` | 生成 Roboto + SimSun WOFF2 子集 |

## 历史归档

| 脚本 | 用途 |
|---|---|
| `archive_backfill_all.sh` | 首次全量 K 线回填（可中断续跑） |
| `archive_priority_backfill.sh` | 优先回填主连与指数合约，复用已有 DB |
| `archive_wait_tq_then_backfill.sh` | 等待 TQ 历史 MD 可用后自动启动优先 backfill |
| `setup_archive_proxy_pool.py` | 从 v2rayN profile 生成多端口本地代理池配置（凭据写 0600 文件，不提交） |
| `archive_proxy_pool.sh` | 启动/停止/检查 archive 专用 sing-box 代理池 |
| `archive_daily.sh` | 夜盘后更新最新 K 线并派生 1M/10m/3M/12M |
| `archive_ticks_service.sh` | 仅用 `-c config` 启动 `tqsdk-archived`；tick/update 由 TOML 和 service/job 控制 |
| `archive_cli_lib.sh` | 归档脚本共用的 `tqsdk-archive-cli` 提交/等待任务函数 |

配合 `config/archive.toml` 和 `deploy/systemd/tqsdk-archived.service / tqsdk-archive-daily.service` 使用。

## 约定

- 不在脚本提交真实账号、密码、token；
- 写操作必须 `--yes`，优先使用隔离端口/flow 路径；
- 长稳和真实 CTP 的结论写入 `artifacts/`，不写回脚本注释；
- 删除或替换脚本时同步更新本文件和 `docs/README.md`。


## TQSDK Board UI 验收

- `web_ui_acceptance.sh`：连接已有 node，启动隔离 Vite，执行只读 UI smoke，
  保存截图、视频和 `result.json`；
- `web_ui_acceptance_loop.sh`：按间隔循环上述验收，用于真实 node 长跑观察。

## Native AOT

```bash
./scripts/publish_native_aot.sh linux-x64 artifacts/native-aot/linux-x64
./artifacts/native-aot/linux-x64/TqSdk.Desktop
```

- `TqSdk.Desktop` 为自包含 NativeAOT ELF，不依赖目标机安装 .NET 运行时。
- `host/TqSdk.IndicatorHost` 是自包含 JIT 进程，用于加载 F# 指标插件；
  `host/compiler/TqSdk.Indicator.Compiler` 只在导入源码时启动。
- 字体（Roboto/Noto CJK）已嵌入 `TqSdk.Desktop` 程序集，AOT 包无需额外复制。
- 完整 bundle 约 386MB，主要来自指标 host/compiler 的 .NET/FCS 运行时。
- 发布配置位于 `board/native/src/TqSdk.Desktop/TqSdk.Desktop.csproj`
  （`TqSdkAot=true` 时启用 `PublishAot`、完整反射元数据和 JSON source-gen 路径）。
