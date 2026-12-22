using System;
using DitdCoop.Protocol;
using MelonLoader;
using UnityEngine;

[assembly: MelonInfo(typeof(DitdCoop.GameAdapter.DitdCoopMod), "DITD Co-op", "0.3.0", "DITD Mod Contributors")]
[assembly: MelonGame("ATICO", "Die in the Dungeon")]

namespace DitdCoop.GameAdapter;

/// <summary>合作联机适配入口：初始化运行时控制器与极简 IMGUI 面板并驱动其主线程更新。</summary>
public class DitdCoopMod : MelonMod
{
    private CoopRuntimeController? _controller;
    private CoopOverlayUi? _overlay;

    public override void OnInitializeMelon()
    {
        LoggerInstance.Msg(
            $"DITD Co-op initialized: protocol={ProtocolVersions.ProtocolVersion}, " +
            $"framework={ProtocolVersions.FrameworkVersion}, coop={ProtocolVersions.CoopVersion}, " +
            $"targetGame={ProtocolVersions.TargetGameVersion}");

        try
        {
            KeyCode toggleKey = ResolveOverlayToggleKey();
            _controller = new CoopRuntimeController { OverlayToggleKey = toggleKey };
            _overlay = new CoopOverlayUi(_controller);
            LoggerInstance.Msg($"DITD Co-op overlay toggle key: {toggleKey}");
        }
        catch (Exception ex)
        {
            LoggerInstance.Error($"DITD Co-op init failed: {ex}");
        }
    }

    /// <summary>解析面板热键：环境变量 DITD_COOP_TOGGLE_KEY 优先，其次 MelonPreferences，默认 F9 避开原生 F8 反馈键。</summary>
    private KeyCode ResolveOverlayToggleKey()
    {
        KeyCode fallback = KeyCode.F9;
        string raw = "F9";
        try
        {
            MelonPreferences.CreateCategory("DitdCoop", "DITD Co-op");
            MelonPreferences_Entry<string> entry = MelonPreferences.CreateEntry(
                "DitdCoop",
                "OverlayToggleKey",
                "F9",
                "Overlay toggle hotkey");
            if (entry != null && !string.IsNullOrWhiteSpace(entry.Value))
                raw = entry.Value;
        }
        catch (Exception ex)
        {
            LoggerInstance.Warning($"DITD Co-op read MelonPreferences failed: {ex.Message}");
        }

        string? envOverride = Environment.GetEnvironmentVariable("DITD_COOP_TOGGLE_KEY");
        if (!string.IsNullOrWhiteSpace(envOverride))
            raw = envOverride.Trim();

        if (Enum.TryParse(raw, true, out KeyCode parsed) && Enum.IsDefined(typeof(KeyCode), parsed))
            return parsed;

        LoggerInstance.Warning($"DITD Co-op invalid overlay toggle key '{raw}', falling back to F9");
        return fallback;
    }

    public override void OnUpdate()
    {
        try
        {
            _controller?.OnUpdate();
        }
        catch (Exception ex)
        {
            LoggerInstance.Warning($"DITD Co-op OnUpdate failed: {ex.Message}");
        }
    }

    public override void OnGUI()
    {
        try
        {
            _overlay?.OnGui();
        }
        catch (Exception ex)
        {
            LoggerInstance.Warning($"DITD Co-op OnGUI failed: {ex.Message}");
        }
    }

    public override void OnApplicationQuit()
    {
        try
        {
            _controller?.Shutdown();
        }
        catch (Exception ex)
        {
            LoggerInstance.Warning($"DITD Co-op quit cleanup failed: {ex.Message}");
        }
    }
}
