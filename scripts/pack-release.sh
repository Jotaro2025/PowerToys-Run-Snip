#!/usr/bin/env bash
# Build the Snip PowerToys Run plugin (Release) and zip the release package.
# Works on Windows (Git Bash) and on Linux with -p:EnableWindowsTargeting=true.
#
# Output (under artifacts/):
#   Snip-<ver>.zip
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
CONFIGURATION="${CONFIGURATION:-Release}"
# Default matches a typical Windows PowerToys install. On Linux CI / cross-build,
# pass an explicit dir that contains Wox.Plugin.dll (stubs are fine for packaging).
POWERTOYS_INSTALL_DIR="${POWERTOYS_INSTALL_DIR:-C:/Program Files/PowerToys}"
if [[ "${1:-}" == "--powertoys-dir" && -n "${2:-}" ]]; then
  POWERTOYS_INSTALL_DIR="$2"
  shift 2
elif [[ -n "${1:-}" && "${1}" != -* ]]; then
  POWERTOYS_INSTALL_DIR="$1"
  shift
fi

OUTPUT_DIR="${OUTPUT_DIR:-$REPO_ROOT/artifacts}"
PROJECT="$REPO_ROOT/Community.PowerToys.Run.Plugin.Snip/Community.PowerToys.Run.Plugin.Snip.csproj"
PLUGIN_JSON="$REPO_ROOT/Community.PowerToys.Run.Plugin.Snip/plugin.json"

if [[ ! -f "$PROJECT" ]]; then
  echo "Project not found: $PROJECT" >&2
  exit 1
fi

VERSION="$(python3 -c "import json; print(json.load(open(r'''$PLUGIN_JSON'''))['Version'])")"
echo "==> Building $CONFIGURATION (version $VERSION)"
echo "    PowerToysInstallDir=$POWERTOYS_INSTALL_DIR"

dotnet build "$PROJECT" \
  -c "$CONFIGURATION" \
  -p:RestoreLockedMode=true \
  -p:EnableWindowsTargeting=true \
  -p:PowerToysInstallDir="$POWERTOYS_INSTALL_DIR" \
  -v:m

BUILD_OUT="$REPO_ROOT/Community.PowerToys.Run.Plugin.Snip/bin/$CONFIGURATION"
if [[ ! -d "$BUILD_OUT" ]]; then
  echo "Build output not found: $BUILD_OUT" >&2
  exit 1
fi

STAGE_ROOT="$OUTPUT_DIR/staging"
STAGE_PLUGIN="$STAGE_ROOT/Snip"
rm -rf "$STAGE_ROOT"
mkdir -p "$STAGE_PLUGIN"

