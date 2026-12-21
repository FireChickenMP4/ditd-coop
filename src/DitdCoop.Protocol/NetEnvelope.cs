namespace DitdCoop.Protocol;

/// <summary>所有联机消息共用的信封结构，消息体以 JSON 字符串承载以保持兼容扩展。</summary>
public sealed class NetEnvelope
{
    public string MsgType { get; set; } = string.Empty;
    public long Seq { get; set; }
    public long Ack { get; set; }
    public int SenderId { get; set; }
    public long TimestampMs { get; set; }
    public string PayloadJson { get; set; } = string.Empty;
}
