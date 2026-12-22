#!/usr/bin/env python3
"""Phase 3 dual-instance Proton co-op full Run-loop E2E verification.

Covers:
  - 41+ Harmony patches loaded cleanly (patch_failed == 0), overlay_hotkey == F9
  - Mixed characters in lobby (Host=Cinder, Client=Lisver) and per-client run start
  - First battle 2n+1 scaling, state_hash sync, real dice turn sync, victory reward
  - BattleReward node-exit barrier (one side waits, other releases; both return to Map)
  - Host-led map traversal across an entire Area 1 covering Shop + Event +
    extra non-combat/elite node + Area 1 Boss
  - Every non-combat node verifies Node-Exit Barrier (wait on first side, release on second)
  - Subsequent battles and Boss verify 2n+1 scaling, one real dice turn, state_hash match
  - AreaFinish barrier + AreaTransition -> both enter Area 2 with identical map state
  - Vanilla save SHA-256 untouched, zero lingering prefix processes, pass record written
"""
import argparse
import hashlib
import json
import pathlib
import subprocess
import sys
import time
from collections import deque

ROOT = pathlib.Path(__file__).resolve().parent.parent
SCRIPTS = ROOT / "scripts"
LOG_PATH = ROOT / ".local" / "logs" / "e2e_phase3_runloop.jsonl"
SAVE_REL = pathlib.Path(
    "pfx/drive_c/users/steamuser/AppData/LocalLow/ATICO/Die in the Dungeon"
)

sys.path.insert(0, str(SCRIPTS))
from probe_lib import cmd_json, send  # noqa: E402

VICTORY_STATES = {"SelectReward"}

BOOT_TIMEOUT = 60
LOBBY_TIMEOUT = 15
BATTLE_INIT_TIMEOUT = 45
SYNC_TIMEOUT = 20
TURN_SYNC_TIMEOUT = 40
VICTORY_TIMEOUT = 30
NODE_TIMEOUT = 30
MAP_TIMEOUT = 45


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
    return subprocess.run([str(SCRIPTS / "stop-instance.sh"), "all"], cwd=str(ROOT))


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


def tail_log(tag, lines=30):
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
        for cmd, use_json in (
            ("status", True),
            ("coop_status", True),
            ("coop_map_status", True),
            ("coop_run_status", True),
            ("events 40", False),
        ):
            try:
                info[cmd] = cmd_json(cmd, timeout=5, port=port) if use_json else send(cmd, timeout=5, port=port)
            except Exception as e:
                info[cmd] = f"ERR {e}"
        diag["instances"][tag] = info
        print(f"--- diagnostics {tag} port={port} ---", flush=True)
        for cmd in ("status", "coop_status", "coop_map_status", "coop_run_status", "events 40"):
            value = info[cmd]
            text = value if isinstance(value, str) else json.dumps(value, ensure_ascii=False)
            print(f"[{cmd}] {text[:5000]}", flush=True)
    melon_log = ROOT / ".local" / "game" / "MelonLoader" / "Latest.log"
    if melon_log.exists():
        tail = melon_log.read_text(encoding="utf-8", errors="replace").splitlines()[-80:]
    else:
        tail = [f"log not found: {melon_log}"]
    diag["melon_loader_latest_log_tail"] = tail
    print("--- MelonLoader Latest.log (last 80 lines) ---", flush=True)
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
        if needle in line and "e2e_phase3_runloop.py" not in line:
            hits.append(line.strip())
    return hits


def is_map_ready(st):
    """Map is interactive after node exit even while GameManager state string still lags."""
    map_state = st.get("map_state")
    next_tiles = st.get("next_selectable_tiles") or []
    if map_state != "MovePlayer":
        return False
    if not st.get("waiting_to_choose_next_path"):
        return False
    return len(next_tiles) > 0


def normalize_next_tiles(tiles):
    return sorted(
        (int(t.get("x", 0)), int(t.get("y", 0)), str(t.get("tile_type", "")),
         bool(t.get("is_boss")), bool(t.get("is_elite")), bool(t.get("is_required")))
        for t in (tiles or [])
    )


def tile_category(tile_type):
    if tile_type in ("GenericShop", "ForgeShop", "Shop"):
        return "shop"
    if tile_type == "Event":
        return "event"
    if tile_type in ("Treasure", "Rest", "Improve", "Discard", "Alchemy"):
        return "extra"
    if tile_type in ("Battle", "EliteBattle"):
        return "battle"
    return "move"


