# DITD Co-op v0.5.1 + DitdFramework v0.2.0

[English](README.md) | [简体中文](README.zh-CN.md)

An unofficial, MIT-licensed project for **Die in the Dungeon** (Windows x64 IL2CPP `120.0f2`). This single repository delivers two things:

1. **A ready-to-play 2-player online co-op mod (DITD Co-op v0.5.1)**
   - Steam P2P friend lobby invites with LAN TCP fallback (also works over ZeroTier/Tailscale)
   - Split native boards and hands, host-authoritative enemy ledger, adjustable attack order, downed spectating, post-battle revive and 1:1 voluntary health sharing
   - Native Canvas/TMP co-op HUD, animated full-body teammate avatars with cloned native hearts/shields, read-only teammate board viewer
   - Gift dice during `SelectDice` via **click-select + click target** and **press-and-drag release**, plus cross-player potion support, in-board gift repositioning, out-of-board auto-refund, and played-gift return to the sender's discard pile
   - Mid-battle and mid-run disconnect rejoin, node/turn barriers, full run loop and `BackToLobby` scene reset
   - First co-op entry performs a **read-only copy of the vanilla save** to inherit progress; `ForceAllUnlocked` debug mode is **off by default**, removing the top-left debug watermark; co-op achievements are blocked by default and can be enabled in F9, while Steam leaderboards/stats always remain blocked
2. **A reusable modding engine with zero reverse dependency (DitdFramework v0.2.0)**
   - `SafePatchRegistry`, `GameEventHub` event bus, `SafeGameApi` (IL2CPP-safe wrappers), `MainThreadDispatcher`, `SeedOverrideService`, `ProfileAndComplianceService` (save isolation and compliance blocking), `CommandBridgeRegistry`
   - Does not depend on `DitdCoop.Protocol`/`DitdCoop.Core`; available as a standalone engine package `ditd-framework-v0.2.0.zip`
   - Developer guide: [`docs/FRAMEWORK_GUIDE.md`](docs/FRAMEWORK_GUIDE.md) ([中文](docs/FRAMEWORK_GUIDE.zh-CN.md))

## Architecture

```
                 ┌──────────────────────────────────────────────┐
                 │  DitdCoop.GameAdapter (MelonLoader/Harmony)  │
                 │  native HUD / teammate avatars / viewer /   │
                 │  click + drag-release gifting                │
                 └───────────┬──────────────────┬───────────────┘
                             │                  │
        ┌────────────────────▼─────┐   ┌────────▼─────────────────────┐
        │ DitdFramework v0.2.0     │   │ DitdCoop.Core / Protocol     │
        │ zero reverse dependency  │   │ / Transport.Lan / Steam      │
        │ patches/events/API/      │   │ pure .NET state machine      │
        │ isolation & compliance   │   │ and protocol (0.4.0)         │
        └──────────────────────────┘   └────────┬─────────────────────┘
                                                │ zero Unity/IL2CPP refs
                                       ┌────────▼──────────┐
                                       │ DitdCoop.Transport│
                                       │ .Lan / .Steam     │
                                       └───────────────────┘
```

- `src/DitdFramework/` - reusable base mod engine (references no `DitdCoop.*` project)
- `src/DitdCoop.Protocol/` - pure .NET 6 protocol layer (DTOs, frame codec, version constants; protocol stays `0.4.0`)
- `src/DitdCoop.Core/` - pure .NET 6 rules layer (`CoopSession` state machine, `EnemyLedger`, barriers, gift/potion rules, UI dedup gates)
- `src/DitdCoop.Transport.Lan/` - LAN TCP transport (length-prefixed frames, heartbeat/auto-reconnect)
- `src/DitdCoop.Transport.Steam/` - Steamworks.NET (IL2CPP) P2P transport and friend lobby invites
- `src/DitdCoop.GameAdapter/` - Harmony adapters, native Canvas/TMP co-op HUD, teammate visuals, board viewer, rejoin coordinator
- `src/Probe/` - early automation bridge (DevBridge) probe mod
- `tests/DitdCoop.Tests/` - zero-NuGet custom test runner (L1 tests + in-memory dual-instance simulation)
- `scripts/` - Proton dual-instance launch/stop, E2E verification, release packaging and mode switching

## Quick Install

