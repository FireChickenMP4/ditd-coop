#!/usr/bin/env bash
# Launch an isolated DITD instance with its own Proton prefix and bridge port.
# Usage: scripts/launch-instance.sh <tag> <port> [extra game args...]
set -euo pipefail

if [[ $# -lt 2 ]]; then
    echo "usage: $0 <tag> <port> [extra game args...]" >&2
    exit 2
fi

TAG="$1"
PORT="$2"
shift 2

if [[ ! "$TAG" =~ ^[a-zA-Z0-9_-]+$ ]]; then
    echo "[ERR] Invalid tag '$TAG' (allowed: [a-zA-Z0-9_-])" >&2
    exit 2
fi
if [[ "$TAG" == "all" ]]; then
    echo "[ERR] Tag 'all' is reserved for scripts/stop-instance.sh" >&2
    exit 2
fi
if [[ "$TAG" == "default" ]]; then
    echo "[ERR] Tag 'default' is reserved for the baseline scripts/launch-game.sh" >&2
    exit 2
fi
if [[ ! "$PORT" =~ ^[0-9]+$ ]] || (( PORT < 1 || PORT > 65535 )); then
    echo "[ERR] Invalid port '$PORT' (expected 1-65535)" >&2
    exit 2
fi

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
source "$SCRIPT_DIR/_common.sh"

STEAM_ROOT="$(resolve_steam_root)" || exit 1
PROTON_HOME="$(resolve_proton_home)"
PROTON="$(resolve_proton)" || exit 1
PREFIX="$(ensure_prefix_for_tag "$TAG")" || exit 1

GAME_DIR="$ROOT/.local/game"
GAME_EXE="$GAME_DIR/Die in the Dungeon.exe"
if [[ ! -f "$GAME_EXE" ]]; then
    echo "[ERR] Game executable not found: $GAME_EXE" >&2
    exit 1
fi

LOG_DIR="$ROOT/.local/logs"
mkdir -p "$LOG_DIR"
LOG_FILE="$LOG_DIR/game-launch-${TAG}.log"

export HOME="$PROTON_HOME"
export STEAM_COMPAT_DATA_PATH="$PREFIX"
export STEAM_COMPAT_CLIENT_INSTALL_PATH="$STEAM_ROOT"
# SteamAppId/SteamGameId are required for Proton/SteamAPI to start offline; with no Steam
# client running SteamAPI_Init fails gracefully and the game runs offline.
export STEAM_COMPAT_APP_ID=2026820
export SteamAppId=2026820
export SteamGameId=2026820
# MelonLoader v0.7.4 uses winhttp.dll as its proxy DLL on Windows builds.
export WINEDLLOVERRIDES="winhttp=n,b"
export DITD_INSTANCE_TAG="$TAG"
export DITD_BRIDGE_PORT="$PORT"

exec "$PROTON" run "$GAME_EXE" --melonloader.hideconsole "$@" > "$LOG_FILE" 2>&1
