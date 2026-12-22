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
import re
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


def coop_prefs_path():
    return ROOT / ".local" / "game" / "UserData" / "MelonPreferences.cfg"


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
                             lambda d: all(d[t].get("patch_failed") == 0 and int(d[t].get("patch_succeeded", 0)) >= 45 for t in ports),
                             stage_budget(SYNC_TIMEOUT))
        for tag in ports:
            cs = baseline[tag]
            require(cs.get("patch_failed") == 0, f"{tag}: patch_failed={cs.get('patch_failed')} failures={cs.get('patch_failures')}")
            require(int(cs.get("patch_succeeded", 0)) >= 45, f"{tag}: patch_succeeded={cs.get('patch_succeeded')}")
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
        lobby_connected = wait_both("lobby connected", "coop_status",
                  lambda d: all(d[t].get("state") == "Lobby" and d[t].get("remote_connected") is True for t in ports),
                  stage_budget(LOBBY_TIMEOUT))

        # 2.0 首次进入联机：自动只读拷贝原版存档继承进度、默认无全解锁水印、合规默认拦截
        for tag in ports:
            cs = lobby_connected[tag]
            require(cs.get("seeded_from_vanilla") is True,
                    f"{tag}: first co-op entry must seed isolated save from vanilla: {cs}")
            require(bool(cs.get("seeded_source_path")) and bool(cs.get("seeded_target_path")),
                    f"{tag}: seed source/target path missing: {cs.get('seeded_source_path')} / {cs.get('seeded_target_path')}")
            require(cs.get("isolation_enabled") is True, f"{tag}: isolation should be enabled: {cs}")
            require(cs.get("force_all_unlocked") is False,
                    f"{tag}: ForceAllUnlocked must default false (no debug watermark): {cs}")
            require(cs.get("unlock_force_mode") == "Default",
                    f"{tag}: unlock_force_mode should default Default: {cs.get('unlock_force_mode')}")
            require(cs.get("allow_achievements_in_coop") is False and cs.get("block_achievements") is True,
                    f"{tag}: co-op achievements must default blocked: {cs}")
            require(cs.get("block_leaderboards_and_stats") is True,
                    f"{tag}: leaderboards/stats must always be blocked in isolation: {cs}")
            coop_files = snapshot_coop_saves(ROOT / ".local" / f"prefix-{tag}")
            require(set(coop_files.keys()) == {"SaveData_COOP_slot1.bytes"},
                    f"{tag}: expected only active slot1 seeded save, got {sorted(coop_files.keys())}")
            save_dir = ROOT / ".local" / f"prefix-{tag}" / SAVE_REL
            tmp_leftovers = [p.name for p in save_dir.glob("*.seed.tmp")] if save_dir.is_dir() else []
            require(not tmp_leftovers, f"{tag}: seed temp files left behind: {tmp_leftovers}")
            seeded_hashes = {info["sha"] for info in coop_files.values()}
            vanilla_hashes = set(vanilla_before[tag].values())
            require(bool(seeded_hashes & vanilla_hashes),
                    f"{tag}: seeded COOP file does not match any vanilla save hash: coop={seeded_hashes} vanilla={vanilla_hashes}")
            require(snapshot_vanilla_saves(ROOT / ".local" / f"prefix-{tag}") == vanilla_before[tag],
                    f"{tag}: vanilla save changed immediately after seeding")
            log(True, f"{tag}: seeded isolated save from vanilla (read-only, vanilla SHA unchanged) "
                      f"force_mode=Default allow_achievements=false")

        # 2.0b 合规开关拆分：默认成就/排行榜/统计均拦截；允许成就后排行榜与统计仍拦截且不写真实成就
        probe_default = cmd_json("coop_test_compliance", port=ports["host"])
        require(probe_default.get("ok") is True, f"default compliance probe failed: {probe_default}")
        require(int(probe_default.get("achievements_delta", 0)) == 1
                and int(probe_default.get("leaderboards_delta", 0)) == 1
                and int(probe_default.get("stats_delta", 0)) == 1,
                f"default compliance probe should block all three: {probe_default}")
        counts_before_allow = probe_default.get("counts") or {}
        allow_on = cmd_json("coop_set_allow_achievements on", port=ports["host"])
        require(allow_on.get("ok") is True
                and allow_on.get("allow_achievements_in_coop") is True
                and allow_on.get("block_achievements") is False
                and allow_on.get("block_leaderboards_and_stats") is True,
                f"coop_set_allow_achievements on failed: {allow_on}")
        prefs_after_allow = coop_prefs_path().read_text(encoding="utf-8", errors="replace") if coop_prefs_path().exists() else ""
        require(re.search(r"AllowCoopAchievements\s*=\s*true", prefs_after_allow, re.IGNORECASE) is not None,
                f"AllowCoopAchievements=true not persisted to MelonPreferences: {prefs_after_allow[:400]}")
        comp_status = cmd_json("coop_compliance_status", port=ports["host"])
        require(comp_status.get("ok") is True
                and comp_status.get("allow_achievements_in_coop") is True
                and comp_status.get("block_achievements") is False
                and comp_status.get("block_leaderboards_and_stats") is True,
                f"compliance_status mismatch after allow: {comp_status}")
        legacy_status = cmd_json("compliance_status", port=ports["host"])
        require(legacy_status.get("ok") is True and legacy_status.get("block_leaderboards_and_stats") is True,
                f"legacy compliance_status command failed: {legacy_status}")
        probe_allow = cmd_json("coop_test_compliance", port=ports["host"])
        require(probe_allow.get("ok") is True, f"allow-achievements compliance probe failed: {probe_allow}")
        require(int(probe_allow.get("achievements_delta", 0)) == 0,
                f"allow-achievements probe must skip real achievement write: {probe_allow}")
        require(int(probe_allow.get("leaderboards_delta", 0)) == 1 and int(probe_allow.get("stats_delta", 0)) == 1,
                f"leaderboards/stats must remain blocked when achievements allowed: {probe_allow}")
        require(int((probe_allow.get("counts") or {}).get("achievements", -1))
                == int(counts_before_allow.get("achievements", -2)),
                f"achievement blocked count changed while allowed: {counts_before_allow} -> {probe_allow.get('counts')}")
        allow_off = cmd_json("coop_set_allow_achievements off", port=ports["host"])
        require(allow_off.get("ok") is True
                and allow_off.get("allow_achievements_in_coop") is False
                and allow_off.get("block_achievements") is True
                and allow_off.get("block_leaderboards_and_stats") is True,
                f"coop_set_allow_achievements off failed: {allow_off}")
        prefs_after_off = coop_prefs_path().read_text(encoding="utf-8", errors="replace") if coop_prefs_path().exists() else ""
        require(re.search(r"AllowCoopAchievements\s*=\s*false", prefs_after_off, re.IGNORECASE) is not None,
                f"AllowCoopAchievements=false not persisted: {prefs_after_off[:400]}")
        # 调试全解锁开关默认关闭且可持久化切换，切换后需恢复 Off 保持默认无水印
        unlock_on = cmd_json("coop_set_force_unlock on", port=ports["host"])
        require(unlock_on.get("ok") is True
                and unlock_on.get("force_all_unlocked") is True
                and unlock_on.get("unlock_force_mode") == "ForceAllUnlockedAndSeen",
                f"coop_set_force_unlock on failed: {unlock_on}")
        prefs_unlock_on = coop_prefs_path().read_text(encoding="utf-8", errors="replace") if coop_prefs_path().exists() else ""
        require(re.search(r"ForceAllUnlockedDebug\s*=\s*true", prefs_unlock_on, re.IGNORECASE) is not None,
                f"ForceAllUnlockedDebug=true not persisted: {prefs_unlock_on[:400]}")
        unlock_off = cmd_json("coop_set_force_unlock off", port=ports["host"])
        require(unlock_off.get("ok") is True
                and unlock_off.get("force_all_unlocked") is False
                and unlock_off.get("unlock_force_mode") == "Default",
                f"coop_set_force_unlock off failed: {unlock_off}")
        log(True, "compliance split verified: default blocks a/l/s; allow skips achievement probe while "
                  "leaderboards/stats stay blocked; prefs persisted; unlock toggle default Off and persisted")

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
        stage2_status = {tag: cmd_json("coop_status", port=ports[tag]) for tag in ports}
        for tag in ports:
            av = ui_before[tag]["avatars"][0]
            remote_id = int(av.get("player_id", 0))
            remote_status = next((t for t in (stage2_status[tag].get("teammates") or [])
                                  if int(t.get("player_id", 0)) == remote_id), None)
            require(remote_status is not None, f"{tag}: remote teammate status missing: {stage2_status[tag].get('teammates')}")
            remote_hp = int(remote_status.get("hp", -1))
            require(av.get("render_mode") == "animator", f"{tag}: render_mode must be animator: {av}")
            require(av.get("clone_mode") is True, f"{tag}: expected pure-visual clone avatar: {av}")
            require(av.get("sprite_driven") is True, f"{tag}: animator sprite not driven: {av}")
            require(av.get("sprite_name") not in (None, "", "empty"), f"{tag}: sprite_name invalid: {av}")
            require(av.get("head_canvas_clone") is True, f"{tag}: native EntityCanvas head clone missing: {av}")
            require(av.get("head_heart_mode") == "native_canvas", f"{tag}: head_heart_mode must be native_canvas: {av}")
            require(str(av.get("head_hp_text")) == str(remote_hp),
                    f"{tag}: head_hp_text should match live HP {remote_hp}: {av}")
            require(av.get("head_block_visible") is False, f"{tag}: block should be hidden at 0: {av}")
            require(int(ui_before[tag].get("native_entity_canvas_count", 0)) > 0,
                    f"{tag}: native_entity_canvas_count invalid: {ui_before[tag].get('native_entity_canvas_count')}")
            require(int(ui_before[tag].get("missing_cjk_count", -1)) == 0,
                    f"{tag}: missing_cjk_count must be 0: {ui_before[tag].get('missing_cjk_count')} chars={ui_before[tag].get('missing_cjk_chars')}")
            require(ui_before[tag].get("missing_cjk_chars") in (None, ""),
                    f"{tag}: missing_cjk_chars should be empty: {ui_before[tag].get('missing_cjk_chars')}")
            require(ui_before[tag].get("party_panel_expanded") is False, f"{tag}: party panel must default collapsed: {ui_before[tag]}")
            require(ui_before[tag].get("hud_lang_mode") == "auto", f"{tag}: hud_lang_mode must default auto")
            sx, sy = av.get("screen", [0, 0])
            bx, by = av.get("body_screen", [sx, sy])
            require(-64 <= sx <= 1280 + 64 and -64 <= sy <= 720 + 64, f"{tag}: avatar screen out of frame {av}")
            require(abs(bx - sx) < 48 and abs(by - sy) < 48, f"{tag}: body_screen misaligned screen={av.get('screen')} body={av.get('body_screen')}")
            require(av.get("world") is not None, f"{tag}: avatar world missing {av}")
            log(True, f"{tag}: native_hud_active=true avatar P{av.get('player_id')} {av.get('character')} "
                      f"mode={av.get('render_mode')} sprite={av.get('sprite_name')} driven={av.get('sprite_driven')} "
                      f"world={av.get('world')} screen={av.get('screen')} slot={av.get('slot')} "
                      f"head={av.get('head_heart_mode')} hp={av.get('head_hp_text')} cjk_missing={ui_before[tag].get('missing_cjk_count')}")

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
        for tag in ports:
            require(int(ui_after[tag].get("native_entity_canvas_count", -1))
                    == int(ui_before[tag].get("native_entity_canvas_count", -2)),
                    f"{tag}: native_entity_canvas_count changed after clone/swap: "
                    f"{ui_before[tag].get('native_entity_canvas_count')}->{ui_after[tag].get('native_entity_canvas_count')}")
            avh = ui_after[tag]["avatars"][0]
            require(avh.get("head_canvas_clone") is True and avh.get("head_heart_mode") == "native_canvas",
                    f"{tag}: head canvas lost after swap: {avh}")
        host_hy = ui_after["host"]["avatars"][0].get("head_screen", [0, 0])[1]
        client_hy = ui_after["client"]["avatars"][0].get("head_screen", [0, 0])[1]
        require(abs(host_hy - client_hy) < 2.0, f"head hearts not aligned on same horizontal line: {host_hy}/{client_hy}")
        log(True, f"avatar swap verified: host P2 x {host_avatar_before['world'][0]:.2f}->{host_avatar_after['world'][0]:.2f}, "
                  f"client P1 x {client_avatar_before['world'][0]:.2f}->{client_avatar_after['world'][0]:.2f}")
        record("stage2_lobby_ui_swap", {"ui_before": ui_before, "ui_after": ui_after, "swap": swap})
        log(True, "Stage 2 PASS")

        # Stage 3: native teammate board viewer, gift lifecycle and potion support
        log(True, "Stage 3: teammate board viewer, gift lifecycle and potion support")
        host_base = cmd_json("coop_status", port=ports["host"])
        client_base = cmd_json("coop_status", port=ports["client"])
        host_baseline_total = int(host_base.get("local_total_dice", 0))
        client_baseline_total = int(client_base.get("local_total_dice", 0))
        host_baseline_energy = int(host_base.get("local_energy", 0))
        host_baseline_hand = int(host_base.get("local_hand_count", 0))
        host_baseline_sent = len(host_base.get("sent_gifts") or [])
        require(host_baseline_total > 0 and client_baseline_total > 0,
                f"invalid baseline total dice host={host_baseline_total} client={client_baseline_total}")
        log(True, f"stage3 baselines host_piles={host_base.get('local_piles')} client_piles={client_base.get('local_piles')}")

        def is_plain_die(d):
            props = [str(x) for x in (d.get("properties") or [])]
            return not any("Glass" in p or "Faulty" in p for p in props)

        def pick_host_hand_die(prefer_attack=False):
            st = cmd_json("coop_status", port=ports["host"])
            hand_now = st.get("local_hand") or []
            require(len(hand_now) > 0, f"host has no hand dice: {st.get('local_hand')}")
            plain = [d for d in hand_now if is_plain_die(d)] or hand_now
            if prefer_attack:
                pick = next((d for d in plain if d.get("dice_type") == "Attack"), plain[0])
            else:
                pick = min(plain, key=lambda d: int(d.get("energy_cost", 1)))
            return pick, int(pick["hand_index"]), hand_now

        # 3.1 Gift A -> client board -> move within board -> return out of board auto refund
        pick_a, hand_index_a, _ = pick_host_hand_die(prefer_attack=True)
        sel_a = cmd_json(f"coop_select_hand_dice {hand_index_a}", port=ports["host"])
        require(sel_a.get("ok") is True, f"coop_select_hand_dice A failed: {sel_a}")
        ui_hl = wait_one("host", "gift highlight active", "coop_ui_status",
                         lambda u: u.get("gift_highlight") is True and int(u.get("gift_highlight_visible_count", 0)) >= 1,
                         stage_budget(SYNC_TIMEOUT))
        gift_a = cmd_json("coop_avatar_gift_selected", port=ports["host"])
        require(gift_a.get("ok") is True, f"coop_avatar_gift_selected A failed: {gift_a}")
        gift_a_id = gift_a.get("gift_id")
        wait_both("gift A placed on client board", "coop_status",
                  lambda d: any(g.get("gift_id") == gift_a_id and g.get("status") == "Placed" for g in (d["host"].get("sent_gifts") or []))
                  and any(g.get("gift_id") == gift_a_id for g in (d["client"].get("received_gifts") or [])),
                  stage_budget(SYNC_TIMEOUT))
        wait_one("host", "selection cleared after gift A", "coop_ui_status",
                 lambda u: u.get("gift_highlight") is False,
                 stage_budget(SYNC_TIMEOUT))

        client_before_move = cmd_json("coop_status", port=ports["client"])
        client_energy_before_ops = int(client_before_move.get("local_energy", 0))
        client_hand_before_ops = int(client_before_move.get("local_hand_count", 0))
        moved = cmd_json(f"coop_test_gift_move {gift_a_id}", port=ports["client"])
        require(moved.get("ok") is True, f"coop_test_gift_move failed: {moved}")
        require(int(moved.get("new_slot_x", -1)) >= 0 and int(moved.get("new_slot_y", -1)) >= 0,
                f"coop_test_gift_move missing slot: {moved}")
        wait_one("client", "gift moved within board tracked", "coop_status",
                 lambda st: any(g.get("gift_id") == gift_a_id
                                and int(g.get("slot_x", -9)) == int(moved["new_slot_x"])
                                and int(g.get("slot_y", -9)) == int(moved["new_slot_y"])
                                for g in (st.get("received_gifts") or []))
                 and int((st.get("gift_lifecycle") or {}).get("moved_on_board", 0)) >= 1,
                 stage_budget(SYNC_TIMEOUT))
        client_after_move = cmd_json("coop_status", port=ports["client"])
        require(int(client_after_move.get("local_energy", 0)) == client_energy_before_ops,
                f"moving received gift charged/changed client energy: {client_energy_before_ops}->{client_after_move.get('local_energy')}")
        require(int(client_after_move.get("local_hand_count", 0)) == client_hand_before_ops,
                f"moving received gift changed client hand: {client_hand_before_ops}->{client_after_move.get('local_hand_count')}")
        log(True, f"received gift moved within board: {gift_a_id} -> ({moved.get('new_slot_x')},{moved.get('new_slot_y')}) no energy charge")

        returned = cmd_json(f"coop_test_gift_return {gift_a_id} hand", port=ports["client"])
        require(returned.get("ok") is True, f"coop_test_gift_return failed: {returned}")
        refunded = wait_both("gift A returned out of board and refunded to host hand", "coop_status",
                             lambda d: not any(g.get("gift_id") == gift_a_id for g in (d["client"].get("received_gifts") or []))
                             and any(g.get("gift_id") == gift_a_id and g.get("status") == "Rejected" and g.get("refunded") is True
                                     for g in (d["host"].get("sent_gifts") or [])),
                             stage_budget(SYNC_TIMEOUT))
        require(int(refunded["client"].get("local_hand_count", 0)) == client_hand_before_ops,
                f"client hand increased after gift return (received die leaked into hand): "
                f"{client_hand_before_ops}->{refunded['client'].get('local_hand_count')}")
        require(int(refunded["client"].get("local_energy", 0)) <= client_energy_before_ops,
                f"client energy white-piao after gift return: {client_energy_before_ops}->{refunded['client'].get('local_energy')}")
        require(int(refunded["client"].get("local_total_dice", 0)) == client_baseline_total,
                f"client total dice changed after returned gift: {client_baseline_total}->{refunded['client'].get('local_total_dice')}")
        require(int(refunded["host"].get("local_energy", 0)) == host_baseline_energy,
                f"host energy not refunded after returned gift: {host_baseline_energy}->{refunded['host'].get('local_energy')}")
        require(int(refunded["host"].get("local_hand_count", 0)) == host_baseline_hand,
                f"host hand not restored after returned gift: {host_baseline_hand}->{refunded['host'].get('local_hand_count')}")
        require(int(refunded["host"].get("local_total_dice", 0)) == host_baseline_total,
                f"host total dice changed after returned gift: {host_baseline_total}->{refunded['host'].get('local_total_dice')}")
        require(int((refunded["client"].get("gift_lifecycle") or {}).get("returned_out_of_board", 0)) >= 1,
                f"client returned_out_of_board counter not incremented: {refunded['client'].get('gift_lifecycle')}")
        log(True, f"gift A returned out-of-board: no client hand/energy leak, host hand+energy refunded")

        # 3.2b Drag-release gift path: both board viewer slot and native HUD hotzone
        def drag_release_gift(flow_name):
            pick, hand_idx, _ = pick_host_hand_die(prefer_attack=False)
            sel = cmd_json(f"coop_select_hand_dice {hand_idx}", port=ports["host"])
            require(sel.get("ok") is True, f"drag {flow_name}: select hand die failed: {sel}")
            wait_one("host", f"drag {flow_name} highlight active", "coop_ui_status",
                     lambda u: u.get("gift_highlight") is True and int(u.get("selected_gift_hand_index", -1)) >= 0,
                     stage_budget(SYNC_TIMEOUT))
            sent_before = {g.get("gift_id") for g in (cmd_json("coop_status", port=ports["host"]).get("sent_gifts") or [])}
            if flow_name == "board_viewer":
                viewer_open = cmd_json("coop_toggle_teammate_board on", port=ports["host"])
                require(viewer_open.get("teammate_board_open") is True, f"open viewer failed: {viewer_open}")
                ui = wait_one("host", "viewer slot hits ready", "coop_ui_status",
                              lambda u: u.get("teammate_board_open") is True
                              and len(u.get("teammate_board_slot_hits") or []) >= 1,
                              stage_budget(SYNC_TIMEOUT))
                hits = [h for h in (ui.get("teammate_board_slot_hits") or []) if int(h.get("player_id", 0)) == 2]
                require(len(hits) >= 1, f"drag board_viewer: no client slot hit rects: {ui.get('teammate_board_slot_hits')}")
                hit = hits[0]
                rel = cmd_json(f"coop_test_ui_drag_release {hit['screen_x']} {hit['screen_y']}", port=ports["host"])
                require(rel.get("ok") is True and rel.get("flow") == "board_viewer"
                        and int(rel.get("to_player_id", 0)) == 2
                        and int(rel.get("slot_x", -99)) == int(hit.get("slot_x"))
                        and int(rel.get("slot_y", -99)) == int(hit.get("slot_y")),
                        f"drag board_viewer release failed: {rel} hit={hit}")
                # 短窗内同手牌/同目标/同槽位二次触发必须被去重门静默抑制，绝不连送两颗骰子
                dup = cmd_json(f"coop_test_ui_drag_release {hit['screen_x']} {hit['screen_y']} {rel['hand_index']}",
                               port=ports["host"])
                require(dup.get("ok") is False and dup.get("message") == "duplicate_suppressed",
                        f"drag board_viewer duplicate trigger not suppressed: {dup}")
                expected_slot = (int(hit.get("slot_x")), int(hit.get("slot_y")))
                cmd_json("coop_toggle_teammate_board off", port=ports["host"])
            else:
                viewer = cmd_json("coop_toggle_teammate_board", port=ports["host"])
                if viewer.get("teammate_board_open") is True:
                    cmd_json("coop_toggle_teammate_board off", port=ports["host"])
                ui = wait_one("host", "gift hotzone ready", "coop_ui_status",
                              lambda u: u.get("teammate_board_open") is False
                              and any(int(h.get("player_id", 0)) == 2 and h.get("active") is True
                                      for h in (u.get("gift_hotzones") or [])),
                              stage_budget(SYNC_TIMEOUT))
                zones = [h for h in (ui.get("gift_hotzones") or []) if int(h.get("player_id", 0)) == 2]
                require(len(zones) >= 1, f"drag native_hud: no hotzone for P2: {ui.get('gift_hotzones')}")
                zone = zones[0]
                rel = cmd_json(f"coop_test_ui_drag_release {zone['screen_x']} {zone['screen_y']}", port=ports["host"])
                require(rel.get("ok") is True and rel.get("flow") == "native_hud"
                        and int(rel.get("to_player_id", 0)) == 2,
                        f"drag native_hud release failed: {rel} zone={zone}")
                expected_slot = None

            placed = wait_both(f"drag {flow_name} gift placed on client board", "coop_status",
                               lambda d: any(g.get("gift_id") not in sent_before and g.get("status") == "Placed"
                                             for g in (d["host"].get("sent_gifts") or []))
                               and any(g.get("gift_id") not in sent_before
                                       for g in (d["client"].get("received_gifts") or [])),
                               stage_budget(SYNC_TIMEOUT))
            new_gifts = [g for g in (placed["host"].get("sent_gifts") or []) if g.get("gift_id") not in sent_before]
            require(len(new_gifts) == 1, f"drag {flow_name}: expected exactly 1 new gift, got {new_gifts}")
            new_id = new_gifts[0].get("gift_id")
            client_gift = next(g for g in (placed["client"].get("received_gifts") or []) if g.get("gift_id") == new_id)
            if expected_slot is not None:
                require(int(client_gift.get("slot_x", -9)) == expected_slot[0]
                        and int(client_gift.get("slot_y", -9)) == expected_slot[1],
                        f"drag board_viewer placed into wrong slot: {client_gift} expected={expected_slot}")
            # Return out-of-board to keep later played-gift accounting deterministic
            ret = cmd_json(f"coop_test_gift_return {new_id} hand", port=ports["client"])
            require(ret.get("ok") is True, f"drag {flow_name}: return gift failed: {ret}")
            wait_both(f"drag {flow_name} gift refunded after return", "coop_status",
                      lambda d: not any(g.get("gift_id") == new_id for g in (d["client"].get("received_gifts") or []))
                      and any(g.get("gift_id") == new_id and g.get("status") == "Rejected" and g.get("refunded") is True
                              for g in (d["host"].get("sent_gifts") or [])),
                      stage_budget(SYNC_TIMEOUT))
            log(True, f"drag-release gift verified via {flow_name}: {new_id} slot={expected_slot} -> refunded on return")

        drag_release_gift("board_viewer")
        drag_release_gift("native_hud")

        # 3.2 Gift B -> leave on client board until turn end (played ownership test)
        pick_b, hand_index_b, _ = pick_host_hand_die(prefer_attack=False)
        sel_b = cmd_json(f"coop_select_hand_dice {hand_index_b}", port=ports["host"])
        require(sel_b.get("ok") is True, f"coop_select_hand_dice B failed: {sel_b}")
        gift_b = cmd_json("coop_avatar_gift_selected", port=ports["host"])
        require(gift_b.get("ok") is True, f"coop_avatar_gift_selected B failed: {gift_b}")
        gift_b_id = gift_b.get("gift_id")
        wait_both("gift B placed on client board", "coop_status",
                  lambda d: any(g.get("gift_id") == gift_b_id and g.get("status") == "Placed" for g in (d["host"].get("sent_gifts") or []))
                  and any(g.get("gift_id") == gift_b_id for g in (d["client"].get("received_gifts") or [])),
                  stage_budget(SYNC_TIMEOUT))
        wait_one("host", "selection cleared after gift B", "coop_ui_status",
                 lambda u: u.get("gift_highlight") is False,
                 stage_budget(SYNC_TIMEOUT))
        log(True, f"gift B placed and kept for played-discard test: {gift_b_id}")

        # 3.3 Host places a board die, client opens read-only teammate board viewer
        host_place_pick, host_place_idx, _ = pick_host_hand_die(prefer_attack=False)
        place_resp = send(f"place {host_place_idx}", timeout=8, port=ports["host"])
        require('"placed":true' in place_resp, f"host place for board viewer failed: {place_resp}")
        wait_one("host", "host board contains placed die", "coop_status",
                 lambda st: int((st.get("local_piles") or {}).get("board", 0)) >= 1,
                 stage_budget(SYNC_TIMEOUT))
        viewer_on = cmd_json("coop_toggle_teammate_board on", port=ports["client"])
        require(viewer_on.get("ok") is True and viewer_on.get("teammate_board_open") is True,
                f"open teammate board failed: {viewer_on}")
        viewer_ui = wait_one("client", "teammate board viewer shows host board and hand", "coop_ui_status",
                             lambda u: u.get("teammate_board_open") is True
                             and int(u.get("teammate_board_slot_count", 0)) >= 1
                             and int(u.get("teammate_board_dice_count", 0)) >= 1
                             and int(u.get("teammate_board_hand_count", 0)) >= 1
                             and u.get("teammate_board_visual_mode") == "native_visual_dice"
                             and int(u.get("teammate_board_native_dice_count", 0)) >= 1
                             and int(u.get("teammate_board_fallback_dice_count", 1)) == 0,
                             stage_budget(SYNC_TIMEOUT))
        require(int(viewer_ui.get("teammate_board_player_id", 0)) == 1,
                f"teammate board viewer wrong player: {viewer_ui}")
        face_ratio = float(viewer_ui.get("teammate_board_face_ratio", 0.0))
        require(face_ratio >= 0.35,
                f"teammate board cloned dice face ratio too small: {face_ratio} ui={viewer_ui}")
        log(True, f"teammate board viewer verified: player=P{viewer_ui.get('teammate_board_player_id')} "
                  f"slots={viewer_ui.get('teammate_board_slot_count')} dice={viewer_ui.get('teammate_board_dice_count')} "
                  f"hand={viewer_ui.get('teammate_board_hand_count')} mode={viewer_ui.get('teammate_board_visual_mode')} "
                  f"face_ratio={face_ratio:.3f}")
        viewer_off = cmd_json("coop_toggle_teammate_board off", port=ports["client"])
        require(viewer_off.get("ok") is True and viewer_off.get("teammate_board_open") is False,
                f"close teammate board failed: {viewer_off}")
        wait_one("client", "teammate board viewer closed", "coop_ui_status",
                 lambda u: u.get("teammate_board_open") is False,
                 stage_budget(SYNC_TIMEOUT))

        # 3.4 Attached potion support + native head block shield assertion
        give = cmd_json("coop_give_potion Block", port=ports["host"])
        require(give.get("ok") is True, f"coop_give_potion Block failed: {give}")
        granted = wait_one("host", "Block potion and attached quick bar", "coop_status",
                           lambda st: any(p.get("title") == "Block" and p.get("can_target_teammate") is True for p in (st.get("local_potions") or [])),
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
        client_block_now = int(potion_applied["client"].get("local_player_block", 0))
        client_hp_now = int(potion_applied["client"].get("local_player_hp", 0))
        shield_ui = wait_one("host", "teammate native head shield visible and synced", "coop_ui_status",
                             lambda u: all(a.get("head_canvas_clone") is True
                                           and a.get("head_block_visible") is True
                                           and str(a.get("head_block_text")) == str(client_block_now)
                                           and str(a.get("head_hp_text")) == str(client_hp_now)
                                           for a in u.get("avatars") or []),
                             stage_budget(SYNC_TIMEOUT))
        log(True, f"attached potion support verified: Block +{amount}, client block {block_before}->{client_block_now}, "
                  f"native head shield visible text={shield_ui['avatars'][0].get('head_block_text')}")

        # 3.5 Diagnostic probe snapshot export contains gift/ui/dump_snapshot events
        diag_dump = cmd_json("coop_dump_diag", port=ports["host"])
        require(diag_dump.get("ok") is True, f"coop_dump_diag failed: {diag_dump}")
        diag_path = ROOT / ".local" / "game" / "UserData" / "DitdCoop_Diagnostics.jsonl"
        require(diag_path.exists(), f"diagnostics file missing: {diag_path}")
        diag_cats = set()
        diag_evs = set()
        for line in diag_path.read_text(encoding="utf-8", errors="replace").splitlines():
            if not line.strip():
                continue
            parsed = json.loads(line)
            diag_cats.add(parsed.get("cat"))
            diag_evs.add(parsed.get("ev"))
            for key in ("ts_ms", "cat", "ev", "role", "battle_id", "turn", "rev", "data"):
                require(key in parsed, f"diagnostics line missing {key}: {line[:200]}")
        require("gift" in diag_cats, f"diagnostics missing gift category: {sorted(diag_cats)}")
        require("ui" in diag_cats, f"diagnostics missing ui category: {sorted(diag_cats)}")
        require("dump_snapshot" in diag_evs, f"diagnostics missing dump_snapshot event: {sorted(diag_evs)}")
        log(True, f"diagnostics probe verified: path={diag_path} cats={sorted(diag_cats)} events={len(diag_evs)}")
        record("stage3_attached_interactions", {"gift_a": gift_a, "gift_b": gift_b, "select": sel_a, "highlight": ui_hl,
                                                "moved": moved, "returned": returned, "viewer_on": viewer_on,
                                                "viewer_ui": viewer_ui, "potion": used, "potion_applied": potion_applied,
                                                "shield_ui": shield_ui, "diag_dump": diag_dump})
        log(True, "Stage 3 PASS")

        # Stage 4: battle rejoin
        log(True, "Stage 4: partial battle damage, kill client, rejoin restore")
        for tag in ports:
            st = cmd_json("coop_status", port=ports[tag])
            hand_now = st.get("local_hand") or []
            hand_sorted = sorted(hand_now, key=lambda d: 0 if "attack" in str(d.get("dice_type", "")).lower() else 1)
            placed = False
            last_place = None
            for d in hand_sorted:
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
        host_pre_finish = cmd_json("coop_status", port=ports["host"])
        client_pre_finish = cmd_json("coop_status", port=ports["client"])
        host_pre_discard = int((host_pre_finish.get("local_piles") or {}).get("discard", 0))
        host_pre_board = int((host_pre_finish.get("local_piles") or {}).get("board", 0))
        client_pre_discard = int((client_pre_finish.get("local_piles") or {}).get("discard", 0))
        client_pre_board = int((client_pre_finish.get("local_piles") or {}).get("board", 0))
        require(host_pre_board >= 1 and client_pre_board >= 1,
                f"board dice missing before finish host_board={host_pre_board} client_board={client_pre_board}")
        log(True, f"pre-finish piles host={host_pre_finish.get('local_piles')} total={host_pre_finish.get('local_total_dice')} "
                  f"client={client_pre_finish.get('local_piles')} total={client_pre_finish.get('local_total_dice')}")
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
        turn2_coop = wait_both("Turn 2 gift ownership cleanup applied", "coop_status",
                               lambda d: int((d["host"].get("gift_lifecycle") or {}).get("sent_to_discard", 0)) >= 1
                               and int((d["client"].get("gift_lifecycle") or {}).get("received_purged", 0)) >= 1
                               and len(d["host"].get("sent_gifts") or []) == 0
                               and len(d["client"].get("received_gifts") or []) == 0,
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
        host_pre_total = int(host_pre_finish.get("local_total_dice", 0))
        client_pre_total = int(client_pre_finish.get("local_total_dice", 0))
        host_post_total = int(turn2_coop["host"].get("local_total_dice", 0))
        client_post_total = int(turn2_coop["client"].get("local_total_dice", 0))
        host_lifecycle = turn2_coop["host"].get("gift_lifecycle") or {}
        client_lifecycle = turn2_coop["client"].get("gift_lifecycle") or {}
        require(host_post_total == host_baseline_total and host_post_total == host_pre_total + 1,
                f"host total dice should regain played gift: baseline={host_baseline_total} pre={host_pre_total} post={host_post_total}")
        require(client_post_total == client_baseline_total and client_post_total == client_pre_total - 1,
                f"client total dice polluted by gifted die after purge: baseline={client_baseline_total} pre={client_pre_total} post={client_post_total}")
        require(int(host_lifecycle.get("sent_to_discard", 0)) >= 1,
                f"host gift sent_to_discard counter missing: {host_lifecycle}")
        require(str(host_lifecycle.get("last_returned_pile")) == "discard",
                f"played gift should be returned to discard pile, got {host_lifecycle.get('last_returned_pile')}")
        require(int(client_lifecycle.get("received_purged", 0)) >= 1,
                f"client received_purged counter missing: {client_lifecycle}")
        require(len(turn2_coop["host"].get("sent_gifts") or []) == 0
                and len(turn2_coop["client"].get("received_gifts") or []) == 0,
                f"gift maps not cleared at next turn: host={turn2_coop['host'].get('sent_gifts')} client={turn2_coop['client'].get('received_gifts')}")
        log(True, f"played gift ownership verified: host total {host_pre_total}+1={host_post_total} pile={host_lifecycle.get('last_returned_pile')}, "
                  f"client total {client_pre_total}-1={client_post_total}, discard_piles host={turn2_coop['host'].get('local_piles')} "
                  f"client={turn2_coop['client'].get('local_piles')}")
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
        rejoin_ui = wait_one("client", "rejoined client native head and HUD ready", "coop_ui_status",
                             lambda u: u.get("native_hud_active") is True
                             and int(u.get("avatar_count", 0)) >= 1
                             and all(a.get("head_canvas_clone") is True and a.get("head_heart_mode") == "native_canvas"
                                     for a in u.get("avatars") or [])
                             and int(u.get("missing_cjk_count", -1)) == 0,
                             stage_budget(SYNC_TIMEOUT))
        require(int(rejoin_ui.get("native_entity_canvas_count", -1)) == int(ui_before["client"].get("native_entity_canvas_count", -2)),
                f"client native_entity_canvas_count changed after rejoin: "
                f"{ui_before['client'].get('native_entity_canvas_count')}->{rejoin_ui.get('native_entity_canvas_count')}")
        log(True, f"rejoin state restored: enemy hp={target_hp} hash={restored['host'].get('state_hash')} "
                  f"local_hash_equal=true disconnected={restored['host'].get('disconnected_players')} "
                  f"head={rejoin_ui['avatars'][0].get('head_heart_mode')} hp_text={rejoin_ui['avatars'][0].get('head_hp_text')}")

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