Prerequisites: a legitimate copy of **Die in the Dungeon** `120.0f2` (Windows x64), [MelonLoader v0.7.4](https://melonwiki.xyz/) (x64; the game directory must contain `winhttp.dll` and `MelonLoader/`, plus .NET 6 Desktop Runtime).

### One-Click Installers (Recommended)

- **Windows**: double-click [`scripts/install-ditd-coop.bat`](scripts/install-ditd-coop.bat) — auto-detects the Steam game folder, checks/installs .NET 6 Desktop Runtime, installs MelonLoader v0.7.4 and the latest co-op release (uses offline files in the same folder first if present).
- **Linux / Steam Deck**: run `bash scripts/install-ditd-coop.sh` — auto-detects Steam libraries and Proton prefix, installs MelonLoader, co-op mod, and .NET 6 into Proton compatdata (uses offline files in the same folder first if present); then add `WINEDLLOVERRIDES="winhttp=n,b" %command%` to Steam launch options.

### Manual Install

1. Download `ditd-coop-v0.5.1.zip` from the Release and extract/merge it into the game directory:
   - `Mods/DitdFramework.dll`, `Mods/DitdCoop.GameAdapter.dll`
   - `UserLibs/DitdCoop.Protocol.dll`, `DitdCoop.Core.dll`, `DitdCoop.Transport.Lan.dll`, `DitdCoop.Transport.Steam.dll`
   - `scripts/ditd-switch-mode.sh` / `ditd-switch-mode.ps1` (lossless vanilla/co-op switcher for Linux/Steam Deck and Windows)
   - `COOP_GUIDE.md` / `docs/COOP_GUIDE.md` (English) and `docs/COOP_GUIDE.zh-CN.md` (Chinese), `LICENSE`
2. Launch the game and press `F9` to open the co-op panel. Connection flow, drag-release gifting, save isolation and troubleshooting are documented in [`docs/COOP_GUIDE.md`](docs/COOP_GUIDE.md) ([中文](docs/COOP_GUIDE.zh-CN.md)).
3. Mod authors who only want the engine can download `ditd-framework-v0.2.0.zip`; see [`docs/FRAMEWORK_GUIDE.md`](docs/FRAMEWORK_GUIDE.md) ([中文](docs/FRAMEWORK_GUIDE.zh-CN.md)).

More docs: [`docs/COOP_GUIDE.md`](docs/COOP_GUIDE.md) | [`docs/FRAMEWORK_GUIDE.md`](docs/FRAMEWORK_GUIDE.md) | [`docs/TECHNICAL_PLAN.md`](docs/TECHNICAL_PLAN.md) (Chinese design notes) | [`docs/LAN_MVP_GUIDE.md`](docs/LAN_MVP_GUIDE.md) (historical v0.3.0 guide) | [`docs/COOP_UX_RESEARCH.md`](docs/COOP_UX_RESEARCH.md)

## Build and Test

```bash
export DOTNET_ROOT="$PWD/.local/tools/dotnet"   # if using the local toolchain
export PATH="$DOTNET_ROOT:$PATH"

dotnet build DitdMods.sln -c Release --nologo
dotnet build DitdFramework.sln -c Release --nologo
dotnet run --project tests/DitdCoop.Tests/DitdCoop.Tests.csproj -c Release --no-build
bash scripts/check-clean-room.sh
```

Local game copy, Proton prefixes, tools, decompilation references and logs all live under `.local/` (git-ignored, never committed).

## Release Packaging and Clean-Room

After a Release build, run `bash scripts/package-release.sh`. It generates two Clean-Room archives in `.local/dist/` and strictly validates the file whitelist:

- `ditd-coop-v0.5.1.zip` (12 files: engine DLL + co-op components + switch scripts + English/Chinese guides + LICENSE)
- `ditd-framework-v0.2.0.zip` (4 files: `LICENSE`, English/Chinese framework guides, `Mods/DitdFramework.dll`)

`bash scripts/check-clean-room.sh` is shared by local runs and GitHub Actions. It scans tracked files and untracked non-ignored files: no tracked `.dll/.exe/.bytes/.pdb/.local`; core layers have zero Unity/IL2CPP/MelonLoader/Steamworks references; `DitdFramework` has zero `DitdCoop` reverse references; no personal paths, private keys or internal IP addresses.

## Compliance Notice

- This repository contains no game binaries, assets, save samples or decompiled source; it is developed Clean-Room and loaded at runtime against a legally owned game copy.
- Co-op uses an isolated save `SaveData_COOP_slot{n}.bytes` and performs a one-time read-only copy of vanilla progress on first entry. Vanilla saves are never modified, and the debug unlock watermark is off by default. Co-op achievements are blocked by default and can be enabled in F9; Steam leaderboards and stats are always blocked.
- MIT License. Not affiliated with ATICO or its publishers. Please support the official game.
