#!/bin/bash
# 编译带本地补丁的 Avalonia macOS 原生库（libAvaloniaNative.dylib）。
#
# 【为什么需要它】
# Avalonia 11.2.2 的 libAvaloniaNative.dylib 有一个进程退出时的空指针崩溃（N-5）：
#   native/Avalonia.Native/src/OSX/main.mm
#     extern void PostDispatcherCallback(IAvnActionCallback* cb) { _dispatcher->Post(cb); }  // 无空检查
#     virtual ~AvaloniaNative() { _dispatcher = nullptr; }                                    // ProcessExit 释放工厂时置空
# 渲染线程在退出时若还在 present 最后一帧，就会在 _dispatcher 被置空后解引用它 → SIGSEGV。
# 上游 Issue #21519 / PR #22926（2026-11-23 提交，截至 2026-12-08 未合并，11.3.23 不含修复）。
#
# 这个脚本把 PR #22926 的修法（os_unfair_lock + 空检查）应用到 11.2.2 源码并编译，
# 产物 ABI 与 NuGet 包里的原版完全一致（导出符号 467 个相同、install name 相同），可直接替换。
# 实测：持续渲染中退出，补丁版 24 次 0 崩；同条件未打补丁 32 次崩 2。
#
# 【用法】
#   bash packaging/macos/build-avalonia-patched.sh           # 编译 → packaging/macos/patched/
#   已有产物且比补丁文件新则跳过（幂等）；加 --force 强制重编。
#
# 【前置】Xcode（xcodebuild）、.NET SDK（用 MicroCom 生成头文件）、git、curl。
# 产物已随仓库提交，**CI 和没有 Xcode 的机器不需要跑这个脚本**——publish.sh 会直接用已提交的产物。
# 只有在升级 Avalonia 版本、或修改补丁时才需要重新运行并提交产物。
#
# 【上游合并后怎么办】
# PR #22926 合并进某个 Avalonia 发布版后，升级 Avalonia 到该版本、删除本脚本与 patched/ 目录、
# 去掉 publish.sh 里替换 dylib 的那几行即可。
set -euo pipefail
cd "$(dirname "$0")/../.."

AVALONIA_TAG="11.2.2"
PATCH="packaging/macos/patches/avl-dispatcher-lock.patch"
OUT_DIR="packaging/macos/patched"
OUT="$OUT_DIR/libAvaloniaNative.dylib"
WORK="$(mktemp -d /tmp/avl-native.XXXXXX)"
FORCE=0
[[ "${1:-}" = "--force" ]] && FORCE=1

cleanup() { rm -rf "$WORK"; }
trap cleanup EXIT

# ---------- 0. 补丁文件存在性与幂等检查 ----------
[[ -f "$PATCH" ]] || { echo "[error] 找不到补丁文件 $PATCH" >&2; exit 1; }
if [[ -f "$OUT" && $FORCE -eq 0 && "$OUT" -nt "$PATCH" ]]; then
    echo "[ok] 补丁版原生库已是最新：$OUT（比补丁文件新，跳过编译；--force 可强制）"
    exit 0
fi

# ---------- 1. 前置检查 ----------
for tool in xcodebuild git curl; do
    command -v "$tool" >/dev/null 2>&1 || { echo "[error] 缺少 $tool" >&2; exit 1; }
done
if [[ -n "${DOTNET_ROOT:-}" && -x "$DOTNET_ROOT/dotnet" ]]; then
    DOTNET="$DOTNET_ROOT/dotnet"
elif command -v dotnet >/dev/null 2>&1; then
    DOTNET="$(command -v dotnet)"
else
    DOTNET="$HOME/.dotnet/dotnet"
fi
[[ -x "$DOTNET" ]] || { echo "[error] 找不到 dotnet（需要 .NET SDK 生成头文件）" >&2; exit 1; }

# ---------- 2. 拉源码（稀疏克隆，只取 native/Avalonia.Native 与 avn.idl）----------
echo "==> 拉取 Avalonia $AVALONIA_TAG 原生源码（稀疏克隆）"
git clone --quiet --depth 1 --branch "$AVALONIA_TAG" --filter=blob:none --sparse \
    https://github.com/AvaloniaUI/Avalonia.git "$WORK/src"
git -C "$WORK/src" sparse-checkout set native/Avalonia.Native src/Avalonia.Native
NATIVE="$WORK/src/native/Avalonia.Native"

