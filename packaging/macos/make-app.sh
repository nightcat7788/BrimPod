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

VERSION=$(grep -oE '<Version>[^<]+' "$ROOT/Directory.Build.props" | head -n1 | sed 's/<Version>//')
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

# 【2026-12-08 framework-dependent】启动器成为 .app 的入口（CFBundleExecutable），
# 负责找 .NET 运行时 / 引导安装，然后 exec 真正的主程序。主程序改名避开与启动器同名。
cp "$SRC"/Island.Avalonia "$APP/Contents/MacOS/BrimPod.Main"
cp "$ROOT/packaging/macos/launcher.sh" "$APP/Contents/MacOS/BrimPod"
shopt -s nullglob
_dylibs=("$SRC"/*.dylib)
shopt -u nullglob
if [ ${#_dylibs[@]} -eq 0 ]; then
    echo "[error] publish 目录里没有任何 .dylib —— 请先完整执行 dotnet publish" >&2
    exit 1
fi
cp "${_dylibs[@]}" "$APP/Contents/MacOS/"

for t in "${TOOLS[@]}"; do
    if [ -f "$SRC/$t" ]; then
        cp "$SRC/$t" "$APP/Contents/MacOS/"
    else
        echo "[error] 缺少原生工具 $t" >&2
        exit 1
    fi
done
chmod +x "$APP/Contents/MacOS/"*

cp "$ROOT/packaging/macos/Info.plist" "$APP/Contents/Info.plist"
sed -e "s/__BUILD__/$BUILD_NUM/" \
    -e "s|<key>CFBundleExecutable</key><string>Island.Avalonia</string>|<key>CFBundleExecutable</key><string>BrimPod</string>|" \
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

# 自底向上签名（替代已废弃的 codesign --deep）：先签全部 dylib 与原生工具，再签主程序与 .app 包
for bin in "$APP/Contents/MacOS/"*.dylib; do
    codesign --force --sign - "$bin"
done
for t in "${TOOLS[@]}"; do
    codesign --force --sign - "$APP/Contents/MacOS/$t"
done
codesign --force --sign - "$APP/Contents/MacOS/BrimPod.Main"
codesign --force --sign - "$APP/Contents/MacOS/BrimPod"
codesign --force --sign - "$APP"
codesign --verify --deep --strict "$APP"
echo "[ok] codesign 校验通过"

echo "已生成：$APP"
echo "安装：cp -R \"$APP\" /Applications/ && open -a BrimPod"
