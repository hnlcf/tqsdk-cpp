# TQSDK Board Desktop

Tauri 2 shell for `board/apps/web`. It can supervise local C++ sidecars or
connect to a remote `tqsdk-node` without starting any local process.

## 开发

```bash
# 在仓库根目录
pnpm --dir board install
pnpm --dir board desktop:dev

# 类型/Rust 检查
pnpm --dir board desktop:check
(cd board/apps/desktop && cargo test --workspace && cargo clippy --workspace --all-targets -- -D warnings)
```

## 打包

```bash
# 先构建 C++ sidecar；默认 deb/rpm
./scripts/package_desktop.sh --build-dir build-ui

# 额外生成 AppImage
./scripts/package_desktop.sh --build-dir build-ui --formats deb,rpm,appimage
```

输出：

```text
dist/tqsdk-board_<version>_amd64.deb
dist/tqsdk-board-<version>-1.x86_64.rpm
dist/tqsdk-board-<version>-x86_64.AppImage
```

AppImage 需要 `appimagetool`；脚本会查找 `TQSDK_APPIMAGETOOL`、
仓库根目录/`tools/` 下的 `appimagetool-<arch>.AppImage` 或 `PATH`。

安装布局：

```text
/opt/tqsdk-board/bin/tqsdk-board
/opt/tqsdk-board/lib/tqsdk-board/resources/{config,bin,extensions}
/usr/bin/tqsdk-board -> /opt/tqsdk-board/bin/tqsdk-board
/usr/share/applications/tqsdk-board.desktop
```

Tauri 的 Linux 资源目录是 `exe_dir/../lib/<productName>`；`productName` 固定为
`tqsdk-board`，因此资源目录没有空格。

## 连接模式

本地 sidecar：

- supervisor 启动 `tqsdk-gw` + `tqsdk-node`；
- 每次启动生成 32 字节随机 token；
- 初始化脚本注入 `{mode:"local", api_base, token, runtime}`；
- REST 经 Rust `desktop_http` bridge，WS 直连 loopback。

远端 node：

```bash
TQSDK_NODE_URL=http://node-host:18081 \
TQSDK_NODE_TOKEN='<token>' \
/opt/tqsdk-board/bin/tqsdk-board
```

也可以写 `<app-data>/connection.json`：

```json
{
  "mode": "remote",
  "api_base": "http://node-host:18081",
  "token_env": "TQSDK_REMOTE_TOKEN"
}
```

或使用 UI 顶栏「节点」。保存后写入 `connection.json` 并重启运行时，下次启动
不会启动本地 sidecar。REST bridge 只允许已注册的 node origin。

## 配置目录

- sidecar 默认配置：`src-tauri/resources/config/{gw,node}.toml`；
- 外部 live 配置：`TQSDK_DESKTOP_CONFIG_DIR=/path/to/dir`；
- 可执行文件覆盖：`TQSDK_GW_BIN` / `TQSDK_NODE_BIN`；
- 应用数据：`~/.local/share/com.tqsdk.board/`（日志、`connection.json`、
  用户扩展、诊断）；
- 资源兜底顺序：`resources/bin`、应用数据 `bin/`、环境变量。

详细说明：

- [../../docs/DESKTOP.md](../../docs/DESKTOP.md)
- [../../docs/DATA_FLOW.md](../../docs/DATA_FLOW.md)
- [../../docs/EXTENSIONS.md](../../docs/EXTENSIONS.md)
