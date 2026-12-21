using System;
using System.Linq;
using System.Collections.Generic;
using DitdCoop.Protocol;

namespace DitdCoop.Core;

/// <summary>一次敌方回合的受击规划：保留完整受击顺序，供多人扩展统一消费。</summary>
public sealed record EnemyAttackPlan(IReadOnlyList<PlayerId> OrderedDefenders, bool HitsAllPlayers);

public interface IEnemyTargetPolicy
{
    string PolicyId { get; }
    EnemyAttackPlan BuildTurnPlan(IReadOnlyList<PlayerId> aliveAttackOrder);
}

/// <summary>
/// 默认策略：按行动顺序依次命中所有存活玩家，保留原版单体受击逻辑并支持 N 人扩展。
/// </summary>
public sealed class AllPlayersOrderedPolicy : IEnemyTargetPolicy
{
    public const string DefaultPolicyId = "all-players-ordered";

    public string PolicyId => DefaultPolicyId;

    public EnemyAttackPlan BuildTurnPlan(IReadOnlyList<PlayerId> aliveAttackOrder)
    {
        ArgumentNullException.ThrowIfNull(aliveAttackOrder);
        PlayerId[] ordered = aliveAttackOrder.ToArray();
        return new EnemyAttackPlan(ordered, HitsAllPlayers: ordered.Length > 0);
    }
}
