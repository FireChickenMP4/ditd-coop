# DitdFramework v0.2.0 Developer Guide

[English](FRAMEWORK_GUIDE.md) | [简体中文](FRAMEWORK_GUIDE.zh-CN.md)

`DitdFramework` is a standalone, reusable mod engine for **Die in the Dungeon** (Windows x64 IL2CPP `120.0f2`, MelonLoader v0.7.4). It has **zero reverse dependency** on `DitdCoop.*`: other mod authors can reference `DitdFramework.dll` alone to reuse patch registration, the event bus, safe game APIs, main-thread dispatch, seed override, and save isolation/compliance blocking.

## 1. Capabilities

| Module | Purpose |
| --- | --- |
| `SafePatchRegistry` | Wraps Harmony patch installation with success/failure counters and failure list; a single patch failure never breaks the rest |
| `GameEventHub` | 32 strongly typed events covering battle state, enemy spawn/damage/death, board dice placement, map click/land, node exits and game state changes (part of 45 Harmony hook points) |
| `SafeGameApi` | IL2CPP-safe wrappers for enemy HP/block/modifiers, player HP/energy, hand and board snapshots (`BoardSlotSnapshot`, `HandDiceSnapshot`), map/run progress, language and scene queries |
| `MainThreadDispatcher` | Background threads enqueue callbacks with `Enqueue(Action)`; the main thread drains them via `Pump()` each frame, avoiding Unity off-main-thread crashes |
| `SeedOverrideService` | Locks `SeedSystem` via `SetForcedSeed(seed)` (rejects the 999 fixed first-run seed) |
| `ProfileAndComplianceService` | Save isolation (`SaveData_COOP_slot{n}.bytes`), one-time read-only vanilla save seeding, unlock mode management, optional achievements and mandatory leaderboard/stat blocking |
| `CommandBridgeRegistry` | Registers a global `name -> handler` command table so DevBridge/test bridges can forward commands without compile-time coupling to business mods |
| `GameVersionGuard` | Validates game version `120.0f2` at startup and logs diagnostics |

## 2. Using DitdFramework as a Standalone Dependency

`DitdFramework` also ships an independent solution `DitdFramework.sln` containing only `src/DitdFramework/DitdFramework.csproj`.

1. Take `Mods/DitdFramework.dll` from the Release asset `ditd-framework-v0.2.0.zip` and place it in the game's `Mods/` directory;
2. Reference that DLL in your MelonLoader mod project (`<HintPath>` or `Reference Include="DitdFramework"`) with `Private=false`;
3. In game, `DitdFrameworkMod` initializes first with `MelonPriority(-100)`, creates `PatchRegistry`/`Dispatcher`, and installs framework patches.

The Clean-Room package whitelist only contains `LICENSE`, English/Chinese `FRAMEWORK_GUIDE` files and `Mods/DitdFramework.dll`; it ships no game binaries or assets.

## 3. Minimal Example

```csharp
using System;
using DitdFramework;
using MelonLoader;

[assembly: MelonInfo(typeof(MyMod.MyMod), "My Example Mod", "0.1.0", "Author")]
[assembly: MelonGame("ATICO", "Die in the Dungeon")]
[assembly: MelonPriority(-50)] // initialize after DitdFramework(-100)

namespace MyMod;

public class MyMod : MelonMod
{
    public override void OnLateInitializeMelon()
    {
        // 1) Subscribe to the event bus (callbacks run on the main thread)
        GameEventHub.RunStarted += OnRunStarted;
        GameEventHub.EnemiesSpawned += (_, e) =>
            LoggerInstance.Msg($"enemies spawned: {e.ActiveEnemies?.Count ?? 0}");
        GameEventHub.BattleStateChanged += (_, e) =>
            LoggerInstance.Msg($"battle next state: {e.NextState}");

        // 2) Register your own patch under the shared patch report
        SafePatchRegistry? registry = DitdFrameworkMod.PatchRegistry;
        if (registry != null)
        {
            var target = HarmonyLib.AccessTools.Method(typeof(Il2Cpp.BattleSystem), "ChangeState");
            if (target != null)
                registry.TryPatch("MyMod.ChangeStateProbe", target, postfix: new HarmonyLib.HarmonyMethod(
                    typeof(MyMod).GetMethod(nameof(OnChangeState),
                        System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)));
        }

        // 3) Optional: enable save isolation and read-only vanilla save seeding (no debug unlock watermark by default)
        ProfileAndComplianceService.EnableProfileIsolation("MYMOD", forceAllUnlocked: false, allowAchievements: false);
    }

    public override void OnUpdate()
    {
        // 4) Pump callbacks posted from background threads back to the main thread
        DitdFrameworkMod.Dispatcher.Pump();
    }

    private static void OnRunStarted(object? sender, RunStartEventArgs e)
    {
        // 5) Reuse safe APIs to read turn/map/board snapshots
        var bs = SafeGameApi.FindBattleSystem();
        int turn = SafeGameApi.GetCurrentTurnNumber(bs);
        MapStatusSnapshot map = SafeGameApi.ReadMapStatus();
        var slots = SafeGameApi.ReadBoardSnapshot(bs);
        MelonLogger.Msg($"run started turn={turn} area={map.AreaIndex} slots={slots.Count}");
    }

    private static void OnChangeState(Il2Cpp.BattleSystem __instance)
    {
        // Queue complex or cross-thread scene work through the main-thread dispatcher
        DitdFrameworkMod.Dispatcher.Enqueue(() => { /* safe scene work */ });
    }
}
```

## 4. Save Isolation and Compliance Behavior

- `ProfileAndComplianceService.EnableProfileIsolation(tag, forceAllUnlocked: false, allowAchievements: false)`:
  - redirects `SaveDataManager` save paths to `SaveData_{tag}_slot{n}.bytes`;
  - when the target isolated save does not exist for the active slot, copies the vanilla save read-only (prefer the original path, then same-directory `SaveData_RELEASE.bytes` / `SaveData_RELEASE_slot{n}.bytes`) via `.seed.tmp` + atomic move without ever modifying vanilla saves;
  - defaults `forceAllUnlocked = false` so the built-in top-left `Debug Unlockables Mode` watermark does not appear; call `SetForceAllUnlocked(true)` only when debugging;
  - defaults `allowAchievements = false`; `SetAllowAchievements(true)` only allows achievements, while Steam leaderboards and stats are **always force-blocked** in isolation;
  - if a run started or save paths were touched during isolation, `DisableProfileIsolation()` keeps isolation sticky until the game restarts so co-op memory state cannot write back to vanilla saves;
  - `RunComplianceProbe()` supports automated verification of blocked counters and skips real `AchievementTracker` probe writes when achievements are allowed.
- Pure policies and seeding logic live in `CompliancePolicyCore` and `IsolatedSaveSeedCore`, unit-testable without Unity.

## 5. Build and Test

```bash
# Build the framework engine only (requires local game assembly paths; override with -p:GameDir=...)
dotnet build DitdFramework.sln -c Release --nologo

# Build the full repository and run pure .NET 6 L1 tests
dotnet build DitdMods.sln -c Release --nologo
dotnet run --project tests/DitdCoop.Tests/DitdCoop.Tests.csproj -c Release --no-build
```
