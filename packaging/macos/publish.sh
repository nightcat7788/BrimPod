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

# 【N-5】用补丁版 libAvaloniaNative.dylib 覆盖 NuGet 包里的原版。
# 原版在进程退出、渲染线程还在 present 时有空指针崩溃（Avalonia 11.2.2，上游 PR #22926 未合并）。
# 补丁版由 build-avalonia-patched.sh 编出，产物已随仓库提交——这里只做覆盖，不需要 Xcode。
# 校验产物时会确认覆盖成功，防止 patched/ 目录缺失时悄悄退回有 bug 的版本。
echo "==> 替换 libAvaloniaNative.dylib 为补丁版（修复退出段错误 N-5）"
PATCHED="$ROOT/packaging/macos/patched/libAvaloniaNative.dylib"
if [[ -f "$PATCHED" ]]; then
    cp "$PATCHED" "$OUT/libAvaloniaNative.dylib"
else
    echo "[error] 缺少补丁版原生库 $PATCHED" >&2
    echo "        运行 bash packaging/macos/build-avalonia-patched.sh 生成并提交（需要 Xcode）" >&2
    exit 1
fi

echo "==> 校验产物"
fail=0
dylibs=$(ls "$OUT"/*.dylib 2>/dev/null | wc -l | tr -d ' ')
for lib in libAvaloniaNative.dylib libHarfBuzzSharp.dylib libSkiaSharp.dylib libe_sqlite3.dylib; do
    if [[ ! -f "$OUT/$lib" ]]; then
        echo "[error] 缺少必需运行库 $lib —— .app 会启动即崩" >&2
        fail=1
    fi
done
# 补丁版必须引用 _os_unfair_lock（修复的证据）；原版没有这个引用
if ! nm -u "$OUT/libAvaloniaNative.dylib" 2>/dev/null | grep -q '_os_unfair_lock'; then
    echo "[error] libAvaloniaNative.dylib 不是补丁版（无 _os_unfair_lock 引用）——退出段错误 N-5 会复现" >&2
    fail=1
fi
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
