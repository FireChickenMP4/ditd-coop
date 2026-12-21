using DitdCoop.Protocol;

namespace DitdCoop.Core;

public static class VersionHandshakeValidator
{
    /// <summary>逐项核验握手四元组，返回首个不匹配的具体字段原因。</summary>
    public static (bool Ok, string RejectReason) Validate(HelloMessage hello)
    {
        if (hello == null) return (false, "hello message is null");

        if (hello.ProtocolVersion != ProtocolVersions.ProtocolVersion)
            return (false, $"protocol_version mismatch: expected {ProtocolVersions.ProtocolVersion}, got {hello.ProtocolVersion}");

        if (hello.TargetGameVersion != ProtocolVersions.TargetGameVersion)
            return (false, $"target_game_version mismatch: expected {ProtocolVersions.TargetGameVersion}, got {hello.TargetGameVersion}");

        if (hello.FrameworkVersion != ProtocolVersions.FrameworkVersion)
            return (false, $"framework_version mismatch: expected {ProtocolVersions.FrameworkVersion}, got {hello.FrameworkVersion}");

        if (hello.CoopVersion != ProtocolVersions.CoopVersion)
            return (false, $"coop_version mismatch: expected {ProtocolVersions.CoopVersion}, got {hello.CoopVersion}");

        return (true, string.Empty);
    }
}
