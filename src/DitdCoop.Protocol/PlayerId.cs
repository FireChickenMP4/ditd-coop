namespace DitdCoop.Protocol;

/// <summary>稳定的玩家编号值类型，避免在协议与规则间误传裸 int。</summary>
public readonly record struct PlayerId(int Value);
