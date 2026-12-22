#!/usr/bin/env python3
"""Phase 2.5 dual-instance Proton co-op support E2E verification.

Covers:
  - 29+ Harmony patches loaded cleanly (patch_failed == 0) on both ends
  - Compliance interceptor real probe increments blocked counters
  - Unlockables ForceAllUnlockedAndSeen verified
  - Gift dice: sender hand/energy charged, receiver board mirror without energy cost,
    Host ack Placed, receiver Reject restores sender hand/energy and cancels Ready
  - Gift dice retained through resolution (Attack gift damages shared enemy),
    cleaned at Turn 2 with zero pile pollution and matching state_hash
  - Cross-player support potion (Block / Energy) consumed on sender, acked, applied on receiver
  - Sticky save isolation after coop_stop; trigger save keeps vanilla SHA-256 untouched
    and only writes SaveData_COOP_slot*.bytes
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
LOG_PATH = ROOT / ".local" / "logs" / "e2e_phase25_support.jsonl"
SAVE_REL = pathlib.Path(
    "pfx/drive_c/users/steamuser/AppData/LocalLow/ATICO/Die in the Dungeon"
)

sys.path.insert(0, str(SCRIPTS))
from probe_lib import cmd_json, send  # noqa: E402

BOOT_TIMEOUT = 60
LOBBY_TIMEOUT = 15
BATTLE_INIT_TIMEOUT = 45
SYNC_TIMEOUT = 20
TURN_SYNC_TIMEOUT = 45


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


def snapshot_coop_saves(prefix):
    save_dir = prefix / SAVE_REL
    snap = {}
    if save_dir.is_dir():
        for p in sorted(save_dir.iterdir()):
            if p.is_file() and p.name.startswith("SaveData_COOP_"):
                st = p.stat()
                snap[p.name] = (sha256_file(p), st.st_mtime_ns, st.st_size)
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
        for cmd, use_json in (("status", True), ("coop_status", True), ("events 30", False)):
            try:
                info[cmd] = cmd_json(cmd, timeout=5, port=port) if use_json else send(cmd, timeout=5, port=port)
            except Exception as e:
                info[cmd] = f"ERR {e}"
        diag["instances"][tag] = info
        print(f"--- diagnostics {tag} port={port} ---", flush=True)
        for cmd in ("status", "coop_status", "events 30"):
            value = info[cmd]
            text = value if isinstance(value, str) else json.dumps(value, ensure_ascii=False)
            print(f"[{cmd}] {text[:5000]}", flush=True)

    melon_log = ROOT / ".local" / "game" / "MelonLoader" / "Latest.log"
    if melon_log.exists():
        tail = melon_log.read_text(encoding="utf-8", errors="replace").splitlines()[-60:]
    else:
        tail = [f"log not found: {melon_log}"]
    diag["melon_loader_latest_log_tail"] = tail
    print("--- MelonLoader Latest.log (last 60 lines) ---", flush=True)
    for line in tail:
        print(line, flush=True)
    record("diagnostics", diag)


def lingering_processes():
    try:
        out = subprocess.check_output(["ps", "-eo", "pid=,args="], text=True)
    except Exception:
        return []
    hits = []
    needle = str(ROOT / ".local" / "prefix")
    for line in out.splitlines():
        if needle in line and "e2e_phase25_support.py" not in line:
            hits.append(line.strip())
    return hits


def main():
    ap = argparse.ArgumentParser(description="Run Phase 2.5 dual-instance co-op support E2E verification.")
    ap.add_argument("--host-port", type=int, default=17890)
    ap.add_argument("--client-port", type=int, default=17891)
    ap.add_argument("--coop-port", type=int, default=17900)
    ap.add_argument("--seed", type=int, default=424242)
    ap.add_argument("--timeout", type=float, default=240)
    ap.add_argument("--keep-running", action="store_true")
    args = ap.parse_args()

    ports = {"host": args.host_port, "client": args.client_port}
    if LOG_PATH.exists():
        LOG_PATH.unlink()

    started_at = time.time()
    overall_deadline = started_at + args.timeout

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
                f"last={json.dumps(last, ensure_ascii=False)[:1400]}"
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

        # 2. Host/Join Lobby
        host_resp = cmd_json(f"coop_host {args.coop_port}", port=args.host_port)
        require(host_resp.get("ok") is True, f"coop_host failed: {host_resp}")
        join_resp = cmd_json(f"coop_join 127.0.0.1 {args.coop_port}", port=args.client_port)
        require(join_resp.get("ok") is True, f"coop_join failed: {join_resp}")

        lobby = wait_both(
            "Lobby connected",
            "coop_status",
            lambda d: all(
                d[t].get("state") == "Lobby"
                and d[t].get("remote_connected") is True
                and d[t].get("patch_succeeded", 0) >= 29
                for t in ports
            ),
            stage_budget(LOBBY_TIMEOUT),
        )

        # 3. Patch & compliance gate + unlockables verification
        for tag in ports:
            cs = lobby[tag]
            require(cs.get("patch_failed") == 0, f"{tag}: patch_failed={cs.get('patch_failed')} failures={cs.get('patch_failures')}")
            require(cs.get("patch_succeeded", 0) >= 29, f"{tag}: patch_succeeded={cs.get('patch_succeeded')}")
            require(cs.get("unlock_force_mode") in ("Default", "ForceAllUnlockedAndSeen"),
                    f"{tag}: unlock_force_mode={cs.get('unlock_force_mode')}")
            if cs.get("unlock_force_mode") == "ForceAllUnlockedAndSeen":
                require(cs.get("unlockables_verified") is True, f"{tag}: unlockables_verified={cs.get('unlockables_verified')}")
            else:
                require(cs.get("force_all_unlocked") is False, f"{tag}: force_all_unlocked should be false in default mode")
            log(True,
                f"{tag}: patches ok={cs.get('patch_succeeded')} failed=0 "
                f"unlockables_verified={cs.get('unlockables_verified')} unlocked_chars={cs.get('unlocked_characters')}")

        compliance_before = {t: lobby[t].get("compliance_blocked", 0) for t in ports}
        probe_host = cmd_json("coop_test_compliance", port=args.host_port)
        probe_client = cmd_json("coop_test_compliance", port=args.client_port)
        require(probe_host.get("ok") is True and probe_client.get("ok") is True,
                f"coop_test_compliance failed: host={probe_host} client={probe_client}")
        require((probe_host.get("achievements_delta", 0) + probe_host.get("leaderboards_delta", 0)
                 + probe_host.get("stats_delta", 0)) >= 1,
                f"host compliance probe did not block protected call: {probe_host}")
        require((probe_client.get("achievements_delta", 0) + probe_client.get("leaderboards_delta", 0)
                 + probe_client.get("stats_delta", 0)) >= 1,
                f"client compliance probe did not block protected call: {probe_client}")
        compliance_after_data = wait_both(
            "compliance blocked counters increased",
            "coop_status",
            lambda d: all(
                d[t].get("compliance_blocked", 0) > compliance_before[t]
                and d[t].get("compliance_blocked_counts", {}).get("achievements", 0) >= 1
                for t in ports
            ),
            stage_budget(SYNC_TIMEOUT),
        )
        log(True, f"compliance probe verified: host={probe_host} client={probe_client}")
        record("patch_compliance_unlock", {
            "lobby": lobby,
            "probe_host": probe_host,
            "probe_client": probe_client,
            "after": compliance_after_data,
        })

        # 4. Start shared run -> first battle SelectDice
        start_resp = cmd_json(f"coop_start {args.seed} D1", port=args.host_port)
        require(start_resp.get("ok") is True, f"coop_start failed: {start_resp}")

        battle_st = wait_both(
            "first battle SelectDice",
            "status",
            lambda d: all(
                (d[t].get("battle") or {}).get("turn_state") == "SelectDice"
                and (d[t].get("battle") or {}).get("turn_count") == 1
                and len((d[t].get("battle") or {}).get("enemies") or []) >= 1
                for t in ports
            ),
            stage_budget(BATTLE_INIT_TIMEOUT),
        )
        e0 = (battle_st["host"]["battle"]["enemies"])[0]
        e0_client = (battle_st["client"]["battle"]["enemies"])[0]
        require(e0["max"] == e0_client["max"] and e0["max"] % 2 == 1 and e0["max"] >= 15,
                f"2n+1 HP scaling mismatch: host={e0} client={e0_client}")
        initial_enemy_hp = e0["hp"]
        log(True, f"battle initialized: enemy0={e0['name']} {e0['hp']}/{e0['max']}")

        init_coop = wait_both(
            "initial state_hash synced",
            "coop_status",
            lambda d: bool(d["host"].get("state_hash"))
            and d["host"].get("state_hash") == d["client"].get("state_hash"),
            stage_budget(SYNC_TIMEOUT),
        )
        log(True, f"initial state_hash matched: {init_coop['host']['state_hash']}")

        # 5. Gift -> Reject -> refund + Ready cancel
        host_before = init_coop["host"]
        client_before = init_coop["client"]
        host_hand_before = host_before.get("local_hand") or []
        host_hand_count_before = host_before.get("local_hand_count", 0)
        host_energy_before = host_before.get("local_energy", 0)
        host_total_before_gift = host_before.get("local_total_dice", 0)
        client_energy_before = client_before.get("local_energy", 0)
        client_hand_count_before = client_before.get("local_hand_count", 0)
        require(host_hand_count_before >= 1, f"host has no hand dice: {host_hand_before}")
        gift_cost = host_hand_before[0].get("energy_cost", 0)

        gift_resp = cmd_json("coop_gift_dice 0 2", port=args.host_port)
        require(gift_resp.get("ok") is True, f"coop_gift_dice failed: {gift_resp}")
        reject_gift_id = gift_resp["gift_id"]
        log(True, f"host sent gift {reject_gift_id} cost={gift_cost}")

        gift_placed = wait_both(
            "gift placed and acked",
            "coop_status",
            lambda d: any(g.get("gift_id") == reject_gift_id and g.get("status") == "Placed"
                          for g in (d["host"].get("sent_gifts") or []))
            and any(g.get("gift_id") == reject_gift_id
                    for g in (d["client"].get("received_gifts") or []))
            and d["host"].get("local_hand_count") == host_hand_count_before - 1
            and d["host"].get("local_energy") == host_energy_before - gift_cost
            and d["client"].get("local_energy") == client_energy_before
            and d["client"].get("local_hand_count") == client_hand_count_before,
            stage_budget(SYNC_TIMEOUT),
        )
        client_gift = next(g for g in gift_placed["client"]["received_gifts"] if g["gift_id"] == reject_gift_id)
        require(client_gift.get("status") == "Placed", f"client gift not placed: {client_gift}")
        log(True,
            f"gift Placed: host hand {host_hand_count_before}->{gift_placed['host']['local_hand_count']} "
            f"energy {host_energy_before}->{gift_placed['host']['local_energy']}, "
            f"client energy untouched={gift_placed['client']['local_energy']} "
            f"slot=({client_gift.get('slot_x')},{client_gift.get('slot_y')})")
        record("gift_placed", {"gift": reject_gift_id, "coop": gift_placed})

        ready_host = cmd_json("coop_ready true", port=args.host_port)
        require(ready_host.get("ok") is True and ready_host.get("ready") is True, f"host ready failed: {ready_host}")
        wait_both(
            "host local_ready true",
            "coop_status",
            lambda d: d["host"].get("local_ready") is True,
            stage_budget(SYNC_TIMEOUT),
        )
        log(True, "host local_ready=True before client reject")

        reject_resp = cmd_json(f"coop_reject_gift {reject_gift_id}", port=args.client_port)
        require(reject_resp.get("ok") is True, f"coop_reject_gift failed: {reject_resp}")

        rejected = wait_both(
            "gift rejected, sender refunded, host ready cancelled",
            "coop_status",
            lambda d: not any(g.get("gift_id") == reject_gift_id for g in (d["client"].get("received_gifts") or []))
            and any(g.get("gift_id") == reject_gift_id and g.get("status") == "Rejected"
                    for g in (d["host"].get("sent_gifts") or []))
            and d["host"].get("local_hand_count") == host_hand_count_before
            and d["host"].get("local_energy") == host_energy_before
            and d["host"].get("local_ready") is False
            and d["client"].get("local_energy") == client_energy_before
            and d["client"].get("local_hand_count") == client_hand_count_before,
            stage_budget(SYNC_TIMEOUT),
        )
        log(True,
            f"reject verified: client gift removed, host hand/energy restored "
            f"({rejected['host']['local_hand_count']}/{rejected['host']['local_energy']}), "
            f"host local_ready={rejected['host']['local_ready']}")
        record("gift_rejected", {"gift": reject_gift_id, "coop": rejected})

        # 6. Gift Attack retained through resolution + zero pile pollution
        host_now = cmd_json("coop_status", port=args.host_port)
        client_now = cmd_json("coop_status", port=args.client_port)
        client_total_before_gift = client_now.get("local_total_dice", 0)
        client_piles_before_gift = client_now.get("local_piles", {})
        host_hand = host_now.get("local_hand") or []
        attack_idx = next((d.get("hand_index") for d in host_hand if d.get("dice_type") == "Attack"), None)
        require(attack_idx is not None, f"host has no Attack die after refund: {host_hand}")

        kept_resp = cmd_json(f"coop_gift_dice {attack_idx} 2 4 4", port=args.host_port)
        require(kept_resp.get("ok") is True, f"coop_gift_dice retained failed: {kept_resp}")
        kept_gift_id = kept_resp["gift_id"]
        kept_placed = wait_both(
            "retained Attack gift placed at (4,4) and acked",
            "coop_status",
            lambda d: any(g.get("gift_id") == kept_gift_id and g.get("status") == "Placed"
                          and g.get("slot_x") == 4 and g.get("slot_y") == 4
                          for g in (d["host"].get("sent_gifts") or []))
            and any(g.get("gift_id") == kept_gift_id
                    for g in (d["client"].get("received_gifts") or [])),
            stage_budget(SYNC_TIMEOUT),
        )
        require((kept_placed["client"].get("local_total_dice", 0)) >= client_total_before_gift,
                f"client did not receive gift die on board: before={client_total_before_gift} "
                f"now={kept_placed['client'].get('local_total_dice')} piles={kept_placed['client'].get('local_piles')}")
        log(True, f"Attack gift {kept_gift_id} placed at (4,4) on client board")
        record("gift_retained_placed", {"gift": kept_gift_id, "coop": kept_placed})

        require(cmd_json("coop_ready true", port=args.host_port).get("ok") is True, "host ready failed (retained)")
        require(cmd_json("coop_ready true", port=args.client_port).get("ok") is True, "client ready failed (retained)")

        turn2 = wait_both(
            "Turn 2 SelectDice after gifted Attack resolution",
            "status",
            lambda d: all(
                (d[t].get("battle") or {}).get("turn_state") == "SelectDice"
                and (d[t].get("battle") or {}).get("turn_count") == 2
                for t in ports
            ),
            stage_budget(TURN_SYNC_TIMEOUT),
        )
        turn2_coop = wait_both(
            "Turn 2 state_hash synced and support state cleaned",
            "coop_status",
            lambda d: bool(d["host"].get("state_hash"))
            and d["host"].get("state_hash") == d["client"].get("state_hash")
            and d["host"].get("local_state_hash") == d["host"].get("state_hash")
            and d["client"].get("local_state_hash") == d["client"].get("state_hash")
            and len(d["client"].get("received_gifts") or []) == 0
            and len(d["host"].get("sent_gifts") or []) == 0,
            stage_budget(SYNC_TIMEOUT),
        )
        enemy_t2h = (turn2_coop["host"].get("enemies") or [{}])[0]
        enemy_t2c = (turn2_coop["client"].get("enemies") or [{}])[0]
        require(enemy_t2h.get("hp") == enemy_t2c.get("hp"),
                f"Turn2 enemy hp mismatch: host={enemy_t2h} client={enemy_t2c}")
        require(enemy_t2h.get("hp", initial_enemy_hp) < initial_enemy_hp,
                f"gifted Attack did not damage shared enemy: hp={enemy_t2h.get('hp')} initial={initial_enemy_hp}")
        client_piles_t2 = turn2_coop["client"].get("local_piles", {})
        client_total_t2 = turn2_coop["client"].get("local_total_dice", 0)
        host_total_t2 = turn2_coop["host"].get("local_total_dice", 0)
        require(client_total_t2 == client_total_before_gift,
                f"client pile pollution after turn cleanup: before={client_total_before_gift} "
                f"after={client_total_t2} before_piles={client_piles_before_gift} after_piles={client_piles_t2}")
        require(host_total_t2 == host_total_before_gift,
                f"host gifted die permanently lost after resolution: before={host_total_before_gift} "
                f"after={host_total_t2} piles={turn2_coop['host'].get('local_piles')}")
        log(True,
            f"Turn 2 clean: enemy hp {initial_enemy_hp}->{enemy_t2h.get('hp')} both ends, "
            f"client gifts cleared, client_total={client_total_t2} piles={client_piles_t2}, "
            f"host_total={host_total_t2}")
        record("gift_resolution_cleanup", {"status": turn2, "coop": turn2_coop})

        # 7. Cross-player support potion
        host_potions_before = cmd_json("coop_status", port=args.host_port)
        client_pre_potion = cmd_json("coop_status", port=args.client_port)
        ack_before = host_potions_before.get("support_potion_acks", 0)

        potion_results = []
        for title, effect_kind in (("Block", "Block"), ("Energy", "Energy")):
            give = cmd_json(f"coop_give_potion {title}", port=args.host_port)
            require(give.get("ok") is True, f"coop_give_potion {title} failed: {give}")
            granted = wait_both(
                f"{title} runestone granted",
                "coop_status",
                lambda d, t=title, ek=effect_kind: any(
                    p.get("title", "").lower() == t.lower()
                    and p.get("can_target_teammate") is True
                    and any(e.get("kind") == ek for e in (p.get("effects") or []))
                    for p in (d["host"].get("local_potions") or [])
                ),
                stage_budget(SYNC_TIMEOUT),
            )
            host_potion = next(
                p for p in granted["host"]["local_potions"]
                if p.get("title", "").lower() == title.lower()
            )
            host_potion_idx = host_potion["index"]
            expected_amount = sum(
                int(e.get("amount", 0)) for e in (host_potion.get("effects") or [])
                if e.get("kind") == effect_kind
            )
            require(expected_amount > 0, f"{title} support effects missing {effect_kind}: {host_potion}")

            client_pre = cmd_json("coop_status", port=args.client_port)
            if effect_kind == "Block":
                stat_before = client_pre.get("local_player_block", 0)
                stat_key = "local_player_block"
            else:
                stat_before = client_pre.get("local_energy", 0)
                stat_key = "local_energy"

            sent_potion = cmd_json(f"coop_gift_potion {host_potion_idx} 2", port=args.host_port)
            require(sent_potion.get("ok") is True, f"coop_gift_potion {title} failed: {sent_potion}")

            applied = wait_both(
                f"{title} potion consumed on host, acked and applied on client",
                "coop_status",
                lambda d, t=title, key=stat_key, before=stat_before, amt=expected_amount: (
                    not any(p.get("title", "").lower() == t.lower() for p in (d["host"].get("local_potions") or []))
                    and d["host"].get("support_potion_acks", 0) > ack_before
                    and d["host"].get("pending_support_potions", 0) == 0
                    and d["client"].get(key, 0) >= before + amt
                ),
                stage_budget(SYNC_TIMEOUT),
            )
            after_value = applied["client"].get(stat_key, 0)
            require(after_value == stat_before + expected_amount,
                    f"{title} potion mismatch on client: before={stat_before} expected+{expected_amount} actual={after_value}")
            log(True,
                f"{title} potion support verified: host consumed+acked, "
                f"client {stat_key} {stat_before}->{after_value}")
            potion_results.append({
                "title": title,
                "support_id": sent_potion.get("support_id"),
                "expected_amount": expected_amount,
                "before": stat_before,
                "after": after_value,
                "coop": applied,
            })
            ack_before = applied["host"].get("support_potion_acks", 0)
        record("support_potions", potion_results)

        # 8. Sticky save isolation after coop_stop + trigger save
        require(cmd_json("coop_stop", port=args.host_port).get("ok") is True, "host coop_stop failed")
        require(cmd_json("coop_stop", port=args.client_port).get("ok") is True, "client coop_stop failed")
        stopped = wait_both(
            "sticky isolation remains active after coop_stop",
            "coop_status",
            lambda d: all(
                d[t].get("active") is False
                and d[t].get("isolation_enabled") is True
                and d[t].get("isolation_sticky") is True
                for t in ports
            ),
            stage_budget(SYNC_TIMEOUT),
        )
        log(True, "sticky isolation verified after coop_stop on both ends")
        record("sticky_stop", stopped)

        save_probe = {}
        for tag, port in ports.items():
            prefix = ROOT / ".local" / f"prefix-{tag}"
            vanilla_pre = snapshot_vanilla_saves(prefix)
            require(vanilla_pre == vanilla_before[tag],
                    f"{tag}: vanilla save changed before trigger save! before={vanilla_before[tag]} now={vanilla_pre}")
            coop_pre = snapshot_coop_saves(prefix)
            trig = cmd_json("coop_trigger_save", port=port)
            require(trig.get("ok") is True, f"{tag}: coop_trigger_save failed: {trig}")
            require(trig.get("isolation_enabled") is True and trig.get("isolation_sticky") is True,
                    f"{tag}: trigger save lost isolation: {trig}")
            vanilla_post = snapshot_vanilla_saves(prefix)
            require(vanilla_post == vanilla_before[tag],
                    f"{tag}: vanilla save SHA-256 changed after trigger save! before={vanilla_before[tag]} after={vanilla_post}")
            coop_post = snapshot_coop_saves(prefix)
            changed_files = [
                name for name in sorted(set(coop_pre) | set(coop_post))
                if coop_pre.get(name) != coop_post.get(name)
            ]
            require(len(changed_files) >= 1,
                    f"{tag}: trigger save did not change any SaveData_COOP_* file; pre={coop_pre} post={coop_post}")
            save_probe[tag] = {
                "trigger": trig,
                "vanilla_unchanged": True,
                "changed_coop_files": changed_files,
                "coop_pre": coop_pre,
                "coop_post": coop_post,
            }
            log(True,
                f"{tag}: trigger save -> {trig.get('save_path')}; vanilla unchanged; "
                f"changed_coop_files={changed_files}")
        record("sticky_save_probe", save_probe)

        # 9. Final cleanup + no lingering prefix processes
        stop_r = stop_all()
        require(stop_r.returncode == 0, f"final stop-instance.sh all returned {stop_r.returncode}")
        deadline = time.time() + 15
        lingering = lingering_processes()
        while lingering and time.time() < deadline:
            time.sleep(0.5)
            lingering = lingering_processes()
        require(not lingering, f"lingering prefix processes after stop: {lingering}")
        log(True, "no lingering .local/prefix processes after stop")

        elapsed = round(time.time() - started_at, 3)
        log(True, f"phase 2.5 support E2E verification PASSED in {elapsed}s")
        record("pass", {
            "script": "e2e_phase25_support.py",
            "elapsed": elapsed,
            "gift_reject": reject_gift_id,
            "gift_retained": kept_gift_id,
            "potions": [p["title"] for p in potion_results],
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
            print(tail_log(tag, 30), flush=True)
        return 1
    finally:
        if args.keep_running:
            log(True, "leaving instances running")
        else:
            log(True, "cleaning up instances")
            stop_all()


if __name__ == "__main__":
    sys.exit(main())
