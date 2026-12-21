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
    public static BattleSystem? FindBattleSystem()
    {
        try { return UnityEngine.Object.FindObjectOfType<BattleSystem>(); }
        catch (Exception ex) { MelonLogger.Warning($"[SafeGameApi] FindBattleSystem failed: {ex.Message}"); return null; }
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
                activeEntity.ChangeMaxHealth(safeMax);
                activeEntity.ChangeCurrentHealth(safeCurrent);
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

    public static bool SetEnemyBlock(Enemy? enemy, int block)
    {
        if (enemy == null) return false;
        try
        {
            using (SyncGuard.ApplyingRemote())
            {
                int safeBlock = Math.Max(0, block);
                ActiveEntity activeEntity = enemy.activeEntity;
                if (activeEntity != null)
                    activeEntity.ChangeCurrentBlock(safeBlock);
                enemy.ForceHealthRefresh();
                return true;
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SafeGameApi] SetEnemyBlock failed: {ex.Message}");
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
}
