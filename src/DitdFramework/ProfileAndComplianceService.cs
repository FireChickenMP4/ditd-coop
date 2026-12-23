using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using HarmonyLib;
using Il2Cpp;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using MelonLoader;

namespace DitdFramework;

/// <summary>
/// 存档隔离、解锁托管与合规拦截：联机态切换独立存档前缀、首次只读继承原版存档，
/// 默认阻止成就与 Steam 排行榜/统计写入，排行榜与统计在隔离态始终强制拦截。
/// </summary>
public static class ProfileAndComplianceService
{
    private static readonly Regex ProfileTagPattern = new("^[A-Za-z0-9_-]+$", RegexOptions.Compiled);
    private static readonly object SeedSync = new();
    private static readonly CompliancePolicyCore Policy = new();
    private static bool _probingSavePath;
    private static int _seedTargetSlot = 1;

    public static bool IsIsolationEnabled => Policy.IsIsolationEnabled;
    public static string ActiveProfileTag { get; private set; } = "COOP";
    public static bool ForceAllUnlocked => Policy.ForceAllUnlocked;
    public static bool AllowAchievementsInCoop => Policy.AllowAchievementsInCoop;
    public static bool BlockAchievements => Policy.BlockAchievements;
    public static bool BlockLeaderboardsAndStats => Policy.BlockLeaderboardsAndStats;

    /// <summary>兼容旧字段：隔离态下任一受保护写入通道被拦截即为 true。</summary>
    public static bool BlockAchievementsAndLeaderboards => Policy.BlockAchievementsAndLeaderboards;

    /// <summary>最近一次隔离启动时是否从原版存档只读拷贝了初始隔离档。</summary>
    public static bool SeededFromVanilla { get; private set; }
    public static string SeededSourcePath { get; private set; } = string.Empty;
    public static string SeededTargetPath { get; private set; } = string.Empty;

    /// <summary>隔离期间游戏已开局或已读写过存档路径，内存态已混入联机数据。</summary>
    public static bool IsSessionTainted => Policy.IsSessionTainted;

    /// <summary>内存态已污染时关闭联机不会解除隔离，直到重启游戏才回到原版存档。</summary>
    public static bool IsStickyUntilRestart => Policy.IsStickyUntilRestart;

    private static int _achievementsBlocked;
    private static int _leaderboardsBlocked;
    private static int _statsBlocked;

    public static int AchievementsBlocked => Volatile.Read(ref _achievementsBlocked);
    public static int LeaderboardsBlocked => Volatile.Read(ref _leaderboardsBlocked);
    public static int StatsBlocked => Volatile.Read(ref _statsBlocked);

    public static (int Achievements, int Leaderboards, int Stats) GetComplianceBlockedCounts()
    {
        return (AchievementsBlocked, LeaderboardsBlocked, StatsBlocked);
    }

    public sealed record ComplianceProbeResult(int AchievementsDelta, int LeaderboardsDelta, int StatsDelta);

    /// <summary>
    /// 仅用于 DevBridge 验收：分别调用受保护的成就、排行榜与统计入口，
    /// 返回各拦截计数的增量，证明 Harmony Prefix 真实拦截且原逻辑未执行。
    /// 允许联机成就时跳过对真实 AchievementTracker 的探针写入，避免误触发测试账号成就。
    /// </summary>
    public static ComplianceProbeResult RunComplianceProbe()
    {
        if (!IsIsolationEnabled)
        {
            MelonLogger.Warning("[ComplianceProbe] refused: profile isolation is not active");
            return new ComplianceProbeResult(0, 0, 0);
        }
        int beforeA = AchievementsBlocked;
        int beforeL = LeaderboardsBlocked;
        int beforeS = StatsBlocked;

        if (BlockAchievements)
        {
            try
            {
                var tracker = new AchievementTracker();
                var title = Achievements.Title.DieFirstTime;
                tracker.AddCompleteTitle(ref title);
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[ComplianceProbe] achievement probe failed: {ex.Message}");
            }
        }
        else
        {
            MelonLogger.Msg("[ComplianceProbe] achievement probe skipped: co-op achievements allowed");
        }

        try
        {
            string statName = "DITD_COOP_PROBE_STAT";
            var stat = new IntSteamStat(ref statName);
            stat.TrySetStatValue(1);
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[ComplianceProbe] stat probe failed: {ex.Message}");
        }

        try
        {
            string leaderboardName = "DITD_COOP_PROBE_LB";
            string statName = "DITD_COOP_PROBE_LB_STAT";
            var stat = new IntSteamStat(ref statName);
            var board = new LeaderBoardData(ref leaderboardName, ref stat);
            board.UploadUserLeaderboardData(1, null, 0);
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[ComplianceProbe] leaderboard probe failed: {ex.Message}");
        }

        return new ComplianceProbeResult(
            AchievementsBlocked - beforeA,
            LeaderboardsBlocked - beforeL,
            StatsBlocked - beforeS);
    }

