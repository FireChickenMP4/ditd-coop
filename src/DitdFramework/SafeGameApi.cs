using System;
using System.Collections.Generic;
using System.IO;
using Il2Cpp;
using Il2CppCollections = Il2CppSystem.Collections.Generic;
using MelonLoader;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace DitdFramework;

public enum SupportEffectKind
{
    Block = 0,
    Heal = 1,
    HealFull = 2,
    Energy = 3,
    DrawDice = 4,
    AddPlayerModifier = 5,
}

public sealed record SupportEffectDto(SupportEffectKind Kind, int Amount, int ModifierType = 0);

public sealed record HandDiceSummary(
    int HandIndex,
    string DiceType,
    int FaceValue,
    int FaceIndex,
    int EnergyCost,
    string CompressedDice,
    IReadOnlyList<string> Properties);

public sealed record GiftedDiceSnapshot(
    string CompressedDice,
    string DiceType,
    int FaceValue,
    int FaceIndex,
    int EnergyCost,
    IReadOnlyList<string> Properties);

public sealed record LocalPotionSummary(
    int Index,
    string Title,
    int BaseValue,
    List<SupportEffectDto> Effects,
    bool CanTargetTeammate,
    string RejectReason);

public sealed record MapTileSummary(
    int X,
    int Y,
    string TileType,
    bool IsBoss,
    bool IsElite,
    bool IsRequired,
    List<(int X, int Y)>? NextCoords = null);

public sealed record MapStatusSnapshot(
    string GameState,
    string MapState,
    int AreaIndex,
    string AreaTitle,
    int CurrentX,
    int CurrentY,
    string CurrentTileType,
    bool WaitingToChooseNextPath,
    List<MapTileSummary> NextSelectableTiles,
    List<MapTileSummary> AllTiles,
    Dictionary<string, int> TileCounts);

public sealed record RunProgressInfo(
    string GameState,
    string MapState,
    int AreaIndex,
    string AreaTitle,
    string Character,
    int BattlesWon,
    int Gold,
    int Hp,
    int MaxHp);

/// <summary>
/// 面向所有 Mod 的安全游戏读写封装：统一做空值与异常保护，
/// 规避 IL2CPP 协程/引用参数与直接读取 ref 属性的踩坑路径。
/// </summary>
public static class SafeGameApi
{
    private static BattleSystem? _cachedBattleSystem;

    public static BattleSystem? FindBattleSystem()
    {
        try
        {
            BattleSystem? cached = _cachedBattleSystem;
            if (cached != null && cached.Pointer != IntPtr.Zero && cached.gameObject != null)
                return cached;

            BattleSystem? found = UnityEngine.Object.FindObjectOfType<BattleSystem>();
            _cachedBattleSystem = found != null && found.Pointer != IntPtr.Zero ? found : null;
            return _cachedBattleSystem;
        }
        catch (Exception ex)
        {
            _cachedBattleSystem = null;
            MelonLogger.Warning($"[SafeGameApi] FindBattleSystem failed: {ex.Message}");
            return null;
        }
    }

    public static BattleBoard? FindBattleBoard()
    {
        try { return UnityEngine.Object.FindObjectOfType<BattleBoard>(); }
        catch (Exception ex) { MelonLogger.Warning($"[SafeGameApi] FindBattleBoard failed: {ex.Message}"); return null; }
    }

    public static FinishTurnUI? FindFinishTurnUI()
    {
        try { return UnityEngine.Object.FindObjectOfType<FinishTurnUI>(); }
        catch (Exception ex) { MelonLogger.Warning($"[SafeGameApi] FindFinishTurnUI failed: {ex.Message}"); return null; }
    }

