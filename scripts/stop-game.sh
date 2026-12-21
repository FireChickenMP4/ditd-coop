#!/usr/bin/env bash
# Stop every PoC game instance and the PoC prefix wineserver (does not touch the real install).
set -u
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
python3 - "$ROOT" <<'PY'
import os, sys, signal
root = os.path.realpath(sys.argv[1])
needle = (root + '/.local/game').replace('/', '\\')
me = os.getpid()
for p in os.listdir('/proc'):
    if not p.isdigit() or int(p) == me:
        continue
    try:
        raw = open(f'/proc/{p}/cmdline', 'rb').read()
    except Exception:
        continue
    cmd = raw.decode('utf-8', 'replace').replace('\0', ' ')
    norm = cmd.replace('\\', '/')
    if (root + '/.local/game') in norm and ('Die in the Dungeon.exe' in norm or 'steam.exe' in norm or 'proton run' in norm):
        try:
            os.kill(int(p), signal.SIGTERM)
            print('killed', p, cmd[:100])
        except Exception as e:
            print('kill failed', p, e)
PY
sleep 1
WINEPREFIX="$ROOT/.local/prefix/pfx" "$HOME/.local/share/Steam/steamapps/common/Proton - Experimental/files/bin/wineserver" -k >/dev/null 2>&1 || true
sleep 1
ps -eo pid,comm,args | grep -i -E "Dung|wineserver" | grep -v grep | head -5
