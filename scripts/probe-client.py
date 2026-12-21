#!/usr/bin/env python3
"""Send one command line to the DITD probe mod TCP server and print the reply."""
import socket, sys
if len(sys.argv) < 2:
    print("usage: probe-client.py <command> [args...]", file=sys.stderr)
    sys.exit(2)
cmd = " ".join(sys.argv[1:])
with socket.create_connection(("127.0.0.1", 17890), timeout=20) as s:
    s.sendall((cmd + "\n").encode("utf-8"))
    data = b""
    while not data.endswith(b"\n"):
        chunk = s.recv(65536)
        if not chunk:
            break
        data += chunk
    print(data.decode("utf-8", "replace").rstrip("\n"))
