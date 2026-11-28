# DEB / RPM / TGZ 打包发布

服务器包和桌面包使用两个独立根目录：

```text
/opt/tqsdk-cpp       C++ 运行时、库、头文件、文档
/opt/tqsdk-board     Web 静态资源和 Tauri 桌面程序
```

这样 gw/node 可以单独升级，Board 也可以单独替换；桌面包不会把 C++ 运行时
污染到 `/usr`。

## 1. 包与目录

### 1.1 服务器包

| 包 | 内容 |
|---|---|
| `tqsdk` | gw/node 二进制、systemd、配置模板、`/opt/tqsdk-board/web`、`/opt/tqsdk-board/docs` |
| `tqsdk-libs` | `/opt/tqsdk-cpp/lib` 共享库 + CTP runtime |
| `tqsdk-dev` / `tqsdk-devel` | `/opt/tqsdk-cpp/include`、`/opt/tqsdk-cpp/lib/cmake` |

```text
/opt/tqsdk-cpp/
  bin/tqsdk-gw
  bin/tqsdk-node
  lib/libtqsdk_*.so*
  lib/libthost*.so*
  lib/cmake/tqsdk/
  include/tqsdk/
  include/Thost*.h
  share/doc/tqsdk/
  share/examples/{caddy,nginx}/
  share/tqsdk/config/          # CMake 安装的示例
  share/tqsdk/python/          # Python 适配器
/opt/tqsdk-board/
  web/                         # SolidJS 静态站点 + 字体 + WASM 插件
  docs/                        # Board 文档
/usr/lib/systemd/system/tqsdk-{gw,node}.service
/usr/lib/systemd/system/tqsdk.target
/etc/tqsdk/
  gw.toml.example
  node.toml.example
  shared/*.toml
  ipc/*.toml
  tqsdk.env.example
```

运行时通过 `RUNPATH=$ORIGIN/../lib` 找到
`/opt/tqsdk-cpp/lib`，systemd 还会显式设置
`LD_LIBRARY_PATH=/opt/tqsdk-cpp/lib`。

### 1.2 桌面包

| 包 | 内容 |
|---|---|
| `tqsdk-board`（deb/rpm/AppImage） | Tauri 二进制、sidecar 资源、desktop entry；AppImage 免安装但有 GTK/WebKitGTK 运行时依赖 |

```text
/opt/tqsdk-board/bin/tqsdk-board
/opt/tqsdk-board/lib/tqsdk-board/resources/
  bin/{tqsdk-gw,tqsdk-node,libtqsdk_*.so,libthost*.so}
  config/{gw,node}.toml
  extensions/ema6/
/usr/bin/tqsdk-board -> /opt/tqsdk-board/bin/tqsdk-board
/usr/share/applications/tqsdk-board.desktop
/usr/share/icons/hicolor/128x128/apps/tqsdk-board.png
```

Tauri 在 Linux 上用 `exe_dir/../lib/<productName>` 找资源目录。
`productName = tqsdk-board`，因此资源路径没有空格。

## 2. 构建依赖

```text
cmake >= 3.20
ninja
clang++ / g++
vcpkg（VCPKG_ROOT）
pnpm / Node.js >= 22
python3 + tar + ar
rpm-build（生成 RPM）
WebKitGTK 4.1 + GTK3（生成桌面包）
appimagetool（生成 AppImage，可选）
```

DEB 由 `scripts/package_deb.py` 生成，不要求 `dpkg-deb`。
RPM 需要 `rpmbuild`；AppImage 需要 appimagetool。

## 3. 构建服务器包

```bash
export VCPKG_ROOT=/path/to/vcpkg

# 默认 deb+rpm+tgz+container
./scripts/package_release.sh

# 只生成指定格式
./scripts/package_release.sh --formats deb,rpm,tgz
./scripts/package_release.sh --formats tgz

# 复用已有 C++ build 和 Web dist
./scripts/package_release.sh --skip-build --skip-web
```

脚本步骤：

1. 配置/构建 `build-package/`；
2. `pnpm --dir board install --frozen-lockfile`（如需要）；
3. `VITE_API_BASE=/api pnpm --dir board build`；
4. `cmake --install --prefix /opt/tqsdk-cpp`；
5. 复制前端到 `/opt/tqsdk-board/web`；
6. 复制 systemd、配置、代理示例和文档；
7. 拆分 runtime/app/libs/dev；
8. 生成 DEB/RPM/TGZ，必要时生成容器镜像和 Python wheel。

输出：

