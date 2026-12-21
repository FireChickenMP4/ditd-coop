#!/usr/bin/env python3
"""Verify two isolated DITD instances start with separate prefixes and ports.

Usage: python3 scripts/verify_dual_launch.py [--host-port 17890] [--client-port 17891]
                                      [--timeout 120] [--keep-running]
"""
import argparse, pathlib, subprocess, sys, time

ROOT = pathlib.Path(__file__).resolve().parent.parent
SCRIPTS = ROOT / "scripts"
sys.path.insert(0, str(SCRIPTS))
from probe_lib import cmd_json, send


def log(ok, msg):
    print(f"[{'OK' if ok else 'ERR'}] {msg}", flush=True)


def stop_all():
    return subprocess.run(
        [str(SCRIPTS / "stop-instance.sh"), "all"],
        cwd=str(ROOT),
    )


def tail_log(tag, lines=20):
    path = ROOT / ".local" / "logs" / f"game-launch-{tag}.log"
    if not path.exists():
        return f"log not found: {path}"
    try:
        content = path.read_text(encoding="utf-8", errors="replace").splitlines()
    except Exception as e:
        return f"cannot read {path}: {e}"
    return f"--- {path} (tail) ---\n" + "\n".join(content[-lines:])


def main():
    ap = argparse.ArgumentParser(description="Verify dual isolated DITD launch")
    ap.add_argument("--host-port", type=int, default=17890)
    ap.add_argument("--client-port", type=int, default=17891)
    ap.add_argument("--timeout", type=float, default=120)
    ap.add_argument("--keep-running", action="store_true")
    args = ap.parse_args()

    ports = {"host": args.host_port, "client": args.client_port}
    for tag, port in ports.items():
        if not (1 <= port <= 65535):
            log(False, f"invalid {tag} port: {port}")
            return 2
    if args.host_port == args.client_port:
        log(False, "host port and client port must differ")
        return 2

    procs = {}
    try:
        log(True, "cleaning up existing instances")
        r = stop_all()
        if r.returncode != 0:
            log(False, f"stop-instance.sh all returned {r.returncode}")

        for tag, port in ports.items():
            log(True, f"launching {tag} instance on port {port}")
            procs[tag] = subprocess.Popen(
                [str(SCRIPTS / "launch-instance.sh"), tag, str(port)],
                cwd=str(ROOT),
                stdin=subprocess.DEVNULL,
                start_new_session=True,
            )

        deadline = time.time() + args.timeout

        # Phase 1: wait for ping -> pong on both ports.
        pending = dict(ports)
        while pending and time.time() < deadline:
            for tag, port in list(pending.items()):
                try:
                    reply = send("ping", timeout=2, port=port).strip()
                except Exception:
                    reply = ""
                if reply == "pong":
                    log(True, f"{tag}: ping -> pong on port {port}")
                    del pending[tag]
                    continue
                proc = procs.get(tag)
                if proc is not None and proc.poll() is not None:
                    raise RuntimeError(
                        f"{tag} process exited early with rc={proc.returncode}\n{tail_log(tag)}"
                    )
            if pending:
                time.sleep(1.0)
        if pending:
            details = "\n".join(tail_log(tag, 15) for tag in pending)
            raise TimeoutError(
                f"ping timed out after {args.timeout}s for {sorted(pending)}\n{details}"
            )

        # Phase 2: wait for each instance to reach TitleScreen.
        statuses = {}
        while len(statuses) < len(ports) and time.time() < deadline:
            for tag, port in ports.items():
                if tag in statuses:
                    continue
                try:
                    st = cmd_json("status", timeout=5, port=port)
                except Exception:
                    continue
                if st.get("game_state") == "TitleScreen":
                    statuses[tag] = st
                    log(True, f"{tag}: game_state=TitleScreen on port {port}")
                else:
                    proc = procs.get(tag)
                    if proc is not None and proc.poll() is not None:
                        raise RuntimeError(
                            f"{tag} process exited early with rc={proc.returncode}\n{tail_log(tag)}"
                        )
            if len(statuses) < len(ports):
                time.sleep(1.0)
        if len(statuses) < len(ports):
            missing = sorted(set(ports) - set(statuses))
            details = "\n".join(tail_log(tag, 15) for tag in missing)
            raise TimeoutError(
                f"TitleScreen timed out after {args.timeout}s for {missing}\n{details}"
            )

        # Phase 3: assert per-instance identity and port isolation.
        for tag, port in ports.items():
            st = statuses[tag]
            actual_tag = st.get("instance_tag")
            actual_port = st.get("bridge_port")
            if actual_tag != tag:
                raise AssertionError(
                    f"{tag}: instance_tag={actual_tag!r}, expected {tag!r}"
                )
            if actual_port != port:
                raise AssertionError(
                    f"{tag}: bridge_port={actual_port!r}, expected {port!r}"
                )
            log(True, f"{tag}: instance_tag={actual_tag} bridge_port={actual_port}")

        log(True, "dual launch verification passed")
        return 0
    except Exception as e:
        log(False, str(e))
        for tag in procs:
            print(tail_log(tag, 15), flush=True)
        return 1
    finally:
        if args.keep_running:
            log(True, "leaving instances running (stop with scripts/stop-instance.sh all)")
        else:
            log(True, "cleaning up instances")
            stop_all()


if __name__ == "__main__":
    sys.exit(main())
