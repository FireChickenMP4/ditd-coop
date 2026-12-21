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

    private readonly ITransport _transport;
    private readonly string _localPlayerName;
    private readonly string _localCharacter;
    private readonly int _maxPlayers;
    private readonly EnemyLedger _ledger = new();
    private readonly TurnBarrierCoordinator _barrier = new();
    private readonly Dictionary<int, TeammateStatusMessage> _teammates = new();
    private readonly Dictionary<(int BattleId, int TurnNumber, TurnBarrierPhase Phase), TurnBarrierReleaseMessage> _releasedMessages = new();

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
    private bool _peerDisconnectNotified;
    private string? _peerDisconnectedReason;
    // Hello 仅允许在主线程 Tick 中发送，避免后台建连线程与 Tick 竞争 _nextSeq
    private bool _helloSent;
    // Host 大厅初始化放在主线程首次 Tick，保证会话状态变迁完全单线程
    private bool _hostLobbyInitialized;

    private volatile bool _pendingDisconnect;
    private volatile string? _pendingDisconnectReason;

    public CoopSession(
        ITransport transport,
        bool isHost,
        string localPlayerName,
        string localCharacter = "Cinder",
        int maxPlayers = 2)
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
        _localCharacter = localCharacter;
        _maxPlayers = maxPlayers;
        // Host 固定 1 号；Client 握手分配前为默认 0
        _localPlayerId = isHost ? new PlayerId(1) : default;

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

    public event Action<LobbyStateMessage>? LobbyUpdated;
    public event Action<string>? HandshakeRejected;
    public event Action<RunStartMessage>? RunStartReceived;
    public event Action<BattleInitMessage>? BattleInitialized;
    public event Action<EnemyStateDeltaMessage>? EnemyStateUpdated;
    public event Action<TurnBarrierReleaseMessage>? TurnResolutionReleased;
    public event Action<TurnBarrierReleaseMessage>? NextTurnReleased;
    public event Action<TeammateStatusMessage>? TeammateStatusReceived;
    public event Action<string>? PeerDisconnected;
    public event Action<string>? LogMessage;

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
        _peerDisconnectNotified = false;
        _peerDisconnectedReason = null;
        _barrier.Reset(0, 0, TurnBarrierPhase.SelectReady);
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
                _state = CoopSessionState.Connecting;
            _helloSent = true;
            SendHello();
            Log("client connecting, hello sent");
        }

        while (_transport.TryDequeue(out byte[] payload))
        {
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

        // 先处理完已到达帧再判定心跳，避免刚到的合法消息被误判为超时
        ProcessHeartbeat(NowMs());
        ProcessPendingDisconnect();
    }

    /// <summary>Host 发起一局联机；拒绝保留种子 -1 与 999（游戏内特殊种子语义）。</summary>
    public void RequestStartRun(int sessionSeed, string difficulty = DefaultDifficulty)
    {
        if (!IsHost) throw new InvalidOperationException("only host can start a run");
        if (_state != CoopSessionState.Lobby)
            throw new InvalidOperationException("run can only be started from lobby");
        if (sessionSeed == -1 || sessionSeed == 999)
            throw new ArgumentException("sessionSeed must not be -1 or 999", nameof(sessionSeed));
        if (string.IsNullOrWhiteSpace(difficulty))
            throw new ArgumentException("difficulty is required", nameof(difficulty));

        _sessionSeed = sessionSeed;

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

    /// <summary>请求 Host 重发权威敌人快照与最近一次已释放屏障，用于丢包或状态卡死恢复。</summary>
    public void RequestResync(string reason = "manual")
    {
        string normalized = string.IsNullOrWhiteSpace(reason) ? "manual" : reason;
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
        _teammates[status.PlayerId] = status;
        SendEnvelope(MessageTypes.TeammateStatus, EnvelopeCodec.EncodePayload(status));
    }

    private void EnsureHostLobbyInitialized()
    {
        if (_hostLobbyInitialized) return;
        _hostLobbyInitialized = true;
        _state = CoopSessionState.Lobby;
        _remoteConnected = false;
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
        players.Add(new LobbyPlayerInfo(assignedId, remoteName, _localCharacter, false));
        List<int> attackOrder = players.Select(p => p.PlayerId).ToList();
        _lobbyState = new LobbyStateMessage(_maxPlayers, _lobbyState?.Difficulty ?? DefaultDifficulty, players, attackOrder);
        MarkPeerConnected();
        _remotePlayerId = assignedId;

        var ack = new HelloAckMessage
        {
            Accepted = true,
            AssignedPlayerId = assignedId,
            RejectReason = string.Empty,
            HostGameVersion = ProtocolVersions.TargetGameVersion,
        };
        SendEnvelope(MessageTypes.HelloAck, EnvelopeCodec.EncodePayload(ack));
        SendEnvelope(MessageTypes.LobbyState, EnvelopeCodec.EncodePayload(_lobbyState));
        RaiseLobbyUpdated();
        Log($"accepted client '{remoteName}' as player {assignedId}");
    }

    private void HandleHelloAck(HelloAckMessage ack)
    {
        if (IsHost) return;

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

        List<PlayerId> activePlayers = GetActivePlayerIds();
        PlayerId barrierPlayer = new(message.PlayerId);
        if (!activePlayers.Contains(barrierPlayer))
        {
            Log($"ignore barrier from inactive player {message.PlayerId}");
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

        int nextTurnNumber = message.Phase == TurnBarrierPhase.EndTurn
            ? message.TurnNumber + 1
            : message.TurnNumber;

        EnemyStateDeltaMessage snapshot = _ledger.CreateSnapshot();
        _latestEnemySnapshot = snapshot;
        if (message.Phase == TurnBarrierPhase.EndTurn) _currentTurnNumber = nextTurnNumber;

        var release = new TurnBarrierReleaseMessage(
            message.BattleId,
            message.TurnNumber,
            message.Phase,
            nextTurnNumber,
            new List<EnemyStateDto>(snapshot.Enemies),
            snapshot.StateHash);

        _releasedKeys.Add((release.BattleId, release.TurnNumber, release.Phase));
        _releasedMessages[(release.BattleId, release.TurnNumber, release.Phase)] = release;
        _latestBarrierRelease = release;
        // 先切到下一屏障阶段，防止事件回调里立刻发起下一阶段时撞上已释放标记
        ResetBarrierForNextPhase(message.BattleId, nextTurnNumber, message.Phase);
        SendEnvelope(MessageTypes.TurnBarrierRelease, EnvelopeCodec.EncodePayload(release));
        RaiseTurnBarrierRelease(release);
        Log($"barrier released battle={message.BattleId} turn={message.TurnNumber} phase={message.Phase} next={nextTurnNumber}");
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
        if (release.Phase == TurnBarrierPhase.EndTurn) _currentTurnNumber = release.NextTurnNumber;
        ResetBarrierForNextPhase(release.BattleId, release.NextTurnNumber, release.Phase);
        RaiseTurnBarrierRelease(release);
        Log($"barrier release received battle={release.BattleId} turn={release.TurnNumber} phase={release.Phase} next={release.NextTurnNumber}");
    }

    private void UpdateClientSnapshot(TurnBarrierReleaseMessage release)
    {
        EnemyStateDto[] enemies = release.Enemies.ToArray();
        long revision = _latestEnemySnapshot?.Revision ?? 0;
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
        _teammates[status.PlayerId] = status;
        TeammateStatusReceived?.Invoke(status);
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
        if (_latestEnemySnapshot == null && _latestBarrierRelease == null)
        {
            Log($"ignore resync request before battle reason={request.Reason}");
            return;
        }
        ResendAuthoritativeState(string.IsNullOrWhiteSpace(request.Reason) ? "resync_request" : request.Reason);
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

        Log($"resync state sent reason={reason} delta={sentDelta} release={sentRelease}");
    }

    private void ProcessHeartbeat(long now)
    {
        if (!_remoteConnected || !_transport.IsConnected) return;

        if (now - _lastPeerActivityUtcMs > HeartbeatTimeoutMs)
        {
            HandleDisconnectTransition("heartbeat_timeout");
            // 心跳判定对端失联后顺手停止底层传输，避免假活连接继续滞留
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
        _remoteConnected = false;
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
    }

    private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private bool IsExpectedPeerSender(int senderId)
    {
        if (senderId <= 0) return false;
        if (IsHost) return _remoteConnected && _remotePlayerId != 0 && senderId == _remotePlayerId;
        // Host 固定 1 号，客户端只接受来自 Host 的远端帧
        return senderId == 1;
    }

    private List<PlayerId> GetActivePlayerIds()
    {
        if (_lobbyState != null && _lobbyState.Players.Count > 0)
            return _lobbyState.Players.Select(p => new PlayerId(p.PlayerId)).ToList();

        var fallback = new List<PlayerId> { new(1) };
        if (_remoteConnected && _localPlayerId.Value != 0 && _localPlayerId.Value != 1)
            fallback.Add(_localPlayerId);
        return fallback;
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
            // 同步等待发送完成，保证单线程 Tick 场景下的消息顺序确定性
            _transport.SendAsync(bytes).GetAwaiter().GetResult();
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
