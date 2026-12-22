using System;
using System.Reflection;
using HarmonyLib;
using Il2Cpp;
using MelonLoader;

namespace DitdFramework;

/// <summary>
/// 强制 Seed 覆写服务：在 SeedSystem 初始化与开局出口把种子锁定为指定值，
/// 用于多人联机时保证各端初始随机源一致。999 是全新存档首局固定种子，不在此覆盖。
/// </summary>
public static class SeedOverrideService
{
    private static readonly object Sync = new();
    private static int? _forcedSeed;

    public static int? ForcedSeed
    {
        get { lock (Sync) return _forcedSeed; }
    }

    public static void SetForcedSeed(int? seed)
    {
        if (seed.HasValue && (seed.Value < 0 || seed.Value == 999))
            throw new ArgumentOutOfRangeException(nameof(seed), "forced seed must be >= 0 and != 999");

        lock (Sync) _forcedSeed = seed;
    }

    public static void InstallPatches(SafePatchRegistry registry)
    {
        if (registry == null) throw new ArgumentNullException(nameof(registry));

        TryInstall(registry, "SeedOverride.InitSeed", typeof(SeedSystem), "InitSeed", null, nameof(InitSeedPostfix));
        TryInstall(registry, "SeedOverride.StartRun", typeof(SeedSystem), "StartRun",
            new[] { typeof(RunInfo.NewRunData), typeof(ActiveCustomRun) }, nameof(StartRunPostfix));
    }

    private static void TryInstall(SafePatchRegistry registry, string id, Type targetType, string methodName, Type[]? paramTypes, string postfix)
    {
        try
        {
            MethodInfo? target = paramTypes == null
                ? AccessTools.Method(targetType, methodName)
                : AccessTools.Method(targetType, methodName, paramTypes);
            if (target == null)
            {
                string missing = $"target not found: {targetType.FullName}.{methodName}";
                MelonLogger.Warning($"[SeedOverride] {missing}");
                registry.RecordFailure(id, missing);
                return;
            }

            MethodInfo? postfixMethod = typeof(SeedOverrideService).GetMethod(postfix, BindingFlags.Static | BindingFlags.NonPublic);
            if (postfixMethod == null)
            {
                string missing = $"patch method not found: {postfix}";
                MelonLogger.Warning($"[SeedOverride] {missing}");
                registry.RecordFailure(id, missing);
                return;
            }

            registry.TryPatch(id, target, postfix: new HarmonyMethod(postfixMethod));
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SeedOverride] install '{id}' failed: {ex.Message}");
            registry.RecordFailure(id, ex.Message);
        }
    }

    private static void InitSeedPostfix(SeedSystem __instance)
    {
        ApplyForcedSeed(__instance, "InitSeed");
    }

    private static void StartRunPostfix(SeedSystem __instance)
    {
        ProfileAndComplianceService.NotifyRunStarted();
        ApplyForcedSeed(__instance, "StartRun");
    }

    private static void ApplyForcedSeed(SeedSystem? instance, string source)
    {
        try
        {
            if (instance == null) return;
            int? forced = ForcedSeed;
            if (!forced.HasValue) return;

            int seed = forced.Value;
            instance.ForceSeed(ref seed);
            instance.seed = seed;
            MelonLogger.Msg($"[SeedOverride] applied seed={seed} after {source}");
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SeedOverride] apply after {source} failed: {ex.Message}");
        }
    }
}
