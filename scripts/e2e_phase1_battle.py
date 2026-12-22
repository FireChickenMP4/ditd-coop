#!/usr/bin/env python3
"""Phase 1 dual-instance Proton co-op first-battle end-to-end verification.

Usage:
  python3 scripts/e2e_phase1_battle.py [--host-port 17890] [--client-port 17891]
      [--coop-port 17900] [--seed 424242] [--timeout 180] [--keep-running]

Writes key JSON snapshots to .local/logs/e2e_phase1_battle.jsonl.
"""
import argparse
import json
import pathlib
import subprocess
import sys
import time

ROOT = pathlib.Path(__file__).resolve().parent.parent
SCRIPTS = ROOT / "scripts"
LOG_PATH = ROOT / ".local" / "logs" / "e2e_phase1_battle.jsonl"
SAVE_REL = pathlib.Path(
    "pfx/drive_c/users/steamuser/AppData/LocalLow/ATICO/Die in the Dungeon"
)

sys.path.insert(0, str(SCRIPTS))
from probe_lib import cmd_json, send  # noqa: E402

VICTORY_STATES = {"DefeatedAllEnemies", "WinBattle", "SelectReward", "ContinueAfterWin"}

# 分阶段精准超时，避免任何单一阶段卡死后占用整段预算干等。
BOOT_TIMEOUT = 60
LOBBY_TIMEOUT = 15
BATTLE_INIT_TIMEOUT = 45
TURN_SYNC_TIMEOUT = 35
VICTORY_TIMEOUT = 25


def log(ok, msg):
    print(f"[{'OK' if ok else 'ERR'}] {msg}", flush=True)


def record(ev, data):
    LOG_PATH.parent.mkdir(parents=True, exist_ok=True)
    rec = {"t": round(time.time(), 3), "ev": ev, "data": data}
    with LOG_PATH.open("a", encoding="utf-8") as f:
        f.write(json.dumps(rec, ensure_ascii=False) + "\n")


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


def dump_diagnostics(ports):
    """在清理进程前抓取双端状态、事件与 MelonLoader 日志，避免盲猜超时原因。"""
    diag = {"instances": {}}
    for tag, port in ports.items():
        info = {}
        for cmd, use_json in (("status", True), ("coop_status", True), ("events 25", False)):
            try:
                info[cmd] = cmd_json(cmd, timeout=5, port=port) if use_json else send(cmd, timeout=5, port=port)
            except Exception as e:
                info[cmd] = f"ERR {e}"
        diag["instances"][tag] = info
        print(f"--- diagnostics {tag} port={port} ---", flush=True)
        for cmd in ("status", "coop_status", "events 25"):
            value = info[cmd]
            text = value if isinstance(value, str) else json.dumps(value, ensure_ascii=False)
            print(f"[{cmd}] {text[:4000]}", flush=True)

    melon_log = ROOT / ".local" / "game" / "MelonLoader" / "Latest.log"
    if melon_log.exists():
        try:
            lines = melon_log.read_text(encoding="utf-8", errors="replace").splitlines()
            tail = lines[-40:]
        except Exception as e:
            tail = [f"cannot read {melon_log}: {e}"]
    else:
        tail = [f"log not found: {melon_log}"]
    diag["melon_loader_latest_log_tail"] = tail
    print("--- MelonLoader Latest.log (last 40 lines) ---", flush=True)
    for line in tail:
        print(line, flush=True)
    record("diagnostics", diag)
    return diag


def require(cond, msg):
    if not cond:
        raise AssertionError(msg)