    public static int GetCurrentTurnNumber(BattleSystem? bs)
    {
        try
        {
            if (bs == null) return 0;
            BattleInfo battleInfo = bs.battleInfo;
            if (battleInfo == null) return 0;
            return battleInfo.CurrentTurnNumber;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] GetCurrentTurnNumber failed: {ex.Message}");
            return 0;
        }
    }

    /// <summary>重连对齐本地战斗回合号；写 BattleInfo 持久计数器后同步刷新右上角原生 TURN 文本。</summary>
    public static bool SetCurrentTurnNumber(BattleSystem? bs, int turnNumber)
    {
        try
        {
            if (bs == null) return false;
            BattleInfo info = bs.battleInfo;
            if (info == null) return false;
            info.turnNumber = Math.Max(1, turnNumber);
            RefreshNativeTurnText();
            return true;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] SetCurrentTurnNumber failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>刷新游戏原生右上角 TURN 文本（RunInfoUI.RefreshTurnNumber 读取当前 BattleInfo 回合数）。</summary>
    public static bool RefreshNativeTurnText()
    {
        try
        {
            bool refreshed = false;
            RunInfoUI[]? all = Resources.FindObjectsOfTypeAll<RunInfoUI>();
            if (all != null)
            {
                for (int i = 0; i < all.Length; i++)
                {
                    RunInfoUI? ui = all[i];
                    if (ui == null || ui.Pointer == IntPtr.Zero) continue;
                    try
                    {
                        ui.RefreshTurnNumber(true);
                        refreshed = true;
                    }
                    catch (Exception ex)
                    {
                        MelonLogger.Warning($"[SafeGameApi] RunInfoUI.RefreshTurnNumber failed: {ex.Message}");
                    }
                }
            }
            if (refreshed) return true;
            RunInfoUI? fallback = UnityEngine.Object.FindObjectOfType<RunInfoUI>();
            if (fallback != null && fallback.Pointer != IntPtr.Zero)
            {
                fallback.RefreshTurnNumber(true);
                return true;
            }
            return false;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] RefreshNativeTurnText failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>读取游戏当前是否简体中文：优先 Localization.CurrentLanguage，兜底 LocalizationManager 语言代码。</summary>
    public static bool IsGameChineseLanguage()
    {
        try
        {
            return Localization.CurrentLanguage == Localization.Language.ChineseSimplified;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] read Localization.CurrentLanguage failed: {ex.Message}");
        }
        try
        {
            string code = Il2CppI2.Loc.LocalizationManager.CurrentLanguageCode ?? string.Empty;
            if (code.StartsWith("zh", StringComparison.OrdinalIgnoreCase)) return true;
            string name = Il2CppI2.Loc.LocalizationManager.CurrentLanguage ?? string.Empty;
            if (name.IndexOf("Chinese", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("中文", StringComparison.Ordinal) >= 0)
                return true;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] read LocalizationManager language failed: {ex.Message}");
        }
        return false;
    }

    /// <summary>切换游戏原生语言（供自动化与双语视觉验收使用）。</summary>
    public static bool SetGameLanguage(bool chinese)
    {
        try
        {
            Localization.SetLanguage(chinese ? Localization.Language.ChineseSimplified : Localization.Language.English);
            return true;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] SetGameLanguage failed: {ex.Message}");
            return false;
        }
    }

    public static List<Enemy> GetActiveEnemies(BattleSystem? bs)
    {
        var result = new List<Enemy>();
        try
        {
            if (bs == null) return result;
            BattleInfo battleInfo = bs.battleInfo;
            if (battleInfo == null) return result;
            Il2CppCollections.List<Enemy> raw = battleInfo.CurrentActiveEnemies;
            if (raw == null) return result;
            for (int i = 0; i < raw.Count; i++)
            {
                Enemy enemy = raw[i];
                if (enemy != null) result.Add(enemy);
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] GetActiveEnemies failed: {ex.Message}");
        }
        return result;
    }

    public static int GetEnemyIndex(BattleSystem? bs, Enemy? enemy)
    {
        try
        {
            if (bs == null || enemy == null) return -1;
            BattleInfo battleInfo = bs.battleInfo;
            if (battleInfo == null) return -1;
            Il2CppCollections.List<Enemy> raw = battleInfo.CurrentActiveEnemies;
            if (raw == null) return -1;
            // IL2CPP 跨界可能返回新的包装对象，优先比较原生指针保证同一实体可识别
            IntPtr enemyPointer = enemy.Pointer;
            for (int i = 0; i < raw.Count; i++)
            {
                Enemy current = raw[i];
                if (current == null) continue;
                if (enemyPointer != IntPtr.Zero && current.Pointer == enemyPointer) return i;
                if (ReferenceEquals(current, enemy) || current == enemy) return i;
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] GetEnemyIndex failed: {ex.Message}");
        }
        return -1;
    }

    /// <summary>幂等写入敌人血量：仅在字段确实不同时调用原生 setter 并刷新血量 UI。</summary>
    public static bool SetEnemyHealth(Enemy? enemy, int maxHealth, int currentHealth)
    {
        if (enemy == null) return false;
        try
        {
            using (SyncGuard.ApplyingRemote())
            {
                int safeMax = Math.Max(1, maxHealth);
                int safeCurrent = Math.Max(0, Math.Min(currentHealth, safeMax));
                ActiveEntity activeEntity = enemy.activeEntity;
                if (activeEntity == null) return false;

                bool changed = false;
                if (activeEntity.MaxHealth != safeMax)
                {
                    activeEntity.ChangeMaxHealth(safeMax);
                    changed = true;
                }
                if (activeEntity.CurrentHealth != safeCurrent)
                {
                    activeEntity.ChangeCurrentHealth(safeCurrent);
                    changed = true;
                }
                if (changed)
                    enemy.ForceHealthRefresh();
                return true;
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] SetEnemyHealth failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>幂等写入敌人格挡：值未变化时跳过原生调用，避免触发无意义事件与动画。</summary>
    public static bool SetEnemyBlock(Enemy? enemy, int block)
    {
        if (enemy == null) return false;
        try
        {
            using (SyncGuard.ApplyingRemote())
            {
                int safeBlock = Math.Max(0, block);
                ActiveEntity activeEntity = enemy.activeEntity;
                if (activeEntity == null) return false;
                if (activeEntity.CurrentBlock != safeBlock)
                {
                    activeEntity.ChangeCurrentBlock(safeBlock);
                    enemy.ForceHealthRefresh();
                }
                return true;
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] SetEnemyBlock failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>读取敌人当前全部 Modifier（类型、层数、剩余回合），供初始化账本与状态 Hash 使用。</summary>
    public static List<(int Type, int Value, int TurnsLeft)> ReadEnemyModifiers(Enemy? enemy)
    {
        var result = new List<(int Type, int Value, int TurnsLeft)>();
        if (enemy == null) return result;
        try
        {
            Il2CppCollections.List<ModifierData>? raw = enemy.modifiers;
            if (raw == null) return result;
            for (int i = 0; i < raw.Count; i++)
            {
                ModifierData? modifier = raw[i];
                if (modifier == null) continue;
                int type = SafeReadModifierType(modifier);
                if (type <= 0) continue;
                int value = SafeReadModifierValue(modifier);
                int turnsLeft = SafeReadModifierTurnsLeft(modifier);
                result.Add((type, value, turnsLeft));
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] ReadEnemyModifiers failed: {ex.Message}");
        }
        return result;
    }

    /// <summary>
    /// 在远端写回保护作用域内把敌人 Modifier 幂等对齐到目标集合：
    /// 移除目标中不存在的旧词条，修正层数，并按 ModifierExt 工厂补齐缺失词条。
    /// </summary>
    public static bool SyncEnemyModifiers(Enemy? enemy, IReadOnlyList<(int Type, int Value, int TurnsLeft)> targetModifiers)
    {
        if (enemy == null) return false;
        try
        {
            using (SyncGuard.ApplyingRemote())
            {
                var targetByType = new Dictionary<int, (int Value, int TurnsLeft)>();
                if (targetModifiers != null)
                {
                    foreach ((int type, int value, int turnsLeft) in targetModifiers)
                    {
                        if (type <= 0 || value <= 0) continue;
                        if (!Enum.IsDefined(typeof(ModifierData.Modifier), type)) continue;
                        targetByType[type] = (value, turnsLeft);
                    }
                }

                bool changed = false;
                List<ModifierData> existing = SnapshotModifiers(enemy);
                foreach (ModifierData modifier in existing)
                {
                    int type = SafeReadModifierType(modifier);
                    if (targetByType.ContainsKey(type)) continue;
                    try
                    {
                        enemy.RemoveModifier(modifier);
                        changed = true;
                    }
                    catch (Exception ex)
                    {
                        MelonLogger.Warning($"[SafeGameApi] SyncEnemyModifiers remove type={type} failed: {ex.Message}");
                    }
                }

                foreach (KeyValuePair<int, (int Value, int TurnsLeft)> pair in targetByType)
                {
                    int type = pair.Key;
                    int targetValue = pair.Value.Value;
                    ModifierData? current = FindModifierByType(enemy, type);
                    if (current != null)
                    {
                        int currentValue = SafeReadModifierValue(current);
                        if (currentValue == targetValue) continue;
                        try
                        {
                            current.SetValue(targetValue);
                            changed = true;
                        }
                        catch (Exception ex)
                        {
                            MelonLogger.Warning($"[SafeGameApi] SetValue type={type} failed: {ex.Message}");
                        }
                        continue;
                    }

                    try
                    {
                        ModifierData? created = CreateModifierData((ModifierData.Modifier)type, enemy, targetValue);
                        if (created != null)
                        {
                            enemy.AddModifier(created);
                            changed = true;
                        }
                    }
                    catch (Exception ex)
                    {
                        MelonLogger.Warning($"[SafeGameApi] GetModifierData/AddModifier type={type} failed: {ex.Message}");
                    }
                }

                if (changed)
                {
                    try { enemy.RefreshModifierVisuals(); }
                    catch (Exception ex) { MelonLogger.Warning($"[SafeGameApi] RefreshModifierVisuals failed: {ex.Message}"); }
                }
                return changed;
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] SyncEnemyModifiers failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>非远端写回上下文下给敌人施加真实 Modifier，用于调试命令触发原生 Hook。</summary>
    public static bool ApplyEnemyModifierLocal(Enemy? enemy, int modifierType, int value)
    {
        if (enemy == null || modifierType <= 0 || value <= 0) return false;
        try
        {
            if (!Enum.IsDefined(typeof(ModifierData.Modifier), modifierType)) return false;
            ModifierData? modifier = CreateModifierData((ModifierData.Modifier)modifierType, enemy, value);
            if (modifier == null)
            {
                MelonLogger.Warning($"[SafeGameApi] CreateModifierData returned null for type={modifierType}");
                return false;
            }
            enemy.AddModifier(modifier);
            try { enemy.RefreshModifierVisuals(); }
            catch (Exception ex) { MelonLogger.Warning($"[SafeGameApi] RefreshModifierVisuals failed: {ex.Message}"); }
            return true;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] ApplyEnemyModifierLocal failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 通用 Modifier 实例构造器：优先走原生 ModifierExt.GetModifierData；
    /// 对未纳入该扩展方法的类型（如 Poison 等）按子类构造器与基类兜底创建。
    /// </summary>
    public static ModifierData? CreateModifierData(ModifierData.Modifier modType, Entity owner, int value)
    {
        if (modType == ModifierData.Modifier.None || owner == null) return null;

        try
        {
            ModifierData? viaExt = ModifierExt.GetModifierData(modType, owner, value);
            if (viaExt != null) return viaExt;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] ModifierExt.GetModifierData({modType}) failed: {ex.Message}");
        }

        if (modType == ModifierData.Modifier.Poison)
        {
            try { return new PoisonModifierData(owner, value); }
            catch (Exception ex) { MelonLogger.Warning($"[SafeGameApi] PoisonModifierData ctor failed: {ex.Message}"); }
        }

        try
        {
            string name = modType.ToString();
            var asm = typeof(ModifierData).Assembly;
            Type? subType = asm.GetType($"Il2Cpp.{name}ModifierData") ?? asm.GetType($"Il2Cpp.{name}Modifier");
            if (subType != null && typeof(ModifierData).IsAssignableFrom(subType))
            {
                var ctorEntityInt = subType.GetConstructor(new[] { typeof(Entity), typeof(int) });
                if (ctorEntityInt != null)
                    return ctorEntityInt.Invoke(new object[] { owner, value }) as ModifierData;
                var ctorInt = subType.GetConstructor(new[] { typeof(int) });
                if (ctorInt != null)
                {
                    if (ctorInt.Invoke(new object[] { value }) is ModifierData createdInt)
                    {
                        try { createdInt.owner = owner; } catch { }
                        return createdInt;
                    }
                }
                var ctorDefault = subType.GetConstructor(Type.EmptyTypes);
                if (ctorDefault != null && ctorDefault.Invoke(null) is ModifierData createdDef)
                {
                    try { createdDef.owner = owner; createdDef.SetValue(value); } catch { }
                    return createdDef;
                }
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] reflection modifier ctor for {modType} failed: {ex.Message}");
        }

        try
        {
            var fallback = new ModifierData(modType, value);
            try { fallback.owner = owner; } catch { }
            return fallback;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] fallback ModifierData({modType}) failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>调用原生 ChangeBlockValue 触发 Hook 路径，用于调试命令模拟本地格挡变化。</summary>
    public static bool ApplyEnemyBlockLocal(Enemy? enemy, int newBlock)
    {
        if (enemy == null) return false;
        try
        {
            enemy.ChangeBlockValue(Math.Max(0, newBlock));
            return true;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] ApplyEnemyBlockLocal failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>按名称调用 BattleInfo.SpawnSummonEnemy 并返回新生成的 Enemy 实体。</summary>
    public static Enemy? SpawnSummonEnemy(BattleSystem? bs, string enemyName, bool suppressEvents = true)
    {
        if (bs == null || string.IsNullOrWhiteSpace(enemyName)) return null;
        try
        {
            if (!Enum.TryParse(enemyName.Trim(), true, out Enemy.Name parsed)) return null;
            if (!Enum.IsDefined(typeof(Enemy.Name), parsed)) return null;

            BattleInfo battleInfo = bs.battleInfo;
            if (battleInfo == null) return null;

            var beforePointers = new HashSet<IntPtr>();
            Il2CppCollections.List<Enemy> rawBefore = battleInfo.CurrentActiveEnemies;
            int beforeCount = 0;
            if (rawBefore != null)
            {
                beforeCount = rawBefore.Count;
                for (int i = 0; i < rawBefore.Count; i++)
                {
                    Enemy existing = rawBefore[i];
                    if (existing == null) continue;
                    try
                    {
                        IntPtr pointer = existing.Pointer;
                        if (pointer != IntPtr.Zero) beforePointers.Add(pointer);
                    }
                    catch
                    {
                        // 忽略单个旧实体指针读取异常
                    }
                }
            }

            Action invokeSpawn = () =>
            {
                battleInfo.SpawnSummonEnemy(parsed);
                if (FindNewEnemy(battleInfo, beforePointers) == null)
                {
                    MelonLogger.Msg($"[SafeGameApi] SpawnSummonEnemy({parsed}) added no enemy, trying SpawnEnemy({parsed})");
                    battleInfo.SpawnEnemy(parsed);
                }
                if (FindNewEnemy(battleInfo, beforePointers) == null)
                {
                    int targetSlots = Math.Max(beforeCount + 1, 2);
                    var slotEnemies = new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<Enemy.Name>(targetSlots);
                    for (int i = 0; i < targetSlots; i++) slotEnemies[i] = parsed;
                    var expandedMob = new ActiveMob(slotEnemies);
                    MelonLogger.Msg($"[SafeGameApi] trying SpawnEnemy({parsed}, expandedMob[{targetSlots}], isSummon=true)");
                    battleInfo.SpawnEnemy(parsed, expandedMob, true);
                }
            };

            if (suppressEvents)
            {
                using (SyncGuard.ApplyingRemote())
                {
                    invokeSpawn();
                }
            }
            else
            {
                invokeSpawn();
            }

            Enemy? spawned = FindNewEnemy(battleInfo, beforePointers);
            if (spawned != null) return spawned;

            Il2CppCollections.List<Enemy> rawAfter = battleInfo.CurrentActiveEnemies;
            if (rawAfter == null) return null;
            if (rawAfter.Count > beforeCount)
                return rawAfter[rawAfter.Count - 1];
            return null;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] SpawnSummonEnemy failed: {ex.Message}");
            return null;
        }
    }

    private static Enemy? FindNewEnemy(BattleInfo battleInfo, HashSet<IntPtr> beforePointers)
    {
        Il2CppCollections.List<Enemy> rawAfter = battleInfo.CurrentActiveEnemies;
        if (rawAfter == null) return null;
        for (int i = 0; i < rawAfter.Count; i++)
        {
            Enemy candidate = rawAfter[i];
            if (candidate == null) continue;
            try
            {
                IntPtr pointer = candidate.Pointer;
                if (pointer != IntPtr.Zero && !beforePointers.Contains(pointer))
                    return candidate;
            }
            catch
            {
                // 指针读取异常时继续扫描后续实体
            }
        }
        return null;
    }

    /// <summary>优先读取战斗内 Player，其次 battleInfo.player。</summary>
    public static Player? FindActivePlayer(BattleSystem? bs)
    {
        if (bs == null) return null;
        try
        {
            Player player = bs.Player;
            if (player != null) return player;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] read bs.Player failed: {ex.Message}");
        }
        try
        {
            BattleInfo info = bs.battleInfo;
            if (info != null)
            {
                Player player = info.player;
                if (player != null) return player;
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] read battleInfo.player failed: {ex.Message}");
        }
        return null;
    }

    /// <summary>读取玩家当前血量/上限/格挡；战斗外回退读取 RunInfo.CurrentRun.PlayerEntity。</summary>
    public static (int CurrentHp, int MaxHp, int CurrentBlock) GetPlayerHealth(BattleSystem? bs)
    {
        try
        {
            Player? player = FindActivePlayer(bs);
            if (player != null)
            {
                int hp = Math.Max(0, player.CurrentHealth);
                int maxHp = Math.Max(0, player.MaxHealth);
                int block = Math.Max(0, player.CurrentBlock);
                return (hp, maxHp, block);
            }

            ActiveEntity? entity = null;
            try { entity = RunInfo.CurrentRun?.PlayerEntity; }
            catch { }
            if (entity != null)
            {
                return (
                    Math.Max(0, entity.CurrentHealth),
                    Math.Max(0, entity.MaxHealth),
                    Math.Max(0, entity.CurrentBlock));
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] GetPlayerHealth failed: {ex.Message}");
        }
        return (0, 0, 0);
    }

    /// <summary>在远端写回保护作用域内设置玩家血量并同步到 RunInfo.CurrentRun.PlayerEntity 持久化。</summary>
    public static bool SetPlayerHealth(BattleSystem? bs, int newHp)
    {
        try
        {
            using (SyncGuard.ApplyingRemote())
            {
                Player? player = FindActivePlayer(bs);
                ActiveEntity? runEntity = null;
                try { runEntity = RunInfo.CurrentRun?.PlayerEntity; }
                catch { }

                int maxHp = 0;
                if (player != null)
                {
                    try { maxHp = player.MaxHealth; }
                    catch { }
                }
                if (maxHp <= 0 && runEntity != null)
                {
                    try { maxHp = runEntity.MaxHealth; }
                    catch { }
                }
                if (maxHp <= 0) maxHp = Math.Max(1, newHp);
                int clamped = Math.Max(0, Math.Min(newHp, maxHp));

                bool updated = false;
                if (player != null)
                {
                    try
                    {
                        ActiveEntity? activeData = player.ActiveData;
                        if (activeData != null && activeData.CurrentHealth != clamped)
                            activeData.ChangeCurrentHealth(clamped);
                    }
                    catch (Exception ex)
                    {
                        MelonLogger.Warning($"[SafeGameApi] update Player.ActiveData failed: {ex.Message}");
                    }
                    try
                    {
                        if (player.CurrentHealth != clamped)
                            player.ChangeCurrentHealth(clamped);
                    }
                    catch (Exception ex)
                    {
                        MelonLogger.Warning($"[SafeGameApi] ChangeCurrentHealth failed: {ex.Message}");
                    }
                    try { player.ForceHealthRefresh(); }
                    catch (Exception ex) { MelonLogger.Warning($"[SafeGameApi] player ForceHealthRefresh failed: {ex.Message}"); }
                    updated = true;
                }

                if (runEntity != null)
                {
                    try
                    {
                        if (runEntity.CurrentHealth != clamped)
                            runEntity.ChangeCurrentHealth(clamped);
                    }
                    catch (Exception ex)
                    {
                        MelonLogger.Warning($"[SafeGameApi] update RunInfo PlayerEntity failed: {ex.Message}");
                    }
                    updated = true;
                }

                return updated;
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] SetPlayerHealth failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>重连恢复时同步本地玩家最大生命、当前生命与格挡，避免 MaxHp 不同导致血量 clamp 失真。</summary>
    public static bool ApplyPlayerRejoinSnapshot(BattleSystem? bs, int maxHp, int hp, int block)
    {
        try
        {
            using (SyncGuard.ApplyingRemote())
            {
                Player? player = FindActivePlayer(bs);
                ActiveEntity? runEntity = null;
                try { runEntity = RunInfo.CurrentRun?.PlayerEntity; } catch { }
                int safeMax = Math.Max(0, maxHp);
                if (safeMax > 0)
                {
                    if (player != null)
                    {
                        try
                        {
                            if (player.MaxHealth != safeMax)
                                player.ChangeMaxHealth(safeMax);
                        }
                        catch (Exception ex) { MelonLogger.Warning($"[SafeGameApi] ChangeMaxHealth failed: {ex.Message}"); }
                    }
                    if (runEntity != null)
                    {
                        try
                        {
                            if (runEntity.MaxHealth != safeMax)
                                runEntity.ChangeMaxHealth(safeMax);
                        }
                        catch { }
                    }
                }
                int targetHp = safeMax > 0 ? Math.Min(hp, safeMax) : hp;
                bool hpOk = SetPlayerHealth(bs, targetHp);
                bool blockOk = SetPlayerBlock(bs, player, Math.Max(0, block));
                return hpOk || blockOk;
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] ApplyPlayerRejoinSnapshot failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>将已死亡敌人从 BattleInfo 活跃列表移除并释放敌方站位，避免下一场战斗无空位生成敌人。</summary>
    public static bool RemoveEnemyFromBattle(BattleSystem? bs, Enemy? enemy)
    {
        if (bs == null || enemy == null) return false;
        try
        {
            using (SyncGuard.ApplyingRemote())
            {
                BattleInfo? info = bs.battleInfo;
                if (info == null) return false;
                info.RemoveEnemyFromBattle(enemy);
                return true;
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] RemoveEnemyFromBattle failed: {ex.Message}");
            return false;
        }
    }

    public static bool KillEnemyAuthoritatively(Enemy? enemy)
    {
        if (enemy == null) return false;
        try
        {
            using (SyncGuard.ApplyingRemote())
            {
                if (enemy.IsDead) return true;
                DeathInfo deathInfo = DeathInfo.InstaDeath(enemy);
                enemy.Death(deathInfo);
                return true;
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] KillEnemyAuthoritatively failed: {ex.Message}");
            return false;
        }
    }

    public static PlayerSkinData.Name GetDefaultSkinForCharacter(Player.CharacterName character)
    {
        return character switch
        {
            Player.CharacterName.Cinder => PlayerSkinData.Name.CinderDefault,
            Player.CharacterName.Lisver => PlayerSkinData.Name.LisverDefault,
            Player.CharacterName.Nera => PlayerSkinData.Name.NeraDefault,
            Player.CharacterName.Mango => PlayerSkinData.Name.MangoDefault,
            _ => PlayerSkinData.Name.CinderDefault,
        };
    }

    public static List<RelicData.Title> ReadSelectedInitialRelics(Player.CharacterName character)
    {
        var result = new List<RelicData.Title>();
        try
        {
            SelectableCharacter[] chars = UnityEngine.Object.FindObjectsOfType<SelectableCharacter>();
            if (chars == null) return result;
            foreach (SelectableCharacter sc in chars)
            {
                if (sc == null || sc.Pointer == IntPtr.Zero) continue;
                try
                {
                    if (sc.CharacterName != character) continue;
                    if (sc.HasInitialRelics)
                    {
                        RelicData.Title title = sc.SelectedInitialRelic;
                        if (title != RelicData.Title.Empty) result.Add(title);
                    }
                    break;
                }
                catch { }
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] ReadSelectedInitialRelics failed: {ex.Message}");
        }
        return result;
    }

    public static bool StartRunProgrammatically(Player.CharacterName character, Difficulty.Level difficulty, bool skipTransition = true, IReadOnlyList<RelicData.Title>? initialRelics = null)
    {
        try
        {
            GameManager gm = GameManager.Instance;
            if (gm == null) return false;
            var relics = new Il2CppCollections.List<RelicData.Title>();
            if (initialRelics != null)
            {
                foreach (RelicData.Title relic in initialRelics)
                    relics.Add(relic);
            }
            var newRunData = new RunInfo.NewRunData(
                character,
                GetDefaultSkinForCharacter(character),
                Companion.Name.None,
                relics,
                difficulty,
                RunInfo.NewRunData.TutorialMode.ForceTutorialInactive);
            gm.StartRun(newRunData, null, !skipTransition);
            return true;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] StartRunProgrammatically failed: {ex.Message}");
            return false;
        }
    }

    // ---------------------------------------------------------------------
    // Phase 3: 地图查询、正常节点收尾与 Run 进度读取（全部主线程安全访问）
    // ---------------------------------------------------------------------

    public static Map? FindMap()
    {
        try
        {
            Map? instance = Map.Instance;
            if (instance != null && instance.Pointer != IntPtr.Zero && instance.gameObject != null)
                return instance;
            Map? found = UnityEngine.Object.FindObjectOfType<Map>();
            if (found != null && found.Pointer != IntPtr.Zero && found.gameObject != null)
                return found;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] FindMap failed: {ex.Message}");
        }
        return null;
    }

    public static MapStatusSnapshot ReadMapStatus()
    {
        string gameState = string.Empty;
        try
        {
            GameManager? gm = GameManager.Instance;
            if (gm != null) gameState = gm.GetCurrentGameState().ToString();
        }
        catch { }

        Map? map = FindMap();
        string mapState = "None";
        if (map != null)
        {
            try { mapState = map.CurrentMapState.ToString(); }
            catch { mapState = "Unknown"; }
        }

        (int areaIndex, string areaTitle) = ReadAreaInfo(map);
        bool waitingToChooseNextPath = false;
        if (map != null)
        {
            try { waitingToChooseNextPath = map.WaitingToChooseNextPath; } catch { }
        }
        int currentX = 0;
        int currentY = 0;
        string currentTileType = string.Empty;
        if (map != null)
        {
            try
            {
                VisualMapTile? current = map.CurrentPlayerTile;
                ActiveMapTile? active = current?.activeTile;
                if (active != null)
                {
                    Vector2Int coord = active.CoordVector;
                    currentX = coord.x;
                    currentY = coord.y;
                    try { currentTileType = active.TileType.ToString(); } catch { }
                }
            }
            catch { }
        }

        var nextTiles = new List<MapTileSummary>();
        var seen = new HashSet<(int X, int Y)>();
        if (map != null)
        {
            try
            {
                Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<VisualMapTile>? targets = map.CurrentMoveTargetTiles();
                if (targets != null)
                {
                    for (int i = 0; i < targets.Length; i++)
                    {
                        AppendMapTileSummary(nextTiles, seen, targets[i]);
                    }
                }
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[SafeGameApi] CurrentMoveTargetTiles failed: {ex.Message}");
            }

            if (nextTiles.Count == 0)
            {
                try
                {
                    Il2CppCollections.List<VisualMapTile>? all = map.allVisualTiles;
                    if (all != null)
                    {
                        for (int i = 0; i < all.Count; i++)
                        {
                            VisualMapTile? visual = all[i];
                            if (visual == null) continue;
                            bool isTarget = false;
                            try { isTarget = map.IsThisTileCurrentMoveTarget(visual); } catch { }
                            if (isTarget) AppendMapTileSummary(nextTiles, seen, visual);
                        }
                    }
                }
                catch (Exception ex)
                {
                    MelonLogger.Warning($"[SafeGameApi] scan move targets failed: {ex.Message}");
                }
            }
        }

        var tileCounts = new Dictionary<string, int>();
        var allTiles = new List<MapTileSummary>();
        var seenAll = new HashSet<(int X, int Y)>();
        if (map != null)
        {
            try
            {
                Il2CppCollections.List<VisualMapTile>? all = map.allVisualTiles;
                if (all != null)
                {
                    for (int i = 0; i < all.Count; i++)
                    {
                        VisualMapTile? visual = all[i];
                        ActiveMapTile? active = visual?.activeTile;
                        if (active == null) continue;
                        string type;
                        try { type = active.TileType.ToString(); } catch { type = "Unknown"; }
                        tileCounts[type] = tileCounts.TryGetValue(type, out int count) ? count + 1 : 1;
                        AppendMapTileSummary(allTiles, seenAll, visual);
                    }
                }
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[SafeGameApi] count map tile types failed: {ex.Message}");
            }
        }

        return new MapStatusSnapshot(
            gameState,
            mapState,
            areaIndex,
            areaTitle,
            currentX,
            currentY,
            currentTileType,
            waitingToChooseNextPath,
            nextTiles,
            allTiles,
            tileCounts);
    }

    public static bool TryClickMapTileByCoord(int x, int y, out string tileType, out string error)
    {
        tileType = "Unknown";
        error = string.Empty;
        try
        {
            Map? map = FindMap();
            if (map == null) { error = "map_missing"; return false; }

            string mapState = map.CurrentMapState.ToString();
            bool selectableState = string.Equals(mapState, "SelectTile", StringComparison.OrdinalIgnoreCase)
                || string.Equals(mapState, "MovePlayer", StringComparison.OrdinalIgnoreCase)
                || map.WaitingToChooseNextPath;
            if (!selectableState)
            {
                error = $"map_not_select_tile:{mapState}";
                return false;
            }

            VisualMapTile? target = null;
            Il2CppCollections.List<VisualMapTile>? all = map.allVisualTiles;
            if (all != null)
            {
                for (int i = 0; i < all.Count; i++)
                {
                    VisualMapTile? visual = all[i];
                    ActiveMapTile? active = visual?.activeTile;
                    if (active == null) continue;
                    try
                    {
                        Vector2Int coord = active.CoordVector;
                        if (coord.x == x && coord.y == y)
                        {
                            target = visual;
                            try { tileType = active.TileType.ToString(); } catch { }
                            break;
                        }
                    }
                    catch { }
                }
            }
            if (target == null) { error = "tile_not_found"; return false; }

            bool selectable = false;
            try { selectable = map.IsThisTileCurrentMoveTarget(target); } catch { selectable = false; }
            if (!selectable)
            {
                try { selectable = target.isClickable; } catch { selectable = false; }
            }
            if (!selectable) { error = "tile_not_selectable"; return false; }

            map.ClickOnMapTile(target);
            return true;
        }
        catch (Exception ex)
        {
            error = $"click_map_tile_exception:{ex.Message}";
            MelonLogger.Warning($"[SafeGameApi] TryClickMapTileByCoord failed: {ex.Message}");
            return false;
        }
    }

    public static bool TryFinishCurrentBattleReward(out string error)
    {
        error = string.Empty;
        try
        {
            BattleSystem? bs = FindBattleSystem();
            if (bs == null) { error = "battle_system_missing"; return false; }
            BattleSystem.TurnState state = bs.CurrentTurnState;
            // 仅在 SelectReward 奖励选择态推进；DefeatedAllEnemies/WinBattle 阶段原生流程尚未展开，
            // 提前调用 RewardsUI.EndRewards 会打断战斗收尾并引发异常重开。
            if (state == BattleSystem.TurnState.SelectReward)
            {
                // 优先驱动原生奖励选择/骰子选择器，让游戏正常触发 BattleSystem.EndRewardSelection 屏障点
                DiceSelector? diceSelector = UnityEngine.Object.FindObjectOfType<DiceSelector>();
                if (diceSelector != null && diceSelector.Pointer != IntPtr.Zero && diceSelector.gameObject != null
                    && diceSelector.gameObject.activeInHierarchy)
                {
                    bool canPress = false;
                    try { canPress = diceSelector.CanPressDice; } catch { }
                    Il2CppCollections.List<ObtainableDice>? obtainable = null;
                    try { obtainable = diceSelector.currentObtainableDices; } catch { }
                    if (canPress && obtainable != null && obtainable.Count > 0)
                    {
                        ObtainableDice? first = obtainable[0];
                        if (first != null && first.Pointer != IntPtr.Zero)
                        {
                            diceSelector.PressObtainableDice(first);
                            return true;
                        }
                    }
                    bool isShown = false;
                    try { isShown = diceSelector.isShown; } catch { }
                    if (isShown)
                    {
                        diceSelector.Complete(true);
                        return true;
                    }
                }

                RewardsUI? rewards = UnityEngine.Object.FindObjectOfType<RewardsUI>();
                if (rewards != null && rewards.Pointer != IntPtr.Zero && rewards.gameObject != null)
                {
                    rewards.EndRewards();
                    return true;
                }
                bs.EndRewardSelection();
                return true;
            }
            error = $"not_in_battle_reward_state:{state}";
            return false;
        }
        catch (Exception ex)
        {
            error = $"finish_battle_reward_exception:{ex.Message}";
            MelonLogger.Warning($"[SafeGameApi] TryFinishCurrentBattleReward failed: {ex.Message}");
            return false;
        }
    }

    public static bool ReplayNodeFinish(string nodeType, out string error)
    {
        error = string.Empty;
        try
        {
            switch (nodeType)
            {
                case "BattleReward":
                {
                    BattleSystem? bs = FindBattleSystem();
                    if (bs == null) { error = "battle_system_missing"; return false; }
                    bs.EndRewardSelection();
                    return true;
                }
                case "Shop":
                {
                    GameManager? gm = GameManager.Instance;
                    if (gm == null) { error = "game_manager_missing"; return false; }
                    gm.FinishShop();
                    return true;
                }
                case "Event":
                {
                    GameManager? gm = GameManager.Instance;
                    if (gm == null) { error = "game_manager_missing"; return false; }
                    gm.FinishEvent();
                    return true;
                }
                case "Loot":
                case "Improve":
                case "Discard":
                case "Rest":
                case "Alchemy":
                case "Dungeon":
                {
                    GameManager? gm = GameManager.Instance;
                    if (gm == null) { error = "game_manager_missing"; return false; }
                    gm.FinishLoot();
                    return true;
                }
                case "TileAction":
                {
                    Map? map = FindMap();
                    if (map == null) { error = "map_missing"; return false; }
                    map.FinishTileAction();
                    return true;
                }
                case "AreaFinish":
                {
                    Map? map = FindMap();
                    if (map == null) { error = "map_missing"; return false; }
                    map.FinishArea();
                    return true;
                }
                default:
                    error = $"unknown_node_type:{nodeType}";
                    return false;
            }
        }
        catch (Exception ex)
        {
            error = $"replay_node_finish_exception:{ex.Message}";
            MelonLogger.Warning($"[SafeGameApi] ReplayNodeFinish({nodeType}) failed: {ex.Message}");
            return false;
        }
    }

    public static bool TryFinishCurrentShop(out string error)
    {
        error = string.Empty;
        try
        {
            GameManager? gm = GameManager.Instance;
            if (gm != null)
            {
                try
                {
                    if (gm.GetCurrentGameState() != GameManager.GameState.ShopFloor)
                    {
                        error = "not_in_shop_floor";
                        return false;
                    }
                }
                catch { }
                // 直接走 GameManager.FinishShop 原生收尾入口，与 Shop 节点屏障及 ReplayNodeFinish 保持同一路径
                gm.FinishShop();
                return true;
            }
            ShopController? shop = UnityEngine.Object.FindObjectOfType<ShopController>();
            if (shop != null && shop.Pointer != IntPtr.Zero && shop.gameObject != null)
            {
                shop.EndsShop();
                return true;
            }
            error = "shop_controller_missing";
            return false;
        }
        catch (Exception ex)
        {
            error = $"finish_shop_exception:{ex.Message}";
            MelonLogger.Warning($"[SafeGameApi] TryFinishCurrentShop failed: {ex.Message}");
            return false;
        }
    }

    public static bool TryFinishCurrentEvent(int optionIndex, out string error)
    {
        return TryFinishCurrentEvent(optionIndex, out error, out _);
    }

    public static bool TryFinishCurrentEvent(int optionIndex, out string error, out bool continuing)
    {
        error = string.Empty;
        continuing = false;
        try
        {
            EventsUI? ui = UnityEngine.Object.FindObjectOfType<EventsUI>();
            if (ui != null && ui.Pointer != IntPtr.Zero && ui.gameObject != null && ui.IsOpen)
            {
                Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<EventOptionUI>? options = ui.ActiveEventOptions;
                if (options != null && options.Length > 0)
                {
                    int index = optionIndex >= 0 && optionIndex < options.Length ? optionIndex : 0;
                    EventOptionUI? option = options[index];
                    if (option != null && option.Pointer != IntPtr.Zero)
                    {
                        // 需要投骰交互的事件（如 Bridge 事件）无法由单次按钮点击推进，
                        // 直接走原生 FinishEvent 入口以便命中 Coop 节点屏障并保持双端一致。
                        bool shouldRoll = false;
                        try { shouldRoll = option.ShouldRollDice; } catch { shouldRoll = false; }
                        if (shouldRoll)
                        {
                            GameManager? gmEvent = GameManager.Instance;
                            if (gmEvent != null)
                            {
                                gmEvent.FinishEvent();
                                continuing = true;
                                return true;
                            }
                        }
                        // 已进入结果页时优先点继续，进入下一步事件文本或收尾
                        bool pressedContinue = false;
                        try { pressedContinue = option.PressedContinue; } catch { }
                        if (pressedContinue)
                        {
                            option.OnClickContinueButtonEvent();
                            continuing = true;
                            return true;
                        }
                        option.OnClickEvent();
                        continuing = true;
                        return true;
                    }
                }
            }

            GameManager? gm = GameManager.Instance;
            if (gm != null)
            {
                try
                {
                    if (gm.GetCurrentGameState() != GameManager.GameState.EventFloor)
                    {
                        error = "not_in_event_floor";
                        return false;
                    }
                }
                catch { }
            }
            EventController? controller = UnityEngine.Object.FindObjectOfType<EventController>();
            if (controller != null && controller.Pointer != IntPtr.Zero)
            {
                controller.FinishEvent();
                return true;
            }

            if (gm != null)
            {
                gm.FinishEvent();
                return true;
            }

            error = "event_ui_missing";
            return false;
        }
        catch (Exception ex)
        {
            error = $"finish_event_exception:{ex.Message}";
            MelonLogger.Warning($"[SafeGameApi] TryFinishCurrentEvent failed: {ex.Message}");
            return false;
        }
    }

    public static bool TryFinishCurrentArea(out string error)
    {
        error = string.Empty;
        try
        {
            Map? map = FindMap();
            if (map == null) { error = "map_missing"; return false; }
            map.FinishArea();
            return true;
        }
        catch (Exception ex)
        {
            error = $"finish_area_exception:{ex.Message}";
            MelonLogger.Warning($"[SafeGameApi] TryFinishCurrentArea failed: {ex.Message}");
            return false;
        }
    }

    public static bool TryFinishCurrentLoot(out string error)
    {
        error = string.Empty;
        try
        {
            GameManager? gmState = GameManager.Instance;
            if (gmState != null)
            {
                try
                {
                    if (gmState.GetCurrentGameState() != GameManager.GameState.LootFloor)
                    {
                        error = "not_in_loot_floor";
                        return false;
                    }
                }
                catch { }
            }
            RewardsUI? rewards = UnityEngine.Object.FindObjectOfType<RewardsUI>();
            if (rewards != null && rewards.Pointer != IntPtr.Zero && rewards.gameObject != null)
            {
                bool canSkip = false;
                try { canSkip = rewards.canSkipRewards || rewards.canPressSkipButton; } catch { }
                if (canSkip)
                {
                    rewards.EditorOnPressSkip();
                    return true;
                }
                rewards.EndRewards();
                return true;
            }

            GameManager? gm = GameManager.Instance;
            if (gm != null)
            {
                if (gm.GetCurrentGameState() == GameManager.GameState.LootFloor)
                {
                    gm.FinishLoot();
                    return true;
                }
                Map? map = FindMap();
                if (map != null)
                {
                    map.FinishTileAction();
                    return true;
                }
            }
            error = "loot_ui_missing";
            return false;
        }
        catch (Exception ex)
        {
            error = $"finish_loot_exception:{ex.Message}";
            MelonLogger.Warning($"[SafeGameApi] TryFinishCurrentLoot failed: {ex.Message}");
            return false;
        }
    }

    public static RunProgressInfo ReadRunProgress()
    {
        string gameState = string.Empty;
        try
        {
            GameManager? gm = GameManager.Instance;
            if (gm != null) gameState = gm.GetCurrentGameState().ToString();
        }
        catch { }

        Map? map = FindMap();
        string mapState = "None";
        if (map != null)
        {
            try { mapState = map.CurrentMapState.ToString(); }
            catch { mapState = "Unknown"; }
        }
        (int areaIndex, string areaTitle) = ReadAreaInfo(map);

        string character = string.Empty;
        int battlesWon = 0;
        int gold = 0;
        try
        {
            CurrentRunData? run = RunInfo.CurrentRun;
            if (run != null)
            {
                try { character = run.playerName.ToString(); } catch { }
                try { gold = run.currencyAmount; } catch { }
                try { battlesWon = run.Stats != null ? run.Stats.BattlesWon : 0; } catch { }
            }
        }
        catch { }

        (int hp, int maxHp, int _) = GetPlayerHealth(FindBattleSystem());
        return new RunProgressInfo(gameState, mapState, areaIndex, areaTitle, character, battlesWon, gold, hp, maxHp);
    }

    private static (int Index, string Title) ReadAreaInfo(Map? map)
    {
        int areaIndex = 0;
        string areaTitle = string.Empty;
        try
        {
            RunInfo.MapAreas? areas = RunInfo.CurrentRun?.Areas;
            if (areas != null)
            {
                // 优先使用 Position 枚举值（Area1=1、Area2=2），避免列表下标 0 与展示区域号错位
                try { areaIndex = (int)areas.CurrentAreaPosition; }
                catch { areaIndex = 0; }
                if (areaIndex <= 0)
                {
                    try { areaIndex = areas.CurrentAreaPositionIndex; }
                    catch { areaIndex = 0; }
                }
                try
                {
                    MapAreaData? current = areas.CurrentMapArea;
                    if (current != null) areaTitle = current.title.ToString();
                }
                catch { }
            }
        }
        catch { }
        if (string.IsNullOrEmpty(areaTitle) && map != null)
        {
            try
            {
                MapAreaData? area = map.CurrentAreaData;
                if (area != null) areaTitle = area.title.ToString();
            }
            catch { }
        }
        if (string.IsNullOrEmpty(areaTitle)) areaTitle = "Unknown";
        return (areaIndex, areaTitle);
    }

    private static void AppendMapTileSummary(
        List<MapTileSummary> result,
        HashSet<(int X, int Y)> seen,
        VisualMapTile? visual)
    {
        if (visual == null) return;
        ActiveMapTile? active = visual.activeTile;
        if (active == null) return;
        try
        {
            Vector2Int coord = active.CoordVector;
            if (!seen.Add((coord.x, coord.y))) return;
            string type = "Unknown";
            try { type = active.TileType.ToString(); } catch { }
            bool isBoss = false;
            try { isBoss = active.IsBattleBoss(out _) || active.IsEliteBattleBoss(out _); } catch { }
            bool isElite = false;
            try { isElite = active.TileType == MapBaseTileData.Type.EliteBattle; }
            catch { isElite = string.Equals(type, "EliteBattle", StringComparison.OrdinalIgnoreCase); }
            bool isRequired = false;
            try { isRequired = active.IsRequired; } catch { }
            List<(int X, int Y)>? nextCoords = null;
            try
            {
                Il2CppCollections.List<Vector2Int>? rawNext = active.NextTilesCoords;
                if (rawNext != null)
                {
                    nextCoords = new List<(int X, int Y)>();
                    for (int i = 0; i < rawNext.Count; i++)
                    {
                        Vector2Int nc = rawNext[i];
                        nextCoords.Add((nc.x, nc.y));
                    }
                }
            }
            catch { }
            result.Add(new MapTileSummary(coord.x, coord.y, type, isBoss, isElite, isRequired, nextCoords));
        }
        catch { }
    }

    public static int GetAvailableCharacterCount()
    {
        try
        {
            CharacterSelection? selection = UnityEngine.Object.FindObjectOfType<CharacterSelection>();
            if (selection != null) return selection.GetNumberOfAvailableCharacters();
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] GetAvailableCharacterCount failed: {ex.Message}");
        }
        return 0;
    }

    private static List<ModifierData> SnapshotModifiers(Enemy enemy)
    {
        var result = new List<ModifierData>();
        try
        {
            Il2CppCollections.List<ModifierData>? raw = enemy.modifiers;
            if (raw == null) return result;
            for (int i = 0; i < raw.Count; i++)
            {
                ModifierData? modifier = raw[i];
                if (modifier != null) result.Add(modifier);
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] SnapshotModifiers failed: {ex.Message}");
        }
        return result;
    }

    private static ModifierData? FindModifierByType(Enemy enemy, int modifierType)
    {
        try
        {
            Il2CppCollections.List<ModifierData>? raw = enemy.modifiers;
            if (raw == null) return null;
            for (int i = 0; i < raw.Count; i++)
            {
                ModifierData? modifier = raw[i];
                if (modifier == null) continue;
                if (SafeReadModifierType(modifier) == modifierType) return modifier;
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] FindModifierByType failed: {ex.Message}");
        }
        return null;
    }

    private static int SafeReadModifierType(ModifierData modifier)
    {
        try { return (int)modifier.type; }
        catch { return 0; }
    }

    private static int SafeReadModifierValue(ModifierData modifier)
    {
        try { return modifier.CurrentValue(); }
        catch
        {
            try { return modifier.value; }
            catch { return 0; }
        }
    }

    private static int SafeReadModifierTurnsLeft(ModifierData modifier)
    {
        try { return modifier.TurnsLeft; }
        catch { return 0; }
    }

    // ---------------------------------------------------------------------
    // Phase 2.5: 赠骰与跨玩家药水支援（全部主线程安全访问，异常只记录不抛出）
    // ---------------------------------------------------------------------

    public static int GetPlayerEnergy(BattleSystem? bs)
    {
        try
        {
            DiceManager? dm = DiceManager.Instance;
            return dm != null ? Math.Max(0, dm.currentEnergy) : 0;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] GetPlayerEnergy failed: {ex.Message}");
            return 0;
        }
    }

    public static List<HandDiceSummary> ReadHandDice(BattleSystem? bs)
    {
        var result = new List<HandDiceSummary>();
        try
        {
            DiceManager? dm = DiceManager.Instance;
            if (dm == null) return result;
            List<GameObjectDice> handDice = GetHandGameObjectDice(dm);
            for (int i = 0; i < handDice.Count; i++)
            {
                GameObjectDice go = handDice[i];
                ActiveDice? ad = GetActiveDiceFromGo(go);
                if (ad == null) continue;
                int faceIndex = SafeGetLastFaceIndex(ad);
                int faceValue = SafeGetFaceValue(ad, faceIndex);
                string diceType = SafeGetFirstTypeName(ad);
                int cost = SafeGetEnergyCost(ad);
                string compressed = SafeGetCompressed(ad);
                List<string> props = SnapshotDiceProperties(ad);
                result.Add(new HandDiceSummary(i, diceType, faceValue, faceIndex, cost, compressed, props));
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] ReadHandDice failed: {ex.Message}");
        }
        return result;
    }

    public static bool TakeHandDiceForGift(
        BattleSystem? bs,
        int handIndex,
        out GiftedDiceSnapshot? snapshot,
        out ActiveDice? takenDice,
        out string error)
    {
        snapshot = null;
        takenDice = null;
        error = string.Empty;
        try
        {
            DiceManager? dm = DiceManager.Instance;
            if (dm == null) { error = "dice_manager_missing"; return false; }
            List<GameObjectDice> handDice = GetHandGameObjectDice(dm);
            if (handIndex < 0 || handIndex >= handDice.Count) { error = "invalid_hand_index"; return false; }

            GameObjectDice go = handDice[handIndex];
            ActiveDice? ad = GetActiveDiceFromGo(go);
            if (ad == null) { error = "active_dice_missing"; return false; }

            // 已从牌堆移除但残留在手牌托盘的幽灵实体不能走原生 DestroyDiceInHand，
            // 否则会触发 ExtraValueUI.RefreshValue 空引用并可能在退还时复制骰子。
            string locBefore = GetDicePileLocation(ad);
            if (string.Equals(locBefore, "none", StringComparison.Ordinal) || string.Equals(locBefore, "missing", StringComparison.Ordinal))
            {
                error = "stale_hand_dice";
                MelonLogger.Warning($"[SafeGameApi] TakeHandDiceForGift rejected ghost hand ptr={ad.Pointer.ToInt64():X} loc={locBefore}");
                return false;
            }

            int energyCost = SafeGetEnergyCost(ad);
            if (dm.currentEnergy < energyCost) { error = "insufficient_energy"; return false; }

            int faceIndex = SafeGetLastFaceIndex(ad);
            int faceValue = SafeGetFaceValue(ad, faceIndex);
            string diceType = SafeGetFirstTypeName(ad);
            string compressed = SafeGetCompressed(ad);
            if (string.IsNullOrWhiteSpace(compressed)) { error = "dice_snapshot_failed"; return false; }

            List<string> props = SnapshotDiceProperties(ad);
            int costRef = energyCost;
            dm.RemoveEnergy(ref costRef);
            try
            {
                if (dm.HasDiceSelected && dm.SelectedDice != null && dm.SelectedDice.Pointer == go.Pointer)
                    go.Unselect();
            }
            catch { }
            string locAfter;
            int handBefore = dm.diceInHand != null ? dm.diceInHand.DiceAmount : -1;
            try
            {
                dm.DestroyDiceInHand(go);
            }
            catch (Exception ex)
            {
                if (energyCost > 0) { try { dm.AddEnergy(energyCost); } catch { } }
                error = $"destroy_hand_dice_exception:{ex.Message}";
                MelonLogger.Warning($"[SafeGameApi] TakeHandDiceForGift DestroyDiceInHand failed ptr={ad.Pointer.ToInt64():X}: {ex.Message}");
                return false;
            }
            locAfter = GetDicePileLocation(ad);
            int handAfter = dm.diceInHand != null ? dm.diceInHand.DiceAmount : -1;
            if (handBefore >= 0 && handAfter != handBefore - 1)
            {
                // 兜底：若原生未扣减手牌，不能发送，否则退还时 AddDiceToHand 会复制一张。
                PurgeGiftedDiceFromAllPiles(ad);
                if (energyCost > 0) { try { dm.AddEnergy(energyCost); } catch { } }
                error = "stale_hand_dice";
                MelonLogger.Warning($"[SafeGameApi] TakeHandDiceForGift stale hand ghost ptr={ad.Pointer.ToInt64():X} loc={locBefore}->{locAfter} hand={handBefore}->{handAfter}");
                return false;
            }
            MelonLogger.Msg($"[SafeGameApi] TakeHandDiceForGift ptr={ad.Pointer.ToInt64():X} loc={locBefore}->{locAfter} hand={handBefore}->{handAfter}");
            // DestroyDiceInHand 会把实体暂存到放逐堆；赠骰在途期间应从赠出方牌堆彻底移出，避免归还时重复
            PurgeGiftedDiceFromAllPiles(ad);

            snapshot = new GiftedDiceSnapshot(compressed, diceType, faceValue, faceIndex, energyCost, props);
            takenDice = ad;
            return true;
        }
        catch (Exception ex)
        {
            error = $"take_hand_dice_exception:{ex.Message}";
            MelonLogger.Warning($"[SafeGameApi] TakeHandDiceForGift failed: {ex.Message}");
            return false;
        }
    }

    public static bool RefundGiftedDiceToHand(BattleSystem? bs, ActiveDice? dice, int energyCost)
    {
        if (dice == null) return false;
        try
        {
            DiceManager? dm = DiceManager.Instance;
            if (dm == null) return false;
            if (energyCost > 0) dm.AddEnergy(energyCost);
            string locBefore = GetDicePileLocation(dice);
            int handBefore = dm.diceInHand != null ? dm.diceInHand.DiceAmount : -1;
            if (ContainsDicePointer(dm.diceInHand, dice.Pointer))
            {
                MelonLogger.Msg($"[SafeGameApi] RefundGiftedDiceToHand skip already-in-hand ptr={dice.Pointer.ToInt64():X} hand={handBefore}");
                return true;
            }
            dm.AddDiceToHand(dice);
            string locAfter = GetDicePileLocation(dice);
            int handAfter = dm.diceInHand != null ? dm.diceInHand.DiceAmount : -1;
            MelonLogger.Msg($"[SafeGameApi] RefundGiftedDiceToHand ptr={dice.Pointer.ToInt64():X} loc={locBefore}->{locAfter} hand={handBefore}->{handAfter}");
            return true;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] RefundGiftedDiceToHand failed: {ex.Message}");
            return false;
        }
    }

    public static bool PlaceGiftedDiceOnBoard(
        BattleSystem? bs,
        string compressedDice,
        int faceIndex,
        int prefX,
        int prefY,
        out BoardSlot? placedSlot,
        out GameObjectDice? placedGo,
        out ActiveDice? placedActive,
        out int actualX,
        out int actualY,
        out string error,
        IReadOnlyList<string>? properties = null)
    {
        placedSlot = null;
        placedGo = null;
        placedActive = null;
        actualX = -1;
        actualY = -1;
        error = string.Empty;
        try
        {
            if (bs == null) { error = "battle_system_missing"; return false; }
            if (string.IsNullOrWhiteSpace(compressedDice)) { error = "compressed_dice_missing"; return false; }
            BattleBoard? board = FindBattleBoard();
            if (board == null) { error = "battle_board_missing"; return false; }
            Player? player = FindActivePlayer(bs);
            if (player == null) { error = "player_missing"; return false; }

            var active = new ActiveDice(compressedDice);
            if (active.faces != null && faceIndex >= 0)
                active.faces.SetFace(faceIndex);
            ApplyDicePropertiesSnapshot(active, properties);

            BoardSlot? slot = null;
            if (prefX >= 0 && prefY >= 0)
            {
                BoardSlot? preferred = board.FindSlotWithThisCoord(new Vector2Int(prefX, prefY));
                if (preferred != null && SafeSlotEmptyAndAvailable(preferred)) slot = preferred;
            }
            if (slot == null)
            {
                BoardSlot? randomSlot = board.GetRandomEmptySlot();
                if (randomSlot != null && SafeSlotEmptyAndAvailable(randomSlot)) slot = randomSlot;
            }
            if (slot == null)
            {
                // GetRandomEmptySlot 在部分棋盘布局返回 null，扫描 boardSlots 兼容所有角色棋盘
                try
                {
                    Il2CppCollections.List<BoardSlot>? slots = board.boardSlots;
                    if (slots != null)
                    {
                        for (int i = 0; i < slots.Count; i++)
                        {
                            BoardSlot candidate = slots[i];
                            if (candidate == null) continue;
                            if (candidate.gameObject == null || !candidate.gameObject.activeInHierarchy) continue;
                            if (SafeSlotEmptyAndAvailable(candidate)) { slot = candidate; break; }
                        }
                    }
                }
                catch (Exception ex)
                {
                    MelonLogger.Warning($"[SafeGameApi] scan board slots failed: {ex.Message}");
                }
            }
            if (slot == null) { error = "board_full"; return false; }

            using (SyncGuard.ApplyingRemote())
            {
                DiceManager? dm = DiceManager.Instance;
                int energyBefore = dm != null ? dm.currentEnergy : 0;
                GameObjectDice? go = board.PlaceDiceOnSlot(
                    active,
                    player,
                    slot,
                    BattleBoard.PlaceDiceContext.System,
                    forceRollAnimation: false);
                // 接收方最高优先级规则：赠骰落盘不消耗接收方能量；部分棋盘仍会经
                // PlaceDiceContext.System 扣费，此处按落盘前快照补回差额。
                if (dm != null && energyBefore > dm.currentEnergy)
                {
                    try { dm.AddEnergy(energyBefore - dm.currentEnergy); } catch { }
                }
                if (go == null)
                {
                    try { go = slot.CurrentPlacedDice; } catch { }
                }
                if (go == null)
                {
                    try { go = slot.currentPlacedDice; } catch { }
                }
                if (go == null)
                {
                    // 落盘调用半成功但无法取得实体引用时回滚，避免接收方残影 + 发送方退骰复制
                    try
                    {
                        GameObjectDice? leftover = null;
                        try { leftover = slot.CurrentPlacedDice; } catch { }
                        if (leftover != null)
                        {
                            bool rollbackRefresh = true;
                            board.DestroyDiceFromBoard(slot, leftover, ref rollbackRefresh);
                        }
                    }
                    catch { }
                    PurgeGiftedDiceFromAllPiles(active);
                    error = "place_dice_failed";
                    return false;
                }

                placedSlot = slot;
                placedGo = go;
                // 原生落盘可能创建/替换 ActiveDice 实例，优先追踪 GameObjectDice 实际持有的实例
                ActiveDice? actualActive = GetActiveDiceFromGo(go);
                placedActive = actualActive ?? active;
                try { actualX = slot.coord.x; actualY = slot.coord.y; }
                catch { actualX = prefX; actualY = prefY; }
                try { slot.HighlightAsGroup(); } catch { }
                return true;
            }
        }
        catch (Exception ex)
        {
            error = $"place_gifted_dice_exception:{ex.Message}";
            MelonLogger.Warning($"[SafeGameApi] PlaceGiftedDiceOnBoard failed: {ex.Message}");
            return false;
        }
    }

    public static bool DestroyGiftedDiceFromBoard(BattleSystem? bs, BoardSlot? slot, GameObjectDice? goDice)
    {
        if (slot == null && goDice == null) return false;
        try
        {
            BattleBoard? board = FindBattleBoard();
            if (board == null) return false;
            if (slot == null && goDice != null)
            {
                try { slot = board.GetSlotThisDiceIsIn(goDice); } catch { }
            }
            if (goDice == null && slot != null)
            {
                try { goDice = slot.CurrentPlacedDice; } catch { }
            }
            if (slot == null || goDice == null) return false;
            // 仅从棋盘槽位移除，不触发原生 DestroyDiceFromBoard 的延迟弃牌/放逐回调，
            // 避免受赠骰子在接收方牌堆留下延迟副本。
            board.RemoveDiceFromSlot(slot, goDice);
            return true;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] DestroyGiftedDiceFromBoard failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 从全部牌堆/手牌/弃牌/棋盘/临时列表中按原生指针移除指定赠骰，防止污染接收方牌库。
    /// includeRunDeck 仅接收方清理时开启，赠出方归还弃牌堆时必须保留 CurrentRunDeck 整局归属。
    /// </summary>
    public static int PurgeGiftedDiceFromAllPiles(ActiveDice? dice, bool includeRunDeck = false)
    {
        if (dice == null || dice.Pointer == IntPtr.Zero) return 0;
        int removed = 0;
        IntPtr targetPointer = dice.Pointer;
        try
        {
            DiceManager? dm = DiceManager.Instance;
            if (dm == null) return 0;
            Il2Cpp.DiceManager.DiceList?[] lists =
            {
                dm.diceInDrawPile,
                dm.diceInHand,
                dm.diceInDiscardPile,
                dm.diceOnBoard,
                dm.diceInExilePile,
                dm.tempDiceInDrawPile,
                dm.tempDiceInHand,
                dm.tempDiceForcedToHandFromSacredMaulRelic,
                dm.tempDiceInDiscardPile,
                dm.tempDiceOnBoard,
                dm.tempDiceInExilePile,
            };
            foreach (Il2Cpp.DiceManager.DiceList? list in lists)
            {
                if (list == null) continue;
                try
                {
                    Il2CppCollections.List<ActiveDice> all = list.AllDice;
                    if (all == null) continue;
                    for (int i = all.Count - 1; i >= 0; i--)
                    {
                        ActiveDice? candidate = all[i];
                        if (candidate == null) continue;
                        if (candidate.Pointer != targetPointer) continue;
                        list.Remove(candidate);
                        removed++;
                    }
                }
                catch (Exception ex)
                {
                    MelonLogger.Warning($"[SafeGameApi] PurgeGiftedDice list failed: {ex.Message}");
                }
            }
            if (includeRunDeck)
            {
                try
                {
                    ActiveDeck? deck = dm.currentRunDeck;
                    Il2CppCollections.List<ActiveDice>? deckDice = deck?.dice;
                    if (deckDice != null)
                    {
                        for (int i = deckDice.Count - 1; i >= 0; i--)
                        {
                            ActiveDice? candidate = deckDice[i];
                            if (candidate == null || candidate.Pointer != targetPointer) continue;
                            deck?.RemoveDice(candidate);
                            removed++;
                        }
                    }
                }
                catch (Exception ex)
                {
                    MelonLogger.Warning($"[SafeGameApi] PurgeGiftedDice run deck failed: {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] PurgeGiftedDiceFromAllPiles failed: {ex.Message}");
        }
        return removed;
    }

    /// <summary>
    /// 受赠骰子留在棋盘打出并进入下一回合后，赠出方将实体归还弃牌堆（而不是多塞回手牌）。
    /// 保留整局 CurrentRunDeck，并尊重临时放逐归属。
    /// </summary>
    public static bool ReturnPlayedGiftedDiceToDiscardPile(ActiveDice? dice)
    {
        if (dice == null || dice.Pointer == IntPtr.Zero) return false;
        try
        {
            DiceManager? dm = DiceManager.Instance;
            if (dm == null) return false;
            IntPtr targetPointer = dice.Pointer;
            bool wasInExile = ContainsDicePointer(dm.tempDiceInExilePile, targetPointer);
            PurgeGiftedDiceFromAllPiles(dice, includeRunDeck: false);
            try
            {
                if (wasInExile)
                    dm.diceInExilePile?.Add(dice);
                else
                    dm.diceInDiscardPile?.Add(dice);
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[SafeGameApi] ReturnPlayedGiftedDice add pile failed: {ex.Message}");
            }
            return true;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] ReturnPlayedGiftedDiceToDiscardPile failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>接收方回合清理兜底：仅移除主牌堆中不属于本地 CurrentRunDeck 且与已知赠骰快照一致的副本。</summary>
    public static int PurgeForeignGiftCopiesFromMainPiles(IReadOnlyCollection<string>? giftCompressed, IReadOnlyCollection<IntPtr>? protectedPointers = null)
    {
        if (giftCompressed == null || giftCompressed.Count == 0) return 0;
        int removed = 0;
        try
        {
            DiceManager? dm = DiceManager.Instance;
            if (dm == null) return 0;
            var targets = new HashSet<string>(StringComparer.Ordinal);
            foreach (string c in giftCompressed)
            {
                if (!string.IsNullOrWhiteSpace(c)) targets.Add(c);
            }
            if (targets.Count == 0) return 0;
            var deckPointers = new HashSet<IntPtr>();
            Il2CppCollections.List<ActiveDice>? deckDice = dm.currentRunDeck?.dice;
            if (deckDice != null)
            {
                for (int i = 0; i < deckDice.Count; i++)
                {
                    ActiveDice? d = deckDice[i];
                    if (d != null && d.Pointer != IntPtr.Zero) deckPointers.Add(d.Pointer);
                }
            }
            if (protectedPointers != null)
            {
                foreach (IntPtr ptr in protectedPointers)
                {
                    if (ptr != IntPtr.Zero) deckPointers.Add(ptr);
                }
            }
            Il2Cpp.DiceManager.DiceList?[] lists =
            {
                dm.diceInDrawPile,
                dm.diceInHand,
                dm.diceInDiscardPile,
                dm.diceOnBoard,
                dm.diceInExilePile,
            };
            foreach (Il2Cpp.DiceManager.DiceList? list in lists)
            {
                if (list == null) continue;
                try
                {
                    Il2CppCollections.List<ActiveDice> all = list.AllDice;
                    if (all == null) continue;
                    for (int i = all.Count - 1; i >= 0; i--)
                    {
                        ActiveDice? candidate = all[i];
                        if (candidate == null || candidate.Pointer == IntPtr.Zero) continue;
                        if (deckPointers.Contains(candidate.Pointer)) continue;
                        string compressed = SafeGetCompressed(candidate);
                        if (string.IsNullOrEmpty(compressed) || !targets.Contains(compressed)) continue;
                        list.Remove(candidate);
                        removed++;
                    }
                }
                catch { }
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] PurgeForeignGiftCopiesFromMainPiles failed: {ex.Message}");
        }
        return removed;
    }

    /// <summary>返回指定 ActiveDice 当前所在牌堆名，供赠骰归属诊断与验收断言使用。</summary>
    public static string GetDicePileLocation(ActiveDice? dice)
    {
        if (dice == null || dice.Pointer == IntPtr.Zero) return "missing";
        try
        {
            DiceManager? dm = DiceManager.Instance;
            if (dm == null) return "missing";
            IntPtr ptr = dice.Pointer;
            if (ContainsDicePointer(dm.diceInDiscardPile, ptr)) return "discard";
            if (ContainsDicePointer(dm.diceInDrawPile, ptr)) return "draw";
            if (ContainsDicePointer(dm.diceInHand, ptr)) return "hand";
            if (ContainsDicePointer(dm.diceInExilePile, ptr)) return "exile";
            if (ContainsDicePointer(dm.diceOnBoard, ptr)) return "board";
            if (ContainsDicePointer(dm.tempDiceInDiscardPile, ptr)) return "temp_discard";
            if (ContainsDicePointer(dm.tempDiceInDrawPile, ptr)) return "temp_draw";
            if (ContainsDicePointer(dm.tempDiceInHand, ptr)) return "temp_hand";
            if (ContainsDicePointer(dm.tempDiceInExilePile, ptr)) return "temp_exile";
            return "none";
        }
        catch
        {
            return "error";
        }
    }

    private static bool ContainsDicePointer(Il2Cpp.DiceManager.DiceList? list, IntPtr targetPointer)
    {
        if (list == null || targetPointer == IntPtr.Zero) return false;
        try
        {
            Il2CppCollections.List<ActiveDice> all = list.AllDice;
            if (all == null) return false;
            for (int i = 0; i < all.Count; i++)
            {
                ActiveDice? candidate = all[i];
                if (candidate != null && candidate.Pointer == targetPointer) return true;
            }
        }
        catch { }
        return false;
    }

    /// <summary>采集当前棋盘活动格位与骰子快照，供队友棋盘只读透视与诊断导出使用。</summary>
    public static List<BoardSlotSnapshot> ReadBoardSnapshot(BattleSystem? bs, IReadOnlyDictionary<IntPtr, int>? giftedSlotOwners = null)
    {
        var result = new List<BoardSlotSnapshot>();
        try
        {
            BattleBoard? board = FindBattleBoard();
            if (board == null) return result;
            Il2CppCollections.List<BoardSlot>? slots = board.boardSlots;
            if (slots == null) return result;
            for (int i = 0; i < slots.Count; i++)
            {
                BoardSlot? slot = slots[i];
                if (slot == null || slot.Pointer == IntPtr.Zero) continue;
                bool active = false;
                try
                {
                    active = slot.IsSlotActive;
                    if (!active && slot.gameObject != null) active = slot.gameObject.activeInHierarchy;
                }
                catch { }
                if (!active) continue;
                int x = 0, y = 0;
                try { x = slot.coord.x; y = slot.coord.y; } catch { }
                float visualX = 0f, visualY = 0f;
                float visualW = 0f, visualH = 0f;
                bool hasVisualPos = false;
                try
                {
                    BoardSlot? vs = slot;
                    BoardBoardVisualPosition(board, vs, out visualX, out visualY, out hasVisualPos, out visualW, out visualH);
                }
                catch { }
                bool locked = false;
                try { locked = slot.Locked; } catch { }
                bool occupied = false;
                string compressed = string.Empty;
                string diceType = string.Empty;
                int faceIndex = 0;
                int faceValue = 0;
                int effective = 0;
                List<string>? props = null;
                int fromPlayerId = 0;
                if (giftedSlotOwners != null && slot.Pointer != IntPtr.Zero)
                    giftedSlotOwners.TryGetValue(slot.Pointer, out fromPlayerId);
                try
                {
                    GameObjectDice? placed = null;
                    if (slot.TryGetPlacedDice(out GameObjectDice got) && got != null) placed = got;
                    if (placed == null)
                    {
                        try { placed = slot.CurrentPlacedDice; } catch { }
                    }
                    if (placed == null)
                    {
                        try { placed = slot.currentPlacedDice; } catch { }
                    }
                    if (placed != null && placed.Pointer != IntPtr.Zero)
                    {
                        ActiveDice? ad = GetActiveDiceFromGo(placed);
                        if (ad != null)
                        {
                            occupied = true;
                            faceIndex = SafeGetLastFaceIndex(ad);
                            faceValue = SafeGetFaceValue(ad, faceIndex);
                            compressed = SafeGetCompressed(ad);
                            diceType = SafeGetFirstTypeName(ad);
                            props = SnapshotDiceProperties(ad);
                            effective = faceValue;
                            try
                            {
                                int baseValue = slot.GetBaseBattleValue();
                                int boostValue = slot.GetBoostValueTargetingThisSlot();
                                effective = baseValue + boostValue;
                            }
                            catch { effective = faceValue; }
                        }
                    }
                }
                catch (Exception ex)
                {
                    MelonLogger.Warning($"[SafeGameApi] ReadBoardSnapshot slot failed: {ex.Message}");
                }
                result.Add(new BoardSlotSnapshot(
                    x, y, active, locked, occupied, compressed, diceType, faceIndex, faceValue, effective, props, fromPlayerId,
                    visualX, visualY, hasVisualPos, visualW, visualH));
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] ReadBoardSnapshot failed: {ex.Message}");
        }
        return result;
    }

    private static bool GetBoardImageScreenRect(BattleBoard board, out float minX, out float minY, out float maxX, out float maxY)
    {
        minX = minY = maxX = maxY = 0f;
        try
        {
            if (board == null) return false;
            Image? boardImage = board.boardImage;
            if (boardImage == null || boardImage.Pointer == IntPtr.Zero) return false;
            Transform? imageTransform = boardImage.transform;
            if (imageTransform == null) return false;
            RectTransform? imageRect = imageTransform.TryCast<RectTransform>();
            if (imageRect == null) return false;
            Rect rect = imageRect.rect;
            if (rect.width <= 0.5f || rect.height <= 0.5f) return false;
            Vector3 c0 = imageRect.TransformPoint(new Vector3(rect.xMin, rect.yMin, 0f));
            Vector3 c1 = imageRect.TransformPoint(new Vector3(rect.xMax, rect.yMin, 0f));
            Vector3 c2 = imageRect.TransformPoint(new Vector3(rect.xMax, rect.yMax, 0f));
            Vector3 c3 = imageRect.TransformPoint(new Vector3(rect.xMin, rect.yMax, 0f));
            minX = Mathf.Min(Mathf.Min(c0.x, c1.x), Mathf.Min(c2.x, c3.x));
            maxX = Mathf.Max(Mathf.Max(c0.x, c1.x), Mathf.Max(c2.x, c3.x));
            minY = Mathf.Min(Mathf.Min(c0.y, c1.y), Mathf.Min(c2.y, c3.y));
            maxY = Mathf.Max(Mathf.Max(c0.y, c1.y), Mathf.Max(c2.y, c3.y));
            return maxX - minX > 1f && maxY - minY > 1f;
        }
        catch { return false; }
    }

    /// <summary>
    /// 计算棋盘格位在棋盘底图矩形内的归一化位置与视觉尺寸，供队友查看器按对方实际棋盘形状还原布局。
    /// </summary>
    private static void BoardBoardVisualPosition(BattleBoard board, BoardSlot? slot, out float nx, out float ny, out bool valid, out float vw, out float vh)
    {
        nx = 0f;
        ny = 0f;
        vw = 0f;
        vh = 0f;
        valid = false;
        try
        {
            if (board == null || slot == null || slot.Pointer == IntPtr.Zero) return;
            Image? boardImage = board.boardImage;
            if (boardImage == null || boardImage.Pointer == IntPtr.Zero) return;
            Transform? imageTransform = boardImage.transform;
            if (imageTransform == null) return;
            RectTransform? imageRect = imageTransform.TryCast<RectTransform>();
            if (imageRect == null) return;
            Transform? slotTransform = slot.transform;
            if (slotTransform == null) return;
            Rect rect = imageRect.rect;
            if (rect.width <= 0.5f || rect.height <= 0.5f) return;
            Vector3 local = imageRect.InverseTransformPoint(slotTransform.position);
            float vx = (local.x - rect.xMin) / rect.width;
            float vy = (local.y - rect.yMin) / rect.height;
            if (vx >= -0.25f && vx <= 1.25f && vy >= -0.25f && vy <= 1.25f)
            {
                nx = vx;
                ny = vy;
                valid = true;
            }
            try
            {
                Image? slotImage = slot.slotImage;
                if (slotImage != null && slotImage.Pointer != IntPtr.Zero && slotImage.transform != null)
                {
                    RectTransform? srt = slotImage.transform.TryCast<RectTransform>();
                    if (srt != null)
                    {
                        Rect sr = srt.rect;
                        Vector3 q0 = imageRect.InverseTransformPoint(srt.TransformPoint(new Vector3(sr.xMin, sr.yMin, 0f)));
                        Vector3 q1 = imageRect.InverseTransformPoint(srt.TransformPoint(new Vector3(sr.xMax, sr.yMin, 0f)));
                        Vector3 q2 = imageRect.InverseTransformPoint(srt.TransformPoint(new Vector3(sr.xMax, sr.yMax, 0f)));
                        Vector3 q3 = imageRect.InverseTransformPoint(srt.TransformPoint(new Vector3(sr.xMin, sr.yMax, 0f)));
                        float minSx = Mathf.Min(Mathf.Min(q0.x, q1.x), Mathf.Min(q2.x, q3.x));
                        float maxSx = Mathf.Max(Mathf.Max(q0.x, q1.x), Mathf.Max(q2.x, q3.x));
                        float minSy = Mathf.Min(Mathf.Min(q0.y, q1.y), Mathf.Min(q2.y, q3.y));
                        float maxSy = Mathf.Max(Mathf.Max(q0.y, q1.y), Mathf.Max(q2.y, q3.y));
                        float sw = maxSx - minSx;
                        float sh = maxSy - minSy;
                        if (sw > 0.5f && sh > 0.5f)
                        {
                            vw = sw / rect.width;
                            vh = sh / rect.height;
                        }
                    }
                }
            }
            catch { }
        }
        catch { }
    }

    /// <summary>读取当前本地棋盘底图 sprite 名称与占屏幕的比例，用于其他端还原对应角色棋盘外观。</summary>
    public static void ReadBoardVisualInfo(out string spriteName, out float viewportWidth, out float viewportHeight)
    {
        spriteName = string.Empty;
        viewportWidth = 0f;
        viewportHeight = 0f;
        try
        {
            BattleBoard? board = FindBattleBoard();
            if (board == null) return;
            Image? boardImage = board.boardImage;
            if (boardImage == null || boardImage.Pointer == IntPtr.Zero) return;
            Sprite? sprite = boardImage.sprite;
            if (sprite != null && sprite.Pointer != IntPtr.Zero)
                spriteName = sprite.name ?? string.Empty;
            if (GetBoardImageScreenRect(board, out float minX, out float minY, out float maxX, out float maxY))
            {
                if (Screen.width > 0 && Screen.height > 0)
                {
                    viewportWidth = (maxX - minX) / Screen.width;
                    viewportHeight = (maxY - minY) / Screen.height;
                }
            }
        }
        catch { }
    }

    public static string ReadBoardVisualName()
    {
        ReadBoardVisualInfo(out string name, out _, out _);
        return name;
    }

    public static List<HandDiceSnapshot> ReadHandSnapshot(BattleSystem? bs)
    {
        var result = new List<HandDiceSnapshot>();
        try
        {
            foreach (HandDiceSummary die in ReadHandDice(bs))
            {
                result.Add(new HandDiceSnapshot(
                    die.HandIndex,
                    die.CompressedDice,
                    die.DiceType,
                    die.FaceIndex,
                    die.FaceValue,
                    die.EnergyCost,
                    die.Properties != null ? new List<string>(die.Properties) : null));
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] ReadHandSnapshot failed: {ex.Message}");
        }
        return result;
    }

    /// <summary>供适配层读取 GameObjectDice 实际持有的 ActiveDice 实例。</summary>
    public static ActiveDice? TryGetActiveDice(GameObjectDice? die) => GetActiveDiceFromGo(die);

    public static List<LocalPotionSummary> ReadLocalPotions()
    {
        var result = new List<LocalPotionSummary>();
        try
        {
            Runestones? runes = Runestones.Instance;
            if (runes == null) return result;
            BattleSystem? bs = FindBattleSystem();
            Il2CppCollections.List<ActivePotion>? potions = runes.CurrentRunestones;
            if (potions == null) return result;
            for (int i = 0; i < potions.Count; i++)
            {
                ActivePotion? potion = potions[i];
                if (potion == null) continue;
                PotionData? pdata = null;
                try { pdata = potion.PotionData; } catch { }
                if (pdata == null) { try { pdata = potion.potionData; } catch { } }
                if (pdata == null) continue;
                string title = "Unknown";
                int baseValue = 0;
                try { title = pdata.title.ToString(); } catch { }
                try { baseValue = pdata.baseValue; } catch { }
                List<SupportEffectDto> effects = BuildSupportEffectsFromPotion(pdata, bs, out bool canTarget, out string reason);
                result.Add(new LocalPotionSummary(i, title, baseValue, effects, canTarget, reason));
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] ReadLocalPotions failed: {ex.Message}");
        }
        return result;
    }

    public static bool GrantRunestoneLocal(string titleName, out string error)
    {
        error = string.Empty;
        try
        {
            if (!Enum.TryParse(titleName?.Trim(), true, out PotionData.Title title) || !Enum.IsDefined(typeof(PotionData.Title), title))
            {
                error = $"invalid_potion_title:{titleName}";
                return false;
            }
            Runestones? runes = Runestones.Instance;
            if (runes == null) { error = "runestones_missing"; return false; }
            runes.AddRunestone(title);
            try { runes.RefreshRunestonesVisuals(); } catch { }
            return true;
        }
        catch (Exception ex)
        {
            error = $"grant_runestone_exception:{ex.Message}";
            MelonLogger.Warning($"[SafeGameApi] GrantRunestoneLocal failed: {ex.Message}");
            return false;
        }
    }

    public static bool ConsumeLocalPotionForSupport(
        int potionIndex,
        out string potionTitle,
        out List<SupportEffectDto> effects,
        out ActivePotion? removedPotion,
        out string error)
    {
        potionTitle = string.Empty;
        effects = new List<SupportEffectDto>();
        removedPotion = null;
        error = string.Empty;
        try
        {
            Runestones? runes = Runestones.Instance;
            if (runes == null) { error = "runestones_missing"; return false; }
            Il2CppCollections.List<ActivePotion>? potions = runes.CurrentRunestones;
            if (potions == null || potionIndex < 0 || potionIndex >= potions.Count)
            {
                error = "invalid_potion_index";
                return false;
            }
            List<LocalPotionSummary> summaries = ReadLocalPotions();
            LocalPotionSummary? summary = null;
            foreach (LocalPotionSummary s in summaries)
            {
                if (s.Index == potionIndex) { summary = s; break; }
            }
            if (summary == null) { error = "potion_summary_missing"; return false; }
            if (!summary.CanTargetTeammate || summary.Effects.Count == 0)
            {
                error = string.IsNullOrEmpty(summary.RejectReason) ? "unsupported_teammate_target" : summary.RejectReason;
                return false;
            }

            ActivePotion potion = potions[potionIndex];
            if (potion == null) { error = "potion_missing"; return false; }
            potionTitle = summary.Title;
            effects = new List<SupportEffectDto>(summary.Effects);
            removedPotion = potion;
            runes.RemoveRunestone(potion);
            try { runes.RefreshRunestonesVisuals(); } catch { }
            return true;
        }
        catch (Exception ex)
        {
            error = $"consume_potion_exception:{ex.Message}";
            MelonLogger.Warning($"[SafeGameApi] ConsumeLocalPotionForSupport failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Host 侧校验客户端提交的药水标题与 Effects 是否匹配游戏数据，防止伪造 999 层效果。
    /// </summary>
    public static bool ValidateSupportPotionMessage(string potionTitle, IReadOnlyList<SupportEffectDto> effects, out string reason)
    {
        reason = string.Empty;
        if (string.IsNullOrWhiteSpace(potionTitle)) { reason = "invalid_potion"; return false; }
        if (effects == null || effects.Count == 0) { reason = "invalid_effects"; return false; }
        try
        {
            if (!Enum.TryParse(potionTitle.Trim(), true, out PotionData.Title title) || !Enum.IsDefined(typeof(PotionData.Title), title))
            {
                reason = "invalid_potion";
                return false;
            }
            Runestones? runes = Runestones.Instance;
            if (runes == null) { reason = "runestones_missing"; return false; }
            PotionData? pdata = runes.GetRunestoneDataByTitle(title);
            if (pdata == null) { reason = "unknown_potion"; return false; }
            BattleSystem? bs = FindBattleSystem();
            List<SupportEffectDto> expected = BuildSupportEffectsFromPotion(pdata, bs, out bool canTarget, out string expectedReason);
            if (!canTarget || expected.Count == 0)
            {
                reason = string.IsNullOrEmpty(expectedReason) ? "unsupported_teammate_target" : expectedReason;
                return false;
            }
            if (expected.Count != effects.Count)
            {
                reason = "effects_mismatch";
                return false;
            }
            for (int i = 0; i < expected.Count; i++)
            {
                SupportEffectDto want = expected[i];
                SupportEffectDto got = effects[i];
                if (want.Kind != got.Kind || want.Amount != got.Amount || want.ModifierType != got.ModifierType)
                {
                    reason = "effects_mismatch";
                    return false;
                }
            }
            return true;
        }
        catch (Exception ex)
        {
            reason = $"potion_validate_exception:{ex.Message}";
            MelonLogger.Warning($"[SafeGameApi] ValidateSupportPotionMessage failed: {ex.Message}");
            return false;
        }
    }

    public static bool RefundLocalPotion(string potionTitle)
    {
        return GrantRunestoneLocal(potionTitle, out _);
    }

    public static bool ApplySupportPotionEffects(BattleSystem? bs, IReadOnlyList<SupportEffectDto> effects, out string summary)
    {
        summary = string.Empty;
        if (effects == null || effects.Count == 0) return false;
        try
        {
            using (SyncGuard.ApplyingRemote())
            {
                var parts = new List<string>();
                Player? player = FindActivePlayer(bs);
                DiceManager? dm = DiceManager.Instance;
                foreach (SupportEffectDto effect in effects)
                {
                    switch (effect.Kind)
                    {
                        case SupportEffectKind.Block:
                        {
                            (int hp, int maxHp, int block) = GetPlayerHealth(bs);
                            int newBlock = Math.Max(0, block + Math.Max(0, effect.Amount));
                            if (SetPlayerBlock(bs, player, newBlock))
                                parts.Add($"Block+{effect.Amount}");
                            break;
                        }
                        case SupportEffectKind.Heal:
                        {
                            (int hp, int maxHp, int block) = GetPlayerHealth(bs);
                            int target = maxHp > 0 ? Math.Min(maxHp, hp + Math.Max(0, effect.Amount)) : hp + Math.Max(0, effect.Amount);
                            if (SetPlayerHealth(bs, target))
                                parts.Add($"Heal+{Math.Max(0, target - hp)}");
                            break;
                        }
                        case SupportEffectKind.HealFull:
                        {
                            (int hp, int maxHp, int block) = GetPlayerHealth(bs);
                            int target = maxHp > 0 ? maxHp : hp;
                            if (SetPlayerHealth(bs, target))
                                parts.Add("HealFull");
                            break;
                        }
                        case SupportEffectKind.Energy:
                        {
                            if (dm != null)
                            {
                                dm.AddEnergy(Math.Max(0, effect.Amount));
                                parts.Add($"Energy+{effect.Amount}");
                            }
                            break;
                        }
                        case SupportEffectKind.DrawDice:
                        {
                            if (dm != null)
                            {
                                dm.TryDrawDiceFromDrawPileToHand(Math.Max(0, effect.Amount), canFillIfEmpty: true);
                                parts.Add($"Draw+{effect.Amount}");
                            }
                            break;
                        }
                        case SupportEffectKind.AddPlayerModifier:
                        {
                            if (player != null && effect.ModifierType > 0
                                && Enum.IsDefined(typeof(ModifierData.Modifier), effect.ModifierType))
                            {
                                ModifierData? modifier = CreateModifierData(
                                    (ModifierData.Modifier)effect.ModifierType,
                                    player,
                                    Math.Max(1, effect.Amount));
                                if (modifier != null)
                                {
                                    player.AddModifier(modifier);
                                    parts.Add($"Modifier:{effect.ModifierType}+{effect.Amount}");
                                }
                            }
                            break;
                        }
                    }
                }
                summary = string.Join(",", parts);
                return parts.Count > 0;
            }
        }
        catch (Exception ex)
        {
            summary = $"exception:{ex.Message}";
            MelonLogger.Warning($"[SafeGameApi] ApplySupportPotionEffects failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>读取当前各牌堆骰子数量，供 E2E 验证赠骰清理后零牌库污染。</summary>
    public static Dictionary<string, int> ReadDicePileCounts()
    {
        var result = new Dictionary<string, int>
        {
            ["draw"] = 0,
            ["hand"] = 0,
            ["discard"] = 0,
            ["board"] = 0,
            ["temp"] = 0,
            ["exile"] = 0,
            ["deck"] = 0,
        };
        try
        {
            DiceManager? dm = DiceManager.Instance;
            if (dm == null) return result;
            result["draw"] = dm.diceInDrawPile != null ? dm.diceInDrawPile.DiceAmount : 0;
            result["hand"] = dm.diceInHand != null ? dm.diceInHand.DiceAmount : 0;
            result["discard"] = dm.diceInDiscardPile != null ? dm.diceInDiscardPile.DiceAmount : 0;
            result["board"] = dm.diceOnBoard != null ? dm.diceOnBoard.DiceAmount : 0;
            result["exile"] = dm.diceInExilePile != null ? dm.diceInExilePile.DiceAmount : 0;
            try { result["deck"] = dm.currentRunDeck != null ? dm.currentRunDeck.GetTotalDiceAmount : 0; } catch { result["deck"] = 0; }
            int temp = 0;
            if (dm.tempDiceInDrawPile != null) temp += dm.tempDiceInDrawPile.DiceAmount;
            if (dm.tempDiceInHand != null) temp += dm.tempDiceInHand.DiceAmount;
            if (dm.tempDiceForcedToHandFromSacredMaulRelic != null) temp += dm.tempDiceForcedToHandFromSacredMaulRelic.DiceAmount;
            if (dm.tempDiceInDiscardPile != null) temp += dm.tempDiceInDiscardPile.DiceAmount;
            if (dm.tempDiceOnBoard != null) temp += dm.tempDiceOnBoard.DiceAmount;
            if (dm.tempDiceInExilePile != null) temp += dm.tempDiceInExilePile.DiceAmount;
            result["temp"] = temp;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] ReadDicePileCounts failed: {ex.Message}");
        }
        return result;
    }

    /// <summary>安全获取当前 GameData（优先 GameManager.ActiveGameData，其次场景查找）。</summary>
    public static GameData? GetGameData()
    {
        try
        {
            GameManager? gm = GameManager.Instance;
            if (gm != null)
            {
                GameData? data = gm.ActiveGameData;
                if (data != null && data.Pointer != IntPtr.Zero) return data;
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] read GameManager.ActiveGameData failed: {ex.Message}");
        }
        try
        {
            GameData? found = UnityEngine.Object.FindObjectOfType<GameData>();
            if (found != null && found.Pointer != IntPtr.Zero) return found;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] FindObjectOfType<GameData> failed: {ex.Message}");
        }
        return null;
    }

    /// <summary>读取指定角色的 BasePlayerData（皮肤、立绘与 token 图）。</summary>
    public static BasePlayerData? GetPlayerDataForCharacter(Player.CharacterName character)
    {
        try
        {
            GameData? data = GetGameData();
            if (data == null) return null;
            GameData.PlayerData playerData = data.GetPlayerData(character);
            return playerData.data;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] GetPlayerDataForCharacter {character} failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>检测当前选中的手牌骰子并反查 handIndex；只通过 DiceManager 公开属性读取。</summary>
    public static bool TryGetSelectedHandDice(
        out int handIndex,
        out string diceType,
        out int faceValue,
        out GameObjectDice? selectedGo)
    {
        handIndex = -1;
        diceType = string.Empty;
        faceValue = 0;
        selectedGo = null;
        try
        {
            DiceManager? dm = DiceManager.Instance;
            if (dm == null || !dm.HasDiceSelected) return false;
            GameObjectDice? selected = dm.SelectedDice;
            if (selected == null || selected.Pointer == IntPtr.Zero) return false;
            selectedGo = selected;
            Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<GameObjectDice>? hand = dm.GetAllGODicesOnHand();
            if (hand != null)
            {
                for (int i = 0; i < hand.Length; i++)
                {
                    GameObjectDice? go = hand[i];
                    if (go == null || go.Pointer == IntPtr.Zero) continue;
                    if (go.Pointer == selected.Pointer)
                    {
                        handIndex = i;
                        break;
                    }
                }
            }
            if (handIndex < 0) return false;

            // 优先从手牌摘要读取显示用类型与点数
            BattleSystem? bs = FindBattleSystem();
            foreach (HandDiceSummary summary in ReadHandDice(bs))
            {
                if (summary.HandIndex == handIndex)
                {
                    diceType = summary.DiceType;
                    faceValue = summary.FaceValue;
                    return true;
                }
            }
            return true;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] TryGetSelectedHandDice failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>清除本地手牌骰子选中态，避免赠骰成功后点击穿透落到本地棋盘。</summary>
    public static bool ClearSelectedHandDice()
    {
        try
        {
            DiceManager? dm = DiceManager.Instance;
            if (dm == null || !dm.HasDiceSelected) return true;
            GameObjectDice? selected = dm.SelectedDice;
            if (selected == null || selected.Pointer == IntPtr.Zero) return true;
            selected.Unselect();
            return true;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] ClearSelectedHandDice failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>联机隔离检查点：仅允许隔离态写入 COOP 存档槽，绝不污染原版存档。</summary>
    public static bool TrySaveCoopActiveRun(out string error)
    {
        error = string.Empty;
        if (!ProfileAndComplianceService.IsIsolationEnabled)
        {
            error = "profile_isolation_required";
            MelonLogger.Warning("[SafeGameApi] TrySaveCoopActiveRun refused: profile isolation disabled");
            return false;
        }
        try
        {
            SaveDataManager.SaveActiveRun();
            try { SaveDataManager.SaveGameData(); } catch { }
            try
            {
                string? savePath = SaveDataManager.GetSavePath(SaveDataManager.CurrentActiveSlot);
                if (!string.IsNullOrWhiteSpace(savePath) && !File.Exists(savePath))
                {
                    error = $"save_path_missing:{savePath}";
                    MelonLogger.Warning($"[SafeGameApi] TrySaveCoopActiveRun save path missing: {savePath}");
                    return false;
                }
            }
            catch (Exception ex) { MelonLogger.Warning($"[SafeGameApi] TrySaveCoopActiveRun verify failed: {ex.Message}"); }
            return true;
        }
        catch (Exception ex)
        {
            error = $"save_active_run_exception:{ex.Message}";
            MelonLogger.Warning($"[SafeGameApi] TrySaveCoopActiveRun failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>从隔离存档恢复活跃 Run；强制校验隔离态与种子，不匹配时交由调用方降级重开。</summary>
    public static bool TryLoadCoopActiveRun(int expectedSeed, out string error)
    {
        error = string.Empty;
        if (!ProfileAndComplianceService.IsIsolationEnabled)
        {
            error = "profile_isolation_required";
            MelonLogger.Warning("[SafeGameApi] TryLoadCoopActiveRun refused: profile isolation disabled");
            return false;
        }
        try
        {
            // 隔离态必须从 COOP 存档槽重新读盘，避免沿用标题界面已加载的原版 SavedData 内存态。
            SaveDataManager.LoadGameData();
            SaveData? saved = SaveDataManager.SavedData;
            if (saved == null || saved.activeRunData == null)
            {
                error = "no_active_run_data";
                return false;
            }
            int savedSeed = 0;
            try
            {
                if (saved.activeRunData.seedSaveData != null)
                    savedSeed = saved.activeRunData.seedSaveData.seed;
            }
            catch { }
            if (savedSeed != expectedSeed)
            {
                error = $"seed_mismatch: saved={savedSeed} expected={expectedSeed}";
                return false;
            }
            bool shouldLoad = false;
            try { shouldLoad = SaveDataManager.ShouldLoadActiveRun(); }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[SafeGameApi] ShouldLoadActiveRun probe failed: {ex.Message}");
            }
            if (!shouldLoad)
                MelonLogger.Warning("[SafeGameApi] ShouldLoadActiveRun=false after isolated LoadGameData; continuing with verified active run seed");
            SaveDataManager.StartContinueActiveRun();
            GameManager? gm = GameManager.Instance;
            if (gm == null)
            {
                error = "game_manager_missing";
                return false;
            }
            gm.LoadRun(SaveDataManager.SavedData);
            return true;
        }
        catch (Exception ex)
        {
            error = $"load_active_run_exception:{ex.Message}";
            MelonLogger.Warning($"[SafeGameApi] TryLoadCoopActiveRun failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>读取隔离存档内活跃 Run 的种子，供 UI/重连状态诊断。</summary>
    public static int ReadIsolatedActiveRunSeed()
    {
        try
        {
            SaveData? saved = SaveDataManager.SavedData;
            if (saved?.activeRunData?.seedSaveData == null) return 0;
            return saved.activeRunData.seedSaveData.seed;
        }
        catch { return 0; }
    }

    /// <summary>返回当前活跃场景名，供 BackToLobby 与 UI 诊断确认场景切换结果。</summary>
    public static string GetActiveSceneName()
    {
        try { return SceneController.GetActiveSceneNameStr() ?? string.Empty; }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] GetActiveSceneName failed: {ex.Message}");
            return string.Empty;
        }
    }

    /// <summary>离开结算/地图/战斗并回到标题大厅：优先原生 ExitToTitleScreen，失败回退 SceneController.Load。</summary>
    public static bool ReturnToTitleScreen()
    {
        try
        {
            string scene = GetActiveSceneName();
            if (string.Equals(scene, "TITLE_SCREEN", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        catch { }
        try
        {
            GameManager? gm = GameManager.Instance;
            if (gm != null && gm.Pointer != IntPtr.Zero)
            {
                gm.ExitToTitleScreen(0.1f);
                return true;
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] ExitToTitleScreen failed: {ex.Message}");
        }
        try
        {
            SceneController.Load(SceneController.SceneName.TITLE_SCREEN, false);
            return true;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] SceneController.Load(TITLE_SCREEN) failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>DevBridge 验收辅助：真实触发一次 SaveDataManager 保存入口，验证粘性隔离仍重定向到 COOP 档。</summary>
    public static string TriggerSaveForIsolationProbe()
    {
        if (!ProfileAndComplianceService.IsIsolationEnabled)
        {
            MelonLogger.Warning("[SafeGameApi] TriggerSaveForIsolationProbe refused: profile isolation disabled");
            return string.Empty;
        }
        string path = string.Empty;
        try
        {
            path = SaveDataManager.GetSavePath(SaveDataManager.CurrentActiveSlot);
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] probe GetSavePath failed: {ex.Message}");
        }
        try
        {
            SaveDataManager.SaveGameData();
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] probe SaveGameData failed: {ex.Message}");
        }
        return path;
    }

    private static bool SetPlayerBlock(BattleSystem? bs, Player? player, int newBlock)
    {
        try
        {
            int safe = Math.Max(0, newBlock);
            if (player != null)
            {
                try
                {
                    ActiveEntity? activeData = player.ActiveData;
                    if (activeData != null && activeData.CurrentBlock != safe)
                        activeData.ChangeCurrentBlock(safe);
                }
                catch (Exception ex)
                {
                    MelonLogger.Warning($"[SafeGameApi] update Player.ActiveData block failed: {ex.Message}");
                }
                try { player.ChangeBlockValue(safe); } catch (Exception ex) { MelonLogger.Warning($"[SafeGameApi] ChangeBlockValue failed: {ex.Message}"); }
                try { player.ForceHealthRefresh(); } catch { }
            }
            ActiveEntity? runEntity = null;
            try { runEntity = RunInfo.CurrentRun?.PlayerEntity; } catch { }
            if (runEntity != null)
            {
                try
                {
                    if (runEntity.CurrentBlock != safe)
                        runEntity.ChangeCurrentBlock(safe);
                }
                catch { }
            }
            return true;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] SetPlayerBlock failed: {ex.Message}");
            return false;
        }
    }

    private static List<GameObjectDice> GetHandGameObjectDice(DiceManager dm)
    {
        var result = new List<GameObjectDice>();
        try
        {
            Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<GameObjectDice>? arr = dm.GetAllGODicesOnHand();
            if (arr != null)
            {
                for (int i = 0; i < arr.Length; i++)
                {
                    GameObjectDice go = arr[i];
                    if (go == null) continue;
                    if (IsGhostHandDice(go)) continue;
                    result.Add(go);
                }
                if (result.Count > 0) return result;
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] GetAllGODicesOnHand failed: {ex.Message}");
        }

        try
        {
            GameObjectDice[] all = UnityEngine.Object.FindObjectsOfType<GameObjectDice>();
            foreach (GameObjectDice go in all)
            {
                if (go == null) continue;
                bool isOnHand = false;
                try { isOnHand = go.IsOnHand; } catch { }
                if (!isOnHand) continue;
                if (IsGhostHandDice(go)) continue;
                result.Add(go);
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] FindObjectsOfType<GameObjectDice> failed: {ex.Message}");
        }
        return result;
    }

    private static bool IsGhostHandDice(GameObjectDice go)
    {
        try
        {
            ActiveDice? ad = GetActiveDiceFromGo(go);
            if (ad == null) return true;
            string loc = GetDicePileLocation(ad);
            return string.Equals(loc, "none", StringComparison.Ordinal) || string.Equals(loc, "missing", StringComparison.Ordinal);
        }
        catch { return false; }
    }

    private static ActiveDice? GetActiveDiceFromGo(GameObjectDice? go)
    {
        if (go == null) return null;
        try
        {
            ActiveDice? ad = go.CurrentActiveDice;
            if (ad != null) return ad;
        }
        catch { }
        try { return go.activeDice; } catch { return null; }
    }

    private static bool SafeSlotEmptyAndAvailable(BoardSlot slot)
    {
        try
        {
            if (slot == null || slot.gameObject == null) return false;
            return slot.IsEmptyAndAvailable();
        }
        catch
        {
            return false;
        }
    }

    private static int SafeGetLastFaceIndex(ActiveDice ad)
    {
        try { return ad.faces != null ? ad.faces.CurrentFaceIndex : 0; }
        catch
        {
            try { return ad.faces != null ? ad.faces.GetLastFaceIndex() : 0; } catch { return 0; }
        }
    }

    private static int SafeGetFaceValue(ActiveDice ad, int faceIndex)
    {
        try
        {
            int current = ad.CurrentFaceValue;
            if (current > 0) return current;
        }
        catch { }
        try
        {
            if (ad.faces != null)
            {
                Il2CppCollections.List<ActiveFace> ordered = ad.faces.GetOrderedFaces();
                if (ordered != null && ordered.Count > 0)
                {
                    int idx = Math.Max(0, Math.Min(faceIndex, ordered.Count - 1));
                    ActiveFace? face = ordered[idx];
                    if (face != null) return (int)face.currentFaceValue;
                }
            }
        }
        catch { }
        try { return ad.CurrentFaceValue; } catch { return 0; }
    }

    private static string SafeGetFirstTypeName(ActiveDice ad)
    {
        try
        {
            Il2CppCollections.List<DiceData.Type>? types = ad.types;
            if (types != null && types.Count > 0) return types[0].ToString();
        }
        catch { }
        try { return ad.FirstType.ToString(); } catch { return "Unknown"; }
    }

    private static int SafeGetEnergyCost(ActiveDice ad)
    {
        try { return Math.Max(0, ad.InternalEnergyCost()); } catch { return 0; }
    }

    private static string SafeGetCompressed(ActiveDice ad)
    {
        try { return ad.ToCompressedStringForRunHistory() ?? string.Empty; } catch { return string.Empty; }
    }

    private static List<string> SnapshotDiceProperties(ActiveDice ad)
    {
        var props = new List<string>();
        try
        {
            Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<DiceData.Property>? perm = ad.PermanentProperties;
            if (perm != null)
            {
                for (int i = 0; i < perm.Length; i++)
                {
                    if (perm[i] != DiceData.Property.None) props.Add("perm:" + perm[i]);
                }
            }
        }
        catch (Exception ex) { MelonLogger.Warning($"[SafeGameApi] Snapshot permanent props failed: {ex.Message}"); }
        try
        {
            Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<DiceData.Property>? temp = ad.TempProperties;
            if (temp != null)
            {
                for (int i = 0; i < temp.Length; i++)
                {
                    if (temp[i] != DiceData.Property.None) props.Add("temp:" + temp[i]);
                }
            }
        }
        catch (Exception ex) { MelonLogger.Warning($"[SafeGameApi] Snapshot temp props failed: {ex.Message}"); }
        return props;
    }

    private static void ApplyDicePropertiesSnapshot(ActiveDice dice, IReadOnlyList<string>? properties)
    {
        if (dice == null || properties == null) return;
        foreach (string raw in properties)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            try
            {
                bool isTemp = raw.StartsWith("temp:", StringComparison.OrdinalIgnoreCase);
                bool isPerm = raw.StartsWith("perm:", StringComparison.OrdinalIgnoreCase);
                string name = (isTemp || isPerm) ? raw.Substring(raw.IndexOf(':') + 1) : raw;
                if (!Enum.TryParse(name, true, out DiceData.Property prop) || prop == DiceData.Property.None) continue;
                if (isTemp)
                {
                    if (!dice.ContainsTempProperty(ref prop, out _))
                    {
                        int turns = int.MaxValue;
                        dice.AddTempProperty(ref prop, ref turns);
                    }
                }
                else
                {
                    if (!dice.HasThisProperty(ref prop)) dice.AddProperty(prop);
                }
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[SafeGameApi] restore property '{raw}' failed: {ex.Message}");
            }
        }
    }

    private static List<SupportEffectDto> BuildSupportEffectsFromPotion(
        PotionData pdata,
        BattleSystem? bs,
        out bool canTargetTeammate,
        out string rejectReason)
    {
        var effects = new List<SupportEffectDto>();
        string unsupported = string.Empty;
        int baseValue = 0;
        try { baseValue = Math.Max(0, pdata.baseValue); } catch { }
        // 骰子结果型药水（如 Block Potion +3d6）在跨玩家支援中不经过本地掷骰 UI，
        // 使用确定的固定值避免双端结果不一致；固定原值药水直接使用其 rawValue。
        int fallbackValue = baseValue > 0 ? baseValue : 6;

        int aliveEnemies = 0;
        try
        {
            foreach (Enemy e in GetActiveEnemies(bs))
            {
                if (e != null && !e.IsDead) aliveEnemies++;
            }
        }
        catch { }
        aliveEnemies = Math.Max(1, aliveEnemies);

        void AppendResults(Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<PotionData.ActionResult>? results)
        {
            if (results == null) return;
            for (int i = 0; i < results.Length; i++)
            {
                PotionData.ActionResult? r = results[i];
                if (r == null) continue;
                int amount = r.valueMode == PotionData.ActionResult.ValueMode.RawValue
                    ? r.rawValue
                    : fallbackValue;
                if (amount <= 0) amount = fallbackValue;
                switch (r.effect)
                {
                    case PotionData.ActionResult.Effect.GrantBlockPlayer:
                        if (amount > 0) effects.Add(new SupportEffectDto(SupportEffectKind.Block, amount));
                        break;
                    case PotionData.ActionResult.Effect.GrantBlockForEachEnemyAlive:
                        if (amount > 0) effects.Add(new SupportEffectDto(SupportEffectKind.Block, amount * aliveEnemies));
                        break;
                    case PotionData.ActionResult.Effect.GrantHealPlayer:
                        if (amount > 0) effects.Add(new SupportEffectDto(SupportEffectKind.Heal, amount));
                        break;
                    case PotionData.ActionResult.Effect.GrantHealForEachEnemyAlive:
                        if (amount > 0) effects.Add(new SupportEffectDto(SupportEffectKind.Heal, amount * aliveEnemies));
                        break;
                    case PotionData.ActionResult.Effect.HealFullPlayer:
                        effects.Add(new SupportEffectDto(SupportEffectKind.HealFull, 0));
                        break;
                    case PotionData.ActionResult.Effect.GainEnergy:
                        if (amount > 0) effects.Add(new SupportEffectDto(SupportEffectKind.Energy, amount));
                        break;
                    case PotionData.ActionResult.Effect.DrawDice:
                        if (amount <= 0) amount = 1;
                        effects.Add(new SupportEffectDto(SupportEffectKind.DrawDice, amount));
                        break;
                    case PotionData.ActionResult.Effect.GrantLuckyModPlayer:
                        AddModifierEffect(effects, ModifierData.Modifier.Lucky, amount);
                        break;
                    case PotionData.ActionResult.Effect.GrantBonusModPlayer:
                        AddModifierEffect(effects, ModifierData.Modifier.Bonus, amount);
                        break;
                    case PotionData.ActionResult.Effect.GrantMightModPlayer:
                        AddModifierEffect(effects, ModifierData.Modifier.Might, amount);
                        break;
                    case PotionData.ActionResult.Effect.GrantThornsModPlayer:
                        AddModifierEffect(effects, ModifierData.Modifier.Thorns, amount);
                        break;
                    case PotionData.ActionResult.Effect.GrantFortifyModPlayer:
                        AddModifierEffect(effects, ModifierData.Modifier.Fortify, amount);
                        break;
                    case PotionData.ActionResult.Effect.GrantBoostedModPlayer:
                        AddModifierEffect(effects, ModifierData.Modifier.Boosted, amount);
                        break;
                    case PotionData.ActionResult.Effect.GrantHastyModPlayer:
                        AddModifierEffect(effects, ModifierData.Modifier.Hasty, amount);
                        break;
                    case PotionData.ActionResult.Effect.GrantExtraModPlayer:
                        AddModifierEffect(effects, ModifierData.Modifier.Extra, amount);
                        break;
                    case PotionData.ActionResult.Effect.GrantBrewmasterModPlayer:
                        AddModifierEffect(effects, ModifierData.Modifier.Brewmaster, amount);
                        break;
                    case PotionData.ActionResult.Effect.GrantPureModPlayer:
                        AddModifierEffect(effects, ModifierData.Modifier.Pure, amount);
                        break;
                    case PotionData.ActionResult.Effect.GrantTungstenModPlayer:
                        if (string.IsNullOrEmpty(unsupported))
                            unsupported = "unsupported_effect:GrantTungstenModPlayer";
                        break;
                    case PotionData.ActionResult.Effect.GrantRandomModPlayer:
                        AddModifierEffect(effects, ModifierData.Modifier.Lucky, amount <= 0 ? 1 : amount);
                        break;
                    default:
                        if (string.IsNullOrEmpty(unsupported))
                            unsupported = $"unsupported_effect:{r.effect}";
                        break;
                }
            }
        }

        AppendResults(pdata.alwaysResults);
        AppendResults(pdata.successResults);

        if (!string.IsNullOrEmpty(unsupported))
        {
            canTargetTeammate = false;
            rejectReason = unsupported;
        }
        else if (effects.Count == 0)
        {
            canTargetTeammate = false;
            rejectReason = "no_teammate_effect";
        }
        else
        {
            canTargetTeammate = true;
            rejectReason = string.Empty;
        }
        return effects;
    }

    private static void AddModifierEffect(List<SupportEffectDto> effects, ModifierData.Modifier modifier, int amount)
    {
        if (modifier == ModifierData.Modifier.None) return;
        effects.Add(new SupportEffectDto(SupportEffectKind.AddPlayerModifier, Math.Max(1, amount), (int)modifier));
    }
}
