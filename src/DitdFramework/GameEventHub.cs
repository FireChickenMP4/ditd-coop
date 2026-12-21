using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Il2Cpp;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using MelonLoader;

namespace DitdFramework;

public sealed class RunStartEventArgs : EventArgs
{
    public RunStartEventArgs(RunInfo.NewRunData newRunData, bool playTransition)
    {
        NewRunData = newRunData;
        PlayTransition = playTransition;
    }

    public RunInfo.NewRunData NewRunData { get; }
    public bool PlayTransition { get; }
}

public sealed class BattleStateChangeEventArgs : EventArgs
{
    public BattleStateChangeEventArgs(BattleSystem battle, BattleSystem.TurnState nextState)
    {
        Battle = battle;
        NextState = nextState;
    }

    public BattleSystem Battle { get; }
    public BattleSystem.TurnState NextState { get; }
    public bool Cancel { get; set; }
}

public sealed class EnemiesSpawnedEventArgs : EventArgs
{
    public EnemiesSpawnedEventArgs(BattleInfo battleInfo, IReadOnlyList<Enemy> activeEnemies)
    {
        BattleInfo = battleInfo;
        ActiveEnemies = activeEnemies;
    }

    public BattleInfo BattleInfo { get; }
    public IReadOnlyList<Enemy> ActiveEnemies { get; }
}

public sealed class EnemySpawnedEventArgs : EventArgs
{
    public EnemySpawnedEventArgs(BattleInfo battleInfo, Enemy enemy, int enemyIndex, bool isSummon)
    {
        BattleInfo = battleInfo;
        Enemy = enemy;
        EnemyIndex = enemyIndex;
        IsSummon = isSummon;
    }

    public BattleInfo BattleInfo { get; }
    public Enemy Enemy { get; }
    public int EnemyIndex { get; }
    public bool IsSummon { get; }
}

public sealed class EnemyDamageEventArgs : EventArgs
{
    public EnemyDamageEventArgs(Enemy enemy, int enemyIndex, Hit hit)
    {
        Enemy = enemy;
        EnemyIndex = enemyIndex;
        Hit = hit;
    }

    public Enemy Enemy { get; }
    public int EnemyIndex { get; }
    public Hit Hit { get; }
    public bool SuppressLocalDamage { get; set; }
}

public sealed class EnemyDeathEventArgs : EventArgs
{
    public EnemyDeathEventArgs(Enemy enemy, int enemyIndex, DeathInfo deathInfo)
    {
        Enemy = enemy;
        EnemyIndex = enemyIndex;
        DeathInfo = deathInfo;
    }

    public Enemy Enemy { get; }
    public int EnemyIndex { get; }
    public DeathInfo DeathInfo { get; }
    public bool Cancel { get; set; }
}

public sealed class FinishTurnClickEventArgs : EventArgs
{
    public FinishTurnClickEventArgs(FinishTurnUI ui)
    {
        Ui = ui;
    }

    public FinishTurnUI Ui { get; }
    public bool Cancel { get; set; }
}

/// <summary>
/// 面向所有 Mod 的强类型游戏事件总线：只暴露安全参数与取消/修改开关，
/// 任一订阅者抛异常仅记录日志，不拖垮游戏主循环或其他 Mod。
/// </summary>
public static class GameEventHub
{
    public static event EventHandler<RunStartEventArgs>? RunStarted;
    public static event EventHandler<BattleStateChangeEventArgs>? BattleStateChanging;
    public static event EventHandler<BattleStateChangeEventArgs>? BattleStateChanged;
    public static event EventHandler<EnemiesSpawnedEventArgs>? EnemiesSpawned;
    public static event EventHandler<EnemySpawnedEventArgs>? EnemySpawned;
    public static event EventHandler<EnemyDamageEventArgs>? EnemyDamaging;
    public static event EventHandler<EnemyDeathEventArgs>? EnemyDying;
    public static event EventHandler<FinishTurnClickEventArgs>? FinishTurnClicking;

