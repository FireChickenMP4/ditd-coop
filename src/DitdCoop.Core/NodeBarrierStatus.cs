using System.Collections.Generic;

namespace DitdCoop.Core;

/// <summary>节点离场屏障状态快照：供 UI 展示谁已就绪、在等谁以及是否已放行。</summary>
public sealed record NodeBarrierStatus(
    int NodeSeq,
    string NodeType,
    int CoordX,
    int CoordY,
    IReadOnlyList<int> ReadyPlayers,
    IReadOnlyList<int> WaitingPlayers,
    bool Released);
