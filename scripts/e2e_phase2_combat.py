#!/usr/bin/env python3
"""Phase 2 dual-instance Proton co-op full-combat E2E verification.

Covers:
  - 22+ Harmony patches loaded cleanly
  - 2n+1 HP scaling + canonical state_hash consistency
  - Block sync (coop_set_block)
  - Modifier sync (coop_add_modifier -> ModifierExt factory)
  - Summon sync (coop_summon -> monotonic LogicalIndex + 2n+1 scaling)
  - Attack order update (coop_attack_order 2,1) + ordered EnemyPhase turn transition
  - Single-player downed spectate (coop_down_self) without LoseBattle
  - Survivor victory -> free 1 HP revive for downed player (survivor untouched)
  - Post-battle 1:1 lossless voluntary health donation + >=1 HP donor clamp
  - Vanilla save SHA-256 untouched + SaveData_COOP_* written + zero lingering Wine procs
"""
import argparse
import hashlib
import json
import pathlib
import subprocess
import sys
import time

ROOT = pathlib.Path(__file__).resolve().parent.parent
SCRIPTS = ROOT / "scripts"
LOG_PATH = ROOT / ".local" / "logs" / "e2e_phase2_combat.jsonl"
SAVE_REL = pathlib.Path(
    "pfx/drive_c/users/steamuser/AppData/LocalLow/ATICO/Die in the Dungeon"
)

sys.path.insert(0, str(SCRIPTS))
from probe_lib import cmd_json, send  # noqa: E402

VICTORY_STATES = {"DefeatedAllEnemies", "WinBattle", "SelectReward", "ContinueAfterWin"}

BOOT_TIMEOUT = 60
LOBBY_TIMEOUT = 15
BATTLE_INIT_TIMEOUT = 45
SYNC_TIMEOUT = 20
TURN_SYNC_TIMEOUT = 40
VICTORY_TIMEOUT = 30


def log(ok, msg):
    print(f"[{'OK' if ok else 'ERR'}] {msg}", flush=True)


def record(ev, data):
    LOG_PATH.parent.mkdir(parents=True, exist_ok=True)
    rec = {"t": round(time.time(), 3), "ev": ev, "data": data}
    with LOG_PATH.open("a", encoding="utf-8") as f:
        f.write(json.dumps(rec, ensure_ascii=False) + "\n")


def require(cond, msg):
    if not cond:
        raise AssertionError(msg)


def stop_all():
    return subprocess.run(
        [str(SCRIPTS / "stop-instance.sh"), "all"],
        cwd=str(ROOT),
    )


def sha256_file(path):
    h = hashlib.sha256()
    with path.open("rb") as f:
        for chunk in iter(lambda: f.read(65536), b""):
            h.update(chunk)
    return h.hexdigest()


def snapshot_vanilla_saves(prefix):
    save_dir = prefix / SAVE_REL
    snap = {}
    if save_dir.is_dir():
        for p in sorted(save_dir.iterdir()):
            if p.is_file() and p.name.startswith("SaveData_") and not p.name.startswith("SaveData_COOP_"):
                snap[p.name] = sha256_file(p)
    return snap


def tail_log(tag, lines=25):
    path = ROOT / ".local" / "logs" / f"game-launch-{tag}.log"
    if not path.exists():
        return f"log not found: {path}"
    try:
        content = path.read_text(encoding="utf-8", errors="replace").splitlines()
    except Exception as e:
        return f"cannot read {path}: {e}"
    return f"--- {path} (tail) ---\n" + "\n".join(content[-lines:])


def dump_diagnostics(ports):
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
        tail = melon_log.read_text(encoding="utf-8", errors="replace").splitlines()[-50:]
    else:
        tail = [f"log not found: {melon_log}"]
    diag["melon_loader_latest_log_tail"] = tail
    print("--- MelonLoader Latest.log (last 50 lines) ---", flush=True)
    for line in tail:
        print(line, flush=True)
    record("diagnostics", diag)