    public static void InstallPatches(SafePatchRegistry registry)
    {
        if (registry == null) throw new ArgumentNullException(nameof(registry));

        TryInstall(registry, "Event.GameManager.StartRun", typeof(GameManager), "StartRun",
            new[] { typeof(RunInfo.NewRunData), typeof(ActiveCustomRun), typeof(bool) }, postfix: nameof(GameManagerStartRunPostfix));

        TryInstall(registry, "Event.BattleSystem.ChangeState", typeof(BattleSystem), "ChangeState",
            new[] { typeof(BattleSystem.TurnState) }, nameof(BattleStateChangePrefix), nameof(BattleStateChangePostfix));

        TryInstall(registry, "Event.BattleInfo.SpawnEnemies", typeof(BattleInfo), "SpawnEnemies",
            new[] { typeof(ActiveMob) }, postfix: nameof(SpawnEnemiesPostfix));

        TryInstall(registry, "Event.BattleInfo.SpawnEnemy(3)", typeof(BattleInfo), "SpawnEnemy",
            new[] { typeof(Enemy.Name), typeof(ActiveMob), typeof(bool) }, postfix: nameof(SpawnEnemyWithMobPostfix));

        TryInstall(registry, "Event.BattleInfo.SpawnEnemy(1)", typeof(BattleInfo), "SpawnEnemy",
            new[] { typeof(Enemy.Name) }, postfix: nameof(SpawnEnemySinglePostfix));

        TryInstall(registry, "Event.Enemy._Damage", typeof(Enemy), "_Damage",
            new[]
            {
                typeof(Hit), typeof(ClipData), typeof(bool), typeof(bool), typeof(bool)
            }, prefix: nameof(EnemyDamagePrefix));

        TryInstall(registry, "Event.Enemy.Death", typeof(Enemy), "Death",
            new[] { typeof(DeathInfo), typeof(Il2CppReferenceArray<Il2CppSystem.Action>) }, prefix: nameof(EnemyDeathPrefix));

        TryInstall(registry, "Event.FinishTurnUI.OnClickFinishTurnButton", typeof(FinishTurnUI), "OnClickFinishTurnButton",
            null, prefix: nameof(FinishTurnClickPrefix));
    }

    private static void TryInstall(SafePatchRegistry registry, string id, Type targetType, string methodName, Type[]? paramTypes,
        string? prefix = null, string? postfix = null)
    {
        try
        {
            MethodInfo? target = paramTypes == null
                ? AccessTools.Method(targetType, methodName)
                : AccessTools.Method(targetType, methodName, paramTypes);
            if (target == null)
            {
                MelonLogger.Warning($"[GameEventHub] patch target not found: {targetType.FullName}.{methodName}");
                return;
            }

            HarmonyMethod? prefixMethod = ResolvePatchMethod(prefix, id);
            HarmonyMethod? postfixMethod = ResolvePatchMethod(postfix, id);
            if ((prefix != null && prefixMethod == null) || (postfix != null && postfixMethod == null)) return;

            registry.TryPatch(id, target, prefixMethod, postfixMethod);
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[GameEventHub] install '{id}' failed: {ex.Message}");
        }
    }