echo "==> Staging plugin files from $BUILD_OUT"
# Fail-loud whitelist (mirrors scripts/pack-release.ps1 / Copy-Stage in
# build/build-installer.ps1): anything unexpected in the build output stops
# the pack for review instead of silently shipping (or silently dropping) it.
shopt -s nullglob dotglob
for entry in "$BUILD_OUT"/*; do
  name="$(basename "$entry")"
  case "$name" in
    *.pdb|*.lib) continue ;;
  esac
  allowed=0
  if [[ -d "$entry" ]]; then
    case "$name" in
      Images|runtimes) allowed=1 ;;
    esac
    # Satellite-assembly culture folders. Keep this pattern identical in
    # scripts/pack-release.ps1 and build/build-installer.ps1 (there with
    # -cmatch, since PowerShell -match is case-insensitive): zh-CN,
    # zh-Hans, zh-Hans-CN, es-419, sr-Latn-RS.
    if [[ "$name" =~ ^[a-z]{2,3}-([A-Z][a-z]{3}|[A-Z]{2}|[0-9]{3})(-([A-Z]{2}|[0-9]{3}))?$ ]]; then
      allowed=1
    fi
  else
    case "$name" in
      *.dll|*.json) allowed=1 ;;
    esac
  fi
  if [[ "$allowed" -ne 1 ]]; then
    echo "Unexpected file in build output: $entry - not on the staging whitelist in scripts/pack-release.sh. Review it and extend the whitelist deliberately if it must ship." >&2
    exit 1
  fi
  cp -a "$entry" "$STAGE_PLUGIN"/
done
# Link-time import libraries and non-Windows ONNX natives must not ship:
# the zip targets Windows x64+arm64 only, and runtimes/ otherwise carries
# android/ios/linux/osx natives (~300 MB) plus *.lib files.
if [[ -d "$STAGE_PLUGIN/runtimes" ]]; then
  for rid_dir in "$STAGE_PLUGIN/runtimes"/*; do
    [[ -d "$rid_dir" ]] || continue
    case "$(basename "$rid_dir")" in
      win-x64|win-arm64) ;;
      *) rm -rf "$rid_dir" ;;
    esac
  done
fi
find "$STAGE_PLUGIN" \( -name '*.pdb' -o -name '*.lib' \) -type f -delete

assert_exists() {
  local rel="$1"
  if [[ ! -e "$STAGE_PLUGIN/$rel" ]]; then
    echo "Self-check failed: missing $rel" >&2
    exit 1
  fi
  echo "  OK  $rel"
}

echo "==> Self-check"
assert_exists "plugin.json"
assert_exists "Community.PowerToys.Run.Plugin.Snip.dll"
# DynamicLoading deps manifest: without it PowerToys cannot resolve the
# plugin's NuGet dependencies from the plugin folder.
assert_exists "Community.PowerToys.Run.Plugin.Snip.deps.json"
# Required NuGet libraries: deps.json must list each one and every managed
# runtime asset it names must actually be staged (this is what catches a
# missing Sdcb.SimdPaddleOCR.dll / ChineseV6Tiny model assembly, whose exact
# file names come from deps.json rather than being guessed here). Keep the
# library list identical in pack-release.ps1 / build-installer.ps1.
python3 - "$STAGE_PLUGIN" <<'PYEOF'
import json, sys
from pathlib import Path
stage = Path(sys.argv[1])
deps = json.load(open(stage / "Community.PowerToys.Run.Plugin.Snip.deps.json", encoding="utf-8"))
libs = deps.get("libraries") or {}
targets = deps.get("targets") or {}
# Microsoft.ML.OnnxRuntime 1.32+ is a native-only package: its assets live
# under runtimeTargets (portable build) or native (RID publish), while the
# managed assembly lives in Microsoft.ML.OnnxRuntime.Managed.
ort_keys = [k for k in libs if k.startswith("Microsoft.ML.OnnxRuntime/")]
if not ort_keys:
    raise SystemExit("Self-check failed: deps.json does not list Microsoft.ML.OnnxRuntime")
ort_native = []
for target in targets.values():
    for key in ort_keys:
        entry = target.get(key) or {}
        ort_native += list((entry.get("runtimeTargets") or {}).keys())
        ort_native += list((entry.get("native") or {}).keys())
if not any(a.endswith("onnxruntime.dll") for a in ort_native):
    raise SystemExit("Self-check failed: deps.json lists no onnxruntime.dll native asset for Microsoft.ML.OnnxRuntime")
print("  OK  deps.json Microsoft.ML.OnnxRuntime (native)")
required = [
    "Microsoft.ML.OnnxRuntime.Managed",
    "Sdcb.SimdPaddleOCR",
    "Sdcb.SimdPaddleOCR.ModelProvider",
    "Sdcb.SimdPaddleOCR.Models.ChineseV6Tiny",
    "Sdcb.SimdPaddleOCR.Models.TextLineOrientation",
    "Sdcb.SimdCodecs",
    "Sdcb.SimdCodecs.Abstractions",
    "Sdcb.SimdCodecs.Bmp",
    "Sdcb.SimdCodecs.Color.Icc",
    "Sdcb.SimdCodecs.Gif",
    "Sdcb.SimdCodecs.Heif",
    "Sdcb.SimdCodecs.Ico",
    "Sdcb.SimdCodecs.Jbig2",
    "Sdcb.SimdCodecs.Jpeg",
    "Sdcb.SimdCodecs.Jpeg.GainMap",
    "Sdcb.SimdCodecs.Jpeg2000",
    "Sdcb.SimdCodecs.Png",
    "Sdcb.SimdCodecs.Pnm",
    "Sdcb.SimdCodecs.Qoi",
    "Sdcb.SimdCodecs.Tiff",
    "Sdcb.SimdCodecs.Webp",
    "System.Numerics.Tensors",
    "ZstdSharp.Port",
]
for name in required:
    keys = [k for k in libs if k.startswith(name + "/")]
    if not keys:
        raise SystemExit(f"Self-check failed: deps.json does not list {name}")
    assets = []
    native_assets = []
    for target in targets.values():
        for key in keys:
            entry = target.get(key) or {}
            assets += list((entry.get("runtime") or {}).keys())
            native_assets += list((entry.get("native") or {}).keys())
            native_assets += list((entry.get("runtimeTargets") or {}).keys())
    if not assets and not native_assets:
        raise SystemExit(f"Self-check failed: deps.json lists no runtime asset for {name}")
    # Meta packages (Microsoft.ML.OnnxRuntime) carry only native assets;
    # their managed DLL comes from the .Managed package checked separately,
    # and the Windows natives are asserted below. Link-time *.lib assets
    # are stripped during staging and never ship.
    for asset in assets:
        if not (stage / Path(asset).name).exists():
            raise SystemExit(f"Self-check failed: {name} runtime asset {asset} not staged")
    print(f"  OK  deps.json {name} -> {', '.join(sorted({Path(a).name for a in assets}))}")
PYEOF
# Native ONNX Runtime: the zip is architecture-agnostic, so a no-RID build
# must stage BOTH Windows natives under runtimes/<rid>/native/ — a single
# (host-arch) copy would silently break the other architecture.
for rid in win-x64 win-arm64; do
  assert_exists "runtimes/$rid/native/onnxruntime.dll"
done
assert_exists "Images/Snip.dark.png"
assert_exists "Images/Snip.light.png"
assert_exists "Microsoft.ML.OnnxRuntime.dll"
assert_exists "Sdcb.SimdPaddleOCR.dll"
assert_exists "Sdcb.SimdCodecs.dll"
assert_exists "Sdcb.SimdCodecs.Heif.dll"
assert_exists "Sdcb.SimdCodecs.Webp.dll"
assert_exists "ZstdSharp.dll"
assert_exists "zh-CN/Community.PowerToys.Run.Plugin.Snip.resources.dll"

# Removed engines must not sneak back in via a stale build directory
# (HyMT translator, WeChat OCR). A stale wco_data folder already fails
# the staging whitelist above; check it anyway for a clearer message.
for stale in "Sdcb.HyMT2Sharp.dll" "WeChatOcr.dll" "wco_data"; do
  if [[ -e "$STAGE_PLUGIN/$stale" ]]; then
    echo "Self-check failed: $stale staged but its engine was removed - stale build output?" >&2
    exit 1
  fi
done

python3 - "$STAGE_PLUGIN/plugin.json" "$VERSION" <<'PY'
import json, sys
path, expected = sys.argv[1], sys.argv[2]
data = json.load(open(path, encoding="utf-8"))
author = data.get("Author") or ""
website = data.get("Website") or ""
version = data.get("Version") or ""
if author == "Microsoft Corporation" or "aka.ms" in website:
    raise SystemExit("Self-check failed: plugin.json still has Microsoft / aka.ms metadata")
if version != expected:
    raise SystemExit(f"Self-check failed: staged Version {version!r} != {expected!r}")
print(f"  OK  plugin.json Author={author} Version={version}")
PY

mkdir -p "$OUTPUT_DIR"

zip_plugin() {
  local zip_path="$1"
  rm -f "$zip_path"
  (
    cd "$STAGE_ROOT"
    if command -v zip >/dev/null 2>&1; then
      zip -qr "$zip_path" Snip
    else
      python3 - "$zip_path" <<'PY'
import sys, zipfile
from pathlib import Path
zip_path = Path(sys.argv[1])
root = Path("Snip")
with zipfile.ZipFile(zip_path, "w", zipfile.ZIP_DEFLATED) as zf:
    for p in root.rglob("*"):
        if p.is_file():
            zf.write(p, p.as_posix())
print("zipped via python")
PY
    fi
  )
  local size
  size="$(python3 -c "import os; print(round(os.path.getsize(r'''$zip_path''')/1024/1024, 1))")"
  echo "  -> $zip_path (${size} MB)"
}

ZIP="$OUTPUT_DIR/Snip-$VERSION.zip"

echo "==> Zipping"
zip_plugin "$ZIP"

echo "==> Done"
echo "  $ZIP"
echo "Unzip into: %LOCALAPPDATA%\\Microsoft\\PowerToys\\PowerToys Run\\Plugins\\"
echo "Then restart PowerToys. Folder name inside the zip is Snip\\."
