#!/usr/bin/env python3
"""Automated PoC smoke test: start a run, play one real turn, assert combat results.

Usage: python3 scripts/poc_smoke.py [tag]
Writes .local/logs/poc_smoke_<tag>.jsonl and exits non-zero on failure.
"""
import argparse, json, pathlib, sys, time

ROOT = pathlib.Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "scripts"))
from probe_lib import cmd_json, send, wait_for


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("tag", nargs="?", default="run")
    args = ap.parse_args()
    out = ROOT / ".local/logs" / f"poc_smoke_{args.tag}.jsonl"
    out.parent.mkdir(parents=True, exist_ok=True)
    if out.exists():
        out.unlink()

    def log(ev, data):
        rec = {"t": round(time.time(), 3), "ev": ev, "data": data}
        print(json.dumps(rec, ensure_ascii=False)[:900])
        with out.open("a", encoding="utf-8") as f:
            f.write(json.dumps(rec, ensure_ascii=False) + "\n")

    log("ping", send("ping").strip())
    st = cmd_json("status")
    log("initial", {"scene": st["scene"], "state": st["game_state"]})
    if st["game_state"] == "TitleScreen":
        log("startrun", cmd_json("startrun Cinder D1 false"))
    st = wait_for(lambda s: (s.get("battle") or {}).get("turn_state") == "SelectDice",
                  timeout=180, interval=1.0, what="SelectDice")
    log("select_dice", st)
    enemy0 = st["battle"]["enemies"][0]["hp"]
    turn0 = st["battle"]["turn_count"]
    energy0 = st["dice"]["energy"]
    log("board_initial", cmd_json("board"))

    hand = st["dice"]["hand"]
    attack_idx = next((i for i, d in enumerate(hand) if d["type"] == "Attack"), None)
    boost_idx = next((i for i, d in enumerate(hand) if d["type"] == "Boost"), None)
    assert attack_idx is not None and boost_idx is not None, f"missing attack/boost in hand: {hand}"

    r = cmd_json(f"place {attack_idx}")
    log("place_attack", r)
    assert r.get("placed") is True, r
    board1 = cmd_json("board")
    log("board_after_attack", board1)
    occupied = [s for s in board1["slots"] if s["dice"]]
    assert any(d["dice"].startswith("Attack:") for d in occupied), "attack die not on board"

    r = cmd_json(f"place {boost_idx}")
    log("place_boost", r)
    assert r.get("placed") is True, r
    st2 = cmd_json("status")
    log("status_after_place", st2)
    assert st2["dice"]["energy"] < energy0, "energy did not decrease"
    assert any(d["type"] == "Attack" for d in st2["dice"]["board"]), "attack die not in diceOnBoard"
    assert any(d["type"] == "Boost" for d in st2["dice"]["board"]), "boost die not in diceOnBoard"

    log("finish", cmd_json("finish"))
    st3 = wait_for(lambda s: ((s.get("battle") or {}).get("turn_count", 0) > turn0),
                   timeout=240, interval=1.5, what="next turn (turn_count > initial)")
    log("after_finish", st3)
    enemy1 = st3["battle"]["enemies"][0]["hp"] if st3["battle"]["enemies"] else 0
    assert enemy1 < enemy0 or not st3["battle"]["enemies"], f"enemy hp unchanged: {enemy0} -> {enemy1}"
    assert st3["battle"]["turn_count"] == turn0 + 1, st3["battle"]["turn_count"]
    log("events_tail", cmd_json("events 30"))
    log("result", {"status": "PASS", "enemy_hp_before": enemy0, "enemy_hp_after": enemy1,
                   "turn_before": turn0, "turn_after": st3["battle"]["turn_count"],
                   "battle_seed": st["battle"]["random_battle_seed"],
                   "hand": hand})
    print("PASS")


if __name__ == "__main__":
    main()
