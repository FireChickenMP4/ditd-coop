#!/usr/bin/env bash
# Launch the PoC copy of Die in the Dungeon under Proton with MelonLoader.
# Usage: scripts/launch-game.sh [extra game args...]
# Optional env: DITD_INSTANCE_TAG (default empty -> default prefix),
#               DITD_BRIDGE_PORT (default 17890).
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
source "$SCRIPT_DIR/_common.sh"

STEAM_ROOT="$(resolve_steam_root)" || exit 1
PROTON_HOME="$(resolve_proton_home)"
PROTON="$(resolve_proton)" || exit 1

TAG="${DITD_INSTANCE_TAG:-}"
if [[ -n "$TAG" ]]; then
    validate_instance_tag "$TAG" || exit 2
fi
PREFIX_TAG="${TAG:-default}"
PREFIX="$(ensure_prefix_for_tag "$PREFIX_TAG")" || exit 1

GAME_DIR="$ROOT/.local/game"
LOG_DIR="$ROOT/.local/logs"
mkdir -p "$LOG_DIR"
if [[ -n "$TAG" ]]; then
    LOG_FILE="$LOG_DIR/game-launch-${TAG}.log"
else
    LOG_FILE="$LOG_DIR/game-launch.log"
fi

export HOME="$PROTON_HOME"
export STEAM_COMPAT_DATA_PATH="$PREFIX"
export STEAM_COMPAT_CLIENT_INSTALL_PATH="$STEAM_ROOT"
# SteamAppId/SteamGameId are required for Proton/SteamAPI to start offline; with no Steam
# client running SteamAPI_Init fails gracefully and the game runs offline. Do not launch
# while a real Steam client is signed in if you want to avoid touching that account.
export STEAM_COMPAT_APP_ID=2026820
export SteamAppId=2026820
export SteamGameId=2026820
# MelonLoader v0.7.4 uses winhttp.dll as its proxy DLL on Windows builds.
export WINEDLLOVERRIDES="winhttp=n,b"
export DITD_INSTANCE_TAG="$TAG"
export DITD_BRIDGE_PORT="${DITD_BRIDGE_PORT:-17890}"

# 已生成 Il2CppAssemblies 时跳过 MelonLoader RemoteAPI 联网检查，避免启动在 Contacting RemoteAPI 处阻塞；
# 需要强制重新联网生成时可传入 DITD_ML_ONLINE=1。
ML_ARGS=(--melonloader.hideconsole)
if [[ "${DITD_ML_ONLINE:-0}" != "1" && -f "$GAME_DIR/MelonLoader/Il2CppAssemblies/Assembly-CSharp.dll" ]]; then
    ML_ARGS+=(--melonloader.agfoffline)
fi

exec "$PROTON" run "$GAME_DIR/Die in the Dungeon.exe" "${ML_ARGS[@]}" "$@" > "$LOG_FILE" 2>&1
