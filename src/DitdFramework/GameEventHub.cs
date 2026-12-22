using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Il2Cpp;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using MelonLoader;
using UnityEngine;
using UnityEngine.EventSystems;

namespace DitdFramework;

public sealed class RunStartEventArgs : EventArgs
{
    public RunStartEventArgs(RunInfo.NewRunData newRunData, bool playTransition)
    {
        NewRunData = newRunData;
        PlayTransition = playTransition;
        IsApplyingRemote = SyncGuard.IsApplyingRemote;
    }

    public RunInfo.NewRunData NewRunData { get; }
    public bool PlayTransition { get; }
    public bool IsApplyingRemote { get; }
}

public sealed class BattleStateChangeEventArgs : EventArgs
{
    public BattleStateChangeEventArgs(BattleSystem battle, BattleSystem.TurnState nextState)
    {
        Battle = battle;
        NextState = nextState;
        IsApplyingRemote = SyncGuard.IsApplyingRemote;
    }

    public BattleSystem Battle { get; }
    public BattleSystem.TurnState NextState { get; }
    public bool Cancel { get; set; }
    public bool IsApplyingRemote { get; }
}

public sealed class EnemiesSpawnedEventArgs : EventArgs
{
    public EnemiesSpawnedEventArgs(BattleInfo battleInfo, IReadOnlyList<Enemy> activeEnemies)
    {
        BattleInfo = battleInfo;
        ActiveEnemies = activeEnemies;
        IsApplyingRemote = SyncGuard.IsApplyingRemote;
    }

    public BattleInfo BattleInfo { get; }
    public IReadOnlyList<Enemy> ActiveEnemies { get; }
    public bool IsApplyingRemote { get; }
}

public sealed class EnemySpawnedEventArgs : EventArgs
{
    public EnemySpawnedEventArgs(BattleInfo battleInfo, Enemy enemy, int enemyIndex, bool isSummon)
    {
        BattleInfo = battleInfo;
        Enemy = enemy;
        EnemyIndex = enemyIndex;
        IsSummon = isSummon;
        IsApplyingRemote = SyncGuard.IsApplyingRemote;
    }

    public BattleInfo BattleInfo { get; }
    public Enemy Enemy { get; }
    public int EnemyIndex { get; }
    public bool IsSummon { get; }
    public bool IsApplyingRemote { get; }
}

public sealed class EnemyDamageEventArgs : EventArgs
{
    public EnemyDamageEventArgs(Enemy enemy, int enemyIndex, Hit hit)
    {
        Enemy = enemy;
        EnemyIndex = enemyIndex;
        Hit = hit;
        IsApplyingRemote = SyncGuard.IsApplyingRemote;
    }

    public Enemy Enemy { get; }
    public int EnemyIndex { get; }
    public Hit Hit { get; }
    public bool SuppressLocalDamage { get; set; }
    public bool IsApplyingRemote { get; }
}

public sealed class EnemyDeathEventArgs : EventArgs
{
    public EnemyDeathEventArgs(Enemy enemy, int enemyIndex, DeathInfo deathInfo)
    {
        Enemy = enemy;
        EnemyIndex = enemyIndex;
        DeathInfo = deathInfo;
        IsApplyingRemote = SyncGuard.IsApplyingRemote;
    }

    public Enemy Enemy { get; }
    public int EnemyIndex { get; }
    public DeathInfo DeathInfo { get; }
    public bool Cancel { get; set; }
    public bool IsApplyingRemote { get; }
}

public sealed class FinishTurnClickEventArgs : EventArgs
{
    public FinishTurnClickEventArgs(FinishTurnUI ui)
    {
        Ui = ui;
        IsApplyingRemote = SyncGuard.IsApplyingRemote;
    }

    public FinishTurnUI Ui { get; }
    public bool Cancel { get; set; }
    public bool IsApplyingRemote { get; }
}

public sealed class EnemyBlockChangedEventArgs : EventArgs
{
    public EnemyBlockChangedEventArgs(Enemy enemy, int enemyIndex, int newBlock, bool isApplyingRemote)
    {
        Enemy = enemy;
        EnemyIndex = enemyIndex;
        NewBlock = newBlock;
        IsApplyingRemote = isApplyingRemote;
    }

    public Enemy Enemy { get; }
    public int EnemyIndex { get; }
    public int NewBlock { get; }
    public bool IsApplyingRemote { get; }
}

public sealed class EnemyModifierAddedEventArgs : EventArgs
{
    public EnemyModifierAddedEventArgs(Enemy enemy, int enemyIndex, int modifierType, int value, int turnsLeft, bool isApplyingRemote)
    {
        Enemy = enemy;
        EnemyIndex = enemyIndex;
        ModifierType = modifierType;
        Value = value;
        TurnsLeft = turnsLeft;
        IsApplyingRemote = isApplyingRemote;
    }

    public Enemy Enemy { get; }
    public int EnemyIndex { get; }
    public int ModifierType { get; }
    public int Value { get; }
    public int TurnsLeft { get; }
    public bool IsApplyingRemote { get; }
}

