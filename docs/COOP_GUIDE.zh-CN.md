# Die in the Dungeon 2-Player Co-op Guide (v0.5.3)

[English](COOP_GUIDE.md) | [简体中文](COOP_GUIDE.zh-CN.md)

[English](COOP_GUIDE.md) | [简体中文](COOP_GUIDE.zh-CN.md)

This is an unofficial, non-commercial MIT-licensed mod for a legitimate copy of **Die in the Dungeon**. v0.5.3 keeps protocol `0.4.0` (framework `DitdFramework` `0.2.0`). Both players must run v0.5.3 (handshake checks `CoopVersion`). It loads at runtime through MelonLoader and ships no game files or assets.

## 1. Installation

1. Install the legitimate **Die in the Dungeon** via Steam (Windows x64, game version `120.0f2`).
2. Install MelonLoader `v0.7.4` (x64) into the game directory; ensure `winhttp.dll` and `MelonLoader/` exist and .NET 6 Desktop Runtime is installed.
3. Extract `ditd-coop-v0.5.3.zip` into the game directory and merge/overwrite:
   - `Mods/DitdFramework.dll`
   - `Mods/DitdCoop.GameAdapter.dll`
   - `UserLibs/DitdCoop.Protocol.dll`
   - `UserLibs/DitdCoop.Core.dll`
   - `UserLibs/DitdCoop.Transport.Lan.dll`
   - `UserLibs/DitdCoop.Transport.Steam.dll`
4. Launch the game. Co-op automatically enables isolated saves and compliance blocking and never writes to vanilla saves.

## 2. Connection Modes

### 2.1 Steam P2P Friend Lobby (Recommended)

- Both players sign in to Steam and launch the game, press `F9` to open the panel, and choose `Steam P2P`.
- Host clicks `[Create Steam Lobby]`; the panel shows a `Lobby ID` with a `[Copy]` button.
- Host clicks `[Invite Friend]` to open the Steam invite overlay, or clicks `[Invite]` on an online friend card.
- The client accepts the Steam invite to join automatically, or enters the `Lobby ID` and clicks `[Join Lobby]`.
- If Steam is unavailable (offline or client not running), the panel shows `Steam offline - switch to LAN mode`; switch to LAN TCP.

### 2.2 LAN / ZeroTier Fallback

- Switch the connection section to `LAN TCP`.
- Host enters a port (default `17900`) and clicks `[Host]`; Client enters the host's LAN/ZeroTier IP and port and clicks `[Join]`.
- Once connected, characters, difficulty and `Ready` state sync to the lobby; Host clicks `[Start Run]`.

## 3. In-Game Interactions (Native-Style Co-op HUD)

- **Collapsible top-left party panel**: collapsed by default into a small pill `[队友 P1:20/20 >]` / `[Party P1:20/20 >]`. Clicking expands compact remote-teammate cards showing badge, HP/shield, energy `E`, hand/board `H/B`, front/back slot and status badges. Expansion state persists in MelonPreferences and can also be toggled from the F9 panel.
- **Battlefield animated avatars and cloned native hearts**: teammates use pure-visual full-body Animator avatars aligned with the local player, with cloned native `EntityCanvas` visuals (pixel heart, liquid fill number, native blue shield). A warm dark-gold nameplate at their feet provides `[Swap]`/`[换]` and `[Board]`/`[棋盘]` buttons; attack order and positions can be swapped in sync on both ends.
- **Read-only teammate board viewer**: in battle, click `[Board]`/`[棋盘]` or press `Tab` to open an in-place read-only overlay reusing the local native board texture, slots and cloned dice to show the teammate's board and hand. `Esc`/`Tab`/`[Back]` closes it; it never mutates the real local board.
- **Click + drag-release gifting**: during `SelectDice`, selecting a hand die highlights teammate avatars with a pulsing cyan-gold frame. You can either click the die then click a teammate avatar/card/empty viewer slot, or **hold the hand die and drag it onto a teammate hotzone or viewer empty slot and release the left mouse button**. Both paths share a dedup gate so one click or release never sends two dice. Received dice can be freely dragged between board slots without energy cost; moving one off-board intercepts and refunds the sender's hand/energy; if played on the board, it is purged from all receiver piles next turn and returned to the sender's discard pile.
- **Cross-player potion support**: during `SelectDice`, potions that can help a teammate show quick buttons under the teammate nameplate; holding `Shift` and clicking a potion in the native potion bar also supports the teammate.
- **Post-battle health sharing**: after winning a battle, `[+1]` `[+3]` `[Even]`/`[均分]` buttons appear under teammate nameplates. Health is shared 1:1 without loss and the donor always keeps at least 1 HP.
- **Top status notices and toasts**: the safe area below the `D1` badge and above `FINISH` shows Ready/node-barrier/reconnect/swap/gift/donation toasts.
- **Game language auto-follow (Chinese/English) and HUD font**: HUD defaults to `Auto` following the game language and can switch between Chinese/English persistently. Fonts support HD (Latin `LiberationSans SDF` + Chinese fallback `NotoSansSC-Bold LW`, runtime self-check `missing_cjk_count == 0`) and pixel font.

