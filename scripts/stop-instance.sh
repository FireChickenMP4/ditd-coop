#!/usr/bin/env bash
# Stop one isolated DITD instance or all of them.
# Usage: scripts/stop-instance.sh <tag|all>
set -euo pipefail

if [[ $# -ne 1 ]]; then
    echo "usage: $0 <tag|all>" >&2
    exit 2
fi

SELECTOR="$1"
if [[ "$SELECTOR" != "all" && ! "$SELECTOR" =~ ^[a-zA-Z0-9_-]+$ ]]; then
    echo "[ERR] Invalid selector '$SELECTOR' (expected tag matching [a-zA-Z0-9_-] or 'all')" >&2
    exit 2
fi

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
source "$SCRIPT_DIR/_common.sh"

# Best-effort: process cleanup still works if Steam/wineserver cannot be located.
STEAM_ROOT="$(resolve_steam_root 2>/dev/null)" || STEAM_ROOT=""
WINESERVER=""
if [[ -n "$STEAM_ROOT" ]]; then
    WINESERVER="$(resolve_wineserver 2>/dev/null)" || WINESERVER=""
fi

python3 - "$ROOT" "$SELECTOR" <<'PY'
import os, signal, sys

root = os.path.realpath(sys.argv[1])
selector = sys.argv[2]
local_dir = os.path.join(root, ".local")
game_dir = os.path.join(local_dir, "game")

if selector == "all":
    prefixes = []
    base = os.path.join(local_dir, "prefix")
    if os.path.isdir(base):
        prefixes.append(base)
    if os.path.isdir(local_dir):
        for name in sorted(os.listdir(local_dir)):
            if name.startswith("prefix-"):
                p = os.path.join(local_dir, name)
                if os.path.isdir(p):
                    prefixes.append(p)
else:
    name = "prefix" if selector == "default" else f"prefix-{selector}"
    prefixes = [os.path.join(local_dir, name)]

BOUNDARY = ("", "/", "\\", '"', "'", " ", "\t", ":", ";")


def contains_path(text, path):
    start = 0
    while True:
        idx = text.find(path, start)
        if idx == -1:
            return False
        nxt = text[idx + len(path):idx + len(path) + 1]
        if nxt in BOUNDARY:
            return True
        start = idx + len(path)


def is_game_cmd(norm):
    return contains_path(norm, game_dir) and (
        "Die in the Dungeon.exe" in norm
        or "steam.exe" in norm
        or "proton run" in norm
    )


me = os.getpid()
parent = os.getppid()
killed = 0

for p in os.listdir("/proc"):
    if not p.isdigit():
        continue
    pid = int(p)
    if pid == me or pid == parent:
        continue
    try:
        raw_cmd = open(f"/proc/{p}/cmdline", "rb").read()
    except Exception:
        continue
    if not raw_cmd:
        continue
    cmd = raw_cmd.decode("utf-8", "replace").replace("\0", " ")
    norm = cmd.replace("\\", "/")

    try:
        raw_env = open(f"/proc/{p}/environ", "rb").read()
        env = raw_env.decode("utf-8", "replace")
    except Exception:
        env = ""

    target = False

    def env_matches_prefix(value, pfx):
        return value == pfx or value.startswith(pfx + "/")

    for kv in env.split("\0"):
        if kv.startswith("WINEPREFIX=") or kv.startswith("STEAM_COMPAT_DATA_PATH="):
            value = kv.split("=", 1)[1]
            if not value:
                continue
            for pfx in prefixes:
                if env_matches_prefix(value, pfx):
                    target = True
                    break
        if target:
            break
    if not target and selector == "all" and is_game_cmd(norm):
        target = True

    if target:
        try:
            os.kill(pid, signal.SIGTERM)
            killed += 1
            print(f"[OK] SIGTERM pid={pid} cmd={cmd[:120]}")
        except ProcessLookupError:
            pass
        except Exception as e:
            print(f"[ERR] kill pid={pid} failed: {e}")

print(f"[OK] signaled {killed} process(es) for selector={selector}; prefixes={len(prefixes)}")
PY

sleep 1

# Shut down the wineserver for each affected prefix.
TARGET_PREFIXES=()
if [[ "$SELECTOR" == "all" ]]; then
    if [[ -d "$ROOT/.local/prefix" ]]; then
        TARGET_PREFIXES+=("$ROOT/.local/prefix")
    fi
    for d in "$ROOT"/.local/prefix-*; do
        if [[ -d "$d" ]]; then
            TARGET_PREFIXES+=("$d")
        fi
    done
elif [[ "$SELECTOR" == "default" ]]; then
    TARGET_PREFIXES+=("$ROOT/.local/prefix")
else
    TARGET_PREFIXES+=("$ROOT/.local/prefix-$SELECTOR")
fi

if [[ ${#TARGET_PREFIXES[@]} -gt 0 ]]; then
    if [[ -n "$WINESERVER" ]]; then
        for pfx in "${TARGET_PREFIXES[@]}"; do
            if [[ -d "$pfx/pfx" ]]; then
                WINEPREFIX="$pfx/pfx" "$WINESERVER" -k >/dev/null 2>&1 || true
            fi
        done
    else
        echo "[ERR] wineserver not found; skipped wineserver -k" >&2
    fi
fi

sleep 1
echo "[OK] stop-instance complete (selector=$SELECTOR)"
