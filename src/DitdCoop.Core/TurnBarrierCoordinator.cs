using System;
using System.Collections.Generic;
using DitdCoop.Protocol;

namespace DitdCoop.Core;

/// <summary>
/// Host 回合屏障协调器：按 (BattleId, TurnNumber, Phase) 收集 Ready 集合，
/// 同一屏障只释放一次，防止重复广播造成双端状态机重复推进。
/// </summary>
public sealed class TurnBarrierCoordinator
{
    private readonly HashSet<PlayerId> _readyPlayers = new();

    private int _battleId;
    private int _turnNumber;
    private TurnBarrierPhase _phase;
    private bool _hasKey;
    private bool _released;

    public TurnBarrierPhase CurrentPhase => _phase;
    public int BattleId => _battleId;
    public int TurnNumber => _turnNumber;
    public bool IsReleased => _released;
    public bool HasKey => _hasKey;

    /// <summary>切换到新的屏障上下文并清空 Ready 记录与释放标记。</summary>
    public void Reset(int battleId, int turnNumber, TurnBarrierPhase phase)
    {
        _battleId = battleId;
        _turnNumber = turnNumber;
        _phase = phase;
        _hasKey = true;
        _released = false;
        _readyPlayers.Clear();
    }

    /// <summary>
    /// 更新某玩家 Ready 状态；当 activePlayers 非空且全部就绪时返回 true（仅首次）。
    /// 支持 ready=false 取消就绪，便于 UI 撤回。
    /// </summary>
    public bool SetPlayerReady(
        int battleId,
        int turnNumber,
        TurnBarrierPhase phase,
        PlayerId playerId,
        bool ready,
        IReadOnlyCollection<PlayerId> activePlayers)
    {
        ArgumentNullException.ThrowIfNull(activePlayers);

        if (!_hasKey)
        {
            Reset(battleId, turnNumber, phase);
        }
        else if (_battleId != battleId || _turnNumber != turnNumber || _phase != phase)
        {
            // 过期屏障阶段的 Ready 消息直接忽略，避免把已推进的屏障重置回旧阶段
            return false;
        }

        if (_released) return false;

        if (ready) _readyPlayers.Add(playerId);
        else _readyPlayers.Remove(playerId);

        return TryReleaseIfAllReady(activePlayers);
    }

    /// <summary>
    /// 在玩家存活集合变化（例如有人倒地）后重新检查当前屏障是否可由剩余玩家放行，
    /// 不改变已就绪集合，且同一屏障只释放一次。
    /// </summary>
    public bool TryReleaseIfAllReady(IReadOnlyCollection<PlayerId> activePlayers)
    {
        ArgumentNullException.ThrowIfNull(activePlayers);

        if (!_hasKey || _released) return false;
        if (activePlayers.Count == 0) return false;

        foreach (PlayerId active in activePlayers)
        {
            if (!_readyPlayers.Contains(active)) return false;
        }

        _released = true;
        return true;
    }

    public bool IsPlayerReady(PlayerId playerId) => _readyPlayers.Contains(playerId);
}