## 4. Save Inheritance, Watermark-Free Experience and Compliance Switches

- **First co-op entry read-only vanilla save inheritance**: when the isolated save `SaveData_COOP_slot{n}.bytes` does not exist on first co-op launch, the mod performs a one-time read-only copy of the vanilla save in the same directory (`SaveData_RELEASE.bytes` / `SaveData_RELEASE_slot{n}.bytes`) into the isolated initial slot via `.seed.tmp` + atomic move. Vanilla saves remain read-only with unchanged SHA-256 throughout; later co-op progress writes to the isolated save.
- **No debug watermark by default**: `Unlock All (Debug)` defaults to Off and no longer enables `Unlockables.ForceMode = ForceAllUnlockedAndSeen`, so the top-left `Debug Unlockables Mode: ForceAllUnlockedAndSeen` watermark is completely gone. The F9 settings section can toggle `Unlock All (Debug): Off / On` persistently.
  - Automated test environments can override it with `DITD_COOP_FORCE_UNLOCK=1`.
- **Split co-op achievements and leaderboards**:
  - `Co-op Achievements: Blocked (Default)`: in isolation, AchievementTracker, SteamLeaderboard and SteamStats writes are all blocked by default;
  - The F9 panel can toggle to `Co-op Achievements: Allowed` (Chinese `联机成就: 允许`) persistently; leaderboards and stats remain force-blocked with a notice;
  - DevBridge commands `coop_set_allow_achievements <on|off>` and `compliance_status` / `coop_compliance_status` expose current state and blocked counters.
- **Sticky isolation**: once a run has started during isolation, turning co-op off keeps isolation active until the game process exits, preventing co-op memory state from being written back to vanilla saves.

## 5. Battle Disconnect Rejoin

- Host keeps the authoritative enemy ledger, session token, lobby slots, attack order and node barrier state while a client is down.
- After an abnormal client exit, relaunch the game and join the same lobby from the F9 panel (or accept the same Steam invite); Host detects an in-run rejoin and sends `RunRejoinSnapshot`.
- The client restores deck, relics, potions and map progress from `SaveData_COOP_slot{n}.bytes`; if the save is missing or seed-mismatched, it starts over with the same seed and catches up with the current battle.
- On entering battle, the client aligns enemy HP/block/modifiers, death state, downed/Ready flags, attack order and health, and refreshes the native `TURN` text.

## 6. Vanilla / Co-op One-Click Switcher

```bash
# Linux / Proton / Steam Deck
bash scripts/ditd-switch-mode.sh status
bash scripts/ditd-switch-mode.sh vanilla
bash scripts/ditd-switch-mode.sh coop
bash scripts/ditd-switch-mode.sh --game-dir "/path/to/Die in the Dungeon" status
```

```powershell
# Windows PowerShell
pwsh -File scripts/ditd-switch-mode.ps1 status
pwsh -File scripts/ditd-switch-mode.ps1 vanilla
pwsh -File scripts/ditd-switch-mode.ps1 coop
pwsh -File scripts/ditd-switch-mode.ps1 -GameDir "C:\...\Die in the Dungeon" status
```

The scripts losslessly move `winhttp.dll` into/out of the `.ditd-coop-disabled/` directory (disabling `winhttp.dll` first gives zero MelonLoader loading overhead in Vanilla mode). If `winhttp.dll` is absent, they switch `Mods/Ditd*.dll` instead. Repeated switching is idempotent and never touches any `SaveData*.bytes` save file.

## 7. Diagnostics and Recovery

- The `F9` panel keeps:
  - `[Dump Snapshot]` / `[导出日志快照]`: writes session/teammates/board/piles/gifts and recent events to `UserData/DitdCoop_Diagnostics.jsonl` (keeps the last 3 rotated files, 5 MB cap each); also available via DevBridge `coop_dump_diag`;
  - `[Force Resync]`: asks Host to resend the authoritative enemy snapshot and current turn barrier;
  - `[Force Unlock]`: releases local barriers and replays native finishing when stuck on node/turn barriers;
  - `[Back to Lobby]`: finishes current resolution and returns to the title lobby;
  - Settings section: `Co-op Achievements`, `Unlock All (Debug)`, `HUD Font`, `HUD Lang`, `UI Scale` (100/125/150/175%，默认 150%；可用 `DITD_COOP_UI_SCALE` 覆盖), `Party Panel`.
  - Debug-only controls (`Force Resync`, `Force Unlock`, `Dump Snapshot`, `Unlock All (Debug)` and the live status block) are hidden by default in release builds; set `DITD_COOP_DEBUG_UI=1` to show them. The installers also set `UserData/Loader.cfg` to `hide_console = true` and `debug_mode = false` so the MelonLoader console window stays hidden; logs still go to `MelonLoader/Latest.log`.
- `coop_ui_status` exposes live diagnostics including `teammate_board_*` (`face_ratio >= 0.35`, `visual_mode=native_visual_dice`), `missing_cjk_count`, `gift_hotzones`, `teammate_board_slot_hits`, etc.
- If state becomes severely desynced, both players should return to title and host a new session; save isolation stays sticky until the game process exits.
