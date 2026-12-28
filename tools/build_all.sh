#!/bin/bash
# One-click cross-platform packaging:
#   linux-x64, linux-arm64, win-x64, win-arm64 (self-contained single-file)
#   android-arm64, android-x64 APK (debug-signed; see BUILD.md)
#
# Usage: tools/build_all.sh [--skip-android] [--out DIR]
# Env:   DOTNET=/path/to/dotnet   (default: ~/workspace/.tools/dotnet-sdk/dotnet, else PATH)
#        ANDROID_SDK_DIR / JAVA_HOME for the Android build
set -euo pipefail
cd "$(dirname "$0")/.."

SKIP_ANDROID=0
OUT=dist
while [ $# -gt 0 ]; do
  case "$1" in
    --skip-android) SKIP_ANDROID=1 ;;
    --out) OUT="$2"; shift ;;
    *) echo "unknown arg: $1" >&2; exit 2 ;;
  esac
  shift
done

DOTNET="${DOTNET:-$HOME/workspace/.tools/dotnet-sdk/dotnet}"
[ -x "$DOTNET" ] || DOTNET=dotnet
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
echo "dotnet: $DOTNET ($($DOTNET --version))"

mkdir -p "$OUT/pkg"

# --- bundled mudlib (shared by desktop packages and the APK asset) ---
python3 - <<'EOF'
import zipfile, os
out = 'src/NeolithSharp.Android/Assets/mudlib.zip'
os.makedirs(os.path.dirname(out), exist_ok=True)
skip_dirs = {'log', 'bench_store', '__pycache__'}
with zipfile.ZipFile(out, 'w', zipfile.ZIP_DEFLATED) as z:
    for root, dirs, files in os.walk('mudlib'):
        dirs[:] = [d for d in dirs if d not in skip_dirs]
        for f in files:
            if f.endswith(('.o', '.journal', '.snapshot')) and 'adm/obj' not in root:
                continue
            p = os.path.join(root, f)
            z.write(p, os.path.relpath(p, 'mudlib'))
print('mudlib.zip', os.path.getsize(out), 'bytes')
EOF

stage_mudlib() {  # $1 = staging dir
  mkdir -p "$1"
  (cd mudlib && tar --no-same-owner -cf - --exclude=log --exclude=bench_store \
      --exclude='*.journal' --exclude='*.snapshot' \
      --exclude='data/*.o' .) | (mkdir -p "$1/mudlib" && cd "$1/mudlib" && tar --no-same-owner -xf -)
}

# --- desktop / server RIDs ---
for rid in linux-x64 linux-arm64 win-x64 win-arm64; do
  echo "== publish $rid"
  "$DOTNET" publish src/NeolithSharp.Host -c Release -r "$rid" \
    --self-contained true \
    -p:PublishSingleFile=true \
    -p:IncludeNativeLibrariesForSelfExtract=true \
    -p:DebugType=none \
    -o "$OUT/$rid" -v q --nologo
  stage="$OUT/pkg/neolithsharp-$rid"
  rm -rf "$stage"; mkdir -p "$stage"
  cp "$OUT/$rid"/neolith-sharp "$OUT/$rid"/neolith-sharp.exe "$stage/" 2>/dev/null || true
  # Windows GUI shell（托盤小地球形狀，neolith-sharp-gui.exe）
  case "$rid" in
    win-*)
      echo "== publish GUI $rid"
      "$DOTNET" publish src/NeolithSharp.Gui -c Release -r "$rid" \
        --self-contained true \
        -p:PublishSingleFile=true \
        -p:EnableCompressionInSingleFile=true \
        -p:IncludeNativeLibrariesForSelfExtract=true \
        -p:DebugType=none \
        -o "$OUT/gui-$rid" -v q --nologo
      cp "$OUT/gui-$rid"/neolith-sharp-gui.exe "$stage/" ;;
  esac
  stage_mudlib "$stage"
  cp BUILD.md "$stage/" 2>/dev/null || true
  # 平台圖標隨包（小電腦地球＋吉祥物）：Linux/macOS 用 png，Windows 用 ico。
  mkdir -p "$stage/icons"
  case "$rid" in
    linux-*) cp assets/icons/linux-*.png assets/icons/main-*.png "$stage/icons/" ;;
    win-*)   cp assets/icons/windows.ico assets/icons/windows-*.png assets/icons/main-*.png "$stage/icons/" ;;
    *)       cp assets/icons/main-*.png "$stage/icons/" ;;
  esac
  case "$rid" in
    win-*) (cd "$OUT/pkg" && python3 -c "
import zipfile, os
name='neolithsharp-$rid'
with zipfile.ZipFile(name+'.zip','w',zipfile.ZIP_DEFLATED) as z:
    for root,dirs,files in os.walk(name):
        for f in files:
            p=os.path.join(root,f); z.write(p,p)
print(name+'.zip', os.path.getsize(name+'.zip'))") ;;
    *)     (cd "$OUT/pkg" && tar czf "neolithsharp-$rid.tar.gz" "neolithsharp-$rid" \
             && ls -lh "neolithsharp-$rid.tar.gz") ;;
  esac
done

# --- Android APKs ---
if [ "$SKIP_ANDROID" = 0 ]; then
  export ANDROID_SDK_DIR="${ANDROID_SDK_DIR:-$HOME/workspace/.tools/android-sdk}"
  export JAVA_HOME="${JAVA_HOME:-$HOME/workspace/.tools/jdk17}"
  for rid in android-arm64 android-x64; do
    echo "== publish $rid APK"
    "$DOTNET" publish src/NeolithSharp.Android -c Release -r "$rid" \
      -p:AndroidSdkDirectory="$ANDROID_SDK_DIR" \
      -p:JavaSdkDirectory="$JAVA_HOME" \
      -o "$OUT/$rid" -v q --nologo
    apk=$(find "$OUT/$rid" -name '*-Signed.apk' | head -1)
    [ -n "$apk" ] || apk=$(find "$OUT/$rid" -name '*.apk' | head -1)
    cp "$apk" "$OUT/pkg/neolithsharp-$rid.apk"
    ls -lh "$OUT/pkg/neolithsharp-$rid.apk"
  done
fi

echo "== done: $OUT/pkg"
ls -lh "$OUT/pkg" | grep -v '^d'
