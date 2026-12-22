using System.Collections.Generic;

namespace DitdCoop.Protocol;

// 联机业务消息统一使用 record：System.Text.Json 直接通过主构造参数绑定同名属性，无需额外特性。
// 玩家与敌人列表均以可扩展的 List/PlayerId 表达，不硬编码双人。

public sealed record LobbyPlayerInfo(int PlayerId, string Name, string CharacterName, bool Ready);

public sealed record LobbyStateMessage(
    int MaxPlayers,
    string Difficulty,
    List<LobbyPlayerInfo> Players,
    List<int> AttackOrder);

public sealed record RunStartMessage(
    int SessionSeed,
    string Difficulty,
    List<LobbyPlayerInfo> Players,
    List<int> AttackOrder);

public sealed record ModifierStateDto(int ModifierType, int Value, int TurnsLeft);

public sealed record EnemyStateDto(
    int Index,
    string Name,
    int BaseMaxHp,
    int ScaledMaxHp,
    int CurrentHp,
    int CurrentBlock,
    bool IsDead,
    List<ModifierStateDto>? Modifiers = null,
    bool IsSummon = false);

public sealed record BattleInitMessage(
    int BattleId,
    int TurnNumber,
    List<EnemyStateDto> Enemies);

public enum CombatEffectKind
{
    Damage,
    ForceKill,
    SetBlock,
    Heal,
    BlockDelta,
    AddModifier,
    RemoveModifier,
    SetModifier,
}

public sealed record CombatEffectIntentMessage(
    int BattleId,
    int TurnNumber,
    int SourcePlayerId,
    int EnemyIndex,
    CombatEffectKind EffectKind,
    int Amount,
    bool IgnoreBlock,
    bool ForceKill,
    int ModifierType = 0,
    int ModifierTurns = 0);

public sealed record EnemyStateDeltaMessage(
    int BattleId,
    long Revision,
    List<EnemyStateDto> Enemies,
    bool AllEnemiesDefeated,
    string StateHash);

public enum TurnBarrierPhase
{
    SelectReady,
    EndTurn,
}

public sealed record TurnBarrierMessage(
    int BattleId,
    int TurnNumber,
    TurnBarrierPhase Phase,
    int PlayerId,
    bool Ready,
    string StateHash);

public sealed record TurnBarrierReleaseMessage(
    int BattleId,
    int TurnNumber,
    TurnBarrierPhase Phase,
    int NextTurnNumber,
    List<EnemyStateDto> Enemies,
    string StateHash,
    long Revision = 0);

public sealed record BoardSlotSyncDto(
    int X,
    int Y,
    bool Active,
    bool Locked,
    bool Occupied,
    string CompressedDice = "",
    string DiceType = "",
    int FaceIndex = 0,
    int FaceValue = 0,
    int EffectiveValue = 0,
    List<string>? Properties = null,
    int FromPlayerId = 0,
    float VisualX = 0f,
    float VisualY = 0f,
    bool HasVisualPos = false,
    float VisualWidth = 0f,
    float VisualHeight = 0f);

public sealed record HandDiceSyncDto(
    int HandIndex,
    string CompressedDice,
    string DiceType,
    int FaceIndex,
    int FaceValue,
    int EnergyCost,
    List<string>? Properties = null);

// 新增字段全部放在末尾并保持可选默认值，保证协议 0.4.0 旧端 JSON 兼容。
public sealed record TeammateStatusMessage(
    int PlayerId,
    int Hp,
    int MaxHp,
    int Block,
    int Energy,
    int HandCount,
    int BoardCount,
    bool IsDowned,
    bool IsReady,
    List<BoardSlotSyncDto>? BoardSlots = null,
    List<HandDiceSyncDto>? HandDice = null,
    string BoardVisualName = "",
    float BoardViewportWidth = 0f,
    float BoardViewportHeight = 0f);

// Client 主动请求 Host 重发权威快照与最近一次已释放屏障，用于丢包或状态卡死时恢复。
public sealed record ResyncRequestMessage(int BattleId, int TurnNumber, string Reason);

public sealed record AttackOrderUpdateMessage(List<int> AttackOrder);

public sealed record EnemyPhaseReadyMessage(int BattleId, int TurnNumber, string PhaseName, int PlayerId);

// ActiveDefenderPlayerId == 0 表示该敌方阶段全部完成或被跳过，所有玩家可以进入下一阶段。
public sealed record EnemyPhaseTurnGrantMessage(
    int BattleId,
    int TurnNumber,
    string PhaseName,
    int ActiveDefenderPlayerId,
    List<EnemyStateDto> Enemies,
    long Revision,
    string StateHash);

public sealed record EnemyPhaseTurnDoneMessage(int BattleId, int TurnNumber, string PhaseName, int PlayerId);

public sealed record EnemySummonedMessage(
    int BattleId,
    int TurnNumber,
    int LogicalIndex,
    string EnemyName,
    int BaseMaxHp,
    int CurrentBlock,
    int ScaledMaxHp);

public sealed record PlayerDownedMessage(int BattleId, int TurnNumber, int PlayerId, bool IsDowned);

public sealed record TeamDefeatedMessage(int BattleId, int TurnNumber, string Reason);

// 仅包含被免费 1 HP 复活的倒地玩家，幸存者不参与该映射也绝不扣血。
public sealed record BattleVictoryReviveMessage(int BattleId, Dictionary<int, int> RevivedPlayerHp);

public sealed record DonateHealthIntentMessage(
    string DonationId,
    int BattleId,
    int FromPlayerId,
    int ToPlayerId,
    int Amount);

