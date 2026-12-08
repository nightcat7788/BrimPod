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

# 【2026-12-09 改为自包含非单文件（self-contained multi-file）】
# 1. 自包含单文件（singlefilehost）在 macOS arm64 上约 3%–33% 启动崩溃（N-3，SafePipeHandle /
#    SocketAsyncContext 访问违例）；framework-dependent 虽零崩溃，但附加的 launcher.sh exec
#    会导致 CFBundleExecutable ≠ 实际进程，被 macOS 菜单栏隐藏 NSStatusItem（高度压为 0），
#    且要求用户另行安装 .NET 8 运行时。
# 2. 自包含非单文件直接把标准 102 KB apphost + libcoreclr.dylib / libhostfxr.dylib / *.dll
#    装入 BrimPod.app/Contents/MacOS/：底层运行时加载方式与 framework-dependent 一致（彻底避开
#    singlefilehost），CFBundleExecutable 直接是 Island.Avalonia（托盘图标正常），且用户免装 .NET。
echo "==> 完整 publish（self-contained multi-file）"
"$DOTNET" publish src/Island.Avalonia/Island.Avalonia.csproj \
    -c Release -r osx-arm64 --self-contained true \
    -p:PublishSingleFile=false -p:EnableCompressionInSingleFile=false \
    -p:SkipDisplayToolsBuild=true \
    -o "$OUT" --nologo

echo "==> 编译原生辅助工具"
bash "$ROOT/tools/display-tools/build.sh" "$OUT"

# 【N-5】用补丁版 libAvaloniaNative.dylib 覆盖 NuGet 包里的原版。
# 原版在进程退出、渲染线程还在 present 时有空指针崩溃（Avalonia 11.2.2，上游 PR #22926 未合并）。
# 补丁版由 build-avalonia-patched.sh 编出，产物已随仓库提交——这里只做覆盖，不需要 Xcode。
# 校验产物时会确认覆盖成功，防止 patched/ 目录缺失时悄悄退回有 bug 的版本。
echo "==> 替换 libAvaloniaNative.dylib 为补丁版（修复退出段错误 N-5）"
if ! grep -q 'Include="Avalonia" Version="11.2.2"' "$ROOT/src/Island.Avalonia/Island.Avalonia.csproj"; then
    echo "[error] Island.Avalonia.csproj 的 Avalonia 版本已不是 11.2.2，请先重新验证或移除 packaging/macos/patched/libAvaloniaNative.dylib（防止原生库 ABI 错位崩溃）" >&2
    exit 1
fi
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
dlls=$(ls "$OUT"/*.dll 2>/dev/null | wc -l | tr -d ' ')
for lib in libAvaloniaNative.dylib libHarfBuzzSharp.dylib libSkiaSharp.dylib libe_sqlite3.dylib libcoreclr.dylib libhostfxr.dylib libSystem.Native.dylib; do
    if [[ ! -f "$OUT/$lib" ]]; then
        echo "[error] 缺少必需运行库 $lib —— .app 会启动即崩" >&2
        fail=1
    fi
done
for f in Island.Avalonia Island.Avalonia.dll Island.Avalonia.deps.json Island.Avalonia.runtimeconfig.json; do
    if [[ ! -f "$OUT/$f" ]]; then
        echo "[error] 缺少主程序产物 $f" >&2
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
if [[ "$fail" -ne 0 ]]; then
    echo "发布产物校验失败。" >&2
    exit 1
fi

echo "[ok] 发布产物完整：$dylibs 个 dylib / $dlls 个 dll / 7 个原生工具 / 标准 apphost 主程序"
