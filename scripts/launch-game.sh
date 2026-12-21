#!/usr/bin/env bash
# Launch the PoC copy of Die in the Dungeon under Proton with MelonLoader.
# Usage: scripts/launch-game.sh [extra game args...]
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
GAME_DIR="$ROOT/.local/game"
PREFIX="$ROOT/.local/prefix"
LOG_DIR="$ROOT/.local/logs"
mkdir -p "$LOG_DIR"
export STEAM_COMPAT_DATA_PATH="$PREFIX"
export STEAM_COMPAT_CLIENT_INSTALL_PATH="$HOME/.local/share/Steam"
export STEAM_COMPAT_APP_ID=2026820
export SteamAppId=2026820
export SteamGameId=2026820
# MelonLoader v0.7.4 uses winhttp.dll as its proxy DLL on Windows builds.
export WINEDLLOVERRIDES="winhttp=n,b"
PROTON="$HOME/.local/share/Steam/steamapps/common/Proton - Experimental/proton"
exec "$PROTON" run "$GAME_DIR/Die in the Dungeon.exe" --melonloader.hideconsole "$@" > "$LOG_DIR/game-launch.log" 2>&1