def main():
    ap = argparse.ArgumentParser(
        description="Run the Phase 1 dual-instance co-op first-battle E2E verification."
    )
    ap.add_argument("--host-port", type=int, default=17890, help="host bridge port")
    ap.add_argument("--client-port", type=int, default=17891, help="client bridge port")
    ap.add_argument("--coop-port", type=int, default=17900, help="LAN co-op TCP port")
    ap.add_argument("--seed", type=int, default=424242, help="non-999 shared run seed")
    ap.add_argument("--timeout", type=float, default=180, help="total wait budget in seconds")
    ap.add_argument("--keep-running", action="store_true", help="leave instances running on exit")
    args = ap.parse_args()

    ports = {"host": args.host_port, "client": args.client_port}
    for tag, port in ports.items():
        if not (1 <= port <= 65535):
            log(False, f"invalid {tag} port: {port}")
            return 2
    if args.host_port == args.client_port:
        log(False, "host port and client port must differ")
        return 2
    if not (1 <= args.coop_port <= 65535):
        log(False, f"invalid coop port: {args.coop_port}")
        return 2
    if args.coop_port in ports.values():
        log(False, "coop port must differ from bridge ports")
        return 2
    if args.seed in (-1, 999):
        log(False, f"seed must not be -1 or 999: {args.seed}")
        return 2
    if args.timeout <= 0:
        log(False, f"timeout must be positive: {args.timeout}")
        return 2

    if LOG_PATH.exists():
        LOG_PATH.unlink()

    overall_deadline = time.time() + args.timeout

    def remaining_budget():
        return max(0.0, overall_deadline - time.time())

    def stage_budget(stage_timeout):
        return min(stage_timeout, remaining_budget())

    procs = {}
    try:
        # Step 1: clean slate.
        log(True, "cleaning up existing instances")
        r = stop_all()
        require(r.returncode == 0, f"stop-instance.sh all returned {r.returncode}")
        record("cleanup", {"returncode": r.returncode})

        # Step 2: launch both isolated Proton instances.
        # 在 headless Xvfb 中顺序启动：先等 Host 进入 TitleScreen（并最小化窗口），再启动 Client，
        # 避免两个全屏 Unity/Wine 窗口同时初始化时被遮挡实例停止推进。
        for tag in ("host", "client"):
            port = ports[tag]
            log(True, f"launching {tag} instance on bridge port {port}")
            procs[tag] = subprocess.Popen(
                [str(SCRIPTS / "launch-instance.sh"), tag, str(port)],
                cwd=str(ROOT),
                stdin=subprocess.DEVNULL,
                start_new_session=True,
            )
            if tag == "host":
                deadline = time.time() + 45
                host_ready = False
                while time.time() < deadline:
                    rc = procs[tag].poll()
                    if rc is not None:
                        raise RuntimeError(f"host exited early rc={rc}\n{tail_log(tag)}")
                    try:
                        if cmd_json("status", timeout=3, port=port).get("game_state") == "TitleScreen":
                            host_ready = True
                            break
                    except Exception:
                        pass
                    time.sleep(0.6)
                if not host_ready:
                    raise TimeoutError(f"host did not reach TitleScreen before launching client\n{tail_log(tag)}")
        record("launch", {"ports": ports, "coop_port": args.coop_port, "seed": args.seed})

        def ensure_alive():
            for tag, proc in procs.items():
                rc = proc.poll()
                if rc is not None:
                    raise RuntimeError(
                        f"{tag} process exited early with rc={rc}\n{tail_log(tag)}"
                    )

        def wait_both(desc, cmd, predicate, timeout):
            deadline = time.time() + timeout
            last = None
            while time.time() < deadline:
                ensure_alive()
                data = {}
                try:
                    for tag, port in ports.items():
                        data[tag] = cmd_json(cmd, timeout=8, port=port)
                except Exception as e:
                    last = {"error": str(e)}
                    time.sleep(0.5)
                    continue
                last = data
                if predicate(data):
                    return data
                time.sleep(0.5)
            raise TimeoutError(
                f"timed out waiting for {desc} after {timeout}s; "
                f"last={json.dumps(last, ensure_ascii=False)[:800]}"
            )

        # Step 3: ping -> pong, then TitleScreen on both instances (combined BOOT_TIMEOUT).
        boot_budget = stage_budget(BOOT_TIMEOUT)
        boot_deadline = time.time() + boot_budget
        pending = dict(ports)
        while pending and time.time() < boot_deadline:
            ensure_alive()
            for tag, port in list(pending.items()):
                try:
                    reply = send("ping", timeout=2, port=port).strip()
                except Exception:
                    reply = ""
                if reply == "pong":
                    log(True, f"{tag}: ping -> pong on port {port}")
                    del pending[tag]
            if pending:
                time.sleep(1.0)
        if pending:
            details = "\n".join(tail_log(tag, 15) for tag in pending)
            raise TimeoutError(
                f"ping timed out after {boot_budget}s for {sorted(pending)}\n{details}"
            )
        record("ping", {"ports": ports, "pending": sorted(pending)})

        title_timeout = min(max(0.0, boot_deadline - time.time()), remaining_budget())
        titles = wait_both(
            "TitleScreen on both instances",
            "status",
            lambda d: all((d[t].get("game_state") == "TitleScreen") for t in ports),
            title_timeout,
        )
        for tag in ports:
            log(True, f"{tag}: game_state=TitleScreen")
        record("title_screen", titles)

        # Snapshot vanilla SaveData_* before enabling co-op isolation so we can prove
        # co-op writes to SaveData_COOP_* without modifying any vanilla save file.
        def snapshot_vanilla_saves(tag):
            save_dir = ROOT / ".local" / f"prefix-{tag}" / SAVE_REL
            if not save_dir.is_dir():
                return {}
            snap = {}
            for p in sorted(save_dir.iterdir()):
                if not p.is_file():
                    continue
                if p.name.startswith("SaveData_COOP_"):
                    p.unlink(missing_ok=True)
                elif p.name.startswith("SaveData_"):
                    st = p.stat()
                    snap[p.name] = (st.st_mtime_ns, st.st_size)
            return snap

        vanilla_before = {tag: snapshot_vanilla_saves(tag) for tag in ports}

        # Step 4: create co-op session and join; wait for Lobby.
        host_resp = cmd_json(f"coop_host {args.coop_port}", port=args.host_port)
        require(host_resp.get("ok") is True, f"coop_host failed: {host_resp}")
        log(True, f"host: coop_host {args.coop_port} -> {host_resp}")
        record("coop_host", host_resp)

        join_resp = cmd_json(
            f"coop_join 127.0.0.1 {args.coop_port}", port=args.client_port
        )
        require(join_resp.get("ok") is True, f"coop_join failed: {join_resp}")
        log(True, f"client: coop_join 127.0.0.1 {args.coop_port} -> {join_resp}")
        record("coop_join", join_resp)

        lobby = wait_both(
            "both coop_status Lobby with remote_connected",
            "coop_status",
            lambda d: all(
                d[t].get("remote_connected") is True and d[t].get("state") == "Lobby"
                for t in ports
            ),
            stage_budget(LOBBY_TIMEOUT),
        )
        for tag in ports:
            cs = lobby[tag]
            require(
                cs.get("isolation_enabled") is True,
                f"{tag}: isolation_enabled={cs.get('isolation_enabled')!r}, expected True",
            )
            require(
                cs.get("unlock_force_mode") in ("Default", "ForceAllUnlockedAndSeen"),
                f"{tag}: unlock_force_mode={cs.get('unlock_force_mode')!r}, "
                "expected 'Default' (v0.5.0) or 'ForceAllUnlockedAndSeen' (DITD_COOP_FORCE_UNLOCK=1)",
            )
            log(
                True,
                f"{tag}: lobby connected state={cs.get('state')} "
                f"isolation_enabled={cs.get('isolation_enabled')} "
                f"unlock_force_mode={cs.get('unlock_force_mode')}",
            )
        record("lobby", lobby)

        # Step 5: host starts shared run with the non-999 seed.
        start_resp = cmd_json(
            f"coop_start {args.seed} D1", port=args.host_port
        )
        require(start_resp.get("ok") is True, f"coop_start failed: {start_resp}")
        log(True, f"host: coop_start {args.seed} D1 -> {start_resp}")
        record("coop_start", start_resp)

        battle1 = wait_both(
            "battle turn 1 SelectDice on both instances",
            "status",
            lambda d: all(
                (d[t].get("battle") or {}).get("turn_state") == "SelectDice"
                and (d[t].get("battle") or {}).get("turn_count") == 1
                for t in ports
            ),
            stage_budget(BATTLE_INIT_TIMEOUT),
        )
        seeds = {}
        first_enemies = {}
        for tag in ports:
            st = battle1[tag]
            run = st.get("run") or {}
            require(
                run.get("seed") == args.seed,
                f"{tag}: run.seed={run.get('seed')!r}, expected {args.seed}",
            )
            seeds[tag] = run.get("seed")
            enemies = (st.get("battle") or {}).get("enemies") or []
            require(len(enemies) > 0, f"{tag}: battle enemies list is empty")
            first_enemies[tag] = enemies[0]
            log(
                True,
                f"{tag}: Turn 1 SelectDice run.seed={run.get('seed')} "
                f"first_enemy={enemies[0].get('name')} hp={enemies[0].get('hp')} "
                f"max={enemies[0].get('max')}",
            )

        e_host = first_enemies["host"]
        e_client = first_enemies["client"]
        max_host, hp_host = e_host.get("max"), e_host.get("hp")
        max_client, hp_client = e_client.get("max"), e_client.get("hp")
        require(
            max_host == max_client,
            f"first enemy max mismatch: host={max_host} client={max_client}",
        )
        require(
            hp_host == hp_client,
            f"first enemy hp mismatch: host={hp_host} client={hp_client}",
        )
        require(hp_host == max_host, f"first enemy not at full hp: hp={hp_host} max={max_host}")
        require(
            isinstance(max_host, int) and max_host % 2 == 1 and max_host >= 15,
            f"first enemy scaled max must be odd and >= 15, got {max_host}",
        )
        inferred_base = (max_host - 1) // 2
        if max_host != 17 or hp_host != 17:
            log(
                True,
                f"first enemy base HP is {inferred_base} (not 8); scaled max={max_host} "
                f"hp={hp_host} verified odd/equal across both instances",
            )
        else:
            log(True, f"first enemy base HP 8 -> scaled 2n+1 max={max_host} hp={hp_host}")
        initial_max = max_host
        record(
            "battle_start",
            {
                "seeds": seeds,
                "first_enemies": first_enemies,
                "inferred_base_hp": inferred_base,
            },
        )

        # Step 6: place Attack (and Boost if present) on both sides.
        def place_dice(tag, port):
            placed = []
            for wanted in ("Attack", "Boost"):
                st = cmd_json("status", port=port)
                hand = (st.get("dice") or {}).get("hand") or []
                idx = next(
                    (i for i, d in enumerate(hand) if d.get("type") == wanted), None
                )
                if idx is None:
                    if wanted == "Attack":
                        raise AssertionError(
                            f"{tag}: no Attack die in hand: {[d.get('type') for d in hand]}"
                        )
                    log(True, f"{tag}: no Boost die in hand, skipping Boost")
                    continue
                resp = cmd_json(f"place {idx}", port=port)
                require(resp.get("placed") is True, f"{tag}: place {idx} failed: {resp}")
                placed.append(wanted)
                log(
                    True,
                    f"{tag}: placed {wanted} hand[{idx}] -> {resp.get('dice')} "
                    f"slot={resp.get('slot')} energy={resp.get('energy')}",
                )
                record(
                    "place_dice",
                    {"tag": tag, "wanted": wanted, "hand_index": idx, "result": resp},
                )
            st = cmd_json("status", port=port)
            board = (st.get("dice") or {}).get("board") or []
            require(
                any(d.get("type") == "Attack" for d in board),
                f"{tag}: Attack die not found on board after place: {board}",
            )
            return placed

        placed_host = place_dice("host", args.host_port)
        placed_client = place_dice("client", args.client_port)
        record("dice_placed", {"host": placed_host, "client": placed_client})

        # Ready Barrier: only client finishes; it must stay in SelectDice.
        finish_client = cmd_json("finish", port=args.client_port)
        require(finish_client.get("ok") is True, f"client finish failed: {finish_client}")
        log(True, f"client: finish -> {finish_client}")
        record("finish_client", finish_client)

        turn_sync_deadline = time.time() + stage_budget(TURN_SYNC_TIMEOUT)
        ready_deadline = min(time.time() + 20.0, turn_sync_deadline)
        client_coop = None
        while time.time() < ready_deadline:
            ensure_alive()
            client_coop = cmd_json("coop_status", port=args.client_port)
            if client_coop.get("local_ready") is True:
                break
            time.sleep(0.3)
        require(
            client_coop is not None and client_coop.get("local_ready") is True,
            f"client local_ready did not become true: {client_coop}",
        )
        time.sleep(2.0)
        ensure_alive()
        client_st = cmd_json("status", port=args.client_port)
        client_coop = cmd_json("coop_status", port=args.client_port)
        require(
            (client_st.get("battle") or {}).get("turn_state") == "SelectDice",
            f"client advanced past SelectDice before host ready: "
            f"turn_state={(client_st.get('battle') or {}).get('turn_state')}",
        )
        require(
            client_coop.get("local_ready") is True,
            f"client local_ready not held: {client_coop.get('local_ready')}",
        )
        log(
            True,
            "client: Ready Barrier held for 2s (still SelectDice, local_ready=True)",
        )
        record(
            "ready_barrier_client_wait",
            {"status": client_st, "coop_status": client_coop},
        )

        # Release Ready Barrier with host finish.
        finish_host = cmd_json("finish", port=args.host_port)
        require(finish_host.get("ok") is True, f"host finish failed: {finish_host}")
        log(True, f"host: finish -> {finish_host}")
        record("finish_host", finish_host)

        # Step 7: wait for Turn 2 SelectDice or early victory, verify damage sync.
        def is_victory_status(st):
            battle = st.get("battle") or {}
            return (
                battle.get("turn_state") in VICTORY_STATES
                or st.get("game_state") in VICTORY_STATES
            )

        def turn2_or_victory(d):
            all_t2 = all(
                (d[t].get("battle") or {}).get("turn_state") == "SelectDice"
                and (d[t].get("battle") or {}).get("turn_count") == 2
                for t in ports
            )
            all_win = all(is_victory_status(d[t]) for t in ports)
            return all_t2 or all_win

        after_turn = wait_both(
            "Turn 2 SelectDice or co-op victory",
            "status",
            turn2_or_victory,
            min(max(0.0, turn_sync_deadline - time.time()), remaining_budget()),
        )
        record("after_turn1", after_turn)
        all_turn2 = all(
            (after_turn[t].get("battle") or {}).get("turn_state") == "SelectDice"
            and (after_turn[t].get("battle") or {}).get("turn_count") == 2
            for t in ports
        )
        victory_reached = False
        if all_turn2:
            e2_host = ((after_turn["host"].get("battle") or {}).get("enemies") or [None])[0]
            e2_client = ((after_turn["client"].get("battle") or {}).get("enemies") or [None])[0]
            require(e2_host is not None and e2_client is not None, "Turn 2 enemy list is empty")
            hp2_host, hp2_client = e2_host.get("hp"), e2_client.get("hp")
            require(
                hp2_host == hp2_client,
                f"Turn 2 first enemy hp mismatch: host={hp2_host} client={hp2_client}",
            )
            require(
                hp2_host < initial_max,
                f"Turn 2 first enemy hp not reduced: hp={hp2_host} initial={initial_max}",
            )
            damage = initial_max - hp2_host
            log(
                True,
                f"Turn 2 SelectDice on both; first enemy hp={hp2_host} "
                f"(damage={damage}, initial={initial_max}) synced across host/client",
            )
            record(
                "turn2_damage_sync",
                {
                    "initial_max": initial_max,
                    "host_enemy": e2_host,
                    "client_enemy": e2_client,
                    "damage": damage,
                },
            )
        else:
            victory_reached = True
            for tag in ports:
                b = after_turn[tag].get("battle") or {}
                log(
                    True,
                    f"{tag}: victory reached during Turn 1: "
                    f"turn_state={b.get('turn_state')} game_state={after_turn[tag].get('game_state')}",
                )
            record("victory_turn1", after_turn)

        # Step 8: authoritative kill and victory sync if battle is still active.
        if victory_reached:
            log(True, "skipping debugkill: victory already reached")
        else:
            kill_resp = cmd_json("debugkill", port=args.host_port)
            require(kill_resp.get("ok") is True, f"host debugkill failed: {kill_resp}")
            log(True, f"host: debugkill -> {kill_resp}")
            record("debugkill", kill_resp)

            final = wait_both(
                "co-op victory state on both instances",
                "status",
                lambda d: all(is_victory_status(d[t]) for t in ports),
                stage_budget(VICTORY_TIMEOUT),
            )
            for tag in ports:
                battle = final[tag].get("battle") or {}
                enemies = battle.get("enemies") or []
                summary = [
                    {"name": e.get("name"), "hp": e.get("hp"), "max": e.get("max"),
                     "dead": e.get("dead")}
                    for e in enemies
                ]
                log(
                    True,
                    f"{tag}: victory turn_state={battle.get('turn_state')} "
                    f"game_state={final[tag].get('game_state')} enemies={summary}",
                )
            final_coop = wait_both(
                "final coop_status snapshot",
                "coop_status",
                lambda d: True,
                stage_budget(VICTORY_TIMEOUT),
            )
            record("victory", {"statuses": final, "coop_status": final_coop})

        # Step 9: isolated save file inspection.
        save_summary = {}
        for tag in ports:
            prefix = ROOT / ".local" / f"prefix-{tag}"
            save_dir = prefix / SAVE_REL
            files = (
                sorted(p.name for p in save_dir.iterdir() if p.is_file())
                if save_dir.is_dir()
                else []
            )
            require(prefix.is_dir(), f"{tag}: isolated prefix missing: {prefix}")
            vanilla_after = {}
            if save_dir.is_dir():
                for p in sorted(save_dir.iterdir()):
                    if p.is_file() and p.name.startswith("SaveData_") and not p.name.startswith("SaveData_COOP_"):
                        st = p.stat()
                        vanilla_after[p.name] = (st.st_mtime_ns, st.st_size)
            require(
                vanilla_after == vanilla_before[tag],
                f"{tag}: vanilla save files changed during co-op! before={vanilla_before[tag]} after={vanilla_after}",
            )
            coop_files = [f for f in files if f.startswith("SaveData_COOP_")]
            require(
                len(coop_files) > 0,
                f"{tag}: expected isolated SaveData_COOP_* file to be written, found files={files}",
            )
            save_summary[tag] = {
                "prefix": str(prefix),
                "save_dir_exists": save_dir.is_dir(),
                "files": files,
                "coop_save_files": coop_files,
                "vanilla_unchanged": True,
            }
            log(
                True,
                f"{tag}: save isolation check pass; prefix={prefix.name} "
                f"coop_files={coop_files} vanilla_unchanged=True",
            )
        require(
            pathlib.Path(save_summary["host"]["prefix"]).resolve()
            != pathlib.Path(save_summary["client"]["prefix"]).resolve(),
            "host and client prefixes resolve to the same directory",
        )
        record("save_isolation", save_summary)

        log(True, "phase 1 first-battle E2E verification passed")
        record("pass", {
            "script": "e2e_phase1_battle.py",
            "elapsed": round(args.timeout - remaining_budget(), 3),
            "seeds": seeds,
            "vanilla_unchanged": True,
        })
        return 0

    except Exception as e:
        log(False, str(e))
        record("error", {"message": str(e)})
        if procs:
            try:
                dump_diagnostics(ports)
            except Exception as diag_err:
                print(f"[ERR] dump_diagnostics failed: {diag_err}", flush=True)
        for tag in procs:
            print(tail_log(tag, 20), flush=True)
        return 1
    finally:
        if args.keep_running:
            log(True, "leaving instances running (stop with scripts/stop-instance.sh all)")
        else:
            log(True, "cleaning up instances")
            stop_all()


if __name__ == "__main__":
    sys.exit(main())
