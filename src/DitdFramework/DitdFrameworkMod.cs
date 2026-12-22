using System;
using HarmonyLib;
using MelonLoader;

[assembly: MelonInfo(typeof(DitdFramework.DitdFrameworkMod), "DITD Framework", "0.2.0", "DITD Mod Contributors")]
[assembly: MelonGame("ATICO", "Die in the Dungeon")]
[assembly: MelonPriority(-100)]

namespace DitdFramework;

/// <summary>框架入口 Mod：初始化主线程调度器并输出版本自检结果，不安装侵入性游戏补丁。</summary>
public class DitdFrameworkMod : MelonMod
{
    public static MainThreadDispatcher Dispatcher { get; } = new();
    public static SafePatchRegistry? PatchRegistry { get; private set; }

    public override void OnInitializeMelon()
    {
        PatchRegistry = new SafePatchRegistry(HarmonyInstance);

        try
        {
            GameVersionCheck check = GameVersionGuard.Verify();
            if (check.Ok)
                LoggerInstance.Msg($"DITD Framework initialized: {check.Message}");
            else
                LoggerInstance.Warning($"DITD Framework initialized with warnings: {check.Message}");
        }
        catch (Exception ex)
        {
            LoggerInstance.Warning($"DITD Framework version check failed: {ex.Message}");
        }
    }

    public override void OnLateInitializeMelon()
    {
        if (PatchRegistry == null)
        {
            LoggerInstance.Warning("DITD Framework late init skipped: PatchRegistry is null");
            return;
        }

        ProfileAndComplianceService.InstallPatches(PatchRegistry);
        SeedOverrideService.InstallPatches(PatchRegistry);
        GameEventHub.InstallPatches(PatchRegistry);

        LoggerInstance.Msg($"DITD Framework patches installed: succeeded={PatchRegistry.SuccessCount} failed={PatchRegistry.FailureCount}");

        try
        {
            if (string.Equals(Environment.GetEnvironmentVariable("DITD_COOP_ISOLATION"), "1", StringComparison.Ordinal))
            {
                bool forceUnlock = string.Equals(Environment.GetEnvironmentVariable("DITD_COOP_FORCE_UNLOCK"), "1", StringComparison.Ordinal);
                ProfileAndComplianceService.EnableProfileIsolation("COOP", forceAllUnlocked: forceUnlock, allowAchievements: false);
                LoggerInstance.Msg($"DITD_COOP_ISOLATION=1 detected: profile isolation enabled forceAllUnlocked={forceUnlock}");
            }
        }
        catch (Exception ex)
        {
            LoggerInstance.Warning($"DITD Framework profile isolation init failed: {ex.Message}");
        }
    }

    public override void OnUpdate()
    {
        Dispatcher.Pump();
    }
}
