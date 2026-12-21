#!/usr/bin/env bash
# Stop the default PoC game instance and its prefix wineserver
# (does not touch the real install or isolated prefix-* instances).
set -u

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
source "$SCRIPT_DIR/_common.sh"

# Best-effort: process cleanup still works if Steam/wineserver cannot be located.
STEAM_ROOT="$(resolve_steam_root 2>/dev/null)" || STEAM_ROOT=""
WINESERVER=""
if [[ -n "$STEAM_ROOT" ]]; then
    WINESERVER="$(resolve_wineserver 2>/dev/null)" || WINESERVER=""
fi

python3 - "$ROOT" <<'PY'
import os, signal, sys

root = os.path.realpath(sys.argv[1])
local_dir = os.path.join(root, ".local")
game_dir = os.path.join(local_dir, "game")
default_prefix = os.path.join(local_dir, "prefix")
legacy_prefix = os.path.join(root, "prefix")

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


me = os.getpid()
parent = os.getppid()
for p in os.listdir("/proc"):
    if not p.isdigit():
        continue
    pid = int(p)
    if pid == me or pid == parent:
        continue
    try:
        raw = open(f"/proc/{p}/cmdline", "rb").read()
    except Exception:
        continue
    if not raw:
        continue
    cmd = raw.decode("utf-8", "replace").replace("\0", " ")
    norm = cmd.replace("\\", "/")

    try:
        env = open(f"/proc/{p}/environ", "rb").read().decode("utf-8", "replace")
    except Exception:
        env = ""

    belongs_default = False
    belongs_isolated = False
    for kv in env.split("\0"):
        if kv.startswith("WINEPREFIX=") or kv.startswith("STEAM_COMPAT_DATA_PATH="):
            val = kv.split("=", 1)[1]
            if not val:
                continue
            if (
                val == default_prefix
                or val.startswith(default_prefix + "/")
                or val.startswith(legacy_prefix + "/")
            ):
                belongs_default = True
            elif val.startswith(os.path.join(local_dir, "prefix-")):
                # Owned by an isolated instance: never touch it here.
                belongs_isolated = True
            if belongs_default or belongs_isolated:
                break
    if belongs_isolated:
        continue

    if belongs_default:
        try:
            os.kill(pid, signal.SIGTERM)
            print(f"[OK] SIGTERM pid={pid} {cmd[:100]}")
        except ProcessLookupError:
            pass
        except Exception as e:
            print(f"[ERR] kill pid={pid} failed: {e}")
PY

sleep 1
if [[ -n "$WINESERVER" ]]; then
    WINEPREFIX="$ROOT/.local/prefix/pfx" "$WINESERVER" -k >/dev/null 2>&1 || true
else
    echo "[ERR] wineserver not found; skipped wineserver -k" >&2
fi
sleep 1
ps -eo pid,comm,args | grep -i -E "Dung|wineserver|conhost\.exe|explorer\.exe" | grep -v grep | head -5 || true
