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
    public const string AttackOrderUpdate = "AttackOrderUpdate";
    public const string AttackOrderSwapRequest = "AttackOrderSwapRequest";
    public const string RejoinRequest = "RejoinRequest";
    public const string RunRejoinSnapshot = "RunRejoinSnapshot";
    public const string RejoinComplete = "RejoinComplete";
    public const string EnemyPhaseReady = "EnemyPhaseReady";
    public const string EnemyPhaseTurnGrant = "EnemyPhaseTurnGrant";
    public const string EnemyPhaseTurnDone = "EnemyPhaseTurnDone";
    public const string EnemySummoned = "EnemySummoned";
    public const string PlayerDowned = "PlayerDowned";
    public const string TeamDefeated = "TeamDefeated";
    public const string BattleVictoryRevive = "BattleVictoryRevive";
    public const string DonateHealthIntent = "DonateHealthIntent";
    public const string DonateHealthApplied = "DonateHealthApplied";
    public const string GiftDicePlace = "GiftDicePlace";
    public const string GiftDiceAck = "GiftDiceAck";
    public const string GiftDiceReject = "GiftDiceReject";
    public const string SupportPotionUse = "SupportPotionUse";
    public const string SupportPotionAck = "SupportPotionAck";
    public const string SupportPotionReject = "SupportPotionReject";
    public const string LobbyUpdate = "LobbyUpdate";
    public const string MapMove = "MapMove";
    public const string NodeBarrier = "NodeBarrier";
    public const string NodeBarrierRelease = "NodeBarrierRelease";
    public const string AreaTransition = "AreaTransition";
    public const string RunFinished = "RunFinished";
}
