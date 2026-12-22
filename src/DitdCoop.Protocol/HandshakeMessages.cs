namespace DitdCoop.Protocol;

/// <summary>客户端握手请求，携带完整四元组版本与显示名。</summary>
public sealed class HelloMessage
{
    public string ProtocolVersion { get; set; } = string.Empty;
    public string TargetGameVersion { get; set; } = string.Empty;
    public string FrameworkVersion { get; set; } = string.Empty;
    public string CoopVersion { get; set; } = string.Empty;
    public string PlayerName { get; set; } = string.Empty;
    public string? RejoinToken { get; set; }
    public int? RequestedPlayerId { get; set; }
}

/// <summary>主机对握手的响应；拒绝时 AssignedPlayerId 无意义。</summary>
public sealed class HelloAckMessage
{
    public bool Accepted { get; set; }
    public int AssignedPlayerId { get; set; }
    public string RejectReason { get; set; } = string.Empty;
    public string HostGameVersion { get; set; } = string.Empty;
    public bool IsRejoin { get; set; }
    public string? SessionToken { get; set; }
}

public sealed class PingMessage
{
    public long Nonce { get; set; }
}

public sealed class PongMessage
{
    public long Nonce { get; set; }
}
