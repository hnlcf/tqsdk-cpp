# TQSDK Board

TQSDK Board 是独立的期货/期权工作站前端，只通过 node 的 REST + WebSocket
访问数据，不链接 C++ 核心库。一个仓库内同时包含 Web UI、Tauri 桌面壳、指标
WASM 插件和 Rust 扩展宿主。

## 目录

```text
board/
├── apps/
│   ├── web/                  # tqsdk-board：SolidJS + Vite 前端
│   └── desktop/              # tqsdk-board-desktop：Tauri 2 桌面壳
├── extensions/
│   ├── indicator-sdk/        # 浏览器 TQW1 指标 SDK
│   ├── plugins/              # 11 个内置指标插件
│   └── host/                 # Rust wasmtime host / CLI / strategy SDK
├── scripts/                  # 插件构建、字体生成、真实 UI 验收
├── docs/
│   ├── FRONTEND.md            # 功能、构建、配置
│   ├── DATA_FLOW.md           # REST/WS/Rust bridge 数据路径（含图）
│   ├── DESKTOP.md             # 桌面壳和本地/远端 node
│   ├── INDICATORS.md          # 自定义指标 ABI
│   └── EXTENSIONS.md          # TQW1/TQW2、wasmtime 沙箱
├── package.json               # pnpm workspace 根
└── pnpm-workspace.yaml
```

## 快速开始

```bash
# 依赖（仓库根目录执行）
pnpm --dir board install

# 浏览器开发：默认 /api 代理到 127.0.0.1:18081
pnpm --dir board dev

# 换 node
VITE_PROXY_TARGET=http://127.0.0.1:18082 pnpm --dir board dev

# 检查
pnpm --dir board typecheck
pnpm --dir board test
pnpm --dir board build

# 桌面开发 / 构建
pnpm --dir board desktop:dev
pnpm --dir board desktop:build
```

桌面端如果要连接另一台机器的 node，按以下任一方式配置：

```bash
TQSDK_NODE_URL=http://192.168.1.20:18081 \
TQSDK_NODE_TOKEN='<token>' \
pnpm --dir board desktop:dev
```

或在运行中的 Board 顶栏点击「节点」，填写地址和 token，保存后会自动写入
桌面 `connection.json` 并重启运行时。浏览器模式则把配置保存到当前浏览器
`localStorage`。

## 字体

UI 使用 Roboto（Apache-2.0）+ SimSun 子集。SimSun 是专有字体，详见
`apps/web/public/fonts/README.md` 和 `docs/FRONTEND.md`。重新生成：

```bash
TQSDK_SIMSUN_SOURCE=/path/to/simsun.ttc ./board/scripts/prepare-fonts.sh
```

## 文档入口

- [docs/FRONTEND.md](docs/FRONTEND.md)
- [docs/DATA_FLOW.md](docs/DATA_FLOW.md)
- [docs/DESKTOP.md](docs/DESKTOP.md)
- [docs/INDICATORS.md](docs/INDICATORS.md)
- [docs/EXTENSIONS.md](docs/EXTENSIONS.md)
- 系统级快速开始：[../docs/START_HERE.md](../docs/START_HERE.md)
