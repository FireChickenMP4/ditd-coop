using System;
using System.Collections.Generic;
using Il2Cpp;
using Il2CppCollections = Il2CppSystem.Collections.Generic;
using MelonLoader;

namespace DitdFramework;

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

    public static bool StartRunProgrammatically(Player.CharacterName character, Difficulty.Level difficulty, bool skipTransition = true)
    {
        try
        {
            GameManager gm = GameManager.Instance;
            if (gm == null) return false;
            var relics = new Il2CppCollections.List<RelicData.Title>();
            var newRunData = new RunInfo.NewRunData(
                character,
                PlayerSkinData.Name.CinderDefault,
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
}