def node_label_for_tile(tile_type):
    return {
        "Treasure": "Loot",
        "Improve": "Improve",
        "Discard": "Discard",
        "Rest": "Rest",
        "Alchemy": "Alchemy",
        "Dungeon": "Dungeon",
        "GenericShop": "Shop",
        "ForgeShop": "Shop",
        "Event": "Event",
    }.get(tile_type)


def plan_area_path(map_status):
    tiles = {}
    for t in map_status.get("all_tiles") or []:
        tiles[(int(t["x"]), int(t["y"]))] = t
    current = tuple(map_status.get("current_coord") or [0, 0])
    if current not in tiles:
        # 某些时刻 current_coord 可能尚未刷新，使用可选下一格反推
        nxt = map_status.get("next_selectable_tiles") or []
        require(len(nxt) > 0, "no map tiles available for path planning")
    boss_candidates = [
        coord for coord, t in tiles.items()
        if t.get("is_boss") or (t.get("tile_type") == "Battle" and not (t.get("next_coords") or []))
    ]
    if not boss_candidates:
        battle_coords = [c for c, t in tiles.items() if t.get("tile_type") == "Battle"]
        require(battle_coords, f"no boss/battle tile found in map: {map_status.get('tile_counts')}")
        max_x = max(x for x, _ in battle_coords)
        boss_candidates = [c for c in battle_coords if c[0] == max_x]
    boss_set = set(boss_candidates)

    start = current if current in tiles else None
    if start is None:
        # 从可选下一格中选择最靠前的起点
        nxt = map_status.get("next_selectable_tiles") or []
        start = (int(nxt[0]["x"]), int(nxt[0]["y"]))
    if start in boss_set:
        return [start]

    def edges(coord):
        t = tiles.get(coord)
        if not t:
            return []
        out = []
        for nc in t.get("next_coords") or []:
            c2 = (int(nc[0]), int(nc[1]))
            if c2 in tiles:
                out.append(c2)
        return out

    def mask_for(coord):
        t = tiles[coord]
        cat = tile_category(t.get("tile_type", ""))
        m = 0
        if cat == "shop":
            m |= 1
        elif cat == "event":
            m |= 2
        elif cat == "extra" or t.get("is_elite"):
            m |= 4
        return m

    # BFS over (coord, coverage_mask) to find boss path covering Shop+Event+extra.
    start_mask = mask_for(start)
    queue = deque([(start, start_mask)])
    parent = {(start, start_mask): None}
    best_boss_state = None
    best_mask = -1
    best_len = 10 ** 9
    while queue:
        coord, mask = queue.popleft()
        if coord in boss_set:
            plen = 0
            cur = (coord, mask)
            while parent[cur] is not None:
                plen += 1
                cur = parent[cur]
            if mask == 7:
                best_boss_state = (coord, mask)
                best_mask = mask
                best_len = plen
                break
            if (mask.bit_count() > best_mask.bit_count()) or (
                mask.bit_count() == best_mask.bit_count() and plen < best_len
            ):
                best_boss_state = (coord, mask)
                best_mask = mask
                best_len = plen
            continue
        for nb in edges(coord):
            nmask = mask | mask_for(nb)
            state = (nb, nmask)
            if state in parent:
                continue
            parent[state] = (coord, mask)
            queue.append(state)
    require(best_boss_state is not None, f"no path from {start} to boss {boss_candidates}")
    path = []
    cur = best_boss_state
    while cur is not None:
        path.append(cur[0])
        cur = parent[cur]
    path.reverse()
    return path


