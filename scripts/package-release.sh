#!/usr/bin/env bash
# 打包 Phase 5.0 正式分发版双 Release ZIP（Clean-Room）：联机完整包 + 独立框架引擎包，并强制扫描文件清单。
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
CONFIG="Release"
COOP_VERSION="0.5.0"
FRAMEWORK_VERSION="0.2.0"
DIST_DIR="$ROOT/.local/dist"
COOP_ZIP_NAME="ditd-coop-v${COOP_VERSION}.zip"
COOP_ZIP_PATH="$DIST_DIR/$COOP_ZIP_NAME"
COOP_STAGE_DIR="$DIST_DIR/stage-coop-v${COOP_VERSION}"
FRAMEWORK_ZIP_NAME="ditd-framework-v${FRAMEWORK_VERSION}.zip"
FRAMEWORK_ZIP_PATH="$DIST_DIR/$FRAMEWORK_ZIP_NAME"
FRAMEWORK_STAGE_DIR="$DIST_DIR/stage-framework-v${FRAMEWORK_VERSION}"

if [[ -x "$ROOT/.local/tools/dotnet/dotnet" ]]; then
    export DOTNET_ROOT="$ROOT/.local/tools/dotnet"
    export PATH="$DOTNET_ROOT:$ROOT/.local/tools/tools-bin:$PATH"
fi
dotnet build "$ROOT/DitdMods.sln" -c "$CONFIG" --nologo

require_file() {
    local f="$1"
    if [[ ! -f "$f" ]]; then
        echo "[ERR] Missing build artifact or input: $f" >&2
        exit 1
    fi
}

require_file "$ROOT/src/DitdFramework/bin/$CONFIG/DitdFramework.dll"
require_file "$ROOT/src/DitdCoop.GameAdapter/bin/$CONFIG/DitdCoop.GameAdapter.dll"
require_file "$ROOT/src/DitdCoop.Protocol/bin/$CONFIG/DitdCoop.Protocol.dll"
require_file "$ROOT/src/DitdCoop.Core/bin/$CONFIG/DitdCoop.Core.dll"
require_file "$ROOT/src/DitdCoop.Transport.Lan/bin/$CONFIG/DitdCoop.Transport.Lan.dll"
require_file "$ROOT/src/DitdCoop.Transport.Steam/bin/$CONFIG/DitdCoop.Transport.Steam.dll"
require_file "$ROOT/docs/COOP_GUIDE.md"
require_file "$ROOT/docs/FRAMEWORK_GUIDE.md"
require_file "$ROOT/docs/FRAMEWORK_GUIDE.zh-CN.md"
require_file "$ROOT/docs/COOP_GUIDE.zh-CN.md"
require_file "$ROOT/scripts/ditd-switch-mode.sh"
require_file "$ROOT/scripts/ditd-switch-mode.ps1"
require_file "$ROOT/LICENSE"

rm -rf "$COOP_STAGE_DIR" "$FRAMEWORK_STAGE_DIR"
mkdir -p "$COOP_STAGE_DIR/Mods" "$COOP_STAGE_DIR/UserLibs" "$COOP_STAGE_DIR/docs" "$COOP_STAGE_DIR/scripts" "$DIST_DIR"
mkdir -p "$FRAMEWORK_STAGE_DIR/Mods"
cp "$ROOT/src/DitdFramework/bin/$CONFIG/DitdFramework.dll" "$COOP_STAGE_DIR/Mods/"
cp "$ROOT/src/DitdCoop.GameAdapter/bin/$CONFIG/DitdCoop.GameAdapter.dll" "$COOP_STAGE_DIR/Mods/"
cp "$ROOT/src/DitdCoop.Protocol/bin/$CONFIG/DitdCoop.Protocol.dll" "$COOP_STAGE_DIR/UserLibs/"
cp "$ROOT/src/DitdCoop.Core/bin/$CONFIG/DitdCoop.Core.dll" "$COOP_STAGE_DIR/UserLibs/"
cp "$ROOT/src/DitdCoop.Transport.Lan/bin/$CONFIG/DitdCoop.Transport.Lan.dll" "$COOP_STAGE_DIR/UserLibs/"
cp "$ROOT/src/DitdCoop.Transport.Steam/bin/$CONFIG/DitdCoop.Transport.Steam.dll" "$COOP_STAGE_DIR/UserLibs/"
cp "$ROOT/scripts/ditd-switch-mode.sh" "$COOP_STAGE_DIR/scripts/"
cp "$ROOT/scripts/ditd-switch-mode.ps1" "$COOP_STAGE_DIR/scripts/"
cp "$ROOT/docs/COOP_GUIDE.md" "$COOP_STAGE_DIR/COOP_GUIDE.md"
cp "$ROOT/docs/COOP_GUIDE.md" "$COOP_STAGE_DIR/docs/COOP_GUIDE.md"
cp "$ROOT/docs/COOP_GUIDE.zh-CN.md" "$COOP_STAGE_DIR/docs/COOP_GUIDE.zh-CN.md"
cp "$ROOT/LICENSE" "$COOP_STAGE_DIR/LICENSE"

