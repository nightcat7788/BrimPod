#!/bin/bash
# Mac 版统一发布脚本：干净发布 + 产物完整性校验。
# 用法：bash packaging/macos/publish.sh [输出目录]
set -euo pipefail
cd "$(dirname "$0")/../.."

OUT="${1:-publish/osx-arm64}"
ROOT="$(pwd)"
[[ "$OUT" = /* ]] || OUT="$ROOT/$OUT"
if [[ -n "${DOTNET_ROOT:-}" && -x "$DOTNET_ROOT/dotnet" ]]; then
    DOTNET="$DOTNET_ROOT/dotnet"
elif command -v dotnet >/dev/null 2>&1; then
    DOTNET="$(command -v dotnet)"
else
    DOTNET="$HOME/.dotnet/dotnet"
fi

echo "==> 清理输出目录（避免增量 publish 丢 dylib）"
rm -rf "$OUT"

# 【2026-12-08 改为 framework-dependent】
# 自包含单文件包在 macOS 上有概率启动即崩（.NET 运行时被打进单文件时读子进程管道访问违例，
# 与应用代码无关，详见 Directory.Build.props 的注释）。真实应用实测：
#   自包含 8.0.34 → 30 次崩 1；framework-dependent → 90 次崩 0（8.0.0 与 8.0.34 运行时各测过）。
# 代价：用户需自装 .NET 8 运行时（约 28MB）。make-app.sh 会装一个启动器，
# 没有运行时时弹对话框引导安装，而不是静默退出。
# 注意：framework-dependent 不支持单文件压缩（NETSDK1176），必须显式关掉 csproj 里的 true。
echo "==> 完整 publish（framework-dependent）"
"$DOTNET" publish src/Island.Avalonia/Island.Avalonia.csproj \
    -c Release -r osx-arm64 --self-contained false \
    -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=false \
    -p:SkipDisplayToolsBuild=true \
    -o "$OUT" --nologo

echo "==> 编译原生辅助工具"
bash "$ROOT/tools/display-tools/build.sh" "$OUT"

echo "==> 校验产物"
fail=0
dylibs=$(ls "$OUT"/*.dylib 2>/dev/null | wc -l | tr -d ' ')
for lib in libAvaloniaNative.dylib libHarfBuzzSharp.dylib libSkiaSharp.dylib libe_sqlite3.dylib; do
    if [[ ! -f "$OUT/$lib" ]]; then
        echo "[error] 缺少必需运行库 $lib —— .app 会启动即崩" >&2
        fail=1
    fi
done
for tool in ddc-helper screen-guardian island-screens island-devices island-hotkey app-icon island-thermal; do
    if [[ ! -x "$OUT/$tool" ]]; then
        echo "[error] 缺少原生工具 $tool" >&2
        fail=1
    fi
done
if [[ ! -f "$OUT/Island.Avalonia" ]]; then
    echo "[error] 缺少主程序 Island.Avalonia" >&2
    fail=1
fi
if [[ "$fail" -ne 0 ]]; then
    echo "发布产物校验失败。" >&2
    exit 1
fi

echo "[ok] 发布产物完整：$dylibs 个 dylib / 7 个原生工具 / 主程序"