public sealed record DonateHealthAppliedMessage(
    string DonationId,
    int BattleId,
    int FromPlayerId,
    int ToPlayerId,
    int AppliedAmount,
    int FromNewHp,
    int ToNewHp);

public sealed record GiftDicePlaceMessage(
    string GiftId,
    int BattleId,
    int TurnNumber,
    int FromPlayerId,
    int ToPlayerId,
    string CompressedDice,
    int FaceIndex,
    string DiceType,
    int FaceValue,
    int EnergyCost,
    int PreferredSlotX = -1,
    int PreferredSlotY = -1,
    IReadOnlyList<string>? Properties = null);

public sealed record GiftDiceAckMessage(
    string GiftId,
    int BattleId,
    int TurnNumber,
    int FromPlayerId,
    int ToPlayerId,
    int ActualSlotX,
    int ActualSlotY);

public sealed record GiftDiceRejectMessage(
    string GiftId,
    int BattleId,
    int TurnNumber,
    int FromPlayerId,
    int ToPlayerId,
    string Reason);

/// <summary>赠骰退回原因中需要适配层区别处理的固定取值。</summary>
public static class GiftRejectReasons
{
    /// <summary>
    /// SelectReady 放行时接收方仍未 Ack 的赠骰由 Host 统一退回：同时通知发送方（退还手牌与能量）
    /// 和接收方（若已落盘则移除）；此时屏障已放行，发送方无需也不应再取消 Ready。
    /// </summary>
    public const string UnconfirmedAtResolution = "unconfirmed_at_resolution";
}

public enum SupportEffectKind
{
    Block = 0,
    Heal = 1,
    HealFull = 2,
    Energy = 3,
    DrawDice = 4,
    AddPlayerModifier = 5,
}

public sealed record SupportEffectDto(
    SupportEffectKind Kind,
    int Amount,
    int ModifierType = 0);

public sealed record SupportPotionUseMessage(
    string SupportId,
    int BattleId,
    int TurnNumber,
    int FromPlayerId,
    int ToPlayerId,
    string PotionTitle,
    List<SupportEffectDto> Effects);

public sealed record SupportPotionAckMessage(
    string SupportId,
    int BattleId,
    int TurnNumber,
    int FromPlayerId,
    int ToPlayerId);

public sealed record SupportPotionRejectMessage(
    string SupportId,
    int BattleId,
    int TurnNumber,
    int FromPlayerId,
    int ToPlayerId,
    string Reason);

// Phase 3: 大厅角色/难度、地图领队、节点离场屏障、区域切换与整局结算消息。
public sealed record LobbyUpdateMessage(
    int PlayerId,
    string? Name = null,
    string? CharacterName = null,
    bool? Ready = null,
    string? Difficulty = null);

public sealed record MapMoveMessage(
    int MoveSeq,
    int AreaIndex,
    int TargetX,
    int TargetY,
    string TileType);

public sealed record NodeBarrierMessage(
    int NodeSeq,
    string NodeType,
    int CoordX,
    int CoordY,
    int PlayerId,
    bool Ready);

public sealed record NodeBarrierReleaseMessage(
    int NodeSeq,
    string NodeType,
    int CoordX,
    int CoordY);

public sealed record AreaTransitionMessage(
    int FromAreaIndex,
    int ToAreaIndex,
    string AreaTitle);

public sealed record RunFinishedMessage(
    bool Victory,
    string Reason,
    int AreaIndex,
    int BattlesWon);

// Phase 4: 断线重连快照与受击顺序请求（协议 0.4.0）。
public sealed record AttackOrderSwapRequestMessage(int PlayerId);

public sealed record NodeBarrierSnapshotDto(
    int NodeSeq,
    string NodeType,
    int CoordX,
    int CoordY,
    List<int> ReadyPlayers,
    List<int> WaitingPlayers,
    bool Released);

public sealed record EnemySnapshotDto(
    int Index,
    string Name,
    int BaseMaxHp,
    int ScaledMaxHp,
    int CurrentHp,
    int CurrentBlock,
    bool IsDead,
    List<ModifierStateDto>? Modifiers = null,
    bool IsSummon = false);

public sealed record GiftDiceSnapshotDto(
    string GiftId,
    int BattleId,
    int TurnNumber,
    int FromPlayerId,
    int ToPlayerId,
    string DiceType,
    int FaceValue,
    int EnergyCost,
    int SlotX,
    int SlotY,
    int Status,
    List<string>? Properties = null);

public sealed record BattleRejoinSnapshot(
    int BattleId,
    int TurnNumber,
    string TurnPhase,
    int EnemyRevision,
    string StateHash,
    List<EnemySnapshotDto> Enemies,
    List<int> DownedPlayerIds,
    List<int> ReadyPlayerIds,
    List<int> AttackOrder,
    List<GiftDiceSnapshotDto> ActiveGifts,
    int RejoiningPlayerLastHp,
    int RejoiningPlayerLastMaxHp,
    int RejoiningPlayerLastBlock);

public sealed record RunRejoinSnapshotMessage(
    string SessionToken,
    int SessionSeed,
    string Difficulty,
    int AreaIndex,
    string AreaTitle,
    int CurrentCoordX,
    int CurrentCoordY,
    int MapMoveSeq,
    int BattlesWon,
    List<LobbyPlayerInfo> Players,
    List<int> AttackOrder,
    NodeBarrierSnapshotDto? PendingNodeBarrier,
    BattleRejoinSnapshot? ActiveBattle);

public sealed record RejoinRequestMessage(
    int PlayerId,
    string? SessionToken,
    int LastKnownBattleId,
    int LastKnownRevision);

public sealed record RejoinCompleteMessage(
    int PlayerId,
    int BattleId,
    int AppliedRevision,
    string StateHash,
    bool UsedLocalSave);
