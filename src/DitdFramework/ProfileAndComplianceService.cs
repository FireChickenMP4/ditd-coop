using System;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using HarmonyLib;
using Il2Cpp;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using MelonLoader;

namespace DitdFramework;

/// <summary>
/// 存档隔离、解锁托管与合规拦截：联机态切换独立存档前缀、开启全解锁，
/// 并阻止成就与 Steam 排行榜/统计写入，避免污染原版存档与官方数据。
/// </summary>
public static class ProfileAndComplianceService
{
    private static readonly Regex ProfileTagPattern = new("^[A-Za-z0-9_-]+$", RegexOptions.Compiled);

    public static bool IsIsolationEnabled { get; private set; }
    public static string ActiveProfileTag { get; private set; } = "COOP";
    public static bool BlockAchievementsAndLeaderboards { get; private set; }

    public static void EnableProfileIsolation(string profileTag = "COOP", bool forceAllUnlocked = true, bool blockAchievementsAndLeaderboards = true)
    {
        if (string.IsNullOrWhiteSpace(profileTag) || !ProfileTagPattern.IsMatch(profileTag))
            throw new ArgumentException("profileTag must be non-empty ASCII [a-zA-Z0-9_-]", nameof(profileTag));

        ActiveProfileTag = profileTag;
        IsIsolationEnabled = true;
        BlockAchievementsAndLeaderboards = blockAchievementsAndLeaderboards;

        try
        {
            Unlockables.ForceMode = forceAllUnlocked
                ? Unlockables.DebugForceMode.ForceAllUnlockedAndSeen
                : Unlockables.DebugForceMode.Default;
            MelonLogger.Msg($"[Profile] isolation enabled tag={profileTag} forceMode={Unlockables.ForceMode}");
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[Profile] failed to set Unlockables.ForceMode: {ex.Message}");
        }
    }

    public static void DisableProfileIsolation()
    {
        IsIsolationEnabled = false;
        BlockAchievementsAndLeaderboards = false;
        try
        {
            Unlockables.ForceMode = Unlockables.DebugForceMode.Default;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[Profile] failed to restore Unlockables.ForceMode: {ex.Message}");
        }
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
                MelonLogger.Warning($"[Profile] patch target not found: {targetType.FullName}.{methodName}");
                return;
            }

            HarmonyMethod? prefixMethod = ResolvePatchMethod(prefix, id);
            HarmonyMethod? postfixMethod = ResolvePatchMethod(postfix, id);
            if ((prefix != null && prefixMethod == null) || (postfix != null && postfixMethod == null)) return;

            registry.TryPatch(id, target, prefixMethod, postfixMethod);
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[Profile] install '{id}' failed: {ex.Message}");
        }
    }

    private static HarmonyMethod? ResolvePatchMethod(string? name, string id)
    {
        if (name == null) return null;
        MethodInfo? method = typeof(ProfileAndComplianceService).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic);
        if (method == null)
        {
            MelonLogger.Warning($"[Profile] patch method not found for '{id}': {name}");
            return null;
        }
        return new HarmonyMethod(method);
    }

    private static void GetSaveFileNamePostfix(int slot, ref string __result)
    {
        try
        {
            if (!IsIsolationEnabled) return;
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
        return string.IsNullOrEmpty(dir) ? fileName : Path.Combine(dir, fileName);
    }

    private static bool AddCompleteTitlePrefix()
    {
        return !BlockAchievementsAndLeaderboards;
    }

    private static bool UploadUserLeaderboardDataPrefix()
    {
        return !BlockAchievementsAndLeaderboards;
    }

    private static bool TrySetStatValuePrefix()
    {
        return !BlockAchievementsAndLeaderboards;
    }
}
