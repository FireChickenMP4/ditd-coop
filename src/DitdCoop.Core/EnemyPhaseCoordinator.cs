using System;
using System.Collections.Generic;
using System.Linq;

namespace DitdCoop.Core;

/// <summary>一次敌方阶段状态推进的结果，供会话层决定是否广播新的 EnemyPhaseTurnGrant。</summary>
public sealed record EnemyPhaseStep(bool Completed, int ActiveDefenderPlayerId, bool GrantIssued)
{
    public static readonly EnemyPhaseStep Idle = new(false, 0, false);

    /// <summary>阶段结束或新授权都需要让双端收到权威 Grant 消息。</summary>
    public bool NeedsBroadcast => Completed || GrantIssued;
}

/// <summary>
/// 纯规则协调器：管理一次敌方阶段内按受击顺序逐个授予防御者行动权，
/// 并处理玩家倒地、全部敌人被反伤击杀等提前结束场景，防止任何一端无限等待。
/// </summary>
public sealed class EnemyPhaseCoordinator
{
    private readonly List<int> _orderedDefenders = new();
    private readonly HashSet<int> _readyPlayers = new();
    private readonly HashSet<int> _downedPlayers = new();

    private bool _hasContext;
    private bool _completed;
    private int _currentIndex = -1;
    private int _activeDefenderPlayerId;

    public int BattleId { get; private set; }
    public int TurnNumber { get; private set; }
    public string PhaseName { get; private set; } = string.Empty;
    public bool HasContext => _hasContext;
    public bool Completed => _completed;
    public bool IsCompleted => _completed;
    public int ActiveDefenderPlayerId => _activeDefenderPlayerId;
    public IReadOnlyList<int> OrderedDefenders => _orderedDefenders.ToArray();

    public EnemyPhaseCoordinator()
    {
    }

    public EnemyPhaseCoordinator(
        int battleId,
        int turnNumber,
        string phaseName,
        IReadOnlyList<int> orderedAliveDefenders)
    {
        Begin(battleId, turnNumber, phaseName, orderedAliveDefenders);
    }

    public bool Matches(int battleId, int turnNumber, string phaseName) =>
        _hasContext && BattleId == battleId && TurnNumber == turnNumber && PhaseName == phaseName;

    public void Reset()
    {
        _hasContext = false;
        _completed = false;
        _currentIndex = -1;
        _activeDefenderPlayerId = 0;
        BattleId = 0;
        TurnNumber = 0;
        PhaseName = string.Empty;
        _orderedDefenders.Clear();
        _readyPlayers.Clear();
        _downedPlayers.Clear();
    }

    /// <summary>
    /// 开启一个新的敌方阶段；单一活跃玩家视为天然就绪，立刻获得行动权。
    /// </summary>
    public EnemyPhaseStep Begin(
        int battleId,
        int turnNumber,
        string phaseName,
        IReadOnlyList<int> orderedAliveDefenders)
    {
        ArgumentNullException.ThrowIfNull(orderedAliveDefenders);

        _hasContext = true;
        BattleId = battleId;
        TurnNumber = turnNumber;
        PhaseName = phaseName ?? string.Empty;
        _completed = false;
        _currentIndex = -1;
        _activeDefenderPlayerId = 0;
        _readyPlayers.Clear();
        _downedPlayers.Clear();
        _orderedDefenders.Clear();

        foreach (int playerId in orderedAliveDefenders)
        {
            if (playerId > 0 && !_orderedDefenders.Contains(playerId))
                _orderedDefenders.Add(playerId);
        }

        if (_orderedDefenders.Count == 0)
        {
            _completed = true;
            return new EnemyPhaseStep(true, 0, false);
        }

        if (_orderedDefenders.Count == 1)
            return GrantFirstAlive();

        return EnemyPhaseStep.Idle;
    }

