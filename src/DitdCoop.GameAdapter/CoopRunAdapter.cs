using System;
using System.Collections.Generic;
using System.Linq;
using DitdCoop.Core;
using DitdCoop.Protocol;
using DitdFramework;
using Il2Cpp;
using MelonLoader;

namespace DitdCoop.GameAdapter;

/// <summary>
/// Run 级合作适配器：负责 4 角色开局、Host 领队选路、节点离场屏障、区域切换与整局结算，
/// 与 CoopBattleAdapter 分离以保持战斗桥接层聚焦，避免单文件继续膨胀。
/// </summary>
public sealed class CoopRunAdapter : System.IDisposable
{
    private const double NodeBarrierWatchdogDelaySeconds = 3.0;
    private const double NodeBarrierWatchdogIntervalSeconds = 3.0;
    private const double MapMoveRetryIntervalMs = 250.0;
    private const double MapMoveDiagnosticThresholdSeconds = 15.0;

    private readonly CoopSession _session;
    private readonly CoopBattleAdapter _battleAdapter;
    private readonly Queue<Action> _deferredSceneActions = new();
    private readonly Queue<MapMoveMessage> _pendingMapMoves = new();
    private readonly HashSet<int> _queuedMapMoveSeqs = new();
    private readonly HashSet<(int AreaIndex, int X, int Y, string NodeType)> _completedNodeKeys = new();
    private readonly List<int> _nodeReadyPlayers = new();
    private readonly List<int> _nodeWaitingPlayers = new();

    private bool _disposed;
    private bool _nodeBarrierWait8sLogged;
    private bool _drainingDeferred;
    private int _battlesWon;
    private bool _runFinished;
    private bool _runFinishedNotified;
    private string _lastRunSummary = string.Empty;
    private string _statusNotice = string.Empty;
    private int _lastAreaIndex;
    private string _lastAreaTitle = string.Empty;
    private long _lastPollMs;

    private int _lastProcessedMapMoveSeq;
    private int _currentMapMoveAttemptSeq;
    private long _mapMoveAttemptStartMs = -1;
    private long _lastMapMoveRetryMs;
    private long _lastMapMoveDiagLogMs;

    private int _nextNodeSeq;
    private (int AreaIndex, int X, int Y, string NodeType)? _currentNodeKey;
    private string _currentHookType = string.Empty;
    private string _currentNodeType = string.Empty;
    private int _currentNodeSeq;
    private bool _nodeExitWaiting;
    private bool _replayingNodeFinish;
    private long _nodeWaitStartMs = -1;
    private long _lastNodeResendMs;
    private (int AreaIndex, int X, int Y, string NodeType)? _allowNodeExitKey;

    private string _lastGameState = string.Empty;
    private string _lastMapState = string.Empty;
    private string _lastCheckpointKey = string.Empty;
    private long _lastCheckpointMs;
    private int _currentCoordX;
    private int _currentCoordY;
    private string _currentTileType = string.Empty;

    public CoopRunAdapter(CoopSession session, CoopBattleAdapter battleAdapter)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _battleAdapter = battleAdapter ?? throw new ArgumentNullException(nameof(battleAdapter));

        GameEventHub.MapTileClicking += OnMapTileClicking;
        GameEventHub.MapTileClicked += OnMapTileClicked;
        GameEventHub.MapAreaFinishing += OnMapAreaFinishing;
        GameEventHub.BattleRewardFinishing += OnBattleRewardFinishing;
        GameEventHub.ShopFinishing += OnShopFinishing;
        GameEventHub.EventFinishing += OnEventFinishing;
        GameEventHub.LootFinishing += OnLootFinishing;
        GameEventHub.TileActionFinishing += OnTileActionFinishing;
        GameEventHub.GameStateEntered += OnGameStateEntered;