    /// <summary>由开局 Hook 调用：隔离期间只要开过局，内存里的 run 就属于联机档。</summary>
    public static void NotifyRunStarted()
    {
        if (!_probingSavePath) Policy.NotifyRunStarted();
    }

    /// <summary>
    /// 首次进入联机时，把原版存档只读拷贝为隔离初始档；仅当隔离档缺失且原版存档存在时执行一次，
    /// 先复制到 .seed.tmp 再原子移动到目标路径，绝不修改任何 SaveData_RELEASE*.bytes。
    /// </summary>
    public static bool SeedIsolatedSaveFromVanillaIfMissing(string originalPath, string isolatedPath)
    {
        lock (SeedSync)
        {
            IsolatedSaveSeedOutcome outcome = IsolatedSaveSeedCore.SeedIfMissing(originalPath, isolatedPath);
            if (outcome.Seeded)
            {
                string sourceName = Path.GetFileName(outcome.SourcePath);
                string targetName = Path.GetFileName(outcome.TargetPath);
                if (!SeededFromVanilla)
                {
                    SeededFromVanilla = true;
                    SeededSourcePath = sourceName;
                    SeededTargetPath = targetName;
                }
                MelonLogger.Msg($"[Profile] seeded isolated save from vanilla source={sourceName} target={targetName}");
                return true;
            }
            if (!string.IsNullOrEmpty(outcome.Error))
                MelonLogger.Warning($"[Profile] seed isolated save failed: {outcome.Error}");
            return false;
        }
    }

    public static void SetForceAllUnlocked(bool enabled)
    {
        Policy.SetForceAllUnlocked(enabled);
        // 非隔离态绝不篡改游戏全局解锁模式，避免影响单人原版体验
        if (Policy.IsIsolationEnabled)
            ApplyUnlockForceMode(enabled);
        MelonLogger.Msg($"[Profile] forceAllUnlocked={enabled} isolation={Policy.IsIsolationEnabled}");
    }

    public static void SetAllowAchievements(bool allow)
    {
        Policy.SetAllowAchievements(allow);
        MelonLogger.Msg($"[Profile] allowAchievementsInCoop={allow} blockAchievements={BlockAchievements} blockLeaderboardsAndStats={BlockLeaderboardsAndStats}");
    }

    public static void EnableProfileIsolation(
        string profileTag = "COOP",
        bool forceAllUnlocked = false,
        bool allowAchievements = false)
    {
        if (string.IsNullOrWhiteSpace(profileTag) || !ProfileTagPattern.IsMatch(profileTag))
            throw new ArgumentException("profileTag must be non-empty ASCII [a-zA-Z0-9_-]", nameof(profileTag));

        ActiveProfileTag = profileTag;
        Policy.Enable(forceAllUnlocked, allowAchievements);
        int activeSlot = 1;
        try
        {
            int current = SaveDataManager.CurrentActiveSlot;
            if (current > 0) activeSlot = current;
        }
        catch { }
        _seedTargetSlot = activeSlot;
        lock (SeedSync)
        {
            SeededFromVanilla = false;
            SeededSourcePath = string.Empty;
            SeededTargetPath = string.Empty;
        }

        ApplyUnlockForceMode(forceAllUnlocked);
        MelonLogger.Msg($"[Profile] isolation enabled tag={profileTag} forceAllUnlocked={forceAllUnlocked} allowAchievements={allowAchievements}");

        // 主动解析一次当前存档路径，确保首次进入联机即完成原版存档只读继承
        try
        {
            int slot = activeSlot;
            _probingSavePath = true;
            string? resolved;
            try { resolved = SaveDataManager.GetSavePath(slot); }
            finally { _probingSavePath = false; }
            if (!string.IsNullOrEmpty(resolved))
                MelonLogger.Msg($"[Profile] isolated save path ready: {resolved}");
        }
        catch (Exception ex)
        {
            _probingSavePath = false;
            MelonLogger.Warning($"[Profile] pre-resolve isolated save path failed: {ex.Message}");
        }
    }