public sealed class EnemyModifierRemovedEventArgs : EventArgs
{
    public EnemyModifierRemovedEventArgs(Enemy enemy, int enemyIndex, int modifierType, bool isApplyingRemote)
    {
        Enemy = enemy;
        EnemyIndex = enemyIndex;
        ModifierType = modifierType;
        IsApplyingRemote = isApplyingRemote;
    }

    public Enemy Enemy { get; }
    public int EnemyIndex { get; }
    public int ModifierType { get; }
    public bool IsApplyingRemote { get; }
}

public sealed class PlayerDeathCompletingEventArgs : EventArgs
{
    public PlayerDeathCompletingEventArgs(Player player, DeathInfo deathInfo, bool originalCanComplete)
    {
        Player = player;
        DeathInfo = deathInfo;
        OriginalCanComplete = originalCanComplete;
        IsApplyingRemote = SyncGuard.IsApplyingRemote;
    }

    public Player Player { get; }
    public DeathInfo DeathInfo { get; }
    public bool OriginalCanComplete { get; }
    public bool CancelDeath { get; set; }
    public bool IsApplyingRemote { get; }
}

public sealed class PlayerDamagingEventArgs : EventArgs
{
    public PlayerDamagingEventArgs(Player player, Hit hit)
    {
        Player = player;
        Hit = hit;
        IsApplyingRemote = SyncGuard.IsApplyingRemote;
    }

    public Player Player { get; }
    public Hit Hit { get; }
    public bool SuppressLocalDamage { get; set; }
    public bool IsApplyingRemote { get; }
}

public sealed class BattleLoseEnteringEventArgs : EventArgs
{
    public BattleLoseEnteringEventArgs(BattleSystem battle)
    {
        Battle = battle;
        IsApplyingRemote = SyncGuard.IsApplyingRemote;
    }

    public BattleSystem Battle { get; }
    public bool Cancel { get; set; }
    public bool IsApplyingRemote { get; }
}

public sealed class BoardSlotClickEventArgs : EventArgs
{
    public BoardSlotClickEventArgs(BoardSlot slot, PointerEventData? pointerEventData)
    {
        Slot = slot;
        PointerEventData = pointerEventData;
        IsApplyingRemote = SyncGuard.IsApplyingRemote;
    }

    public BoardSlot Slot { get; }
    public PointerEventData? PointerEventData { get; }
    public bool Cancel { get; set; }
    public bool IsApplyingRemote { get; }
}

public sealed class BoardDiceSelectEventArgs : EventArgs
{
    public BoardDiceSelectEventArgs(GameObjectDice dice, BoardSlot? slot, bool selectDice)
    {
        Dice = dice;
        Slot = slot;
        SelectDice = selectDice;
        IsApplyingRemote = SyncGuard.IsApplyingRemote;
    }

    public GameObjectDice Dice { get; }
    public BoardSlot? Slot { get; }
    public bool SelectDice { get; }
    public bool Cancel { get; set; }
    public bool IsApplyingRemote { get; }
}

public sealed class BoardSlotCanPlaceEventArgs : EventArgs
{
    public BoardSlotCanPlaceEventArgs(BoardSlot slot, bool originalResult)
    {
        Slot = slot;
        OriginalResult = originalResult;
        Result = originalResult;
        IsApplyingRemote = SyncGuard.IsApplyingRemote;
    }

    public BoardSlot Slot { get; }
    public bool OriginalResult { get; }
    public bool Result { get; set; }
    public bool IsApplyingRemote { get; }
}

public sealed class BoardDicePlacingEventArgs : EventArgs
{
    public BoardDicePlacingEventArgs(BoardSlot slot, GameObjectDice dice, Entity entityPlacingDice, BattleBoard.PlaceDiceContext placeContext)
    {
        Slot = slot;
        Dice = dice;
        EntityPlacingDice = entityPlacingDice;
        PlaceContext = placeContext;
        IsApplyingRemote = SyncGuard.IsApplyingRemote;
    }

    public BoardSlot Slot { get; }
    public GameObjectDice Dice { get; }
    public Entity EntityPlacingDice { get; }
    public BattleBoard.PlaceDiceContext PlaceContext { get; }
    public bool Cancel { get; set; }
    public bool IsApplyingRemote { get; }
}

public sealed class MapTileClickEventArgs : EventArgs
{
    public MapTileClickEventArgs(VisualMapTile tile, int x, int y, string tileType)
    {
        Tile = tile;
        X = x;
        Y = y;
        TileType = tileType;
        IsApplyingRemote = SyncGuard.IsApplyingRemote;
    }

    public VisualMapTile Tile { get; }
    public int X { get; }
    public int Y { get; }
    public string TileType { get; }
    public bool Cancel { get; set; }
    public bool IsApplyingRemote { get; }
}

public sealed class MapTileLandedEventArgs : EventArgs
{
    public MapTileLandedEventArgs(ActiveMapTile tile, int x, int y, string tileType, bool isBoss, bool isElite)
    {
        Tile = tile;
        X = x;
        Y = y;
        TileType = tileType;
        IsBoss = isBoss;
        IsElite = isElite;
        IsApplyingRemote = SyncGuard.IsApplyingRemote;
    }