    private static HarmonyMethod? ResolvePatchMethod(string? name, string id)
    {
        if (name == null) return null;
        MethodInfo? method = typeof(GameEventHub).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic);
        if (method == null)
        {
            MelonLogger.Warning($"[GameEventHub] patch method not found for '{id}': {name}");
            return null;
        }
        return new HarmonyMethod(method);
    }

    private static void Raise<T>(EventHandler<T>? handler, object sender, T args, string eventName)
    {
        if (handler == null) return;
        foreach (Delegate raw in handler.GetInvocationList())
        {
            try
            {
                ((EventHandler<T>)raw)(sender, args);
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[GameEventHub] {eventName} subscriber failed: {ex.Message}");
            }
        }
    }

    private static void GameManagerStartRunPostfix(RunInfo.NewRunData newRunData, bool playTransition)
    {
        try
        {
            if (SyncGuard.IsApplyingRemote) return;
            Raise(RunStarted, null!, new RunStartEventArgs(newRunData, playTransition), nameof(RunStarted));
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[GameEventHub] RunStarted raise failed: {ex.Message}");
        }
    }

    private static bool BattleStateChangePrefix(BattleSystem __instance, BattleSystem.TurnState newTurnState)
    {
        try
        {
            if (SyncGuard.IsApplyingRemote) return true;
            var args = new BattleStateChangeEventArgs(__instance, newTurnState);
            Raise(BattleStateChanging, __instance, args, nameof(BattleStateChanging));
            return !args.Cancel;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[GameEventHub] BattleStateChanging raise failed: {ex.Message}");
            return true;
        }
    }

    private static void BattleStateChangePostfix(BattleSystem __instance, BattleSystem.TurnState newTurnState)
    {
        try
        {
            if (SyncGuard.IsApplyingRemote) return;
            Raise(BattleStateChanged, __instance, new BattleStateChangeEventArgs(__instance, newTurnState), nameof(BattleStateChanged));
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[GameEventHub] BattleStateChanged raise failed: {ex.Message}");
        }
    }

    private static void SpawnEnemiesPostfix(BattleInfo __instance)
    {
        try
        {
            if (SyncGuard.IsApplyingRemote || __instance == null) return;
            var enemies = new List<Enemy>();
            Il2CppSystem.Collections.Generic.List<Enemy>? raw = __instance.CurrentActiveEnemies;
            if (raw != null)
            {
                for (int i = 0; i < raw.Count; i++)
                {
                    Enemy? e = raw[i];
                    if (e != null) enemies.Add(e);
                }
            }
            Raise(EnemiesSpawned, __instance, new EnemiesSpawnedEventArgs(__instance, enemies), nameof(EnemiesSpawned));
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[GameEventHub] EnemiesSpawned raise failed: {ex.Message}");
        }
    }

    private static void SpawnEnemyWithMobPostfix(BattleInfo __instance, Enemy.Name enemyName, ActiveMob activeMob, bool isSummon)
    {
        RaiseEnemySpawned(__instance, isSummon);
    }

    private static void SpawnEnemySinglePostfix(BattleInfo __instance, Enemy.Name enemyName)
    {
        RaiseEnemySpawned(__instance, false);
    }

    private static void RaiseEnemySpawned(BattleInfo battleInfo, bool isSummon)
    {
        try
        {
            if (SyncGuard.IsApplyingRemote || battleInfo == null) return;
            Il2CppSystem.Collections.Generic.List<Enemy> raw = battleInfo.CurrentActiveEnemies;
            if (raw == null || raw.Count == 0) return;
            int index = raw.Count - 1;
            Enemy enemy = raw[index];
            if (enemy == null) return;
            Raise(EnemySpawned, battleInfo, new EnemySpawnedEventArgs(battleInfo, enemy, index, isSummon), nameof(EnemySpawned));
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[GameEventHub] EnemySpawned raise failed: {ex.Message}");
        }
    }

    private static bool EnemyDamagePrefix(Enemy __instance, Hit hit)
    {
        try
        {
            if (SyncGuard.IsApplyingRemote || __instance == null || hit == null) return true;
            BattleSystem? bs = SafeGameApi.FindBattleSystem();
            int index = SafeGameApi.GetEnemyIndex(bs, __instance);
            var args = new EnemyDamageEventArgs(__instance, index, hit);
            Raise(EnemyDamaging, __instance, args, nameof(EnemyDamaging));
            if (args.SuppressLocalDamage)
            {
                // 不拦截协程返回值，只把本次伤害清零，让原版协程安全空跑结束
                hit.ModifyFinalDamage(0);
                hit.baseDamage = 0;
                hit.forceKill = false;
            }
            return true;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[GameEventHub] EnemyDamaging raise failed: {ex.Message}");
            return true;
        }
    }

    private static bool EnemyDeathPrefix(Enemy __instance, DeathInfo deathInfo)
    {
        try
        {
            if (SyncGuard.IsApplyingRemote || __instance == null) return true;
            BattleSystem? bs = SafeGameApi.FindBattleSystem();
            int index = SafeGameApi.GetEnemyIndex(bs, __instance);
            var args = new EnemyDeathEventArgs(__instance, index, deathInfo);
            Raise(EnemyDying, __instance, args, nameof(EnemyDying));
            return !args.Cancel;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[GameEventHub] EnemyDying raise failed: {ex.Message}");
            return true;
        }
    }

    private static bool FinishTurnClickPrefix(FinishTurnUI __instance)
    {
        try
        {
            if (SyncGuard.IsApplyingRemote || __instance == null) return true;
            var args = new FinishTurnClickEventArgs(__instance);
            Raise(FinishTurnClicking, __instance, args, nameof(FinishTurnClicking));
            return !args.Cancel;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[GameEventHub] FinishTurnClicking raise failed: {ex.Message}");
            return true;
        }
    }

    private static BattleSystem? FindBattleSystemFor(BattleInfo battleInfo)
    {
        BattleSystem? bs = SafeGameApi.FindBattleSystem();
        if (bs != null) return bs;
        try
        {
            return UnityEngine.Object.FindObjectOfType<BattleSystem>();
        }
        catch
        {
            return null;
        }
    }
}
