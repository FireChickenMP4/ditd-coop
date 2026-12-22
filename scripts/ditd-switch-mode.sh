#!/usr/bin/env bash
# 无损切换 Die in the Dungeon 的 Vanilla / Co-op 模式（Linux / Proton / Steam Deck）。
# 通过隔离停用目录 .ditd-coop-disabled 移入/移出 winhttp.dll（优先）或 Mods/Ditd*.dll，
# 绝不触碰或删除任何 SaveData*.bytes 存档文件。
set -euo pipefail

GAME_DIR=""
MODE=""
usage() {
    echo "usage: $0 [--game-dir <path>] <vanilla|coop|status>" >&2
}

while [[ $# -gt 0 ]]; do
    case "$1" in
        --game-dir)
            [[ $# -ge 2 ]] || { usage; exit 2; }
            GAME_DIR="$2"
            shift 2
            ;;
        --game-dir=*)
            GAME_DIR="${1#*=}"
            shift
            ;;
        -h|--help)
            usage
            exit 0
            ;;
        vanilla|coop|status)
            [[ -z "$MODE" ]] || { echo "[ERR] duplicate mode: $1" >&2; exit 2; }
            MODE="$1"
            shift
            ;;
        *)
            echo "[ERR] unknown argument: $1" >&2
            usage
            exit 2
            ;;
    esac
done

if [[ -z "$MODE" ]]; then
    usage
    exit 2
fi

detect_game_dir() {
    local homes=()
    homes+=("${HOME:-}")
    local passwd_home
    passwd_home="$(getent passwd "$(id -un)" 2>/dev/null | cut -d: -f6 || true)"
    if [[ -n "$passwd_home" ]]; then homes+=("$passwd_home"); fi
    local h cand
    for h in "${homes[@]}"; do
        [[ -n "$h" ]] || continue
        for cand in \
            "$h/.local/share/Steam/steamapps/common/Die in the Dungeon" \
            "$h/.steam/steam/steamapps/common/Die in the Dungeon" \
            "$h/.steam/debian-installation/steamapps/common/Die in the Dungeon"; do
            if [[ -d "$cand" ]]; then
                printf '%s\n' "$cand"
                return 0
            fi
        done
    done
    return 1
}

if [[ -z "$GAME_DIR" ]]; then
    if ! GAME_DIR="$(detect_game_dir)"; then
        echo "[ERR] Could not auto-detect the Steam game directory; pass --game-dir <path>." >&2
        exit 3
    fi
fi
if [[ ! -d "$GAME_DIR" ]]; then
    echo "[ERR] Game directory does not exist: $GAME_DIR" >&2
    exit 3
fi
GAME_DIR="$(cd "$GAME_DIR" && pwd -P)"
DISABLED_DIR="$GAME_DIR/.ditd-coop-disabled"
DISABLED_MODS="$DISABLED_DIR/Mods"
MODS_DIR="$GAME_DIR/Mods"

shopt -s nullglob
active_mods=("$MODS_DIR"/Ditd*.dll)
disabled_mods=("$DISABLED_MODS"/Ditd*.dll)
shopt -u nullglob

mode_status() {
    if [[ -f "$GAME_DIR/winhttp.dll" ]]; then
        echo "coop"
    elif [[ -f "$DISABLED_DIR/winhttp.dll" ]]; then
        echo "vanilla"
    elif [[ ${#active_mods[@]} -gt 0 ]]; then
        echo "coop"
    elif [[ ${#disabled_mods[@]} -gt 0 ]]; then
        echo "vanilla"
    else
        echo "unknown"
    fi
}

show_status() {
    local win_http="missing"
    if [[ -f "$GAME_DIR/winhttp.dll" ]]; then
        win_http="present"
    elif [[ -f "$DISABLED_DIR/winhttp.dll" ]]; then
        win_http="disabled"
    fi
    echo "game_dir=$GAME_DIR"
    echo "mode=$(mode_status)"
    echo "winhttp=$win_http"
    echo "mods_active=${#active_mods[@]}"
    echo "mods_disabled=${#disabled_mods[@]}"
    echo "save_files=untouched"
}

switch_to_vanilla() {
    mkdir -p "$DISABLED_DIR"
    if [[ -f "$GAME_DIR/winhttp.dll" ]]; then
        # 优先停用 winhttp.dll：Vanilla 模式零 MelonLoader 加载、零性能开销。
        mv -f "$GAME_DIR/winhttp.dll" "$DISABLED_DIR/winhttp.dll"
        echo "[OK] vanilla: disabled winhttp.dll (moved to .ditd-coop-disabled/)"
        return 0
    fi
    if [[ -f "$DISABLED_DIR/winhttp.dll" ]]; then
        echo "[OK] vanilla: winhttp.dll already disabled"
        return 0
    fi
    if [[ ${#active_mods[@]} -gt 0 ]]; then
        mkdir -p "$DISABLED_MODS"
        local f
        for f in "${active_mods[@]}"; do
            mv -f "$f" "$DISABLED_MODS/"
        done
        echo "[OK] vanilla: no winhttp.dll found, disabled ${#active_mods[@]} Mods/Ditd*.dll file(s)"
        return 0
    fi
    echo "[OK] vanilla: already in vanilla state"
}

switch_to_coop() {
    local restored=0
    if [[ -f "$DISABLED_DIR/winhttp.dll" ]]; then
        if [[ ! -f "$GAME_DIR/winhttp.dll" ]]; then
            mv -f "$DISABLED_DIR/winhttp.dll" "$GAME_DIR/winhttp.dll"
            restored=$((restored + 1))
        else
            echo "[WARN] both active and disabled winhttp.dll exist; keeping active copy"
        fi
    fi
    shopt -s nullglob
    local mods=("$DISABLED_MODS"/Ditd*.dll)
    shopt -u nullglob
    if [[ ${#mods[@]} -gt 0 ]]; then
        mkdir -p "$MODS_DIR"
        local f
        for f in "${mods[@]}"; do
            mv -f "$f" "$MODS_DIR/"
            restored=$((restored + 1))
        done
    fi
    if [[ $restored -gt 0 ]]; then
        echo "[OK] coop: restored $restored file(s) from .ditd-coop-disabled/"
    elif [[ -f "$GAME_DIR/winhttp.dll" || ${#active_mods[@]} -gt 0 ]]; then
        echo "[OK] coop: already in coop state"
    else
        echo "[WARN] coop: no winhttp.dll or Mods/Ditd*.dll found; install MelonLoader + mod files first"
    fi
}

case "$MODE" in
    status) show_status ;;
    vanilla) switch_to_vanilla ;;
    coop) switch_to_coop ;;
esac