    private static void ApplyUnlockForceMode(bool forceAllUnlocked)
    {
        try
        {
            Unlockables.ForceMode = forceAllUnlocked
                ? Unlockables.DebugForceMode.ForceAllUnlockedAndSeen
                : Unlockables.DebugForceMode.Default;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[Profile] failed to set Unlockables.ForceMode: {ex.Message}");
        }
    }

    public static void DisableProfileIsolation()
    {
        // 隔离只重定向存档路径，内存中的 SavedData/activeRunData 不会回滚。若隔离期间已开局或读写过存档，
        // 此时解除重定向会让下一次自动保存把联机数据写进原版存档，所以保持隔离到进程退出。
        if (!Policy.Disable())
        {
            MelonLogger.Warning("[Profile] isolation kept until game restart (co-op data already in memory)");
            return;
        }

        ApplyUnlockForceMode(false);
        MelonLogger.Msg("[Profile] isolation disabled");
    }

    public static void InstallPatches(SafePatchRegistry registry)
    {
        if (registry == null) throw new ArgumentNullException(nameof(registry));

        // GetSaveFileName 为 private static，在 IL2CPP 编译期可能被内联进 GetSavePath / get_SavePath /
        // get_GetSavedDataFilePath，因此四个路径出口全部挂 Postfix 以确保存档隔离 100% 生效。
        TryInstall(registry, "Profile.GetSaveFileName", typeof(SaveDataManager), "GetSaveFileName",
            new[] { typeof(int) }, postfix: nameof(GetSaveFileNamePostfix));

        TryInstall(registry, "Profile.GetSavePath", typeof(SaveDataManager), "GetSavePath",
            new[] { typeof(int) }, postfix: nameof(GetSavePathPostfix));

        TryInstall(registry, "Profile.get_SavePath", typeof(SaveDataManager), "get_SavePath",
            Array.Empty<Type>(), postfix: nameof(SavePathGetterPostfix));

        TryInstall(registry, "Profile.get_GetSavedDataFilePath", typeof(SaveDataManager), "get_GetSavedDataFilePath",
            Array.Empty<Type>(), postfix: nameof(SavePathGetterPostfix));

        TryInstall(registry, "Compliance.AddCompleteTitle", typeof(AchievementTracker), "AddCompleteTitle",
            new[] { typeof(Achievements.Title).MakeByRefType() }, prefix: nameof(AddCompleteTitlePrefix));

        // Steamworks 直接解锁入口独立于本地 AchievementTracker，同样需要在联机隔离态拦截。
        TryInstall(registry, "Compliance.AchievementsCompleteOnSteamworks", typeof(Achievements), "CompleteOnSteamworks",
            new[] { typeof(Achievements.Title) }, prefix: nameof(AchievementsCompleteOnSteamworksPrefix));

        TryInstall(registry, "Compliance.AchievementsRefreshAll", typeof(Achievements), "RefreshAllAchievements",
            Array.Empty<Type>(), prefix: nameof(AchievementsRefreshAllPrefix));

        TryInstall(registry, "Compliance.UploadUserLeaderboardData", typeof(LeaderBoardData), "UploadUserLeaderboardData",
            new[] { typeof(int), typeof(Il2CppStructArray<int>), typeof(int) }, prefix: nameof(UploadUserLeaderboardDataPrefix));

        TryInstall(registry, "Compliance.TrySetStatValue", typeof(IntSteamStat), "TrySetStatValue",
            new[] { typeof(int) }, prefix: nameof(TrySetStatValuePrefix));
    }

