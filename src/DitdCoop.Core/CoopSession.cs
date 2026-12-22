using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DitdCoop.Protocol;

namespace DitdCoop.Core;

public enum CoopSessionState
{
    Disconnected,
    Connecting,
    Lobby,
    InRun,
    InBattle,
}

/// <summary>
/// Host Listen-Server 与 Client 共用的会话状态机：只负责协议收发与调用规则层，
/// 不引用任何 Unity 类型；所有本地状态变更集中在 Tick/显式方法内，保证单线程可预测。
/// </summary>
public sealed class CoopSession
{
    private const string DefaultDifficulty = "D1";

    // 心跳参数同时驱动连接超时判定与 UI/看门狗重发节奏，公开常量供测试与适配层共享。
    public const int HeartbeatIntervalMs = 3000;
    public const int HeartbeatTimeoutMs = 15000;
    public const int HandshakeTimeoutMs = 10000;
    public const int MaxFramesPerTick = 64;

    private readonly ITransport _transport;
    private readonly string _localPlayerName;
    private string _localCharacter;
    private readonly int _maxPlayers;
    private readonly EnemyLedger _ledger = new();
    private readonly TurnBarrierCoordinator _barrier = new();
    private readonly NodeBarrierCoordinator _nodeBarrier = new();
    private readonly Dictionary<(int NodeSeq, string NodeType, int CoordX, int CoordY), NodeBarrierReleaseMessage> _nodeBarrierReleases = new();
    private readonly HashSet<(int NodeSeq, string NodeType, int CoordX, int CoordY)> _releasedNodeKeys = new();
    private readonly Dictionary<(int NodeSeq, string NodeType, int CoordX, int CoordY), NodeBarrierMessage> _nodeBarrierReadyMessages = new();
    private NodeBarrierMessage? _pendingNodeBarrier;
    private NodeBarrierReleaseMessage? _latestNodeBarrierRelease;
    private MapMoveMessage? _latestMapMove;
    private int _mapMoveSeq;
    private int _currentAreaIndex;
    private string _currentAreaTitle = string.Empty;
    private RunFinishedMessage? _lastRunSummary;
    private readonly EnemyPhaseCoordinator _enemyPhase = new();
    private readonly Dictionary<int, TeammateStatusMessage> _teammates = new();
    private readonly Dictionary<(int BattleId, int TurnNumber, TurnBarrierPhase Phase), TurnBarrierReleaseMessage> _releasedMessages = new();
    private readonly HashSet<int> _downedPlayers = new();
    private readonly CoopSupportManager _support = new();
    private readonly HashSet<string> _processedGiftPlaceIds = new();
    private readonly HashSet<string> _processedGiftRejectIds = new();
    private Func<SupportPotionUseMessage, string?>? _supportPotionValidator;
    private readonly HashSet<string> _processedSupportRejectIds = new();
    private readonly HashSet<string> _processedDonationIds = new();
    private readonly HashSet<(int BattleId, int TurnNumber, string PhaseName, int DefenderId)> _seenEnemyPhaseGrants = new();

    private PlayerId _localPlayerId;
    private CoopSessionState _state = CoopSessionState.Disconnected;
    private bool _remoteConnected;
    private int _remotePlayerId;
    private readonly HashSet<(int BattleId, int TurnNumber, TurnBarrierPhase Phase)> _releasedKeys = new();
    private int _sessionSeed;
    private int _currentBattleId;
    private int _currentTurnNumber;
    private LobbyStateMessage? _lobbyState;
    private EnemyStateDeltaMessage? _latestEnemySnapshot;
    private TurnBarrierReleaseMessage? _latestBarrierRelease;
    private TurnBarrierMessage? _pendingBarrier;
    private long _nextSeq = 1;
    private string? _lastError;
    private long _lastHeartbeatSentUtcMs;
    private long _lastPeerActivityUtcMs;
    private long _connectingStartedUtcMs;
    private long _lastResyncRequestUtcMs;
    private int _activeEnemyPhaseDefenderId;
    private string? _activeEnemyPhaseName;
    private EnemyPhaseTurnGrantMessage? _latestEnemyPhaseGrant;
    private bool _teamDefeated;
    private int _battleVictoryNotifiedId;
    private bool _peerDisconnectNotified;
    private string? _peerDisconnectedReason;
    // Hello 仅允许在主线程 Tick 中发送，避免后台建连线程与 Tick 竞争 _nextSeq
    private bool _helloSent;
    // Host 大厅初始化放在主线程首次 Tick，保证会话状态变迁完全单线程
    private bool _hostLobbyInitialized;

    private volatile bool _pendingDisconnect;
    private volatile string? _pendingDisconnectReason;

    // Phase 4: 断线重连状态（Host 在局内保留权威状态，Client 通过快照恢复）
    private string _sessionToken = string.Empty;
    private readonly HashSet<int> _disconnectedPlayers = new();
    private bool _lastJoinWasRejoin;
    private bool _isRejoining;
    private int? _requestedPlayerId;
    private string? _requestedRejoinToken;
    private int _runCoordX;
    private int _runCoordY;
    private int _battlesWon;
    private RunRejoinSnapshotMessage? _lastRejoinSnapshot;
    private int _lastRejoinLocalHp;
    private int _lastRejoinLocalMaxHp;
    private int _lastRejoinLocalBlock;
    private int _rejoinSnapshotSentForPlayerId;
    private readonly Dictionary<int, int> _rejoinHashMismatchCounts = new();
    private int _lastAppliedRevision;
    private string _lastAppliedStateHash = string.Empty;

    public CoopSession(
        ITransport transport,
        bool isHost,
        string localPlayerName,
        string localCharacter = "Cinder",
        int maxPlayers = 2,
        string? rejoinToken = null,
        int? requestedPlayerId = null)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        if (maxPlayers < 2)
            throw new ArgumentOutOfRangeException(nameof(maxPlayers), maxPlayers, "maxPlayers must be at least 2");
        if (string.IsNullOrWhiteSpace(localPlayerName))
            throw new ArgumentException("localPlayerName is required", nameof(localPlayerName));
        if (string.IsNullOrWhiteSpace(localCharacter))
            throw new ArgumentException("localCharacter is required", nameof(localCharacter));

        IsHost = isHost;
        _localPlayerName = localPlayerName;
        _localCharacter = TryNormalizeCharacterName(localCharacter, out string normalizedCharacter)
            ? normalizedCharacter
            : "Cinder";
        _maxPlayers = maxPlayers;
        // Host 固定 1 号；Client 握手分配前为默认 0
        _localPlayerId = isHost ? new PlayerId(1) : default;
        _requestedRejoinToken = rejoinToken;
        _requestedPlayerId = requestedPlayerId;

