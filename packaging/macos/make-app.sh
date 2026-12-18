#!/bin/bash
# 把 publish/osx-arm64 产物组装成 BrimPod.app（带图标、可放 /Applications、菜单栏显示）
# 用法：bash packaging/macos/make-app.sh [publish目录] [输出目录]
set -euo pipefail
cd "$(dirname "$0")/../.."
ROOT="$(pwd)"
SRC="${1:-$ROOT/publish/osx-arm64}"
OUT="${2:-$SRC}"

if [[ ! -f "$SRC/Island.Avalonia" ]]; then
    echo "[error] 未找到主程序 $SRC/Island.Avalonia —— 请先执行 bash packaging/macos/publish.sh" >&2
    exit 1
fi

VERSION="${APP_VERSION:-$(grep -oE '<Version>[^<]+' "$ROOT/Directory.Build.props" | head -n1 | sed 's/<Version>//')}"
[[ -n "$VERSION" ]] || VERSION="1.2.0"

# 构建号自动递增（确认主程序存在后再写，避免失败构建污染状态）
BUILD_NUM_FILE="$ROOT/packaging/macos/.build-num"
BUILD_NUM=1
[[ -f "$BUILD_NUM_FILE" ]] && BUILD_NUM=$(<"$BUILD_NUM_FILE")
BUILD_NUM=$((BUILD_NUM + 1))
echo "$BUILD_NUM" > "$BUILD_NUM_FILE"
echo "==> 版本 $VERSION · 构建号 $BUILD_NUM"

APP="$OUT/BrimPod.app"
rm -rf "$APP" "$OUT/MyIsland.app"
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"

# 显示器与温度原生工具：若缺失或任一源码比产物新则重新编译，避免紧跟 publish.sh 重复编译 3 遍
TOOLS=(island-thermal island-screens ddc-helper screen-guardian app-icon island-devices island-hotkey)
need_tools_build=0
for t in "${TOOLS[@]}"; do
    if [[ ! -x "$SRC/$t" ]]; then
        need_tools_build=1
        break
    fi
done
if [[ "$need_tools_build" -eq 0 ]]; then
    if find "$ROOT/tools" -type f \( -name '*.m' -o -name '*.h' -o -name '*.swift' -o -name 'build.sh' \) -newer "$SRC/island-thermal" | grep -q .; then
        need_tools_build=1
    fi
fi
if [[ "$need_tools_build" -ne 0 ]]; then
    bash "$ROOT/tools/display-tools/build.sh" "$SRC"
    echo "[ok] 原生辅助工具已从源码重新编译"
else
    echo "[ok] 原生辅助工具已是最新，跳过重复编译"
fi

# 【2026-12-09 自包含非单文件】CFBundleExecutable 直接是标准 apphost（Island.Avalonia），
# 不使用 shell 启动器或 exec 改名——macOS 菜单栏要求发起 NSStatusItem 的进程就是 bundle 签名的
# CFBundleExecutable，否则系统会将 NSStatusBarWindow 高度压为 0 导致图标消失。
cp "$SRC/Island.Avalonia" "$APP/Contents/MacOS/Island.Avalonia"
shopt -s nullglob
_dylibs=("$SRC"/*.dylib)
_dlls=("$SRC"/*.dll)
_jsons=("$SRC"/*.json)
shopt -u nullglob
if [ ${#_dylibs[@]} -eq 0 ] || [ ${#_dlls[@]} -eq 0 ] || [ ${#_jsons[@]} -eq 0 ]; then
    echo "[error] publish 目录缺少自包含非单文件产物（.dylib / .dll / .json）—— 请先执行 bash packaging/macos/publish.sh" >&2
    exit 1
fi
cp "${_dylibs[@]}" "${_dlls[@]}" "${_jsons[@]}" "$APP/Contents/MacOS/"

# 防呆：确保装进 .app 的是补丁版 libAvaloniaNative.dylib（含 _os_unfair_lock，修退出崩溃 N-5）
if ! nm -u "$APP/Contents/MacOS/libAvaloniaNative.dylib" 2>/dev/null | grep -q '_os_unfair_lock'; then
    PATCHED="$ROOT/packaging/macos/patched/libAvaloniaNative.dylib"
    if [[ -f "$PATCHED" ]]; then
        cp "$PATCHED" "$APP/Contents/MacOS/libAvaloniaNative.dylib"
    else
        echo "[error] libAvaloniaNative.dylib 不是补丁版且缺少 $PATCHED" >&2
        exit 1
    fi
fi

for t in "${TOOLS[@]}"; do
    if [ -f "$SRC/$t" ]; then
        cp "$SRC/$t" "$APP/Contents/MacOS/"
    else
        echo "[error] 缺少原生工具 $t" >&2
        exit 1
    fi
done
chmod 644 "$APP/Contents/MacOS/"*.dll "$APP/Contents/MacOS/"*.json
chmod +x "$APP/Contents/MacOS/Island.Avalonia" "$APP/Contents/MacOS/"*.dylib
for t in "${TOOLS[@]}"; do
    chmod +x "$APP/Contents/MacOS/$t"
done

cp "$ROOT/packaging/macos/Info.plist" "$APP/Contents/Info.plist"
sed -e "s/__BUILD__/$BUILD_NUM/" \
    -e "s|<key>CFBundleShortVersionString</key><string>[^<]*</string>|<key>CFBundleShortVersionString</key><string>$VERSION</string>|" \
    "$APP/Contents/Info.plist" > "$APP/Contents/Info.plist.tmp" && mv "$APP/Contents/Info.plist.tmp" "$APP/Contents/Info.plist"

cp "$ROOT/branding/island.icns" "$APP/Contents/Resources/island.icns"
cp "$ROOT/THIRD-PARTY-NOTICES.txt" "$APP/Contents/Resources/THIRD-PARTY-NOTICES.txt"
{
    cat "$ROOT/tools/display-tools/NOTICE.txt"
    printf "\n--- LunarCN License (MIT) ---\n"
    cat "$ROOT/tools/display-tools/LICENSE.LunarCN.txt"
    printf "\n--- m1ddc License (MIT) ---\n"
    cat "$ROOT/tools/display-tools/LICENSE.m1ddc.txt"
    printf "\n"
} > "$APP/Contents/Resources/NOTICE.txt"

# 自底向上签名（替代已废弃的 codesign --deep）：Contents/MacOS 下除主入口外的全部文件先签，
# 再签主程序 Island.Avalonia 与 .app 包（确保 Info.plist 绑定到主程序且 strict 校验通过）
for f in "$APP/Contents/MacOS/"*; do
    [[ "$(basename "$f")" == "Island.Avalonia" ]] && continue
    codesign --force --sign - "$f" 2>/dev/null
done
codesign --force --sign - "$APP/Contents/MacOS/Island.Avalonia" 2>/dev/null
codesign --force --sign - "$APP"
codesign --verify --deep --strict "$APP"
echo "[ok] codesign 校验通过"

echo "已生成：$APP"
echo "安装：cp -R \"$APP\" /Applications/ && open -a BrimPod"
