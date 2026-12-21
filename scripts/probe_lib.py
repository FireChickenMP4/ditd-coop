#!/usr/bin/env python3
"""Small helper library for talking to the DITD probe mod and niri."""
import json, socket, subprocess, time

HOST, PORT = "127.0.0.1", 17890

def send(cmd, timeout=20):
    with socket.create_connection((HOST, PORT), timeout=timeout) as s:
        s.sendall((cmd + "\n").encode("utf-8"))
        data = b""
        while not data.endswith(b"\n"):
            chunk = s.recv(65536)
            if not chunk:
                break
            data += chunk
    return data.decode("utf-8", "replace").rstrip("\n")

def cmd_json(cmd, timeout=25):
    raw = send(cmd, timeout=timeout)
    if raw.startswith("ERR"):
        raise RuntimeError(f"{cmd}: {raw}")
    return json.loads(raw)

def wait_for(pred, timeout=40, interval=1.0, what=""):
    t0 = time.time()
    last = None
    while time.time() - t0 < timeout:
        try:
            last = cmd_json("status")
            if pred(last):
                return last
        except Exception as e:
            last = {"error": str(e)}
        time.sleep(interval)
    raise TimeoutError(f"wait_for {what} timed out after {timeout}s; last={json.dumps(last)[:500]}")
