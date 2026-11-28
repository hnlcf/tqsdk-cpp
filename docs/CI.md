# CI 与 Sanitizer

## 1. 本地回归门禁

```bash
./scripts/ci_local.sh
```

顺序：

1. 格式检查，构建 `tqsdk_tests` / `tqsdk-gw` / `tqsdk-node` / `tqsdk_backtest`；
   SQL 由 `sql/` 在构建时生成 C++/C# 常量，需要 Python 3；
2. CTest 全量；
3. Web `pnpm typecheck`、`pnpm test`、`pnpm build`；
4. Native Avalonia：`dotnet restore`、`dotnet format --verify-no-changes`、
   Release 构建与常规测试（198 项门禁）；
5. `node scripts/check_wasm_plugins.mjs`；
6. `./scripts/verify_deploy.sh`。

Native 检查默认启用，需要 .NET SDK 10；无 .NET 环境可显式跳过：

```bash
./scripts/ci_local.sh --no-native
./scripts/ci_local.sh --native-aot   # 额外发布 linux-x64 NativeAOT
```

可选：

```bash
./scripts/ci_local.sh --asan
./scripts/ci_local.sh --tsan
./scripts/ci_local.sh --ubsan
./scripts/ci_local.sh --e2e
```

## 2. Sanitizer

```bash
./scripts/asan_job.sh
./scripts/tsan_job.sh
./scripts/ubsan_job.sh
```

默认输出：

```text
artifacts/asan/asan.log
artifacts/tsan/tsan.log
artifacts/ubsan/ubsan.log
```

可用 `TQSDK_ASAN_BUILD_DIR` / `TQSDK_TSAN_BUILD_DIR` /
`TQSDK_UBSAN_BUILD_DIR` 覆盖构建目录。sanitizer 构建使用独立目录，不污染
`build-ui`。

## 3. 当前本地结果

- CTest：440 项无失败（438 通过，2 项 TqMdNetwork 网络测试按环境跳过）；
- 新增进程级 `GatewayProcessShutdown`、TLS/mTLS 矩阵、auth service RPC、MessagePack Gateway、TQ MD reconnect、配置集成/负向测试；tick 查询覆盖交易所分区裁剪、
  最新 shard 快查和旧 symbol 全分区回退；K 线历史分页覆盖
  `md_history` service、TQ 独立历史窗口、HTTP `before/limit` 与 SQLite `load_before`；
  K 线 diff 合并新增乱序/分片帧回归（`KQ.m@DCE.m` 1d 空洞）；
- ASan / TSan / UBSan：`scripts/*_job.sh` 支持 `TQSDK_SANITIZER_CTP=OFF`
  的 CI 构建、离线复用
  `TQSDK_VCPKG_INSTALLED_DIR`，自动构建 gateway/node/backtest，并在 PythonTests
  前自动 preload sanitizer runtime；PythonTests 在 ASan 下关闭 LeakSanitizer
  （CPython 自身进程级对象会误报），C++ 测试仍保留 leak 检查；
- ASan / UBSan 本轮：C++ 440/440 + PythonTests 1/1；
- TSan 本轮最终全量：C++ 440/440 + PythonTests 1/1；`GatewayProcessShutdown` /
  `CrossHostTls` 属环境敏感的进程级用例，全量首跑出现过 gateway/node HTTP 端口
  30 秒超时，单独重跑和最终全量均通过；UDS tick server 的 acceptor 跨线程 close
  竞争已修复；新增的 `ArchiveTickSink`（HTTP/UDS）、`ArchiveTickWriter` compact、
  `JobStore` SQLite 恢复/迁移/关机保留 queued job、archive 独立 signal 线程停止路径、
  `HistoryRouter` 熔断、`MarketDataSession` 行情消费路径均通过 TSan；