        _session.RunStartReceived += OnRunStartReceived;
        _session.MapMoveReceived += OnMapMoveReceived;
        _session.NodeBarrierUpdated += OnNodeBarrierUpdated;
        _session.NodeBarrierReleased += OnNodeBarrierReleased;
        _session.AreaTransitionReceived += OnAreaTransitionReceived;
        _session.RunFinishedReceived += OnRunFinishedReceived;
        _session.PeerDisconnected += OnPeerDisconnected;
        _session.PeerRejoined += OnPeerRejoined;
    }

    public bool NodeBarrierWaiting => _nodeExitWaiting;
    public string NodeBarrierType => _currentNodeType;
    public int NodeBarrierSeq => _currentNodeSeq;
    public int NodeBarrierCoordX => _currentNodeKey.HasValue ? _currentNodeKey.Value.X : 0;
    public int NodeBarrierCoordY => _currentNodeKey.HasValue ? _currentNodeKey.Value.Y : 0;
    public int BattlesWon => _battlesWon;
    public bool RunFinished => _runFinished;
    public string LastRunSummary => _lastRunSummary;
    public IReadOnlyList<int> NodeReadyPlayers => _nodeReadyPlayers;
    public IReadOnlyList<int> NodeWaitingPlayers => _nodeWaitingPlayers;
    public string LastGameState => _lastGameState;
    public string LastMapState => _lastMapState;
    public int CurrentCoordX => _currentCoordX;
    public int CurrentCoordY => _currentCoordY;
    public string StatusNotice => ComputeStatusNotice();

    public void ProcessDeferredActions()
    {
        if (_disposed || _drainingDeferred) return;
        _drainingDeferred = true;
        try
        {
            while (_deferredSceneActions.Count > 0)
            {
                if (!_deferredSceneActions.TryDequeue(out Action? action) || action == null) continue;
                try { action(); }
                catch (Exception ex) { MelonLogger.Warning($"[CoopRunAdapter] deferred action failed: {ex.Message}"); }
            }
        }
        finally
        {
            _drainingDeferred = false;
        }
    }

    /// <summary>由控制器每帧调用：轮询地图状态、驱动 Client 远端选路重试与节点屏障看门狗。</summary>
    public void Update()
    {
        if (_disposed) return;
        try
        {
            long now = Environment.TickCount64;
            if (now - _lastPollMs >= 300)
            {
                _lastPollMs = now;
                PollMapStatus(now);
            }
            ProcessPendingMapMoves(now);
            UpdateNodeBarrierWatchdog(now);
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopRunAdapter] Update failed: {ex.Message}");
        }
    }

    public void ForceUnlockLocalBarriers(string reason)
    {
        try
        {
            if (!_nodeExitWaiting) return;
            if (!_currentNodeKey.HasValue)
            {
                _nodeExitWaiting = false;
                _currentHookType = string.Empty;
                return;
            }
            var key = _currentNodeKey.Value;
            string hookType = _currentHookType;
            int seq = _currentNodeSeq;
            _completedNodeKeys.Add(key);
            if (key.NodeType == "BattleReward")
                _completedNodeKeys.Add((key.AreaIndex, key.X, key.Y, "Loot"));
            else if (key.NodeType == "Loot")
                _completedNodeKeys.Add((key.AreaIndex, key.X, key.Y, "BattleReward"));
            _allowNodeExitKey = key;
            _nodeExitWaiting = false;
            _nodeWaitStartMs = -1;
            _lastNodeResendMs = 0;
            MelonLogger.Warning($"[CoopRunAdapter][ESCAPE] ForceUnlockLocalBarriers reason={reason} seq={seq} type={key.NodeType}");
            EnqueueSceneAction(() =>
            {
                string err;
                _replayingNodeFinish = true;
                try
                {
                    if (!SafeGameApi.ReplayNodeFinish(hookType, out err))
                        MelonLogger.Warning($"[CoopRunAdapter][ESCAPE] replay after force unlock failed hook={hookType} err={err}");
                    else
                        MelonLogger.Msg($"[CoopRunAdapter][ESCAPE] replay after force unlock ok hook={hookType}");
                }
                finally
                {
                    _replayingNodeFinish = false;
                }
            });
            _currentNodeKey = null;
            _currentHookType = string.Empty;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopRunAdapter] ForceUnlockLocalBarriers failed: {ex.Message}");
        }
    }

    private void EnqueueSceneAction(Action action)
    {
        if (_disposed || action == null) return;
        _deferredSceneActions.Enqueue(action);
    }

    private void OnRunStartReceived(RunStartMessage msg)
    {
        try
        {
            ResetRunState();
            int localId = _session.LocalPlayerId.Value;
            string characterName = "Cinder";
            if (msg.Players != null)
            {
                foreach (LobbyPlayerInfo player in msg.Players)
                {
                    if (player.PlayerId == localId && !string.IsNullOrWhiteSpace(player.CharacterName))
                    {
                        characterName = player.CharacterName;
                        break;
                    }
                }
            }
            Player.CharacterName character = Player.CharacterName.Cinder;
            if (!Enum.TryParse(characterName, true, out character))
                character = Player.CharacterName.Cinder;
            Difficulty.Level difficulty = Difficulty.Level.D1;
            if (!Enum.TryParse(msg.Difficulty, true, out difficulty))
                difficulty = Difficulty.Level.D1;

            Player.CharacterName resolvedCharacter = character;
            Difficulty.Level resolvedDifficulty = difficulty;
            // 与原版标题屏新开局一致，带上当前角色所选的初始遗物。
            List<RelicData.Title> initialRelics = SafeGameApi.ReadSelectedInitialRelics(resolvedCharacter);
            EnqueueSceneAction(() =>
            {
                if (!SafeGameApi.StartRunProgrammatically(resolvedCharacter, resolvedDifficulty, skipTransition: true, initialRelics))
                    MelonLogger.Warning($"[CoopRunAdapter] StartRunProgrammatically failed char={resolvedCharacter}");
                else
                    MelonLogger.Msg($"[CoopRunAdapter] started run char={resolvedCharacter} diff={resolvedDifficulty} relics={initialRelics.Count}");
            });
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopRunAdapter] OnRunStartReceived failed: {ex.Message}");
        }
    }

    private void ResetRunState()
    {
        _deferredSceneActions.Clear();
        _pendingMapMoves.Clear();
        _queuedMapMoveSeqs.Clear();
        _completedNodeKeys.Clear();
        _nodeReadyPlayers.Clear();
        _nodeWaitingPlayers.Clear();
        _battlesWon = 0;
        _runFinished = false;
        _runFinishedNotified = false;
        _lastRunSummary = string.Empty;
        _statusNotice = string.Empty;
        _lastAreaIndex = 0;
        _lastAreaTitle = string.Empty;
        _lastProcessedMapMoveSeq = 0;
        _currentMapMoveAttemptSeq = 0;
        _mapMoveAttemptStartMs = -1;
        _lastMapMoveRetryMs = 0;
        _lastMapMoveDiagLogMs = 0;
        _nextNodeSeq = 0;
        _currentNodeKey = null;
        _currentHookType = string.Empty;
        _currentNodeType = string.Empty;
        _currentNodeSeq = 0;
        _nodeExitWaiting = false;
        _nodeWaitStartMs = -1;
        _lastNodeResendMs = 0;
        _allowNodeExitKey = null;
        _lastGameState = string.Empty;
        _lastMapState = string.Empty;
        _lastCheckpointKey = string.Empty;
        _lastCheckpointMs = 0;
        _currentCoordX = 0;
        _currentCoordY = 0;
        _currentTileType = string.Empty;
        _lastPollMs = 0;
    }

    private void OnMapTileClicking(object? sender, MapTileClickEventArgs e)
    {
        try
        {
            if (e.IsApplyingRemote || SyncGuard.IsApplyingRemote) return;
            if (_session.State != CoopSessionState.InRun) return;
            if (!_session.RemoteConnected) return;

            if (!_session.IsHost)
            {
                e.Cancel = true;
                _statusNotice = "Waiting for Host to pick next map tile...";
                MelonLogger.Msg("[CoopRunAdapter] client local map click blocked, waiting for Host");
                return;
            }

            Map? map = SafeGameApi.FindMap();
            if (map == null) return;
            bool selectable = false;
            try { selectable = map.IsThisTileCurrentMoveTarget(e.Tile); } catch { selectable = false; }
            if (!selectable) return;
            BroadcastHostMapMove(e.X, e.Y, e.TileType);
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopRunAdapter] OnMapTileClicking failed: {ex.Message}");
        }
    }

    private void OnMapTileClicked(object? sender, MapTileClickEventArgs e)
    {
        try
        {
            if (e.IsApplyingRemote || SyncGuard.IsApplyingRemote) return;
            if (_session.State != CoopSessionState.InRun) return;
            if (!_session.IsHost) return;
            // 正常选路已在 MapTileClickPrefix 广播；Postfix 仅同步最新坐标用于状态展示
            _currentCoordX = e.X;
            _currentCoordY = e.Y;
            _currentTileType = e.TileType;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopRunAdapter] OnMapTileClicked failed: {ex.Message}");
        }
    }

    private void BroadcastHostMapMove(int x, int y, string tileType)
    {
        try
        {
            if (!_session.IsHost || _session.State != CoopSessionState.InRun) return;
            int areaIndex = _lastAreaIndex > 0 ? _lastAreaIndex : _session.CurrentAreaIndex;
            if (areaIndex <= 0)
            {
                MapStatusSnapshot status = SafeGameApi.ReadMapStatus();
                if (status.AreaIndex > 0) areaIndex = status.AreaIndex;
            }
            string type = string.IsNullOrWhiteSpace(tileType) ? "Unknown" : tileType.Trim();
            _session.RequestMapMove(areaIndex, x, y, type);
            _currentCoordX = x;
            _currentCoordY = y;
            _currentTileType = type;
            _statusNotice = string.Empty;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopRunAdapter] BroadcastHostMapMove failed: {ex.Message}");
        }
    }

    private void OnMapMoveReceived(MapMoveMessage msg)
    {
        try
        {
            if (msg == null) return;
            _lastAreaIndex = msg.AreaIndex;
            if (_session.IsHost) return;
            if (msg.MoveSeq <= _lastProcessedMapMoveSeq) return;
            if (!_queuedMapMoveSeqs.Add(msg.MoveSeq)) return;
            _pendingMapMoves.Enqueue(msg);
            _statusNotice = "Applying host map move...";
            MelonLogger.Msg($"[CoopRunAdapter] queued remote map move seq={msg.MoveSeq} target=({msg.TargetX},{msg.TargetY}) type={msg.TileType}");
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopRunAdapter] OnMapMoveReceived failed: {ex.Message}");
        }
    }

    private void ProcessPendingMapMoves(long now)
    {
        if (_pendingMapMoves.Count == 0)
        {
            _currentMapMoveAttemptSeq = 0;
            _mapMoveAttemptStartMs = -1;
            _lastMapMoveRetryMs = 0;
            return;
        }
        if (_session.IsHost) return;
        if (_session.State != CoopSessionState.InRun) return;
        if (_nodeExitWaiting) return;
        if (!IsMapSelectableState(_lastMapState)) return;

        MapMoveMessage move = _pendingMapMoves.Peek();
        if (_currentMapMoveAttemptSeq != move.MoveSeq)
        {
            _currentMapMoveAttemptSeq = move.MoveSeq;
            _mapMoveAttemptStartMs = now;
            _lastMapMoveRetryMs = 0;
            _lastMapMoveDiagLogMs = 0;
        }
        if (_lastMapMoveRetryMs != 0 && now - _lastMapMoveRetryMs < MapMoveRetryIntervalMs) return;
        _lastMapMoveRetryMs = now;

        bool ok = false;
        string tileType = string.Empty;
        string error = string.Empty;
        using (SyncGuard.ApplyingRemote())
        {
            ok = SafeGameApi.TryClickMapTileByCoord(move.TargetX, move.TargetY, out tileType, out error);
        }
        if (ok)
        {
            _pendingMapMoves.Dequeue();
            _queuedMapMoveSeqs.Remove(move.MoveSeq);
            _lastProcessedMapMoveSeq = Math.Max(_lastProcessedMapMoveSeq, move.MoveSeq);
            _currentMapMoveAttemptSeq = 0;
            _mapMoveAttemptStartMs = -1;
            _lastMapMoveRetryMs = 0;
            _statusNotice = string.Empty;
            MelonLogger.Msg($"[CoopRunAdapter] applied remote map move seq={move.MoveSeq} target=({move.TargetX},{move.TargetY}) type={tileType}");
            return;
        }

        double waited = _mapMoveAttemptStartMs > 0 ? (now - _mapMoveAttemptStartMs) / 1000.0 : 0;
        if (waited >= MapMoveDiagnosticThresholdSeconds
            && (_lastMapMoveDiagLogMs == 0 || now - _lastMapMoveDiagLogMs >= 5000))
        {
            _lastMapMoveDiagLogMs = now;
            MelonLogger.Warning(
                $"[CoopRunAdapter][MAPMOVE] still waiting to apply seq={move.MoveSeq} " +
                $"target=({move.TargetX},{move.TargetY}) waited={waited:F1}s err={error} " +
                $"map_state={_lastMapState} game_state={_lastGameState} coord=({_currentCoordX},{_currentCoordY})");
        }
    }

    private void PollMapStatus(long now)
    {
        MapStatusSnapshot status = SafeGameApi.ReadMapStatus();
        if (!string.IsNullOrEmpty(status.GameState)) _lastGameState = status.GameState;
        if (!string.IsNullOrEmpty(status.MapState)) _lastMapState = status.MapState;
        _currentCoordX = status.CurrentX;
        _currentCoordY = status.CurrentY;
        _currentTileType = status.CurrentTileType ?? string.Empty;

        if (_session.State == CoopSessionState.InRun && status.AreaIndex > 0)
        {
            if (_lastAreaIndex <= 0)
            {
                _lastAreaIndex = status.AreaIndex;
                _lastAreaTitle = status.AreaTitle;
            }
            else if (status.AreaIndex > _lastAreaIndex)
            {
                int fromArea = _lastAreaIndex;
                _lastAreaIndex = status.AreaIndex;
                _lastAreaTitle = status.AreaTitle;
                if (_session.IsHost)
                {
                    try
                    {
                        _session.HostNotifyAreaTransition(fromArea, status.AreaIndex, status.AreaTitle);
                    }
                    catch (Exception ex)
                    {
                        MelonLogger.Warning($"[CoopRunAdapter] HostNotifyAreaTransition failed: {ex.Message}");
                    }
                }
            }
            else if (status.AreaIndex < _lastAreaIndex)
            {
                // 新一局或场景重建期间读到较小的区域号时允许回退，避免锁存上一局 Area
                _lastAreaIndex = status.AreaIndex;
                _lastAreaTitle = status.AreaTitle;
            }
        }

        if (_session.IsHost)
        {
            int won = _battlesWon;
            try { won = Math.Max(won, SafeGameApi.ReadRunProgress().BattlesWon); } catch { }
            _session.HostReportRunProgress(_currentCoordX, _currentCoordY, won);
        }

        if (_session.State == CoopSessionState.InRun || _session.State == CoopSessionState.InBattle)
            TryAutoCheckpoint(status, now);
    }

    private static bool IsRunActiveGameState(string gameState)
    {
        if (string.IsNullOrEmpty(gameState)) return false;
        switch (gameState)
        {
            case "Map":
            case "MapAreaFinish":
            case "FloorInit":
            case "BattleFloor":
            case "EventFloor":
            case "LootFloor":
            case "ShopFloor":
            case "DungeonFloorInit":
            case "DungeonFloorProgress":
            case "FloorEndSuccess":
            case "FloorEndFail":
            case "GameOver":
            case "RunFinish":
            case "GameWin":
                return true;
            default:
                return false;
        }
    }

    private void TryAutoCheckpoint(MapStatusSnapshot status, long now)
    {
        try
        {
            if (!ProfileAndComplianceService.IsIsolationEnabled) return;
            if (!IsRunActiveGameState(status.GameState)) return;
            try { if (RunInfo.CurrentRun == null) return; } catch { }
            string key = $"{status.GameState}:{status.MapState}:{status.AreaIndex}:{status.CurrentX}:{status.CurrentY}";
            if (string.Equals(key, _lastCheckpointKey, StringComparison.Ordinal)) return;
            if (_lastCheckpointMs > 0 && now - _lastCheckpointMs < 350) return;
            if (!SafeGameApi.TrySaveCoopActiveRun(out string error))
            {
                if (!string.IsNullOrWhiteSpace(error))
                    MelonLogger.Warning($"[CoopRunAdapter] auto checkpoint failed key={key}: {error}");
                return;
            }
            // 仅保存成功后记录 key/时间，失败时下个节流窗口后可重试。
            _lastCheckpointKey = key;
            _lastCheckpointMs = now;
            MelonLogger.Msg($"[CoopRunAdapter] auto checkpoint saved key={key}");
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopRunAdapter] TryAutoCheckpoint failed: {ex.Message}");
        }
    }

    private void OnPeerRejoined(string who)
    {
        _statusNotice = string.Empty;
        _lastNodeResendMs = 0;
        MelonLogger.Msg($"[CoopRunAdapter] peer rejoined: {who}");
    }

    private void OnMapAreaFinishing(object? sender, MapAreaFinishingEventArgs e)
    {
        HandleNodeFinishing("AreaFinish", string.Empty, _currentCoordX, _currentCoordY, e.IsApplyingRemote, () => e.Cancel = true);
    }

    private void OnBattleRewardFinishing(object? sender, NodeFinishingEventArgs e)
    {
        HandleNodeFinishing("BattleReward", e.TileType, e.CoordX, e.CoordY, e.IsApplyingRemote, () => e.Cancel = true);
    }

    private void OnShopFinishing(object? sender, NodeFinishingEventArgs e)
    {
        HandleNodeFinishing("Shop", e.TileType, e.CoordX, e.CoordY, e.IsApplyingRemote, () => e.Cancel = true);
    }

    private void OnEventFinishing(object? sender, NodeFinishingEventArgs e)
    {
        HandleNodeFinishing("Event", e.TileType, e.CoordX, e.CoordY, e.IsApplyingRemote, () => e.Cancel = true);
    }

    private void OnLootFinishing(object? sender, NodeFinishingEventArgs e)
    {
        HandleNodeFinishing("Loot", e.TileType, e.CoordX, e.CoordY, e.IsApplyingRemote, () => e.Cancel = true);
    }

    private void OnTileActionFinishing(object? sender, NodeFinishingEventArgs e)
    {
        HandleNodeFinishing("TileAction", e.TileType, e.CoordX, e.CoordY, e.IsApplyingRemote, () => e.Cancel = true);
    }

    private void HandleNodeFinishing(
        string hookType,
        string tileType,
        int x,
        int y,
        bool isApplyingRemote,
        Action cancel)
    {
        try
        {
            if (isApplyingRemote || SyncGuard.IsApplyingRemote) return;
            if (_replayingNodeFinish) return;
            if (_session.State != CoopSessionState.InRun && _session.State != CoopSessionState.InBattle) return;
            if (!_session.RemoteConnected) return;

            // 多波 EliteBattle 等奖励收尾可能走 Loot/FinishLoot 入口，只要仍处于 InBattle，
            // 任意节点离场屏障都意味着战斗节点结束，需切回 InRun 并关闭战斗桥接状态。
            bool wasInBattle = _session.State == CoopSessionState.InBattle;
            if (wasInBattle)
            {
                int endedBattleId = _session.CurrentBattleId;
                _session.NotifyBattleEnded(endedBattleId);
                _battleAdapter.OnReturnedToMap();
                _battlesWon++;
                MelonLogger.Msg($"[CoopRunAdapter] battle ended id={endedBattleId} hook={hookType} -> InRun battlesWon={_battlesWon}");
            }

            MapStatusSnapshot mapStatus = SafeGameApi.ReadMapStatus();
            if (x == 0 && y == 0)
            {
                x = mapStatus.CurrentX;
                y = mapStatus.CurrentY;
            }
            if (string.IsNullOrEmpty(tileType) || tileType == "Unknown" || tileType == "None")
                tileType = mapStatus.CurrentTileType ?? string.Empty;

            // 多波 EliteBattle 等场景两端可能分别从 BattleSystem.EndRewardSelection 或
            // GameManager.FinishLoot 收尾；统一规范化为 BattleReward 屏障，重放时仍使用各自原始 hookType。
            string originalHookType = hookType;
            if (hookType == "Loot" && wasInBattle)
                hookType = "BattleReward";

            string? nodeType = ResolveNodeLabel(hookType, tileType);
            if (string.IsNullOrEmpty(nodeType)) return;

            int areaIndex = mapStatus.AreaIndex > 0 ? mapStatus.AreaIndex : Math.Max(_lastAreaIndex, _session.CurrentAreaIndex);
            var key = (areaIndex, x, y, nodeType);
            if (_allowNodeExitKey.HasValue && _allowNodeExitKey.Value == key) return;
            if (_completedNodeKeys.Contains(key)) return;

            cancel();

            if (_nodeExitWaiting && _currentNodeKey.HasValue)
            {
                // 已有活动屏障时不覆盖外层 key；同 key 直接去重，不同 key 仅拦截内层调用
                return;
            }

            _nodeExitWaiting = true;
            _currentNodeKey = key;
            _currentHookType = originalHookType;
            _currentNodeType = nodeType;
            _currentNodeSeq = ++_nextNodeSeq;
            _nodeWaitStartMs = Environment.TickCount64;
            _lastNodeResendMs = 0;
            _allowNodeExitKey = null;
            _nodeReadyPlayers.Clear();
            _nodeReadyPlayers.Add(_session.LocalPlayerId.Value);
            _nodeWaitingPlayers.Clear();
            foreach (LobbyPlayerInfo player in _session.LobbyState?.Players ?? new List<LobbyPlayerInfo>())
            {
                if (player.PlayerId != _session.LocalPlayerId.Value) _nodeWaitingPlayers.Add(player.PlayerId);
            }
            _nodeWaitingPlayers.Sort();
            _statusNotice = string.Empty;
            MelonLogger.Msg(
                $"[CoopRunAdapter] node exit intercepted hook={hookType} type={nodeType} " +
                $"coord=({x},{y}) area={areaIndex} seq={_currentNodeSeq}");
            _nodeBarrierWait8sLogged = false;
            _session.SetNodeBarrierReady(_currentNodeSeq, nodeType, x, y, true);
            CoopDiagnosticsProbe.Record("barrier", "node_enter", new
            {
                seq = _currentNodeSeq,
                node_type = nodeType,
                coord = new[] { x, y },
            });
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopRunAdapter] HandleNodeFinishing failed: {ex.Message}");
        }
    }

    private void OnNodeBarrierUpdated(NodeBarrierStatus status)
    {
        try
        {
            if (status == null) return;
            if (!_currentNodeKey.HasValue || status.NodeSeq != _currentNodeSeq) return;
            _nodeReadyPlayers.Clear();
            if (status.ReadyPlayers != null) _nodeReadyPlayers.AddRange(status.ReadyPlayers);
            _nodeWaitingPlayers.Clear();
            if (status.WaitingPlayers != null) _nodeWaitingPlayers.AddRange(status.WaitingPlayers);
            MelonLogger.Msg(
                $"[CoopRunAdapter] node barrier updated seq={status.NodeSeq} type={status.NodeType} " +
                $"ready=[{string.Join(',', _nodeReadyPlayers)}] waiting=[{string.Join(',', _nodeWaitingPlayers)}] released={status.Released}");
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopRunAdapter] OnNodeBarrierUpdated failed: {ex.Message}");
        }
    }

    private void OnNodeBarrierReleased(NodeBarrierReleaseMessage release)
    {
        try
        {
            if (release == null) return;
            if (!_currentNodeKey.HasValue)
            {
                MelonLogger.Warning($"[CoopRunAdapter] release received without active node key seq={release.NodeSeq} type={release.NodeType}");
                return;
            }
            if (release.NodeSeq != _currentNodeSeq)
            {
                MelonLogger.Warning($"[CoopRunAdapter] ignore stale node release seq={release.NodeSeq} current={_currentNodeSeq}");
                return;
            }

            var key = _currentNodeKey.Value;
            string hookType = _currentHookType;
            int seq = _currentNodeSeq;
            _completedNodeKeys.Add(key);
            if (key.NodeType == "BattleReward")
                _completedNodeKeys.Add((key.AreaIndex, key.X, key.Y, "Loot"));
            else if (key.NodeType == "Loot")
                _completedNodeKeys.Add((key.AreaIndex, key.X, key.Y, "BattleReward"));
            _allowNodeExitKey = key;
            _nodeExitWaiting = false;
            _nodeWaitStartMs = -1;
            _lastNodeResendMs = 0;
            _nodeWaitingPlayers.Clear();
            _currentNodeKey = null;
            _currentHookType = string.Empty;
            _statusNotice = string.Empty;
            _nodeBarrierWait8sLogged = false;
            MelonLogger.Msg($"[CoopRunAdapter] node barrier released seq={seq} type={key.NodeType}; replay hook={hookType}");
            CoopDiagnosticsProbe.Record("barrier", "node_release", new
            {
                seq,
                node_type = key.NodeType,
                coord = new[] { key.X, key.Y },
            });

            EnqueueSceneAction(() =>
            {
                if (_disposed) return;
                string err;
                _replayingNodeFinish = true;
                try
                {
                    if (!SafeGameApi.ReplayNodeFinish(hookType, out err))
                        MelonLogger.Warning($"[CoopRunAdapter] replay node finish failed hook={hookType} err={err}");
                    else
                        MelonLogger.Msg($"[CoopRunAdapter] replay node finish ok hook={hookType}");
                }
                finally
                {
                    _replayingNodeFinish = false;
                }
            });
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopRunAdapter] OnNodeBarrierReleased failed: {ex.Message}");
        }
    }

    private void UpdateNodeBarrierWatchdog(long now)
    {
        if (!_nodeExitWaiting || !_currentNodeKey.HasValue || _nodeWaitStartMs < 0) return;
        double waited = (now - _nodeWaitStartMs) / 1000.0;
        if (waited >= 8.0 && !_nodeBarrierWait8sLogged)
        {
            _nodeBarrierWait8sLogged = true;
            var waitKey = _currentNodeKey.Value;
            CoopDiagnosticsProbe.Record("barrier", "wait_8s", new
            {
                kind = "node",
                wait_sec = Math.Round(waited, 2),
                seq = _currentNodeSeq,
                node_type = waitKey.NodeType,
                coord = new[] { waitKey.X, waitKey.Y },
                ready = _nodeReadyPlayers.ToArray(),
                waiting = _nodeWaitingPlayers.ToArray(),
                state_hash = _session.LatestEnemySnapshot?.StateHash ?? string.Empty,
            }, _session.CurrentBattleId, _session.CurrentTurnNumber, _session.LatestEnemySnapshot?.Revision ?? 0);
        }
        if (waited < NodeBarrierWatchdogDelaySeconds) return;
        if (_lastNodeResendMs != 0 && (now - _lastNodeResendMs) / 1000.0 < NodeBarrierWatchdogIntervalSeconds) return;
        _lastNodeResendMs = now;

        var key = _currentNodeKey.Value;
        MelonLogger.Warning(
            $"[CoopRunAdapter][WATCHDOG] node barrier wait {waited:F1}s seq={_currentNodeSeq} type={key.NodeType} " +
            $"coord=({key.X},{key.Y}) waiting=[{string.Join(',', _nodeWaitingPlayers)}], resending");
        if (_session.IsHost)
            _session.SetNodeBarrierReady(_currentNodeSeq, _currentNodeType, key.X, key.Y, true);
        else
            _session.ResendPendingNodeBarrierState();
        _session.RequestResync("node_barrier_watchdog");
    }

    private void OnAreaTransitionReceived(AreaTransitionMessage msg)
    {
        try
        {
            if (msg == null) return;
            _lastAreaIndex = msg.ToAreaIndex;
            _lastAreaTitle = msg.AreaTitle ?? string.Empty;
            _statusNotice = string.Empty;
            MelonLogger.Msg($"[CoopRunAdapter] area transition applied {msg.FromAreaIndex}->{msg.ToAreaIndex} title={_lastAreaTitle}");
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopRunAdapter] OnAreaTransitionReceived failed: {ex.Message}");
        }
    }

    private void OnGameStateEntered(object? sender, GameStateEnteredEventArgs e)
    {
        try
        {
            _lastGameState = e.State.ToString();
            if (e.State == GameManager.GameState.Map)
            {
                // 重连恢复期间从隔离存档加载回到地图不应误判为战斗结束
                if (_session.State == CoopSessionState.InBattle && !_session.IsRejoining)
                {
                    int endedBattleId = _session.CurrentBattleId;
                    _session.NotifyBattleEnded(endedBattleId);
                    _battleAdapter.OnReturnedToMap();
                    _battlesWon++;
                    MelonLogger.Msg($"[CoopRunAdapter] returned to map, notified battle ended id={endedBattleId}");
                }
                return;
            }
            if (e.State == GameManager.GameState.GameWin)
            {
                if (_session.IsHost && !_runFinishedNotified) NotifyRunFinishedHost(true, "game_win");
                return;
            }
            if (e.State == GameManager.GameState.GameOver)
            {
                if (_session.IsHost && !_runFinishedNotified) NotifyRunFinishedHost(false, "game_over");
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopRunAdapter] OnGameStateEntered failed: {ex.Message}");
        }
    }

    private void NotifyRunFinishedHost(bool victory, string reason)
    {
        try
        {
            _runFinishedNotified = true;
            RunProgressInfo progress = SafeGameApi.ReadRunProgress();
            int areaIndex = progress.AreaIndex > 0 ? progress.AreaIndex : _lastAreaIndex;
            int battles = Math.Max(_battlesWon, progress.BattlesWon);
            _session.HostNotifyRunFinished(victory, reason, areaIndex, battles);
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopRunAdapter] NotifyRunFinishedHost failed: {ex.Message}");
        }
    }

    private void OnRunFinishedReceived(RunFinishedMessage msg)
    {
        try
        {
            if (msg == null) return;
            _runFinished = true;
            _runFinishedNotified = true;
            _battlesWon = Math.Max(_battlesWon, msg.BattlesWon);
            _lastRunSummary = $"{(msg.Victory ? "Victory" : "Defeat")}: {msg.Reason} | Area {msg.AreaIndex} | Battles {msg.BattlesWon}";
            _statusNotice = _lastRunSummary;
            _nodeExitWaiting = false;
            _currentNodeKey = null;
            _pendingMapMoves.Clear();
            _queuedMapMoveSeqs.Clear();
            _battleAdapter.OnReturnedToMap();
            MelonLogger.Msg($"[CoopRunAdapter] run finished received: {_lastRunSummary}");
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopRunAdapter] OnRunFinishedReceived failed: {ex.Message}");
        }
    }

    private void OnPeerDisconnected(string reason)
    {
        try
        {
            _statusNotice = "Peer disconnected - local barriers unlocked";
            ForceUnlockLocalBarriers($"peer_disconnected:{reason}");
            _pendingMapMoves.Clear();
            _queuedMapMoveSeqs.Clear();
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopRunAdapter] OnPeerDisconnected failed: {ex.Message}");
        }
    }

    private string ComputeStatusNotice()
    {
        if (_runFinished && !string.IsNullOrEmpty(_lastRunSummary))
            return _lastRunSummary;
        if (_nodeExitWaiting)
        {
            string type = string.IsNullOrEmpty(_currentNodeType) ? "node" : _currentNodeType;
            if (_nodeWaitingPlayers.Count > 0)
            {
                string who = string.Join(",", _nodeWaitingPlayers.Select(id => "P" + id));
                return $"Waiting for {who} to finish {type}...";
            }
            return _session.IsHost
                ? $"Waiting for teammate to finish {type}..."
                : $"Waiting for teammates to finish {type}...";
        }
        if (_session.State == CoopSessionState.InRun && IsMapSelectableState(_lastMapState))
        {
            return _session.IsHost
                ? "Host: pick next map tile"
                : "Waiting for Host to pick next map tile...";
        }
        return _statusNotice;
    }

    private static bool IsMapSelectableState(string mapState)
    {
        return string.Equals(mapState, "SelectTile", StringComparison.OrdinalIgnoreCase)
            || string.Equals(mapState, "MovePlayer", StringComparison.OrdinalIgnoreCase);
    }

    private static string? ResolveNodeLabel(string hookType, string tileType)
    {
        switch (hookType)
        {
            case "BattleReward":
                return "BattleReward";
            case "Shop":
                return "Shop";
            case "Event":
                return "Event";
            case "AreaFinish":
                return "AreaFinish";
            case "Loot":
            {
                string? mapped = MapTileTypeToNodeLabel(tileType);
                return mapped ?? "Loot";
            }
            case "TileAction":
                return MapTileTypeToNodeLabel(tileType);
            default:
                return null;
        }
    }

    private static string? MapTileTypeToNodeLabel(string? tileType)
    {
        if (string.IsNullOrWhiteSpace(tileType)) return null;
        switch (tileType.Trim())
        {
            case "Treasure":
                return "Loot";
            case "Improve":
                return "Improve";
            case "Discard":
                return "Discard";
            case "Rest":
                return "Rest";
            case "Alchemy":
                return "Alchemy";
            case "Dungeon":
                return "Dungeon";
            case "GenericShop":
            case "ForgeShop":
                return "Shop";
            case "Event":
                return "Event";
            default:
                return null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _deferredSceneActions.Clear();

        GameEventHub.MapTileClicking -= OnMapTileClicking;
        GameEventHub.MapTileClicked -= OnMapTileClicked;
        GameEventHub.MapAreaFinishing -= OnMapAreaFinishing;
        GameEventHub.BattleRewardFinishing -= OnBattleRewardFinishing;
        GameEventHub.ShopFinishing -= OnShopFinishing;
        GameEventHub.EventFinishing -= OnEventFinishing;
        GameEventHub.LootFinishing -= OnLootFinishing;
        GameEventHub.TileActionFinishing -= OnTileActionFinishing;
        GameEventHub.GameStateEntered -= OnGameStateEntered;

        _session.RunStartReceived -= OnRunStartReceived;
        _session.MapMoveReceived -= OnMapMoveReceived;
        _session.NodeBarrierUpdated -= OnNodeBarrierUpdated;
        _session.NodeBarrierReleased -= OnNodeBarrierReleased;
        _session.AreaTransitionReceived -= OnAreaTransitionReceived;
        _session.RunFinishedReceived -= OnRunFinishedReceived;
        _session.PeerDisconnected -= OnPeerDisconnected;
        _session.PeerRejoined -= OnPeerRejoined;
    }
}
