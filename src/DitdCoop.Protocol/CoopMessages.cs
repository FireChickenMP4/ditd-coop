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

public sealed record EnemyStateDto(
    int Index,
    string Name,
    int BaseMaxHp,
    int ScaledMaxHp,
    int CurrentHp,
    int CurrentBlock,
    bool IsDead);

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
}

public sealed record CombatEffectIntentMessage(
    int BattleId,
    int TurnNumber,
    int SourcePlayerId,
    int EnemyIndex,
    CombatEffectKind EffectKind,
    int Amount,
    bool IgnoreBlock,
    bool ForceKill);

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
    string StateHash);

public sealed record TeammateStatusMessage(
    int PlayerId,
    int Hp,
    int MaxHp,
    int Block,
    int Energy,
    int HandCount,
    int BoardCount,
    bool IsDowned,
    bool IsReady);

// Client 主动请求 Host 重发权威快照与最近一次已释放屏障，用于丢包或状态卡死时恢复。
public sealed record ResyncRequestMessage(int BattleId, int TurnNumber, string Reason);
