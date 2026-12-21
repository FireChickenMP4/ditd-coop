#!/usr/bin/env python3
"""Automated PoC smoke test: start a run, play one turn via the probe mod, log states."""
import json, pathlib, sys, time
sys.path.insert(0, str(pathlib.Path(__file__).parent))
from probe_lib import cmd_json, send, wait_for

OUT = pathlib.Path(__file__).resolve().parent.parent / ".local/logs/poc_smoke.jsonl"

def log(ev, data):
    rec = {"t": time.time(), "ev": ev, "data": data}
    print(json.dumps(rec, ensure_ascii=False)[:1200])
    with OUT.open("a", encoding="utf-8") as f:
        f.write(json.dumps(rec, ensure_ascii=False) + "\n")

def main():
    OUT.parent.mkdir(parents=True, exist_ok=True)
    if OUT.exists():
        OUT.unlink()
    log("ping", send("ping"))
    st = cmd_json("status")
    log("initial", st)
    if (st.get("game_state") == "TitleScreen"):
        log("startrun", cmd_json("startrun Cinder D1 false"))
    elif st.get("game_state") != "BattleFloor":
        # map state: enter battle scene is automatic only from fresh start; just wait
        pass
    st = wait_for(lambda s: (s.get("battle") or {}).get("turn_state") == "SelectDice", timeout=40, what="SelectDice")
    log("select_dice", st)
    log("board_initial", cmd_json("board"))
    # place dice one at a time while energy allows and hand has dice
    for i in range(6):
        st = cmd_json("status")
        energy = st["dice"]["energy"]
        hand = st["dice"]["hand"]
        if energy <= 0 or not hand:
            break
        r = cmd_json(f"place {0}")
        log("place", r)
        time.sleep(0.4)
    log("status_after_place", cmd_json("status"))
    log("board_after_place", cmd_json("board"))
    log("finish", cmd_json("finish"))
    st = wait_for(lambda s: (s.get("battle") or {}).get("turn_state") not in (None, "SelectDice", "DrawDice", "PreBoardActions", "ShowBoard", "TurnBeginningActions", "Intro") or (s.get("battle") or {}).get("turn_count", 0) >= 2, timeout=60, what="turn resolved")
    log("after_finish", st)
    time.sleep(3)
    log("final", cmd_json("status"))

if __name__ == "__main__":
    main()