# ---------- 3. 生成 avalonia-native.h ----------
# xcodeproj 需要 inc/avalonia-native.h，它是 .gitignore 掉的生成物：由 MicroCom 从 avn.idl 生成。
# 不必跑 Avalonia 整个 nuke 构建，直接调 MicroCom 的 MSBuild task。
echo "==> 用 MicroCom 从 avn.idl 生成 avalonia-native.h"
mkdir -p "$WORK/mc"
cp "$WORK/src/src/Avalonia.Native/avn.idl" "$WORK/mc/"
MC_DLL="$(ls -d "$HOME"/.nuget/packages/microcom.codegenerator.msbuild/*/tools/netstandard2.0/MicroCom.CodeGenerator.MSBuild.dll 2>/dev/null | sort -V | tail -1)"
if [[ -z "$MC_DLL" ]]; then
    echo "    本机没有 MicroCom 缓存，restore 一次以获取"
    mkdir -p "$WORK/mcrestore"
    cat > "$WORK/mcrestore/p.csproj" <<'EOF'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFramework>net8.0</TargetFramework><OutputType>Library</OutputType></PropertyGroup>
  <ItemGroup><PackageReference Include="MicroCom.CodeGenerator.MSBuild" Version="0.11.0" /></ItemGroup>
</Project>
EOF
    (cd "$WORK/mcrestore" && "$DOTNET" restore --nologo -v:q >/dev/null)
    MC_DLL="$(ls -d "$HOME"/.nuget/packages/microcom.codegenerator.msbuild/*/tools/netstandard2.0/MicroCom.CodeGenerator.MSBuild.dll | sort -V | tail -1)"
fi
[[ -f "$MC_DLL" ]] || { echo "[error] 拿不到 MicroCom.CodeGenerator.MSBuild.dll" >&2; exit 1; }
cat > "$WORK/mc/gen.proj" <<EOF
<Project xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
  <UsingTask TaskName="MicroComCodeGeneratorTask" AssemblyFile="$MC_DLL"/>
  <Target Name="Gen">
    <ItemGroup>
      <MicroComIdl Include="avn.idl" CSharpInteropPath="Interop.Generated.cs" CppHeaderPath="avalonia-native.h" />
    </ItemGroup>
    <MicroComCodeGeneratorTask RuntimeNamespace="MicroCom.Runtime" Inputs="@(MicroComIdl)"/>
  </Target>
</Project>
EOF
(cd "$WORK/mc" && "$DOTNET" msbuild gen.proj -t:Gen -nologo -v:minimal 2>&1 | grep -E 'Writing CPP' || true)
[[ -f "$WORK/mc/avalonia-native.h" ]] || { echo "[error] 头文件生成失败" >&2; exit 1; }
cp "$WORK/mc/avalonia-native.h" "$NATIVE/inc/avalonia-native.h"

# ---------- 4. 打补丁 ----------
echo "==> 应用补丁 $(basename "$PATCH")"
git -C "$WORK/src" apply --check "$PWD/$PATCH" || { echo "[error] 补丁无法应用——上游 $AVALONIA_TAG 的 main.mm 与补丁基线不一致" >&2; exit 1; }
git -C "$WORK/src" apply "$PWD/$PATCH"
grep -q 'os_unfair_lock' "$NATIVE/src/OSX/main.mm" || { echo "[error] 补丁应用后 main.mm 里没有 os_unfair_lock" >&2; exit 1; }

# ---------- 5. 编译（arm64 / Release / macOS 13，与本项目 osx-arm64 一致）----------
echo "==> xcodebuild（arm64 / Release / macOS 13）"
xcodebuild -project "$NATIVE/src/OSX/Avalonia.Native.OSX.xcodeproj" \
    -scheme Avalonia.Native.OSX -configuration Release \
    -arch arm64 ONLY_ACTIVE_ARCH=NO MACOSX_DEPLOYMENT_TARGET=13.0 \
    -derivedDataPath "$WORK/dd" build 2>&1 | grep -E 'error:|BUILD (SUCCEEDED|FAILED)' || true
BUILT="$(find "$WORK/dd" -name 'libAvalonia.Native.OSX.dylib' -path '*Release*' | head -1)"
[[ -f "$BUILT" ]] || { echo "[error] 没找到编译产物" >&2; exit 1; }

# ---------- 6. 校验：修复真的进了二进制 ----------
# 注释不进二进制，所以用「引用了 _os_unfair_lock 符号」作为证据。
if ! nm -u "$BUILT" | grep -q '_os_unfair_lock'; then
    echo "[error] 产物没有引用 _os_unfair_lock——补丁没生效，拒绝输出" >&2
    exit 1
fi
echo "[ok] 校验通过：产物引用 _os_unfair_lock（修复已在二进制中）"

# ---------- 7. 输出 ----------
mkdir -p "$OUT_DIR"
cp "$BUILT" "$OUT"
echo "[ok] 已生成：$OUT（$(stat -f %z "$OUT") 字节，arm64）"