- Coverage：`./scripts/coverage.sh` 当前 line coverage 77.76%（默认门禁 70%）；
- Format：本地按 clang-format 23 执行 `python3 scripts/format.py -c`；CI 的
  clang-format 21 与 23 存在格式差异，因此 CI 仅做 advisory 检查，不阻塞构建；
- Static analysis：CI 使用 `clang-tidy-21` 执行 `./scripts/clang_tidy.sh`，当前全部 `src/apps` 通过；
- `ConfigPublishRegression` 校验 install 配置、run_live/soak/multi-account 生成配置。
- Python：21/21；
- Board：typecheck/build 通过；Playwright E2E 15 项（含实时行情模拟、HiDPI、窄窗口、
  布局菜单、右栏/交易面板高度拖动持久化、T 型报价逐行对齐、算法下单弹窗、期权联动回归、
  左拖历史分页并断言 200→500 根与 `before/limit` 请求、稀疏行情字段合并、
  K 线 pane/图例拖动、下单音效/异步拒单气泡、三张交易表排序/排序持久化、
  持仓线标签稳定 DOM 与固定行高）；Vitest 101 项；
- Native Avalonia：198 项常规门禁通过；另有 2 项性能用例为 advisory（并行/CI runner 负载下可能抖动，单独运行通过）；`dotnet format --verify-no-changes` 与 linux-x64 NativeAOT 发布通过；
- Rust：`cargo test --workspace`、`cargo clippy --workspace --all-targets -- -D warnings`；
- Desktop：`./scripts/check_desktop.sh`（扩展 host/Tauri 单测、clippy、Board typecheck、字体）；有 WebKitGTK 的 runner 可执行 `package_desktop.sh` 生成 DEB/RPM/AppImage；
- 本地 Clang 与 GCC 构建均通过；
- `check_secrets.py`：PASS。

远程 CI 结果以 GitHub Actions 实际运行状态为准。

## 4. GitHub Actions

`.github/workflows/ci.yml`：

- `native`：Linux .NET 10 Release 单测、性能 advisory、NativeAOT；
- `native-windows`：Windows runner 上的 SQL 生成、Release 单测和 Named Pipe 指标 host 回归；

- `cpp`：格式、Ubuntu 24.04 + GCC 14 + LLVM 21 工具链 + vcpkg 核心依赖、CTest；
- `cpp-tidy`：`needs: cpp`，只做 configure 取 `compile_commands.json`，再并行跑 clang-tidy-21
  （`TQSDK_TIDY_JOBS`，按文件并行、日志按原顺序合并）；从 `cpp` 关键路径上挪走约 25 分钟；
- `sanitizer`：LLVM 21 ASan 独立构建，全量 C++ 测试和 PythonTests；
- `python`：uv sync、策略注册表和 Python 绑定测试；
- `web`：Board `pnpm typecheck/test/build` + WASM ABI 检查；
- `native`：.NET 10 + Avalonia；`dotnet restore`、format、Release 构建、常规测试（含 TIP1/清单/策略输入的确定性 fuzz，性能用例 advisory）、linux-x64 NativeAOT 发布；
- `desktop`：Rust host/Tauri 单测与 clippy；Linux 安装 WebKitGTK 4.1 后构建。

GCC 14 直接提供 C++23 `std::expected`，避免旧 clang/libstdc++ 组合的兼容问题。
CI 不安装 Qt 依赖；Qt UI 不属于当前前端路线，原生前端使用 Avalonia（.NET + Skia）。

vcpkg 依赖改用文件系统二进制缓存（`VCPKG_BINARY_SOURCES=clear;default,readwrite`，
落在 `~/.cache/vcpkg/archives`），再由 `actions/cache` 以
`vcpkg-bin-<os>-<gcc14|clang21>-<hash(ci/vcpkg.json)>` 持久化。历史上用的
`x-gha` 后端已被 vcpkg 移除，等于没有缓存：每次运行都要从源码重编 72 个端口，
既超时又耗尽 runner 磁盘。配置完成后会删除 `vcpkg_installed/vcpkg/blds`
（旧版本叫 `buildtrees`）和 `packages`，但保留 `archives` 供缓存回写。
`release.yml` 的 `backend` job 复用同一个 key 前缀，tag 构建可直接命中 main
分支已生成的缓存。缓存里还包含 `~/.cache/vcpkg/registries` 和
`build/vcpkg_installed` / `build-asan/vcpkg_installed`：命中后 configure 从
55 分钟降到约 20 秒（实测 release backend 冷缓存 55 分钟 → `Configure C++ runtime` 21 秒）。