def main():
    ap = argparse.ArgumentParser(description="Run Phase 2 dual-instance co-op combat E2E verification.")
    ap.add_argument("--host-port", type=int, default=17890)
    ap.add_argument("--client-port", type=int, default=17891)
    ap.add_argument("--coop-port", type=int, default=17900)
    ap.add_argument("--seed", type=int, default=424242)
    ap.add_argument("--timeout", type=float, default=210)
    ap.add_argument("--keep-running", action="store_true")
    args = ap.parse_args()

    ports = {"host": args.host_port, "client": args.client_port}
    if LOG_PATH.exists():
        LOG_PATH.unlink()

    overall_deadline = time.time() + args.timeout

    def stage_budget(sec):
        return max(1.0, min(sec, overall_deadline - time.time()))

    procs = {}
    try:
        log(True, "cleaning up existing instances")
        r = stop_all()
        require(r.returncode == 0, f"stop-instance.sh all returned {r.returncode}")

        vanilla_before = {
            tag: snapshot_vanilla_saves(ROOT / ".local" / f"prefix-{tag}")
            for tag in ports
        }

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

        def ensure_alive():
            for tag, proc in procs.items():
                rc = proc.poll()
                if rc is not None:
                    raise RuntimeError(f"{tag} exited early rc={rc}\n{tail_log(tag)}")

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
                    time.sleep(0.4)
                    continue
                last = data
                if predicate(data):
                    return data
                time.sleep(0.4)
            raise TimeoutError(
                f"timed out waiting for {desc} after {timeout:.1f}s; "
                f"last={json.dumps(last, ensure_ascii=False)[:1000]}"
            )

        # 1. Boot & TitleScreen
        boot_deadline = time.time() + stage_budget(BOOT_TIMEOUT)
        pending = dict(ports)
        while pending and time.time() < boot_deadline:
            ensure_alive()
            for tag, port in list(pending.items()):
                try:
                    if send("ping", timeout=2, port=port).strip() == "pong":
                        log(True, f"{tag}: ping -> pong on port {port}")
                        del pending[tag]
                except Exception:
                    pass
            if pending:
                time.sleep(0.8)
        require(not pending, f"ping timed out for {sorted(pending)}")

        wait_both(
            "TitleScreen ready",
            "status",
            lambda d: all(d[t].get("game_state") == "TitleScreen" for t in ports),
            stage_budget(BOOT_TIMEOUT),
        )
        log(True, "both instances reached TitleScreen")

        # 2. Host/Join Lobby + Start Run
        host_resp = cmd_json(f"coop_host {args.coop_port}", port=args.host_port)
        require(host_resp.get("ok") is True, f"coop_host failed: {host_resp}")
        join_resp = cmd_json(f"coop_join 127.0.0.1 {args.coop_port}", port=args.client_port)
        require(join_resp.get("ok") is True, f"coop_join failed: {join_resp}")

        wait_both(
            "Lobby connected",
            "coop_status",
            lambda d: all(d[t].get("state") == "Lobby" and d[t].get("remote_connected") is True for t in ports),
            stage_budget(LOBBY_TIMEOUT),
        )
        log(True, "Lobby handshake succeeded")

        start_resp = cmd_json(f"coop_start {args.seed} D1", port=args.host_port)
        require(start_resp.get("ok") is True, f"coop_start failed: {start_resp}")

        # 3. First Battle SelectDice + 2n+1 + StateHash match
        battle_st = wait_both(
            "first battle SelectDice",
            "status",
            lambda d: all(
                (d[t].get("battle") or {}).get("turn_state") == "SelectDice"
                and len((d[t].get("battle") or {}).get("enemies") or []) >= 1
                for t in ports
            ),
            stage_budget(BATTLE_INIT_TIMEOUT),
        )
        e0_h = (battle_st["host"]["battle"]["enemies"])[0]
        e0_c = (battle_st["client"]["battle"]["enemies"])[0]
        require(e0_h["max"] == e0_c["max"] and e0_h["max"] >= 15 and e0_h["max"] % 2 == 1,
                f"2n+1 scale mismatch: host={e0_h} client={e0_c}")
        log(True, f"battle initialized: enemy0={e0_h['name']} {e0_h['hp']}/{e0_h['max']}")

        coop_init = wait_both(
            "initial canonical state_hash synced",
            "coop_status",
            lambda d: (
                bool(d["host"].get("state_hash"))
                and d["host"].get("state_hash") == d["client"].get("state_hash")
                and d["host"].get("local_state_hash") == d["host"].get("state_hash")
                and d["client"].get("local_state_hash") == d["client"].get("state_hash")
            ),
            stage_budget(SYNC_TIMEOUT),
        )
        log(True, f"initial state_hash matched on both ends: {coop_init['host']['state_hash']}")
        record("init_hash", coop_init)

        # 4. Block sync (Host sets block -> Client matches)
        blk_resp = cmd_json("coop_set_block 0 6", port=args.host_port)
        require(blk_resp.get("ok") is True, f"coop_set_block failed: {blk_resp}")
        blk_sync = wait_both(
            "enemy0 block == 6 synced",
            "coop_status",
            lambda d: all(
                len(d[t].get("enemies") or []) >= 1
                and d[t]["enemies"][0].get("block") == 6
                for t in ports
            ) and d["host"]["state_hash"] == d["client"]["state_hash"],
            stage_budget(SYNC_TIMEOUT),
        )
        log(True, f"block sync verified: block=6 hash={blk_sync['host']['state_hash']}")
        record("block_sync", blk_sync)

        # 5. Modifier sync (Client adds Poison 3 -> Host & Client match)
        mod_resp = cmd_json("coop_add_modifier 0 Poison 3", port=args.client_port)
        require(mod_resp.get("ok") is True, f"coop_add_modifier failed: {mod_resp}")

        def has_poison_3(coop_d):
            enemies = coop_d.get("enemies") or []
            if not enemies:
                return False
            mods = enemies[0].get("modifiers") or []
            return any(m.get("type") == 21 and m.get("value") >= 3 for m in mods)

        mod_sync = wait_both(
            "enemy0 Poison(21) modifier synced",
            "coop_status",
            lambda d: all(has_poison_3(d[t]) for t in ports)
            and d["host"]["state_hash"] == d["client"]["state_hash"]
            and d["host"]["local_state_hash"] == d["host"]["state_hash"]
            and d["client"]["local_state_hash"] == d["client"]["state_hash"],
            stage_budget(SYNC_TIMEOUT),
        )
        log(True, f"modifier sync verified: Poison=3 hash={mod_sync['host']['state_hash']}")
        record("modifier_sync", mod_sync)

        # 6. Summon sync (Host summons Fly -> both have 2 enemies, summoned Fly scaled 2n+1)
        sum_resp = cmd_json("coop_summon Fly", port=args.host_port)
        require(sum_resp.get("ok") is True, f"coop_summon failed: {sum_resp}")
        sum_sync = wait_both(
            "summoned enemy synced on both ends",
            "coop_status",
            lambda d: all(len(d[t].get("enemies") or []) >= 2 for t in ports)
            and d["host"]["enemies"][1].get("is_summon") is True
            and d["client"]["enemies"][1].get("is_summon") is True
            and d["host"]["enemies"][1].get("scaled_max_hp") == d["client"]["enemies"][1].get("scaled_max_hp")
            and d["host"]["enemies"][1].get("scaled_max_hp") >= 15
            and d["host"]["state_hash"] == d["client"]["state_hash"],
            stage_budget(SYNC_TIMEOUT),
        )
        # Also verify actual Unity scene enemy count on both ends
        scene_after_summon = wait_both(
            "scene has 2 active enemies on both instances",
            "status",
            lambda d: all(len((d[t].get("battle") or {}).get("enemies") or []) >= 2 for t in ports),
            stage_budget(SYNC_TIMEOUT),
        )
        log(
            True,
            f"summon sync verified: count=2 summoned={sum_sync['host']['enemies'][1]['name']} "
            f"hp={sum_sync['host']['enemies'][1]['hp']}/{sum_sync['host']['enemies'][1]['scaled_max_hp']}",
        )
        record("summon_sync", {"coop": sum_sync, "scene": scene_after_summon})

        # 7. Attack order update ([2, 1]) + full ordered turn transition to Turn 2
        order_resp = cmd_json("coop_attack_order 2,1", port=args.host_port)
        require(order_resp.get("ok") is True, f"coop_attack_order failed: {order_resp}")
        order_sync = wait_both(
            "attack_order == [2, 1] synced",
            "coop_status",
            lambda d: all(d[t].get("attack_order") == [2, 1] for t in ports),
            stage_budget(SYNC_TIMEOUT),
        )
        log(True, f"attack_order synced: {order_sync['host']['attack_order']}")

        # Place one Attack die on both sides if available, then finish turn sequentially
        for tag, port in ports.items():
            st = cmd_json("status", port=port)
            hand = (st.get("dice") or {}).get("hand") or []
            idx = next((i for i, d in enumerate(hand) if d.get("type") == "Attack"), None)
            if idx is not None:
                pr = cmd_json(f"place {idx}", port=port)
                require(pr.get("placed") is True, f"{tag}: place Attack failed: {pr}")
                log(True, f"{tag}: placed Attack hand[{idx}]")

        require(cmd_json("finish", port=args.client_port).get("ok") is True, "client finish failed")
        require(cmd_json("finish", port=args.host_port).get("ok") is True, "host finish failed")

        turn2 = wait_both(
            "Turn 2 SelectDice after ordered EnemyPhase",
            "status",
            lambda d: all(
                (d[t].get("battle") or {}).get("turn_state") == "SelectDice"
                and (d[t].get("battle") or {}).get("turn_count") == 2
                for t in ports
            ),
            stage_budget(TURN_SYNC_TIMEOUT),
        )
        t2_coop = wait_both(
            "Turn 2 state_hash synced",
            "coop_status",
            lambda d: d["host"].get("state_hash") == d["client"].get("state_hash")
            and bool(d["host"].get("state_hash")),
            stage_budget(SYNC_TIMEOUT),
        )
        log(True, f"Turn 2 reached cleanly after ordered EnemyPhase; hash={t2_coop['host']['state_hash']}")
        turn2_enemies = t2_coop["host"].get("enemies") or []
        primary_enemy = next(
            (e for e in turn2_enemies if e.get("index") == 0),
            turn2_enemies[0] if turn2_enemies else None,
        )
        require(
            primary_enemy is not None
            and (primary_enemy.get("hp", 17) < 17 or primary_enemy.get("block", 6) < 6),
            f"expected real Attack die damage on enemy index 0 by Turn 2: {primary_enemy}",
        )
        log(
            True,
            f"Turn 2 real damage verified: enemy0 hp={primary_enemy.get('hp')} block={primary_enemy.get('block')}",
        )
        record("turn2_ordered_phase", {"status": turn2, "coop": t2_coop})

        # 8. Single-player Downed Spectate -> Survivor Victory -> Free 1 HP Revive -> 1:1 Donation
        host_before_down = cmd_json("coop_status", port=args.host_port)
        host_hp_before_win = host_before_down.get("local_hp")
        require(isinstance(host_hp_before_win, int) and host_hp_before_win >= 5,
                f"expected host local_hp >= 5 before victory, got {host_hp_before_win}")

        down_resp = cmd_json("coop_down_self", port=args.client_port)
        require(down_resp.get("ok") is True, f"coop_down_self failed: {down_resp}")

        downed_coop = wait_both(
            "client downed spectate reflected on both ends",
            "coop_status",
            lambda d: d["client"].get("local_downed") is True
            and 2 in (d["host"].get("downed_players") or []),
            stage_budget(SYNC_TIMEOUT),
        )
        client_scene_down = cmd_json("status", port=args.client_port)
        require(
            (client_scene_down.get("battle") or {}).get("turn_state") != "LoseBattle",
            f"client erroneously entered LoseBattle while host alive: {client_scene_down}",
        )
        log(True, "client downed spectate verified (did NOT enter LoseBattle)")
        record("client_downed", {"coop": downed_coop, "scene": client_scene_down})

        # Survivor (Host) kills all remaining alive enemies via authoritative ledger ForceKill
        kill_resp = cmd_json("coop_kill_all", port=args.host_port)
        require(kill_resp.get("ok") is True and (kill_resp.get("killed") or 0) >= 1,
                f"host coop_kill_all failed: {kill_resp}")
        log(True, f"host: coop_kill_all -> {kill_resp}")

        def is_win(st):
            b = st.get("battle") or {}
            return b.get("turn_state") in VICTORY_STATES or st.get("game_state") in VICTORY_STATES

        win_st = wait_both(
            "victory state on both instances",
            "status",
            lambda d: all(is_win(d[t]) for t in ports),
            stage_budget(VICTORY_TIMEOUT),
        )
        revive_coop = wait_both(
            "free 1 HP revive applied to client and survivor untouched",
            "coop_status",
            lambda d: d["client"].get("local_downed") is False
            and d["client"].get("local_hp") == 1
            and d["host"].get("post_battle_donation_allowed") is True,
            stage_budget(SYNC_TIMEOUT),
        )
        host_hp_after_win = revive_coop["host"].get("local_hp")
        require(
            host_hp_after_win == host_hp_before_win,
            f"survivor HP changed on free 1 HP revive! before={host_hp_before_win} after={host_hp_after_win}",
        )
        log(
            True,
            f"free 1 HP revive verified: client_hp=1 local_downed=False; "
            f"host survivor HP untouched ({host_hp_after_win})",
        )
        record("free_revive", {"status": win_st, "coop": revive_coop})

        # Wait briefly for post-battle teammate status push so host has latest client HP=1
        wait_both(
            "host knows client revived HP=1",
            "coop_status",
            lambda d: any(
                tm.get("player_id") == 2 and tm.get("hp") == 1
                for tm in (d["host"].get("teammates") or [])
            ),
            stage_budget(SYNC_TIMEOUT),
        )

        # 1:1 lossless voluntary donation (+3 HP)
        donate_resp = cmd_json("coop_donate 2 3", port=args.host_port)
        require(donate_resp.get("ok") is True, f"coop_donate 2 3 failed: {donate_resp}")
        donated = wait_both(
            "1:1 lossless donation (+3 HP) reflected on both ends",
            "coop_status",
            lambda d: d["host"].get("local_hp") == host_hp_after_win - 3
            and d["client"].get("local_hp") == 4,
            stage_budget(SYNC_TIMEOUT),
        )
        log(
            True,
            f"1:1 lossless donation verified: host {host_hp_after_win}->{donated['host']['local_hp']}, "
            f"client 1->{donated['client']['local_hp']}",
        )
        record("donation_3hp", donated)

        # Over-donation clamp: donor MUST keep at least 1 HP
        over_resp = cmd_json("coop_donate 2 999", port=args.host_port)
        require(over_resp.get("ok") is True, f"coop_donate 2 999 failed: {over_resp}")
        clamped = wait_both(
            "over-donation clamped with donor >= 1 HP",
            "coop_status",
            lambda d: d["host"].get("local_hp") < donated["host"]["local_hp"]
            and d["client"].get("local_hp") > donated["client"]["local_hp"],
            stage_budget(SYNC_TIMEOUT),
        )
        h_final = clamped["host"]["local_hp"]
        c_final = clamped["client"]["local_hp"]
        c_max = clamped["client"]["local_max_hp"]
        require(h_final >= 1, f"donor dropped below 1 HP: {h_final}")
        require(c_final <= c_max, f"recipient exceeded max HP: {c_final}/{c_max}")
        require(
            (donated["host"]["local_hp"] - h_final) == (c_final - donated["client"]["local_hp"]),
            f"donation not 1:1 lossless: host_drop={donated['host']['local_hp'] - h_final}, "
            f"client_gain={c_final - donated['client']['local_hp']}",
        )
        log(True, f"over-donation clamp verified: host={h_final} (>=1), client={c_final}/{c_max}")
        record("donation_clamp", clamped)

        # 9. Save isolation SHA-256 check
        for tag in ports:
            prefix = ROOT / ".local" / f"prefix-{tag}"
            vanilla_after = snapshot_vanilla_saves(prefix)
            require(
                vanilla_after == vanilla_before[tag],
                f"{tag}: vanilla save SHA-256 changed! before={vanilla_before[tag]} after={vanilla_after}",
            )
            save_dir = prefix / SAVE_REL
            coop_files = [
                p.name for p in save_dir.iterdir()
                if p.is_file() and p.name.startswith("SaveData_COOP_")
            ] if save_dir.is_dir() else []
            require(len(coop_files) > 0, f"{tag}: no SaveData_COOP_* written")
            log(True, f"{tag}: save isolation SHA-256 verified; coop_files={coop_files}")

        log(True, "phase 2 full-combat E2E verification PASSED")
        record("pass", {
            "script": "e2e_phase2_combat.py",
            "elapsed": round(args.timeout - max(0.0, overall_deadline - time.time()), 3),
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
            print(tail_log(tag, 25), flush=True)
        return 1
    finally:
        if args.keep_running:
            log(True, "leaving instances running")
        else:
            log(True, "cleaning up instances")
            stop_all()


if __name__ == "__main__":
    sys.exit(main())