    public ActiveMapTile Tile { get; }
    public int X { get; }
    public int Y { get; }
    public string TileType { get; }
    public bool IsBoss { get; }
    public bool IsElite { get; }
    public bool IsApplyingRemote { get; }
}

public sealed class NodeFinishingEventArgs : EventArgs
{
    public NodeFinishingEventArgs(string nodeType, string tileType, int coordX, int coordY)
    {
        NodeType = nodeType;
        TileType = tileType;
        CoordX = coordX;
        CoordY = coordY;
        IsApplyingRemote = SyncGuard.IsApplyingRemote;
    }

    public string NodeType { get; }
    public string TileType { get; }
    public int CoordX { get; }
    public int CoordY { get; }
    public bool Cancel { get; set; }
    public bool IsApplyingRemote { get; }
}

public sealed class MapAreaFinishingEventArgs : EventArgs
{
    public MapAreaFinishingEventArgs()
    {
        IsApplyingRemote = SyncGuard.IsApplyingRemote;
    }

    public bool Cancel { get; set; }
    public bool IsApplyingRemote { get; }
}

public sealed class PotionClickEventArgs : EventArgs
{
    public PotionClickEventArgs(VisualRunestone runestone, ActivePotion? activePotion)
    {
        Runestone = runestone;
        ActivePotion = activePotion;
        IsApplyingRemote = SyncGuard.IsApplyingRemote;
    }

    public VisualRunestone Runestone { get; }
    public ActivePotion? ActivePotion { get; }
    public bool Cancel { get; set; }
    public bool IsApplyingRemote { get; }
}

public sealed class BoardDiceReturningToHandEventArgs : EventArgs
{
    public BoardDiceReturningToHandEventArgs(GameObjectDice dice, bool findClosestIndex)
    {
        Dice = dice;
        FindClosestIndex = findClosestIndex;
        IsApplyingRemote = SyncGuard.IsApplyingRemote;
    }

    public GameObjectDice Dice { get; }
    public bool FindClosestIndex { get; }
    public bool Cancel { get; set; }
    public bool IsApplyingRemote { get; }
}

public sealed class ActiveDiceReturningToHandEventArgs : EventArgs
{
    public ActiveDiceReturningToHandEventArgs(ActiveDice activeDice)
    {
        ActiveDice = activeDice;
        IsApplyingRemote = SyncGuard.IsApplyingRemote;
    }

    public ActiveDice ActiveDice { get; }
    public bool Cancel { get; set; }
    public bool IsApplyingRemote { get; }
}

public sealed class DiceEnergyReturningEventArgs : EventArgs
{
    public DiceEnergyReturningEventArgs(GameObjectDice dice)
    {
        Dice = dice;
        IsApplyingRemote = SyncGuard.IsApplyingRemote;
    }

    public GameObjectDice Dice { get; }
    public bool Cancel { get; set; }
    public bool IsApplyingRemote { get; }
}

public sealed class GameStateEnteredEventArgs : EventArgs
{
    public GameStateEnteredEventArgs(GameManager.GameState state)
    {
        State = state;
        IsApplyingRemote = SyncGuard.IsApplyingRemote;
    }

    public GameManager.GameState State { get; }
    public bool IsApplyingRemote { get; }
}