        _transport.Disconnected += OnTransportDisconnected;
    }

    public bool IsHost { get; }
    public CoopSessionState State => _state;
    public PlayerId LocalPlayerId => _localPlayerId;
    public bool RemoteConnected => _remoteConnected;
    public int SessionSeed => _sessionSeed;
    public int CurrentBattleId => _currentBattleId;
    public int CurrentTurnNumber => _currentTurnNumber;
    public LobbyStateMessage? LobbyState => _lobbyState;
    public EnemyStateDeltaMessage? LatestEnemySnapshot => _latestEnemySnapshot;
    public IReadOnlyDictionary<int, TeammateStatusMessage> Teammates =>
        new Dictionary<int, TeammateStatusMessage>(_teammates);
    public string? LastError => _lastError;
    public string? PeerDisconnectedReason => _peerDisconnectedReason;
    public int MaxPlayers => _maxPlayers;
    public IReadOnlyList<int> DisconnectedPlayerIds => _disconnectedPlayers.OrderBy(id => id).ToArray();
    public bool HasDisconnectedPeer => _disconnectedPlayers.Count > 0 || (!IsHost && _state != CoopSessionState.Lobby && !_remoteConnected);
    public string SessionToken => _sessionToken;
    public bool LastJoinWasRejoin => _lastJoinWasRejoin;
    public bool IsRejoining => _isRejoining;
    public RunRejoinSnapshotMessage? LastRejoinSnapshot => _lastRejoinSnapshot;
    public int LastRejoinLocalHp => _lastRejoinLocalHp;
    public int LastRejoinLocalMaxHp => _lastRejoinLocalMaxHp;
    public int LastRejoinLocalBlock => _lastRejoinLocalBlock;
    public IReadOnlyList<int> AttackOrder =>
        _lobbyState != null && _lobbyState.AttackOrder.Count > 0
            ? new List<int>(_lobbyState.AttackOrder)
            : GetLobbyPlayerIdsRaw();
    public IReadOnlyList<int> DownedPlayerIds => _downedPlayers.OrderBy(id => id).ToArray();
    public string LocalCharacter => _localCharacter;
    public MapMoveMessage? LatestMapMove => _latestMapMove;
    public int MapMoveSeq => _mapMoveSeq;
    public int CurrentAreaIndex => _currentAreaIndex;
    public string CurrentAreaTitle => _currentAreaTitle;
    public RunFinishedMessage? LastRunSummary => _lastRunSummary;
    public NodeBarrierReleaseMessage? LatestNodeBarrierRelease => _latestNodeBarrierRelease;
    public bool IsNodeBarrierWaiting => _nodeBarrier.HasKey && !_nodeBarrier.IsReleased;
    public string CurrentNodeBarrierType => _nodeBarrier.HasKey ? _nodeBarrier.NodeType : string.Empty;
    /// <summary>Host 侧由适配层注入药水效果校验器（校验 PotionTitle 与 Effects 匹配，关闭客户端伪造空间）。</summary>
    public void SetSupportPotionValidator(Func<SupportPotionUseMessage, string?>? validator)
    {
        _supportPotionValidator = validator;
    }

    public IReadOnlyList<GiftDiceRecord> ActiveGifts =>
        _support.GetActiveGifts(_currentBattleId, _currentTurnNumber);

    public bool TryGetActiveGift(string giftId, out GiftDiceRecord? record)
    {
        if (_support.TryGetGift(giftId, out record) && record != null
            && record.BattleId == _currentBattleId && record.TurnNumber == _currentTurnNumber)
            return true;
        record = null;
        return false;
    }
    public int ActiveEnemyPhaseDefenderId => _activeEnemyPhaseDefenderId;
    public string ActiveEnemyPhaseName => _activeEnemyPhaseName ?? string.Empty;
    public long LastResyncRequestUtcMs => _lastResyncRequestUtcMs;

    /// <summary>查询指定战斗与回合的屏障阶段是否已经释放，避免对已释放阶段重复拦截。</summary>
    public bool IsBarrierReleased(int battleId, int turnNumber, TurnBarrierPhase phase)
    {
        return _releasedKeys.Contains((battleId, turnNumber, phase));
    }

    public event Action<string>? HandshakeRejected;
    public event Action<RunStartMessage>? RunStartReceived;
    public event Action<BattleInitMessage>? BattleInitialized;
    public event Action<EnemyStateDeltaMessage>? EnemyStateUpdated;
    public event Action<TurnBarrierReleaseMessage>? TurnResolutionReleased;
    public event Action<TurnBarrierReleaseMessage>? NextTurnReleased;
    public event Action<TeammateStatusMessage>? TeammateStatusReceived;
    public event Action<string>? PeerDisconnected;
    public event Action<string>? LogMessage;
    public event Action<AttackOrderUpdateMessage>? AttackOrderUpdated;
    public event Action<EnemySummonedMessage>? EnemySummoned;
    public event Action<EnemyPhaseTurnGrantMessage>? EnemyPhaseTurnGranted;
    public event Action<PlayerDownedMessage>? PlayerDownedReceived;
    public event Action<TeamDefeatedMessage>? TeamDefeated;
    public event Action<BattleVictoryReviveMessage>? BattleVictoryReviveReceived;
    public event Action<DonateHealthAppliedMessage>? DonateHealthAppliedReceived;
    public event Action<GiftDicePlaceMessage>? GiftDicePlaceReceived;
    public event Action<GiftDiceAckMessage>? GiftDiceAckReceived;
    public event Action<GiftDiceRejectMessage>? GiftDiceRejectReceived;
    public event Action<SupportPotionUseMessage>? SupportPotionReceived;
    public event Action<SupportPotionAckMessage>? SupportPotionAckReceived;
    public event Action<SupportPotionRejectMessage>? SupportPotionRejectReceived;
    public event Action<LobbyStateMessage>? LobbyUpdated;
    public event Action<MapMoveMessage>? MapMoveReceived;
    public event Action<NodeBarrierStatus>? NodeBarrierUpdated;
    public event Action<NodeBarrierReleaseMessage>? NodeBarrierReleased;
    public event Action<AreaTransitionMessage>? AreaTransitionReceived;
    public event Action<RunFinishedMessage>? RunFinishedReceived;
    public event Action<string>? PeerRejoined;
    public event Action<RunRejoinSnapshotMessage>? RunRejoinSnapshotReceived;
    public event Action<RejoinCompleteMessage>? RejoinCompleted;

    public async Task StartAsync(CancellationToken ct = default)
    {
        if (_state != CoopSessionState.Disconnected)
            throw new InvalidOperationException("session already started");

        // 仅启动底层传输：Host 大厅初始化与 Client Hello 都留给主线程 Tick，
        // 这样后台建连线程不会改写会话字段或 _nextSeq。
        await _transport.StartAsync(ct).ConfigureAwait(false);
    }

    public async Task StopAsync()
    {
        try
        {
            await _transport.StopAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
        }

        _state = CoopSessionState.Disconnected;
        _remoteConnected = false;
        _pendingDisconnect = false;
        _pendingDisconnectReason = null;
        _helloSent = false;
        _hostLobbyInitialized = false;
        _remotePlayerId = 0;
        _releasedKeys.Clear();
        _releasedMessages.Clear();
        _latestEnemySnapshot = null;
        _latestBarrierRelease = null;
        _teammates.Clear();
        _lobbyState = null;
        _pendingBarrier = null;
        _currentBattleId = 0;
        _currentTurnNumber = 0;
        _sessionSeed = 0;
        _nextSeq = 1;
        _lastHeartbeatSentUtcMs = 0;
        _lastPeerActivityUtcMs = 0;
        _connectingStartedUtcMs = 0;
        _lastResyncRequestUtcMs = 0;
        _downedPlayers.Clear();
        _teammates.Clear();
        _support.ClearBattleState();
        _processedGiftPlaceIds.Clear();
        _processedGiftRejectIds.Clear();
        _processedSupportRejectIds.Clear();
        _processedDonationIds.Clear();
        _seenEnemyPhaseGrants.Clear();
        _enemyPhase.Reset();
        _activeEnemyPhaseDefenderId = 0;
        _activeEnemyPhaseName = null;
        _latestEnemyPhaseGrant = null;
        _teamDefeated = false;
        _battleVictoryNotifiedId = 0;
        _peerDisconnectNotified = false;
        _peerDisconnectedReason = null;
        _barrier.Reset(0, 0, TurnBarrierPhase.SelectReady);
        _nodeBarrier.Reset();
        _nodeBarrierReleases.Clear();
        _releasedNodeKeys.Clear();
        _nodeBarrierReadyMessages.Clear();
        _pendingNodeBarrier = null;
        _latestNodeBarrierRelease = null;
        _latestMapMove = null;
        _mapMoveSeq = 0;
        _currentAreaIndex = 0;
        _currentAreaTitle = string.Empty;
        _lastRunSummary = null;
        _sessionToken = string.Empty;
        _disconnectedPlayers.Clear();
        _lastJoinWasRejoin = false;
        _isRejoining = false;
        _runCoordX = 0;
        _runCoordY = 0;
        _battlesWon = 0;
        _lastRejoinSnapshot = null;
        _lastRejoinLocalHp = 0;
        _lastRejoinLocalMaxHp = 0;
        _lastRejoinLocalBlock = 0;
        _rejoinSnapshotSentForPlayerId = 0;
        _rejoinHashMismatchCounts.Clear();
        _lastAppliedRevision = 0;
        _lastAppliedStateHash = string.Empty;
        _localPlayerId = IsHost ? new PlayerId(1) : default;
    }

    /// <summary>从传输层泵出所有已到达帧并分发；必须在主线程单线程调用。</summary>
    public void Tick()
    {
        ProcessPendingDisconnect();

        if (IsHost)
        {
            EnsureHostLobbyInitialized();
        }
        else if (!_helloSent && _transport.IsConnected)
        {
            // 传输建连完成后由主线程发送握手，确保 _nextSeq 与状态机无竞态
            if (_state == CoopSessionState.Disconnected)
            {
                _state = CoopSessionState.Connecting;
                _connectingStartedUtcMs = NowMs();
            }
            _helloSent = true;
            SendHello();
            Log("client connecting, hello sent");
        }

        int processedFrames = 0;
        while (processedFrames < MaxFramesPerTick && _transport.TryDequeue(out byte[] payload))
        {
            processedFrames++;
            // 连接已断开时丢弃残留帧，避免对已结束会话继续裁决与推进回合
            if (_state == CoopSessionState.Disconnected) continue;
            try
            {
                HandleIncomingFrame(payload);
            }
            catch (Exception ex)
            {
                _lastError = ex.Message;
                Log($"frame handling failed: {ex.Message}");
            }
        }

        // 先处理完已到达帧再判定心跳与握手超时，避免刚到的合法消息被误判
        long now = NowMs();
        ProcessHeartbeat(now);
        ProcessHandshakeTimeout(now);
        ProcessPendingDisconnect();
    }

    /// <summary>
    /// 更新本地玩家在大厅中的角色/Ready；Host 可同时更新难度，Client 通过 LobbyUpdate 提交由 Host 校验广播。
    /// 合法角色白名单为 Cinder/Lisver/Nera/Mango，非法角色名由 Host 拒绝并记录 LastError。
    /// </summary>
    public bool UpdateLocalLobbyProfile(string? characterName = null, bool? ready = null, string? difficulty = null)
    {
        if (_state != CoopSessionState.Lobby)
        {
            _lastError = "lobby_update_requires_lobby";
            return false;
        }

        string? normalizedCharacter = null;
        if (characterName != null)
        {
            if (!TryNormalizeCharacterName(characterName, out normalizedCharacter))
            {
                _lastError = "invalid_character";
                Log($"reject invalid lobby character '{characterName}'");
                return false;
            }
        }

        if (!IsHost)
        {
            // 客户端只提交本地玩家字段，难度与角色合法性最终由 Host 裁决
            var update = new LobbyUpdateMessage(
                _localPlayerId.Value,
                null,
                characterName,
                ready,
                null);
            SendEnvelope(MessageTypes.LobbyUpdate, EnvelopeCodec.EncodePayload(update));
            Log($"lobby update sent ready={ready?.ToString() ?? "-"} char={characterName ?? "-"}");
            return true;
        }

        ApplyHostLobbyUpdate(_localPlayerId.Value, null, normalizedCharacter, ready, difficulty);
        return true;
    }

    /// <summary>Host 领队选路：在 InRun 态单调递增 MoveSeq 并广播 MapMove，Client 禁止调用。</summary>
    public void RequestMapMove(int areaIndex, int targetX, int targetY, string tileType)
    {
        if (IsHost) { _runCoordX = targetX; _runCoordY = targetY; }

        if (!IsHost) throw new InvalidOperationException("only host can request map move");
        if (_state != CoopSessionState.InRun)
            throw new InvalidOperationException("map move is only allowed in run state");
        string normalizedType = string.IsNullOrWhiteSpace(tileType) ? "Unknown" : tileType.Trim();
        _mapMoveSeq++;
        _currentAreaIndex = areaIndex;
        var message = new MapMoveMessage(_mapMoveSeq, areaIndex, targetX, targetY, normalizedType);
        _latestMapMove = message;
        SendEnvelope(MessageTypes.MapMove, EnvelopeCodec.EncodePayload(message));
        MapMoveReceived?.Invoke(message);
        Log($"map move seq={message.MoveSeq} area={areaIndex} coord=({targetX},{targetY}) type={normalizedType}");
    }

    /// <summary>上报节点离场屏障 Ready 状态；Host 本地环回同一入口，Client 发给 Host 仲裁。</summary>
    public void SetNodeBarrierReady(int nodeSeq, string nodeType, int coordX, int coordY, bool ready)
    {
        string normalizedType = string.IsNullOrWhiteSpace(nodeType) ? "Unknown" : nodeType.Trim();
        var message = new NodeBarrierMessage(
            nodeSeq,
            normalizedType,
            coordX,
            coordY,
            _localPlayerId.Value,
            ready);
        if (IsHost)
        {
            HandleNodeBarrierOnHost(message, null);
        }
        else
        {
            _pendingNodeBarrier = ready ? message : null;
            SendEnvelope(MessageTypes.NodeBarrier, EnvelopeCodec.EncodePayload(message));
        }
    }

    /// <summary>Client 重发仍在等待的节点屏障；Host 收到已释放节点会幂等补发释放消息。</summary>
    public void ResendPendingNodeBarrierState()
    {
        if (IsHost) return;
        NodeBarrierMessage? pending = _pendingNodeBarrier;
        if (pending == null) return;
        var key = (pending.NodeSeq, pending.NodeType, pending.CoordX, pending.CoordY);
        if (_releasedNodeKeys.Contains(key)) return;
        SendEnvelope(MessageTypes.NodeBarrier, EnvelopeCodec.EncodePayload(pending));
        Log($"resend pending node barrier seq={pending.NodeSeq} type={pending.NodeType}");
    }

    /// <summary>
    /// 战斗结束切回 InRun：保留 Seed/AttackOrder/大厅成员/血量与 MapMoveSeq，
    /// 清理上一场战斗的敌人账本、回合/敌方阶段屏障与赠骰瞬态状态。
    /// </summary>
    public void NotifyBattleEnded(int battleId)
    {
        if (_state == CoopSessionState.InRun) return;
        if (_state != CoopSessionState.InBattle)
        {
            Log($"ignore NotifyBattleEnded outside battle state={_state} battle={battleId}");
            return;
        }
        _ledger.Reset();
        _latestEnemySnapshot = null;
        _latestBarrierRelease = null;
        _pendingBarrier = null;
        _releasedKeys.Clear();
        _releasedMessages.Clear();
        _downedPlayers.Clear();
        _support.ClearBattleState();
        _processedGiftPlaceIds.Clear();
        _processedGiftRejectIds.Clear();
        _processedSupportRejectIds.Clear();
        _processedDonationIds.Clear();
        _seenEnemyPhaseGrants.Clear();
        _enemyPhase.Reset();
        _activeEnemyPhaseDefenderId = 0;
        _activeEnemyPhaseName = null;
        _latestEnemyPhaseGrant = null;
        _teamDefeated = false;
        _battleVictoryNotifiedId = 0;
        _barrier.Reset(0, 0, TurnBarrierPhase.SelectReady);
        _currentBattleId = 0;
        _currentTurnNumber = 0;
        _state = CoopSessionState.InRun;
        Log($"battle ended -> InRun battle={battleId}");
    }

    /// <summary>Host 广播区域切换（Area 1 -> Area 2），两端同步更新当前区域。</summary>
    public void HostNotifyAreaTransition(int fromAreaIndex, int toAreaIndex, string areaTitle)
    {
        if (!IsHost) throw new InvalidOperationException("only host can notify area transition");
        string title = areaTitle ?? string.Empty;
        var message = new AreaTransitionMessage(fromAreaIndex, toAreaIndex, title);
        _currentAreaIndex = toAreaIndex;
        _currentAreaTitle = title;
        SendEnvelope(MessageTypes.AreaTransition, EnvelopeCodec.EncodePayload(message));
        AreaTransitionReceived?.Invoke(message);
        Log($"area transition {fromAreaIndex}->{toAreaIndex} title={title}");
    }

    /// <summary>Host 广播整局结算并切回 Lobby，允许玩家返回大厅开启下一局。</summary>
    public void HostNotifyRunFinished(bool victory, string reason, int areaIndex, int battlesWon)
    {
        if (!IsHost) throw new InvalidOperationException("only host can notify run finished");
        string normalizedReason = string.IsNullOrWhiteSpace(reason) ? (victory ? "victory" : "defeat") : reason.Trim();
        var message = new RunFinishedMessage(victory, normalizedReason, areaIndex, battlesWon);
        _lastRunSummary = message;
        _currentAreaIndex = areaIndex;
        SendEnvelope(MessageTypes.RunFinished, EnvelopeCodec.EncodePayload(message));
        ResetRunTransientState();
        _state = CoopSessionState.Lobby;
        RunFinishedReceived?.Invoke(message);
        Log($"run finished victory={victory} reason={normalizedReason} area={areaIndex} battles={battlesWon}");
    }

    /// <summary>Host 发起一局联机；拒绝保留种子 -1 与 999（游戏内特殊种子语义）。</summary>
    public void RequestStartRun(int sessionSeed, string difficulty = DefaultDifficulty)
    {
        if (!IsHost) throw new InvalidOperationException("only host can start a run");
        if (_state != CoopSessionState.Lobby)
            throw new InvalidOperationException("run can only be started from lobby");
        if (sessionSeed < 0 || sessionSeed == 999)
            throw new ArgumentException("sessionSeed must be non-negative and not 999", nameof(sessionSeed));
        if (string.IsNullOrWhiteSpace(difficulty))
            throw new ArgumentException("difficulty is required", nameof(difficulty));

        _sessionSeed = sessionSeed;
        // Host 局内重连 Token 在 Lobby 初始化时生成并通过 HelloAck 下发给 Client，
        // 同一 Host 会话跨多局保持稳定，避免 Client 重启后无法证明原槽位身份。
        if (string.IsNullOrEmpty(_sessionToken))
            _sessionToken = Guid.NewGuid().ToString("N").Substring(0, 8);
        _disconnectedPlayers.Clear();
        _runCoordX = 0;
        _runCoordY = 0;
        _battlesWon = 0;
        _lastRejoinSnapshot = null;
        _rejoinHashMismatchCounts.Clear();
        _lastAppliedRevision = 0;
        _lastAppliedStateHash = string.Empty;

        List<LobbyPlayerInfo> players = _lobbyState != null
            ? new List<LobbyPlayerInfo>(_lobbyState.Players)
            : new List<LobbyPlayerInfo> { new(_localPlayerId.Value, _localPlayerName, _localCharacter, false) };

        List<int> attackOrder = _lobbyState != null && _lobbyState.AttackOrder.Count > 0
            ? new List<int>(_lobbyState.AttackOrder)
            : players.Select(p => p.PlayerId).ToList();

        if (_lobbyState != null)
        {
            _lobbyState = new LobbyStateMessage(_lobbyState.MaxPlayers, difficulty, players, attackOrder);
        }

        _mapMoveSeq = 0;
        _latestMapMove = null;
        _currentAreaIndex = 0;
        _currentAreaTitle = string.Empty;
        _lastRunSummary = null;
        _nodeBarrier.Reset();
        _nodeBarrierReleases.Clear();
        _releasedNodeKeys.Clear();
        _nodeBarrierReadyMessages.Clear();
        _latestNodeBarrierRelease = null;

        var message = new RunStartMessage(sessionSeed, difficulty, players, attackOrder);
        _state = CoopSessionState.InRun;
        SendEnvelope(MessageTypes.RunStart, EnvelopeCodec.EncodePayload(message));
        RunStartReceived?.Invoke(message);
        Log($"host started run seed={sessionSeed} difficulty={difficulty}");
    }

    /// <summary>Host 在首战敌人创建后初始化权威账本，按当前人数缩放并广播初始快照。</summary>
    public void HostInitializeBattle(int battleId, int turnNumber, IReadOnlyList<BaseEnemyInit> baseEnemies)
    {
        if (!IsHost) throw new InvalidOperationException("only host can initialize battle");
        ArgumentNullException.ThrowIfNull(baseEnemies);

        int playerCount = _lobbyState?.Players.Count ?? 1;
        if (playerCount < 1) playerCount = 1;

        var (battleInit, initialDelta) = _ledger.InitializeBattle(battleId, baseEnemies, playerCount, turnNumber);

        _currentBattleId = battleId;
        _currentTurnNumber = turnNumber;
        _latestEnemySnapshot = initialDelta;
        _state = CoopSessionState.InBattle;
        _releasedKeys.Clear();
        _releasedMessages.Clear();
        _latestBarrierRelease = null;
        _pendingBarrier = null;
        _downedPlayers.Clear();
        _support.ClearBattleState();
        _processedGiftPlaceIds.Clear();
        _processedGiftRejectIds.Clear();
        _processedSupportRejectIds.Clear();
        _processedDonationIds.Clear();
        _seenEnemyPhaseGrants.Clear();
        _enemyPhase.Reset();
        _activeEnemyPhaseDefenderId = 0;
        _activeEnemyPhaseName = null;
        _latestEnemyPhaseGrant = null;
        _teamDefeated = false;
        _battleVictoryNotifiedId = 0;
        _barrier.Reset(battleId, turnNumber, TurnBarrierPhase.SelectReady);

        SendEnvelope(MessageTypes.BattleInit, EnvelopeCodec.EncodePayload(battleInit));
        SendEnvelope(MessageTypes.EnemyStateDelta, EnvelopeCodec.EncodePayload(initialDelta));
        BattleInitialized?.Invoke(battleInit);
        EnemyStateUpdated?.Invoke(initialDelta);
        Log($"battle initialized id={battleId} turn={turnNumber} enemies={baseEnemies.Count} players={playerCount}");
    }

    /// <summary>
    /// 提交战斗效果意图：Client 发往 Host；Host 本地也进入同一裁决方法，不走特权捷径。
    /// </summary>
    public void SubmitCombatIntent(CombatEffectIntentMessage intent)
    {
        ArgumentNullException.ThrowIfNull(intent);

        if (IsHost)
        {
            HandleCombatIntentOnHost(intent);
        }
        else
        {
            SendEnvelope(MessageTypes.CombatEffectIntent, EnvelopeCodec.EncodePayload(intent));
        }
    }

    public void SetTurnReady(int battleId, int turnNumber, bool ready)
    {
        string stateHash = _latestEnemySnapshot?.StateHash ?? string.Empty;
        var message = new TurnBarrierMessage(
            battleId,
            turnNumber,
            TurnBarrierPhase.SelectReady,
            _localPlayerId.Value,
            ready,
            stateHash);

        if (IsHost)
        {
            HandleTurnBarrierOnHost(message);
        }
        else
        {
            // Client 记录当前屏障请求，供看门狗/逃生阀幂等重发
            _pendingBarrier = ready ? message : null;
            SendEnvelope(MessageTypes.TurnBarrier, EnvelopeCodec.EncodePayload(message));
        }
    }

    public void ReportTurnEnded(int battleId, int turnNumber, string localStateHash)
    {
        var message = new TurnBarrierMessage(
            battleId,
            turnNumber,
            TurnBarrierPhase.EndTurn,
            _localPlayerId.Value,
            true,
            localStateHash ?? string.Empty);

        if (IsHost)
        {
            HandleTurnBarrierOnHost(message);
        }
        else
        {
            _pendingBarrier = message;
            SendEnvelope(MessageTypes.TurnBarrier, EnvelopeCodec.EncodePayload(message));
        }
    }

    /// <summary>Host 设置受击顺序：保留大厅玩家的有效排列并补齐缺失成员后广播。</summary>
    public void SetAttackOrder(IReadOnlyList<int> order)
    {
        if (!IsHost) throw new InvalidOperationException("only host can set attack order");
        ArgumentNullException.ThrowIfNull(order);

        List<int> lobbyIds = GetLobbyPlayerIdsRaw();
        List<int> normalized = new();
        foreach (int id in order)
        {
            if (lobbyIds.Contains(id) && !normalized.Contains(id)) normalized.Add(id);
        }
        foreach (int id in lobbyIds)
        {
            if (!normalized.Contains(id)) normalized.Add(id);
        }

        if (_lobbyState != null)
        {
            _lobbyState = new LobbyStateMessage(
                _lobbyState.MaxPlayers,
                _lobbyState.Difficulty,
                new List<LobbyPlayerInfo>(_lobbyState.Players),
                normalized);
        }

        var message = new AttackOrderUpdateMessage(new List<int>(normalized));
        SendEnvelope(MessageTypes.AttackOrderUpdate, EnvelopeCodec.EncodePayload(message));
        AttackOrderUpdated?.Invoke(message);
        Log($"attack order updated: {string.Join(',', normalized)}");
    }

    /// <summary>Host 召唤随人数缩放的新敌人并广播召唤事件与完整账本快照。</summary>
    public void HostSummonEnemy(int battleId, int turnNumber, string enemyName, int baseMaxHp, int currentBlock)
    {
        if (!IsHost) throw new InvalidOperationException("only host can summon enemy");

        int playerCount = _lobbyState?.Players.Count ?? 1;
        if (playerCount < 1) playerCount = 1;
        var (summoned, delta) = _ledger.SummonEnemy(battleId, enemyName, baseMaxHp, currentBlock, playerCount);
        _latestEnemySnapshot = delta;

        var summonedMessage = new EnemySummonedMessage(
            battleId,
            turnNumber,
            summoned.Index,
            summoned.Name,
            summoned.BaseMaxHp,
            summoned.CurrentBlock,
            summoned.ScaledMaxHp);
        SendEnvelope(MessageTypes.EnemySummoned, EnvelopeCodec.EncodePayload(summonedMessage));
        SendEnvelope(MessageTypes.EnemyStateDelta, EnvelopeCodec.EncodePayload(delta));
        EnemySummoned?.Invoke(summonedMessage);
        EnemyStateUpdated?.Invoke(delta);
        Log($"enemy summoned index={summoned.Index} name={summoned.Name} hp={summoned.ScaledMaxHp}");
    }

    /// <summary>进入敌方阶段（BeforePlayer / AfterPlayer）；两端调用后由 Host 逐个授予受击权。</summary>
    public void EnterEnemyPhase(int battleId, int turnNumber, string phaseName)
    {
        if (string.IsNullOrWhiteSpace(phaseName))
            throw new ArgumentException("phaseName is required", nameof(phaseName));
        string normalized = phaseName.Trim();

        if (IsHost)
        {
            if (battleId != _currentBattleId || turnNumber != _currentTurnNumber)
            {
                Log($"ignore stale enemy phase enter battle={battleId} turn={turnNumber} phase={normalized}");
                return;
            }
            if (!TryNormalizeEnemyPhaseName(normalized, out string hostPhase))
            {
                Log($"reject invalid enemy phase enter name '{normalized}'");
                return;
            }
            EnemyPhaseStep beginStep = EnsureEnemyPhaseContext(battleId, turnNumber, hostPhase);
            if (!_enemyPhase.Matches(battleId, turnNumber, hostPhase))
            {
                Log($"reject enemy phase enter without matching context battle={battleId} turn={turnNumber} phase={hostPhase}");
                return;
            }
            HandleEnemyPhaseStep(beginStep, battleId, turnNumber, hostPhase);
            EnemyPhaseStep readyStep = _enemyPhase.MarkReady(_localPlayerId.Value);
            HandleEnemyPhaseStep(readyStep, battleId, turnNumber, hostPhase);
        }
        else
        {
            var ready = new EnemyPhaseReadyMessage(battleId, turnNumber, normalized, _localPlayerId.Value);
            SendEnvelope(MessageTypes.EnemyPhaseReady, EnvelopeCodec.EncodePayload(ready));
        }
    }

    /// <summary>当前防御者本地敌方阶段结束后上报完成，Host 推进到下一位存活防御者或结束阶段。</summary>
    public void ReportEnemyPhaseDone(int battleId, int turnNumber, string phaseName)
    {
        if (string.IsNullOrWhiteSpace(phaseName))
            throw new ArgumentException("phaseName is required", nameof(phaseName));
        string normalized = phaseName.Trim();
        var message = new EnemyPhaseTurnDoneMessage(battleId, turnNumber, normalized, _localPlayerId.Value);
        if (IsHost)
        {
            HandleEnemyPhaseDoneOnHost(message, null);
        }
        else
        {
            SendEnvelope(MessageTypes.EnemyPhaseTurnDone, EnvelopeCodec.EncodePayload(message));
        }
    }

    /// <summary>本地玩家倒地后进入观战；Host 会立即重算屏障与敌方阶段，避免死等倒地者。</summary>
    public void ReportLocalPlayerDowned(int battleId, int turnNumber)
    {
        if (IsHost)
        {
            HandlePlayerDownedOnHost(battleId, turnNumber, _localPlayerId.Value, true);
        }
        else
        {
            var message = new PlayerDownedMessage(battleId, turnNumber, _localPlayerId.Value, true);
            SendEnvelope(MessageTypes.PlayerDowned, EnvelopeCodec.EncodePayload(message));
        }
    }

    /// <summary>Host 宣布战斗胜利：倒地玩家免费恢复 1 HP，幸存者血量保持不变。</summary>
    public void HostNotifyBattleVictory(int battleId)
    {
        if (!IsHost) throw new InvalidOperationException("only host can notify battle victory");

        var revived = new Dictionary<int, int>();
        foreach (int playerId in _downedPlayers.OrderBy(id => id).ToList())
        {
            int maxHp = _teammates.TryGetValue(playerId, out TeammateStatusMessage? status) && status.MaxHp > 0
                ? status.MaxHp
                : CoopHealthRules.FreeReviveHp;
            int revivedHp = CoopHealthRules.ComputePostBattleReviveHp(0, maxHp);
            revived[playerId] = revivedHp;
            SetTeammateHealth(playerId, revivedHp, maxHp, isDowned: false);
        }
        _downedPlayers.Clear();
        _teamDefeated = false;
        _battleVictoryNotifiedId = battleId;

        var message = new BattleVictoryReviveMessage(battleId, revived);
        SendEnvelope(MessageTypes.BattleVictoryRevive, EnvelopeCodec.EncodePayload(message));
        BattleVictoryReviveReceived?.Invoke(message);
        Log($"battle victory revive battle={battleId} revived={revived.Count}");
    }

    /// <summary>发起 1:1 无损匀血请求，返回本次唯一 donationId 供幂等追踪。</summary>
    public string RequestDonateHealth(int toPlayerId, int amount)
    {
        string donationId = Guid.NewGuid().ToString("N");
        var intent = new DonateHealthIntentMessage(
            donationId,
            _currentBattleId,
            _localPlayerId.Value,
            toPlayerId,
            amount);
        if (IsHost)
        {
            HandleDonateHealthIntentOnHost(intent, null);
        }
        else
        {
            SendEnvelope(MessageTypes.DonateHealthIntent, EnvelopeCodec.EncodePayload(intent));
        }
        return donationId;
    }

    /// <summary>发起跨玩家赠骰请求，返回本回合唯一 giftId 供幂等追踪。</summary>
    public string SendGiftDice(
        int toPlayerId,
        string compressedDice,
        int faceIndex,
        string diceType,
        int faceValue,
        int energyCost,
        int preferredSlotX = -1,
        int preferredSlotY = -1,
        string? giftId = null,
        IReadOnlyList<string>? properties = null)
    {
        if (_state != CoopSessionState.InBattle)
            throw new InvalidOperationException("gift dice is only allowed in battle");
        if (toPlayerId <= 0 || toPlayerId == _localPlayerId.Value)
            throw new ArgumentException("toPlayerId must be another player", nameof(toPlayerId));
        if (string.IsNullOrWhiteSpace(compressedDice))
            throw new ArgumentException("compressedDice is required", nameof(compressedDice));
        if (energyCost < 0)
            throw new ArgumentOutOfRangeException(nameof(energyCost), energyCost, "energyCost must be non-negative");

        string id = string.IsNullOrWhiteSpace(giftId)
            ? $"gift_{_localPlayerId.Value}_{_currentBattleId}_{_currentTurnNumber}_{Guid.NewGuid():N}"
            : giftId.Trim();
        var message = new GiftDicePlaceMessage(
            id,
            _currentBattleId,
            _currentTurnNumber,
            _localPlayerId.Value,
            toPlayerId,
            compressedDice,
            faceIndex,
            diceType ?? string.Empty,
            faceValue,
            energyCost,
            preferredSlotX,
            preferredSlotY,
            properties == null ? null : new List<string>(properties));
        if (IsHost)
        {
            HandleGiftDicePlaceOnHost(message);
        }
        else
        {
            SendEnvelope(MessageTypes.GiftDicePlace, EnvelopeCodec.EncodePayload(message));
        }
        return id;
    }

    /// <summary>接收方确认赠骰已放入指定棋盘格。</summary>
    public void AckGiftDice(string giftId, int battleId, int turnNumber, int fromPlayerId, int actualSlotX, int actualSlotY)
    {
        var message = new GiftDiceAckMessage(
            giftId,
            battleId,
            turnNumber,
            fromPlayerId,
            _localPlayerId.Value,
            actualSlotX,
            actualSlotY);
        if (IsHost)
        {
            HandleGiftDiceAckOnHost(message);
        }
        else
        {
            SendEnvelope(MessageTypes.GiftDiceAck, EnvelopeCodec.EncodePayload(message));
        }
    }

    /// <summary>接收方退回赠骰；Host 会幂等拒绝并自动取消发送方已标记的 Ready。</summary>
    public void RejectGiftDice(string giftId, int battleId, int turnNumber, int fromPlayerId, string reason)
    {
        string normalizedReason = string.IsNullOrWhiteSpace(reason) ? "rejected_by_receiver" : reason.Trim();
        var message = new GiftDiceRejectMessage(
            giftId,
            battleId,
            turnNumber,
            fromPlayerId,
            _localPlayerId.Value,
            normalizedReason);
        if (IsHost)
        {
            HandleGiftDiceRejectOnHost(message);
        }
        else
        {
            SendEnvelope(MessageTypes.GiftDiceReject, EnvelopeCodec.EncodePayload(message));
        }
    }

    /// <summary>发起跨玩家药水支援请求，返回本次唯一 supportId 供幂等追踪。</summary>
    public string SendSupportPotion(
        int toPlayerId,
        string potionTitle,
        IReadOnlyList<SupportEffectDto> effects,
        string? supportId = null)
    {
        if (_state != CoopSessionState.InBattle)
            throw new InvalidOperationException("support potion is only allowed in battle");
        if (toPlayerId <= 0 || toPlayerId == _localPlayerId.Value)
            throw new ArgumentException("toPlayerId must be another player", nameof(toPlayerId));
        if (string.IsNullOrWhiteSpace(potionTitle) || potionTitle.Length > 128)
            throw new ArgumentException("potionTitle is required and must be <= 128 chars", nameof(potionTitle));
        if (!AreSupportEffectsValid(effects))
            throw new ArgumentException("effects must be non-empty and contain valid kinds/amounts", nameof(effects));

        string id = string.IsNullOrWhiteSpace(supportId)
            ? $"support_{_localPlayerId.Value}_{_currentBattleId}_{_currentTurnNumber}_{Guid.NewGuid():N}"
            : supportId.Trim();
        var copiedEffects = new List<SupportEffectDto>(effects);
        var message = new SupportPotionUseMessage(
            id,
            _currentBattleId,
            _currentTurnNumber,
            _localPlayerId.Value,
            toPlayerId,
            potionTitle.Trim(),
            copiedEffects);
        if (IsHost)
        {
            HandleSupportPotionOnHost(message);
        }
        else
        {
            SendEnvelope(MessageTypes.SupportPotionUse, EnvelopeCodec.EncodePayload(message));
        }
        return id;
    }

    /// <summary>登记玩家当前血量与上限，供匀血与复活规则读取最新记录。</summary>
    public void RegisterPlayerHealth(int playerId, int currentHp, int maxHp)
    {
        SetTeammateHealth(playerId, currentHp, maxHp, isDowned: null);
    }

    public void RegisterPlayerHealth(TeammateStatusMessage status)
    {
        ArgumentNullException.ThrowIfNull(status);
        _teammates[status.PlayerId] = PreserveBoardSnapshots(status);
    }

    /// <summary>仅更新血量等基础字段时保留最近一次棋盘/手牌快照，避免旧端纯血量状态清空透视数据。</summary>
    private TeammateStatusMessage PreserveBoardSnapshots(TeammateStatusMessage status)
    {
        if (status.BoardSlots != null && status.BoardSlots.Count > 64)
            status = status with { BoardSlots = status.BoardSlots.Take(64).ToList() };
        if (status.HandDice != null && status.HandDice.Count > 32)
            status = status with { HandDice = status.HandDice.Take(32).ToList() };
        if (!_teammates.TryGetValue(status.PlayerId, out TeammateStatusMessage? existing) || existing == null)
            return status;
        List<BoardSlotSyncDto>? slots = status.BoardSlots ?? existing.BoardSlots;
        List<HandDiceSyncDto>? hand = status.HandDice ?? existing.HandDice;
        string visualName = string.IsNullOrEmpty(status.BoardVisualName) ? existing.BoardVisualName : status.BoardVisualName;
        float vpW = status.BoardViewportWidth > 0f ? status.BoardViewportWidth : existing.BoardViewportWidth;
        float vpH = status.BoardViewportHeight > 0f ? status.BoardViewportHeight : existing.BoardViewportHeight;
        if (ReferenceEquals(slots, status.BoardSlots)
            && ReferenceEquals(hand, status.HandDice)
            && string.Equals(visualName, status.BoardVisualName, StringComparison.Ordinal)
            && vpW == status.BoardViewportWidth && vpH == status.BoardViewportHeight)
            return status;
        return status with
        {
            BoardSlots = slots,
            HandDice = hand,
            BoardVisualName = visualName,
            BoardViewportWidth = vpW,
            BoardViewportHeight = vpH,
        };
    }

    /// <summary>请求 Host 重发权威敌人快照与最近一次已释放屏障，用于丢包或状态卡死恢复。</summary>
    public void RequestResync(string reason = "manual")
    {
        string normalized = string.IsNullOrWhiteSpace(reason) ? "manual" : reason;
        _lastResyncRequestUtcMs = NowMs();
        if (IsHost)
        {
            ResendAuthoritativeState(normalized);
            return;
        }

        var request = new ResyncRequestMessage(_currentBattleId, _currentTurnNumber, normalized);
        SendEnvelope(MessageTypes.ResyncRequest, EnvelopeCodec.EncodePayload(request));
        Log($"resync requested reason={normalized}");
    }

    /// <summary>
    /// Client 重发仍在等待的屏障请求；Host 收到已释放阶段的重复屏障时会直接补发对应的释放消息。
    /// </summary>
    public void ResendPendingBarrierState()
    {
        if (IsHost) return;
        TurnBarrierMessage? pending = _pendingBarrier;
        if (pending == null) return;
        if (_releasedKeys.Contains((pending.BattleId, pending.TurnNumber, pending.Phase))) return;

        SendEnvelope(MessageTypes.TurnBarrier, EnvelopeCodec.EncodePayload(pending));
        Log($"resend pending barrier battle={pending.BattleId} turn={pending.TurnNumber} phase={pending.Phase}");
    }

    public void PublishLocalStatus(TeammateStatusMessage status)
    {
        ArgumentNullException.ThrowIfNull(status);
        status = PreserveBoardSnapshots(status);
        _teammates[status.PlayerId] = status;
        SendEnvelope(MessageTypes.TeammateStatus, EnvelopeCodec.EncodePayload(status));
    }

    /// <summary>Host 侧由适配层同步当前地图坐标/已胜场数，供重连快照恢复局内进度。</summary>
    public void HostReportRunProgress(int coordX, int coordY, int battlesWon)
    {
        if (!IsHost) return;
        _runCoordX = coordX;
        _runCoordY = coordY;
        _battlesWon = Math.Max(0, battlesWon);
    }

    /// <summary>请求切换受击顺序：Host 直接轮转，Client 发请求交由 Host 裁决并广播。</summary>
    public bool RequestAttackOrderSwap()
    {
        if (_state != CoopSessionState.Lobby && _state != CoopSessionState.InRun && _state != CoopSessionState.InBattle)
            return false;
        if (IsHost)
        {
            IReadOnlyList<int> current = AttackOrder;
            if (current.Count < 2) return false;
            List<int> rotated = current.Skip(1).Concat(current.Take(1)).ToList();
            SetAttackOrder(rotated);
            return true;
        }
        SendEnvelope(MessageTypes.AttackOrderSwapRequest, EnvelopeCodec.EncodePayload(
            new AttackOrderSwapRequestMessage(_localPlayerId.Value)));
        return true;
    }

    /// <summary>Client 完成本地场景/战斗对齐后向 Host 回报，Host 据此清除掉线标记并补发权威状态。</summary>
    public void SendRejoinComplete(int battleId, long appliedRevision, string? stateHash, bool usedLocalSave)
    {
        if (IsHost) return;
        var message = new RejoinCompleteMessage(
            _localPlayerId.Value,
            battleId,
            (int)Math.Min(int.MaxValue, Math.Max(0, appliedRevision)),
            stateHash ?? string.Empty,
            usedLocalSave);
        _lastAppliedRevision = (int)Math.Min(int.MaxValue, Math.Max(0, appliedRevision));
        _lastAppliedStateHash = stateHash ?? string.Empty;
        SendEnvelope(MessageTypes.RejoinComplete, EnvelopeCodec.EncodePayload(message));
        _isRejoining = false;
        Log($"rejoin complete sent battle={battleId} revision={appliedRevision} usedLocalSave={usedLocalSave}");
    }

    /// <summary>客户端/主机由 UI 触发的回大厅复位：清空局内瞬态并把状态切回 Lobby（连接保持）。</summary>
    public void ReturnToLobby()
    {
        ResetRunTransientState();
        _disconnectedPlayers.Clear();
        _peerDisconnectNotified = false;
        _peerDisconnectedReason = null;
        _battlesWon = 0;
        _isRejoining = false;
        _lastJoinWasRejoin = false;
        _lastRejoinSnapshot = null;
        _lastRejoinLocalHp = 0;
        _lastRejoinLocalMaxHp = 0;
        _lastRejoinLocalBlock = 0;
        _rejoinHashMismatchCounts.Clear();
        if (IsHost || _remoteConnected) _state = CoopSessionState.Lobby;
        RaiseLobbyUpdated();
        Log("session returned to lobby state");
    }

    /// <summary>重连失败时清理本地重连瞬态，避免适配层永久停留在 IsRejoining。</summary>
    public void AbortRejoin(string reason = "rejoin_failed")
    {
        _isRejoining = false;
        _lastJoinWasRejoin = false;
        _lastRejoinSnapshot = null;
        _lastError = string.IsNullOrWhiteSpace(reason) ? "rejoin_failed" : reason;
        Log($"rejoin aborted: {_lastError}");
    }

    private void EnsureHostLobbyInitialized()
    {
        if (_hostLobbyInitialized) return;
        _hostLobbyInitialized = true;
        _state = CoopSessionState.Lobby;
        _remoteConnected = false;
        if (string.IsNullOrEmpty(_sessionToken))
            _sessionToken = Guid.NewGuid().ToString("N").Substring(0, 8);
        _lobbyState = new LobbyStateMessage(
            _maxPlayers,
            DefaultDifficulty,
            new List<LobbyPlayerInfo>
            {
                new(_localPlayerId.Value, _localPlayerName, _localCharacter, false),
            },
            new List<int> { _localPlayerId.Value });
        RaiseLobbyUpdated();
        Log($"host started, local player id={_localPlayerId.Value}");
    }

    private void SendHello()
    {
        var hello = new HelloMessage
        {
            ProtocolVersion = ProtocolVersions.ProtocolVersion,
            TargetGameVersion = ProtocolVersions.TargetGameVersion,
            FrameworkVersion = ProtocolVersions.FrameworkVersion,
            CoopVersion = ProtocolVersions.CoopVersion,
            PlayerName = _localPlayerName,
            RejoinToken = _requestedRejoinToken,
            RequestedPlayerId = _requestedPlayerId,
        };
        SendEnvelope(MessageTypes.Hello, EnvelopeCodec.EncodePayload(hello));
    }

    private void HandleIncomingFrame(byte[] payload)
    {
        NetEnvelope envelope = EnvelopeCodec.DecodeEnvelope(payload);
        // 任意可解码的合法消息都算对端存活信号，包括心跳、状态与屏障消息
        _lastPeerActivityUtcMs = NowMs();
        switch (envelope.MsgType)
        {
            case MessageTypes.Hello:
                HandleHello(EnvelopeCodec.DecodePayload<HelloMessage>(envelope.PayloadJson));
                break;

            case MessageTypes.HelloAck:
                HandleHelloAck(EnvelopeCodec.DecodePayload<HelloAckMessage>(envelope.PayloadJson));
                break;

            case MessageTypes.Ping:
                HandlePing(EnvelopeCodec.DecodePayload<PingMessage>(envelope.PayloadJson));
                break;

            case MessageTypes.Pong:
                break;

            case MessageTypes.LobbyState:
                HandleLobbyState(EnvelopeCodec.DecodePayload<LobbyStateMessage>(envelope.PayloadJson));
                break;

            case MessageTypes.RunStart:
                HandleRunStart(EnvelopeCodec.DecodePayload<RunStartMessage>(envelope.PayloadJson));
                break;

            case MessageTypes.BattleInit:
                HandleBattleInit(EnvelopeCodec.DecodePayload<BattleInitMessage>(envelope.PayloadJson));
                break;

            case MessageTypes.CombatEffectIntent:
                HandleCombatIntentOnHost(
                    EnvelopeCodec.DecodePayload<CombatEffectIntentMessage>(envelope.PayloadJson),
                    envelope.SenderId);
                break;

            case MessageTypes.EnemyStateDelta:
                HandleEnemyStateDelta(EnvelopeCodec.DecodePayload<EnemyStateDeltaMessage>(envelope.PayloadJson));
                break;

            case MessageTypes.TurnBarrier:
                HandleTurnBarrierOnHost(
                    EnvelopeCodec.DecodePayload<TurnBarrierMessage>(envelope.PayloadJson),
                    envelope.SenderId);
                break;

            case MessageTypes.TurnBarrierRelease:
                HandleTurnBarrierRelease(EnvelopeCodec.DecodePayload<TurnBarrierReleaseMessage>(envelope.PayloadJson));
                break;

            case MessageTypes.TeammateStatus:
                HandleTeammateStatus(
                    EnvelopeCodec.DecodePayload<TeammateStatusMessage>(envelope.PayloadJson),
                    envelope.SenderId);
                break;

            case MessageTypes.ResyncRequest:
                HandleResyncRequestOnHost(
                    EnvelopeCodec.DecodePayload<ResyncRequestMessage>(envelope.PayloadJson),
                    envelope.SenderId);
                break;

            case MessageTypes.AttackOrderUpdate:
                HandleAttackOrderUpdate(
                    EnvelopeCodec.DecodePayload<AttackOrderUpdateMessage>(envelope.PayloadJson),
                    envelope.SenderId);
                break;

            case MessageTypes.EnemyPhaseReady:
                HandleEnemyPhaseReadyOnHost(
                    EnvelopeCodec.DecodePayload<EnemyPhaseReadyMessage>(envelope.PayloadJson),
                    envelope.SenderId);
                break;

            case MessageTypes.EnemyPhaseTurnGrant:
                HandleEnemyPhaseTurnGrant(
                    EnvelopeCodec.DecodePayload<EnemyPhaseTurnGrantMessage>(envelope.PayloadJson));
                break;

            case MessageTypes.EnemyPhaseTurnDone:
                HandleEnemyPhaseDoneOnHost(
                    EnvelopeCodec.DecodePayload<EnemyPhaseTurnDoneMessage>(envelope.PayloadJson),
                    envelope.SenderId);
                break;

            case MessageTypes.EnemySummoned:
                HandleEnemySummoned(EnvelopeCodec.DecodePayload<EnemySummonedMessage>(envelope.PayloadJson));
                break;

            case MessageTypes.PlayerDowned:
                HandlePlayerDownedOnHost(
                    EnvelopeCodec.DecodePayload<PlayerDownedMessage>(envelope.PayloadJson),
                    envelope.SenderId);
                break;

            case MessageTypes.TeamDefeated:
                HandleTeamDefeated(EnvelopeCodec.DecodePayload<TeamDefeatedMessage>(envelope.PayloadJson));
                break;

            case MessageTypes.BattleVictoryRevive:
                HandleBattleVictoryRevive(
                    EnvelopeCodec.DecodePayload<BattleVictoryReviveMessage>(envelope.PayloadJson));
                break;

            case MessageTypes.DonateHealthIntent:
                HandleDonateHealthIntentOnHost(
                    EnvelopeCodec.DecodePayload<DonateHealthIntentMessage>(envelope.PayloadJson),
                    envelope.SenderId);
                break;

            case MessageTypes.DonateHealthApplied:
                HandleDonateHealthApplied(
                    EnvelopeCodec.DecodePayload<DonateHealthAppliedMessage>(envelope.PayloadJson));
                break;

            case MessageTypes.GiftDicePlace:
            {
                GiftDicePlaceMessage message = EnvelopeCodec.DecodePayload<GiftDicePlaceMessage>(envelope.PayloadJson);
                if (IsHost) HandleGiftDicePlaceOnHost(message, envelope.SenderId);
                else HandleGiftDicePlaceOnClient(message, envelope.SenderId);
                break;
            }

            case MessageTypes.GiftDiceAck:
            {
                GiftDiceAckMessage message = EnvelopeCodec.DecodePayload<GiftDiceAckMessage>(envelope.PayloadJson);
                if (IsHost) HandleGiftDiceAckOnHost(message, envelope.SenderId);
                else HandleGiftDiceAckOnClient(message, envelope.SenderId);
                break;
            }

            case MessageTypes.GiftDiceReject:
            {
                GiftDiceRejectMessage message = EnvelopeCodec.DecodePayload<GiftDiceRejectMessage>(envelope.PayloadJson);
                if (IsHost) HandleGiftDiceRejectOnHost(message, envelope.SenderId);
                else HandleGiftDiceRejectOnClient(message, envelope.SenderId);
                break;
            }

            case MessageTypes.SupportPotionUse:
            {
                SupportPotionUseMessage message = EnvelopeCodec.DecodePayload<SupportPotionUseMessage>(envelope.PayloadJson);
                if (IsHost) HandleSupportPotionOnHost(message, envelope.SenderId);
                else HandleSupportPotionOnClient(message, envelope.SenderId);
                break;
            }

            case MessageTypes.SupportPotionAck:
                HandleSupportPotionAckOnClient(EnvelopeCodec.DecodePayload<SupportPotionAckMessage>(envelope.PayloadJson), envelope.SenderId);
                break;

            case MessageTypes.SupportPotionReject:
                HandleSupportPotionRejectOnClient(EnvelopeCodec.DecodePayload<SupportPotionRejectMessage>(envelope.PayloadJson), envelope.SenderId);
                break;

            case MessageTypes.LobbyUpdate:
                HandleLobbyUpdateOnHost(EnvelopeCodec.DecodePayload<LobbyUpdateMessage>(envelope.PayloadJson), envelope.SenderId);
                break;

            case MessageTypes.MapMove:
                HandleMapMoveOnClient(EnvelopeCodec.DecodePayload<MapMoveMessage>(envelope.PayloadJson), envelope.SenderId);
                break;

            case MessageTypes.NodeBarrier:
                HandleNodeBarrierOnHost(EnvelopeCodec.DecodePayload<NodeBarrierMessage>(envelope.PayloadJson), envelope.SenderId);
                break;

            case MessageTypes.NodeBarrierRelease:
                HandleNodeBarrierReleaseOnClient(EnvelopeCodec.DecodePayload<NodeBarrierReleaseMessage>(envelope.PayloadJson), envelope.SenderId);
                break;

            case MessageTypes.AreaTransition:
                HandleAreaTransitionOnClient(EnvelopeCodec.DecodePayload<AreaTransitionMessage>(envelope.PayloadJson), envelope.SenderId);
                break;

            case MessageTypes.RunFinished:
                HandleRunFinishedOnClient(EnvelopeCodec.DecodePayload<RunFinishedMessage>(envelope.PayloadJson), envelope.SenderId);
                break;

            case MessageTypes.AttackOrderSwapRequest:
                HandleAttackOrderSwapRequestOnHost(
                    EnvelopeCodec.DecodePayload<AttackOrderSwapRequestMessage>(envelope.PayloadJson),
                    envelope.SenderId);
                break;

            case MessageTypes.RejoinRequest:
                HandleRejoinRequestOnHost(
                    EnvelopeCodec.DecodePayload<RejoinRequestMessage>(envelope.PayloadJson),
                    envelope.SenderId);
                break;

            case MessageTypes.RunRejoinSnapshot:
                HandleRunRejoinSnapshotOnClient(
                    EnvelopeCodec.DecodePayload<RunRejoinSnapshotMessage>(envelope.PayloadJson),
                    envelope.SenderId);
                break;

            case MessageTypes.RejoinComplete:
                HandleRejoinCompleteOnHost(
                    EnvelopeCodec.DecodePayload<RejoinCompleteMessage>(envelope.PayloadJson),
                    envelope.SenderId);
                break;

            default:
                Log($"unknown message type: {envelope.MsgType}");
                break;
        }
    }

    private void HandleHello(HelloMessage hello)
    {
        if (!IsHost) return;

        var (ok, rejectReason) = VersionHandshakeValidator.Validate(hello);
        if (!ok)
        {
            RejectHandshake(rejectReason);
            return;
        }

        // 局内断线重连：保留原 Lobby/玩家槽位，不要求回到 Lobby 状态；
        // 已有在线远端时拒绝新的 Hello，避免第二个客户端抢占槽位。
        if (_state == CoopSessionState.InRun || _state == CoopSessionState.InBattle)
        {
            if (_remoteConnected)
            {
                RejectHandshake("session already has a remote player");
                return;
            }
            HandleRejoinHello(hello);
            return;
        }

        if (_state != CoopSessionState.Lobby)
        {
            RejectHandshake("run already started");
            return;
        }

        List<LobbyPlayerInfo> players = _lobbyState != null
            ? new List<LobbyPlayerInfo>(_lobbyState.Players)
            : new List<LobbyPlayerInfo> { new(_localPlayerId.Value, _localPlayerName, _localCharacter, false) };

        if (_remoteConnected)
        {
            RejectHandshake("session already has a remote player");
            return;
        }
        if (players.Count >= _maxPlayers)
        {
            RejectHandshake("lobby is full");
            return;
        }

        int assignedId = FindFreePlayerId(players);
        if (assignedId < 0)
        {
            RejectHandshake("lobby is full");
            return;
        }

        string remoteName = string.IsNullOrWhiteSpace(hello.PlayerName) ? $"Player{assignedId}" : hello.PlayerName;
        players.Add(new LobbyPlayerInfo(assignedId, remoteName, "Cinder", false));
        List<int> attackOrder = players.Select(p => p.PlayerId).ToList();
        _lobbyState = new LobbyStateMessage(_maxPlayers, _lobbyState?.Difficulty ?? DefaultDifficulty, players, attackOrder);
        MarkPeerConnected();
        _remotePlayerId = assignedId;
        _disconnectedPlayers.Remove(assignedId);

        var ack = new HelloAckMessage
        {
            Accepted = true,
            AssignedPlayerId = assignedId,
            RejectReason = string.Empty,
            HostGameVersion = ProtocolVersions.TargetGameVersion,
            IsRejoin = false,
            SessionToken = _sessionToken,
        };
        SendEnvelope(MessageTypes.HelloAck, EnvelopeCodec.EncodePayload(ack));
        SendEnvelope(MessageTypes.LobbyState, EnvelopeCodec.EncodePayload(_lobbyState));
        RaiseLobbyUpdated();
        Log($"accepted client '{remoteName}' as player {assignedId}");
    }

    private void HandleRejoinHello(HelloMessage hello)
    {
        string expectedToken = _sessionToken;
        if (string.IsNullOrEmpty(expectedToken)
            || !string.Equals(hello.RejoinToken, expectedToken, StringComparison.Ordinal))
        {
            RejectHandshake("invalid rejoin token");
            return;
        }

        List<LobbyPlayerInfo> players = _lobbyState?.Players != null
            ? new List<LobbyPlayerInfo>(_lobbyState.Players)
            : new List<LobbyPlayerInfo>
            {
                new(_localPlayerId.Value, _localPlayerName, _localCharacter, false),
            };

        int assignedId = ResolveRejoinPlayerId(hello, players);
        if (assignedId <= 0)
        {
            RejectHandshake("no disconnected player slot available for rejoin");
            return;
        }

        MarkPeerConnected();
        _remotePlayerId = assignedId;
        _lastJoinWasRejoin = true;
        _rejoinSnapshotSentForPlayerId = 0;
        _rejoinHashMismatchCounts.Remove(assignedId);

        var ack = new HelloAckMessage
        {
            Accepted = true,
            AssignedPlayerId = assignedId,
            RejectReason = string.Empty,
            HostGameVersion = ProtocolVersions.TargetGameVersion,
            IsRejoin = true,
            SessionToken = string.IsNullOrEmpty(_sessionToken)
                ? (_sessionToken = Guid.NewGuid().ToString("N").Substring(0, 8))
                : _sessionToken,
        };
        SendEnvelope(MessageTypes.HelloAck, EnvelopeCodec.EncodePayload(ack));
        SendRunRejoinSnapshot(assignedId);
        RaiseLobbyUpdated();
        Log($"accepted rejoin client '{hello.PlayerName}' as player {assignedId} state={_state} token={_sessionToken}");
    }

    private int ResolveRejoinPlayerId(HelloMessage hello, List<LobbyPlayerInfo> players)
    {
        // 仅允许重连到当前确实处于掉线状态的非 Host 槽位；
        // 显式请求了错误槽位时直接拒绝，防止抢占在线玩家。
        if (hello.RequestedPlayerId.HasValue)
        {
            int requested = hello.RequestedPlayerId.Value;
            if (requested == _localPlayerId.Value) return 0;
            if (_disconnectedPlayers.Contains(requested)
                && players.Any(p => p.PlayerId == requested))
                return requested;
            return 0;
        }
        foreach (int id in _disconnectedPlayers.OrderBy(id => id))
        {
            if (id != _localPlayerId.Value && players.Any(p => p.PlayerId == id))
                return id;
        }
        return 0;
    }

    private void HandleHelloAck(HelloAckMessage ack)
    {
        if (IsHost) return;

        _connectingStartedUtcMs = 0;
        if (!ack.Accepted)
        {
            string reason = string.IsNullOrWhiteSpace(ack.RejectReason) ? "handshake rejected" : ack.RejectReason;
            _lastError = reason;
            _remoteConnected = false;
            _state = CoopSessionState.Disconnected;
            // 被拒绝后关闭底层连接，避免半开连接残留或重复握手
            CloseTransportInBackground("handshake_rejected");
            HandshakeRejected?.Invoke(reason);
            Log($"handshake rejected: {reason}");
            return;
        }

        _localPlayerId = new PlayerId(ack.AssignedPlayerId);
        MarkPeerConnected();
        _lastJoinWasRejoin = ack.IsRejoin;
        if (!string.IsNullOrWhiteSpace(ack.SessionToken))
            _sessionToken = ack.SessionToken!;
        if (ack.IsRejoin)
        {
            // 等待 Host 紧随 HelloAck 下发的权威快照；同时回发 RejoinRequest 便于 Host 幂等补发。
            _state = CoopSessionState.Connecting;
            SendEnvelope(MessageTypes.RejoinRequest, EnvelopeCodec.EncodePayload(
                new RejoinRequestMessage(_localPlayerId.Value, _sessionToken, _currentBattleId, (int)Math.Min(int.MaxValue, _latestEnemySnapshot?.Revision ?? 0))));
            Log($"rejoin handshake accepted, assigned player id={_localPlayerId.Value} token={_sessionToken}");
            return;
        }
        if (_state == CoopSessionState.Connecting) _state = CoopSessionState.Lobby;
        Log($"handshake accepted, assigned player id={_localPlayerId.Value}");
    }

    private void RejectHandshake(string reason)
    {
        _lastError = reason;
        var ack = new HelloAckMessage
        {
            Accepted = false,
            AssignedPlayerId = 0,
            RejectReason = reason,
            HostGameVersion = ProtocolVersions.TargetGameVersion,
        };
        SendEnvelope(MessageTypes.HelloAck, EnvelopeCodec.EncodePayload(ack));
        HandshakeRejected?.Invoke(reason);
        Log($"rejected handshake: {reason}");
    }

    private static int FindFreePlayerId(List<LobbyPlayerInfo> players)
    {
        for (int candidate = 2; candidate < 2 + players.Count + 1; candidate++)
        {
            bool used = false;
            foreach (LobbyPlayerInfo player in players)
            {
                if (player.PlayerId == candidate)
                {
                    used = true;
                    break;
                }
            }
            if (!used) return candidate;
        }
        return -1;
    }

    private void HandleLobbyState(LobbyStateMessage lobby)
    {
        if (IsHost) return;
        _lobbyState = lobby;
        List<LobbyPlayerInfo>? lobbyPlayers = lobby.Players;
        if (_localPlayerId.Value > 0 && lobbyPlayers != null)
        {
            foreach (LobbyPlayerInfo player in lobbyPlayers)
            {
                if (player.PlayerId == _localPlayerId.Value
                    && TryNormalizeCharacterName(player.CharacterName, out string normalized))
                {
                    _localCharacter = normalized;
                    break;
                }
            }
        }
        if (_state == CoopSessionState.Connecting) _state = CoopSessionState.Lobby;
        RaiseLobbyUpdated();
        Log($"lobby updated, players={lobby.Players.Count}");
    }

    private void HandleRunStart(RunStartMessage message)
    {
        if (IsHost) return;
        _sessionSeed = message.SessionSeed;
        _state = CoopSessionState.InRun;
        RunStartReceived?.Invoke(message);
        Log($"run start received seed={message.SessionSeed} difficulty={message.Difficulty}");
    }

    private void HandleLobbyUpdateOnHost(LobbyUpdateMessage message, int? senderId = null)
    {
        if (!IsHost) return;
        if (senderId.HasValue)
        {
            if (!IsExpectedPeerSender(senderId.Value))
            {
                Log($"ignore lobby update from unexpected sender {senderId.Value}");
                return;
            }
            message = message with { PlayerId = senderId.Value };
        }
        if (_state != CoopSessionState.Lobby)
        {
            Log($"ignore lobby update outside lobby state={_state}");
            return;
        }

        string? normalizedCharacter = null;
        if (message.CharacterName != null)
        {
            if (!TryNormalizeCharacterName(message.CharacterName, out normalizedCharacter))
            {
                _lastError = "invalid_character";
                Log($"reject lobby update invalid character '{message.CharacterName}' player={message.PlayerId}");
                return;
            }
        }

        // 客户端提交的 Difficulty 不生效，仅 Host 本地入口或 Host LobbyUpdate 才能改难度
        ApplyHostLobbyUpdate(message.PlayerId, message.Name, normalizedCharacter, message.Ready, senderId.HasValue ? null : message.Difficulty);
    }

    private void ApplyHostLobbyUpdate(
        int playerId,
        string? name,
        string? normalizedCharacter,
        bool? ready,
        string? difficulty)
    {
        if (_lobbyState == null) return;
        List<LobbyPlayerInfo> players = new(_lobbyState.Players);
        int index = players.FindIndex(p => p.PlayerId == playerId);
        if (index < 0)
        {
            _lastError = "unknown_lobby_player";
            Log($"ignore lobby update for unknown player={playerId}");
            return;
        }

        LobbyPlayerInfo current = players[index];
        string newName = string.IsNullOrWhiteSpace(name) ? current.Name : name!.Trim();
        string newCharacter = normalizedCharacter ?? current.CharacterName;
        bool newReady = ready ?? current.Ready;
        players[index] = new LobbyPlayerInfo(playerId, newName, newCharacter, newReady);
        if (playerId == _localPlayerId.Value)
            _localCharacter = newCharacter;

        string newDifficulty = _lobbyState.Difficulty;
        if (!string.IsNullOrWhiteSpace(difficulty))
            newDifficulty = difficulty!.Trim();

        _lobbyState = new LobbyStateMessage(
            _lobbyState.MaxPlayers,
            newDifficulty,
            players,
            new List<int>(_lobbyState.AttackOrder));
        SendEnvelope(MessageTypes.LobbyState, EnvelopeCodec.EncodePayload(_lobbyState));
        RaiseLobbyUpdated();
        Log($"lobby updated player={playerId} char={newCharacter} ready={newReady} difficulty={newDifficulty}");
    }

    private void HandleMapMoveOnClient(MapMoveMessage message, int? senderId = null)
    {
        if (IsHost) return;
        if (senderId.HasValue && !IsExpectedPeerSender(senderId.Value))
        {
            Log($"ignore map move from unexpected sender {senderId.Value}");
            return;
        }
        if (_state != CoopSessionState.InRun)
        {
            Log($"ignore map move outside InRun state={_state}");
            return;
        }
        if (message.MoveSeq <= _mapMoveSeq) return;
        _mapMoveSeq = message.MoveSeq;
        _latestMapMove = message;
        _currentAreaIndex = message.AreaIndex;
        MapMoveReceived?.Invoke(message);
        Log($"map move received seq={message.MoveSeq} area={message.AreaIndex} coord=({message.TargetX},{message.TargetY}) type={message.TileType}");
    }

    private void HandleNodeBarrierOnHost(NodeBarrierMessage message, int? senderId = null)
    {
        if (!IsHost) return;
        if (senderId.HasValue)
        {
            if (!IsExpectedPeerSender(senderId.Value))
            {
                Log($"ignore node barrier from unexpected sender {senderId.Value}");
                return;
            }
            message = message with { PlayerId = senderId.Value };
        }
        if (_state != CoopSessionState.InRun && _state != CoopSessionState.InBattle)
        {
            Log($"ignore node barrier outside run state={_state}");
            return;
        }
        string nodeType = string.IsNullOrWhiteSpace(message.NodeType) ? "Unknown" : message.NodeType.Trim();
        message = message with { NodeType = nodeType };
        var key = (message.NodeSeq, message.NodeType, message.CoordX, message.CoordY);

        // 已释放节点的重发请求直接幂等补发释放消息，防止丢包导致一端永久等待
        if (_nodeBarrierReleases.TryGetValue(key, out NodeBarrierReleaseMessage? existingRelease)
            && existingRelease != null)
        {
            Log($"re-send node barrier release seq={message.NodeSeq} type={message.NodeType}");
            SendEnvelope(MessageTypes.NodeBarrierRelease, EnvelopeCodec.EncodePayload(existingRelease));
            return;
        }

        if (_nodeBarrier.HasKey && !_nodeBarrier.Matches(key.Item1, key.Item2, key.Item3, key.Item4)
            && key.NodeSeq <= _nodeBarrier.NodeSeq)
        {
            // 同一节点在两端可能因收尾入口不同得到 BattleReward/Loot 别名；以 Host 当前屏障为准归并，
            // 避免同 seq 不同别名被当作 stale 永久丢弃导致双方死锁。
            if (key.NodeSeq == _nodeBarrier.NodeSeq
                && key.CoordX == _nodeBarrier.CoordX
                && key.CoordY == _nodeBarrier.CoordY
                && AreEquivalentNodeTypes(key.NodeType, _nodeBarrier.NodeType))
            {
                message = message with { NodeType = _nodeBarrier.NodeType };
                key = (message.NodeSeq, message.NodeType, message.CoordX, message.CoordY);
            }
            else
            {
                Log($"ignore stale node barrier seq={key.NodeSeq} type={key.NodeType} current={_nodeBarrier.NodeSeq}");
                return;
            }
        }

        List<PlayerId> activePlayers = GetLobbyPlayerIdsRaw().Select(id => new PlayerId(id)).ToList();
        PlayerId player = new(message.PlayerId);
        if (!activePlayers.Contains(player))
        {
            Log($"ignore node barrier from inactive player {message.PlayerId}");
            return;
        }

        bool released = _nodeBarrier.SetPlayerReady(
            message.NodeSeq,
            message.NodeType,
            message.CoordX,
            message.CoordY,
            player,
            message.Ready,
            activePlayers);

        if (message.Ready)
            _nodeBarrierReadyMessages[key] = message;
        else
            _nodeBarrierReadyMessages.Remove(key);

        if (released)
        {
            var release = new NodeBarrierReleaseMessage(
                message.NodeSeq,
                message.NodeType,
                message.CoordX,
                message.CoordY);
            _nodeBarrierReleases[key] = release;
            _releasedNodeKeys.Add(key);
            _latestNodeBarrierRelease = release;
            SendEnvelope(MessageTypes.NodeBarrierRelease, EnvelopeCodec.EncodePayload(release));
            RaiseNodeBarrierUpdated(activePlayers, released: true, release);
            NodeBarrierReleased?.Invoke(release);
            Log($"node barrier released seq={release.NodeSeq} type={release.NodeType} coord=({release.CoordX},{release.CoordY})");
            return;
        }

        RaiseNodeBarrierUpdated(activePlayers, released: false, null);
        Log($"node barrier ready player={message.PlayerId} ready={message.Ready} seq={message.NodeSeq} type={message.NodeType}");
    }

    private void HandleNodeBarrierReleaseOnClient(NodeBarrierReleaseMessage message, int? senderId = null)
    {
        if (IsHost) return;
        if (senderId.HasValue && !IsExpectedPeerSender(senderId.Value))
        {
            Log($"ignore node barrier release from unexpected sender {senderId.Value}");
            return;
        }
        if (message.NodeSeq <= 0) return;
        string nodeType = string.IsNullOrWhiteSpace(message.NodeType) ? "Unknown" : message.NodeType.Trim();
        var key = (message.NodeSeq, nodeType, message.CoordX, message.CoordY);
        if (!_releasedNodeKeys.Add(key))
        {
            Log($"ignore duplicate node barrier release seq={message.NodeSeq} type={nodeType}");
            return;
        }
        var normalized = message with { NodeType = nodeType };
        _nodeBarrierReleases[key] = normalized;
        _latestNodeBarrierRelease = normalized;
        if (_pendingNodeBarrier is NodeBarrierMessage pending
            && pending.NodeSeq == normalized.NodeSeq
            && pending.CoordX == normalized.CoordX
            && pending.CoordY == normalized.CoordY)
        {
            _pendingNodeBarrier = null;
        }
        List<PlayerId> activePlayers = GetLobbyPlayerIdsRaw().Select(id => new PlayerId(id)).ToList();
        RaiseNodeBarrierUpdated(activePlayers, released: true, normalized);
        NodeBarrierReleased?.Invoke(normalized);
        Log($"node barrier release received seq={normalized.NodeSeq} type={normalized.NodeType} coord=({normalized.CoordX},{normalized.CoordY})");
    }

    private void RaiseNodeBarrierUpdated(
        IReadOnlyList<PlayerId> activePlayers,
        bool released,
        NodeBarrierReleaseMessage? release)
    {
        int nodeSeq = release?.NodeSeq ?? _nodeBarrier.NodeSeq;
        string nodeType = release?.NodeType ?? _nodeBarrier.NodeType;
        int coordX = release?.CoordX ?? _nodeBarrier.CoordX;
        int coordY = release?.CoordY ?? _nodeBarrier.CoordY;
        List<int> ready = new();
        if (released)
        {
            foreach (PlayerId p in activePlayers) ready.Add(p.Value);
        }
        else
        {
            foreach (int id in GetLobbyPlayerIdsRaw().OrderBy(id => id))
            {
                if (_nodeBarrier.IsPlayerReady(new PlayerId(id))) ready.Add(id);
            }
        }
        List<int> waiting = new();
        if (!released)
        {
            foreach (PlayerId p in _nodeBarrier.WaitingPlayers(activePlayers))
                waiting.Add(p.Value);
        }
        NodeBarrierUpdated?.Invoke(new NodeBarrierStatus(nodeSeq, nodeType, coordX, coordY, ready, waiting, released));
    }

    private void HandleAreaTransitionOnClient(AreaTransitionMessage message, int? senderId = null)
    {
        if (IsHost) return;
        if (senderId.HasValue && !IsExpectedPeerSender(senderId.Value))
        {
            Log($"ignore area transition from unexpected sender {senderId.Value}");
            return;
        }
        _currentAreaIndex = message.ToAreaIndex;
        _currentAreaTitle = message.AreaTitle ?? string.Empty;
        AreaTransitionReceived?.Invoke(message);
        Log($"area transition received {message.FromAreaIndex}->{message.ToAreaIndex} title={message.AreaTitle}");
    }

    private void HandleRunFinishedOnClient(RunFinishedMessage message, int? senderId = null)
    {
        if (IsHost) return;
        if (senderId.HasValue && !IsExpectedPeerSender(senderId.Value))
        {
            Log($"ignore run finished from unexpected sender {senderId.Value}");
            return;
        }
        _lastRunSummary = message;
        _currentAreaIndex = message.AreaIndex;
        ResetRunTransientState();
        _state = CoopSessionState.Lobby;
        RunFinishedReceived?.Invoke(message);
        Log($"run finished received victory={message.Victory} reason={message.Reason} area={message.AreaIndex} battles={message.BattlesWon}");
    }

    private void ResetRunTransientState()
    {
        _nodeBarrier.Reset();
        _nodeBarrierReleases.Clear();
        _releasedNodeKeys.Clear();
        _nodeBarrierReadyMessages.Clear();
        _pendingNodeBarrier = null;
        _latestNodeBarrierRelease = null;
        _latestMapMove = null;
        _ledger.Reset();
        _latestEnemySnapshot = null;
        _latestBarrierRelease = null;
        _pendingBarrier = null;
        _releasedKeys.Clear();
        _releasedMessages.Clear();
        _downedPlayers.Clear();
        _support.ClearBattleState();
        _processedGiftPlaceIds.Clear();
        _processedGiftRejectIds.Clear();
        _processedSupportRejectIds.Clear();
        _processedDonationIds.Clear();
        _seenEnemyPhaseGrants.Clear();
        _enemyPhase.Reset();
        _activeEnemyPhaseDefenderId = 0;
        _activeEnemyPhaseName = null;
        _latestEnemyPhaseGrant = null;
        _teamDefeated = false;
        _battleVictoryNotifiedId = 0;
        _barrier.Reset(0, 0, TurnBarrierPhase.SelectReady);
        _currentBattleId = 0;
        _currentTurnNumber = 0;
    }

    private static bool AreEquivalentNodeTypes(string left, string right)
    {
        if (string.Equals(left, right, StringComparison.Ordinal)) return true;
        static bool IsBattlePair(string a, string b) =>
            (a == "BattleReward" && b == "Loot") || (a == "Loot" && b == "BattleReward");
        return IsBattlePair(left, right);
    }

    private static bool TryNormalizeCharacterName(string? raw, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string trimmed = raw.Trim();
        foreach (string candidate in new[] { "Cinder", "Lisver", "Nera", "Mango" })
        {
            if (string.Equals(trimmed, candidate, StringComparison.OrdinalIgnoreCase))
            {
                normalized = candidate;
                return true;
            }
        }
        return false;
    }

    private void HandleBattleInit(BattleInitMessage message)
    {
        if (IsHost) return;
        _currentBattleId = message.BattleId;
        _currentTurnNumber = message.TurnNumber;
        _state = CoopSessionState.InBattle;
        _releasedKeys.Clear();
        _releasedMessages.Clear();
        _latestBarrierRelease = null;
        _pendingBarrier = null;
        _downedPlayers.Clear();
        _support.ClearBattleState();
        _processedGiftPlaceIds.Clear();
        _processedGiftRejectIds.Clear();
        _processedSupportRejectIds.Clear();
        _processedDonationIds.Clear();
        _seenEnemyPhaseGrants.Clear();
        _enemyPhase.Reset();
        _activeEnemyPhaseDefenderId = 0;
        _activeEnemyPhaseName = null;
        _latestEnemyPhaseGrant = null;
        _teamDefeated = false;
        _battleVictoryNotifiedId = 0;
        _barrier.Reset(message.BattleId, message.TurnNumber, TurnBarrierPhase.SelectReady);
        BattleInitialized?.Invoke(message);
        Log($"battle init received id={message.BattleId} turn={message.TurnNumber}");
    }

    private void HandleCombatIntentOnHost(CombatEffectIntentMessage intent, int? senderId = null)
    {
        // 只有 Host 有裁决权；Client 收到该消息类型时直接忽略
        if (!IsHost) return;

        if (senderId.HasValue)
        {
            if (!IsExpectedPeerSender(senderId.Value))
            {
                Log($"ignore combat intent from unexpected sender {senderId.Value}");
                return;
            }
            // 以信封发送者作为意图来源，防止载荷伪造他人编号
            intent = intent with { SourcePlayerId = senderId.Value };
        }

        if (_state != CoopSessionState.InBattle
            || intent.BattleId != _currentBattleId
            || intent.TurnNumber != _currentTurnNumber)
        {
            Log($"ignore stale combat intent battle={intent.BattleId} turn={intent.TurnNumber}");
            return;
        }

        EnemyStateDeltaMessage delta = _ledger.ApplyIntent(intent);
        _latestEnemySnapshot = delta;
        SendEnvelope(MessageTypes.EnemyStateDelta, EnvelopeCodec.EncodePayload(delta));
        EnemyStateUpdated?.Invoke(delta);

        // 前排反伤等效果可能在敌方阶段中途击杀全部敌人，立即结束阶段并跳过后继防御者
        if (delta.AllEnemiesDefeated
            && _enemyPhase.HasContext
            && !_enemyPhase.Completed
            && _enemyPhase.BattleId == _currentBattleId
            && _enemyPhase.TurnNumber == _currentTurnNumber)
        {
            EnemyPhaseStep step = _enemyPhase.CompleteByAllEnemiesDefeated();
            HandleEnemyPhaseStep(step, _enemyPhase.BattleId, _enemyPhase.TurnNumber, _enemyPhase.PhaseName);
        }
    }

    private void HandleEnemyStateDelta(EnemyStateDeltaMessage delta)
    {
        if (IsHost) return;
        _latestEnemySnapshot = delta;
        EnemyStateUpdated?.Invoke(delta);
    }

    private void HandleTurnBarrierOnHost(TurnBarrierMessage message, int? senderId = null)
    {
        if (!IsHost) return;
        if (senderId.HasValue)
        {
            if (!IsExpectedPeerSender(senderId.Value))
            {
                Log($"ignore barrier from unexpected sender {senderId.Value}");
                return;
            }
            message = message with { PlayerId = senderId.Value };
        }

        // 先确认发送者仍是活跃玩家，再判定是否允许将 SelectReady 前移为 EndTurn，
        // 防止非活跃/倒地玩家消息提前改写屏障阶段导致真正 Ready 被忽略。
        List<PlayerId> activePlayers = GetActivePlayerIds();
        PlayerId barrierPlayer = new(message.PlayerId);
        if (!activePlayers.Contains(barrierPlayer))
        {
            Log($"ignore barrier from inactive player {message.PlayerId}");
            return;
        }

        if (message.BattleId == _currentBattleId
            && message.TurnNumber == _currentTurnNumber
            && message.Phase == TurnBarrierPhase.EndTurn
            && _barrier.CurrentPhase == TurnBarrierPhase.SelectReady)
        {
            // 若本回合因自动推进/单人存活/技能切态跳过 SelectReady 直接进入 EndTurn，
            // 自动将屏障阶段前移到 EndTurn，避免把合法的回合结束请求误判为过期消息而永久卡死。
            Log($"advancing skipped SelectReady barrier to EndTurn battle={message.BattleId} turn={message.TurnNumber}");
            _barrier.Reset(message.BattleId, message.TurnNumber, TurnBarrierPhase.EndTurn);
        }

        if (message.BattleId != _currentBattleId
            || message.TurnNumber != _currentTurnNumber
            || message.Phase != _barrier.CurrentPhase)
        {
            // 对端可能丢包或尚未收到释放消息，重发旧屏障时幂等补发对应释放结果
            if (_releasedMessages.TryGetValue(
                    (message.BattleId, message.TurnNumber, message.Phase),
                    out TurnBarrierReleaseMessage? existingRelease)
                && existingRelease != null)
            {
                Log($"re-send released barrier battle={message.BattleId} turn={message.TurnNumber} phase={message.Phase}");
                SendEnvelope(MessageTypes.TurnBarrierRelease, EnvelopeCodec.EncodePayload(existingRelease));
                return;
            }
            Log($"ignore stale barrier battle={message.BattleId} turn={message.TurnNumber} phase={message.Phase}");
            return;
        }

        bool released = _barrier.SetPlayerReady(
            message.BattleId,
            message.TurnNumber,
            message.Phase,
            barrierPlayer,
            message.Ready,
            activePlayers);

        if (!released) return;

        ReleaseCurrentBarrierOnHost();
    }

    /// <summary>当前屏障已满足放行条件时生成权威快照并广播释放消息。</summary>
    private void ReleaseCurrentBarrierOnHost()
    {
        int battleId = _barrier.BattleId;
        int turnNumber = _barrier.TurnNumber;
        TurnBarrierPhase phase = _barrier.CurrentPhase;
        int nextTurnNumber = phase == TurnBarrierPhase.EndTurn ? turnNumber + 1 : turnNumber;

        // 退回消息必须先于释放消息发出：TCP 有序保证接收方先移除未确认赠骰，再进入结算
        if (phase == TurnBarrierPhase.SelectReady)
            RejectUnconfirmedGiftsBeforeResolution(battleId, turnNumber);

        EnemyStateDeltaMessage snapshot = _ledger.CreateSnapshot();
        _latestEnemySnapshot = snapshot;
        if (phase == TurnBarrierPhase.EndTurn)
        {
            _currentTurnNumber = nextTurnNumber;
            _support.ClearTurnGifts(battleId, turnNumber);
        }

        var release = new TurnBarrierReleaseMessage(
            battleId,
            turnNumber,
            phase,
            nextTurnNumber,
            new List<EnemyStateDto>(snapshot.Enemies),
            snapshot.StateHash,
            snapshot.Revision);

        _releasedKeys.Add((release.BattleId, release.TurnNumber, release.Phase));
        _releasedMessages[(release.BattleId, release.TurnNumber, release.Phase)] = release;
        _latestBarrierRelease = release;
        // 先切到下一屏障阶段，防止事件回调里立刻发起下一阶段时撞上已释放标记
        ResetBarrierForNextPhase(battleId, nextTurnNumber, phase);
        SendEnvelope(MessageTypes.TurnBarrierRelease, EnvelopeCodec.EncodePayload(release));
        RaiseTurnBarrierRelease(release);
        Log($"barrier released battle={battleId} turn={turnNumber} phase={phase} next={nextTurnNumber}");
    }

    /// <summary>
    /// SelectReady 放行前，把接收方仍未 Ack 的赠骰统一退回发送方并通知接收方移除，
    /// 避免回合结束时静默清理 Pending 记录导致发送方手牌与能量悬空。
    /// </summary>
    private void RejectUnconfirmedGiftsBeforeResolution(int battleId, int turnNumber)
    {
        foreach (GiftDiceRecord record in _support.GetActiveGifts(battleId, turnNumber))
        {
            if (record.Status != GiftDiceStatus.Pending) continue;
            var reject = new GiftDiceRejectMessage(
                record.GiftId,
                record.BattleId,
                record.TurnNumber,
                record.FromPlayerId,
                record.ToPlayerId,
                GiftRejectReasons.UnconfirmedAtResolution);
            if (!_support.TryRejectGift(reject, out _)) continue;

            DispatchGiftRejectFromHost(reject);
            if (record.ToPlayerId == _localPlayerId.Value)
                GiftDiceRejectReceived?.Invoke(reject);
            else if (record.ToPlayerId != record.FromPlayerId)
                SendEnvelope(MessageTypes.GiftDiceReject, EnvelopeCodec.EncodePayload(reject));
            Log($"gift dice rejected before resolution id={record.GiftId} from={record.FromPlayerId} to={record.ToPlayerId}");
        }
    }

    private void HandleTurnBarrierRelease(TurnBarrierReleaseMessage release)
    {
        if (IsHost) return;

        // 过期战斗或旧回合的释放消息直接丢弃，防止污染当前回合的屏障与快照
        if (release.BattleId != _currentBattleId || release.TurnNumber < _currentTurnNumber)
        {
            Log($"ignore stale barrier release battle={release.BattleId} turn={release.TurnNumber} currentBattle={_currentBattleId} currentTurn={_currentTurnNumber}");
            return;
        }

        // 客户端按 (BattleId, TurnNumber, Phase) 对释放消息去重，忽略重复广播
        var key = (release.BattleId, release.TurnNumber, release.Phase);
        if (!_releasedKeys.Add(key))
        {
            Log($"ignore duplicate barrier release battle={release.BattleId} turn={release.TurnNumber} phase={release.Phase}");
            return;
        }

        _releasedMessages[key] = release;
        _latestBarrierRelease = release;
        if (_pendingBarrier is TurnBarrierMessage pending
            && pending.BattleId == release.BattleId
            && pending.TurnNumber == release.TurnNumber
            && pending.Phase == release.Phase)
        {
            _pendingBarrier = null;
        }

        UpdateClientSnapshot(release);
        if (release.Phase == TurnBarrierPhase.EndTurn)
        {
            _currentTurnNumber = release.NextTurnNumber;
            _support.ClearTurnGifts(release.BattleId, release.TurnNumber);
        }
        ResetBarrierForNextPhase(release.BattleId, release.NextTurnNumber, release.Phase);
        RaiseTurnBarrierRelease(release);
        Log($"barrier release received battle={release.BattleId} turn={release.TurnNumber} phase={release.Phase} next={release.NextTurnNumber}");
    }

    private void UpdateClientSnapshot(TurnBarrierReleaseMessage release)
    {
        EnemyStateDto[] enemies = release.Enemies.ToArray();
        // 新版本释放消息携带账本 Revision，优先采用以保持与 Host 账本版本号一致
        long revision = release.Revision > 0
            ? release.Revision
            : (_latestEnemySnapshot?.Revision ?? 0);
        bool allDefeated = enemies.Length > 0 && enemies.All(e => e.IsDead);
        _latestEnemySnapshot = new EnemyStateDeltaMessage(
            release.BattleId,
            revision,
            new List<EnemyStateDto>(enemies),
            allDefeated,
            release.StateHash);
    }

    private void ResetBarrierForNextPhase(int battleId, int nextTurnNumber, TurnBarrierPhase completedPhase)
    {
        if (completedPhase == TurnBarrierPhase.SelectReady)
            _barrier.Reset(battleId, nextTurnNumber, TurnBarrierPhase.EndTurn);
        else
            _barrier.Reset(battleId, nextTurnNumber, TurnBarrierPhase.SelectReady);
    }

    private void RaiseTurnBarrierRelease(TurnBarrierReleaseMessage release)
    {
        if (release.Phase == TurnBarrierPhase.SelectReady)
            TurnResolutionReleased?.Invoke(release);
        else
            NextTurnReleased?.Invoke(release);
    }

    private void HandleTeammateStatus(TeammateStatusMessage status, int? senderId = null)
    {
        if (senderId.HasValue)
        {
            if (!IsExpectedPeerSender(senderId.Value))
            {
                Log($"ignore teammate status from unexpected sender {senderId.Value}");
                return;
            }
            status = status with { PlayerId = senderId.Value };
        }
        status = PreserveBoardSnapshots(status);
        _teammates[status.PlayerId] = status;
        TeammateStatusReceived?.Invoke(status);
    }

    private void HandleAttackOrderSwapRequestOnHost(AttackOrderSwapRequestMessage message, int? senderId = null)
    {
        if (!IsHost) return;
        if (senderId.HasValue && !IsExpectedPeerSender(senderId.Value))
        {
            Log($"ignore attack order swap request from unexpected sender {senderId.Value}");
            return;
        }
        IReadOnlyList<int> current = AttackOrder;
        if (current.Count < 2) return;
        SetAttackOrder(current.Skip(1).Concat(current.Take(1)).ToList());
    }

    private void HandleRejoinRequestOnHost(RejoinRequestMessage message, int? senderId = null)
    {
        if (!IsHost) return;
        if (senderId.HasValue && !IsExpectedPeerSender(senderId.Value))
        {
            Log($"ignore rejoin request from unexpected sender {senderId.Value}");
            return;
        }
        if (_state != CoopSessionState.InRun && _state != CoopSessionState.InBattle) return;
        if (string.IsNullOrEmpty(_sessionToken)
            || !string.Equals(message.SessionToken, _sessionToken, StringComparison.Ordinal))
        {
            Log("ignore rejoin request with invalid session token");
            return;
        }
        int playerId = message.PlayerId;
        if (playerId <= 0 || playerId == LocalPlayerId.Value
            || !_disconnectedPlayers.Contains(playerId)
            || _lobbyState?.Players == null
            || !_lobbyState.Players.Any(p => p.PlayerId == playerId))
        {
            Log($"ignore rejoin request for non-disconnected player={playerId}");
            return;
        }
        if (_rejoinSnapshotSentForPlayerId == playerId)
        {
            Log($"rejoin request duplicate ignored player={playerId}");
            return;
        }
        SendRunRejoinSnapshot(playerId);
    }

    private void HandleRunRejoinSnapshotOnClient(RunRejoinSnapshotMessage message, int? senderId = null)
    {
        if (IsHost) return;
        if (senderId.HasValue && !IsExpectedPeerSender(senderId.Value))
        {
            Log($"ignore rejoin snapshot from unexpected sender {senderId.Value}");
            return;
        }
        if (message == null) return;

        _sessionToken = message.SessionToken ?? string.Empty;
        _sessionSeed = message.SessionSeed;
        _currentAreaIndex = message.AreaIndex;
        _currentAreaTitle = message.AreaTitle ?? string.Empty;
        _mapMoveSeq = message.MapMoveSeq;
        _latestMapMove = new MapMoveMessage(message.MapMoveSeq, message.AreaIndex, message.CurrentCoordX, message.CurrentCoordY, "Rejoin");
        _runCoordX = message.CurrentCoordX;
        _runCoordY = message.CurrentCoordY;
        _battlesWon = message.BattlesWon;
        _lastRejoinLocalHp = message.ActiveBattle?.RejoiningPlayerLastHp ?? 0;
        _lastRejoinLocalMaxHp = message.ActiveBattle?.RejoiningPlayerLastMaxHp ?? 0;
        _lastRejoinLocalBlock = message.ActiveBattle?.RejoiningPlayerLastBlock ?? 0;

        List<LobbyPlayerInfo> players = message.Players != null
            ? new List<LobbyPlayerInfo>(message.Players)
            : new List<LobbyPlayerInfo>();
        List<int> order = message.AttackOrder != null && message.AttackOrder.Count > 0
            ? new List<int>(message.AttackOrder)
            : players.Select(p => p.PlayerId).ToList();
        string difficulty = string.IsNullOrWhiteSpace(message.Difficulty) ? DefaultDifficulty : message.Difficulty;
        _lobbyState = new LobbyStateMessage(_maxPlayers, difficulty, players, order);
        foreach (LobbyPlayerInfo player in players)
        {
            if (player.PlayerId == _localPlayerId.Value && TryNormalizeCharacterName(player.CharacterName, out string normalized))
            {
                _localCharacter = normalized;
                break;
            }
        }

        _disconnectedPlayers.Clear();
        _releasedKeys.Clear();
        _releasedMessages.Clear();
        _latestBarrierRelease = null;
        _pendingBarrier = null;
        _downedPlayers.Clear();
        _support.ClearBattleState();
        _processedGiftPlaceIds.Clear();
        _processedGiftRejectIds.Clear();
        _processedSupportRejectIds.Clear();
        _processedDonationIds.Clear();
        _seenEnemyPhaseGrants.Clear();
        _enemyPhase.Reset();
        _activeEnemyPhaseDefenderId = 0;
        _activeEnemyPhaseName = null;
        _latestEnemyPhaseGrant = null;
        _teamDefeated = false;
        _battleVictoryNotifiedId = 0;
        _pendingNodeBarrier = null;
        _latestNodeBarrierRelease = null;
        if (!IsHost) _teammates.Clear();

        if (message.PendingNodeBarrier != null)
        {
            NodeBarrierSnapshotDto pending = message.PendingNodeBarrier;
            bool localReadyInBarrier = pending.ReadyPlayers != null
                && pending.ReadyPlayers.Contains(_localPlayerId.Value);
            _pendingNodeBarrier = new NodeBarrierMessage(
                pending.NodeSeq,
                pending.NodeType ?? "Unknown",
                pending.CoordX,
                pending.CoordY,
                _localPlayerId.Value,
                localReadyInBarrier);
        }

        if (message.ActiveBattle != null)
        {
            BattleRejoinSnapshot battle = message.ActiveBattle;
            _state = CoopSessionState.InBattle;
            _currentBattleId = battle.BattleId;
            _currentTurnNumber = battle.TurnNumber;
            _lastAppliedRevision = battle.EnemyRevision;
            _lastAppliedStateHash = battle.StateHash ?? string.Empty;

            List<EnemyStateDto> enemies = (battle.Enemies ?? new List<EnemySnapshotDto>())
                .Select(ConvertEnemySnapshot)
                .ToList();
            bool allDead = enemies.Count > 0 && enemies.All(e => e.IsDead);
            _latestEnemySnapshot = new EnemyStateDeltaMessage(
                battle.BattleId,
                battle.EnemyRevision,
                enemies,
                allDead,
                battle.StateHash ?? string.Empty);

            foreach (int id in battle.DownedPlayerIds ?? new List<int>()) _downedPlayers.Add(id);
            TurnBarrierPhase phase = string.Equals(battle.TurnPhase, "SelectDice", StringComparison.OrdinalIgnoreCase)
                ? TurnBarrierPhase.SelectReady
                : TurnBarrierPhase.EndTurn;
            _barrier.Reset(battle.BattleId, battle.TurnNumber, phase);
            HashSet<int> readySet = new(battle.ReadyPlayerIds ?? new List<int>());
            List<PlayerId> activePlayers = GetActivePlayerIds();
            foreach (int id in readySet)
                _barrier.SetPlayerReady(battle.BattleId, battle.TurnNumber, phase, new PlayerId(id), true, activePlayers);

            foreach (GiftDiceSnapshotDto gift in battle.ActiveGifts ?? new List<GiftDiceSnapshotDto>())
            {
                var place = new GiftDicePlaceMessage(
                    gift.GiftId,
                    gift.BattleId,
                    gift.TurnNumber,
                    gift.FromPlayerId,
                    gift.ToPlayerId,
                    "snapshot",
                    0,
                    gift.DiceType ?? string.Empty,
                    gift.FaceValue,
                    gift.EnergyCost,
                    gift.SlotX,
                    gift.SlotY,
                    gift.Properties);
                if (_support.TryRegisterGiftPlace(place, out _) && gift.Status == (int)GiftDiceStatus.Placed)
                {
                    _support.TryMarkGiftPlaced(
                        new GiftDiceAckMessage(gift.GiftId, gift.BattleId, gift.TurnNumber, gift.FromPlayerId, gift.ToPlayerId, gift.SlotX, gift.SlotY),
                        out _);
                }
            }
        }
        else
        {
            _state = CoopSessionState.InRun;
            _currentBattleId = 0;
            _currentTurnNumber = 0;
            _latestEnemySnapshot = null;
            _barrier.Reset(0, 0, TurnBarrierPhase.SelectReady);
        }

        _lastRejoinSnapshot = message;
        _lastJoinWasRejoin = true;
        _isRejoining = true;
        RaiseLobbyUpdated();
        RunRejoinSnapshotReceived?.Invoke(message);
        Log($"rejoin snapshot applied state={_state} seed={_sessionSeed} area={_currentAreaIndex} coord=({_runCoordX},{_runCoordY}) battle={(message.ActiveBattle?.BattleId ?? 0)}");
    }

    private void HandleRejoinCompleteOnHost(RejoinCompleteMessage message, int? senderId = null)
    {
        if (!IsHost) return;
        if (senderId.HasValue && !IsExpectedPeerSender(senderId.Value))
        {
            Log($"ignore rejoin complete from unexpected sender {senderId.Value}");
            return;
        }
        int playerId = message.PlayerId > 0 ? message.PlayerId : _remotePlayerId;
        if (playerId <= 0 || playerId == LocalPlayerId.Value || !_disconnectedPlayers.Contains(playerId))
        {
            Log($"ignore rejoin complete for non-disconnected player={playerId}");
            return;
        }
        if (_state == CoopSessionState.InBattle && message.BattleId != _currentBattleId)
        {
            _lastError = "rejoin_battle_mismatch";
            Log($"reject rejoin complete battle={message.BattleId} expected={_currentBattleId} player={playerId}");
            SendRunRejoinSnapshot(playerId);
            return;
        }
        string expectedHash = _state == CoopSessionState.InBattle
            ? (_latestEnemySnapshot?.StateHash ?? string.Empty)
            : string.Empty;
        if (!string.IsNullOrEmpty(expectedHash)
            && !string.Equals(message.StateHash, expectedHash, StringComparison.OrdinalIgnoreCase))
        {
            _lastError = "rejoin_hash_mismatch";
            _rejoinHashMismatchCounts.TryGetValue(playerId, out int mismatchCount);
            mismatchCount++;
            _rejoinHashMismatchCounts[playerId] = mismatchCount;
            if (mismatchCount <= 3)
            {
                Log($"reject rejoin complete hash={message.StateHash} expected={expectedHash} player={playerId} attempt={mismatchCount}, resending snapshot");
                SendRunRejoinSnapshot(playerId);
            }
            else
            {
                Log($"reject rejoin complete hash={message.StateHash} expected={expectedHash} player={playerId}; max resend attempts reached");
            }
            return;
        }
        _rejoinHashMismatchCounts.Remove(playerId);
        _disconnectedPlayers.Remove(playerId);
        _peerDisconnectNotified = false;
        _peerDisconnectedReason = null;
        _lastAppliedRevision = message.AppliedRevision;
        _lastAppliedStateHash = message.StateHash ?? string.Empty;
        Log($"rejoin complete from player={playerId} battle={message.BattleId} revision={message.AppliedRevision} usedLocalSave={message.UsedLocalSave}");

        try { PeerRejoined?.Invoke(playerId.ToString()); } catch (Exception ex) { Log($"PeerRejoined handler failed: {ex.Message}"); }
        try { RejoinCompleted?.Invoke(message); } catch (Exception ex) { Log($"RejoinCompleted handler failed: {ex.Message}"); }

        // 重连完成后统一补发运行态/战斗态权威帧（含节点释放、回合释放与敌方阶段授权），
        // 避免只下发 EnemyStateDelta 导致客户端卡在屏障。
        if (_state == CoopSessionState.InRun || _state == CoopSessionState.InBattle)
        {
            ResendRunState("rejoin_complete");
            if (_state == CoopSessionState.InBattle)
                ResendAuthoritativeState("rejoin_complete");
        }
    }

    private sealed class PendingRejoinDispatch
    {
        public RunRejoinSnapshotMessage Snapshot = null!;
    }

    private void SendRunRejoinSnapshot(int playerId)
    {
        if (!IsHost) return;
        RunRejoinSnapshotMessage snapshot = BuildRunRejoinSnapshot(playerId);
        _lastRejoinSnapshot = snapshot;
        _rejoinSnapshotSentForPlayerId = playerId;
        SendEnvelope(MessageTypes.RunRejoinSnapshot, EnvelopeCodec.EncodePayload(snapshot));
        Log($"rejoin snapshot sent player={playerId} state={_state} battle={(snapshot.ActiveBattle?.BattleId ?? 0)} enemies={snapshot.ActiveBattle?.Enemies.Count ?? 0} disconnected={string.Join(',', _disconnectedPlayers)}");
    }

    private RunRejoinSnapshotMessage BuildRunRejoinSnapshot(int rejoiningPlayerId)
    {
        List<LobbyPlayerInfo> players = _lobbyState?.Players != null
            ? new List<LobbyPlayerInfo>(_lobbyState.Players)
            : new List<LobbyPlayerInfo> { new(_localPlayerId.Value, _localPlayerName, _localCharacter, false) };
        List<int> order = AttackOrder.ToList();
        string difficulty = _lobbyState?.Difficulty ?? DefaultDifficulty;

        NodeBarrierSnapshotDto? pendingNode = null;
        if (_nodeBarrier.HasKey && !_nodeBarrier.IsReleased)
        {
            List<int> ready = new();
            List<int> waiting = new();
            List<int> lobbyIds = GetLobbyPlayerIdsRaw();
            foreach (int id in lobbyIds)
            {
                if (_nodeBarrier.IsPlayerReady(new PlayerId(id))) ready.Add(id);
                else waiting.Add(id);
            }
            pendingNode = new NodeBarrierSnapshotDto(
                _nodeBarrier.NodeSeq,
                _nodeBarrier.NodeType,
                _nodeBarrier.CoordX,
                _nodeBarrier.CoordY,
                ready,
                waiting,
                false);
        }

        BattleRejoinSnapshot? activeBattle = null;
        if (_state == CoopSessionState.InBattle)
        {
            EnemyStateDeltaMessage ledgerSnapshot = _ledger.CreateSnapshot();
            List<EnemySnapshotDto> enemies = ledgerSnapshot.Enemies.Select(ConvertEnemyDto).ToList();
            List<int> readyPlayers = new();
            foreach (int id in GetLobbyPlayerIdsRaw())
            {
                if (_barrier.IsPlayerReady(new PlayerId(id))) readyPlayers.Add(id);
            }
            List<GiftDiceSnapshotDto> gifts = _support
                .GetActiveGifts(_currentBattleId, _currentTurnNumber)
                .Select(g => new GiftDiceSnapshotDto(
                    g.GiftId, g.BattleId, g.TurnNumber, g.FromPlayerId, g.ToPlayerId,
                    g.DiceType, g.FaceValue, g.EnergyCost, g.SlotX, g.SlotY, (int)g.Status,
                    g.Properties == null ? null : new List<string>(g.Properties)))
                .ToList();

            string turnPhase = ledgerSnapshot.AllEnemiesDefeated
                ? "PostBattle"
                : (_barrier.CurrentPhase == TurnBarrierPhase.SelectReady && !_barrier.IsReleased ? "SelectDice" : "Resolving");
            int lastHp = 0, lastMax = 0, lastBlock = 0;
            if (_teammates.TryGetValue(rejoiningPlayerId, out TeammateStatusMessage? status))
            {
                lastHp = status.Hp;
                lastMax = status.MaxHp;
                lastBlock = status.Block;
            }
            activeBattle = new BattleRejoinSnapshot(
                _currentBattleId,
                _currentTurnNumber,
                turnPhase,
                (int)Math.Min(int.MaxValue, ledgerSnapshot.Revision),
                ledgerSnapshot.StateHash,
                enemies,
                _downedPlayers.OrderBy(id => id).ToList(),
                readyPlayers,
                new List<int>(order),
                gifts,
                lastHp,
                lastMax,
                lastBlock);
        }

        _sessionToken = string.IsNullOrEmpty(_sessionToken)
            ? Guid.NewGuid().ToString("N").Substring(0, 8)
            : _sessionToken;
        return new RunRejoinSnapshotMessage(
            _sessionToken,
            _sessionSeed,
            difficulty,
            _currentAreaIndex,
            _currentAreaTitle,
            _runCoordX,
            _runCoordY,
            _mapMoveSeq,
            _battlesWon,
            players,
            order,
            pendingNode,
            activeBattle);
    }

    private static EnemyStateDto ConvertEnemySnapshot(EnemySnapshotDto snapshot)
    {
        List<ModifierStateDto>? mods = snapshot.Modifiers == null
            ? null
            : snapshot.Modifiers.Select(m => new ModifierStateDto(m.ModifierType, m.Value, m.TurnsLeft)).ToList();
        return new EnemyStateDto(
            snapshot.Index,
            snapshot.Name,
            snapshot.BaseMaxHp,
            snapshot.ScaledMaxHp,
            snapshot.CurrentHp,
            snapshot.CurrentBlock,
            snapshot.IsDead,
            mods,
            snapshot.IsSummon);
    }

    private static EnemySnapshotDto ConvertEnemyDto(EnemyStateDto dto)
    {
        List<ModifierStateDto>? mods = dto.Modifiers == null
            ? null
            : dto.Modifiers.Select(m => new ModifierStateDto(m.ModifierType, m.Value, m.TurnsLeft)).ToList();
        return new EnemySnapshotDto(
            dto.Index,
            dto.Name,
            dto.BaseMaxHp,
            dto.ScaledMaxHp,
            dto.CurrentHp,
            dto.CurrentBlock,
            dto.IsDead,
            mods,
            dto.IsSummon);
    }

    private void HandlePing(PingMessage ping)
    {
        var pong = new PongMessage { Nonce = ping.Nonce };
        SendEnvelope(MessageTypes.Pong, EnvelopeCodec.EncodePayload(pong));
    }

    private void HandleResyncRequestOnHost(ResyncRequestMessage request, int? senderId = null)
    {
        if (!IsHost) return;
        if (senderId.HasValue && !IsExpectedPeerSender(senderId.Value))
        {
            Log($"ignore resync request from unexpected sender {senderId.Value}");
            return;
        }
        _lastResyncRequestUtcMs = NowMs();
        string reason = string.IsNullOrWhiteSpace(request.Reason) ? "resync_request" : request.Reason;
        bool hasBattleState = _latestEnemySnapshot != null || _latestBarrierRelease != null || _latestEnemyPhaseGrant != null;
        if (_state == CoopSessionState.InRun || _state == CoopSessionState.Lobby)
        {
            ResendRunState(reason);
            if (!hasBattleState)
            {
                Log($"resync run state sent reason={reason}");
                return;
            }
        }
        if (!hasBattleState)
        {
            Log($"ignore resync request before battle reason={request.Reason}");
            return;
        }
        ResendAuthoritativeState(reason);
    }

    private void ResendRunState(string reason)
    {
        bool sentLobby = false;
        if (_lobbyState != null)
        {
            SendEnvelope(MessageTypes.LobbyState, EnvelopeCodec.EncodePayload(_lobbyState));
            sentLobby = true;
        }
        bool sentMap = false;
        if (_latestMapMove != null)
        {
            SendEnvelope(MessageTypes.MapMove, EnvelopeCodec.EncodePayload(_latestMapMove));
            sentMap = true;
        }
        bool sentNode = false;
        if (_latestNodeBarrierRelease != null)
        {
            SendEnvelope(MessageTypes.NodeBarrierRelease, EnvelopeCodec.EncodePayload(_latestNodeBarrierRelease));
            sentNode = true;
        }
        bool sentArea = false;
        if (_state == CoopSessionState.InRun && _currentAreaIndex > 0)
        {
            var areaMessage = new AreaTransitionMessage(Math.Max(0, _currentAreaIndex - 1), _currentAreaIndex, _currentAreaTitle);
            SendEnvelope(MessageTypes.AreaTransition, EnvelopeCodec.EncodePayload(areaMessage));
            sentArea = true;
        }
        bool sentFinish = false;
        if (_state == CoopSessionState.Lobby && _lastRunSummary != null)
        {
            SendEnvelope(MessageTypes.RunFinished, EnvelopeCodec.EncodePayload(_lastRunSummary));
            sentFinish = true;
        }
        Log($"resync run state sent reason={reason} lobby={sentLobby} map={sentMap} nodeRelease={sentNode} area={sentArea} finished={sentFinish}");
    }

    private void ResendAuthoritativeState(string reason)
    {
        bool sentDelta = false;
        if (_latestEnemySnapshot != null)
        {
            EnemyStateDeltaMessage snapshot = _ledger.CreateSnapshot();
            if (snapshot.Enemies.Count > 0)
            {
                _latestEnemySnapshot = snapshot;
                SendEnvelope(MessageTypes.EnemyStateDelta, EnvelopeCodec.EncodePayload(snapshot));
                sentDelta = true;
            }
        }

        bool sentRelease = false;
        if (_latestBarrierRelease != null)
        {
            SendEnvelope(MessageTypes.TurnBarrierRelease, EnvelopeCodec.EncodePayload(_latestBarrierRelease));
            sentRelease = true;
        }

        // 敌方阶段授权帧丢失会让防御者永久等待，resync 时一并补发当前 Grant
        bool sentPhaseGrant = false;
        if (_latestEnemyPhaseGrant != null
            && _latestEnemyPhaseGrant.BattleId == _currentBattleId
            && _latestEnemyPhaseGrant.TurnNumber == _currentTurnNumber)
        {
            SendEnvelope(MessageTypes.EnemyPhaseTurnGrant, EnvelopeCodec.EncodePayload(_latestEnemyPhaseGrant));
            sentPhaseGrant = true;
        }

        Log($"resync state sent reason={reason} delta={sentDelta} release={sentRelease} phaseGrant={sentPhaseGrant}");
    }

    private void ProcessHeartbeat(long now)
    {
        if (!_remoteConnected || !_transport.IsConnected) return;

        if (now - _lastPeerActivityUtcMs > HeartbeatTimeoutMs)
        {
            bool preserveHostRun = IsHost && (_state == CoopSessionState.InRun || _state == CoopSessionState.InBattle);
            HandleDisconnectTransition("heartbeat_timeout");
            // Host 局内保留 Lobby/P2P 能力等待重连，不能关闭底层传输；
            // 其余状态才顺手停止底层传输避免假活连接滞留。
            if (!preserveHostRun)
                CloseTransportInBackground("heartbeat_timeout");
            return;
        }

        if (now - _lastHeartbeatSentUtcMs >= HeartbeatIntervalMs)
        {
            _lastHeartbeatSentUtcMs = now;
            var ping = new PingMessage { Nonce = now };
            SendEnvelope(MessageTypes.Ping, EnvelopeCodec.EncodePayload(ping));
        }
    }

    private void ProcessHandshakeTimeout(long now)
    {
        if (IsHost || _state != CoopSessionState.Connecting || !_helloSent) return;
        if (_connectingStartedUtcMs <= 0 || now - _connectingStartedUtcMs <= HandshakeTimeoutMs) return;

        const string reason = "handshake timeout";
        _lastError = reason;
        _remoteConnected = false;
        _state = CoopSessionState.Disconnected;
        _connectingStartedUtcMs = 0;
        CloseTransportInBackground("handshake_timeout");
        HandshakeRejected?.Invoke(reason);
        Log($"handshake timeout after {HandshakeTimeoutMs}ms");
    }

    private void MarkPeerConnected()
    {
        _remoteConnected = true;
        _peerDisconnectNotified = false;
        _peerDisconnectedReason = null;
        long now = NowMs();
        _lastPeerActivityUtcMs = now;
        _lastHeartbeatSentUtcMs = now;
    }

    private void NotifyPeerDisconnected(string reason)
    {
        string normalized = string.IsNullOrWhiteSpace(reason) ? "disconnected" : reason;
        bool preserveRun = IsHost && (_state == CoopSessionState.InRun || _state == CoopSessionState.InBattle);
        _remoteConnected = false;
        if (preserveRun)
        {
            int lostId = _remotePlayerId;
            if (lostId <= 0 && _lobbyState != null)
            {
                foreach (LobbyPlayerInfo p in _lobbyState.Players)
                {
                    if (p.PlayerId != _localPlayerId.Value) { lostId = p.PlayerId; break; }
                }
            }
            if (lostId > 0) _disconnectedPlayers.Add(lostId);
            if (_peerDisconnectNotified) return;
            _peerDisconnectNotified = true;
            _peerDisconnectedReason = normalized;
            _lastError = normalized;
            Log($"peer disconnected in-run (host retains authoritative state): {normalized} disconnected={string.Join(',', _disconnectedPlayers)}");
            try { PeerDisconnected?.Invoke(normalized); }
            catch (Exception ex) { _lastError = ex.Message; Log($"PeerDisconnected handler failed: {ex.Message}"); }
            return;
        }

        if (_peerDisconnectNotified) return;

        _peerDisconnectNotified = true;
        _peerDisconnectedReason = normalized;
        _lastError = normalized;
        _remotePlayerId = 0;
        ClearBarrierState();
        Log($"peer disconnected: {normalized}");
        try
        {
            PeerDisconnected?.Invoke(normalized);
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            Log($"PeerDisconnected handler failed: {ex.Message}");
        }
    }

    private void ClearBarrierState()
    {
        _releasedKeys.Clear();
        _releasedMessages.Clear();
        _latestBarrierRelease = null;
        _pendingBarrier = null;
        _barrier.Reset(_currentBattleId, _currentTurnNumber, TurnBarrierPhase.SelectReady);
        // 断线后统一清理局内残留状态，避免倒地图、阶段协调器与队友缓存继续影响单人兜底逻辑。
        _downedPlayers.Clear();
        _support.ClearBattleState();
        _processedGiftPlaceIds.Clear();
        _processedGiftRejectIds.Clear();
        _processedSupportRejectIds.Clear();
        _seenEnemyPhaseGrants.Clear();
        _enemyPhase.Reset();
        _activeEnemyPhaseDefenderId = 0;
        _activeEnemyPhaseName = null;
        _latestEnemyPhaseGrant = null;
        _teammates.Clear();
        _battleVictoryNotifiedId = 0;
        _nodeBarrier.Reset();
        _nodeBarrierReleases.Clear();
        _releasedNodeKeys.Clear();
        _nodeBarrierReadyMessages.Clear();
        _pendingNodeBarrier = null;
        _latestNodeBarrierRelease = null;
        if (!IsHost) _lobbyState = null;
    }

    private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private bool IsExpectedPeerSender(int senderId)
    {
        if (senderId <= 0) return false;
        if (IsHost) return _remoteConnected && _remotePlayerId != 0 && senderId == _remotePlayerId;
        // Host 固定 1 号，客户端只接受来自 Host 的远端帧
        return senderId == 1;
    }

    private void SetTeammateHealth(int playerId, int currentHp, int? maxHpOverride = null, bool? isDowned = null)
    {
        if (_teammates.TryGetValue(playerId, out TeammateStatusMessage? existing))
        {
            int maxHp = maxHpOverride.HasValue ? maxHpOverride.Value : existing.MaxHp;
            _teammates[playerId] = existing with
            {
                Hp = currentHp,
                MaxHp = maxHp,
                IsDowned = isDowned ?? existing.IsDowned,
            };
            return;
        }

        int fallbackMaxHp = maxHpOverride.HasValue && maxHpOverride.Value > 0
            ? maxHpOverride.Value
            : Math.Max(1, currentHp);
        _teammates[playerId] = new TeammateStatusMessage(
            playerId,
            currentHp,
            fallbackMaxHp,
            0,
            0,
            0,
            0,
            isDowned ?? false,
            false);
    }

    private void HandleAttackOrderUpdate(AttackOrderUpdateMessage message, int? senderId = null)
    {
        if (IsHost) return;
        if (senderId.HasValue && !IsExpectedPeerSender(senderId.Value))
        {
            Log($"ignore attack order from unexpected sender {senderId.Value}");
            return;
        }
        if (_lobbyState != null)
        {
            _lobbyState = new LobbyStateMessage(
                _lobbyState.MaxPlayers,
                _lobbyState.Difficulty,
                new List<LobbyPlayerInfo>(_lobbyState.Players),
                new List<int>(message.AttackOrder));
        }
        AttackOrderUpdated?.Invoke(message);
        Log($"attack order received: {string.Join(',', message.AttackOrder)}");
    }

    private void HandleEnemySummoned(EnemySummonedMessage message)
    {
        if (IsHost) return;
        EnemySummoned?.Invoke(message);
        Log($"enemy summoned received index={message.LogicalIndex} name={message.EnemyName}");
    }

    private List<int> GetAliveAttackOrder()
    {
        List<int> online = GetLobbyPlayerIdsRaw();
        var ordered = new List<int>();
        if (_lobbyState != null)
        {
            foreach (int id in _lobbyState.AttackOrder)
            {
                if (online.Contains(id) && !_downedPlayers.Contains(id) && !ordered.Contains(id))
                    ordered.Add(id);
            }
        }
        foreach (int id in online)
        {
            if (!_downedPlayers.Contains(id) && !ordered.Contains(id)) ordered.Add(id);
        }
        return ordered;
    }

    private EnemyPhaseStep EnsureEnemyPhaseContext(int battleId, int turnNumber, string phaseName)
    {
        if (!TryNormalizeEnemyPhaseName(phaseName, out string normalized))
        {
            Log($"reject invalid enemy phase name '{phaseName}'");
            return EnemyPhaseStep.Idle;
        }
        if (_enemyPhase.Matches(battleId, turnNumber, normalized)) return EnemyPhaseStep.Idle;
        if (_enemyPhase.HasContext
            && !_enemyPhase.Completed
            && _enemyPhase.BattleId == battleId
            && _enemyPhase.TurnNumber == turnNumber
            && _enemyPhase.PhaseName != normalized)
        {
            // 进行中的阶段不得被不同 PhaseName 的 Ready 覆盖重建，保留已就绪集合与当前防御者。
            Log($"reject enemy phase rebuild active={_enemyPhase.PhaseName} incoming={normalized} battle={battleId} turn={turnNumber}");
            return EnemyPhaseStep.Idle;
        }

        var policy = new AllPlayersOrderedPolicy();
        List<PlayerId> aliveOrder = GetAliveAttackOrder().Select(id => new PlayerId(id)).ToList();
        EnemyAttackPlan plan = policy.BuildTurnPlan(aliveOrder);
        List<int> defenders = plan.OrderedDefenders.Select(p => p.Value).ToList();
        _activeEnemyPhaseDefenderId = 0;
        _activeEnemyPhaseName = normalized;
        _latestEnemyPhaseGrant = null;
        return _enemyPhase.Begin(battleId, turnNumber, normalized, defenders);
    }

    private static bool TryNormalizeEnemyPhaseName(string? raw, out string normalized)
    {
        string trimmed = raw?.Trim() ?? string.Empty;
        if (string.Equals(trimmed, "BeforePlayer", StringComparison.OrdinalIgnoreCase))
        {
            normalized = "BeforePlayer";
            return true;
        }
        if (string.Equals(trimmed, "AfterPlayer", StringComparison.OrdinalIgnoreCase))
        {
            normalized = "AfterPlayer";
            return true;
        }
        normalized = string.Empty;
        return false;
    }

    private void HandleEnemyPhaseStep(EnemyPhaseStep step, int battleId, int turnNumber, string phaseName)
    {
        if (!step.NeedsBroadcast) return;
        int activeDefender = step.Completed ? 0 : step.ActiveDefenderPlayerId;
        BroadcastEnemyPhaseGrant(battleId, turnNumber, phaseName, activeDefender);
    }

    private void BroadcastEnemyPhaseGrant(int battleId, int turnNumber, string phaseName, int activeDefenderPlayerId)
    {
        EnemyStateDeltaMessage snapshot = _ledger.CreateSnapshot();
        _latestEnemySnapshot = snapshot;
        var message = new EnemyPhaseTurnGrantMessage(
            battleId,
            turnNumber,
            phaseName,
            activeDefenderPlayerId,
            new List<EnemyStateDto>(snapshot.Enemies),
            snapshot.Revision,
            snapshot.StateHash);
        _latestEnemyPhaseGrant = message;
        _activeEnemyPhaseDefenderId = activeDefenderPlayerId;
        _activeEnemyPhaseName = activeDefenderPlayerId != 0 ? phaseName : null;
        SendEnvelope(MessageTypes.EnemyPhaseTurnGrant, EnvelopeCodec.EncodePayload(message));
        EnemyPhaseTurnGranted?.Invoke(message);
        Log($"enemy phase grant battle={battleId} turn={turnNumber} phase={phaseName} defender={activeDefenderPlayerId}");
    }

    private void HandleEnemyPhaseReadyOnHost(EnemyPhaseReadyMessage message, int? senderId = null)
    {
        if (!IsHost) return;
        int playerId = message.PlayerId;
        if (senderId.HasValue)
        {
            if (!IsExpectedPeerSender(senderId.Value))
            {
                Log($"ignore enemy phase ready from unexpected sender {senderId.Value}");
                return;
            }
            playerId = senderId.Value;
        }
        if (message.BattleId != _currentBattleId || message.TurnNumber != _currentTurnNumber)
        {
            Log($"ignore stale enemy phase ready battle={message.BattleId} turn={message.TurnNumber}");
            return;
        }
        string phaseName = string.Empty;
        if (!TryNormalizeEnemyPhaseName(message.PhaseName, out phaseName))
        {
            Log($"reject invalid enemy phase ready name '{message.PhaseName}' player={playerId}");
            return;
        }
        List<PlayerId> activePlayers = GetActivePlayerIds();
        if (!activePlayers.Contains(new PlayerId(playerId)))
        {
            Log($"ignore enemy phase ready from inactive player {playerId}");
            return;
        }
        if (_enemyPhase.HasContext
            && !_enemyPhase.Completed
            && _enemyPhase.BattleId == message.BattleId
            && _enemyPhase.TurnNumber == message.TurnNumber
            && _enemyPhase.PhaseName != phaseName)
        {
            Log($"reject enemy phase ready with mismatched phase active={_enemyPhase.PhaseName} incoming={phaseName} player={playerId}");
            return;
        }

        EnemyPhaseStep beginStep = EnsureEnemyPhaseContext(message.BattleId, message.TurnNumber, phaseName);
        HandleEnemyPhaseStep(beginStep, message.BattleId, message.TurnNumber, phaseName);
        EnemyPhaseStep readyStep = _enemyPhase.MarkReady(playerId);
        HandleEnemyPhaseStep(readyStep, message.BattleId, message.TurnNumber, phaseName);
    }

    private void HandleEnemyPhaseDoneOnHost(EnemyPhaseTurnDoneMessage message, int? senderId = null)
    {
        if (!IsHost) return;
        int playerId = message.PlayerId;
        if (senderId.HasValue)
        {
            if (!IsExpectedPeerSender(senderId.Value))
            {
                Log($"ignore enemy phase done from unexpected sender {senderId.Value}");
                return;
            }
            playerId = senderId.Value;
        }
        if (message.BattleId != _currentBattleId || message.TurnNumber != _currentTurnNumber)
        {
            Log($"ignore stale enemy phase done battle={message.BattleId} turn={message.TurnNumber}");
            return;
        }
        string phaseName = message.PhaseName?.Trim() ?? string.Empty;
        if (!_enemyPhase.Matches(message.BattleId, message.TurnNumber, phaseName) || _enemyPhase.Completed)
        {
            Log($"ignore enemy phase done without active phase battle={message.BattleId} turn={message.TurnNumber} phase={phaseName}");
            return;
        }

        EnemyPhaseStep step = _enemyPhase.MarkTurnDone(playerId);
        HandleEnemyPhaseStep(step, message.BattleId, message.TurnNumber, phaseName);
    }

    private void HandleEnemyPhaseTurnGrant(EnemyPhaseTurnGrantMessage message)
    {
        if (IsHost) return;
        if (message.BattleId != _currentBattleId || message.TurnNumber != _currentTurnNumber)
        {
            Log($"ignore stale enemy phase grant battle={message.BattleId} turn={message.TurnNumber}");
            return;
        }

        var key = (message.BattleId, message.TurnNumber, message.PhaseName, message.ActiveDefenderPlayerId);
        if (!_seenEnemyPhaseGrants.Add(key))
        {
            Log($"ignore duplicate enemy phase grant phase={message.PhaseName} defender={message.ActiveDefenderPlayerId}");
            return;
        }

        _latestEnemyPhaseGrant = message;
        _activeEnemyPhaseDefenderId = message.ActiveDefenderPlayerId;
        _activeEnemyPhaseName = message.ActiveDefenderPlayerId != 0 ? message.PhaseName : null;
        if (message.Enemies != null && message.Enemies.Count > 0)
        {
            bool allDefeated = message.Enemies.All(e => e.IsDead);
            _latestEnemySnapshot = new EnemyStateDeltaMessage(
                message.BattleId,
                message.Revision,
                new List<EnemyStateDto>(message.Enemies),
                allDefeated,
                message.StateHash);
        }
        EnemyPhaseTurnGranted?.Invoke(message);
        Log($"enemy phase grant received phase={message.PhaseName} defender={message.ActiveDefenderPlayerId}");
    }

    private void HandlePlayerDownedOnHost(PlayerDownedMessage message, int? senderId = null)
    {
        if (IsHost)
        {
            if (senderId.HasValue)
            {
                if (!IsExpectedPeerSender(senderId.Value))
                {
                    Log($"ignore player downed from unexpected sender {senderId.Value}");
                    return;
                }
                message = message with { PlayerId = senderId.Value };
            }
            HandlePlayerDownedOnHost(message.BattleId, message.TurnNumber, message.PlayerId, message.IsDowned);
            return;
        }

        if (senderId.HasValue && !IsExpectedPeerSender(senderId.Value))
        {
            Log($"ignore player downed from unexpected sender {senderId.Value}");
            return;
        }
        if (message.IsDowned) _downedPlayers.Add(message.PlayerId);
        else _downedPlayers.Remove(message.PlayerId);
        PlayerDownedReceived?.Invoke(message);
    }

    private void HandlePlayerDownedOnHost(int battleId, int turnNumber, int playerId, bool isDowned)
    {
        if (!IsHost) return;
        if (battleId != _currentBattleId || turnNumber != _currentTurnNumber)
        {
            Log($"ignore stale player downed battle={battleId} turn={turnNumber} player={playerId}");
            return;
        }

        bool changed;
        if (isDowned) changed = _downedPlayers.Add(playerId);
        else changed = _downedPlayers.Remove(playerId);
        if (!changed) return;

        var message = new PlayerDownedMessage(battleId, turnNumber, playerId, isDowned);
        SendEnvelope(MessageTypes.PlayerDowned, EnvelopeCodec.EncodePayload(message));
        PlayerDownedReceived?.Invoke(message);
        Log($"player downed changed player={playerId} downed={isDowned}");
        if (!isDowned) return;

        List<int> onlinePlayers = GetLobbyPlayerIdsRaw();
        bool allDowned = onlinePlayers.Count > 0 && onlinePlayers.All(id => _downedPlayers.Contains(id));
        if (allDowned)
        {
            if (!_teamDefeated)
            {
                _teamDefeated = true;
                var defeated = new TeamDefeatedMessage(battleId, turnNumber, "all_players_downed");
                SendEnvelope(MessageTypes.TeamDefeated, EnvelopeCodec.EncodePayload(defeated));
                TeamDefeated?.Invoke(defeated);
                Log($"team defeated battle={battleId} turn={turnNumber}");
            }
            return;
        }

        if (_enemyPhase.HasContext
            && !_enemyPhase.Completed
            && _enemyPhase.BattleId == battleId
            && _enemyPhase.TurnNumber == turnNumber)
        {
            EnemyPhaseStep step = _enemyPhase.MarkPlayerDowned(playerId);
            HandleEnemyPhaseStep(step, battleId, turnNumber, _enemyPhase.PhaseName);
        }

        if (_barrier.HasKey
            && _barrier.BattleId == _currentBattleId
            && _barrier.TurnNumber == _currentTurnNumber
            && _barrier.TryReleaseIfAllReady(GetActivePlayerIds()))
        {
            ReleaseCurrentBarrierOnHost();
        }
    }

    private void HandleTeamDefeated(TeamDefeatedMessage message)
    {
        if (IsHost) return;
        _teamDefeated = true;
        TeamDefeated?.Invoke(message);
        Log($"team defeated received battle={message.BattleId} reason={message.Reason}");
    }

    private void HandleBattleVictoryRevive(BattleVictoryReviveMessage message)
    {
        if (IsHost) return;
        foreach (KeyValuePair<int, int> pair in message.RevivedPlayerHp)
        {
            _downedPlayers.Remove(pair.Key);
            SetTeammateHealth(pair.Key, pair.Value, maxHpOverride: null, isDowned: false);
        }
        _teamDefeated = false;
        BattleVictoryReviveReceived?.Invoke(message);
        Log($"battle victory revive received battle={message.BattleId} revived={message.RevivedPlayerHp.Count}");
    }

    private void HandleDonateHealthIntentOnHost(DonateHealthIntentMessage intent, int? senderId = null)
    {
        if (!IsHost) return;
        if (senderId.HasValue)
        {
            if (!IsExpectedPeerSender(senderId.Value))
            {
                Log($"ignore donate intent from unexpected sender {senderId.Value}");
                return;
            }
            intent = intent with { FromPlayerId = senderId.Value };
        }
        if (string.IsNullOrWhiteSpace(intent.DonationId))
        {
            Log("ignore donate intent without donation id");
            return;
        }
        if (intent.BattleId != _currentBattleId)
        {
            Log($"ignore stale donate intent battle={intent.BattleId}");
            return;
        }
        if ((_state == CoopSessionState.InBattle && _battleVictoryNotifiedId != _currentBattleId)
            || _downedPlayers.Count > 0)
        {
            Log($"ignore donate intent outside post-battle state battle={_currentBattleId} victoryNotified={_battleVictoryNotifiedId} downed={_downedPlayers.Count}");
            return;
        }
        if (intent.FromPlayerId <= 0 || intent.ToPlayerId <= 0 || intent.FromPlayerId == intent.ToPlayerId)
        {
            Log($"ignore invalid donate intent from={intent.FromPlayerId} to={intent.ToPlayerId}");
            return;
        }
        if (!_processedDonationIds.Add(intent.DonationId))
        {
            Log($"ignore duplicate donation id={intent.DonationId}");
            return;
        }

        _teammates.TryGetValue(intent.FromPlayerId, out TeammateStatusMessage? fromStatus);
        _teammates.TryGetValue(intent.ToPlayerId, out TeammateStatusMessage? toStatus);
        int fromHp = Math.Max(0, fromStatus?.Hp ?? 0);
        int toHp = Math.Max(0, toStatus?.Hp ?? 0);
        int toMaxHp = toStatus?.MaxHp ?? 0;
        int applied = CoopHealthRules.ComputeVoluntaryDonation(fromHp, toHp, toMaxHp, intent.Amount);
        int fromNewHp = fromHp - applied;
        int toNewHp = toHp + applied;

        if (fromStatus != null)
            _teammates[intent.FromPlayerId] = fromStatus with { Hp = fromNewHp };
        else if (applied > 0)
            _teammates[intent.FromPlayerId] = new TeammateStatusMessage(
                intent.FromPlayerId, fromNewHp, Math.Max(1, fromNewHp), 0, 0, 0, 0, false, false);

        if (toStatus != null)
            _teammates[intent.ToPlayerId] = toStatus with { Hp = toNewHp };
        else if (applied > 0 && toMaxHp > 0)
            _teammates[intent.ToPlayerId] = new TeammateStatusMessage(
                intent.ToPlayerId, toNewHp, toMaxHp, 0, 0, 0, 0, false, false);

        var appliedMessage = new DonateHealthAppliedMessage(
            intent.DonationId,
            intent.BattleId,
            intent.FromPlayerId,
            intent.ToPlayerId,
            applied,
            fromNewHp,
            toNewHp);
        SendEnvelope(MessageTypes.DonateHealthApplied, EnvelopeCodec.EncodePayload(appliedMessage));
        DonateHealthAppliedReceived?.Invoke(appliedMessage);
        Log($"donate health applied id={intent.DonationId} from={intent.FromPlayerId} to={intent.ToPlayerId} amount={applied}");
    }

    private void HandleDonateHealthApplied(DonateHealthAppliedMessage message)
    {
        if (IsHost) return;
        if (_teammates.TryGetValue(message.FromPlayerId, out TeammateStatusMessage? fromStatus))
            _teammates[message.FromPlayerId] = fromStatus with { Hp = message.FromNewHp };
        if (_teammates.TryGetValue(message.ToPlayerId, out TeammateStatusMessage? toStatus))
            _teammates[message.ToPlayerId] = toStatus with { Hp = message.ToNewHp };
        DonateHealthAppliedReceived?.Invoke(message);
        Log($"donate health applied received id={message.DonationId} amount={message.AppliedAmount}");
    }

    private bool IsSelectReadyBarrierOpen(int battleId, int turnNumber)
    {
        return _state == CoopSessionState.InBattle
            && battleId == _currentBattleId
            && turnNumber == _currentTurnNumber
            && _barrier.HasKey
            && _barrier.BattleId == battleId
            && _barrier.TurnNumber == turnNumber
            && _barrier.CurrentPhase == TurnBarrierPhase.SelectReady
            && !_barrier.IsReleased
            && !IsBarrierReleased(battleId, turnNumber, TurnBarrierPhase.SelectReady);
    }

    private static bool AreSupportEffectsValid(IReadOnlyList<SupportEffectDto>? effects)
    {
        if (effects == null || effects.Count == 0 || effects.Count > 16) return false;
        foreach (SupportEffectDto? effect in effects)
        {
            if (effect == null) return false;
            if (!Enum.IsDefined(typeof(SupportEffectKind), effect.Kind)) return false;
            if (effect.Amount < 0 || effect.Amount > 999) return false;
            if (effect.Kind == SupportEffectKind.AddPlayerModifier
                && (effect.ModifierType < 0 || effect.ModifierType > 99999)) return false;
        }
        return true;
    }

    private void HandleGiftDicePlaceOnHost(GiftDicePlaceMessage message, int? senderId = null)
    {
        if (!IsHost) return;
        if (senderId.HasValue)
        {
            if (!IsExpectedPeerSender(senderId.Value))
            {
                Log($"ignore gift dice place from unexpected sender {senderId.Value}");
                return;
            }
            // 以信封发送者作为赠骰发起方，防止载荷伪造他人编号
            message = message with { FromPlayerId = senderId.Value };
        }

        List<int> lobbyIds = GetLobbyPlayerIdsRaw();
        string? rejectReason = null;
        if (!lobbyIds.Contains(message.FromPlayerId) || _downedPlayers.Contains(message.FromPlayerId))
            rejectReason = "sender_invalid";
        else if (message.ToPlayerId == message.FromPlayerId)
            rejectReason = "invalid_gift";
        else if (!lobbyIds.Contains(message.ToPlayerId))
            rejectReason = "invalid_target";
        else if (_downedPlayers.Contains(message.ToPlayerId))
            rejectReason = "receiver_downed";
        else if (string.IsNullOrWhiteSpace(message.GiftId)
            || string.IsNullOrWhiteSpace(message.CompressedDice)
            || message.EnergyCost < 0
            || message.EnergyCost > 99)
            rejectReason = "invalid_gift";
        else if (!IsSelectReadyBarrierOpen(message.BattleId, message.TurnNumber))
            rejectReason = "invalid_state";

        if (rejectReason != null)
        {
            var reject = new GiftDiceRejectMessage(
                message.GiftId,
                message.BattleId,
                message.TurnNumber,
                message.FromPlayerId,
                message.ToPlayerId,
                rejectReason);
            DispatchGiftRejectFromHost(reject);
            Log($"reject gift dice place id={message.GiftId} reason={rejectReason}");
            return;
        }

        if (_support.TryGetGift(message.GiftId, out _))
        {
            // 同一 GiftId 的重传必须幂等忽略，不能回 Reject，否则会让已落盘赠骰被二次退还
            Log($"ignore duplicate gift dice place id={message.GiftId}");
            return;
        }

        if (!_support.TryRegisterGiftPlace(message, out GiftDiceRecord? record) || record == null)
        {
            var reject = new GiftDiceRejectMessage(
                message.GiftId,
                message.BattleId,
                message.TurnNumber,
                message.FromPlayerId,
                message.ToPlayerId,
                "invalid_gift");
            DispatchGiftRejectFromHost(reject);
            Log($"reject invalid gift dice place id={message.GiftId}");
            return;
        }

        if (message.ToPlayerId == _localPlayerId.Value)
            GiftDicePlaceReceived?.Invoke(message);
        else
            SendEnvelope(MessageTypes.GiftDicePlace, EnvelopeCodec.EncodePayload(message));
        Log($"gift dice placed id={message.GiftId} from={message.FromPlayerId} to={message.ToPlayerId}");
    }

    private void HandleGiftDiceAckOnHost(GiftDiceAckMessage ack, int? senderId = null)
    {
        if (!IsHost) return;
        if (senderId.HasValue)
        {
            if (!IsExpectedPeerSender(senderId.Value))
            {
                Log($"ignore gift dice ack from unexpected sender {senderId.Value}");
                return;
            }
            // Ack 由接收方发送，以信封发送者覆盖 ToPlayerId 防止伪造接收方
            ack = ack with { ToPlayerId = senderId.Value };
        }

        if (!_support.TryGetGift(ack.GiftId, out GiftDiceRecord? record) || record == null)
        {
            Log($"ignore ack for unknown gift id={ack.GiftId}");
            return;
        }
        if (record.ToPlayerId != ack.ToPlayerId)
        {
            Log($"ignore ack from wrong receiver gift={ack.GiftId} expected={record.ToPlayerId} actual={ack.ToPlayerId}");
            return;
        }
        if (ack.BattleId != record.BattleId || ack.TurnNumber != record.TurnNumber)
        {
            Log($"ignore ack with wrong battle/turn gift={ack.GiftId} expected={record.BattleId}/{record.TurnNumber} actual={ack.BattleId}/{ack.TurnNumber}");
            return;
        }
        if (!IsSelectReadyBarrierOpen(record.BattleId, record.TurnNumber))
        {
            Log($"ignore late ack outside SelectReady gift={ack.GiftId}");
            return;
        }
        if (!_support.TryMarkGiftPlaced(ack, out GiftDiceRecord? updated) || updated == null)
        {
            Log($"ignore ack in non-pending state gift={ack.GiftId}");
            return;
        }

        GiftDiceAckMessage normalized = ack with { FromPlayerId = record.FromPlayerId };
        if (normalized.FromPlayerId == _localPlayerId.Value)
            GiftDiceAckReceived?.Invoke(normalized);
        else
            SendEnvelope(MessageTypes.GiftDiceAck, EnvelopeCodec.EncodePayload(normalized));
        Log($"gift dice acked id={normalized.GiftId} slot={normalized.ActualSlotX},{normalized.ActualSlotY}");
    }

    private void HandleGiftDiceRejectOnHost(GiftDiceRejectMessage reject, int? senderId = null)
    {
        if (!IsHost) return;
        if (senderId.HasValue)
        {
            if (!IsExpectedPeerSender(senderId.Value))
            {
                Log($"ignore gift dice reject from unexpected sender {senderId.Value}");
                return;
            }
            // Reject 由接收方发送，以信封发送者覆盖 ToPlayerId 防止伪造接收方
            reject = reject with { ToPlayerId = senderId.Value };
        }

        if (!_support.TryGetGift(reject.GiftId, out GiftDiceRecord? record) || record == null)
        {
            Log($"ignore reject for unknown gift id={reject.GiftId}");
            return;
        }
        if (record.ToPlayerId != reject.ToPlayerId)
        {
            Log($"ignore reject from wrong receiver gift={reject.GiftId} expected={record.ToPlayerId} actual={reject.ToPlayerId}");
            return;
        }
        if (reject.BattleId != record.BattleId || reject.TurnNumber != record.TurnNumber)
        {
            Log($"ignore reject with wrong battle/turn gift={reject.GiftId} expected={record.BattleId}/{record.TurnNumber} actual={reject.BattleId}/{reject.TurnNumber}");
            return;
        }
        // 结算开始后（SelectReady 已释放）不再接受退回，防止骰子已生效后又返还手牌与能量
        if (!IsSelectReadyBarrierOpen(record.BattleId, record.TurnNumber))
        {
            Log($"ignore late reject outside SelectReady gift={reject.GiftId}");
            return;
        }
        if (!_support.TryRejectGift(reject, out GiftDiceRecord? updated) || updated == null)
        {
            // 同一 GiftId 至多成功拒绝一次，避免重复 Reject 触发多次退还
            Log($"ignore duplicate gift reject id={reject.GiftId}");
            return;
        }

        string normalizedReason = string.IsNullOrWhiteSpace(reject.Reason) ? "rejected_by_receiver" : reject.Reason.Trim();
        GiftDiceRejectMessage normalized = reject with { FromPlayerId = record.FromPlayerId, Reason = normalizedReason };
        // 赠骰被退回后发送方不能保持 Ready，否则双方屏障会带着未处理完的手牌直接结算
        if (_barrier.BattleId == normalized.BattleId
            && _barrier.TurnNumber == normalized.TurnNumber
            && _barrier.CurrentPhase == TurnBarrierPhase.SelectReady)
        {
            bool released = _barrier.SetPlayerReady(
                normalized.BattleId,
                normalized.TurnNumber,
                TurnBarrierPhase.SelectReady,
                new PlayerId(record.FromPlayerId),
                ready: false,
                GetActivePlayerIds());
            if (released)
                ReleaseCurrentBarrierOnHost();
        }

        DispatchGiftRejectFromHost(normalized);
        Log($"gift dice rejected id={normalized.GiftId} reason={normalized.Reason}");
    }

    private void HandleSupportPotionOnHost(SupportPotionUseMessage message, int? senderId = null)
    {
        if (!IsHost) return;
        if (senderId.HasValue)
        {
            if (!IsExpectedPeerSender(senderId.Value))
            {
                Log($"ignore support potion from unexpected sender {senderId.Value}");
                return;
            }
            message = message with { FromPlayerId = senderId.Value };
        }

        List<int> lobbyIds = GetLobbyPlayerIdsRaw();
        string? rejectReason = null;
        if (string.IsNullOrWhiteSpace(message.SupportId))
            rejectReason = "invalid_support";
        else if (!lobbyIds.Contains(message.FromPlayerId) || _downedPlayers.Contains(message.FromPlayerId))
            rejectReason = "sender_invalid";
        else if (message.ToPlayerId == message.FromPlayerId)
            rejectReason = "invalid_target";
        else if (!lobbyIds.Contains(message.ToPlayerId))
            rejectReason = "invalid_target";
        else if (_downedPlayers.Contains(message.ToPlayerId))
            rejectReason = "receiver_downed";
        else if (!IsSelectReadyBarrierOpen(message.BattleId, message.TurnNumber))
            rejectReason = "invalid_state";
        else if (string.IsNullOrWhiteSpace(message.PotionTitle) || message.PotionTitle.Length > 128)
            rejectReason = "invalid_potion";
        else if (!AreSupportEffectsValid(message.Effects))
            rejectReason = "invalid_effects";
        else
        {
            try
            {
                string? customReason = _supportPotionValidator?.Invoke(message);
                if (!string.IsNullOrWhiteSpace(customReason)) rejectReason = customReason!.Trim();
            }
            catch (Exception ex)
            {
                rejectReason = "validator_error";
                Log($"support potion validator failed id={message.SupportId} err={ex.Message}");
            }
        }

        if (rejectReason != null)
        {
            var reject = new SupportPotionRejectMessage(
                message.SupportId ?? string.Empty,
                message.BattleId,
                message.TurnNumber,
                message.FromPlayerId,
                message.ToPlayerId,
                rejectReason);
            DispatchSupportRejectFromHost(reject);
            Log($"reject support potion id={message.SupportId} reason={rejectReason}");
            return;
        }

        if (!_support.TryRecordSupportPotion(message.SupportId))
        {
            Log($"ignore duplicate or invalid support potion id={message.SupportId}");
            return;
        }

        var ack = new SupportPotionAckMessage(
            message.SupportId,
            message.BattleId,
            message.TurnNumber,
            message.FromPlayerId,
            message.ToPlayerId);
        DispatchSupportAckFromHost(ack);

        if (message.ToPlayerId == _localPlayerId.Value)
            SupportPotionReceived?.Invoke(message);
        else
            SendEnvelope(MessageTypes.SupportPotionUse, EnvelopeCodec.EncodePayload(message));
        Log($"support potion applied id={message.SupportId} from={message.FromPlayerId} to={message.ToPlayerId}");
    }

    private void DispatchGiftRejectFromHost(GiftDiceRejectMessage reject)
    {
        if (!_processedGiftRejectIds.Add(reject.GiftId))
        {
            Log($"ignore duplicate gift reject dispatch id={reject.GiftId}");
            return;
        }
        if (reject.FromPlayerId == _localPlayerId.Value)
        {
            GiftDiceRejectReceived?.Invoke(reject);
            return;
        }
        SendEnvelope(MessageTypes.GiftDiceReject, EnvelopeCodec.EncodePayload(reject));
    }

    private void DispatchSupportAckFromHost(SupportPotionAckMessage ack)
    {
        if (ack.FromPlayerId == _localPlayerId.Value)
        {
            SupportPotionAckReceived?.Invoke(ack);
            return;
        }
        SendEnvelope(MessageTypes.SupportPotionAck, EnvelopeCodec.EncodePayload(ack));
    }

    private void DispatchSupportRejectFromHost(SupportPotionRejectMessage reject)
    {
        string key = string.IsNullOrEmpty(reject.SupportId)
            ? $"empty:{reject.BattleId}:{reject.TurnNumber}:{reject.FromPlayerId}:{reject.Reason}"
            : reject.SupportId;
        if (!_processedSupportRejectIds.Add(key))
        {
            Log($"ignore duplicate support reject dispatch id={reject.SupportId}");
            return;
        }
        if (reject.FromPlayerId == _localPlayerId.Value)
        {
            SupportPotionRejectReceived?.Invoke(reject);
            return;
        }
        SendEnvelope(MessageTypes.SupportPotionReject, EnvelopeCodec.EncodePayload(reject));
    }

    private void HandleGiftDicePlaceOnClient(GiftDicePlaceMessage message, int? senderId = null)
    {
        if (IsHost) return;
        if (senderId.HasValue)
        {
            if (!IsExpectedPeerSender(senderId.Value))
            {
                Log($"ignore gift dice place from unexpected sender {senderId.Value}");
                return;
            }
            message = message with { FromPlayerId = senderId.Value };
        }
        if (message.BattleId != _currentBattleId || message.TurnNumber != _currentTurnNumber || message.ToPlayerId != _localPlayerId.Value)
        {
            Log($"ignore stale gift dice place battle={message.BattleId} turn={message.TurnNumber} to={message.ToPlayerId}");
            return;
        }
        if (!_processedGiftPlaceIds.Add(message.GiftId))
        {
            Log($"ignore duplicate gift dice place id={message.GiftId}");
            return;
        }
        GiftDicePlaceReceived?.Invoke(message);
        Log($"gift dice place received id={message.GiftId} from={message.FromPlayerId}");
    }

    private void HandleGiftDiceAckOnClient(GiftDiceAckMessage message, int? senderId = null)
    {
        if (IsHost) return;
        if (senderId.HasValue)
        {
            if (!IsExpectedPeerSender(senderId.Value))
            {
                Log($"ignore gift dice ack from unexpected sender {senderId.Value}");
                return;
            }
            message = message with { ToPlayerId = senderId.Value };
        }
        if (message.BattleId != _currentBattleId || message.TurnNumber != _currentTurnNumber || message.FromPlayerId != _localPlayerId.Value)
        {
            Log($"ignore stale gift dice ack battle={message.BattleId} turn={message.TurnNumber} from={message.FromPlayerId}");
            return;
        }
        GiftDiceAckReceived?.Invoke(message);
        Log($"gift dice ack received id={message.GiftId} slot={message.ActualSlotX},{message.ActualSlotY}");
    }

    private void HandleGiftDiceRejectOnClient(GiftDiceRejectMessage message, int? senderId = null)
    {
        if (IsHost) return;
        if (senderId.HasValue && !IsExpectedPeerSender(senderId.Value))
        {
            Log($"ignore gift dice reject from unexpected sender {senderId.Value}");
            return;
        }

        // 接收方通知：仅 Host 放行前统一退回未确认赠骰时下发，接收方据此移除已落盘或待落盘的镜像骰子
        if (message.ToPlayerId == _localPlayerId.Value
            && message.FromPlayerId != _localPlayerId.Value
            && message.Reason == GiftRejectReasons.UnconfirmedAtResolution)
        {
            if (message.BattleId != _currentBattleId || message.TurnNumber != _currentTurnNumber)
            {
                Log($"ignore stale receiver gift reject battle={message.BattleId} turn={message.TurnNumber}");
                return;
            }
            if (!_processedGiftRejectIds.Add("recv:" + message.GiftId))
            {
                Log($"ignore duplicate receiver gift reject id={message.GiftId}");
                return;
            }
            GiftDiceRejectReceived?.Invoke(message);
            Log($"receiver gift reject received id={message.GiftId} reason={message.Reason}");
            return;
        }

        if (senderId.HasValue)
            message = message with { ToPlayerId = senderId.Value };
        if (message.BattleId != _currentBattleId || message.TurnNumber != _currentTurnNumber || message.FromPlayerId != _localPlayerId.Value)
        {
            Log($"ignore stale gift dice reject battle={message.BattleId} turn={message.TurnNumber} from={message.FromPlayerId}");
            return;
        }
        if (!_processedGiftRejectIds.Add(message.GiftId))
        {
            // 客户端也要防重复退回通知，避免一次赠骰触发多次能量返还
            Log($"ignore duplicate gift reject id={message.GiftId}");
            return;
        }
        // Host 已在屏障中取消发送方 Ready；同步清掉本地待重发的 Ready，防止看门狗重发把 Ready 又补回去
        if (message.Reason != GiftRejectReasons.UnconfirmedAtResolution
            && _pendingBarrier is TurnBarrierMessage pendingReady
            && pendingReady.Phase == TurnBarrierPhase.SelectReady
            && pendingReady.BattleId == message.BattleId
            && pendingReady.TurnNumber == message.TurnNumber)
        {
            _pendingBarrier = null;
        }
        GiftDiceRejectReceived?.Invoke(message);
        Log($"gift dice reject received id={message.GiftId} reason={message.Reason}");
    }

    private void HandleSupportPotionOnClient(SupportPotionUseMessage message, int? senderId = null)
    {
        if (IsHost) return;
        if (senderId.HasValue)
        {
            if (!IsExpectedPeerSender(senderId.Value))
            {
                Log($"ignore support potion from unexpected sender {senderId.Value}");
                return;
            }
            message = message with { FromPlayerId = senderId.Value };
        }
        if (message.BattleId != _currentBattleId || message.TurnNumber != _currentTurnNumber || message.ToPlayerId != _localPlayerId.Value)
        {
            Log($"ignore stale support potion battle={message.BattleId} turn={message.TurnNumber} to={message.ToPlayerId}");
            return;
        }
        if (!_support.TryRecordSupportPotion(message.SupportId))
        {
            Log($"ignore duplicate support potion id={message.SupportId}");
            return;
        }
        SupportPotionReceived?.Invoke(message);
        Log($"support potion received id={message.SupportId} title={message.PotionTitle}");
    }

    private void HandleSupportPotionAckOnClient(SupportPotionAckMessage message, int? senderId = null)
    {
        if (IsHost) return;
        if (senderId.HasValue && !IsExpectedPeerSender(senderId.Value))
        {
            Log($"ignore support potion ack from unexpected sender {senderId.Value}");
            return;
        }
        if (message.BattleId != _currentBattleId || message.TurnNumber != _currentTurnNumber || message.FromPlayerId != _localPlayerId.Value)
        {
            Log($"ignore stale support potion ack battle={message.BattleId} turn={message.TurnNumber} from={message.FromPlayerId}");
            return;
        }
        SupportPotionAckReceived?.Invoke(message);
        Log($"support potion ack received id={message.SupportId}");
    }

    private void HandleSupportPotionRejectOnClient(SupportPotionRejectMessage message, int? senderId = null)
    {
        if (IsHost) return;
        if (senderId.HasValue && !IsExpectedPeerSender(senderId.Value))
        {
            Log($"ignore support potion reject from unexpected sender {senderId.Value}");
            return;
        }
        if (message.BattleId != _currentBattleId || message.TurnNumber != _currentTurnNumber || message.FromPlayerId != _localPlayerId.Value)
        {
            Log($"ignore stale support potion reject battle={message.BattleId} turn={message.TurnNumber} from={message.FromPlayerId}");
            return;
        }
        string key = string.IsNullOrEmpty(message.SupportId)
            ? $"empty:{message.BattleId}:{message.TurnNumber}:{message.FromPlayerId}:{message.Reason}"
            : message.SupportId;
        if (!_processedSupportRejectIds.Add(key))
        {
            Log($"ignore duplicate support potion reject id={message.SupportId}");
            return;
        }
        SupportPotionRejectReceived?.Invoke(message);
        Log($"support potion reject received id={message.SupportId} reason={message.Reason}");
    }

    private List<int> GetLobbyPlayerIdsRaw()
    {
        if (_lobbyState != null && _lobbyState.Players.Count > 0)
            return _lobbyState.Players.Select(p => p.PlayerId).ToList();

        var fallback = new List<int> { 1 };
        if (_remoteConnected && _localPlayerId.Value != 0 && _localPlayerId.Value != 1)
            fallback.Add(_localPlayerId.Value);
        return fallback;
    }

    private List<PlayerId> GetActivePlayerIds()
    {
        return GetLobbyPlayerIdsRaw()
            .Where(id => !_downedPlayers.Contains(id))
            .Select(id => new PlayerId(id))
            .ToList();
    }

    private void SendEnvelope(string msgType, string payloadJson)
    {
        if (!_transport.IsConnected) return;

        var envelope = new NetEnvelope
        {
            MsgType = msgType,
            Seq = _nextSeq++,
            Ack = 0,
            SenderId = _localPlayerId.Value,
            TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            PayloadJson = payloadJson,
        };

        byte[] bytes = EnvelopeCodec.EncodeEnvelope(envelope);
        try
        {
            // 非阻塞发送：LAN 传输在内部有界队列入队后立即返回，避免主线程卡在阻塞对端上
            Task sendTask = _transport.SendAsync(bytes);
            if (sendTask.IsFaulted)
            {
                Exception? ex = sendTask.Exception?.GetBaseException();
                if (ex != null)
                {
                    _lastError = ex.Message;
                    Log($"send {msgType} failed: {ex.Message}");
                }
            }
            else if (!sendTask.IsCompleted)
            {
                _ = sendTask.ContinueWith(
                    t =>
                    {
                        Exception? ex = t.Exception?.GetBaseException();
                        if (ex != null) _lastError = ex.Message;
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            Log($"send {msgType} failed: {ex.Message}");
        }
    }

    /// <summary>fire-and-forget 关闭底层传输，异常只记录不向主线程抛出。</summary>
    private void CloseTransportInBackground(string reason)
    {
        try
        {
            Task stopTask = _transport.StopAsync();
            _ = stopTask.ContinueWith(
                t => { _ = t.Exception; },
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            Log($"transport stop failed reason={reason}: {ex.Message}");
        }
    }

    private void OnTransportDisconnected(string reason)
    {
        _pendingDisconnectReason = reason;
        _pendingDisconnect = true;
    }

    private void ProcessPendingDisconnect()
    {
        if (!_pendingDisconnect) return;
        _pendingDisconnect = false;
        string reason = _pendingDisconnectReason ?? string.Empty;
        _pendingDisconnectReason = null;
        HandleDisconnectTransition(reason);
    }

    private void HandleDisconnectTransition(string reason)
    {
        // Host 局内断线不炸局：保留状态机、账本、Lobby 槽位与屏障上下文，等待 Client 重连。
        if (IsHost && (_state == CoopSessionState.InRun || _state == CoopSessionState.InBattle))
        {
            _lastError = reason;
            NotifyPeerDisconnected(reason);
            Log($"transport disconnected in-run (host retains state={_state}): {reason}");
            return;
        }

        if (_state == CoopSessionState.Disconnected)
        {
            // 即使状态已由其他路径标为断开，也补发一次事件以确保本地屏障被解锁
            NotifyPeerDisconnected(reason);
            return;
        }
        _state = CoopSessionState.Disconnected;
        _remotePlayerId = 0;
        _lastError = reason;

        if (IsHost && _lobbyState != null)
        {
            List<LobbyPlayerInfo> remaining = _lobbyState.Players
                .Where(p => p.PlayerId == _localPlayerId.Value)
                .ToList();
            if (remaining.Count != _lobbyState.Players.Count)
            {
                _lobbyState = new LobbyStateMessage(
                    _lobbyState.MaxPlayers,
                    _lobbyState.Difficulty,
                    remaining,
                    remaining.Select(p => p.PlayerId).ToList());
                RaiseLobbyUpdated();
            }
        }

        NotifyPeerDisconnected(reason);
        Log($"transport disconnected: {reason}");
    }

    private void RaiseLobbyUpdated()
    {
        if (_lobbyState != null) LobbyUpdated?.Invoke(_lobbyState);
    }

    private void Log(string message)
    {
        LogMessage?.Invoke(message);
    }
}
