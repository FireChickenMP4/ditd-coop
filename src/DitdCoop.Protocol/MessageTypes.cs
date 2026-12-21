namespace DitdCoop.Protocol;

/// <summary>信封 MsgType 常量，集中定义避免两端字符串拼写漂移。</summary>
public static class MessageTypes
{
    public const string Hello = "Hello";
    public const string HelloAck = "HelloAck";
    public const string Ping = "Ping";
    public const string Pong = "Pong";
    public const string LobbyState = "LobbyState";
    public const string RunStart = "RunStart";
    public const string BattleInit = "BattleInit";
    public const string CombatEffectIntent = "CombatEffectIntent";
    public const string EnemyStateDelta = "EnemyStateDelta";
    public const string TurnBarrier = "TurnBarrier";
    public const string TurnBarrierRelease = "TurnBarrierRelease";
    public const string TeammateStatus = "TeammateStatus";
    public const string ResyncRequest = "ResyncRequest";
}