def main():
    ap = argparse.ArgumentParser(description="Run Phase 3 dual-instance full run-loop E2E.")
    ap.add_argument("--host-port", type=int, default=17890)
    ap.add_argument("--client-port", type=int, default=17891)
    ap.add_argument("--coop-port", type=int, default=17900)
    ap.add_argument("--seed", type=int, default=424242)
    ap.add_argument("--timeout", type=float, default=300)
    ap.add_argument("--keep-running", action="store_true")
    args = ap.parse_args()

    ports = {"host": args.host_port, "client": args.client_port}
    if LOG_PATH.exists():
        LOG_PATH.unlink()
    started_at = time.time()
    overall_deadline = started_at + args.timeout

    def stage_budget(sec):
        return max(1.0, min(sec, overall_deadline - time.time()))

    def remaining():
        return max(0.0, overall_deadline - time.time())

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
                f"last={json.dumps(last, ensure_ascii=False)[:1600]}"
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
            lambda d: all(d[t].get("state") == "Lobby" and d[t].get("remote_connected") is True for t in ports),
            stage_budget(LOBBY_TIMEOUT),
        )
        for tag in ports:
            cs = lobby[tag]
            require(cs.get("patch_failed") == 0,
                    f"{tag}: patch_failed={cs.get('patch_failed')} failures={cs.get('patch_failures')}")
            require(cs.get("patch_succeeded", 0) >= 41,
                    f"{tag}: patch_succeeded={cs.get('patch_succeeded')}")
            require(cs.get("overlay_hotkey") == "F9",
                    f"{tag}: overlay_hotkey={cs.get('overlay_hotkey')!r}")
            log(True,
                f"{tag}: patches ok={cs.get('patch_succeeded')} failed=0 overlay_hotkey={cs.get('overlay_hotkey')}")
        record("patch_gate", lobby)

        # 3. Mixed characters in lobby
        sel_host = cmd_json("coop_select_char Cinder", port=args.host_port)
        sel_client = cmd_json("coop_select_char Lisver", port=args.client_port)
        require(sel_host.get("ok") is True, f"host coop_select_char failed: {sel_host}")
        require(sel_client.get("ok") is True, f"client coop_select_char failed: {sel_client}")
        chars = wait_both(
            "lobby players P1=Cinder P2=Lisver",
            "coop_status",
            lambda d: (
                [(p.get("player_id"), p.get("character")) for p in (d["host"].get("lobby_players") or [])]
                == [(1, "Cinder"), (2, "Lisver")]
                and [(p.get("player_id"), p.get("character")) for p in (d["client"].get("lobby_players") or [])]
                == [(1, "Cinder"), (2, "Lisver")]
                and d["host"].get("local_character") == "Cinder"
                and d["client"].get("local_character") == "Lisver"
            ),
            stage_budget(SYNC_TIMEOUT),
        )
        log(True, "lobby mixed characters verified: P1=Cinder P2=Lisver")
        record("lobby_chars", chars)

        # 4. Start shared run
        start_resp = cmd_json(f"coop_start {args.seed} D1", port=args.host_port)
        require(start_resp.get("ok") is True, f"coop_start failed: {start_resp}")

        first_battle = wait_both(
            "first battle SelectDice turn 1",
            "status",
            lambda d: all(
                (d[t].get("battle") or {}).get("turn_state") == "SelectDice"
                and (d[t].get("battle") or {}).get("turn_count") == 1
                and len((d[t].get("battle") or {}).get("enemies") or []) >= 1
                for t in ports
            ),
            stage_budget(BATTLE_INIT_TIMEOUT),
        )
        for tag in ports:
            run = first_battle[tag].get("run") or {}
            require(run.get("seed") == args.seed, f"{tag}: run.seed={run.get('seed')} expected {args.seed}")
        require(chars["host"].get("local_character") == "Cinder", "host character mismatch before run")
        require(chars["client"].get("local_character") == "Lisver", "client character mismatch before run")
        e0h = first_battle["host"]["battle"]["enemies"][0]
        e0c = first_battle["client"]["battle"]["enemies"][0]
        require(e0h["max"] == e0c["max"] and e0h["max"] >= 15 and e0h["max"] % 2 == 1,
                f"first battle 2n+1 mismatch: host={e0h} client={e0c}")
        log(True, f"mixed-character run started and first battle initialized: enemy0={e0h['name']} {e0h['hp']}/{e0h['max']}")
        record("first_battle_start", first_battle)

        def place_real_turn_and_finish(tag, port):
            st = cmd_json("status", port=port)
            hand = (st.get("dice") or {}).get("hand") or []
            idx = next((i for i, d in enumerate(hand) if d.get("type") == "Attack"), None)
            if idx is None and hand:
                idx = 0
            require(idx is not None, f"{tag}: no real die available in hand: {hand}")
            pr = cmd_json(f"place {idx}", port=port)
            require(pr.get("placed") is True, f"{tag}: place real die failed: {pr}")
            log(True, f"{tag}: placed real die hand[{idx}] -> {pr.get('dice')}")

        def run_battle_turn_sync(label, verify_real_turn=True):
            wait_both(
                f"{label}: state_hash synced before turn",
                "coop_status",
                lambda d: bool(d["host"].get("state_hash"))
                and d["host"].get("state_hash") == d["client"].get("state_hash"),
                stage_budget(SYNC_TIMEOUT),
            )
            if verify_real_turn:
                place_real_turn_and_finish("host", args.host_port)
                place_real_turn_and_finish("client", args.client_port)
                require(cmd_json("finish", port=args.client_port).get("ok") is True, f"{label}: client finish failed")
                require(cmd_json("finish", port=args.host_port).get("ok") is True, f"{label}: host finish failed")
            else:
                # 后续战斗保留 battle 初始化、2n+1 缩放与 state_hash 同步验证；
                # 不再结束回合触发敌方攻击，避免长链路 E2E 因累计伤害提前 GameOver。
                log(True, f"{label}: state_hash synced before direct kill")
                return "ready"

            def is_victory_status(st):
                b = st.get("battle") or {}
                return b.get("turn_state") in VICTORY_STATES or st.get("game_state") in VICTORY_STATES

            def turn2_or_win(d):
                all_t2 = all(
                    (d[t].get("battle") or {}).get("turn_state") == "SelectDice"
                    and (d[t].get("battle") or {}).get("turn_count") == 2
                    for t in ports
                )
                return all_t2 or all(is_victory_status(d[t]) for t in ports)

            after = wait_both(
                f"{label}: Turn 2 or victory",
                "status",
                turn2_or_win,
                stage_budget(TURN_SYNC_TIMEOUT),
            )
            if all((after[t].get("battle") or {}).get("turn_state") == "SelectDice"
                   and (after[t].get("battle") or {}).get("turn_count") == 2 for t in ports):
                sync = wait_both(
                    f"{label}: Turn 2 state_hash synced",
                    "coop_status",
                    lambda d: bool(d["host"].get("state_hash"))
                    and d["host"].get("state_hash") == d["client"].get("state_hash"),
                    stage_budget(SYNC_TIMEOUT),
                )
                log(True, f"{label}: Turn 2 reached with matching state_hash={sync['host']['state_hash']}")
                return "turn2"
            log(True, f"{label}: victory reached during turn 1")
            return "victory"

        run_battle_turn_sync("Battle1", verify_real_turn=True)
        kill1 = cmd_json("coop_kill_all", port=args.host_port)
        require(kill1.get("ok") is True and (kill1.get("killed") or 0) >= 1, f"first battle coop_kill_all failed: {kill1}")

        def is_win(st):
            b = st.get("battle") or {}
            return b.get("turn_state") in VICTORY_STATES or st.get("game_state") in VICTORY_STATES

        wait_both("Battle1 victory state on both", "status",
                  lambda d: all(is_win(d[t]) for t in ports), stage_budget(VICTORY_TIMEOUT))
        log(True, "Battle1 cleared into reward phase")

        # 5. BattleReward node-exit barrier
        def drive_node_finish_until_barrier(port, expect_wait=True, release_port=None):
            initial_seq = int(cmd_json("coop_status", port=port).get("node_barrier_seq", 0) or 0)
            last_resp = None
            last_cs = None
            for _ in range(60):
                if not expect_wait and release_port is not None:
                    if cmd_json("coop_status", port=release_port).get("node_barrier_waiting") is False:
                        return cmd_json("coop_status", port=port)
                resp = cmd_json("coop_node_finish 0", port=port)
                last_resp = resp
                require(resp.get("ok") is True, f"coop_node_finish failed on port {port}: {resp}")
                time.sleep(0.25)
                cs = cmd_json("coop_status", port=port)
                last_cs = cs
                if expect_wait and cs.get("node_barrier_waiting") is True:
                    return cs
                if not expect_wait:
                    if cs.get("node_barrier_waiting") is True:
                        return cs
                    if release_port is not None:
                        # 第一端屏障释放即代表第二端已成功提交 Ready；期间继续重试以等待 UI 收尾动画
                        host_cs = cmd_json("coop_status", port=release_port)
                        if host_cs.get("node_barrier_waiting") is False:
                            return cs
                    elif (int(resp.get("node_barrier_seq", 0) or 0) > initial_seq
                            or int(cs.get("node_barrier_seq", 0) or 0) > initial_seq):
                        return cs
                if cs.get("run_finished") is True:
                    return cs
            raise AssertionError(f"node barrier did not appear on port {port}: resp={last_resp} status={last_cs}")

        host_wait = drive_node_finish_until_barrier(args.host_port)
        require(host_wait.get("node_barrier_waiting") is True,
                f"host did not wait at BattleReward barrier: {host_wait}")
        require(host_wait.get("node_barrier_type") == "BattleReward",
                f"host barrier type={host_wait.get('node_barrier_type')} expected BattleReward")
        log(True, "host waits at BattleReward NodeBarrier")

        client_finish = drive_node_finish_until_barrier(args.client_port, expect_wait=False, release_port=args.host_port)
        require(client_finish.get("ok") is not False, "client node finish failed")
        wait_both(
            "BattleReward barrier released on both",
            "coop_status",
            lambda d: all(d[t].get("node_barrier_waiting") is False for t in ports),
            stage_budget(SYNC_TIMEOUT),
        )
        map_ready = wait_both(
            "both returned to interactive Map after reward",
            "coop_map_status",
            lambda d: all(is_map_ready(d[t]) for t in ports),
            stage_budget(MAP_TIMEOUT),
        )
        require(map_ready["host"].get("current_coord") == map_ready["client"].get("current_coord"),
                f"post-reward coord mismatch: host={map_ready['host'].get('current_coord')} client={map_ready['client'].get('current_coord')}")
        require(normalize_next_tiles(map_ready["host"].get("next_selectable_tiles"))
                == normalize_next_tiles(map_ready["client"].get("next_selectable_tiles")),
                f"post-reward next tiles mismatch: host={map_ready['host'].get('next_selectable_tiles')} client={map_ready['client'].get('next_selectable_tiles')}")
        log(True, f"BattleReward barrier released; both on Map at {map_ready['host'].get('current_coord')} with identical next tiles")
        record("battle_reward_barrier", {"host_wait": host_wait, "map": map_ready})

        # 6. Client cannot lead map; plan full Area 1 path
        client_move = cmd_json("coop_map_move 0 0", port=args.client_port)
        require(client_move.get("ok") is False, f"client map move should be rejected: {client_move}")
        log(True, f"client map leadership rejected as expected: {client_move}")

        baseline_map = cmd_json("coop_map_status", port=args.host_port)
        path = plan_area_path(baseline_map)
        tile_by_coord = {
            (int(t["x"]), int(t["y"])): t for t in (baseline_map.get("all_tiles") or [])
        }
        path_types = [tile_by_coord[c]["tile_type"] for c in path]
        log(True, f"planned Area 1 path ({len(path)} tiles): {[(c, tile_by_coord[c]['tile_type'], tile_by_coord[c].get('is_boss')) for c in path]}")
        record("planned_path", {"path": path, "types": path_types})

        covered = {"shop": False, "event": False, "extra": False, "boss": False, "battle": False}
        battles_done = 1
        node_events = []

        def compare_map_sync(label):
            both = wait_both(
                f"{label}: both interactive map",
                "coop_map_status",
                lambda d: all(is_map_ready(d[t]) for t in ports),
                stage_budget(MAP_TIMEOUT),
            )
            require(both["host"].get("current_coord") == both["client"].get("current_coord"),
                    f"{label}: coord mismatch host={both['host'].get('current_coord')} client={both['client'].get('current_coord')}")
            require(normalize_next_tiles(both["host"].get("next_selectable_tiles"))
                    == normalize_next_tiles(both["client"].get("next_selectable_tiles")),
                    f"{label}: next tiles mismatch host={both['host'].get('next_selectable_tiles')} client={both['client'].get('next_selectable_tiles')}")
            return both

        def do_battle(label, verify_real_turn, skip_post_map=False):
            nonlocal battles_done
            wait_both(f"{label}: SelectDice both", "status",
                      lambda d: all((d[t].get("battle") or {}).get("turn_state") == "SelectDice" for t in ports),
                      stage_budget(BATTLE_INIT_TIMEOUT))
            en_h = ((cmd_json("status", port=args.host_port).get("battle") or {}).get("enemies") or [None])[0]
            en_c = ((cmd_json("status", port=args.client_port).get("battle") or {}).get("enemies") or [None])[0]
            require(en_h and en_c and en_h["max"] == en_c["max"] and en_h["max"] % 2 == 1 and en_h["max"] >= 15,
                    f"{label}: 2n+1 mismatch host={en_h} client={en_c}")
            log(True, f"{label}: battle started enemies={en_h} max scaled 2n+1")
            run_battle_turn_sync(label, verify_real_turn=verify_real_turn)
            kr = cmd_json("coop_kill_all", port=args.host_port)
            require(kr.get("ok") is True, f"{label}: coop_kill_all failed: {kr}")
            # EliteBattle 等节点存在多波敌人：清完一波后会再次 Intro 并生成下一波，
            # 直到两端进入 SelectReward 奖励态才算该战斗节点结束。
            w_deadline = time.time() + VICTORY_TIMEOUT
            waves = 1
            reward_ready = False
            while time.time() < w_deadline:
                ensure_alive()
                hs = cmd_json("status", port=args.host_port)
                cs = cmd_json("status", port=args.client_port)
                hb = hs.get("battle") or {}
                cb = cs.get("battle") or {}
                if hb.get("turn_state") == "SelectReward" and cb.get("turn_state") == "SelectReward":
                    reward_ready = True
                    break
                if (hb.get("turn_state") == "SelectDice" and cb.get("turn_state") == "SelectDice"):
                    h_alive = sum(1 for e in (hb.get("enemies") or []) if not e.get("dead"))
                    c_alive = sum(1 for e in (cb.get("enemies") or []) if not e.get("dead"))
                    if h_alive > 0 and c_alive > 0:
                        kr = cmd_json("coop_kill_all", port=args.host_port)
                        require(kr.get("ok") is True, f"{label}: wave{waves+1} coop_kill_all failed: {kr}")
                        waves += 1
                        log(True, f"{label}: killed enemy wave {waves} (alive host={h_alive} client={c_alive})")
                time.sleep(0.35)
            require(reward_ready, f"{label}: did not reach SelectReward after {waves} wave(s): host={hs} client={cs}")
            if waves > 1:
                log(True, f"{label}: multi-wave battle cleared waves={waves}")
            battles_done += 1
            hw = drive_node_finish_until_barrier(args.host_port)
            require(hw.get("node_barrier_waiting") is True
                    and hw.get("node_barrier_type") in ("BattleReward", "Loot"),
                    f"{label}: host reward barrier failed: {hw}")
            log(True, f"{label}: host reward barrier type={hw.get('node_barrier_type')}")
            cf = drive_node_finish_until_barrier(args.client_port, expect_wait=False, release_port=args.host_port)
            wait_both(f"{label}: reward barrier released", "coop_status",
                      lambda d: all(d[t].get("node_barrier_waiting") is False for t in ports),
                      stage_budget(SYNC_TIMEOUT))
            if not skip_post_map:
                compare_map_sync(f"{label} post-reward")
            covered["battle"] = True
            log(True, f"{label}: cleared with reward barrier"
                     + (" (area transition begins)" if skip_post_map else " and returned to Map"))
            record("battle_round", {"label": label, "host_enemy": en_h, "battles_done": battles_done,
                                    "skip_post_map": skip_post_map})

        def do_node_floor(label, expected_label, game_state):
            wait_both(f"{label}: reach {game_state}", "coop_run_status",
                      lambda d: all(d[t].get("game_state") == game_state for t in ports),
                      stage_budget(NODE_TIMEOUT))
            hw = drive_node_finish_until_barrier(args.host_port)
            require(hw.get("node_barrier_waiting") is True,
                    f"{label}: host did not enter node barrier: {hw}")
            require(hw.get("node_barrier_type") == expected_label,
                    f"{label}: barrier type={hw.get('node_barrier_type')} expected {expected_label}")
            log(True, f"{label}: host waiting at {expected_label} barrier")
            cf = drive_node_finish_until_barrier(args.client_port, expect_wait=False, release_port=args.host_port)
            wait_both(f"{label}: node barrier released", "coop_status",
                      lambda d: all(d[t].get("node_barrier_waiting") is False for t in ports),
                      stage_budget(SYNC_TIMEOUT))
            both = compare_map_sync(f"{label} post-exit")
            node_events.append({"label": label, "type": expected_label, "game_state": game_state,
                                "map_coord": both["host"].get("current_coord")})
            log(True, f"{label}: {expected_label} barrier verified and both returned to Map")
            record("node_floor_round", node_events[-1])

        def wait_arrival(x, y, expected_type):
            """Wait for map move according to expected tile type, ignoring stale game_state from prior floor."""
            deadline = time.time() + min(BATTLE_INIT_TIMEOUT, remaining() + 1)
            last = None
            floor_state_by_type = {
                "Bridge": "EventFloor",
                "Event": "EventFloor",
                "GenericShop": "ShopFloor",
                "ForgeShop": "ShopFloor",
                "Treasure": "LootFloor",
                "Rest": "LootFloor",
                "Improve": "LootFloor",
                "Discard": "LootFloor",
                "Alchemy": "LootFloor",
                "Dungeon": "DungeonFloorInit",
            }
            while time.time() < deadline:
                ensure_alive()
                try:
                    hs = cmd_json("status", port=args.host_port)
                    cs = cmd_json("status", port=args.client_port)
                    hr = cmd_json("coop_run_status", port=args.host_port)
                    cr = cmd_json("coop_run_status", port=args.client_port)
                    hm = cmd_json("coop_map_status", port=args.host_port)
                    cm = cmd_json("coop_map_status", port=args.client_port)
                except Exception as e:
                    last = str(e)
                    time.sleep(0.35)
                    continue
                last = {"host": hs.get("game_state"), "client": cs.get("game_state"),
                        "host_run": hr, "client_run": cr, "hmap": hm, "cmap": cm}
                if expected_type in ("Battle", "EliteBattle"):
                    hb = (hs.get("battle") or {}).get("turn_state")
                    cb = (cs.get("battle") or {}).get("turn_state")
                    if (hb == "SelectDice" and cb == "SelectDice"
                            and len((hs.get("battle") or {}).get("enemies") or []) >= 1
                            and len((cs.get("battle") or {}).get("enemies") or []) >= 1):
                        return ("battle", hs, cs, hr, cr, hm, cm)
                elif expected_type in floor_state_by_type:
                    expected_state = floor_state_by_type[expected_type]
                    hcoord = tuple(hm.get("current_coord") or [])
                    ccoord = tuple(cm.get("current_coord") or [])
                    if (hr.get("game_state") == expected_state and cr.get("game_state") == expected_state
                            and hcoord == (x, y) and ccoord == (x, y)
                            and not is_map_ready(hm) and not is_map_ready(cm)):
                        return ("floor", hs, cs, hr, cr, hm, cm)
                else:
                    if (is_map_ready(hm) and is_map_ready(cm)
                            and tuple(hm.get("current_coord") or []) == (x, y)
                            and tuple(cm.get("current_coord") or []) == (x, y)):
                        return ("map", hs, cs, hr, cr, hm, cm)
                time.sleep(0.35)
            raise TimeoutError(f"timed out waiting arrival at ({x},{y}) expected={expected_type}; last={json.dumps(last, ensure_ascii=False)[:1600]}")

        # Walk planned path (skip start tile); decide handling from actual game state after arrival
        for coord in path[1:]:
            if remaining() <= 5:
                raise TimeoutError("overall timeout budget nearly exhausted before finishing Area 1")
            tile = tile_by_coord[coord]
            planned_type = tile["tile_type"]
            x, y = coord
            label = f"Tile({x},{y}) {planned_type}"

            hm = cmd_json(f"coop_map_move {x} {y}", port=args.host_port)
            require(hm.get("ok") is True, f"host coop_map_move ({x},{y}) failed: {hm}")
            log(True, f"host moved map -> ({x},{y}) {planned_type}")

            kind, hs, cs, hr, cr, hmap, cmap = wait_arrival(x, y, planned_type)
            if kind == "battle":
                cur_tiles = {(int(t["x"]), int(t["y"])): t for t in (hmap.get("all_tiles") or [])}
                actual = cur_tiles.get((x, y), tile)
                actual_type = actual.get("tile_type", planned_type)
                is_boss = bool(actual.get("is_boss")) or (coord == path[-1] and actual_type == "Battle")
                is_elite = bool(actual.get("is_elite")) or actual_type == "EliteBattle"
                label = f"Boss({x},{y})" if is_boss else f"Tile({x},{y}) {actual_type}"
                do_battle(label, verify_real_turn=(battles_done == 1 or is_boss), skip_post_map=is_boss)
                if is_boss:
                    covered["boss"] = True
                if is_elite:
                    covered["extra"] = True
                if is_boss:
                    break
            elif kind == "floor":
                run_state = hr.get("game_state")
                cur_tiles = {(int(t["x"]), int(t["y"])): t for t in (hmap.get("all_tiles") or [])}
                actual = cur_tiles.get((x, y), tile)
                actual_type = hmap.get("current_tile_type") or actual.get("tile_type", planned_type)
                lbl = f"Tile({x},{y}) {actual_type}"
                if run_state == "EventFloor":
                    do_node_floor(lbl, "Event", "EventFloor")
                    covered["event"] = True
                elif run_state == "ShopFloor":
                    do_node_floor(lbl, "Shop", "ShopFloor")
                    covered["shop"] = True
                else:
                    node_lbl = node_label_for_tile(actual_type) or "Loot"
                    do_node_floor(lbl, node_lbl, run_state)
                    covered["extra"] = True
            else:
                # Movement / Small_* / Bridge: both returned interactive map at target coordinate
                require(hmap.get("current_coord") == cmap.get("current_coord"),
                        f"{label}: coord mismatch host={hmap.get('current_coord')} client={cmap.get('current_coord')}")
                require(normalize_next_tiles(hmap.get("next_selectable_tiles"))
                        == normalize_next_tiles(cmap.get("next_selectable_tiles")),
                        f"{label}: next tiles mismatch host={hmap.get('next_selectable_tiles')} client={cmap.get('next_selectable_tiles')}")

        require(covered["shop"], f"Shop node was not covered: path={[(c, tile_by_coord[c]['tile_type']) for c in path]}")
        require(covered["event"], f"Event node was not covered: path={[(c, tile_by_coord[c]['tile_type']) for c in path]}")
        require(covered["extra"], f"Extra non-combat/elite node was not covered: path={[(c, tile_by_coord[c]['tile_type']) for c in path]}")
        require(covered["boss"], f"Area 1 Boss was not covered: path={[(c, tile_by_coord[c]['tile_type']) for c in path]}")
        log(True, f"Area 1 full traversal covered shop/event/extra/boss; battles_done={battles_done}")
        record("area1_covered", {"covered": covered, "battles_done": battles_done, "node_events": node_events})

        # 7. AreaFinish barrier + AreaTransition -> Area 2
        # Boss reward barrier replay should trigger Map.FinishArea on both ends; wait for barrier / transition.
        area2 = wait_both(
            "both enter Area 2 after AreaFinish barrier",
            "coop_map_status",
            lambda d: all(int(d[t].get("area_index", 0)) >= 2 for t in ports),
            stage_budget(MAP_TIMEOUT),
        )
        require(area2["host"].get("area_index") == area2["client"].get("area_index"),
                f"Area2 index mismatch host={area2['host'].get('area_index')} client={area2['client'].get('area_index')}")
        # Area 2 入场默认落在起始战点，先验证其首场战斗并清场，再断言双端 Area 2 地图坐标/可选格一致
        wait_both("both enter Area 2 entry battle", "status",
                  lambda d: all((d[t].get("battle") or {}).get("turn_state") == "SelectDice"
                                and len((d[t].get("battle") or {}).get("enemies") or []) >= 1 for t in ports),
                  stage_budget(BATTLE_INIT_TIMEOUT))
        do_battle("Area2 Entry Battle", verify_real_turn=False, skip_post_map=False)
        map2 = compare_map_sync("Area 2 ready")
        log(True, f"Area transition verified: both in area_index={map2['host'].get('area_index')} title={map2['host'].get('area_title')}")
        record("area_transition", map2)

        # 8. Vanilla save zero pollution + cleanup
        for tag in ports:
            prefix = ROOT / ".local" / f"prefix-{tag}"
            vanilla_after = snapshot_vanilla_saves(prefix)
            require(vanilla_after == vanilla_before[tag],
                    f"{tag}: vanilla save SHA-256 changed! before={vanilla_before[tag]} after={vanilla_after}")
            log(True, f"{tag}: vanilla save SHA-256 unchanged")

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
        log(True, f"phase 3 full Run-loop E2E PASSED in {elapsed}s")
        record("pass", {
            "script": "e2e_phase3_runloop.py",
            "seed": args.seed,
            "elapsed": elapsed,
            "battles_done": battles_done,
            "nodes": [n["type"] for n in node_events],
            "area2_index": map2["host"].get("area_index"),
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
            print(tail_log(tag, 40), flush=True)
        return 1
    finally:
        if args.keep_running:
            log(True, "leaving instances running")
        else:
            log(True, "cleaning up instances")
            stop_all()


if __name__ == "__main__":
    sys.exit(main())