```text
dist/
  tqsdk_0.4.1_amd64.deb
  tqsdk-libs_0.4.1_amd64.deb
  tqsdk-dev_0.4.1_amd64.deb
  tqsdk-0.4.1-1.x86_64.rpm
  tqsdk-libs-0.4.1-1.x86_64.rpm
  tqsdk-devel-0.4.1-1.x86_64.rpm
  tqsdk-0.4.1-linux-x86_64.tar.gz
  tqsdk-libs-0.4.1-linux-x86_64.tar.gz
  tqsdk-dev-0.4.1-linux-x86_64.tar.gz
  tqsdk-image-0.4.1-x86_64.tar.gz     # 可选
  tqsdk_py-0.4.1-py3-none-any.whl     # 可选
  tqsdk-0.4.1.files.txt
  SHA256SUMS
  stage/tqsdk-0.4.1/
```

## 4. 构建桌面包

```bash
# 先构建 C++ sidecar（或使用已有 build 目录）
cmake --preset ui-dev
cmake --build --preset ui-dev --target tqsdk-gw tqsdk-node

# 复制 sidecar + 构建 Tauri + 组装 /opt/tqsdk-board（默认 deb/rpm）
./scripts/package_desktop.sh --build-dir build-ui

# 同时生成 AppImage
./scripts/package_desktop.sh --build-dir build-ui --formats deb,rpm,appimage
```

输出：

```text
dist/stage/tqsdk-board-desktop-0.4.2/
dist/stage/tqsdk-board-appimage-0.4.2/       # AppDir
dist/tqsdk-board_0.4.2_amd64.deb
dist/tqsdk-board-0.4.2-1.x86_64.rpm
dist/tqsdk-board-0.4.2-x86_64.AppImage
dist/tqsdk-board-desktop-0.4.2.SHA256SUMS
```

AppImage 需要 appimagetool。脚本依次查找
`TQSDK_APPIMAGETOOL`、仓库根目录/`tools/` 下的
`appimagetool-<arch>.AppImage`，最后查 `PATH`。AppImage 工具的
`--appimage-extract-and-run` 会被自动使用，因此构建机不需要 FUSE。

```bash
# 例如用户已把官方工具放在仓库根目录
./scripts/package_desktop.sh \
  --build-dir build-ui \
  --formats appimage \
  --version 0.4.2
```

AppDir 内部布局：

```text
tqsdk-board.desktop
tqsdk-board.png
AppRun
usr/bin/tqsdk-board
usr/lib/tqsdk-board/resources/{config,bin,extensions}
```

`resources/bin` 会保留 `.so -> .so.0 -> .so.X.Y.Z` 的符号链接层级；每次打包
先清理上一轮遗留的 sidecar/库副本，因此 DEB、RPM 和 AppImage 不会把同一份
ELF 重复打包三次。

AppImage 运行：

```bash
chmod +x dist/tqsdk-board-0.4.2-x86_64.AppImage
./dist/tqsdk-board-0.4.2-x86_64.AppImage

# 无 FUSE 的容器/CI
./dist/tqsdk-board-0.4.2-x86_64.AppImage --appimage-extract-and-run
```

AppImage 只打包 Board 二进制、sidecar 和资源，不内置 GTK/WebKitGTK；
目标机仍需安装与 DEB/RPM 相同的 WebKitGTK 4.1/GTK3 运行库。

跳过 Tauri 编译，只重打已有二进制：

```bash
TQSDK_SKIP_TAURI_BUILD=1 ./scripts/package_desktop.sh --build-dir build-ui --formats deb,rpm,appimage
```

## 5. 安装

Debian/Ubuntu：

```bash
sudo dpkg -i dist/tqsdk-libs_0.4.1_amd64.deb \
             dist/tqsdk_0.4.1_amd64.deb
sudo dpkg -i dist/tqsdk-dev_0.4.1_amd64.deb   # 可选
```

Fedora/RHEL：

```bash
sudo rpm -Uvh dist/tqsdk-libs-0.4.1-1.x86_64.rpm \
             dist/tqsdk-0.4.1-1.x86_64.rpm
sudo rpm -Uvh dist/tqsdk-devel-0.4.1-1.x86_64.rpm  # 可选
```

桌面：

```bash
sudo dpkg -i dist/tqsdk-board_0.4.2_amd64.deb
# 或
sudo rpm -Uvh dist/tqsdk-board-0.4.2-1.x86_64.rpm
```

然后：

```bash
sudoedit /etc/tqsdk/tqsdk.env
sudoedit /etc/tqsdk/gw.toml
sudoedit /etc/tqsdk/node.toml
sudo systemctl enable --now tqsdk.target
systemctl status tqsdk-gw tqsdk-node
curl -s http://127.0.0.1:18081/readyz
```

静态站点由 Caddy/nginx 指向 `/opt/tqsdk-board/web`；
`/api` 反向代理到 node。示例见
`/opt/tqsdk-cpp/share/examples/{caddy,nginx}`。

