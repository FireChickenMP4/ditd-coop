#!/usr/bin/env bash
# Shared helpers sourced by the launch/stop scripts in this directory.
# Works under both a normal HOME and an isolated HOME: Steam is located from
# STEAM_ROOT, then $HOME, then the passwd database entry for the current user.

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"

resolve_steam_root() {
    local candidates=()
    if [[ -n "${STEAM_ROOT:-}" ]]; then
        candidates+=("$STEAM_ROOT")
    fi
    candidates+=("$HOME/.local/share/Steam")
    local passwd_home
    passwd_home="$(getent passwd "$(id -un)" 2>/dev/null | cut -d: -f6 || true)"
    if [[ -n "$passwd_home" ]]; then
        candidates+=("$passwd_home/.local/share/Steam")
    fi
    local c
    for c in "${candidates[@]}"; do
        if [[ -d "$c" ]]; then
            (cd "$c" && pwd -P)
            return 0
        fi
    done
    echo "[ERR] Steam root not found (tried: ${candidates[*]}); set STEAM_ROOT" >&2
    return 1
}

resolve_proton_home() {
    # Proton's lsteamclient asserts if $HOME/.steam is missing (e.g. under an isolated HOME).
    if [[ -d "$HOME/.steam" ]]; then
        printf '%s\n' "$HOME"
        return 0
    fi
    local passwd_home
    passwd_home="$(getent passwd "$(id -un)" 2>/dev/null | cut -d: -f6 || true)"
    if [[ -n "$passwd_home" && -d "$passwd_home/.steam" ]]; then
        printf '%s\n' "$passwd_home"
        return 0
    fi
    printf '%s\n' "$HOME"
}

resolve_proton() {
    local proton="${PROTON_BIN:-}"
    if [[ -z "$proton" ]]; then
        proton="${STEAM_ROOT:?STEAM_ROOT must be set before resolve_proton}/steamapps/common/Proton - Experimental/proton"
    fi
    if [[ ! -x "$proton" ]]; then
        echo "[ERR] Proton executable not found: $proton" >&2
        return 1
    fi
    printf '%s\n' "$proton"
}

resolve_wineserver() {
    local ws="${WINESERVER_BIN:-}"
    if [[ -z "$ws" ]]; then
        ws="${STEAM_ROOT:?STEAM_ROOT must be set before resolve_wineserver}/steamapps/common/Proton - Experimental/files/bin/wineserver"
    fi
    if [[ ! -x "$ws" ]]; then
        echo "[ERR] wineserver executable not found: $ws" >&2
        return 1
    fi
    printf '%s\n' "$ws"
}

validate_instance_tag() {
    local tag="${1:-}"
    if [[ ! "$tag" =~ ^[a-zA-Z0-9_-]+$ ]]; then
        echo "[ERR] Invalid instance tag '$tag' (allowed: [a-zA-Z0-9_-])" >&2
        return 1
    fi
}

# Prepare the prefix for <tag> and print its path on stdout. For non-default
# tags the baseline .local/prefix is copied once with reflink when possible so
# each instance inherits the installed .NET 6 Desktop Runtime but keeps its
# own registry/save state. Only the fresh copy is cleaned; the baseline is
# never modified.
ensure_prefix_for_tag() {
    local tag="${1:-default}"
    local base="$ROOT/.local/prefix"
    local target
    validate_instance_tag "$tag" || return 1
    if [[ "$tag" == "default" ]]; then
        target="$base"
    else
        target="$ROOT/.local/prefix-$tag"
        if [[ ! -d "$target" ]]; then
            if [[ ! -d "$base" ]]; then
                echo "[ERR] Baseline prefix not found: $base (run scripts/launch-game.sh once first)" >&2
                return 1
            fi
            mkdir -p "$ROOT/.local"
            # Copy to a temporary path first so a mid-copy failure never leaves a
            # partial prefix directory that later launches would treat as ready.
            local tmp="$target.tmp.$$"
            rm -rf "$tmp"
            if ! cp -a --reflink=auto "$base" "$tmp"; then
                rm -rf "$tmp"
                echo "[ERR] Failed to copy baseline prefix: $base -> $target" >&2
                return 1
            fi
            # Remove stale locks and test save data from the new isolated copy only.
            rm -f "$tmp/pfx.lock" "$tmp"/pfx/*.lock 2>/dev/null || true
            rm -f "$tmp/pfx/drive_c/users/steamuser/AppData/LocalLow/ATICO/Die in the Dungeon/SaveData_RELEASE.bytes"
            if ! mv "$tmp" "$target"; then
                rm -rf "$tmp"
                echo "[ERR] Failed to move isolated prefix into place: $target" >&2
                return 1
            fi
            echo "[OK] Created isolated prefix: $target" >&2
        else
            rm -f "$target/pfx.lock" 2>/dev/null || true
        fi
    fi
    printf '%s\n' "$target"
}
