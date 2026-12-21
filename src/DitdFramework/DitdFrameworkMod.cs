using System;
using HarmonyLib;
using MelonLoader;

[assembly: MelonInfo(typeof(DitdFramework.DitdFrameworkMod), "DITD Framework", "0.1.0", "DITD Mod Contributors")]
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

    public override void OnUpdate()
    {
        Dispatcher.Pump();
    }
}