## 6. 验证

```bash
# 查看 DEB 控制信息（无需安装 dpkg-deb）
cd /tmp && rm -rf deb-inspect && mkdir deb-inspect && cd deb-inspect
ar x /path/to/tqsdk_0.4.1_amd64.deb
tar -xOzf control.tar.gz ./control
tar -tzf data.tar.gz | grep /opt/tqsdk

# RPM
rpm -qpR dist/tqsdk-0.4.1-1.x86_64.rpm
rpm -qpl dist/tqsdk-0.4.1-1.x86_64.rpm | head

# 安装树 RPATH（应包含 $ORIGIN/../lib）
readelf -d dist/stage/tqsdk-0.4.1/opt/tqsdk-cpp/bin/tqsdk-node | grep RUNPATH

# systemd/Caddy 静态检查
./scripts/verify_deploy.sh
```

本仓库已实际验证：

- `tqsdk_0.4.1_amd64.deb` 安装树包含 `/opt/tqsdk-cpp/bin`、`/opt/tqsdk-board/web`；
- `tqsdk-0.4.1-1.x86_64.rpm`、`tqsdk-devel`、`tqsdk-libs` 的 `rpm -qlp`
  路径正确；
- `tqsdk-board_0.4.2_amd64.deb` 和
  `tqsdk-board-0.4.2-1.x86_64.rpm` 安装到 `/opt/tqsdk-board`；
- `tqsdk-board-0.4.2-x86_64.AppImage` 的 AppDir 内含
  `usr/bin/tqsdk-board`、`usr/lib/tqsdk-board/resources`、`AppRun` 和桌面文件；
- 前端字体和 WASM 插件已进入 `/opt/tqsdk-board/web`。

## 7. 发布

```bash
(cd dist && sha256sum -c SHA256SUMS)
gh release create v0.4.1 \
  dist/tqsdk_0.4.1_amd64.deb dist/tqsdk-libs_0.4.1_amd64.deb dist/tqsdk-dev_0.4.1_amd64.deb \
  dist/tqsdk-0.4.1-1.x86_64.rpm dist/tqsdk-libs-0.4.1-1.x86_64.rpm dist/tqsdk-devel-0.4.1-1.x86_64.rpm \
  dist/tqsdk-0.4.1-linux-x86_64.tar.gz \
  dist/tqsdk-libs-0.4.1-linux-x86_64.tar.gz \
  dist/tqsdk-dev-0.4.1-linux-x86_64.tar.gz \
  dist/SHA256SUMS --title "TQSDK 0.4.1" --notes "release"
```

正式 apt/yum 仓库还需要：

- 对包做 GPG 签名（`dpkg-sig`/`rpm --addsign`）；
- 生成 apt `Packages/Release` 或 yum `repodata`；
- HTTPS 仓库和客户端公钥安装；
- 保留每次 release 的 `SHA256SUMS` 和构建日志。

## 8. 注意事项

- `VITE_API_TOKEN` 如果参与构建，会嵌入前端静态资源；仅限受控部署；
- runtime/libs/dev 已拆分，runtime 不包含头文件/CMake；
- RPM 开发包名为 `tqsdk-devel`，DEB/TGZ 为 `tqsdk-dev`；
- 桌面包 RPM 的 `%__brp_check_rpaths` 被关闭：随包 sidecar 来自
  Release build，带有构建目录 RPATH；运行时由 supervisor 设置
  `LD_LIBRARY_PATH`。后续应在 C++ release 构建中统一改为 `$ORIGIN`；
- `.deb`/`.rpm`/AppImage 未签名；正式发布应在 CI 中签名或发布校验和；
- DEB postinst 会创建系统用户，容器/无 systemd 环境需手动启动；
- AppImage 需要构建机有 appimagetool；脚本使用
  `--appimage-extract-and-run`，不要求构建机启用 FUSE。

## 9. Tag 触发的 GitHub Release Action

`.github/workflows/release.yml` 在推送 `v*` tag 时执行：

1. 安装 CMake/Ninja/clang/uv/pnpm/rpm、WebKitGTK/Tauri 依赖和 Rust 工具链；
2. vcpkg 构建 `tqsdk-gw`、`tqsdk-node`、`tqsdk_backtest`；
3. `pnpm --dir board install` + `board` 构建；
4. 跑 Python tests；
5. 调用 `scripts/package_release.sh` 生成 DEB/RPM/TGZ、image archive、wheel；
6. 下载 appimagetool，调用 `scripts/package_desktop.sh` 生成桌面 DEB/RPM/AppImage；
7. 校验服务端和桌面端两个 `SHA256SUMS`；
8. `templates` job 生成并构建校验 C#/F# 指标/策略插件模板；
9. 用 `softprops/action-gh-release` 上传到该 tag 的 Release。

