#!/usr/bin/env python3
"""Send one command line to the DITD probe mod TCP server and print the reply."""
import argparse, os, socket, sys

DEFAULT_PORT = int((os.environ.get("DITD_BRIDGE_PORT") or "").strip() or "17890")


def main():
    ap = argparse.ArgumentParser(
        usage="probe-client.py [--port PORT] <command> [args...]",
        description="Send one command to the DITD probe mod and print the reply.",
    )
    ap.add_argument("-p", "--port", type=int, default=None,
                    help=f"bridge TCP port (default: DITD_BRIDGE_PORT or {DEFAULT_PORT})")
    ap.add_argument("command", nargs=argparse.REMAINDER,
                    help="command line to send, e.g. ping or status")
    args = ap.parse_args()
    if not args.command:
        ap.print_usage(sys.stderr)
        sys.exit(2)

    port = args.port if args.port is not None else DEFAULT_PORT
    cmd = " ".join(args.command)
    with socket.create_connection(("127.0.0.1", port), timeout=20) as s:
        s.sendall((cmd + "\n").encode("utf-8"))
        data = b""
        while not data.endswith(b"\n"):
            chunk = s.recv(65536)
            if not chunk:
                break
            data += chunk
    print(data.decode("utf-8", "replace").rstrip("\n"))


if __name__ == "__main__":
    main()
