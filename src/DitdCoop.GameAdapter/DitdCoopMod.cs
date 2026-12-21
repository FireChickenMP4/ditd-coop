using System;
using DitdCoop.Protocol;
using MelonLoader;

[assembly: MelonInfo(typeof(DitdCoop.GameAdapter.DitdCoopMod), "DITD Co-op", "0.1.0", "DITD Mod Contributors")]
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
            _controller = new CoopRuntimeController();
            _overlay = new CoopOverlayUi(_controller);
        }
        catch (Exception ex)
        {
            LoggerInstance.Error($"DITD Co-op init failed: {ex}");
        }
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
