#!/usr/bin/env bash
# Build standalone C# plugin template archives for release assets.
#
# The repository samples reference ../../src/TqSdk.*.Contracts for development.
# End users do not have the full source tree, so this script copies the needed
# contracts projects into each template, rewrites the ProjectReference, and
# writes a fresh solution file that opens and builds without the repository.
#
# Layout (per template):
#   <template>/
#   ├── TqSdk.<kind>.CSharp.Template.slnx
#   ├── README.md
#   ├── plugin/            # plugin project + source
#   └── contracts/         # copied contracts projects
#
# Usage:
#   ./scripts/package_plugin_templates.sh [--version 0.4.2] [--output-dir dist-templates]
#
# Output:
#   tqsdk-indicator-csharp-template-<version>.zip
#   tqsdk-indicator-fsharp-template-<version>.zip
#   tqsdk-strategy-csharp-template-<version>.zip
#   tqsdk-strategy-fsharp-template-<version>.zip
set -Eeuo pipefail

ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
VERSION="dev"
OUT="$ROOT/dist-templates"

usage() {
    cat <<'EOF'
Usage: package_plugin_templates.sh [options]

Options:
  --version <version>    Version suffix for archive names (default: dev)
  --output-dir <dir>     Output directory (default: <repo>/dist-templates)
  -h, --help             Show this help
EOF
}

while [[ $# -gt 0 ]]; do
    case "$1" in
        --version)
            VERSION=${2:?missing value for --version}
            shift 2
            ;;
        --output-dir)
            OUT=${2:?missing value for --output-dir}
            shift 2
            ;;
        -h|--help)
            usage
            exit 0
            ;;
        *)
            echo "unknown argument: $1" >&2
            usage
            exit 2
            ;;
    esac