cp "$ROOT/src/DitdFramework/bin/$CONFIG/DitdFramework.dll" "$FRAMEWORK_STAGE_DIR/Mods/"
cp "$ROOT/docs/FRAMEWORK_GUIDE.md" "$FRAMEWORK_STAGE_DIR/FRAMEWORK_GUIDE.md"
cp "$ROOT/docs/FRAMEWORK_GUIDE.zh-CN.md" "$FRAMEWORK_STAGE_DIR/FRAMEWORK_GUIDE.zh-CN.md"
cp "$ROOT/LICENSE" "$FRAMEWORK_STAGE_DIR/LICENSE"

rm -f "$COOP_ZIP_PATH" "$FRAMEWORK_ZIP_PATH"
( cd "$COOP_STAGE_DIR" && zip -q -X -r "$COOP_ZIP_PATH" LICENSE COOP_GUIDE.md Mods UserLibs docs scripts )
( cd "$FRAMEWORK_STAGE_DIR" && zip -q -X -r "$FRAMEWORK_ZIP_PATH" LICENSE FRAMEWORK_GUIDE.md FRAMEWORK_GUIDE.zh-CN.md Mods )

scan_zip() {
    local zip_path="$1"
    local expected_mode="$2"
    if ! python3 - "$zip_path" "$expected_mode" <<'PY'
import sys, zipfile, re
zip_path = sys.argv[1]
mode = sys.argv[2]
if mode == "coop":
    expected = {
        "LICENSE",
        "COOP_GUIDE.md",
        "docs/COOP_GUIDE.md",
        "docs/COOP_GUIDE.zh-CN.md",
        "scripts/ditd-switch-mode.sh",
        "scripts/ditd-switch-mode.ps1",
        "Mods/DitdFramework.dll",
        "Mods/DitdCoop.GameAdapter.dll",
        "UserLibs/DitdCoop.Protocol.dll",
        "UserLibs/DitdCoop.Core.dll",
        "UserLibs/DitdCoop.Transport.Lan.dll",
        "UserLibs/DitdCoop.Transport.Steam.dll",
    }
elif mode == "framework":
    expected = {
        "LICENSE",
        "FRAMEWORK_GUIDE.md",
        "FRAMEWORK_GUIDE.zh-CN.md",
        "Mods/DitdFramework.dll",
    }
else:
    print(f"[ERR] Unknown scan mode: {mode}", file=sys.stderr)
    sys.exit(1)
forbidden = [
    re.compile(p, re.IGNORECASE)
    for p in [
        r"ditdprobe",
        r"assembly-csharp",
        r"gameassembly",
        r"il2cpp",
        r"unityengine",
        r"textmeshpro",
        r"steamworks",
        r"\.bytes$",
        r"\.assets$",
        r"\.pdb$",
        r"(^|/)\.local(/|$)",
        r"(^|/)\.\.(/|$)",
    ]
]
with zipfile.ZipFile(zip_path) as zf:
    names = [i.filename for i in zf.infolist() if not i.is_dir()]
    bad = []
    for name in names:
        if name.startswith("/") or any(rx.search(name) for rx in forbidden):
            bad.append(name)
    missing = sorted(expected - set(names))
    unexpected = sorted(set(names) - expected)
    if bad or missing or unexpected:
        print(f"[ERR] Clean-Room scan failed ({mode}): forbidden={bad} missing={missing} unexpected={unexpected}", file=sys.stderr)
        sys.exit(1)
    print(f"[OK] Clean-Room scan passed ({mode}, {len(names)} files):")
    for name in sorted(names):
        print(f"  - {name}")
PY
    then
        rm -f "$zip_path"
        return 1
    fi
}

if ! scan_zip "$COOP_ZIP_PATH" "coop"; then
    rm -rf "$COOP_STAGE_DIR"
    echo "[ERR] Removed non-compliant co-op ZIP" >&2
    exit 1
fi
if ! scan_zip "$FRAMEWORK_ZIP_PATH" "framework"; then
    rm -rf "$COOP_STAGE_DIR" "$FRAMEWORK_STAGE_DIR"
    rm -f "$COOP_ZIP_PATH"
    echo "[ERR] Removed non-compliant framework ZIP" >&2
    exit 1
fi

for z in "$COOP_ZIP_PATH" "$FRAMEWORK_ZIP_PATH"; do
    if [[ ! -f "$z" ]]; then
        echo "[ERR] ZIP not created: $z" >&2
        exit 1
    fi
done

rm -rf "$COOP_STAGE_DIR" "$FRAMEWORK_STAGE_DIR"
echo "[OK] co-op package created: $COOP_ZIP_PATH"
sha256sum "$COOP_ZIP_PATH"
echo "[OK] framework package created: $FRAMEWORK_ZIP_PATH"
sha256sum "$FRAMEWORK_ZIP_PATH"
