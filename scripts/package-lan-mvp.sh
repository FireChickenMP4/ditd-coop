#!/usr/bin/env bash
# 打包 Clean-Room LAN MVP Release ZIP，并强制扫描文件清单防止游戏物料或探针混入。
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
CONFIG="Release"
VERSION="0.3.0"
DIST_DIR="$ROOT/.local/dist"
ZIP_NAME="ditd-coop-lan-mvp-v${VERSION}.zip"
ZIP_PATH="$DIST_DIR/$ZIP_NAME"
STAGE_DIR="$DIST_DIR/stage-lan-mvp"

# 统一走 Release 构建，确保打包产物与当前源码一致；本地环境可用 .local/tools/dotnet。
if [[ -x "$ROOT/.local/tools/dotnet/dotnet" ]]; then
    export DOTNET_ROOT="$ROOT/.local/tools/dotnet"
    export PATH="$DOTNET_ROOT:$ROOT/.local/tools/tools-bin:$PATH"
fi
dotnet build "$ROOT/DitdMods.sln" -c "$CONFIG" --nologo

require_file() {
    local f="$1"
    if [[ ! -f "$f" ]]; then
        echo "[ERR] Missing build artifact: $f (run: dotnet build DitdMods.sln -c $CONFIG)" >&2
        exit 1
    fi
}

require_file "$ROOT/src/DitdFramework/bin/$CONFIG/DitdFramework.dll"
require_file "$ROOT/src/DitdCoop.GameAdapter/bin/$CONFIG/DitdCoop.GameAdapter.dll"
require_file "$ROOT/src/DitdCoop.Protocol/bin/$CONFIG/DitdCoop.Protocol.dll"
require_file "$ROOT/src/DitdCoop.Core/bin/$CONFIG/DitdCoop.Core.dll"
require_file "$ROOT/src/DitdCoop.Transport.Lan/bin/$CONFIG/DitdCoop.Transport.Lan.dll"
require_file "$ROOT/docs/LAN_MVP_GUIDE.md"
require_file "$ROOT/LICENSE"

rm -rf "$STAGE_DIR"
mkdir -p "$STAGE_DIR/Mods" "$STAGE_DIR/UserLibs" "$STAGE_DIR/docs" "$DIST_DIR"
cp "$ROOT/src/DitdFramework/bin/$CONFIG/DitdFramework.dll" "$STAGE_DIR/Mods/"
cp "$ROOT/src/DitdCoop.GameAdapter/bin/$CONFIG/DitdCoop.GameAdapter.dll" "$STAGE_DIR/Mods/"
cp "$ROOT/src/DitdCoop.Protocol/bin/$CONFIG/DitdCoop.Protocol.dll" "$STAGE_DIR/UserLibs/"
cp "$ROOT/src/DitdCoop.Core/bin/$CONFIG/DitdCoop.Core.dll" "$STAGE_DIR/UserLibs/"
cp "$ROOT/src/DitdCoop.Transport.Lan/bin/$CONFIG/DitdCoop.Transport.Lan.dll" "$STAGE_DIR/UserLibs/"
cp "$ROOT/docs/LAN_MVP_GUIDE.md" "$STAGE_DIR/LAN_MVP_GUIDE.md"
cp "$ROOT/docs/LAN_MVP_GUIDE.md" "$STAGE_DIR/docs/LAN_MVP_GUIDE.md"
cp "$ROOT/LICENSE" "$STAGE_DIR/LICENSE"

rm -f "$ZIP_PATH"
( cd "$STAGE_DIR" && zip -q -X -r "$ZIP_PATH" LICENSE LAN_MVP_GUIDE.md Mods UserLibs docs )

# 强制 Clean-Room 合规扫描：文件清单只允许本仓库原创 DLL、LICENSE 与指南
if ! python3 - "$ZIP_PATH" <<'PY'
import sys, zipfile, re
zip_path = sys.argv[1]
expected = {
    "LICENSE",
    "LAN_MVP_GUIDE.md",
    "docs/LAN_MVP_GUIDE.md",
    "Mods/DitdFramework.dll",
    "Mods/DitdCoop.GameAdapter.dll",
    "UserLibs/DitdCoop.Protocol.dll",
    "UserLibs/DitdCoop.Core.dll",
    "UserLibs/DitdCoop.Transport.Lan.dll",
}
forbidden = [
    re.compile(p, re.IGNORECASE)
    for p in [
        r"ditdprobe",
        r"assembly-csharp",
        r"gameassembly",
        r"il2cpp",
        r"unityengine",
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