    private static void TryInstall(SafePatchRegistry registry, string id, Type targetType, string methodName, Type[] paramTypes,
        string? prefix = null, string? postfix = null)
    {
        try
        {
            MethodInfo? target = AccessTools.Method(targetType, methodName, paramTypes);
            if (target == null)
            {
                string missing = $"target not found: {targetType.FullName}.{methodName}";
                MelonLogger.Warning($"[Profile] {missing}");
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
            MelonLogger.Warning($"[Profile] install '{id}' failed: {ex.Message}");
            registry.RecordFailure(id, ex.Message);
        }
    }

    private static HarmonyMethod? ResolvePatchMethod(string? name, string id, SafePatchRegistry registry)
    {
        if (name == null) return null;
        MethodInfo? method = typeof(ProfileAndComplianceService).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic);
        if (method == null)
        {
            string missing = $"patch method not found: {name}";
            MelonLogger.Warning($"[Profile] {missing} for '{id}'");
            registry.RecordFailure(id, missing);
            return null;
        }
        return new HarmonyMethod(method);
    }

    private static void GetSaveFileNamePostfix(int slot, ref string __result)
    {
        try
        {
            if (!IsIsolationEnabled) return;
            if (!_probingSavePath) Policy.NotifyRunStarted();
            __result = BuildIsolatedFileName(__result, slot);
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[Profile] GetSaveFileName postfix failed: {ex.Message}");
        }
    }

    private static void GetSavePathPostfix(int slot, ref string __result)
    {
        try
        {
            if (!IsIsolationEnabled || string.IsNullOrEmpty(__result)) return;
            if (!_probingSavePath) Policy.NotifyRunStarted();
            __result = RewriteIsolatedFullPath(__result, slot);
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[Profile] GetSavePath postfix failed: {ex.Message}");
        }
    }

    private static void SavePathGetterPostfix(ref string __result)
    {
        try
        {
            if (!IsIsolationEnabled || string.IsNullOrEmpty(__result)) return;
            if (!_probingSavePath) Policy.NotifyRunStarted();
            int slot = 0;
            try { slot = SaveDataManager.CurrentActiveSlot; } catch { }
            __result = RewriteIsolatedFullPath(__result, slot);
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[Profile] SavePath getter postfix failed: {ex.Message}");
        }
    }

    private static string BuildIsolatedFileName(string? originalName, int slot)
    {
        string extension = string.IsNullOrEmpty(originalName) ? ".bytes" : Path.GetExtension(originalName);
        if (string.IsNullOrEmpty(extension)) extension = ".bytes";
        return $"SaveData_{ActiveProfileTag}_slot{slot}{extension}";
    }

    private static string RewriteIsolatedFullPath(string originalPath, int slot)
    {
        string? dir = Path.GetDirectoryName(originalPath);
        string fileName = BuildIsolatedFileName(Path.GetFileName(originalPath), slot);
        string isolatedPath = string.IsNullOrEmpty(dir) ? fileName : Path.Combine(dir, fileName);
        // 仅活动槽位允许首次只读继承，游戏探测其他槽位时不制造幽灵存档
        if (!string.IsNullOrEmpty(dir) && slot == _seedTargetSlot)
            SeedIsolatedSaveFromVanillaIfMissing(originalPath, isolatedPath);
        return isolatedPath;
    }

    private static bool AddCompleteTitlePrefix()
    {
        if (!Policy.ShouldBlockAchievement) return true;
        Interlocked.Increment(ref _achievementsBlocked);
        MelonLogger.Msg("[Compliance] blocked achievement write");
        return false;
    }

    private static bool AchievementsCompleteOnSteamworksPrefix()
    {
        if (!Policy.ShouldBlockAchievement) return true;
        Interlocked.Increment(ref _achievementsBlocked);
        MelonLogger.Msg("[Compliance] blocked Steamworks achievement unlock");
        return false;
    }

    private static bool AchievementsRefreshAllPrefix()
    {
        if (!Policy.ShouldBlockAchievement) return true;
        Interlocked.Increment(ref _achievementsBlocked);
        MelonLogger.Msg("[Compliance] blocked Steamworks achievement refresh");
        return false;
    }

    private static bool UploadUserLeaderboardDataPrefix()
    {
        if (!Policy.ShouldBlockLeaderboard) return true;
        Interlocked.Increment(ref _leaderboardsBlocked);
        MelonLogger.Msg("[Compliance] blocked leaderboard upload");
        return false;
    }

    private static bool TrySetStatValuePrefix()
    {
        if (!Policy.ShouldBlockStat) return true;
        Interlocked.Increment(ref _statsBlocked);
        MelonLogger.Msg("[Compliance] blocked steam stat write");
        return false;
    }
}