    /// <summary>记录玩家已进入该敌方阶段，全部存活防御者就绪后授予首位行动权。</summary>
    public EnemyPhaseStep MarkReady(int playerId)
    {
        if (!_hasContext || _completed) return EnemyPhaseStep.Idle;
        if (!_orderedDefenders.Contains(playerId) || _downedPlayers.Contains(playerId))
            return CurrentIdle();
        if (_activeDefenderPlayerId != 0) return CurrentIdle();

        _readyPlayers.Add(playerId);
        return TryGrantIfReady();
    }

    /// <summary>当前防御者完成本地敌方阶段后推进到下一位存活防御者。</summary>
    public EnemyPhaseStep MarkTurnDone(int playerId)
    {
        if (!_hasContext || _completed) return EnemyPhaseStep.Idle;
        if (_activeDefenderPlayerId == 0 || playerId != _activeDefenderPlayerId)
            return CurrentIdle();

        return AdvanceAfterCurrent();
    }

    /// <summary>
    /// 标记玩家倒地：若其正在等待或正持有行动权则立即跳过，
    /// 避免其他存活玩家在屏障或敌方阶段被倒地玩家永久卡住。
    /// </summary>
    public EnemyPhaseStep MarkPlayerDowned(int playerId)
    {
        if (!_hasContext || _completed) return EnemyPhaseStep.Idle;

        _downedPlayers.Add(playerId);
        _readyPlayers.Remove(playerId);

        if (_activeDefenderPlayerId == 0)
            return TryGrantIfReady();

        if (playerId != _activeDefenderPlayerId)
            return CurrentIdle();

        return AdvanceAfterCurrent();
    }

    /// <summary>全部敌人已死亡时强制结束当前敌方阶段，后续未受击玩家不再获得行动权。</summary>
    public EnemyPhaseStep CompleteByAllEnemiesDefeated()
    {
        if (!_hasContext || _completed) return EnemyPhaseStep.Idle;
        _completed = true;
        _activeDefenderPlayerId = 0;
        _currentIndex = -1;
        return new EnemyPhaseStep(true, 0, false);
    }

    private EnemyPhaseStep TryGrantIfReady()
    {
        List<int> alive = _orderedDefenders
            .Where(id => !_downedPlayers.Contains(id))
            .ToList();
        if (alive.Count == 0)
        {
            _completed = true;
            _activeDefenderPlayerId = 0;
            return new EnemyPhaseStep(true, 0, false);
        }

        // 只剩一名存活玩家时无需等待其 Ready 上报，直接视为就绪避免死等
        if (alive.Count == 1)
            return GrantPlayer(alive[0]);

        foreach (int id in alive)
        {
            if (!_readyPlayers.Contains(id)) return CurrentIdle();
        }
        return GrantPlayer(alive[0]);
    }

    private EnemyPhaseStep GrantFirstAlive()
    {
        List<int> alive = _orderedDefenders
            .Where(id => !_downedPlayers.Contains(id))
            .ToList();
        if (alive.Count == 0)
        {
            _completed = true;
            _activeDefenderPlayerId = 0;
            return new EnemyPhaseStep(true, 0, false);
        }
        return GrantPlayer(alive[0]);
    }

    private EnemyPhaseStep GrantPlayer(int playerId)
    {
        _currentIndex = _orderedDefenders.IndexOf(playerId);
        _activeDefenderPlayerId = playerId;
        return new EnemyPhaseStep(false, playerId, true);
    }

    private EnemyPhaseStep AdvanceAfterCurrent()
    {
        for (int i = _currentIndex + 1; i < _orderedDefenders.Count; i++)
        {
            int candidate = _orderedDefenders[i];
            if (_downedPlayers.Contains(candidate)) continue;
            _currentIndex = i;
            _activeDefenderPlayerId = candidate;
            return new EnemyPhaseStep(false, candidate, true);
        }

        _completed = true;
        _activeDefenderPlayerId = 0;
        _currentIndex = -1;
        return new EnemyPhaseStep(true, 0, false);
    }

    private EnemyPhaseStep CurrentIdle() =>
        _activeDefenderPlayerId == 0
            ? EnemyPhaseStep.Idle
            : new EnemyPhaseStep(false, _activeDefenderPlayerId, false);
}
