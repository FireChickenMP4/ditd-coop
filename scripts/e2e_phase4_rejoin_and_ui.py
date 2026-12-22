#!/usr/bin/env python3
"""Phase 4 dual-instance Proton co-op E2E: native UI, attached interactions, battle rejoin and release checks.

Stages:
  1. Baseline patches / Steam offline degradation probe
  2. Mixed-character lobby + native Canvas/TMP HUD + teammate avatar slot swap
  3. Attached interaction loop (select hand die -> avatar gift, attached potion support)
  4. Kill Client mid-battle -> Host retains authoritative battle -> restart Client ->
     isolated-save rejoin restores enemy HP/state_hash -> finish battle -> donate bar ->
     BackToLobby returns to TITLE_SCREEN
  5. Offline switch script isolation self-test + vanilla save SHA-256 zero pollution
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
LOG_PATH = ROOT / ".local" / "logs" / "e2e_phase4_rejoin_and_ui.jsonl"
SAVE_REL = pathlib.Path(
    "pfx/drive_c/users/steamuser/AppData/LocalLow/ATICO/Die in the Dungeon"
)

sys.path.insert(0, str(SCRIPTS))
from probe_lib import cmd_json, send  # noqa: E402

VICTORY_STATES = {"DefeatedAllEnemies", "WinBattle", "SelectReward", "ContinueAfterWin"}
BOOT_TIMEOUT = 70
LOBBY_TIMEOUT = 20
BATTLE_INIT_TIMEOUT = 50
SYNC_TIMEOUT = 25
TURN_SYNC_TIMEOUT = 45
VICTORY_TIMEOUT = 30
REJOIN_TIMEOUT = 45
TITLE_TIMEOUT = 25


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


def snapshot_coop_saves(prefix):
    save_dir = prefix / SAVE_REL
    files = {}
    if save_dir.is_dir():
        for p in sorted(save_dir.iterdir()):
            if p.is_file() and p.name.startswith("SaveData_COOP_"):
                st = p.stat()
                files[p.name] = {"sha": sha256_file(p), "size": st.st_size, "mtime_ns": st.st_mtime_ns}
    return files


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
            ("coop_ui_status", True),
            ("coop_steam_status", True),
            ("coop_rejoin_status", True),
            ("events 40", False),
        ):
            try:
                info[cmd] = cmd_json(cmd, timeout=5, port=port) if use_json else send(cmd, timeout=5, port=port)
            except Exception as e:
                info[cmd] = f"ERR {e}"
        diag["instances"][tag] = info
        print(f"--- diagnostics {tag} port={port} ---", flush=True)
        for cmd in ("status", "coop_status", "coop_ui_status", "coop_steam_status", "coop_rejoin_status", "events 40"):
            value = info[cmd]
            text = value if isinstance(value, str) else json.dumps(value, ensure_ascii=False)
            print(f"[{cmd}] {text[:6000]}", flush=True)
    melon_log = ROOT / ".local" / "game" / "MelonLoader" / "Latest.log"
    if melon_log.exists():
        tail = melon_log.read_text(encoding="utf-8", errors="replace").splitlines()[-120:]
    else:
        tail = [f"log not found: {melon_log}"]
    diag["melon_loader_latest_log_tail"] = tail
    print("--- MelonLoader Latest.log (last 120 lines) ---", flush=True)
    for line in tail:
        print(line, flush=True)
    record("diagnostics", diag)


def lingering_processes(prefix_filter=None):
    try:
        out = subprocess.check_output(["ps", "-eo", "pid=,args="], text=True)
    except Exception:
        return []
    hits = []
    needle = str(ROOT / ".local" / (prefix_filter or "prefix"))
    for line in out.splitlines():
        if needle in line and "e2e_phase4_rejoin_and_ui.py" not in line:
            hits.append(line.strip())
    return hits


def wait_prefix_clear(tag, timeout=12):
    deadline = time.time() + timeout
    while time.time() < deadline:
        if not lingering_processes(f"prefix-{tag}"):
            return True
        time.sleep(0.4)
    return not lingering_processes(f"prefix-{tag}")


def main():
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument("--host-port", type=int, default=17890)
    ap.add_argument("--client-port", type=int, default=17891)
    ap.add_argument("--coop-port", type=int, default=17900)
    ap.add_argument("--seed", type=int, default=424242)
    ap.add_argument("--timeout", type=float, default=420)
    ap.add_argument("--keep-running", action="store_true")
    args = ap.parse_args()

    ports = {"host": args.host_port, "client": args.client_port}
    for tag, port in ports.items():
        if not (1 <= port <= 65535):
            log(False, f"invalid {tag} port: {port}")
            return 2
    if args.host_port == args.client_port:
        return 2

    if LOG_PATH.exists():
        LOG_PATH.unlink()
    started_at = time.time()
    deadline_overall = started_at + args.timeout
    procs = {}

    def remaining_budget():
        return max(0.0, deadline_overall - time.time())

    def stage_budget(t):
        return min(t, remaining_budget())

    def ensure_alive():
        for tag, proc in procs.items():
            rc = proc.poll()
            if rc is not None:
                raise RuntimeError(f"{tag} process exited early rc={rc}\n{tail_log(tag)}")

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
            time.sleep(0.35)
        raise TimeoutError(
            f"timed out waiting for {desc} after {timeout}s; last={json.dumps(last, ensure_ascii=False)[:1600]}"
        )

    def wait_one(tag, desc, cmd, predicate, timeout):
        port = ports[tag]
        deadline = time.time() + timeout
        last = None
        while time.time() < deadline:
            ensure_alive()
            try:
                val = cmd_json(cmd, timeout=8, port=port)
                last = val
                if predicate(val):
                    return val
            except Exception as e:
                last = {"error": str(e)}
            time.sleep(0.3)
        raise TimeoutError(
            f"timed out waiting for {tag} {desc} after {timeout}s; last={json.dumps(last, ensure_ascii=False)[:1200]}"
        )

    def launch_tag(tag):
        port = ports[tag]
        return subprocess.Popen(
            [str(SCRIPTS / "launch-instance.sh"), tag, str(port)],
            cwd=str(ROOT),
            stdin=subprocess.DEVNULL,
            start_new_session=True,
        )

    def wait_boot_tag(tag):
        port = ports[tag]
        deadline = time.time() + stage_budget(BOOT_TIMEOUT)
        ping_ok = False
        while time.time() < deadline:
            ensure_alive()
            try:
                if send("ping", timeout=2, port=port).strip() == "pong":
                    ping_ok = True
                    log(True, f"{tag}: ping -> pong on port {port}")
                    break
            except Exception:
                pass
            time.sleep(0.8)
        if not ping_ok:
            raise TimeoutError(f"ping timed out for {tag}\n" + tail_log(tag))
        wait_one(tag, "TitleScreen", "status",
                 lambda st: st.get("game_state") == "TitleScreen",
                 max(1.0, deadline - time.time()))

    def wait_boot():
        # 顺序启动可避免 Xvfb/Proton 双实例同时初始化时的瞬时渲染竞争
        procs["host"] = launch_tag("host")
        wait_boot_tag("host")
        procs["client"] = launch_tag("client")
        wait_boot_tag("client")

    try:
        # Stage 1: cleanup + launch + baseline
        log(True, "Stage 1: baseline launch and Steam offline degradation")
        r = stop_all()
        require(r.returncode == 0, f"stop-instance.sh all rc={r.returncode}")
        # 清空测试用 MelonPreferences，保证队伍栏默认收起与 HUD 语言 Auto 默认值可被真实验证
        prefs_path = ROOT / ".local" / "game" / "UserData" / "MelonPreferences.cfg"
        try:
            prefs_path.unlink(missing_ok=True)
        except Exception:
            pass
        record("launch", {"ports": ports, "coop_port": args.coop_port, "seed": args.seed})
        wait_boot()

        vanilla_before = {tag: snapshot_vanilla_saves(ROOT / ".local" / f"prefix-{tag}") for tag in ports}
        for tag in ports:
            prefix = ROOT / ".local" / f"prefix-{tag}"
            coop_dir = prefix / SAVE_REL
            if coop_dir.is_dir():
                for p in coop_dir.iterdir():
                    if p.is_file() and p.name.startswith("SaveData_COOP_"):
                        p.unlink(missing_ok=True)

        baseline = wait_both("baseline coop_status patches", "coop_status",
                             lambda d: all(d[t].get("patch_failed") == 0 and int(d[t].get("patch_succeeded", 0)) >= 42 for t in ports),
                             stage_budget(SYNC_TIMEOUT))
        for tag in ports:
            cs = baseline[tag]
            require(cs.get("patch_failed") == 0, f"{tag}: patch_failed={cs.get('patch_failed')} failures={cs.get('patch_failures')}")
            require(int(cs.get("patch_succeeded", 0)) >= 42, f"{tag}: patch_succeeded={cs.get('patch_succeeded')}")
            require(cs.get("steam_available") is False, f"{tag}: steam_available should be false offline: {cs.get('steam_available')}")
            log(True, f"{tag}: patches={cs.get('patch_succeeded')}/{cs.get('patch_failed')} steam_available=false")

        steam = wait_both("steam status offline probe", "coop_steam_status",
                          lambda d: all(d[t].get("ok") is True and d[t].get("steam_available") is False for t in ports),
                          stage_budget(SYNC_TIMEOUT))
        record("stage1_baseline", {"coop_status": baseline, "steam_status": steam})
        log(True, "Stage 1 PASS")

        # Stage 2: lobby + native HUD + avatar swap
        log(True, "Stage 2: mixed-character lobby, native HUD and avatar slot swap")
        require(cmd_json(f"coop_host {args.coop_port}", port=ports["host"]).get("ok") is True, "coop_host failed")
        require(cmd_json(f"coop_join 127.0.0.1 {args.coop_port}", port=ports["client"]).get("ok") is True, "coop_join failed")
        wait_both("lobby connected", "coop_status",
                  lambda d: all(d[t].get("state") == "Lobby" and d[t].get("remote_connected") is True for t in ports),
                  stage_budget(LOBBY_TIMEOUT))
        require(cmd_json("coop_select_char Cinder", port=ports["host"]).get("ok") is True, "host select Cinder failed")
        require(cmd_json("coop_select_char Lisver", port=ports["client"]).get("ok") is True, "client select Lisver failed")
        wait_both("mixed characters in lobby", "coop_status",
                  lambda d: any(p.get("player_id") == 1 and p.get("character") == "Cinder" for p in d["host"].get("lobby_players") or [])
                  and any(p.get("player_id") == 2 and p.get("character") == "Lisver" for p in d["host"].get("lobby_players") or []),
                  stage_budget(SYNC_TIMEOUT))
        require(cmd_json(f"coop_start {args.seed} D1", port=ports["host"]).get("ok") is True, "coop_start failed")
        wait_both("battle turn 1 SelectDice", "status",
                  lambda d: all((d[t].get("battle") or {}).get("turn_state") == "SelectDice"
                                and (d[t].get("battle") or {}).get("turn_count") == 1
                                and len((d[t].get("battle") or {}).get("enemies") or []) >= 1 for t in ports),
                  stage_budget(BATTLE_INIT_TIMEOUT))

        ui_before = wait_both("native HUD and avatars ready", "coop_ui_status",
                              lambda d: all(d[t].get("native_hud_active") is True
                                            and int(d[t].get("avatar_count", 0)) >= 1
                                            and all(a.get("on_screen") is True
                                                    and a.get("render_mode") == "animator"
                                                    and a.get("sprite_driven") is True
                                                    for a in d[t].get("avatars") or [])
                                            for t in ports),
                              stage_budget(SYNC_TIMEOUT))
        for tag in ports:
            av = ui_before[tag]["avatars"][0]
            require(av.get("render_mode") == "animator", f"{tag}: render_mode must be animator: {av}")
            require(av.get("clone_mode") is True, f"{tag}: expected pure-visual clone avatar: {av}")
            require(av.get("sprite_driven") is True, f"{tag}: animator sprite not driven: {av}")
            require(av.get("sprite_name") not in (None, "", "empty"), f"{tag}: sprite_name invalid: {av}")
            require(ui_before[tag].get("party_panel_expanded") is False, f"{tag}: party panel must default collapsed: {ui_before[tag]}")
            require(ui_before[tag].get("hud_lang_mode") == "auto", f"{tag}: hud_lang_mode must default auto")
            sx, sy = av.get("screen", [0, 0])
            bx, by = av.get("body_screen", [sx, sy])
            require(-64 <= sx <= 1280 + 64 and -64 <= sy <= 720 + 64, f"{tag}: avatar screen out of frame {av}")
            require(abs(bx - sx) < 48 and abs(by - sy) < 48, f"{tag}: body_screen misaligned screen={av.get('screen')} body={av.get('body_screen')}")
            require(av.get("world") is not None, f"{tag}: avatar world missing {av}")
            log(True, f"{tag}: native_hud_active=true avatar P{av.get('player_id')} {av.get('character')} "
                      f"mode={av.get('render_mode')} sprite={av.get('sprite_name')} driven={av.get('sprite_driven')} "
                      f"world={av.get('world')} screen={av.get('screen')} slot={av.get('slot')}")

        # 4.1: 同水平线并排 + 左上角队伍栏默认收起/展开/收起 + HUD 双语切换/自动跟随游戏语言
        host_y0 = ui_before["host"]["avatars"][0]["world"][1]
        client_y0 = ui_before["client"]["avatars"][0]["world"][1]
        require(abs(host_y0 - client_y0) < 0.02, f"avatars not on same horizontal line: host_y={host_y0} client_y={client_y0}")
        host_lang0 = ui_before["host"].get("hud_lang_resolved")
        require(host_lang0 == "en", f"default game language should resolve HUD to en, got {host_lang0}")
        party_on = cmd_json("coop_toggle_party_panel on", port=ports["host"])
        require(party_on.get("ok") is True and party_on.get("party_panel_expanded") is True,
                f"coop_toggle_party_panel on failed: {party_on}")
        wait_one("host", "party panel expanded", "coop_ui_status",
                 lambda u: u.get("party_panel_expanded") is True, stage_budget(SYNC_TIMEOUT))
        prefs_after_party = prefs_path.read_text(encoding="utf-8", errors="replace") if prefs_path.exists() else ""
        require("PartyPanelExpanded" in prefs_after_party,
                f"PartyPanelExpanded not persisted to MelonPreferences: {prefs_after_party[:400]}")
        party_off = cmd_json("coop_toggle_party_panel off", port=ports["host"])
        require(party_off.get("ok") is True and party_off.get("party_panel_expanded") is False,
                f"coop_toggle_party_panel off failed: {party_off}")
        wait_one("host", "party panel collapsed", "coop_ui_status",
                 lambda u: u.get("party_panel_expanded") is False, stage_budget(SYNC_TIMEOUT))

        lang_zh = cmd_json("coop_set_hud_lang zh", port=ports["host"])
        require(lang_zh.get("ok") is True and lang_zh.get("hud_lang_resolved") == "zh-CN",
                f"coop_set_hud_lang zh failed: {lang_zh}")
        prefs_after_lang = prefs_path.read_text(encoding="utf-8", errors="replace") if prefs_path.exists() else ""
        require("HudLanguageMode" in prefs_after_lang,
                f"HudLanguageMode not persisted to MelonPreferences: {prefs_after_lang[:400]}")
        lang_en = cmd_json("coop_set_hud_lang en", port=ports["host"])
        require(lang_en.get("ok") is True and lang_en.get("hud_lang_resolved") == "en",
                f"coop_set_hud_lang en failed: {lang_en}")
        cmd_json("coop_set_hud_lang auto", port=ports["host"])
        game_zh = cmd_json("coop_set_game_lang zh", port=ports["host"])
        require(game_zh.get("ok") is True, f"coop_set_game_lang zh failed: {game_zh}")
        wait_one("host", "auto HUD follows Chinese game language", "coop_ui_status",
                 lambda u: u.get("hud_lang_mode") == "auto" and u.get("hud_lang_resolved") == "zh-CN",
                 stage_budget(SYNC_TIMEOUT))
        game_en = cmd_json("coop_set_game_lang en", port=ports["host"])
        require(game_en.get("ok") is True, f"coop_set_game_lang en failed: {game_en}")
        wait_one("host", "auto HUD follows English game language", "coop_ui_status",
                 lambda u: u.get("hud_lang_mode") == "auto" and u.get("hud_lang_resolved") == "en",
                 stage_budget(SYNC_TIMEOUT))
        log(True, f"4.1 checks: same-row y={host_y0:.2f}/{client_y0:.2f}, party panel collapsed default + toggle ok, "
                  f"HUD lang auto/zh/en + game-lang follow ok")

        host_avatar_before = ui_before["host"]["avatars"][0]
        client_avatar_before = ui_before["client"]["avatars"][0]
        host_local_before = ui_before["host"].get("local_order_index")
        client_local_before = ui_before["client"].get("local_order_index")
        require(host_local_before == 0 and client_local_before == 1,
                f"unexpected initial local slots host={host_local_before} client={client_local_before}")

        swap = cmd_json("coop_avatar_swap_order", port=ports["host"])
        require(swap.get("ok") is True, f"coop_avatar_swap_order failed: {swap}")
        wait_both("attack order swapped to [2,1]", "coop_status",
                  lambda d: d["host"].get("attack_order") == [2, 1] and d["client"].get("attack_order") == [2, 1],
                  stage_budget(SYNC_TIMEOUT))

        # wait avatar lerp to complete and assert world positions swapped
        deadline = time.time() + 8
        ui_after = None
        while time.time() < deadline:
            ui_after = {tag: cmd_json("coop_ui_status", port=ports[tag]) for tag in ports}
            hx = ui_after["host"]["avatars"][0]["world"][0]
            cx = ui_after["client"]["avatars"][0]["world"][0]
            if abs(hx - host_avatar_before["world"][0]) > 0.9 and abs(cx - client_avatar_before["world"][0]) > 0.9:
                break
            time.sleep(0.25)
        require(ui_after is not None, "no ui_after")
        host_avatar_after = ui_after["host"]["avatars"][0]
        client_avatar_after = ui_after["client"]["avatars"][0]
        require(host_avatar_after["order_index"] == 0 and client_avatar_after["order_index"] == 1,
                f"avatar slot indices wrong host={host_avatar_after['order_index']} client={client_avatar_after['order_index']}")
        require(ui_after["host"].get("local_order_index") == 1 and ui_after["client"].get("local_order_index") == 0,
                f"local order indices wrong host={ui_after['host'].get('local_order_index')} client={ui_after['client'].get('local_order_index')}")
        require(host_avatar_after["world"][0] > host_avatar_before["world"][0] + 0.9,
                f"host teammate avatar did not move to front slot: before={host_avatar_before['world']} after={host_avatar_after['world']}")
        require(client_avatar_after["world"][0] < client_avatar_before["world"][0] - 0.9,
                f"client teammate avatar did not move to back slot: before={client_avatar_before['world']} after={client_avatar_after['world']}")
        require(abs(host_avatar_after["world"][1] - host_avatar_before["world"][1]) < 0.02
                and abs(client_avatar_after["world"][1] - client_avatar_before["world"][1]) < 0.02,
                f"avatar Y changed during swap: host {host_avatar_before['world']}->{host_avatar_after['world']} "
                f"client {client_avatar_before['world']}->{client_avatar_after['world']}")
        log(True, f"avatar swap verified: host P2 x {host_avatar_before['world'][0]:.2f}->{host_avatar_after['world'][0]:.2f}, "
                  f"client P1 x {client_avatar_before['world'][0]:.2f}->{client_avatar_after['world'][0]:.2f}")
        record("stage2_lobby_ui_swap", {"ui_before": ui_before, "ui_after": ui_after, "swap": swap})
        log(True, "Stage 2 PASS")

        # Stage 3: attached gift dice + attached potion support
        log(True, "Stage 3: attached gift dice and potion support")
        host_status = cmd_json("coop_status", port=ports["host"])
        hand = host_status.get("local_hand") or []
        require(len(hand) > 0, f"host has no hand dice: {host_status.get('local_hand')}")
        pick = next((d for d in hand if d.get("dice_type") == "Attack"), hand[0])
        hand_index = int(pick["hand_index"])
        sel = cmd_json(f"coop_select_hand_dice {hand_index}", port=ports["host"])
        require(sel.get("ok") is True, f"coop_select_hand_dice failed: {sel}")
        ui_hl = wait_one("host", "gift highlight active", "coop_ui_status",
                         lambda u: u.get("gift_highlight") is True and int(u.get("gift_highlight_visible_count", 0)) >= 1,
                         stage_budget(SYNC_TIMEOUT))
        gift = cmd_json("coop_avatar_gift_selected", port=ports["host"])
        require(gift.get("ok") is True, f"coop_avatar_gift_selected failed: {gift}")
        gift_id = gift.get("gift_id")
        wait_both("gift placed on client board", "coop_status",
                  lambda d: any(g.get("gift_id") == gift_id and g.get("status") == "Placed" for g in (d["host"].get("sent_gifts") or []))
                  and any(g.get("gift_id") == gift_id for g in (d["client"].get("received_gifts") or [])),
                  stage_budget(SYNC_TIMEOUT))
        wait_one("host", "selection cleared after gift", "coop_ui_status",
                 lambda u: u.get("gift_highlight") is False,
                 stage_budget(SYNC_TIMEOUT))
        log(True, f"attached gift dice verified: hand[{hand_index}] {pick.get('dice_type')}:{pick.get('face_value')} -> P2 gift={gift_id}")

        give = cmd_json("coop_give_potion Block", port=ports["host"])
        require(give.get("ok") is True, f"coop_give_potion Block failed: {give}")
        granted = wait_one("host", "Block potion and attached quick bar", "coop_status",
                           lambda s: any(p.get("title") == "Block" and p.get("can_target_teammate") is True for p in (s.get("local_potions") or [])),
                           stage_budget(SYNC_TIMEOUT))
        potion = next(p for p in granted["local_potions"] if p.get("title") == "Block")
        potion_idx = int(potion["index"])
        amount = sum(int(e.get("amount", 0)) for e in (potion.get("effects") or []) if e.get("kind") == "Block")
        require(amount > 0, f"Block potion missing Block effect: {potion}")
        wait_one("host", "supportable potion count >= 1", "coop_ui_status",
                 lambda u: int(u.get("supportable_potion_count", 0)) >= 1,
                 stage_budget(SYNC_TIMEOUT))
        client_pre = cmd_json("coop_status", port=ports["client"])
        block_before = int(client_pre.get("local_player_block", 0))
        ack_before = int(granted.get("support_potion_acks", 0))
        used = cmd_json(f"coop_use_attached_potion {potion_idx} 2", port=ports["host"])
        require(used.get("ok") is True, f"coop_use_attached_potion failed: {used}")
        potion_applied = wait_both("attached potion acked and applied on client", "coop_status",
                                   lambda d: int(d["host"].get("support_potion_acks", 0)) > ack_before
                                   and int(d["host"].get("pending_support_potions", 0)) == 0
                                   and int(d["client"].get("local_player_block", 0)) >= block_before + amount,
                                   stage_budget(SYNC_TIMEOUT))
        log(True, f"attached potion support verified: Block +{amount}, client block {block_before}->{potion_applied['client'].get('local_player_block')}")
        record("stage3_attached_interactions", {"gift": gift, "select": sel, "highlight": ui_hl,
                                                "potion": used, "potion_applied": potion_applied})
        log(True, "Stage 3 PASS")

        # Stage 4: battle rejoin
        log(True, "Stage 4: partial battle damage, kill client, rejoin restore")
        for tag in ports:
            st = cmd_json("coop_status", port=ports[tag])
            hand_now = st.get("local_hand") or []
            placed = False
            last_place = None
            for d in hand_now[:3]:
                idx = int(d["hand_index"])
                try:
                    resp = send(f"place {idx}", timeout=8, port=ports[tag])
                except Exception as e:
                    last_place = str(e)
                    continue
                last_place = resp
                if resp.startswith("{") and '"placed":true' in resp:
                    placed = True
                    log(True, f"{tag}: placed hand[{idx}] {d.get('dice_type')} -> {resp[:120]}")
                    break
            if not placed:
                log(False, f"{tag}: no placeable hand die: {last_place}")
        require(cmd_json("finish", port=ports["host"]).get("ok") is True, "host finish failed")
        require(cmd_json("finish", port=ports["client"]).get("ok") is True, "client finish failed")
        turn2 = wait_both("Turn 2 SelectDice after partial damage", "status",
                          lambda d: all((d[t].get("battle") or {}).get("turn_state") == "SelectDice"
                                        and (d[t].get("battle") or {}).get("turn_count") == 2 for t in ports),
                          stage_budget(TURN_SYNC_TIMEOUT))
        turn2_coop = wait_both("Turn 2 authoritative enemy state", "coop_status",
                               lambda d: bool(d["host"].get("state_hash"))
                               and d["host"].get("state_hash") == d["client"].get("state_hash")
                               and len(d["host"].get("enemies") or []) >= 1,
                               stage_budget(SYNC_TIMEOUT))
        enemy_h = turn2_coop["host"]["enemies"][0]
        enemy_c = turn2_coop["client"]["enemies"][0]
        target_hp = int(enemy_h.get("hp"))
        enemy_max = int(enemy_h.get("scaled_max_hp", enemy_h.get("max_hp", 0)))
        require(enemy_h.get("hp") == enemy_c.get("hp"), f"turn2 enemy hp mismatch host={enemy_h} client={enemy_c}")
        require(0 < target_hp < enemy_max, f"expected partial damage on enemy, hp={target_hp} max={enemy_max}")
        revision_before = int(turn2_coop["host"].get("revision", 0))
        token_before = str(turn2_coop["host"].get("session_token", ""))
        require(bool(token_before), "host session_token empty after run start")
        log(True, f"partial battle state: enemy hp={target_hp}/{enemy_max} revision={revision_before} token={token_before}")

        coop_files = snapshot_coop_saves(ROOT / ".local" / "prefix-client")
        require(len(coop_files) >= 1, f"client isolated checkpoint missing: {coop_files}")
        log(True, f"client isolated checkpoint present: {sorted(coop_files.keys())}")

        # Kill client instance
        kill = subprocess.run([str(SCRIPTS / "stop-instance.sh"), "client"], cwd=str(ROOT))
        require(kill.returncode == 0, f"stop-instance.sh client rc={kill.returncode}")
        try:
            procs["client"].wait(timeout=5)
        except Exception:
            pass
        procs.pop("client", None)
        wait_prefix_clear("client", 12)
        time.sleep(1.0)
        try:
            (ROOT / ".local" / "prefix-client" / "pfx.lock").unlink(missing_ok=True)
        except Exception:
            pass
        host_down = wait_one("host", "host retains InBattle and marks P2 disconnected", "coop_status",
                             lambda s: s.get("state") == "InBattle" and 2 in (s.get("disconnected_players") or []),
                             stage_budget(SYNC_TIMEOUT))
        require(host_down["enemies"][0]["hp"] == target_hp, f"host enemy hp changed after disconnect: {host_down['enemies'][0]}")
        log(True, f"host retained battle after client kill: state={host_down.get('state')} disconnected={host_down.get('disconnected_players')} hp={host_down['enemies'][0]['hp']}")

        # Restart client and rejoin
        procs["client"] = launch_tag("client")
        # wait only for restarted client bridge
        deadline = time.time() + stage_budget(BOOT_TIMEOUT)
        client_ready = False
        while time.time() < deadline:
            ensure_alive()
            try:
                if send("ping", timeout=2, port=ports["client"]).strip() == "pong":
                    st = cmd_json("status", timeout=4, port=ports["client"])
                    if st.get("game_state") == "TitleScreen":
                        client_ready = True
                        break
            except Exception:
                pass
            time.sleep(0.8)
        require(client_ready, "restarted client did not reach TitleScreen")
        join2 = cmd_json(f"coop_join 127.0.0.1 {args.coop_port}", port=ports["client"])
        require(join2.get("ok") is True, f"rejoin coop_join failed: {join2}")
        rejoin_status = wait_one("client", "rejoin complete", "coop_rejoin_status",
                                 lambda s: s.get("is_rejoin") is True and s.get("rejoin_state") == "complete",
                                 stage_budget(REJOIN_TIMEOUT))
        log(True, f"client rejoin complete: {json.dumps(rejoin_status, ensure_ascii=False)}")
        require(rejoin_status.get("used_local_save") is True,
                f"rejoin should restore isolated save: {rejoin_status}")
        restored = wait_both("both ends restored enemy state and hash", "coop_status",
                             lambda d: d["host"].get("state") == "InBattle"
                             and d["client"].get("state") == "InBattle"
                             and len(d["client"].get("enemies") or []) >= 1
                             and d["host"].get("enemies") and d["host"]["enemies"][0].get("hp") == target_hp
                             and d["client"].get("enemies") and d["client"]["enemies"][0].get("hp") == target_hp
                             and d["host"].get("state_hash") == d["client"].get("state_hash")
                             and d["host"].get("local_state_hash") == d["host"].get("state_hash")
                             and d["client"].get("local_state_hash") == d["client"].get("state_hash")
                             and len(d["host"].get("disconnected_players") or []) == 0,
                             stage_budget(REJOIN_TIMEOUT))
        require(int(restored["host"].get("revision", 0)) >= revision_before, f"revision regressed: {restored['host'].get('revision')}")
        require(restored["host"].get("session_token") == token_before, "session token changed across rejoin")
        log(True, f"rejoin state restored: enemy hp={target_hp} hash={restored['host'].get('state_hash')} "
                  f"local_hash_equal=true disconnected={restored['host'].get('disconnected_players')}")

        # Down client -> finish battle -> victory revive 1 HP -> donation bar visible on host
        down = cmd_json("coop_down_self", port=ports["client"])
        require(down.get("ok") is True and down.get("local_downed") is True, f"coop_down_self failed: {down}")
        wait_both("P2 downed synced", "coop_status",
                  lambda d: 2 in (d["host"].get("downed_players") or []) and d["client"].get("local_downed") is True,
                  stage_budget(SYNC_TIMEOUT))
        kill_all = cmd_json("coop_kill_all", port=ports["host"])
        require(kill_all.get("ok") is True, f"coop_kill_all failed: {kill_all}")
        victory = wait_both("victory on both ends", "status",
                            lambda d: all((d[t].get("battle") or {}).get("turn_state") in VICTORY_STATES for t in ports),
                            stage_budget(VICTORY_TIMEOUT))
        post = wait_both("post-battle revive and native donate bar", "coop_status",
                         lambda d: d["client"].get("local_hp") == 1 and d["host"].get("post_battle_donation_allowed") is True,
                         stage_budget(SYNC_TIMEOUT))
        post_ui = wait_both("native donate bar visible", "coop_ui_status",
                            lambda d: d["host"].get("donate_bar_visible") is True,
                            stage_budget(SYNC_TIMEOUT))
        log(True, f"post-battle donate bar visible; client revived hp={post['client'].get('local_hp')}")
        record("stage4_rejoin_victory", {"rejoin_status": rejoin_status, "restored": restored,
                                         "victory": victory, "post": post, "post_ui": post_ui,
                                         "coop_checkpoint_files": sorted(coop_files.keys())})

        # BackToLobby must actually return to title screen
        for tag in ports:
            back = cmd_json("coop_back_to_lobby", port=ports[tag])
            require(back.get("ok") is True, f"{tag}: coop_back_to_lobby failed: {back}")
        wait_both("both back to TITLE_SCREEN", "status",
                  lambda d: all(d[t].get("game_state") == "TitleScreen" for t in ports),
                  stage_budget(TITLE_TIMEOUT))
        lobby_after = wait_both("session returned to Lobby", "coop_status",
                                lambda d: all(d[t].get("state") == "Lobby" for t in ports),
                                stage_budget(SYNC_TIMEOUT))
        log(True, f"BackToLobby verified: scene=TITLE_SCREEN state={lobby_after['host'].get('state')}")
        record("stage4_back_to_lobby", {"lobby_after": lobby_after})
        log(True, "Stage 4 PASS")

        # Stage 5: switch script self-test + vanilla save zero pollution
        log(True, "Stage 5: switch script isolation self-test and vanilla save SHA-256 check")
        tmp = ROOT / ".local" / "tmp" / "switch-test"
        if tmp.exists():
            import shutil
            shutil.rmtree(tmp)
        (tmp / "Mods").mkdir(parents=True, exist_ok=True)
        (tmp / "winhttp.dll").write_bytes(b"MOCK-WINHTTP")
        (tmp / "Mods" / "DitdFramework.dll").write_bytes(b"MOCK-FRAMEWORK")
        (tmp / "SaveData_RELEASE.bytes").write_bytes(b"VANILLA-SAVE-BYTES")
        (tmp / "SaveData_COOP_slot1.bytes").write_bytes(b"COOP-SAVE-BYTES")
        save_rel_before = sha256_file(tmp / "SaveData_RELEASE.bytes")
        save_coop_before = sha256_file(tmp / "SaveData_COOP_slot1.bytes")

        def run_switch(mode):
            r = subprocess.run(["bash", str(SCRIPTS / "ditd-switch-mode.sh"), "--game-dir", str(tmp), mode],
                               cwd=str(ROOT), capture_output=True, text=True)
            require(r.returncode == 0, f"switch {mode} rc={r.returncode} out={r.stdout} err={r.stderr}")
            return r.stdout

        s0 = run_switch("status")
        require("mode=coop" in s0 and "winhttp=present" in s0, f"unexpected initial switch status: {s0}")
        s1 = run_switch("vanilla")
        require("[OK]" in s1, f"vanilla switch failed: {s1}")
        s1b = run_switch("vanilla")
        require("[OK]" in s1b, f"vanilla idempotent switch failed: {s1b}")
        st2 = run_switch("status")
        require("mode=vanilla" in st2 and "winhttp=disabled" in st2 and "mods_active=1" in st2,
                f"unexpected vanilla status: {st2}")
        require(not (tmp / "winhttp.dll").exists(), "winhttp.dll should be moved out")
        s3 = run_switch("coop")
        require("[OK]" in s3, f"coop switch failed: {s3}")
        s3b = run_switch("coop")
        require("[OK]" in s3b, f"coop idempotent switch failed: {s3b}")
        st4 = run_switch("status")
        require("mode=coop" in st4 and "winhttp=present" in st4 and "mods_active=1" in st4, f"unexpected coop status: {st4}")
        require((tmp / "winhttp.dll").read_bytes() == b"MOCK-WINHTTP", "winhttp.dll content changed")
        require((tmp / "Mods" / "DitdFramework.dll").read_bytes() == b"MOCK-FRAMEWORK", "mod dll content changed")
        require(sha256_file(tmp / "SaveData_RELEASE.bytes") == save_rel_before, "simulated vanilla save changed")
        require(sha256_file(tmp / "SaveData_COOP_slot1.bytes") == save_coop_before, "simulated coop save changed")
        log(True, "switch script status/vanilla/coop/idempotent + saves untouched verified")

        # vanilla saves of real prefixes unchanged
        for tag in ports:
            prefix = ROOT / ".local" / f"prefix-{tag}"
            vanilla_after = snapshot_vanilla_saves(prefix)
            require(vanilla_after == vanilla_before[tag],
                    f"{tag}: vanilla save changed! before={vanilla_before[tag]} after={vanilla_after}")
            log(True, f"{tag}: vanilla SaveData_RELEASE SHA-256 unchanged")
        record("stage5_switch_and_clean", {"switch_status": st4, "vanilla_unchanged": True})

        stop_r = stop_all()
        require(stop_r.returncode == 0, f"final stop-instance.sh all rc={stop_r.returncode}")
        deadline = time.time() + 15
        lingering = lingering_processes()
        while lingering and time.time() < deadline:
            time.sleep(0.5)
            lingering = lingering_processes()
        require(not lingering, f"lingering prefix processes after stop: {lingering}")
        elapsed = round(time.time() - started_at, 3)
        log(True, f"Phase 4 E2E PASSED in {elapsed}s")
        record("pass", {
            "script": "e2e_phase4_rejoin_and_ui.py",
            "seed": args.seed,
            "elapsed": elapsed,
            "enemy_hp_preserved": target_hp,
            "vanilla_unchanged": True,
            "rejoin_used_local_save": True,
            "back_to_lobby": True,
        })
        return 0

    except Exception as e:
        log(False, str(e))
        record("error", {"message": str(e)})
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
