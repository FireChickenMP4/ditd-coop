using System;
using System.Collections.Generic;
using System.Linq;
using DitdCoop.Protocol;

namespace DitdCoop.Core;

/// <summary>
/// Host 节点离场屏障协调器：按 (NodeSeq, NodeType, CoordX, CoordY) 收集在线玩家就绪状态，
/// 全部就绪后仅释放一次；旧节点序号的重复消息不会重置当前节点屏障。
/// </summary>
public sealed class NodeBarrierCoordinator
{
    private readonly HashSet<PlayerId> _readyPlayers = new();

    private int _nodeSeq;
    private string _nodeType = string.Empty;
    private int _coordX;
    private int _coordY;
    private bool _hasKey;
    private bool _released;

    public bool HasKey => _hasKey;
    public bool IsReleased => _released;
    public int NodeSeq => _nodeSeq;
    public string NodeType => _nodeType;
    public int CoordX => _coordX;
    public int CoordY => _coordY;

    public IReadOnlyList<PlayerId> ReadyPlayers => _readyPlayers.OrderBy(p => p.Value).ToArray();

    /// <summary>清空当前节点上下文，供新一局或新区域初始化使用。</summary>
    public void Reset()
    {
        _readyPlayers.Clear();
        _nodeSeq = 0;
        _nodeType = string.Empty;
        _coordX = 0;
        _coordY = 0;
        _hasKey = false;
        _released = false;
    }

    /// <summary>切换到新的节点屏障上下文并清空 Ready 记录与释放标记。</summary>
    public void Reset(int nodeSeq, string nodeType, int coordX, int coordY)
    {
        _nodeSeq = nodeSeq;
        _nodeType = nodeType ?? string.Empty;
        _coordX = coordX;
        _coordY = coordY;
        _hasKey = true;
        _released = false;
        _readyPlayers.Clear();
    }

    public bool Matches(int nodeSeq, string nodeType, int coordX, int coordY)
    {
        return _hasKey
            && _nodeSeq == nodeSeq
            && string.Equals(_nodeType, nodeType ?? string.Empty, StringComparison.Ordinal)
            && _coordX == coordX
            && _coordY == coordY;
    }

    /// <summary>
    /// 更新某玩家就绪状态并在全部 activePlayers 就绪时返回 true（仅首次）。
    /// 传入更高序号或首条节点消息时自动重建上下文；旧序号消息直接忽略防串扰。
    /// </summary>
    public bool SetPlayerReady(
        int nodeSeq,
        string nodeType,
        int coordX,
        int coordY,
        PlayerId playerId,
        bool ready,
        IReadOnlyCollection<PlayerId> activePlayers)
    {
        ArgumentNullException.ThrowIfNull(activePlayers);

        string normalizedType = nodeType ?? string.Empty;
        if (!_hasKey)
        {
            Reset(nodeSeq, normalizedType, coordX, coordY);
        }
        else if (!Matches(nodeSeq, normalizedType, coordX, coordY))
        {
            if (nodeSeq <= _nodeSeq) return false;
            Reset(nodeSeq, normalizedType, coordX, coordY);
        }

        if (_released) return false;
        if (!activePlayers.Contains(playerId)) return false;

        if (ready) _readyPlayers.Add(playerId);
        else _readyPlayers.Remove(playerId);

        return TryReleaseIfAllReady(activePlayers);
    }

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

    public IReadOnlyList<PlayerId> WaitingPlayers(IReadOnlyCollection<PlayerId> activePlayers)
    {
        ArgumentNullException.ThrowIfNull(activePlayers);
        return activePlayers.Where(p => !_readyPlayers.Contains(p)).OrderBy(p => p.Value).ToArray();
    }
}
