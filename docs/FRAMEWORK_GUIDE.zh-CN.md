# DitdFramework v0.2.0 开发者指南

[English](FRAMEWORK_GUIDE.md) | [简体中文](FRAMEWORK_GUIDE.zh-CN.md)

`DitdFramework` 是《Die in the Dungeon》(Windows x64 IL2CPP `120.0f2`, MelonLoader v0.7.4) 的独立、可复用 Mod 引擎。
它**零反向依赖** `DitdCoop.*`，其他 Mod 作者只需引用 `DitdFramework.dll`，即可复用补丁注册、事件总线、安全游戏 API、主线程调度、种子锁定与存档隔离/合规拦截能力。

## 1. 能力总览

| 模块 | 作用 |
| --- | --- |
| `SafePatchRegistry` | 封装 Harmony 补丁安装、成功/失败计数与失败列表，单个补丁失败不会拖垮其余补丁 |
| `GameEventHub` | 32 个强类型事件覆盖战斗状态、敌人生成/伤害/死亡、棋盘放骰、地图点击/落点、节点离场与游戏状态切换（配套 45 个 Harmony 挂载点） |
| `SafeGameApi` | IL2CPP 安全封装：敌人血量/格挡/Modifier、玩家血量/能量、手牌/棋盘快照（`BoardSlotSnapshot`、`HandDiceSnapshot`）、地图进度、语言与场景查询 |
| `MainThreadDispatcher` | 后台线程通过 `Enqueue(Action)` 投递回调，主线程每帧 `Pump()` 消费，避免 Unity 非主线程崩溃 |
| `SeedOverrideService` | 通过 `SetForcedSeed(seed)` 锁定 `SeedSystem`（拒绝 999 固定首局种子） |
| `ProfileAndComplianceService` | 存档隔离（`SaveData_COOP_slot{n}.bytes`）、首次只读继承原版存档、解锁模式托管、成就可选与排行榜/统计强制拦截 |
| `CommandBridgeRegistry` | 注册 `名称 -> 命令处理` 的全局命令表，方便 DevBridge/测试桥透传，无需测试基础设施引用业务 Mod |
| `GameVersionGuard` | 启动时校验游戏版本 `120.0f2` 并输出诊断信息 |

## 2. 作为独立 Mod 依赖

`DitdFramework` 同时提供独立解决方案 `DitdFramework.sln`，只包含 `src/DitdFramework/DitdFramework.csproj`。

1. 从 Release 资产 `ditd-framework-v0.2.0.zip` 取 `Mods/DitdFramework.dll` 放入游戏目录 `Mods/`；
2. 在自建 MelonLoader Mod 项目中引用该 DLL（`<HintPath>` 或 `Reference Include="DitdFramework"`），并将依赖设为 `Private=false`；
3. 游戏内 `DitdFrameworkMod` 会以 `MelonPriority(-100)` 先行初始化 `PatchRegistry` 与 `Dispatcher`，并安装框架补丁。

发布包的 Clean-Room 白名单仅包含 `LICENSE`、`FRAMEWORK_GUIDE.md` 与 `Mods/DitdFramework.dll`，不包含任何游戏本体文件或资源。

## 3. 最小示例

```csharp
using System;
using DitdFramework;
using MelonLoader;

[assembly: MelonInfo(typeof(MyMod.MyMod), "My Example Mod", "0.1.0", "Author")]
[assembly: MelonGame("ATICO", "Die in the Dungeon")]
[assembly: MelonPriority(-50)] // 晚于 DitdFramework(-100) 初始化

namespace MyMod;

public class MyMod : MelonMod
{
    public override void OnLateInitializeMelon()
    {
        // 1) 订阅事件总线（回调整体运行在主线程）
        GameEventHub.RunStarted += OnRunStarted;
        GameEventHub.EnemiesSpawned += (_, e) =>
            LoggerInstance.Msg($"enemies spawned: {e.ActiveEnemies?.Count ?? 0}");
        GameEventHub.BattleStateChanged += (_, e) =>
            LoggerInstance.Msg($"battle next state: {e.NextState}");

        // 2) 挂载自己的补丁并计入统一报告
        SafePatchRegistry? registry = DitdFrameworkMod.PatchRegistry;
        if (registry != null)
        {
            var target = HarmonyLib.AccessTools.Method(typeof(Il2Cpp.BattleSystem), "ChangeState");
            if (target != null)
                registry.TryPatch("MyMod.ChangeStateProbe", target, postfix: new HarmonyLib.HarmonyMethod(
                    typeof(MyMod).GetMethod(nameof(OnChangeState),
                        System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)));
        }

        // 3) 可选：开启存档隔离与只读继承原版存档（默认不打开全解锁 Debug 水印）
        ProfileAndComplianceService.EnableProfileIsolation("MYMOD", forceAllUnlocked: false, allowAchievements: false);
    }

    public override void OnUpdate()
    {
        // 4) 泵送后台线程投递到主线程的回调
        DitdFrameworkMod.Dispatcher.Pump();
    }

    private static void OnRunStarted(object? sender, RunStartEventArgs e)
    {
        // 5) 复用安全 API 读取回合/地图/棋盘快照
        var bs = SafeGameApi.FindBattleSystem();
        int turn = SafeGameApi.GetCurrentTurnNumber(bs);
        MapStatusSnapshot map = SafeGameApi.ReadMapStatus();
        var slots = SafeGameApi.ReadBoardSnapshot(bs);
        MelonLogger.Msg($"run started turn={turn} area={map.AreaIndex} slots={slots.Count}");
    }

    private static void OnChangeState(Il2Cpp.BattleSystem __instance)
    {
        // 跨线程或复杂场景操作请通过主线程调度器入队
        DitdFrameworkMod.Dispatcher.Enqueue(() => { /* safe scene work */ });
    }
}
```

## 4. 存档隔离与合规行为

- `ProfileAndComplianceService.EnableProfileIsolation(tag, forceAllUnlocked: false, allowAchievements: false)`：
  - 将 `SaveDataManager` 的存档路径重定向为 `SaveData_{tag}_slot{n}.bytes`；
  - 首次目标隔离档不存在时，只读拷贝原版存档（优先原路径，其次同目录 `SaveData_RELEASE.bytes` / `SaveData_RELEASE_slot{n}.bytes`），先写 `.seed.tmp` 再原子移动，绝不修改原版存档；
  - 默认 `forceAllUnlocked = false`，不显示游戏内置 `Debug Unlockables Mode` 左上角水印；需要调试时调用 `SetForceAllUnlocked(true)`；
  - 默认 `allowAchievements = false`；`SetAllowAchievements(true)` 仅放行成就，Steam 排行榜与统计在隔离态**始终强制拦截**；
  - 若隔离期间已开局或读写过存档，调用 `DisableProfileIsolation()` 会保持隔离直到游戏重启，防止联机内存态写回原版存档；
  - `RunComplianceProbe()` 可供自动化验证拦截计数；允许成就时跳过真实 `AchievementTracker` 探针写入。
- 纯逻辑策略与种子拷贝位于 `CompliancePolicyCore`、`IsolatedSaveSeedCore`，可脱离 Unity 单测。

## 5. 构建与测试

```bash
# 仅构建框架引擎（需要本地游戏程序集路径，可用 -p:GameDir=... 覆盖）
dotnet build DitdFramework.sln -c Release --nologo

# 构建完整仓库与运行纯 .NET 6 L1 测试
dotnet build DitdMods.sln -c Release --nologo
dotnet run --project tests/DitdCoop.Tests/DitdCoop.Tests.csproj -c Release --no-build
```
