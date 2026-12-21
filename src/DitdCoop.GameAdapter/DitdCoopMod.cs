using DitdCoop.Protocol;
using MelonLoader;

[assembly: MelonInfo(typeof(DitdCoop.GameAdapter.DitdCoopMod), "DITD Co-op", "0.1.0", "DITD Mod Contributors")]
[assembly: MelonGame("ATICO", "Die in the Dungeon")]

namespace DitdCoop.GameAdapter;

/// <summary>合作适配入口骨架：Phase 0 仅记录版本信息，后续阶段再挂接游戏 Patch。</summary>
public class DitdCoopMod : MelonMod
{
    public override void OnInitializeMelon()
    {
        LoggerInstance.Msg(
            $"DITD Co-op initialized: protocol={ProtocolVersions.ProtocolVersion}, " +
            $"framework={ProtocolVersions.FrameworkVersion}, coop={ProtocolVersions.CoopVersion}, " +
            $"targetGame={ProtocolVersions.TargetGameVersion}");
    }
}
