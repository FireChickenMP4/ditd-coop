#!/usr/bin/env bash
# 打包 Phase 4.1 正式分发版 Release ZIP（Clean-Room），并强制扫描文件清单。
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
CONFIG="Release"
VERSION="0.4.2"
DIST_DIR="$ROOT/.local/dist"
ZIP_NAME="ditd-coop-v${VERSION}.zip"
ZIP_PATH="$DIST_DIR/$ZIP_NAME"
STAGE_DIR="$DIST_DIR/stage-v${VERSION}"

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
require_file "$ROOT/scripts/ditd-switch-mode.sh"
require_file "$ROOT/scripts/ditd-switch-mode.ps1"
require_file "$ROOT/LICENSE"

rm -rf "$STAGE_DIR"
mkdir -p "$STAGE_DIR/Mods" "$STAGE_DIR/UserLibs" "$STAGE_DIR/docs" "$STAGE_DIR/scripts" "$DIST_DIR"
cp "$ROOT/src/DitdFramework/bin/$CONFIG/DitdFramework.dll" "$STAGE_DIR/Mods/"
cp "$ROOT/src/DitdCoop.GameAdapter/bin/$CONFIG/DitdCoop.GameAdapter.dll" "$STAGE_DIR/Mods/"
cp "$ROOT/src/DitdCoop.Protocol/bin/$CONFIG/DitdCoop.Protocol.dll" "$STAGE_DIR/UserLibs/"
cp "$ROOT/src/DitdCoop.Core/bin/$CONFIG/DitdCoop.Core.dll" "$STAGE_DIR/UserLibs/"
cp "$ROOT/src/DitdCoop.Transport.Lan/bin/$CONFIG/DitdCoop.Transport.Lan.dll" "$STAGE_DIR/UserLibs/"
cp "$ROOT/src/DitdCoop.Transport.Steam/bin/$CONFIG/DitdCoop.Transport.Steam.dll" "$STAGE_DIR/UserLibs/"
cp "$ROOT/scripts/ditd-switch-mode.sh" "$STAGE_DIR/scripts/"
cp "$ROOT/scripts/ditd-switch-mode.ps1" "$STAGE_DIR/scripts/"
cp "$ROOT/docs/COOP_GUIDE.md" "$STAGE_DIR/COOP_GUIDE.md"
cp "$ROOT/docs/COOP_GUIDE.md" "$STAGE_DIR/docs/COOP_GUIDE.md"
cp "$ROOT/LICENSE" "$STAGE_DIR/LICENSE"

rm -f "$ZIP_PATH"
( cd "$STAGE_DIR" && zip -q -X -r "$ZIP_PATH" LICENSE COOP_GUIDE.md Mods UserLibs docs scripts )

if ! python3 - "$ZIP_PATH" <<'PY'
import sys, zipfile, re
zip_path = sys.argv[1]
expected = {
    "LICENSE",
    "COOP_GUIDE.md",
    "docs/COOP_GUIDE.md",
    "scripts/ditd-switch-mode.sh",
    "scripts/ditd-switch-mode.ps1",
    "Mods/DitdFramework.dll",
    "Mods/DitdCoop.GameAdapter.dll",
    "UserLibs/DitdCoop.Protocol.dll",
    "UserLibs/DitdCoop.Core.dll",
    "UserLibs/DitdCoop.Transport.Lan.dll",
    "UserLibs/DitdCoop.Transport.Steam.dll",
}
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
        print(f"[ERR] Clean-Room scan failed: forbidden={bad} missing={missing} unexpected={unexpected}", file=sys.stderr)
        sys.exit(1)
    print(f"[OK] Clean-Room scan passed ({len(names)} files):")
    for name in sorted(names):
        print(f"  - {name}")
PY
then
    rm -f "$ZIP_PATH"
    rm -rf "$STAGE_DIR"
    echo "[ERR] Removed non-compliant ZIP" >&2
    exit 1
fi

if [[ ! -f "$ZIP_PATH" ]]; then
    echo "[ERR] ZIP not created" >&2
    exit 1
fi

rm -rf "$STAGE_DIR"
echo "[OK] package created: $ZIP_PATH"
sha256sum "$ZIP_PATH"