done
VERSION=${VERSION#v}
if [[ -z "$VERSION" ]]; then
    echo "version must not be empty" >&2
    exit 2
fi
mkdir -p "$OUT"
OUT=$(cd "$OUT" && pwd)

INDICATOR_SRC="$ROOT/board/native/src/TqSdk.Indicator.Contracts"
STRATEGY_SRC="$ROOT/board/native/src/TqSdk.Strategy.Contracts"
INDICATOR_SAMPLE="$ROOT/board/native/samples/indicators-csharp"
STRATEGY_SAMPLE="$ROOT/board/native/samples/strategies-csharp"
STRATEGY_FS_SAMPLE="$ROOT/board/native/samples/strategies-fsharp"
INDICATOR_FS_SAMPLE="$ROOT/board/native/samples/indicators"
STAGE="$OUT/stage"

for path in \
    "$INDICATOR_SRC/TqSdk.Indicator.Contracts.csproj" \
    "$STRATEGY_SRC/TqSdk.Strategy.Contracts.csproj" \
    "$INDICATOR_SAMPLE/TqSdk.Sample.CSharpIndicator.csproj" \
    "$STRATEGY_SAMPLE/TqSdk.Sample.CSharpStrategy.csproj" \
    "$STRATEGY_FS_SAMPLE/TqSdk.Sample.FSharpStrategy.fsproj"; do
    if [[ ! -f "$path" ]]; then
        echo "missing required file: $path" >&2
        exit 1
    fi
done

rm -rf "$STAGE"
mkdir -p "$STAGE"

copy_indicator_contracts() {
    local dest=$1
    mkdir -p "$dest/TqSdk.Indicator.Contracts"
    local file
    for file in \
        IndicatorContracts.cs \
        PluginManifest.cs \
        TipProtocol.cs \
        TipTransport.cs \
        TqSdk.Indicator.Contracts.csproj; do
        cp "$INDICATOR_SRC/$file" "$dest/TqSdk.Indicator.Contracts/$file"
    done
}

copy_strategy_contracts() {
    local dest=$1
    mkdir -p "$dest/TqSdk.Strategy.Contracts"
    cp "$STRATEGY_SRC/StrategyContracts.cs" \
        "$dest/TqSdk.Strategy.Contracts/StrategyContracts.cs"
    cp "$STRATEGY_SRC/TqSdk.Strategy.Contracts.csproj" \
        "$dest/TqSdk.Strategy.Contracts/TqSdk.Strategy.Contracts.csproj"
    # Strategy contracts depend on the indicator contracts for the TIP1
    # transport types, so the standalone template ships both projects.
    copy_indicator_contracts "$dest"
}

write_directory_build_props() {
    cat > "$1" <<'EOF'
<Project>
  <PropertyGroup>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <LangVersion>latest</LangVersion>
  </PropertyGroup>
</Project>
EOF
}

write_strategy_fsharp_solution() {
    cat > "$1" <<'EOF'
<Solution>
  <Folder Name="/contracts/">
    <Project Path="contracts/TqSdk.Strategy.Contracts/TqSdk.Strategy.Contracts.csproj" />
    <Project Path="contracts/TqSdk.Indicator.Contracts/TqSdk.Indicator.Contracts.csproj" />
  </Folder>
  <Folder Name="/plugin/">
    <Project Path="plugin/TqSdk.Sample.FSharpStrategy.fsproj" />
  </Folder>
</Solution>
EOF
}

write_indicator_solution() {
    cat > "$1" <<'EOF'
<Solution>
  <Folder Name="/contracts/">
    <Project Path="contracts/TqSdk.Indicator.Contracts/TqSdk.Indicator.Contracts.csproj" />
  </Folder>
  <Folder Name="/plugin/">
    <Project Path="plugin/TqSdk.Sample.CSharpIndicator.csproj" />
  </Folder>
</Solution>
EOF
}

write_strategy_solution() {
    cat > "$1" <<'EOF'
<Solution>
  <Folder Name="/contracts/">
    <Project Path="contracts/TqSdk.Strategy.Contracts/TqSdk.Strategy.Contracts.csproj" />
    <Project Path="contracts/TqSdk.Indicator.Contracts/TqSdk.Indicator.Contracts.csproj" />
  </Folder>
  <Folder Name="/plugin/">
    <Project Path="plugin/TqSdk.Sample.CSharpStrategy.csproj" />
  </Folder>
</Solution>
EOF
}

write_indicator_readme() {
    cat > "$1" <<EOF
# TQSDK C# 指标插件模板（v${VERSION}）

这是一个**独立可编译**的 C# 指标插件模板，已包含所需的
\`TqSdk.Indicator.Contracts\` 工程，不需要下载 TQSDK 源码。

## 目录

\`\`\`
TqSdk.Indicator.CSharp.Template.slnx
README.md
plugin/
  TqSdk.Sample.CSharpIndicator.csproj
  CSharpEmaPlugin.cs
contracts/
  TqSdk.Indicator.Contracts/
\`\`\`

## 构建

\`\`\`bash
dotnet build -c Release
\`\`\`

产物：\`plugin/bin/Release/net10.0/TqSdk.Sample.CSharpIndicator.dll\`。也可以直接
在 IDE 中打开 \`TqSdk.Indicator.CSharp.Template.slnx\`。

## 安装

客户端：指标菜单 →“导入指标插件…”，选择上面的 DLL。客户端会读取 DLL 里的
\`Descriptor.Id\`，安装为 \`<id>.dll\` 并自动生成清单。

手动安装：把 DLL 复制到用户插件目录（Linux
\`~/.local/share/tqsdk/plugins/indicators/\`，Windows
\`%LOCALAPPDATA%\\tqsdk\\plugins\\indicators\\\`），并按
\`<dll>.manifest.json\` 写入 \`pluginId\` / \`dllSha256\`；细节见在线文档。

## 改成自己的指标

1. 复制并重命名 \`plugin/CSharpEmaPlugin.cs\`；
2. 修改类名、\`Descriptor.Id\`（全局唯一，建议 \`user.\` 前缀）、名称和版本；
3. 参数 ≤ 8 个，输出 1–16 个；
4. 一个 DLL 只能有一个公开、无参构造的 \`IIndicatorPlugin\` 类型；
5. 输出数组数量等于 \`Descriptor.Outputs.Length\`，每个数组长度等于 bar 数量，
   预热期用 \`double.NaN\`，并定期检查取消标记；
6. 插件只做纯计算：不要访问文件、网络、交易接口或 UI。

## 文档

- 指标插件指南：https://github.com/hnlcf/tqsdk-cpp/blob/main/board/docs/NATIVE_PLUGINS.md
- 契约与语言策略：https://github.com/hnlcf/tqsdk-cpp/blob/main/docs/ADR-0002-PLUGIN-CONTRACTS.md
EOF
}

write_strategy_readme() {
    cat > "$1" <<EOF
# TQSDK C# 策略插件模板（v${VERSION}）

这是一个**独立可编译**的 C# 策略插件模板，已包含所需的
\`TqSdk.Strategy.Contracts\` 及其依赖 \`TqSdk.Indicator.Contracts\` 工程，
不需要下载 TQSDK 源码。

## 目录

\`\`\`
TqSdk.Strategy.CSharp.Template.slnx
README.md
plugin/
  TqSdk.Sample.CSharpStrategy.csproj
  SmaCrossTemplateStrategy.cs
contracts/
  TqSdk.Strategy.Contracts/
  TqSdk.Indicator.Contracts/
\`\`\`

## 构建

\`\`\`bash
dotnet build -c Release
\`\`\`

产物：\`plugin/bin/Release/net10.0/TqSdk.Sample.CSharpStrategy.dll\`。

## 安装

把 DLL 复制到用户策略目录（可用 \`TQSDK_STRATEGY_PLUGINS\` 覆盖）：

- Linux：\`~/.local/share/tqsdk/plugins/strategies/\`
- Windows：\`%LOCALAPPDATA%\\tqsdk\\plugins\\strategies\\\`

重启客户端/StrategyHost 后会扫描该目录的 \`*.dll\`。

> 安全边界：StrategyHost 只能产生**意图**，不能下单。当前策略没有清单/
> 哈希/签名校验（A2 待补），只安装可信 DLL，且只用于模拟/回放。

## 改成自己的策略

1. 复制并重命名 \`plugin/SmaCrossTemplateStrategy.cs\`；
2. 修改 \`Descriptor.Id\`（全局唯一，建议 \`user.\` 前缀）、名称、版本；
3. 参数 ≤ 8 个，合约 1–8 个；
4. 在 \`OnEvent\` 里实现逻辑，只返回 \`StrategyIntent\`；
5. 用 \`dotnet build\` 重新编译并替换插件目录里的 DLL。

## 文档

- 策略插件指南：https://github.com/hnlcf/tqsdk-cpp/blob/main/board/docs/STRATEGY_PLUGINS.md
- 契约与语言策略：https://github.com/hnlcf/tqsdk-cpp/blob/main/docs/ADR-0002-PLUGIN-CONTRACTS.md
EOF
}

write_indicator_fsharp_readme() {
    cat > "$1" <<EOF
# TQSDK F# 指标脚本模板（v${VERSION}）

F# 指标是**单文件脚本**：客户端“导入指标源码…”会调用
FSharp.Compiler.Service 编译并安装，不需要工程文件，也不需要手动编译。

## 目录

\`\`\`
IndicatorTemplate.fs   # 通用模板（推荐复制后修改）
MultiEma.fs            # 6 条 EMA 示例
README.md
\`\`\`

## 使用

1. 复制 \`IndicatorTemplate.fs\`，修改 namespace、类名和 \`descriptor.Id\`；
2. 在客户端：指标菜单 →“导入指标插件…”，选择 \`.fs\` 文件；
3. 编译成功后指标会出现在菜单里，可在“设置”中调整参数和输出样式。

## 规则

- 插件 id 来自源码里的 \`Descriptor.Id\`（安装文件名和清单也用它，
  源文件名不影响 id）；
- 一个文件/编译单元只应声明一个公开、无参构造的 \`IIndicatorPlugin\` 类型；
- \`ApiVersion\` 使用 \`IndicatorApi.Version\`；
- 参数 ≤ 8 个，输出 1–16 个，非 main pane ≤ 2 个；
- 输出数组数量 = \`Descriptor.Outputs.Length\`，每个数组长度 = bar 数量；
- 预热期返回 \`Double.NaN\`，并定期检查 \`CancellationToken\`；
- 插件只做纯计算：不要访问文件、网络、交易接口或 UI。

## 文档

- 指标插件指南：https://github.com/hnlcf/tqsdk-cpp/blob/main/board/docs/NATIVE_PLUGINS.md
- F# 示例/模板说明：https://github.com/hnlcf/tqsdk-cpp/blob/main/board/native/samples/indicators/README.md
EOF
}

write_strategy_fsharp_readme() {
    cat > "$1" <<EOF
# TQSDK F# 策略插件模板（v${VERSION}）

这是一个**独立可编译**的 F# 策略插件模板，已包含所需的
\`TqSdk.Strategy.Contracts\` 及其依赖 \`TqSdk.Indicator.Contracts\` 工程，
不需要下载 TQSDK 源码。

## 目录

\`\`\`
TqSdk.Strategy.FSharp.Template.slnx
README.md
plugin/
  TqSdk.Sample.FSharpStrategy.fsproj
  SmaCrossTemplateStrategy.fs
contracts/
  TqSdk.Strategy.Contracts/
  TqSdk.Indicator.Contracts/
\`\`\`

## 构建

\`\`\`bash
dotnet build -c Release
\`\`\`

产物：\`plugin/bin/Release/net10.0/TqSdk.Sample.FSharpStrategy.dll\`。

## 安装

把 DLL 复制到用户策略目录（可用 \`TQSDK_STRATEGY_PLUGINS\` 覆盖）：

- Linux：\`~/.local/share/tqsdk/plugins/strategies/\`
- Windows：\`%LOCALAPPDATA%\\tqsdk\\plugins\\strategies\\\`

重启客户端/StrategyHost 后会扫描该目录的 \`*.dll\`。

> F# 策略与 F# 指标不同：指标可以直接导入源码，策略必须编译成 DLL 后放进
> 策略目录。策略只能产生意图，不能下单；当前没有清单/签名校验（A2 待补），
> 只安装可信 DLL，且只用于模拟/回放。

## 改成自己的策略

1. 复制并重命名 \`plugin/SmaCrossTemplateStrategy.fs\`；
2. 修改 \`Descriptor.Id\`（全局唯一，建议 \`user.\` 前缀）、名称、版本；
3. 参数 ≤ 8 个，合约 1–8 个；
4. 在 \`OnEvent\` 里实现逻辑，只返回 \`StrategyIntent\`；
5. 用 \`dotnet build\` 重新编译并替换插件目录里的 DLL。

## 文档

- 策略插件指南：https://github.com/hnlcf/tqsdk-cpp/blob/main/board/docs/STRATEGY_PLUGINS.md
- 契约与语言策略：https://github.com/hnlcf/tqsdk-cpp/blob/main/docs/ADR-0002-PLUGIN-CONTRACTS.md
EOF
}

# ---------------------------------------------------------------------------
# Indicator template
# ---------------------------------------------------------------------------
INDICATOR_DIR="$STAGE/tqsdk-indicator-csharp-template"
mkdir -p "$INDICATOR_DIR/plugin"
cp "$INDICATOR_SAMPLE/CSharpEmaPlugin.cs" "$INDICATOR_DIR/plugin/CSharpEmaPlugin.cs"
cp "$INDICATOR_SAMPLE/TqSdk.Sample.CSharpIndicator.csproj" \
    "$INDICATOR_DIR/plugin/TqSdk.Sample.CSharpIndicator.csproj"
copy_indicator_contracts "$INDICATOR_DIR/contracts"
sed -i \
    's#\.\./\.\./src/TqSdk\.Indicator\.Contracts/TqSdk\.Indicator\.Contracts\.csproj#../contracts/TqSdk.Indicator.Contracts/TqSdk.Indicator.Contracts.csproj#' \
    "$INDICATOR_DIR/plugin/TqSdk.Sample.CSharpIndicator.csproj"
write_directory_build_props "$INDICATOR_DIR/Directory.Build.props"
write_indicator_solution "$INDICATOR_DIR/TqSdk.Indicator.CSharp.Template.slnx"
write_indicator_readme "$INDICATOR_DIR/README.md"

# ---------------------------------------------------------------------------
# Strategy template
# ---------------------------------------------------------------------------
STRATEGY_DIR="$STAGE/tqsdk-strategy-csharp-template"
mkdir -p "$STRATEGY_DIR/plugin"
cp "$STRATEGY_SAMPLE/SmaCrossTemplateStrategy.cs" \
    "$STRATEGY_DIR/plugin/SmaCrossTemplateStrategy.cs"
cp "$STRATEGY_SAMPLE/TqSdk.Sample.CSharpStrategy.csproj" \
    "$STRATEGY_DIR/plugin/TqSdk.Sample.CSharpStrategy.csproj"
copy_strategy_contracts "$STRATEGY_DIR/contracts"
sed -i \
    's#\.\./\.\./src/TqSdk\.Strategy\.Contracts/TqSdk\.Strategy\.Contracts\.csproj#../contracts/TqSdk.Strategy.Contracts/TqSdk.Strategy.Contracts.csproj#' \
    "$STRATEGY_DIR/plugin/TqSdk.Sample.CSharpStrategy.csproj"
write_directory_build_props "$STRATEGY_DIR/Directory.Build.props"
write_strategy_solution "$STRATEGY_DIR/TqSdk.Strategy.CSharp.Template.slnx"
write_strategy_readme "$STRATEGY_DIR/README.md"

# ---------------------------------------------------------------------------
# F# strategy template
# ---------------------------------------------------------------------------
STRATEGY_FS_DIR="$STAGE/tqsdk-strategy-fsharp-template"
mkdir -p "$STRATEGY_FS_DIR/plugin"
cp "$STRATEGY_FS_SAMPLE/SmaCrossTemplateStrategy.fs" \
    "$STRATEGY_FS_DIR/plugin/SmaCrossTemplateStrategy.fs"
cp "$STRATEGY_FS_SAMPLE/TqSdk.Sample.FSharpStrategy.fsproj" \
    "$STRATEGY_FS_DIR/plugin/TqSdk.Sample.FSharpStrategy.fsproj"
copy_strategy_contracts "$STRATEGY_FS_DIR/contracts"
sed -i \
    's#\.\./\.\./src/TqSdk\.Strategy\.Contracts/TqSdk\.Strategy\.Contracts\.csproj#../contracts/TqSdk.Strategy.Contracts/TqSdk.Strategy.Contracts.csproj#' \
    "$STRATEGY_FS_DIR/plugin/TqSdk.Sample.FSharpStrategy.fsproj"
write_directory_build_props "$STRATEGY_FS_DIR/Directory.Build.props"
write_strategy_fsharp_solution "$STRATEGY_FS_DIR/TqSdk.Strategy.FSharp.Template.slnx"
write_strategy_fsharp_readme "$STRATEGY_FS_DIR/README.md"

# ---------------------------------------------------------------------------
# F# indicator scripts (no project: the client compiles single files)
# ---------------------------------------------------------------------------
INDICATOR_FS_DIR="$STAGE/tqsdk-indicator-fsharp-template"
mkdir -p "$INDICATOR_FS_DIR"
cp "$INDICATOR_FS_SAMPLE/IndicatorTemplate.fs" \
    "$INDICATOR_FS_DIR/IndicatorTemplate.fs"
cp "$INDICATOR_FS_SAMPLE/MultiEma.fs" "$INDICATOR_FS_DIR/MultiEma.fs"
write_indicator_fsharp_readme "$INDICATOR_FS_DIR/README.md"

# ---------------------------------------------------------------------------
# Self-checks and archives
# ---------------------------------------------------------------------------
if grep -R --include='*.csproj' --include='*.slnx' -n '\.\./\.\./src/' "$STAGE"; then
    echo "template still references the repository source tree" >&2
    exit 1
fi
for project in \
    "$INDICATOR_DIR/plugin/TqSdk.Sample.CSharpIndicator.csproj" \
    "$STRATEGY_DIR/plugin/TqSdk.Sample.CSharpStrategy.csproj" \
    "$STRATEGY_FS_DIR/plugin/TqSdk.Sample.FSharpStrategy.fsproj"; do
    if ! grep -q '\.\./contracts/TqSdk' "$project"; then
        echo "project reference was not rewritten: $project" >&2
        exit 1
    fi
done

mkdir -p "$OUT"
create_zip() {
    local archive=$1
    local directory=$2
    rm -f "$OUT/$archive"
    if command -v zip >/dev/null 2>&1; then
        (cd "$STAGE" && zip -qr "$OUT/$archive" "$directory")
    else
        (cd "$STAGE" && python3 -m zipfile -c "$OUT/$archive" "$directory")
    fi
}
create_zip "tqsdk-indicator-csharp-template-$VERSION.zip" \
    "tqsdk-indicator-csharp-template"
create_zip "tqsdk-indicator-fsharp-template-$VERSION.zip" \
    "tqsdk-indicator-fsharp-template"
create_zip "tqsdk-strategy-csharp-template-$VERSION.zip" \
    "tqsdk-strategy-csharp-template"
create_zip "tqsdk-strategy-fsharp-template-$VERSION.zip" \
    "tqsdk-strategy-fsharp-template"

ls -lh "$OUT/tqsdk-indicator-csharp-template-$VERSION.zip" \
    "$OUT/tqsdk-indicator-fsharp-template-$VERSION.zip" \
    "$OUT/tqsdk-strategy-csharp-template-$VERSION.zip" \
    "$OUT/tqsdk-strategy-fsharp-template-$VERSION.zip"
