#!/usr/bin/env python3
"""Small helper library for talking to the DITD probe mod and niri."""
import json, os, socket, subprocess, time

HOST = "127.0.0.1"
DEFAULT_PORT = int((os.environ.get("DITD_BRIDGE_PORT") or "").strip() or "17890")
PORT = DEFAULT_PORT


def send(cmd, timeout=20, port=None):
    target_port = PORT if port is None else int(port)
    with socket.create_connection((HOST, target_port), timeout=timeout) as s:
        s.sendall((cmd + "\n").encode("utf-8"))
        data = b""
        while not data.endswith(b"\n"):
            chunk = s.recv(65536)
            if not chunk:
                break
            data += chunk
    return data.decode("utf-8", "replace").rstrip("\n")


def cmd_json(cmd, timeout=25, port=None):
    raw = send(cmd, timeout=timeout, port=port)
    if raw.startswith("ERR"):
        raise RuntimeError(f"{cmd}: {raw}")
    return json.loads(raw)


def wait_for(pred, timeout=40, interval=1.0, what="", port=None):
    t0 = time.time()
    last = None
    while time.time() - t0 < timeout:
        try:
            last = cmd_json("status", port=port)
            if pred(last):
                return last
        except Exception as e:
            last = {"error": str(e)}
        time.sleep(interval)
    raise TimeoutError(f"wait_for {what} timed out after {timeout}s; last={json.dumps(last)[:500]}")