/// <summary>
/// 面向所有 Mod 的强类型游戏事件总线：只暴露安全参数与取消/修改开关，
/// 任一订阅者抛异常仅记录日志，不拖垮游戏主循环或其他 Mod。
/// 事件始终照常派发（即使处于 SyncGuard remote 写回期间），由订阅方自行检查 IsApplyingRemote 过滤回声。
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
    public static event EventHandler<EnemyBlockChangedEventArgs>? EnemyBlockChanged;
    public static event EventHandler<EnemyModifierAddedEventArgs>? EnemyModifierAdded;
    public static event EventHandler<EnemyModifierRemovedEventArgs>? EnemyModifierRemoved;
    public static event EventHandler<PlayerDeathCompletingEventArgs>? PlayerDeathCompleting;
    public static event EventHandler<PlayerDamagingEventArgs>? PlayerDamaging;
    public static event EventHandler<BattleLoseEnteringEventArgs>? BattleLoseEntering;
    public static event EventHandler<BoardSlotClickEventArgs>? BoardSlotClicking;
    public static event EventHandler<BoardDiceSelectEventArgs>? BoardDiceSelecting;
    public static event EventHandler<BoardSlotCanPlaceEventArgs>? BoardSlotCanPlaceChecking;
    public static event EventHandler<BoardDicePlacingEventArgs>? BoardDicePlacing;
    public static event EventHandler<MapTileClickEventArgs>? MapTileClicking;
    public static event EventHandler<MapTileClickEventArgs>? MapTileClicked;
    public static event EventHandler<MapTileLandedEventArgs>? MapTileLanded;
    public static event EventHandler<MapAreaFinishingEventArgs>? MapAreaFinishing;
    public static event EventHandler<NodeFinishingEventArgs>? BattleRewardFinishing;
    public static event EventHandler<NodeFinishingEventArgs>? ShopFinishing;
    public static event EventHandler<NodeFinishingEventArgs>? EventFinishing;
    public static event EventHandler<NodeFinishingEventArgs>? LootFinishing;
    public static event EventHandler<NodeFinishingEventArgs>? TileActionFinishing;
    public static event EventHandler<GameStateEnteredEventArgs>? GameStateEntered;
    public static event EventHandler<PotionClickEventArgs>? PotionClicking;
    public static event EventHandler<BoardDiceReturningToHandEventArgs>? BoardDiceReturningToHand;
    public static event EventHandler<ActiveDiceReturningToHandEventArgs>? ActiveDiceReturningToHand;
    public static event EventHandler<DiceEnergyReturningEventArgs>? DiceEnergyReturning;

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

        TryInstall(registry, "Event.BattleInfo.SpawnSummonEnemy", typeof(BattleInfo), "SpawnSummonEnemy",
            new[] { typeof(Enemy.Name) }, postfix: nameof(SpawnSummonEnemyPostfix));

        TryInstall(registry, "Event.Enemy._Damage", typeof(Enemy), "_Damage",
            new[]
            {
                typeof(Hit), typeof(ClipData), typeof(bool), typeof(bool), typeof(bool)
            }, prefix: nameof(EnemyDamagePrefix));

        TryInstall(registry, "Event.Enemy.Death", typeof(Enemy), "Death",
            new[] { typeof(DeathInfo), typeof(Il2CppReferenceArray<Il2CppSystem.Action>) }, prefix: nameof(EnemyDeathPrefix));

        TryInstall(registry, "Event.FinishTurnUI.OnClickFinishTurnButton", typeof(FinishTurnUI), "OnClickFinishTurnButton",
            null, prefix: nameof(FinishTurnClickPrefix));

        TryInstall(registry, "Event.Entity.ChangeBlockValue", typeof(Entity), "ChangeBlockValue",
            new[] { typeof(int) }, postfix: nameof(EnemyChangeBlockValuePostfix));

        TryInstall(registry, "Event.Entity.AddModifier", typeof(Entity), "AddModifier",
            new[] { typeof(ModifierData) }, postfix: nameof(EnemyAddModifierPostfix));

        TryInstall(registry, "Event.Entity.RemoveModifier(Modifier)", typeof(Entity), "RemoveModifier",
            new[] { typeof(ModifierData.Modifier) }, postfix: nameof(EnemyRemoveModifierTypePostfix));

        TryInstall(registry, "Event.Entity.RemoveModifier(ModifierData)", typeof(Entity), "RemoveModifier",
            new[] { typeof(ModifierData) }, postfix: nameof(EnemyRemoveModifierDataPostfix));

        TryInstall(registry, "Event.Player.CanCompleteDeath", typeof(Player), "CanCompleteDeath",
            new[] { typeof(DeathInfo) }, postfix: nameof(PlayerCanCompleteDeathPostfix));

        TryInstall(registry, "Event.Player._Damage", typeof(Player), "_Damage",
            new[] { typeof(Hit), typeof(ClipData), typeof(bool), typeof(bool), typeof(bool) }, prefix: nameof(PlayerDamagePrefix));

        TryInstall(registry, "Event.BattleSystem.EnterLoseBattle", typeof(BattleSystem), "EnterLoseBattle",
            Array.Empty<Type>(), prefix: nameof(BattleLoseEnteringPrefix));

        TryInstall(registry, "Event.BoardSlot.OnPointerClick", typeof(BoardSlot), "OnPointerClick",
            new[] { typeof(PointerEventData) }, prefix: nameof(BoardSlotClickPrefix));

        TryInstall(registry, "Event.BattleBoard.SelectDiceFromBoard", typeof(BattleBoard), "SelectDiceFromBoard",
            new[] { typeof(GameObjectDice), typeof(BoardSlot), typeof(bool) }, prefix: nameof(BoardDiceSelectPrefix));

        TryInstall(registry, "Event.BoardSlot.CanPlaceDice", typeof(BoardSlot), "CanPlaceDice",
            Array.Empty<Type>(), postfix: nameof(BoardSlotCanPlacePostfix));

        TryInstall(registry, "Event.BattleBoard.PlaceDiceOnBoard", typeof(BattleBoard), "PlaceDiceOnBoard",
            new[] { typeof(BoardSlot), typeof(GameObjectDice), typeof(Entity), typeof(BattleBoard.PlaceDiceContext) },
            prefix: nameof(BoardDicePlacingPrefix));

        // Phase 3: 地图选路、节点离场、区域切换与整局状态观测（全部挂在 void 入口，避免拦截协程）
        TryInstall(registry, "Event.Map.ClickOnMapTile", typeof(Map), "ClickOnMapTile",
            new[] { typeof(VisualMapTile) }, prefix: nameof(MapTileClickPrefix), postfix: nameof(MapTileClickPostfix));

        TryInstall(registry, "Event.Map.LandOnTile", typeof(Map), "LandOnTile",
            new[] { typeof(ActiveMapTile) }, postfix: nameof(MapTileLandedPostfix));

        TryInstall(registry, "Event.Map.FinishArea", typeof(Map), "FinishArea",
            Array.Empty<Type>(), prefix: nameof(MapAreaFinishingPrefix));

        TryInstall(registry, "Event.BattleSystem.EndRewardSelection", typeof(BattleSystem), "EndRewardSelection",
            Array.Empty<Type>(), prefix: nameof(BattleRewardFinishingPrefix));

        TryInstall(registry, "Event.GameManager.FinishShop", typeof(GameManager), "FinishShop",
            Array.Empty<Type>(), prefix: nameof(ShopFinishingPrefix));

        TryInstall(registry, "Event.GameManager.FinishEvent", typeof(GameManager), "FinishEvent",
            Array.Empty<Type>(), prefix: nameof(EventFinishingPrefix));

        TryInstall(registry, "Event.GameManager.FinishLoot", typeof(GameManager), "FinishLoot",
            Array.Empty<Type>(), prefix: nameof(LootFinishingPrefix));

        TryInstall(registry, "Event.Map.FinishTileAction", typeof(Map), "FinishTileAction",
            Array.Empty<Type>(), prefix: nameof(TileActionFinishingPrefix));

        TryInstall(registry, "Event.GameManager.OnEnterRunMap", typeof(GameManager), "OnEnterRunMap",
            Array.Empty<Type>(), postfix: nameof(OnEnterRunMapPostfix));

        TryInstall(registry, "Event.GameManager.OnEnterMapAreaFinish", typeof(GameManager), "OnEnterMapAreaFinish",
            Array.Empty<Type>(), postfix: nameof(OnEnterMapAreaFinishPostfix));

        TryInstall(registry, "Event.GameManager.OnEnterGameWin", typeof(GameManager), "OnEnterGameWin",
            Array.Empty<Type>(), postfix: nameof(OnEnterGameWinPostfix));

        TryInstall(registry, "Event.GameManager.OnEnterGameOver", typeof(GameManager), "OnEnterGameOver",
            Array.Empty<Type>(), postfix: nameof(OnEnterGameOverPostfix));

        // Phase 4: 原生药水栏交互扩展（Shift+点击或悬停右键跨玩家支援）
        TryInstall(registry, "Event.VisualRunestone.OnPointerClickHoverAction", typeof(VisualRunestone), "OnPointerClickHoverAction",
            Array.Empty<Type>(), prefix: nameof(PotionClickPrefix));

        // Phase 4.1b: 受赠骰子移出棋盘拦截与阻断受赠方白嫖能量归还
        TryInstall(registry, "Event.GameObjectDice.PlaceInHand", typeof(GameObjectDice), "PlaceInHand",
            new[] { typeof(bool) }, prefix: nameof(BoardDiceReturningToHandPrefix));
        TryInstall(registry, "Event.DiceManager.MoveDiceFromBoardToHand", typeof(DiceManager), "MoveDiceFromBoardToHand",
            new[] { typeof(ActiveDice) }, prefix: nameof(ActiveDiceReturningToHandPrefix));
        TryInstall(registry, "Event.GameObjectDice.ReturnAttachedEnergyCost", typeof(GameObjectDice), "ReturnAttachedEnergyCost",
            Array.Empty<Type>(), prefix: nameof(DiceEnergyReturningPrefix));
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
                string missing = $"target not found: {targetType.FullName}.{methodName}";
                MelonLogger.Warning($"[GameEventHub] {missing}");
                registry.RecordFailure(id, missing);
                return;
            }

            HarmonyMethod? prefixMethod = ResolvePatchMethod(prefix, id, registry);
            HarmonyMethod? postfixMethod = ResolvePatchMethod(postfix, id, registry);
            if ((prefix != null && prefixMethod == null) || (postfix != null && postfixMethod == null)) return;

            registry.TryPatch(id, target, prefixMethod, postfixMethod);
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[GameEventHub] install '{id}' failed: {ex.Message}");
            registry.RecordFailure(id, ex.Message);
        }
    }

    private static HarmonyMethod? ResolvePatchMethod(string? name, string id, SafePatchRegistry registry)
    {
        if (name == null) return null;
        MethodInfo? method = typeof(GameEventHub).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic);
        if (method == null)
        {
            string missing = $"patch method not found: {name}";
            MelonLogger.Warning($"[GameEventHub] {missing} for '{id}'");
            registry.RecordFailure(id, missing);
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
            if (__instance == null) return;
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

    private static void SpawnSummonEnemyPostfix(BattleInfo __instance)
    {
        RaiseEnemySpawned(__instance, true);
    }

    private static void RaiseEnemySpawned(BattleInfo battleInfo, bool isSummon)
    {
        try
        {
            if (battleInfo == null) return;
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
            if (__instance == null || hit == null) return true;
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
            if (__instance == null) return true;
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
            if (__instance == null) return true;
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

    private static void EnemyChangeBlockValuePostfix(Entity __instance, int newBlockValue)
    {
        try
        {
            if (__instance == null) return;
            // IL2CPP 跨界基类包装可能只暴露 Entity，必须 TryCast 判断派生类型
            Enemy? enemy = __instance.TryCast<Enemy>();
            if (enemy == null) return;
            int newBlock = newBlockValue;
            try { newBlock = enemy.CurrentBlock; } catch { }
            BattleSystem? bs = SafeGameApi.FindBattleSystem();
            int index = SafeGameApi.GetEnemyIndex(bs, enemy);
            var args = new EnemyBlockChangedEventArgs(enemy, index, newBlock, SyncGuard.IsApplyingRemote);
            Raise(EnemyBlockChanged, enemy, args, nameof(EnemyBlockChanged));
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[GameEventHub] EnemyBlockChanged raise failed: {ex.Message}");
        }
    }

    private static void EnemyAddModifierPostfix(Entity __instance, ModifierData modifierData)
    {
        try
        {
            if (__instance == null || modifierData == null) return;
            Enemy? enemy = __instance.TryCast<Enemy>();
            if (enemy == null) return;

            int modifierType = SafeReadModifierType(modifierData);
            int value = SafeReadModifierValue(modifierData);
            int turnsLeft = SafeReadModifierTurnsLeft(modifierData);
            try
            {
                Il2CppSystem.Collections.Generic.List<ModifierData>? mods = enemy.modifiers;
                if (mods != null)
                {
                    for (int i = mods.Count - 1; i >= 0; i--)
                    {
                        ModifierData? m = mods[i];
                        if (m == null) continue;
                        if (SafeReadModifierType(m) != modifierType) continue;
                        value = SafeReadModifierValue(m);
                        turnsLeft = SafeReadModifierTurnsLeft(m);
                        break;
                    }
                }
            }
            catch
            {
                // 读取最新实例失败时退回使用传入的 modifierData 数值
            }

            BattleSystem? bs = SafeGameApi.FindBattleSystem();
            int index = SafeGameApi.GetEnemyIndex(bs, enemy);
            var args = new EnemyModifierAddedEventArgs(enemy, index, modifierType, value, turnsLeft, SyncGuard.IsApplyingRemote);
            Raise(EnemyModifierAdded, enemy, args, nameof(EnemyModifierAdded));
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[GameEventHub] EnemyModifierAdded raise failed: {ex.Message}");
        }
    }

    private static void EnemyRemoveModifierTypePostfix(Entity __instance, ModifierData.Modifier modifierType)
    {
        RaiseEnemyModifierRemoved(__instance, (int)modifierType);
    }

    private static void EnemyRemoveModifierDataPostfix(Entity __instance, ModifierData modifierData)
    {
        if (modifierData == null) return;
        RaiseEnemyModifierRemoved(__instance, SafeReadModifierType(modifierData));
    }

    private static void RaiseEnemyModifierRemoved(Entity instance, int modifierType)
    {
        try
        {
            if (instance == null) return;
            Enemy? enemy = instance.TryCast<Enemy>();
            if (enemy == null) return;
            BattleSystem? bs = SafeGameApi.FindBattleSystem();
            int index = SafeGameApi.GetEnemyIndex(bs, enemy);
            var args = new EnemyModifierRemovedEventArgs(enemy, index, modifierType, SyncGuard.IsApplyingRemote);
            Raise(EnemyModifierRemoved, enemy, args, nameof(EnemyModifierRemoved));
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[GameEventHub] EnemyModifierRemoved raise failed: {ex.Message}");
        }
    }

    private static void PlayerCanCompleteDeathPostfix(Player __instance, DeathInfo deathInfo, ref bool __result)
    {
        try
        {
            if (__instance == null) return;
            bool original = __result;
            var args = new PlayerDeathCompletingEventArgs(__instance, deathInfo, original);
            Raise(PlayerDeathCompleting, __instance, args, nameof(PlayerDeathCompleting));
            if (args.CancelDeath) __result = false;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[GameEventHub] PlayerDeathCompleting raise failed: {ex.Message}");
        }
    }

    private static bool PlayerDamagePrefix(Player __instance, Hit hit)
    {
        try
        {
            if (__instance == null || hit == null) return true;
            var args = new PlayerDamagingEventArgs(__instance, hit);
            Raise(PlayerDamaging, __instance, args, nameof(PlayerDamaging));
            if (args.SuppressLocalDamage)
            {
                // 不返回 false 拦截协程；只清零 Hit 让原版伤害协程安全空跑
                hit.ModifyFinalDamage(0);
                hit.baseDamage = 0;
                hit.forceKill = false;
            }
            return true;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[GameEventHub] PlayerDamaging raise failed: {ex.Message}");
            return true;
        }
    }

    private static bool BattleLoseEnteringPrefix(BattleSystem __instance)
    {
        try
        {
            if (__instance == null) return true;
            var args = new BattleLoseEnteringEventArgs(__instance);
            Raise(BattleLoseEntering, __instance, args, nameof(BattleLoseEntering));
            return !args.Cancel;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[GameEventHub] BattleLoseEntering raise failed: {ex.Message}");
            return true;
        }
    }

    private static bool BoardSlotClickPrefix(BoardSlot __instance, PointerEventData pointerEventData)
    {
        try
        {
            if (__instance == null) return true;
            var args = new BoardSlotClickEventArgs(__instance, pointerEventData);
            Raise(BoardSlotClicking, __instance, args, nameof(BoardSlotClicking));
            return !args.Cancel;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[GameEventHub] BoardSlotClicking raise failed: {ex.Message}");
            return true;
        }
    }

    private static bool BoardDiceSelectPrefix(GameObjectDice dice, BoardSlot slot, bool selectDice)
    {
        try
        {
            if (dice == null) return true;
            var args = new BoardDiceSelectEventArgs(dice, slot, selectDice);
            Raise(BoardDiceSelecting, dice, args, nameof(BoardDiceSelecting));
            return !args.Cancel;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[GameEventHub] BoardDiceSelecting raise failed: {ex.Message}");
            return true;
        }
    }

    private static void BoardSlotCanPlacePostfix(BoardSlot __instance, ref bool __result)
    {
        try
        {
            if (__instance == null) return;
            var args = new BoardSlotCanPlaceEventArgs(__instance, __result);
            Raise(BoardSlotCanPlaceChecking, __instance, args, nameof(BoardSlotCanPlaceChecking));
            if (args.Result != __result) __result = args.Result;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[GameEventHub] BoardSlotCanPlaceChecking raise failed: {ex.Message}");
        }
    }

    private static bool BoardDicePlacingPrefix(BoardSlot slot, GameObjectDice dice, Entity entityPlacingDice, BattleBoard.PlaceDiceContext placeDiceContext)
    {
        try
        {
            if (slot == null || dice == null) return true;
            var args = new BoardDicePlacingEventArgs(slot, dice, entityPlacingDice, placeDiceContext);
            Raise(BoardDicePlacing, slot, args, nameof(BoardDicePlacing));
            return !args.Cancel;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[GameEventHub] BoardDicePlacing raise failed: {ex.Message}");
            return true;
        }
    }

    private static bool BoardDiceReturningToHandPrefix(GameObjectDice __instance, bool findClosestIndex)
    {
        try
        {
            if (__instance == null) return true;
            var args = new BoardDiceReturningToHandEventArgs(__instance, findClosestIndex);
            Raise(BoardDiceReturningToHand, __instance, args, nameof(BoardDiceReturningToHand));
            return !args.Cancel;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[GameEventHub] BoardDiceReturningToHand raise failed: {ex.Message}");
            return true;
        }
    }

    private static bool ActiveDiceReturningToHandPrefix(ActiveDice activeDice)
    {
        try
        {
            if (activeDice == null) return true;
            var args = new ActiveDiceReturningToHandEventArgs(activeDice);
            Raise(ActiveDiceReturningToHand, activeDice, args, nameof(ActiveDiceReturningToHand));
            return !args.Cancel;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[GameEventHub] ActiveDiceReturningToHand raise failed: {ex.Message}");
            return true;
        }
    }

    private static bool DiceEnergyReturningPrefix(GameObjectDice __instance)
    {
        try
        {
            if (__instance == null) return true;
            var args = new DiceEnergyReturningEventArgs(__instance);
            Raise(DiceEnergyReturning, __instance, args, nameof(DiceEnergyReturning));
            return !args.Cancel;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[GameEventHub] DiceEnergyReturning raise failed: {ex.Message}");
            return true;
        }
    }

    private static bool PotionClickPrefix(VisualRunestone __instance)
    {
        try
        {
            if (__instance == null) return true;
            ActivePotion? potion = null;
            try { potion = __instance.activeRunestone; } catch { }
            var args = new PotionClickEventArgs(__instance, potion);
            Raise(PotionClicking, __instance, args, nameof(PotionClicking));
            return !args.Cancel;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[GameEventHub] PotionClicking raise failed: {ex.Message}");
            return true;
        }
    }

    private static bool MapTileClickPrefix(VisualMapTile clickedTile)
    {
        try
        {
            if (clickedTile == null) return true;
            ExtractVisualTileInfo(clickedTile, out int x, out int y, out string tileType);
            var args = new MapTileClickEventArgs(clickedTile, x, y, tileType);
            Raise(MapTileClicking, clickedTile, args, nameof(MapTileClicking));
            return !args.Cancel;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[GameEventHub] MapTileClicking raise failed: {ex.Message}");
            return true;
        }
    }

    private static void MapTileClickPostfix(VisualMapTile clickedTile)
    {
        try
        {
            if (clickedTile == null) return;
            ExtractVisualTileInfo(clickedTile, out int x, out int y, out string tileType);
            Raise(MapTileClicked, clickedTile, new MapTileClickEventArgs(clickedTile, x, y, tileType), nameof(MapTileClicked));
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[GameEventHub] MapTileClicked raise failed: {ex.Message}");
        }
    }

    private static void MapTileLandedPostfix(ActiveMapTile activeMapTile)
    {
        try
        {
            if (activeMapTile == null) return;
            ExtractActiveTileInfo(activeMapTile, out int x, out int y, out string tileType, out bool isBoss, out bool isElite);
            Raise(MapTileLanded, activeMapTile, new MapTileLandedEventArgs(activeMapTile, x, y, tileType, isBoss, isElite), nameof(MapTileLanded));
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[GameEventHub] MapTileLanded raise failed: {ex.Message}");
        }
    }

    private static bool MapAreaFinishingPrefix()
    {
        try
        {
            var args = new MapAreaFinishingEventArgs();
            Raise(MapAreaFinishing, null!, args, nameof(MapAreaFinishing));
            return !args.Cancel;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[GameEventHub] MapAreaFinishing raise failed: {ex.Message}");
            return true;
        }
    }

    private static bool BattleRewardFinishingPrefix()
    {
        return RaiseNodeFinishing(BattleRewardFinishing, "BattleReward", nameof(BattleRewardFinishing));
    }

    private static bool ShopFinishingPrefix()
    {
        return RaiseNodeFinishing(ShopFinishing, "Shop", nameof(ShopFinishing));
    }

    private static bool EventFinishingPrefix()
    {
        return RaiseNodeFinishing(EventFinishing, "Event", nameof(EventFinishing));
    }

    private static bool LootFinishingPrefix()
    {
        return RaiseNodeFinishing(LootFinishing, "Loot", nameof(LootFinishing));
    }

    private static bool TileActionFinishingPrefix()
    {
        return RaiseNodeFinishing(TileActionFinishing, "TileAction", nameof(TileActionFinishing));
    }

    private static bool RaiseNodeFinishing(EventHandler<NodeFinishingEventArgs>? handler, string nodeType, string eventName)
    {
        try
        {
            int x = 0;
            int y = 0;
            string tileType = string.Empty;
            try
            {
                Map? map = Map.Instance;
                if (map != null && map.Pointer != IntPtr.Zero)
                {
                    VisualMapTile? tile = map.CurrentPlayerTile;
                    if (tile != null)
                    {
                        ActiveMapTile? active = tile.activeTile;
                        if (active != null)
                            ExtractActiveTileInfo(active, out x, out y, out tileType, out _, out _);
                    }
                }
            }
            catch
            {
                // 当前地图尚未初始化时保留空坐标，由适配层按当前地图状态兜底
            }

            var args = new NodeFinishingEventArgs(nodeType, tileType, x, y);
            Raise(handler, null!, args, eventName);
            return !args.Cancel;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[GameEventHub] {eventName} raise failed: {ex.Message}");
            return true;
        }
    }

    private static void OnEnterRunMapPostfix()
    {
        Raise(GameStateEntered, null!, new GameStateEnteredEventArgs(GameManager.GameState.Map), nameof(GameStateEntered));
    }

    private static void OnEnterMapAreaFinishPostfix()
    {
        Raise(GameStateEntered, null!, new GameStateEnteredEventArgs(GameManager.GameState.MapAreaFinish), nameof(GameStateEntered));
    }

    private static void OnEnterGameWinPostfix()
    {
        Raise(GameStateEntered, null!, new GameStateEnteredEventArgs(GameManager.GameState.GameWin), nameof(GameStateEntered));
    }

    private static void OnEnterGameOverPostfix()
    {
        Raise(GameStateEntered, null!, new GameStateEnteredEventArgs(GameManager.GameState.GameOver), nameof(GameStateEntered));
    }

    private static void ExtractVisualTileInfo(VisualMapTile visualTile, out int x, out int y, out string tileType)
    {
        x = 0;
        y = 0;
        tileType = "Unknown";
        try
        {
            ActiveMapTile? active = visualTile.activeTile;
            if (active != null)
            {
                ExtractActiveTileInfo(active, out x, out y, out tileType, out _, out _);
                return;
            }
        }
        catch
        {
            // 退回读取 VisualMapTile 自身可访问信息
        }
    }

    private static void ExtractActiveTileInfo(
        ActiveMapTile activeTile,
        out int x,
        out int y,
        out string tileType,
        out bool isBoss,
        out bool isElite)
    {
        x = 0;
        y = 0;
        tileType = "Unknown";
        isBoss = false;
        isElite = false;
        try
        {
            Vector2Int coord = activeTile.CoordVector;
            x = coord.x;
            y = coord.y;
        }
        catch
        {
            // 坐标读取失败保留 0,0
        }
        try
        {
            tileType = activeTile.TileType.ToString();
        }
        catch
        {
            try { tileType = activeTile.tileType.ToString(); } catch { tileType = "Unknown"; }
        }
        try
        {
            isElite = activeTile.TileType == MapBaseTileData.Type.EliteBattle;
        }
        catch
        {
            isElite = string.Equals(tileType, "EliteBattle", StringComparison.OrdinalIgnoreCase);
        }
        try
        {
            if (activeTile.IsBattleBoss(out _) || activeTile.IsEliteBattleBoss(out _))
                isBoss = true;
        }
        catch
        {
            // 非战斗格或接口不可用时保留 false
        }
    }

    private static int SafeReadModifierType(ModifierData modifierData)
    {
        try { return (int)modifierData.type; }
        catch { return 0; }
    }

    private static int SafeReadModifierValue(ModifierData modifierData)
    {
        try { return modifierData.CurrentValue(); }
        catch
        {
            try { return modifierData.value; }
            catch { return 0; }
        }
    }

    private static int SafeReadModifierTurnsLeft(ModifierData modifierData)
    {
        try { return modifierData.TurnsLeft; }
        catch { return 0; }
    }
}