```bash
git tag -a v0.4.1 -m "TQSDK 0.4.1"
git push origin v0.4.1
```

预发布 tag（如 `v0.4.2-rc1`）同样可以打包：deb/rpm 不允许上游版本号带 `-`，
脚本会按各自规范改写，排序仍早于正式版：

| 目标 | 版本写法 |
| --- | --- |
| deb | `0.4.2~rc1-1`（`tqsdk_0.4.2~rc1_amd64.deb`） |
| rpm | `Version: 0.4.2` + `Release: 0.rc1`（`tqsdk-0.4.2-0.rc1.x86_64.rpm`） |
| wheel | `0.4.2rc1`（PEP 440，`tqsdk_py-0.4.2rc1-py3-none-any.whl`） |
| tar.gz / AppImage / 容器 tag | 保留 `0.4.2-rc1` |
| deb 文件名 | `tqsdk_0.4.2.rc1_amd64.deb`（控制字段仍是 `0.4.2~rc1-1`） |

deb 文件名里的 `~` 会写成 `.`：GitHub Release 会把资产名中的 `~` 替换成 `.`，
保留 `~` 会让下载后的 `sha256sum -c SHA256SUMS` 找不到文件。`Version` 字段仍然
用 `~`，保证 dpkg 排序上 `0.4.2~rc1 < 0.4.2`。

wheel 由 tag 版本构建（脚本在临时目录改写 `pyproject.toml`），仓库里的
`pyproject.toml` 仍保留上一次正式版版本号。

桌面包也可由有 WebKitGTK 的机器独立执行 `scripts/package_desktop.sh` 生成，
不依赖 release 工作流。


## Native Avalonia AOT 包

`scripts/publish_native_aot.sh <rid> <dir>` 产出自包含客户端、指标 host、
F# 编译器和策略 host。它可用 `scripts/package_native.sh` 打成 tar/deb/rpm：

```bash
./scripts/publish_native_aot.sh linux-x64 /tmp/tqsdk-aot
./scripts/package_native.sh --aot-dir /tmp/tqsdk-aot --version 0.5.0 \
    --formats tar,deb,rpm --output-dir dist-native
```

安装布局为 `/opt/tqsdk-native`，附带 `tqsdk-native.desktop`。deb 需要
`dpkg-deb`，rpm 需要 `rpmbuild`；缺失工具时该格式明确失败。打包阶段会
递归删除 `.pdb`/`.dbg` 调试符号，只保留可执行文件和运行时依赖。


## Windows 原生客户端

```powershell
./scripts/publish_native_aot.ps1 -Rid win-x64 -Out artifacts/native-aot/win-x64
./scripts/package_native.ps1 -AotDir artifacts/native-aot/win-x64 `
    -Version 0.5.0 -OutputDir dist-native
```

输出 `tqsdk-native-<version>-win-x64.zip`，包含 NativeAOT 客户端和独立的
indicator host、compiler、strategy host（含 F# 策略所需的 `FSharp.Core.dll`）。

## 插件模板

`scripts/package_plugin_templates.sh --version <ver> --output-dir dist-templates`
生成四个**独立可编译**的模板：编写时把 `TqSdk.*.Contracts` 复制进模板并重写
`ProjectReference`，用户不需要下载整个仓库。

| 文件 | 内容 |
|---|---|
| `tqsdk-indicator-csharp-template-<ver>.zip` | C# 指标工程 + 精简的 `TqSdk.Indicator.Contracts`（仅插件接口/DTO） |
| `tqsdk-indicator-fsharp-template-<ver>.zip` | F# 指标脚本（`IndicatorTemplate.fs`、`MultiEma.fs`） |
| `tqsdk-strategy-csharp-template-<ver>.zip` | C# 策略工程 + `TqSdk.Strategy.Contracts` |
| `tqsdk-strategy-fsharp-template-<ver>.zip` | F# 策略工程 + `TqSdk.Strategy.Contracts` |

`release.yml` 的 `templates` job 会解压并 `dotnet build` 三个工程模板，确认
脱离仓库也能编译，然后上传 `release-templates` artifact；`publish` job 会把
四个 zip 一并放入对应 tag 的 Release 资产。

## Release 自动发布

`.github/workflows/release.yml` 在 `v*` tag 推送时并行构建：

- C++ 后端 DEB/RPM/TGZ/容器/Python wheel；
- Board Tauri DEB/RPM/AppImage；
- Linux x64 NativeAOT 客户端 tar/deb/rpm；
- Windows x64 NativeAOT 客户端 zip；
- C#/F# 指标/策略插件模板 zip。

最终 `publish` job 下载全部 artifact、生成总 `SHA256SUMS`，并上传到对应
GitHub Release tag。