`ci/vcpkg.json` 用 `builtin-baseline` 固定端口版本，工作流里的 vcpkg 克隆也改成
`git init` + `git fetch --depth 1 origin "$VCPKG_COMMIT"` + `checkout --detach
FETCH_HEAD`，与 baseline 指向同一个提交（当前 `ba33ef1a`）。这样 runner 自带的
vcpkg 版本、注册表 registry 和端口版本都不会在两次运行之间漂移；升级依赖时
需要同时改 baseline、`VCPKG_COMMIT` 和缓存 key（key 已包含
`hash(ci/vcpkg.json)`，改 manifest 会自动换缓存）。

CI 另外用 ccache 做增量编译（`CCACHE_DIR=$GITHUB_WORKSPACE/.ccache`，
`key: ccache-<os>-<gcc14|clang21>-<sha>` + `restore-keys` 回退到最近一次）。ccache
无法复用使用 PCH 的目标文件（`Could not use precompiled header`），所以 CI 传
`-DCMAKE_DISABLE_PRECOMPILE_HEADERS=ON`；`CMakeLists.txt` 的 `tqsdk_pch()` 在这种情况下
用 `-include` 强制包含同一份 pch 头，保证依赖 PCH 隐式包含 gtest 的测试源码继续编译。
本地构建不受影响（仍然启用 PCH）。

`ci.yml` 顶层带 `concurrency: ci-${{ github.ref }}` + `cancel-in-progress: true`，
新推送会取消同一 ref 的旧运行，避免几十个 40-90 分钟的旧 job 白跑。

## 5. 短 soak、Fuzz 与多账户

短 soak：

```bash
python3 scripts/soak_two_process.py \
  --duration 60 \
  --reconnect-interval 10 \
  --order-interval 1 \
  --load-threads 2 \
  --gw-bin ./build-ui/tqsdk-gw \
  --node-bin ./build-ui/tqsdk-node \
  --out artifacts/soak_short/soak.csv
```

Fuzz：

- `tests/ipc/protocol_fuzz_test.cpp`
- `tests/serve/ws_fuzz_test.cpp`

两者在普通 CTest 和 sanitizer 构建中执行。

多账户进程级测试：

```bash
./scripts/multi_account_acceptance.py --bin-dir build-ui
```

长稳和 CTP 交易时段 soak 见 [SOAK_PERF.md](SOAK_PERF.md)；真实 CTP 验收见
[SIMNOW_ACCEPTANCE.md](SIMNOW_ACCEPTANCE.md)。

## 6. 边界

- CI 脚本不包含凭据；真实 SimNow/CTP 测试使用本地 `run/live` 配置；
- Playwright 使用系统 Chrome（`TQSDK_CHROME_PATH` 可覆盖），`--e2e` 需要 node
  18081 已启动；测试只读，不下单；
- 24h/72h 必须使用带 `tqsdk-soak` 标签的 self-hosted runner，短 soak 不能替代；
- 版本由 CMake 注入，`tqsdk-node --version` 和 `/healthz` 可确认构建版本。


## Release workflow

`release.yml` 由 `v*` tag 触发，拆成 `backend`、`native-linux`、
`native-windows` 和 `publish` 四个 job。前三个分别产出 C++/Web/桌面包、
Linux NativeAOT 包和 Windows NativeAOT zip；`publish` 等待全部成功后在
同一 tag 下生成 GitHub Release 和 `SHA256SUMS`。
