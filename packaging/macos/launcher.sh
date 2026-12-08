#!/bin/sh
# BrimPod 启动器（framework-dependent 发布的入口）
#
# 【职责】
#   1. 找到 .NET 8 运行时（多处候选位置）
#   2. 找不到 / 版本过旧 → 弹原生对话框说明并引导安装，绝不静默退出
#   3. 找到 → exec 真正的主程序
#
# 【为什么需要它】
#   2026-12-08 实测：自包含单文件发布在 macOS 上约 3% 概率启动即崩
#   （.NET 运行时被打进单文件时的管道访问违例，与应用代码无关）；
#   framework-dependent 发布 90 次启动零崩溃，但代价是用户需自装运行时。
#   没有运行时的情况下，.NET 的 app host 只会在 stderr 留一行英文就退出——
#   用户双击后看到的就是「应用打不开」，连原因都不知道。这个脚本把那行英文变成对话框。
#
# 【设计约束】
#   · 只用 POSIX sh 与 macOS 自带工具（osascript / open / sw_vers）。
#     此时运行时还没有，不能用 .NET；也不能假设 brew / curl 可用。
#   · 不替用户自动安装：装 pkg 需要管理员密码，应用主动请求提权是恶意软件的典型行为。
#     只做「说明 + 一键打开官方下载页」。
#   · 任何一步出错都要退化到「仍尝试启动主程序」，而不是卡在这里。

set -u

APP_DIR="$(cd "$(dirname "$0")" && pwd)"
# 主程序真实文件名（make-app.sh 会把 Island.Avalonia 存成这个名字，避开与启动器同名）
MAIN_BIN="BrimPod.Main"
MIN_MAJOR=8
DOWNLOAD_URL="https://dotnet.microsoft.com/download/dotnet/8.0"

log() { printf '%s\n' "BrimPod launcher: $*" >&2; }

# ---------- 对话框 ----------
# 引导安装：两个按钮，「下载 .NET」会打开浏览器，「退出」直接结束。
# osascript 的按钮返回值是按钮名本身（输出形如 "button returned:下载 .NET"），用它判断最可靠。
guide_install() {
    reason="$1"
    msg="$reason\\n\\nBrimPod 需要 .NET 8 运行时（约 28 MB，微软官方免费提供）。\\n安装后重新打开 BrimPod 即可。"
    choice=$(/usr/bin/osascript 2>/dev/null <<EOF
display dialog "$msg" with title "BrimPod 需要安装 .NET 运行时" buttons {"退出", "下载 .NET"} default button "下载 .NET" with icon caution
EOF
)
    # osascript 输出形如：button returned:下载 .NET
    case "$choice" in
        *"下载 .NET"*) /usr/bin/open "$DOWNLOAD_URL" 2>/dev/null ;;
        *) : ;;
    esac
    exit 0
}

# ---------- 查找 .NET ----------
# app host 的原生查找顺序（Microsoft 文档）：DOTNET_ROOT → /etc/dotnet/install_location →
# ~/.dotnet → /usr/local/share/dotnet → Homebrew。这里按同样顺序找 dotnet 可执行文件，
# 再校验 shared/Microsoft.NETCore.App 下有 >= 8.0 的运行时。
find_dotnet_root() {
    # 1. 环境变量（开发者 / 高级用户）
    if [ -n "${DOTNET_ROOT:-}" ] && [ -x "$DOTNET_ROOT/dotnet" ]; then
        printf '%s\n' "$DOTNET_ROOT"; return 0
    fi
    # 2. 机器级注册文件（官方 pkg 安装器会写）
    if [ -r /etc/dotnet/install_location ]; then
        loc="$(cat /etc/dotnet/install_location 2>/dev/null)"
        if [ -n "$loc" ] && [ -x "$loc/dotnet" ]; then printf '%s\n' "$loc"; return 0; fi
    fi
    # 3. 用户级（dotnet-install 脚本默认位置）。HOME 由 launchd 设置，但启动器不依赖这个假设。
    if [ -n "${HOME:-}" ] && [ -x "$HOME/.dotnet/dotnet" ]; then printf '%s\n' "$HOME/.dotnet"; return 0; fi
    # 4. 机器级默认（官方 pkg 默认位置）
    if [ -x /usr/local/share/dotnet/dotnet ]; then printf '%s\n' /usr/local/share/dotnet; return 0; fi
    # 5. Apple Silicon Homebrew
    for c in /opt/homebrew/opt/dotnet/libexec /opt/homebrew/opt/dotnet@8/libexec; do
        if [ -x "$c/dotnet" ]; then printf '%s\n' "$c"; return 0; fi
    done
    # 6. Intel Homebrew
    if [ -x /usr/local/opt/dotnet/libexec/dotnet ]; then printf '%s\n' /usr/local/opt/dotnet/libexec; return 0; fi
    return 1
}

# 检查某运行时根目录下是否有 >= MIN_MAJOR 的 Microsoft.NETCore.App。
# 列目录名即可，不必执行 dotnet（避免在损坏的安装上卡住）。
has_runtime_major() {
    root="$1"
    [ -d "$root/shared/Microsoft.NETCore.App" ] || return 1
    for d in "$root"/shared/Microsoft.NETCore.App/*; do
        [ -d "$d" ] || continue
        v="$(basename "$d")"
        major="${v%%.*}"
        case "$major" in
            ''|*[!0-9]*) continue ;;
        esac
        if [ "$major" -ge "$MIN_MAJOR" ]; then return 0; fi
    done
    return 1
}

# ---------- 主流程 ----------
root="$(find_dotnet_root)" || root=""
if [ -n "$root" ]; then
    if has_runtime_major "$root"; then
        export DOTNET_ROOT="$root"
        log "使用 .NET 运行时: $root"
        if [ -x "$APP_DIR/$MAIN_BIN" ]; then
            exec "$APP_DIR/$MAIN_BIN" "$@"
        fi
        # 主程序不在（打包出错了）——落到下面统一报错
    else
        # 有 dotnet 但没有 8.x：通常是装了旧版本
        log "找到 dotnet 但没有 .NET $MIN_MAJOR.x 运行时: $root"
        guide_install "检测到 .NET 运行时，但没有 8.x 版本。"
    fi
else
    log "未找到 .NET 运行时"
    guide_install "这台 Mac 上还没有安装 .NET 运行时。"
fi

# 走到这里说明主程序缺失（不是运行时问题）
if /usr/bin/osascript -e "display dialog \"BrimPod 安装不完整：找不到主程序。请重新下载并安装 BrimPod。\" with title \"BrimPod\" buttons {\"好\"} default button \"好\" with icon stop" >/dev/null 2>&1; then :; fi
exit 1
