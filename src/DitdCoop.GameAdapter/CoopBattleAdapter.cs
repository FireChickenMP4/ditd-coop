using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using DitdCoop.Core;
using DitdCoop.Protocol;
using DitdFramework;
using Il2Cpp;
using MelonLoader;
using UnityEngine;

namespace DitdCoop.GameAdapter;

/// <summary>
/// 战斗同步桥接层：把游戏事件翻译成 CoopSession 意图，并在主线程把权威快照写回场景。
/// 所有 Unity/IL2CPP 访问均在主线程进行，通过延迟动作队列避免在 Harmony Prefix 栈内重入状态机，
/// 并通过 SyncGuard 防止远端写回触发再次上报。
/// </summary>
public sealed class CoopBattleAdapter : System.IDisposable
{
    private const double BarrierWatchdogDelaySeconds = 3.0;
    private const double BarrierWatchdogIntervalSeconds = 3.0;
    private const double EnemyPhaseWatchdogDelaySeconds = 5.0;
    private const double EnemyPhaseWatchdogIntervalSeconds = 3.0;
    private const double HostSlowWaitWarnSeconds = 12.0;
    private const double HashResyncCooldownMs = 1500.0;
    private const long ModifierTurnsLogCooldownMs = 5000;

    private readonly CoopSession _session;
    // 逻辑敌人索引 -> IL2CPP 原生指针：尸体移位后仍能精确找到同一实体
    private readonly Dictionary<int, IntPtr> _enemyLogicalToPointer = new();
    // 来自 _session 事件的写场景动作统一延迟到 Tick 之后的主线程帧边界执行，避免 Prefix 栈内重入
    private readonly Queue<Action> _deferredSceneActions = new();
    private readonly HashSet<(int BattleId, int TurnNumber, string PhaseName)> _handledEnemyPhaseKeys = new();
    // 本地状态机已经跨过该敌方阶段的标记，避免重复 ChangeState 与漏推进死锁
    private readonly HashSet<(int BattleId, int TurnNumber, string PhaseName)> _enemyPhaseStateAdvancedKeys = new();

    private EnemyStateDeltaMessage? _pendingEnemyDelta;
    private int _localBattleSeq;
    private int _currentActiveBattleId;
    private bool _battleRegisteredForCurrentScene;
    private bool _localReady;
    private bool _waitingEndTurnBarrier;
    private bool _allowFinishTurnOnce;
    private bool _allowNextTurnOnce;
    private int _lastEndTurnReportedTurn = -1;
    private bool _localTurnEnded;
    private int _pendingNextTurnReleaseForTurn = -1;
    private int _pendingSelectResolutionForTurn = -1;
    private long _localReadyWaitStartMs = -1;
    private long _endTurnWaitStartMs = -1;
    private long _lastWatchdogActionMs = long.MinValue;
    private string? _peerDisconnectedNotice;
    private bool _drainingDeferred;

    // 敌方阶段顺序放行状态
    private BattleSystem.TurnState? _allowEnemyPhaseState;
    private string? _waitingEnemyPhaseName;
    private int _waitingEnemyPhaseTurn;
    private int _waitingEnemyPhaseBattleId;
    private long _enemyPhaseWaitStartMs = -1;
    private string? _executingEnemyPhaseName;
    private int _executingEnemyPhaseTurn;
    private int _executingEnemyPhaseBattleId;
    private long _lastEnemyPhaseWatchdogMs = long.MinValue;
    private bool _hostSlowWaitWarned;

    // 状态 Hash 失步冷却时间戳
    private long _lastHashResyncMs = long.MinValue;
    private long _lastModifierTurnsLogMs = long.MinValue;

    // 单人倒地观战、团灭与战后复活/匀血
    private bool _isLocalDowned;
    private bool _teamDefeated;
    private int _victoryNotifiedBattleId;
    private bool _disposed;

    // Phase 2.5 赠骰与跨玩家药水支援追踪（全部以 GiftId/SupportId 幂等）
    private sealed class SentGiftEntry
    {
        public ActiveDice? Dice;
        public int EnergyCost;
        public int BattleId;
        public int TurnNumber;
        public int FromPlayerId;
        public int ToPlayerId;
        public string DiceType = string.Empty;
        public int FaceValue;
        public string Status = "Pending";
        public int SlotX = -1;
        public int SlotY = -1;
        public bool Refunded;
    }

    private sealed class ReceivedGiftEntry
    {
        public string GiftId = string.Empty;
        public ActiveDice? Dice;
        public BoardSlot? Slot;
        public GameObjectDice? Go;
        public int FromPlayerId;
        public int ToPlayerId;
        public int SlotX;
        public int SlotY;
        public int BattleId;
        public int TurnNumber;
        public string DiceType = string.Empty;
        public string CompressedDice = string.Empty;
        public int FaceValue;
        public string Status = "Placed";
    }

    private sealed class PendingSupportPotion
    {
        public string SupportId = string.Empty;
        public string PotionTitle = string.Empty;
        public int ToPlayerId;
    }

    private readonly Dictionary<string, SentGiftEntry> _sentGiftedDice = new();
    private readonly Dictionary<string, ReceivedGiftEntry> _receivedGiftedDice = new();
    private readonly HashSet<string> _receivedGiftCompressedHistory = new();
    private readonly HashSet<IntPtr> _preGiftLocalPointers = new();
    private readonly Dictionary<IntPtr, string> _receivedGiftBySlot = new();
    private readonly Dictionary<IntPtr, string> _receivedGiftByDice = new();
    private readonly Dictionary<string, PendingSupportPotion> _pendingSupportPotions = new();
    private int _supportPotionAckCount;
    private const long BoardSnapshotPushIntervalMs = 120;
    private string _lastBoardSnapshotHash = string.Empty;
    private long _lastBoardSnapshotCheckMs;
    private int _giftSentToDiscardCount;
    private int _giftRefundedToHandCount;
    private int _giftReturnedOutOfBoardCount;
    private int _giftOverwrittenByReceiverCount;
    private int _giftMovedOnBoardCount;
    private int _receivedGiftPurgedCount;
    private string _lastReturnedGiftPile = string.Empty;
    private bool _barrierWait8sLogged;
    private bool _pendingNextTurnCleanup;
    private long _pendingNextTurnCleanupSinceMs;
    private int _lastEnemyPhaseLoggedTurn;
    private int _lastEnemyPhaseLoggedBattle;
    private string _lastEnemyPhaseLoggedName = string.Empty;

    public CoopBattleAdapter(CoopSession session)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));

        GameEventHub.BattleStateChanging += OnBattleStateChanging;
        GameEventHub.BattleStateChanged += OnBattleStateChanged;
        GameEventHub.EnemiesSpawned += OnEnemiesSpawned;
        GameEventHub.EnemySpawned += OnEnemySpawned;
        GameEventHub.EnemyDamaging += OnEnemyDamaging;
        GameEventHub.EnemyDying += OnEnemyDying;
        GameEventHub.FinishTurnClicking += OnFinishTurnClicking;
        GameEventHub.EnemyBlockChanged += OnEnemyBlockChanged;
        GameEventHub.EnemyModifierAdded += OnEnemyModifierAdded;
        GameEventHub.EnemyModifierRemoved += OnEnemyModifierRemoved;
        GameEventHub.PlayerDeathCompleting += OnPlayerDeathCompleting;
        GameEventHub.PlayerDamaging += OnPlayerDamaging;
        GameEventHub.BattleLoseEntering += OnBattleLoseEntering;
        GameEventHub.BoardSlotClicking += OnBoardSlotClicking;
        GameEventHub.BoardDiceSelecting += OnBoardDiceSelecting;
        GameEventHub.BoardSlotCanPlaceChecking += OnBoardSlotCanPlaceChecking;
        GameEventHub.BoardDicePlacing += OnBoardDicePlacing;
        GameEventHub.PotionClicking += OnPotionClicking;
        GameEventHub.BoardDiceReturningToHand += OnBoardDiceReturningToHand;
        GameEventHub.ActiveDiceReturningToHand += OnActiveDiceReturningToHand;
        GameEventHub.DiceEnergyReturning += OnDiceEnergyReturning;

        _session.RunStartReceived += OnRunStartReceived;
        _session.BattleInitialized += OnBattleInitialized;
        _session.EnemyStateUpdated += OnEnemyStateUpdated;
        _session.TurnResolutionReleased += OnTurnResolutionReleased;
        _session.NextTurnReleased += OnNextTurnReleased;
        _session.PeerDisconnected += OnPeerDisconnected;
        _session.EnemySummoned += OnEnemySummoned;
        _session.EnemyPhaseTurnGranted += OnEnemyPhaseTurnGranted;
        _session.TeamDefeated += OnTeamDefeated;
        _session.BattleVictoryReviveReceived += OnBattleVictoryReviveReceived;
        _session.DonateHealthAppliedReceived += OnDonateHealthAppliedReceived;
        _session.GiftDicePlaceReceived += OnGiftDicePlaceReceived;
        _session.GiftDiceAckReceived += OnGiftDiceAckReceived;
        _session.GiftDiceRejectReceived += OnGiftDiceRejectReceived;
        _session.SupportPotionReceived += OnSupportPotionReceived;
        _session.SupportPotionAckReceived += OnSupportPotionAckReceived;
        _session.SupportPotionRejectReceived += OnSupportPotionRejectReceived;
        // Host 侧用本地 PotionData 校验标题与效果匹配，关闭客户端伪造 Effects 的信任边界
        _session.SetSupportPotionValidator(ValidateSupportPotionMessageOnHost);
    }

    private static string? ValidateSupportPotionMessageOnHost(SupportPotionUseMessage msg)
    {
        try
        {
            var effects = new List<DitdFramework.SupportEffectDto>();
            if (msg.Effects != null)
            {
                foreach (DitdCoop.Protocol.SupportEffectDto e in msg.Effects)
                {
                    if (e == null) { effects.Add(null!); continue; }
                    effects.Add(new DitdFramework.SupportEffectDto(
                        (DitdFramework.SupportEffectKind)(int)e.Kind,
                        e.Amount,
                        e.ModifierType));
                }
            }
            bool ok = SafeGameApi.ValidateSupportPotionMessage(msg.PotionTitle, effects, out string reason);
            return ok ? null : reason;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] potion validator failed: {ex.Message}");
            return "validator_error";
        }
    }

    public bool LocalReady => _localReady;
    public bool WaitingEndTurnBarrier => _waitingEndTurnBarrier;
    public string? PeerDisconnectedNotice => _peerDisconnectedNotice;
    public bool IsLocalDowned => _isLocalDowned;
    public string LocalStateHash => ComputeLocalStateHash();
    public string? WaitingEnemyPhaseName => _waitingEnemyPhaseName;
    public string? ExecutingEnemyPhaseName => _executingEnemyPhaseName;

    /// <summary>当前屏障已等待秒数，未处等待状态时为 0。</summary>
    public double BarrierWaitSeconds
    {
        get
        {
            long now = Environment.TickCount64;
            double waited = 0;
            if (_localReady && _localReadyWaitStartMs >= 0)
                waited = Math.Max(waited, (now - _localReadyWaitStartMs) / 1000.0);
            if (_waitingEndTurnBarrier && _endTurnWaitStartMs >= 0)
                waited = Math.Max(waited, (now - _endTurnWaitStartMs) / 1000.0);
            if (!string.IsNullOrEmpty(_waitingEnemyPhaseName) && _enemyPhaseWaitStartMs >= 0)
                waited = Math.Max(waited, (now - _enemyPhaseWaitStartMs) / 1000.0);
            return waited;
        }
    }

    /// <summary>战后奖励/离场界面允许 1:1 无损匀血；全灭或战败时禁用。</summary>
    public bool IsPostBattleDonationAllowed
    {
        get
        {
            try
            {
                if (_teamDefeated) return false;
                if (IsEveryoneDowned()) return false;
                if (_session.State == CoopSessionState.InRun) return true;
                if (_session.State != CoopSessionState.InBattle) return false;
                BattleSystem? bs = SafeGameApi.FindBattleSystem();
                if (bs == null) return false;
                BattleSystem.TurnState state = bs.CurrentTurnState;
                return state == BattleSystem.TurnState.WinBattle
                    || state == BattleSystem.TurnState.SelectReward
                    || state == BattleSystem.TurnState.ContinueAfterWin
                    || state == BattleSystem.TurnState.DefeatedAllEnemies;
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>由 CoopRuntimeController.OnUpdate 在 _session.Tick() 之后调用，逐条安全执行延迟场景动作。</summary>
    public void ProcessDeferredActions()
    {
        if (_disposed || _drainingDeferred) return;
        _drainingDeferred = true;
        try
        {
            while (_deferredSceneActions.Count > 0)
            {
                if (!_deferredSceneActions.TryDequeue(out Action? action) || action == null) continue;
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    MelonLogger.Warning($"[CoopBattleAdapter] deferred scene action failed: {ex.Message}");
                }
            }
        }
        finally
        {
            _drainingDeferred = false;
        }
    }

    private void EnqueueSceneAction(Action action)
    {
        if (_disposed || action == null) return;
        _deferredSceneActions.Enqueue(action);
    }

    /// <summary>供命令与面板调用的幂等 Ready 切换入口。</summary>
    public bool SetLocalTurnReady(bool ready)
    {
        try
        {
            // 非战斗态或尚未登记战斗时禁止触发 Ready 屏障与看门狗
            if (_session.State != CoopSessionState.InBattle || !_battleRegisteredForCurrentScene)
            {
                SetLocalReadyInternal(false);
                return false;
            }

            SetLocalReadyInternal(ready);
            int turn = ResolveCurrentTurn();
            _session.SetTurnReady(_session.CurrentBattleId, turn, _localReady);
            CoopDiagnosticsProbe.Record("barrier", ready ? "turn_ready" : "turn_ready_cancel", new
            {
                turn,
                local_ready = _localReady,
            }, _session.CurrentBattleId, turn, _session.LatestEnemySnapshot?.Revision ?? 0);
            return _localReady;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] SetLocalTurnReady failed: {ex.Message}");
            return _localReady;
        }
    }

    private void SetLocalReadyInternal(bool ready)
    {
        if (ready && !_localReady)
        {
            _localReadyWaitStartMs = Environment.TickCount64;
            _lastWatchdogActionMs = long.MinValue;
        }
        else if (!ready)
        {
            _localReadyWaitStartMs = -1;
        }
        _localReady = ready;
    }

    private void SetWaitingEndTurn(bool waiting)
    {
        if (waiting && !_waitingEndTurnBarrier)
        {
            _endTurnWaitStartMs = Environment.TickCount64;
            _lastWatchdogActionMs = long.MinValue;
            _hostSlowWaitWarned = false;
        }
        else if (!waiting)
        {
            _endTurnWaitStartMs = -1;
        }
        _waitingEndTurnBarrier = waiting;
    }

    private void OnRunStartReceived(RunStartMessage msg)
    {
        try
        {
            SeedOverrideService.SetForcedSeed(msg.SessionSeed);

            // 新一局开始时清空上一局残留的战斗序号、缓存与屏障状态
            _deferredSceneActions.Clear();
            _localBattleSeq = 0;
            _currentActiveBattleId = 0;
            _pendingEnemyDelta = null;
            _enemyLogicalToPointer.Clear();
            _handledEnemyPhaseKeys.Clear();
            _enemyPhaseStateAdvancedKeys.Clear();
            _battleRegisteredForCurrentScene = false;
            SetLocalReadyInternal(false);
            SetWaitingEndTurn(false);
            _allowFinishTurnOnce = false;
            _allowNextTurnOnce = false;
            _lastEndTurnReportedTurn = -1;
            _localTurnEnded = false;
            _pendingNextTurnReleaseForTurn = -1;
            _pendingSelectResolutionForTurn = -1;
            _lastWatchdogActionMs = long.MinValue;
            ClearEnemyPhaseWaiting();
            _executingEnemyPhaseName = null;
            _executingEnemyPhaseTurn = 0;
            _executingEnemyPhaseBattleId = 0;
            _allowEnemyPhaseState = null;
            _lastEnemyPhaseWatchdogMs = long.MinValue;
            _lastHashResyncMs = long.MinValue;
            _lastModifierTurnsLogMs = long.MinValue;
            _pendingNextTurnCleanup = false;
            _pendingNextTurnCleanupSinceMs = 0;
            _receivedGiftCompressedHistory.Clear();
            _preGiftLocalPointers.Clear();
            _isLocalDowned = false;
            _teamDefeated = false;
            _victoryNotifiedBattleId = 0;
            EnqueueCleanupSupportState("new_run");

            // 实际开局由 CoopRunAdapter 按大厅各自角色调用 StartRunProgrammatically，此处只做战斗状态复位
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] OnRunStartReceived failed: {ex.Message}");
        }
    }

    private void OnBattleInitialized(BattleInitMessage msg)
    {
        try
        {
            if (msg != null && msg.BattleId > 0)
                _currentActiveBattleId = msg.BattleId;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] OnBattleInitialized failed: {ex.Message}");
        }
    }

    private void OnEnemiesSpawned(object? sender, EnemiesSpawnedEventArgs e)
    {
        try
        {
            if (e.IsApplyingRemote || SyncGuard.IsApplyingRemote) return;
            TryInitializeCurrentBattle(e.ActiveEnemies);
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] OnEnemiesSpawned failed: {ex.Message}");
        }
    }

    private void OnBattleStateChanged(object? sender, BattleStateChangeEventArgs e)
    {
        try
        {
            BattleSystem.TurnState next = e.NextState;

            // 本地执行完被授予的敌方阶段后，立即向 Host 上报 Done 解除下一位防御者等待
            if (!string.IsNullOrEmpty(_executingEnemyPhaseName) && IsEnemyPhaseExecutionFinished(_executingEnemyPhaseName!, next))
            {
                string finishedPhase = _executingEnemyPhaseName!;
                int finishedTurn = _executingEnemyPhaseTurn;
                int finishedBattleId = _executingEnemyPhaseBattleId;
                _executingEnemyPhaseName = null;
                _executingEnemyPhaseTurn = 0;
                _executingEnemyPhaseBattleId = 0;
                MarkEnemyPhaseHandled(finishedBattleId, finishedTurn, finishedPhase);
                MarkEnemyPhaseAdvanced(finishedBattleId, finishedTurn, finishedPhase);
                if (finishedBattleId > 0 && finishedTurn > 0)
                {
                    try { _session.ReportEnemyPhaseDone(finishedBattleId, finishedTurn, finishedPhase); }
                    catch (Exception ex) { MelonLogger.Warning($"[CoopBattleAdapter] ReportEnemyPhaseDone failed: {ex.Message}"); }
                }
            }

            // 战斗胜利进入胜利相关状态时 Host 幂等广播免费 1 HP 复活（每场战斗仅一次）
            if (next == BattleSystem.TurnState.DefeatedAllEnemies
                || next == BattleSystem.TurnState.WinBattle
                || next == BattleSystem.TurnState.SelectReward)
            {
                TryHostNotifyBattleVictory();
                TryCheckpoint("battle_victory");
            }

            if (next == BattleSystem.TurnState.WinBattle
                || next == BattleSystem.TurnState.DefeatedAllEnemies
                || next == BattleSystem.TurnState.LoseBattle
                || next == BattleSystem.TurnState.None)
            {
                ResetBattleSceneState();
            }
            else if (next == BattleSystem.TurnState.Intro || next == BattleSystem.TurnState.SelectDice)
            {
                // 两端进战斗存在延迟，EnemiesSpawned 可能早于或晚于状态切换，此处作为兜底补初始化
                TryInitializeCurrentBattle();

                // 早到的 SelectReady 放行在此时补触发；只在调用成功后才清标记，防止 UI 尚未就绪时永久丢失
                if (next == BattleSystem.TurnState.SelectDice
                    && _pendingSelectResolutionForTurn >= 0
                    && _pendingSelectResolutionForTurn == ResolveCurrentTurn())
                {
                    EnqueueSceneAction(() =>
                    {
                        try
                        {
                            if (TryInvokeFinishTurnResolution())
                                _pendingSelectResolutionForTurn = -1;
                        }
                        catch (Exception ex)
                        {
                            MelonLogger.Warning($"[CoopBattleAdapter] deferred select resolution failed: {ex.Message}");
                        }
                    });
                }
            }

            if (next == BattleSystem.TurnState.EnemyPhaseBeforePlayer || next == BattleSystem.TurnState.EnemyPhaseAfterPlayer)
            {
                int phaseBattle = ResolveCurrentBattleId();
                int phaseTurn = ResolveCurrentTurn();
                string phaseName = PhaseNameForState(next);
                if (_lastEnemyPhaseLoggedBattle != phaseBattle || _lastEnemyPhaseLoggedTurn != phaseTurn
                    || !string.Equals(_lastEnemyPhaseLoggedName, phaseName, StringComparison.Ordinal))
                {
                    _lastEnemyPhaseLoggedBattle = phaseBattle;
                    _lastEnemyPhaseLoggedTurn = phaseTurn;
                    _lastEnemyPhaseLoggedName = phaseName;
                    CoopDiagnosticsProbe.Record("combat", "enemy_phase_switch", new
                    {
                        phase = phaseName,
                        active_defender = _session.ActiveEnemyPhaseDefenderId,
                    }, phaseBattle, phaseTurn, _session.LatestEnemySnapshot?.Revision ?? 0);
                }
            }
            if (next == BattleSystem.TurnState.EndTurn)
                _localTurnEnded = true;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] OnBattleStateChanged failed: {ex.Message}");
        }
    }

    private void TryHostNotifyBattleVictory()
    {
        try
        {
            if (!_session.IsHost) return;
            if (_session.State != CoopSessionState.InBattle) return;
            int battleId = _currentActiveBattleId > 0 ? _currentActiveBattleId : _session.CurrentBattleId;
            if (battleId <= 0) return;
            if (_victoryNotifiedBattleId == battleId) return;
            _victoryNotifiedBattleId = battleId;
            _session.HostNotifyBattleVictory(battleId);
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] HostNotifyBattleVictory failed: {ex.Message}");
        }
    }

    private void OnBattleStateChanging(object? sender, BattleStateChangeEventArgs e)
    {
        try
        {
            if (_session.State != CoopSessionState.InBattle) return;
            // 断线后不再拦截 StartTurn，存活玩家可继续本地推进
            if (!_session.RemoteConnected) return;

            BattleSystem.TurnState next = e.NextState;
            if (next == BattleSystem.TurnState.EnemyPhaseBeforePlayer
                || next == BattleSystem.TurnState.EnemyPhaseAfterPlayer)
            {
                HandleEnemyPhaseChanging(e, next);
                return;
            }

            if (next != BattleSystem.TurnState.StartTurn) return;

            int currentTurn = ResolveCurrentTurn();

            // 释放消息早于 EndTurn 到达时，已记录放行回合，这里直接放行并清理状态
            if (_pendingNextTurnReleaseForTurn >= 0 && _pendingNextTurnReleaseForTurn == currentTurn)
            {
                _pendingNextTurnReleaseForTurn = -1;
                _localTurnEnded = false;
                SetWaitingEndTurn(false);
                SetLocalReadyInternal(false);
                return;
            }

            if (!_localTurnEnded || _allowNextTurnOnce) return;

            e.Cancel = true;
            SetWaitingEndTurn(true);
            // 倒地玩家已从活跃玩家集合排除，不再重复上报 EndTurn，只静待权威 NextTurnReleased 同步推进
            if (!_isLocalDowned && _lastEndTurnReportedTurn != currentTurn)
            {
                _lastEndTurnReportedTurn = currentTurn;
                _session.ReportTurnEnded(_session.CurrentBattleId, currentTurn, ComputeLocalHash());
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] OnBattleStateChanging failed: {ex.Message}");
        }
    }

    private void HandleEnemyPhaseChanging(BattleStateChangeEventArgs e, BattleSystem.TurnState next)
    {
        if (!_battleRegisteredForCurrentScene)
        {
            return;
        }

        if (_allowEnemyPhaseState == next)
        {
            _allowEnemyPhaseState = null;
            return;
        }

        string phaseName = PhaseNameForState(next);
        int battleId = ResolveCurrentBattleId();
        int turn = ResolveCurrentTurn();

        // 倒地玩家直接跳过敌方阶段，绝不挨打；由延迟动作推进到下一状态
        if (_isLocalDowned)
        {
            e.Cancel = true;
            if (!IsEnemyPhaseHandled(battleId, turn, phaseName))
            {
                MarkEnemyPhaseHandled(battleId, turn, phaseName);
                try
                {
                    _session.EnterEnemyPhase(battleId, turn, phaseName);
                    if (_session.ActiveEnemyPhaseDefenderId == _session.LocalPlayerId.Value
                        && string.Equals(_session.ActiveEnemyPhaseName, phaseName, StringComparison.Ordinal))
                    {
                        _session.ReportEnemyPhaseDone(battleId, turn, phaseName);
                    }
                }
                catch (Exception ex)
                {
                    MelonLogger.Warning($"[CoopBattleAdapter] downed EnterEnemyPhase failed: {ex.Message}");
                }
            }
            EnqueueAdvancePastEnemyPhase(battleId, turn, phaseName, next);
            return;
        }

        // 全部敌人已被反伤/其他效果清除时直接推进胜利状态，避免卡在空场
        if (_session.LatestEnemySnapshot?.AllEnemiesDefeated == true)
        {
            e.Cancel = true;
            EnqueueSceneAction(() =>
            {
                try
                {
                    BattleSystem? bs = SafeGameApi.FindBattleSystem();
                    if (bs == null) return;
                    if (!ShouldAdvanceToDefeatedAllEnemies(bs.CurrentTurnState)) return;
                    bs.ChangeState(BattleSystem.TurnState.DefeatedAllEnemies);
                }
                catch (Exception ex)
                {
                    MelonLogger.Warning($"[CoopBattleAdapter] advance DefeatedAllEnemies failed: {ex.Message}");
                }
            });
            return;
        }

        e.Cancel = true;
        bool isNewWait = _waitingEnemyPhaseName != phaseName
            || _waitingEnemyPhaseTurn != turn
            || _waitingEnemyPhaseBattleId != battleId
            || _enemyPhaseWaitStartMs < 0;
        if (isNewWait)
        {
            _waitingEnemyPhaseName = phaseName;
            _waitingEnemyPhaseTurn = turn;
            _waitingEnemyPhaseBattleId = battleId;
            _enemyPhaseWaitStartMs = Environment.TickCount64;
            _lastEnemyPhaseWatchdogMs = long.MinValue;
            _hostSlowWaitWarned = false;
        }
        try
        {
            _session.EnterEnemyPhase(battleId, turn, phaseName);
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] EnterEnemyPhase failed: {ex.Message}");
        }
    }

    private void OnEnemyPhaseTurnGranted(EnemyPhaseTurnGrantMessage grant)
    {
        try
        {
            if (grant == null) return;
            EnqueueSceneAction(() => ProcessEnemyPhaseGrant(grant));
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] OnEnemyPhaseTurnGranted failed: {ex.Message}");
        }
    }

    private void ProcessEnemyPhaseGrant(EnemyPhaseTurnGrantMessage grant)
    {
        try
        {
            if (_disposed) return;
            if (_session.State != CoopSessionState.InBattle) return;
            int currentBattleId = ResolveCurrentBattleId();
            if (grant.BattleId != currentBattleId) return;

            // 先把最新敌人状态刷回场景，保证后排看到前排反伤后的血量/死亡
            if (grant.Enemies != null && grant.Enemies.Count > 0)
            {
                bool allDefeated = grant.Enemies.All(en => en.IsDead);
                var delta = new EnemyStateDeltaMessage(
                    grant.BattleId,
                    grant.Revision,
                    new List<EnemyStateDto>(grant.Enemies),
                    allDefeated,
                    grant.StateHash ?? string.Empty);
                ApplyEnemyDeltaToScene(delta);
            }

            string phaseName = string.IsNullOrWhiteSpace(grant.PhaseName) ? string.Empty : grant.PhaseName.Trim();
            BattleSystem.TurnState targetState = StateForPhaseName(phaseName);
            if (targetState == BattleSystem.TurnState.None) return;

            int localId = _session.LocalPlayerId.Value;
            if (grant.ActiveDefenderPlayerId == localId && localId > 0)
            {
                ClearEnemyPhaseWaiting();
                if (_isLocalDowned || _teamDefeated || _session.DownedPlayerIds.Contains(localId))
                {
                    MarkEnemyPhaseHandled(grant.BattleId, grant.TurnNumber, phaseName);
                    try { _session.ReportEnemyPhaseDone(grant.BattleId, grant.TurnNumber, phaseName); }
                    catch (Exception ex) { MelonLogger.Warning($"[CoopBattleAdapter] downed ReportEnemyPhaseDone failed: {ex.Message}"); }
                    EnqueueAdvancePastEnemyPhase(grant.BattleId, grant.TurnNumber, phaseName, targetState);
                    return;
                }

                BattleSystem? bs = SafeGameApi.FindBattleSystem();
                if (bs == null)
                {
                    MarkEnemyPhaseHandled(grant.BattleId, grant.TurnNumber, phaseName);
                    try { _session.ReportEnemyPhaseDone(grant.BattleId, grant.TurnNumber, phaseName); }
                    catch { }
                    return;
                }

                _executingEnemyPhaseName = phaseName;
                _executingEnemyPhaseTurn = grant.TurnNumber;
                _executingEnemyPhaseBattleId = grant.BattleId;
                _allowEnemyPhaseState = targetState;
                try
                {
                    bs.ChangeState(targetState);
                }
                catch (Exception ex)
                {
                    _allowEnemyPhaseState = null;
                    _executingEnemyPhaseName = null;
                    _executingEnemyPhaseTurn = 0;
                    _executingEnemyPhaseBattleId = 0;
                    MarkEnemyPhaseHandled(grant.BattleId, grant.TurnNumber, phaseName);
                    MelonLogger.Warning($"[CoopBattleAdapter] local enemy phase ChangeState failed: {ex.Message}");
                    try { _session.ReportEnemyPhaseDone(grant.BattleId, grant.TurnNumber, phaseName); }
                    catch { }
                }
                return;
            }

            if (grant.ActiveDefenderPlayerId == 0)
            {
                ClearEnemyPhaseWaiting();
                bool allDefeated = _session.LatestEnemySnapshot?.AllEnemiesDefeated == true
                    || (grant.Enemies != null && grant.Enemies.Count > 0 && grant.Enemies.All(en => en.IsDead));

                BattleSystem? bs = SafeGameApi.FindBattleSystem();
                if (bs == null) return;

                if (allDefeated)
                {
                    MarkEnemyPhaseHandled(grant.BattleId, grant.TurnNumber, phaseName);
                    MarkEnemyPhaseAdvanced(grant.BattleId, grant.TurnNumber, phaseName);
                    if (ShouldAdvanceToDefeatedAllEnemies(bs.CurrentTurnState))
                    {
                        EnqueueSceneAction(() =>
                        {
                            try
                            {
                                BattleSystem? current = SafeGameApi.FindBattleSystem();
                                if (current == null) return;
                                if (!ShouldAdvanceToDefeatedAllEnemies(current.CurrentTurnState)) return;
                                current.ChangeState(BattleSystem.TurnState.DefeatedAllEnemies);
                            }
                            catch (Exception ex)
                            {
                                MelonLogger.Warning($"[CoopBattleAdapter] grant advance DefeatedAllEnemies failed: {ex.Message}");
                            }
                        });
                    }
                    return;
                }

                if (phaseName == "BeforePlayer" && HasReachedPreExecuteDice(bs.CurrentTurnState))
                {
                    MarkEnemyPhaseHandled(grant.BattleId, grant.TurnNumber, phaseName);
                    MarkEnemyPhaseAdvanced(grant.BattleId, grant.TurnNumber, phaseName);
                    return;
                }
                if (phaseName == "AfterPlayer" && HasReachedEndTurn(bs.CurrentTurnState))
                {
                    MarkEnemyPhaseHandled(grant.BattleId, grant.TurnNumber, phaseName);
                    MarkEnemyPhaseAdvanced(grant.BattleId, grant.TurnNumber, phaseName);
                    return;
                }

                MarkEnemyPhaseHandled(grant.BattleId, grant.TurnNumber, phaseName);
                EnqueueAdvancePastEnemyPhase(grant.BattleId, grant.TurnNumber, phaseName, targetState);
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] ProcessEnemyPhaseGrant failed: {ex.Message}");
        }
    }

    private void EnqueueAdvancePastEnemyPhase(int battleId, int turnNumber, string phaseName, BattleSystem.TurnState phaseState)
    {
        EnqueueSceneAction(() =>
        {
            try
            {
                if (_session.State != CoopSessionState.InBattle) return;
                if (IsEnemyPhaseAdvanced(battleId, turnNumber, phaseName)) return;
                BattleSystem? bs = SafeGameApi.FindBattleSystem();
                if (bs == null) return;

                if (phaseName == "BeforePlayer")
                {
                    MarkEnemyPhaseAdvanced(battleId, turnNumber, phaseName);
                    if (HasReachedPreExecuteDice(bs.CurrentTurnState)) return;
                    bs.ChangeState(BattleSystem.TurnState.PreExecuteDice);
                }
                else if (phaseName == "AfterPlayer")
                {
                    MarkEnemyPhaseAdvanced(battleId, turnNumber, phaseName);
                    if (HasReachedEndTurn(bs.CurrentTurnState)) return;
                    bs.ChangeState(BattleSystem.TurnState.EndTurn);
                }
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[CoopBattleAdapter] advance past enemy phase failed: {ex.Message}");
            }
        });
    }

    private void TryInitializeCurrentBattle(IReadOnlyList<Enemy>? fallbackEnemies = null)
    {
        if (_battleRegisteredForCurrentScene) return;

        List<Enemy> enemies;
        BattleSystem? bs = SafeGameApi.FindBattleSystem();
        if (bs != null)
        {
            enemies = SafeGameApi.GetActiveEnemies(bs);
        }
        else if (fallbackEnemies != null)
        {
            enemies = fallbackEnemies.Where(en => en != null).ToList();
        }
        else
        {
            return;
        }

        if (enemies.Count == 0) return;

        _battleRegisteredForCurrentScene = true;
        _localBattleSeq++;
        _handledEnemyPhaseKeys.Clear();
        _enemyPhaseStateAdvancedKeys.Clear();
        _victoryNotifiedBattleId = 0;
        _isLocalDowned = false;
        _teamDefeated = false;
        _executingEnemyPhaseName = null;
        _allowEnemyPhaseState = null;
        ClearEnemyPhaseWaiting();

        // 建立逻辑索引到原生指针的稳定映射，供后续伤害/死亡上报与快照写回使用
        _enemyLogicalToPointer.Clear();
        for (int i = 0; i < enemies.Count; i++)
        {
            Enemy enemy = enemies[i];
            if (enemy == null) continue;
            try
            {
                _enemyLogicalToPointer[i] = enemy.Pointer;
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[CoopBattleAdapter] cache enemy pointer {i} failed: {ex.Message}");
            }
        }

        if (_session.IsHost)
        {
            int battleId = _localBattleSeq;
            _currentActiveBattleId = battleId;
            var baseEnemies = new List<BaseEnemyInit>(enemies.Count);
            for (int i = 0; i < enemies.Count; i++)
            {
                Enemy enemy = enemies[i];
                int baseMaxHp = 1;
                int block = 0;
                string name = "Unknown";
                var modifiers = new List<ModifierStateDto>();
                try
                {
                    if (enemy != null)
                    {
                        baseMaxHp = Math.Max(1, enemy.MaxHealth);
                        block = Math.Max(0, enemy.CurrentBlock);
                        name = enemy.EnemyName.ToString();
                        foreach ((int type, int value, int turns) in SafeGameApi.ReadEnemyModifiers(enemy))
                        {
                            if (type <= 0 || value <= 0) continue;
                            modifiers.Add(new ModifierStateDto(type, value, turns));
                        }
                    }
                }
                catch (Exception ex)
                {
                    MelonLogger.Warning($"[CoopBattleAdapter] read enemy {i} failed: {ex.Message}");
                }
                baseEnemies.Add(new BaseEnemyInit(i, name, baseMaxHp, block, modifiers));
            }

            // Host 本地也会收到 EnemyStateUpdated 回调，从而把 N*n+1 血量应用到实体
            _session.HostInitializeBattle(battleId, 1, baseEnemies);
            if (_session.CurrentBattleId > 0) _currentActiveBattleId = _session.CurrentBattleId;
        }
        else if (_pendingEnemyDelta != null)
        {
            EnemyStateDeltaMessage pending = _pendingEnemyDelta;
            // Client 在敌人实体生成前可能已收到权威快照，此时在安全帧边界补刷缩放后的血量
            EnqueueSceneAction(() => ApplyEnemyDeltaToScene(pending));
        }
    }

    private void OnEnemyStateUpdated(EnemyStateDeltaMessage delta)
    {
        try
        {
            if (delta == null) return;
            _pendingEnemyDelta = delta;
            if (delta.BattleId > 0) _currentActiveBattleId = delta.BattleId;
            EnqueueSceneAction(() => ApplyEnemyDeltaToScene(delta));
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] OnEnemyStateUpdated failed: {ex.Message}");
        }
    }

    private void ApplyEnemyDeltaToScene(EnemyStateDeltaMessage delta)
    {
        if (delta == null) return;
        // 先缓存，供客户端敌人尚未生成时在 EnemiesSpawned/SelectDice 补刷
        _pendingEnemyDelta = delta;

        try
        {
            if (delta.BattleId > 0) _currentActiveBattleId = delta.BattleId;
            BattleSystem? bs = SafeGameApi.FindBattleSystem();
            if (bs == null) return;
            List<Enemy> enemies = SafeGameApi.GetActiveEnemies(bs);
            if (enemies.Count == 0) return;

            using (SyncGuard.ApplyingRemote())
            {
                foreach (EnemyStateDto dto in delta.Enemies)
                {
                    Enemy? enemy = ResolveEnemyByLogicalIndex(enemies, dto.Index);
                    if (enemy == null) continue;

                    var targetModifiers = new List<(int Type, int Value, int TurnsLeft)>();
                    if (dto.Modifiers != null)
                    {
                        foreach (ModifierStateDto modifier in dto.Modifiers)
                            targetModifiers.Add((modifier.ModifierType, modifier.Value, modifier.TurnsLeft));
                    }

                    if (dto.IsDead)
                    {
                        // 先走原生 Death 清理敌方站位与死亡连锁，再同步血量与格挡；
                        // 若先 SetEnemyHealth(0) 会让 enemy.IsDead 变真而跳过 Death，导致下一场战斗敌方站位未释放。
                        bool wasAlive = false;
                        try { wasAlive = !enemy.IsDead; } catch { wasAlive = false; }
                        if (wasAlive)
                            SafeGameApi.KillEnemyAuthoritatively(enemy);
                        SafeGameApi.SetEnemyHealth(enemy, dto.ScaledMaxHp, 0);
                        // 保留账本中的剩余格挡，保证死亡实体与权威快照哈希字段一致
                        SafeGameApi.SetEnemyBlock(enemy, dto.CurrentBlock);
                        SafeGameApi.SyncEnemyModifiers(enemy, targetModifiers);
                        // 显式释放敌方站位，保证连续多场战斗新敌人有槽位生成
                        if (wasAlive)
                            SafeGameApi.RemoveEnemyFromBattle(bs, enemy);
                    }
                    else
                    {
                        SafeGameApi.SetEnemyHealth(enemy, dto.ScaledMaxHp, dto.CurrentHp);
                        SafeGameApi.SetEnemyBlock(enemy, dto.CurrentBlock);
                        SafeGameApi.SyncEnemyModifiers(enemy, targetModifiers);
                    }
                }
            }

            // 任意阶段（含 SelectDice 期间 Flash 骰/药水/DebugKill）当权威判定全部敌人阵亡时，
            // 主动将仍停留在战斗进行态的本端 BattleSystem 推进到 DefeatedAllEnemies，防止客机卡死在空场。
            if (delta.AllEnemiesDefeated && ShouldAdvanceToDefeatedAllEnemies(bs.CurrentTurnState))
            {
                MelonLogger.Msg($"[CoopBattleAdapter] all enemies defeated (state={bs.CurrentTurnState}), advancing to DefeatedAllEnemies");
                EnqueueSceneAction(() =>
                {
                    try
                    {
                        BattleSystem? current = SafeGameApi.FindBattleSystem();
                        if (current == null) return;
                        if (!ShouldAdvanceToDefeatedAllEnemies(current.CurrentTurnState)) return;
                        current.ChangeState(BattleSystem.TurnState.DefeatedAllEnemies);
                    }
                    catch (Exception ex)
                    {
                        MelonLogger.Warning($"[CoopBattleAdapter] advance DefeatedAllEnemies failed: {ex.Message}");
                    }
                });
            }

            ValidateLocalHashAfterDelta(delta);
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] ApplyEnemyDeltaToScene failed: {ex.Message}");
        }
    }

    private void ValidateLocalHashAfterDelta(EnemyStateDeltaMessage delta)
    {
        if (string.IsNullOrWhiteSpace(delta.StateHash)) return;
        if (!_battleRegisteredForCurrentScene) return;
        List<EnemyStateDto>? localDtos = BuildLocalEnemyDtos(out int battleId);
        if (localDtos == null || localDtos.Count == 0) return;
        string localHash = EnemyLedger.ComputeCanonicalStateHash(battleId, localDtos);
        if (string.IsNullOrWhiteSpace(localHash)) return;
        if (string.Equals(localHash, delta.StateHash, StringComparison.OrdinalIgnoreCase)) return;
        // 账本当前不推进 Modifier TurnsLeft，纯回合数差异不应造成客户端无限重置失步
        if (AreEnemyStatesEquivalentIgnoringModifierTurns(localDtos, delta.Enemies))
        {
            long nowLog = Environment.TickCount64;
            if (_lastModifierTurnsLogMs == long.MinValue
                || nowLog - _lastModifierTurnsLogMs >= ModifierTurnsLogCooldownMs)
            {
                _lastModifierTurnsLogMs = nowLog;
                MelonLogger.Msg($"[CoopBattleAdapter] hash differs only by modifier turns local={localHash} authoritative={delta.StateHash}");
            }
            return;
        }

        long now = Environment.TickCount64;
        if (_lastHashResyncMs != long.MinValue
            && now - _lastHashResyncMs < (long)HashResyncCooldownMs)
            return;

        _lastHashResyncMs = now;
        MelonLogger.Warning($"[CoopBattleAdapter] state hash mismatch local={localHash} authoritative={delta.StateHash}, requesting resync");
        CoopDiagnosticsProbe.Record("combat", "hash_mismatch", new
        {
            local_hash = localHash,
            authoritative_hash = delta.StateHash,
            local_revision = _session.LatestEnemySnapshot?.Revision ?? 0,
            delta_revision = delta.Revision,
            battle_id = delta.BattleId,
            local_enemies = localDtos,
            authoritative_enemies = delta.Enemies,
        }, delta.BattleId, ResolveCurrentTurn(), delta.Revision);
        try { _session.RequestResync("hash_mismatch"); }
        catch (Exception ex) { MelonLogger.Warning($"[CoopBattleAdapter] hash_mismatch resync failed: {ex.Message}"); }
    }

    private static bool AreEnemyStatesEquivalentIgnoringModifierTurns(
        List<EnemyStateDto> local,
        List<EnemyStateDto>? authoritative)
    {
        if (authoritative == null || local.Count != authoritative.Count) return false;
        var localByIndex = new Dictionary<int, EnemyStateDto>();
        foreach (EnemyStateDto dto in local) localByIndex[dto.Index] = dto;

        foreach (EnemyStateDto auth in authoritative)
        {
            if (!localByIndex.TryGetValue(auth.Index, out EnemyStateDto? mine)) return false;
            if (mine.ScaledMaxHp != auth.ScaledMaxHp
                || mine.CurrentHp != auth.CurrentHp
                || mine.CurrentBlock != auth.CurrentBlock
                || mine.IsDead != auth.IsDead)
                return false;

            var mineMods = new List<(int Type, int Value)>();
            if (mine.Modifiers != null)
            {
                foreach (ModifierStateDto m in mine.Modifiers)
                {
                    if (m.Value > 0) mineMods.Add((m.ModifierType, m.Value));
                }
            }
            var authMods = new List<(int Type, int Value)>();
            if (auth.Modifiers != null)
            {
                foreach (ModifierStateDto m in auth.Modifiers)
                {
                    if (m.Value > 0) authMods.Add((m.ModifierType, m.Value));
                }
            }
            mineMods.Sort();
            authMods.Sort();
            if (mineMods.Count != authMods.Count) return false;
            for (int i = 0; i < mineMods.Count; i++)
            {
                if (mineMods[i] != authMods[i]) return false;
            }
        }
        return true;
    }

    private Enemy? ResolveEnemyByLogicalIndex(List<Enemy> enemies, int logicalIndex)
    {
        if (logicalIndex < 0) return null;

        // 只允许通过建战时登记的稳定指针定位敌人，绝不用列表下盲目覆盖其他槽位
        if (!_enemyLogicalToPointer.TryGetValue(logicalIndex, out IntPtr expectedPointer))
            return null;
        if (expectedPointer == IntPtr.Zero) return null;

        foreach (Enemy candidate in enemies)
        {
            if (candidate == null) continue;
            try
            {
                if (candidate.Pointer == expectedPointer)
                    return candidate;
            }
            catch
            {
                // 单个实体指针读取异常不影响继续扫描
            }
        }
        return null;
    }

    private int ResolveLogicalEnemyIndex(Enemy? enemy)
    {
        if (enemy == null) return -1;
        try
        {
            IntPtr pointer = enemy.Pointer;
            if (pointer == IntPtr.Zero) return -1;
            foreach (KeyValuePair<int, IntPtr> kv in _enemyLogicalToPointer)
            {
                if (kv.Value == pointer) return kv.Key;
            }
        }
        catch
        {
            // 指针读取异常时视为未登记敌人
        }
        return -1;
    }

    private bool HasRegisteredEnemyPointer(Enemy? enemy)
    {
        if (enemy == null) return false;
        try
        {
            IntPtr pointer = enemy.Pointer;
            if (pointer == IntPtr.Zero) return false;
            foreach (IntPtr registered in _enemyLogicalToPointer.Values)
            {
                if (registered == pointer) return true;
            }
        }
        catch
        {
            // 指针读取异常按未登记处理
        }
        return false;
    }

    private EnemyStateDto? FindAuthoritativeEnemy(int logicalIndex)
    {
        IReadOnlyList<EnemyStateDto>? enemies = _session.LatestEnemySnapshot?.Enemies;
        if (enemies == null) return null;
        foreach (EnemyStateDto dto in enemies)
        {
            if (dto.Index == logicalIndex) return dto;
        }
        return null;
    }

    private void OnEnemyDamaging(object? sender, EnemyDamageEventArgs e)
    {
        try
        {
            if (e.IsApplyingRemote || SyncGuard.IsApplyingRemote) return;
            // 断线后放行本地伤害，回到可正常打完本场战斗的单人兜底
            if (!_session.RemoteConnected) return;
            if (!_battleRegisteredForCurrentScene || _session.State != CoopSessionState.InBattle) return;
            if (e.Enemy == null || e.Hit == null) return;

            int logicalIndex = ResolveLogicalEnemyIndex(e.Enemy);
            // 未知敌人或尚未纳入账本时放行原版伤害，避免错杀或永久丢伤害
            if (logicalIndex < 0) return;

            Hit hit = e.Hit;
            int dmg = hit.DamageAmount > 0 ? hit.DamageAmount : hit.baseDamage;
            if (dmg <= 0 && !hit.forceKill) return;

            // 仅清零本次伤害，让原版协程安全空跑，绝不替换协程返回值
            e.SuppressLocalDamage = true;

            int turn = Math.Max(1, SafeGameApi.GetCurrentTurnNumber(SafeGameApi.FindBattleSystem()));
            var intent = new CombatEffectIntentMessage(
                _session.CurrentBattleId,
                turn,
                _session.LocalPlayerId.Value,
                logicalIndex,
                hit.forceKill ? CombatEffectKind.ForceKill : CombatEffectKind.Damage,
                dmg,
                hit.ignoreBlock,
                hit.forceKill);
            _session.SubmitCombatIntent(intent);
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] OnEnemyDamaging failed: {ex.Message}");
        }
    }

    private void OnEnemyDying(object? sender, EnemyDeathEventArgs e)
    {
        try
        {
            if (e.IsApplyingRemote || SyncGuard.IsApplyingRemote) return;
            // 断线后放行本地死亡，避免单人兜底时敌人无法死亡而卡死
            if (!_session.RemoteConnected) return;
            if (!_battleRegisteredForCurrentScene || _session.State != CoopSessionState.InBattle) return;

            if (!_session.IsHost)
            {
                // 客户端死亡必须等待 Host 权威快照经 SyncGuard.ApplyingRemote() 统一击杀
                e.Cancel = true;
                return;
            }

            int enemyIdx = ResolveLogicalEnemyIndex(e.Enemy);
            // 索引无效时放行本地死亡，绝不卡死战斗推进
            if (enemyIdx < 0) return;

            // Host 本地非伤害死亡也转入权威账本，经快照同步给两端
            e.Cancel = true;
            int turn = Math.Max(1, SafeGameApi.GetCurrentTurnNumber(SafeGameApi.FindBattleSystem()));
            var intent = new CombatEffectIntentMessage(
                _session.CurrentBattleId,
                turn,
                _session.LocalPlayerId.Value,
                enemyIdx,
                CombatEffectKind.ForceKill,
                0,
                true,
                true);
            _session.SubmitCombatIntent(intent);
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] OnEnemyDying failed: {ex.Message}");
        }
    }

    private void OnEnemyBlockChanged(object? sender, EnemyBlockChangedEventArgs e)
    {
        try
        {
            if (e.IsApplyingRemote || SyncGuard.IsApplyingRemote) return;
            if (!_battleRegisteredForCurrentScene || _session.State != CoopSessionState.InBattle || !_session.RemoteConnected) return;
            if (e.Enemy == null) return;

            int logicalIndex = ResolveLogicalEnemyIndex(e.Enemy);
            if (logicalIndex < 0) return;
            EnemyStateDto? authoritative = FindAuthoritativeEnemy(logicalIndex);
            if (authoritative == null) return;
            int newBlock = Math.Max(0, e.NewBlock);
            if (authoritative.CurrentBlock == newBlock) return;

            int turn = Math.Max(1, SafeGameApi.GetCurrentTurnNumber(SafeGameApi.FindBattleSystem()));
            var intent = new CombatEffectIntentMessage(
                _session.CurrentBattleId,
                turn,
                _session.LocalPlayerId.Value,
                logicalIndex,
                CombatEffectKind.SetBlock,
                newBlock,
                false,
                false);
            _session.SubmitCombatIntent(intent);
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] OnEnemyBlockChanged failed: {ex.Message}");
        }
    }

    private void OnEnemyModifierAdded(object? sender, EnemyModifierAddedEventArgs e)
    {
        try
        {
            if (e.IsApplyingRemote || SyncGuard.IsApplyingRemote) return;
            if (!_battleRegisteredForCurrentScene || _session.State != CoopSessionState.InBattle || !_session.RemoteConnected) return;
            if (e.Enemy == null || e.ModifierType <= 0) return;

            int logicalIndex = ResolveLogicalEnemyIndex(e.Enemy);
            if (logicalIndex < 0) return;

            // 直接上报游戏实体当前绝对层数，避免在 RTT 窗口内基于旧权威快照重算差量导致连续叠加翻倍
            int turn = Math.Max(1, SafeGameApi.GetCurrentTurnNumber(SafeGameApi.FindBattleSystem()));
            var intent = new CombatEffectIntentMessage(
                _session.CurrentBattleId,
                turn,
                _session.LocalPlayerId.Value,
                logicalIndex,
                CombatEffectKind.SetModifier,
                Math.Max(0, e.Value),
                false,
                false,
                e.ModifierType,
                Math.Max(0, e.TurnsLeft));
            _session.SubmitCombatIntent(intent);
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] OnEnemyModifierAdded failed: {ex.Message}");
        }
    }

    private void OnEnemyModifierRemoved(object? sender, EnemyModifierRemovedEventArgs e)
    {
        try
        {
            if (e.IsApplyingRemote || SyncGuard.IsApplyingRemote) return;
            if (!_battleRegisteredForCurrentScene || _session.State != CoopSessionState.InBattle || !_session.RemoteConnected) return;
            if (e.Enemy == null || e.ModifierType <= 0) return;

            int logicalIndex = ResolveLogicalEnemyIndex(e.Enemy);
            if (logicalIndex < 0) return;

            // 删除同样以绝对 0 层上报；Host 侧对无变化删除保持 Revision 不变，重复消息幂等且不产生抖动
            int turn = Math.Max(1, SafeGameApi.GetCurrentTurnNumber(SafeGameApi.FindBattleSystem()));
            var intent = new CombatEffectIntentMessage(
                _session.CurrentBattleId,
                turn,
                _session.LocalPlayerId.Value,
                logicalIndex,
                CombatEffectKind.SetModifier,
                0,
                false,
                false,
                e.ModifierType,
                0);
            _session.SubmitCombatIntent(intent);
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] OnEnemyModifierRemoved failed: {ex.Message}");
        }
    }

    private void OnEnemySpawned(object? sender, EnemySpawnedEventArgs e)
    {
        try
        {
            if (e.IsApplyingRemote || SyncGuard.IsApplyingRemote) return;
            if (_session.State != CoopSessionState.InBattle || !_battleRegisteredForCurrentScene) return;
            if (!_session.RemoteConnected) return;
            if (e.Enemy == null) return;

            // 已登记的敌人（含 SpawnSummon 与 SpawnEnemy 重复触发的同一实体）直接忽略
            if (HasRegisteredEnemyPointer(e.Enemy)) return;
            // Client 忽略本地原生召唤，等待 Host 下发的 EnemySummoned 事件在安全帧边界创建
            if (!_session.IsHost) return;

            Enemy enemy = e.Enemy;
            int baseMaxHp = 1;
            int block = 0;
            string name = "Unknown";
            IntPtr pointer = IntPtr.Zero;
            try
            {
                baseMaxHp = Math.Max(1, enemy.MaxHealth);
                block = Math.Max(0, enemy.CurrentBlock);
                name = enemy.EnemyName.ToString();
                pointer = enemy.Pointer;
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[CoopBattleAdapter] read spawned enemy failed: {ex.Message}");
            }

            int turn = Math.Max(1, SafeGameApi.GetCurrentTurnNumber(SafeGameApi.FindBattleSystem()));
            int battleId = ResolveCurrentBattleId();
            var beforeIndices = new HashSet<int>();
            IReadOnlyList<EnemyStateDto>? beforeEnemies = _session.LatestEnemySnapshot?.Enemies;
            if (beforeEnemies != null)
            {
                foreach (EnemyStateDto dto in beforeEnemies) beforeIndices.Add(dto.Index);
            }
            _session.HostSummonEnemy(battleId, turn, name, baseMaxHp, block);

            int assignedIndex = -1;
            IReadOnlyList<EnemyStateDto>? snapshotEnemies = _session.LatestEnemySnapshot?.Enemies;
            if (snapshotEnemies != null)
            {
                foreach (EnemyStateDto dto in snapshotEnemies)
                {
                    if (!beforeIndices.Contains(dto.Index))
                    {
                        assignedIndex = dto.Index;
                        break;
                    }
                }
            }
            if (assignedIndex < 0)
            {
                MelonLogger.Warning($"[CoopBattleAdapter] HostSummonEnemy did not assign a new logical index name={name}");
                return;
            }
            if (pointer != IntPtr.Zero)
                _enemyLogicalToPointer[assignedIndex] = pointer;
            MelonLogger.Msg($"[CoopBattleAdapter] host synced summon index={assignedIndex} name={name} hp={baseMaxHp}");
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] OnEnemySpawned failed: {ex.Message}");
        }
    }

    private void OnEnemySummoned(EnemySummonedMessage msg)
    {
        try
        {
            if (msg == null || _session.IsHost) return;
            EnqueueSceneAction(() => SpawnSummonedEnemyOnClient(msg));
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] OnEnemySummoned failed: {ex.Message}");
        }
    }

    private void SpawnSummonedEnemyOnClient(EnemySummonedMessage msg)
    {
        try
        {
            if (_disposed || _session.State != CoopSessionState.InBattle) return;
            BattleSystem? bs = SafeGameApi.FindBattleSystem();
            if (bs == null) return;

            // 若本地原生 Spawner 已经生成了同名未登记召唤物，直接接管该指针避免重复生成
            Enemy? enemy = FindUnregisteredEnemyByName(bs, msg.EnemyName);
            if (enemy == null)
                enemy = SafeGameApi.SpawnSummonEnemy(bs, msg.EnemyName, suppressEvents: true);
            if (enemy == null)
            {
                MelonLogger.Warning($"[CoopBattleAdapter] client SpawnSummonEnemy failed name={msg.EnemyName}");
                return;
            }

            try
            {
                IntPtr pointer = enemy.Pointer;
                if (pointer != IntPtr.Zero)
                    _enemyLogicalToPointer[msg.LogicalIndex] = pointer;
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[CoopBattleAdapter] cache summon pointer failed: {ex.Message}");
            }

            SafeGameApi.SetEnemyHealth(enemy, msg.ScaledMaxHp, msg.ScaledMaxHp);
            SafeGameApi.SetEnemyBlock(enemy, Math.Max(0, msg.CurrentBlock));
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] SpawnSummonedEnemyOnClient failed: {ex.Message}");
        }
    }

    private Enemy? FindUnregisteredEnemyByName(BattleSystem bs, string enemyName)
    {
        if (string.IsNullOrWhiteSpace(enemyName)) return null;
        try
        {
            foreach (Enemy enemy in SafeGameApi.GetActiveEnemies(bs))
            {
                if (enemy == null || HasRegisteredEnemyPointer(enemy)) continue;
                try
                {
                    if (string.Equals(enemy.EnemyName.ToString(), enemyName, StringComparison.OrdinalIgnoreCase))
                        return enemy;
                }
                catch
                {
                    // 单个实体名称读取异常不影响后续候选扫描
                }
            }
        }
        catch
        {
            // 扫描失败时回退到原生 SpawnSummonEnemy 创建
        }
        return null;
    }

    private void OnFinishTurnClicking(object? sender, FinishTurnClickEventArgs e)
    {
        try
        {
            if (e.IsApplyingRemote || SyncGuard.IsApplyingRemote) return;
            if (_allowFinishTurnOnce) return;
            if (!_battleRegisteredForCurrentScene || _session.State != CoopSessionState.InBattle) return;
            // 断线后不再拦截 FinishTurn，避免无对端应答时卡死按钮
            if (!_session.RemoteConnected) return;
            if (_session.LatestEnemySnapshot?.AllEnemiesDefeated == true) return;

            // 若本回合 SelectReady 屏障已释放，直接放行点击，防止二次点击卡死在 SelectDice
            int turn = ResolveCurrentTurn();
            if (_session.IsBarrierReleased(_session.CurrentBattleId, turn, TurnBarrierPhase.SelectReady))
            {
                SetLocalReadyInternal(false);
                return;
            }

            e.Cancel = true;
            SetLocalReadyInternal(!_localReady);
            _session.SetTurnReady(_session.CurrentBattleId, turn, _localReady);
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] OnFinishTurnClicking failed: {ex.Message}");
        }
    }

    private void OnTurnResolutionReleased(TurnBarrierReleaseMessage msg)
    {
        try
        {
            CoopDiagnosticsProbe.Record("barrier", "select_ready_release", new
            {
                next_turn = msg.NextTurnNumber,
                state_hash = msg.StateHash ?? string.Empty,
            }, msg.BattleId, msg.TurnNumber, msg.Revision);
            SetLocalReadyInternal(false);
            EnqueueSceneAction(() =>
            {
                try
                {
                    BattleSystem? bs = SafeGameApi.FindBattleSystem();
                    if (bs == null || bs.CurrentTurnState != BattleSystem.TurnState.SelectDice)
                    {
                        // 放行早于 SelectDice 时记录回合，等状态切入 SelectDice 时补触发
                        _pendingSelectResolutionForTurn = msg.TurnNumber;
                        return;
                    }

                    if (TryInvokeFinishTurnResolution())
                        _pendingSelectResolutionForTurn = -1;
                    else
                        _pendingSelectResolutionForTurn = msg.TurnNumber;
                }
                catch (Exception ex)
                {
                    _allowFinishTurnOnce = false;
                    MelonLogger.Warning($"[CoopBattleAdapter] deferred turn resolution failed: {ex.Message}");
                }
            });
        }
        catch (Exception ex)
        {
            _allowFinishTurnOnce = false;
            MelonLogger.Warning($"[CoopBattleAdapter] OnTurnResolutionReleased failed: {ex.Message}");
        }
    }

    private bool TryInvokeFinishTurnResolution()
    {
        BattleSystem? bs = SafeGameApi.FindBattleSystem();
        FinishTurnUI? ui = SafeGameApi.FindFinishTurnUI();
        if (ui == null)
        {
            MelonLogger.Warning("[CoopBattleAdapter] TryInvokeFinishTurnResolution: FinishTurnUI not found");
            return false;
        }

        // 仅在放行真实结算期间跳过 Ready 屏障拦截
        _allowFinishTurnOnce = true;
        try
        {
            ui.OnClickFinishTurnButton();
            BattleSystem.TurnState afterState = bs != null ? bs.CurrentTurnState : BattleSystem.TurnState.None;
            if (bs != null && afterState == BattleSystem.TurnState.SelectDice)
            {
                // 某些帧内 FinishTurnUI 内部冷却或按钮状态可能忽略点击，直接兜底推进到 PreExecuteDice
                MelonLogger.Warning("[CoopBattleAdapter] OnClickFinishTurnButton stayed in SelectDice, falling back to ChangeState(PreExecuteDice)");
                bs.ChangeState(BattleSystem.TurnState.PreExecuteDice);
                afterState = bs.CurrentTurnState;
            }
            MelonLogger.Msg($"[CoopBattleAdapter] TryInvokeFinishTurnResolution done afterState={afterState}");
            return afterState != BattleSystem.TurnState.SelectDice;
        }
        finally
        {
            _allowFinishTurnOnce = false;
        }
    }

    private void OnNextTurnReleased(TurnBarrierReleaseMessage msg)
    {
        try
        {
            EnqueueSceneAction(() => TryCheckpoint("next_turn"));
            // 先用权威快照强制对齐本端敌人，再放行下一回合；场景写回与状态推进延迟到帧边界
            List<EnemyStateDto> enemies = msg.Enemies ?? new List<EnemyStateDto>();
            bool allDefeated = enemies.Count > 0 && enemies.All(en => en.IsDead);
            var delta = new EnemyStateDeltaMessage(
                msg.BattleId,
                _session.LatestEnemySnapshot?.Revision ?? 0,
                new List<EnemyStateDto>(enemies),
                allDefeated,
                msg.StateHash ?? string.Empty);

            _localTurnEnded = false;
            SetWaitingEndTurn(false);
            SetLocalReadyInternal(false);
            _pendingNextTurnReleaseForTurn = -1;
            CoopDiagnosticsProbe.Record("barrier", "next_turn_release", new
            {
                next_turn = msg.NextTurnNumber,
                state_hash = msg.StateHash ?? string.Empty,
            }, msg.BattleId, msg.TurnNumber, _session.LatestEnemySnapshot?.Revision ?? 0);

            EnqueueSceneAction(() =>
            {
                try
                {
                    ApplyEnemyDeltaToScene(delta);
                    BattleSystem? bs = SafeGameApi.FindBattleSystem();
                    if (bs == null) return;

                    if (bs.CurrentTurnState == BattleSystem.TurnState.EndTurn)
                    {
                        _allowNextTurnOnce = true;
                        try
                        {
                            bs.ChangeState(BattleSystem.TurnState.StartTurn);
                        }
                        finally
                        {
                            _allowNextTurnOnce = false;
                        }
                    }
                    else
                    {
                        // 释放消息可能早于本端到达 EndTurn，记录回合号并在 ChangeState(StartTurn) 前缀直接放行
                        _pendingNextTurnReleaseForTurn = msg.TurnNumber;
                    }
                }
                catch (Exception ex)
                {
                    _allowNextTurnOnce = false;
                    MelonLogger.Warning($"[CoopBattleAdapter] deferred next turn release failed: {ex.Message}");
                }
            });
            // 真正进入下一回合 SelectDice 后由看门狗结算赠骰归属，避免早到释放时在 EndTurn 前误清理
            _pendingNextTurnCleanup = true;
            _pendingNextTurnCleanupSinceMs = Environment.TickCount64;
        }
        catch (Exception ex)
        {
            _allowNextTurnOnce = false;
            MelonLogger.Warning($"[CoopBattleAdapter] OnNextTurnReleased failed: {ex.Message}");
        }
    }

    private void OnPlayerDamaging(object? sender, PlayerDamagingEventArgs e)
    {
        try
        {
            if (e.IsApplyingRemote || SyncGuard.IsApplyingRemote) return;
            // 倒地观战期间彻底压制玩家伤害，避免重复触发死亡协程
            if (_isLocalDowned)
                e.SuppressLocalDamage = true;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] OnPlayerDamaging failed: {ex.Message}");
        }
    }

    private void OnPlayerDeathCompleting(object? sender, PlayerDeathCompletingEventArgs e)
    {
        try
        {
            if (e.IsApplyingRemote || SyncGuard.IsApplyingRemote) return;
            if (!CanConvertSoloDeathToDowned()) return;
            if (_isLocalDowned)
            {
                e.CancelDeath = true;
                EnqueueClampDownedHealth();
                return;
            }
            e.CancelDeath = true;
            EnterLocalDownedState();
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] OnPlayerDeathCompleting failed: {ex.Message}");
        }
    }

    private void OnBattleLoseEntering(object? sender, BattleLoseEnteringEventArgs e)
    {
        try
        {
            if (e.IsApplyingRemote || SyncGuard.IsApplyingRemote) return;
            if (!CanConvertSoloDeathToDowned()) return;
            if (_isLocalDowned)
            {
                e.Cancel = true;
                EnqueueClampDownedHealth();
                return;
            }
            e.Cancel = true;
            EnterLocalDownedState();
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] OnBattleLoseEntering failed: {ex.Message}");
        }
    }

    private bool CanConvertSoloDeathToDowned()
    {
        if (_session.State != CoopSessionState.InBattle) return false;
        if (!_battleRegisteredForCurrentScene || !_session.RemoteConnected) return false;
        if (_teamDefeated) return false;
        // 即使队友已倒地也先转为本地倒地并上报，由 Host 汇总全员倒地后广播 TeamDefeated 再进入 LoseBattle
        return true;
    }

    private bool IsEveryoneDowned()
    {
        try
        {
            int playerCount = _session.AttackOrder.Count;
            if (playerCount <= 0) playerCount = _session.Teammates.Count;
            if (playerCount <= 0) return false;
            return _session.DownedPlayerIds.Distinct().Count() >= playerCount;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>进入本地单人倒地观战状态（幂等）；血量保留 1 防原版判死，逻辑血量以 0 上报。</summary>
    private void EnterLocalDownedState()
    {
        if (_isLocalDowned)
        {
            EnqueueClampDownedHealth();
            return;
        }
        _isLocalDowned = true;
        ClearEnemyPhaseWaiting();
        int battleId = ResolveCurrentBattleId();
        int turn = ResolveCurrentTurn();
        // 上报倒地对端属于会话状态上行，立即发出以减少 Host 先 Grant 后再得知倒地的竞态窗口
        if (_session.State == CoopSessionState.InBattle)
        {
            try
            {
                int actualBattleId = battleId > 0 ? battleId : _session.CurrentBattleId;
                int actualTurn = turn > 0 ? turn : ResolveCurrentTurn();
                _session.ReportLocalPlayerDowned(actualBattleId, actualTurn);
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[CoopBattleAdapter] ReportLocalPlayerDowned failed: {ex.Message}");
            }
        }

        EnqueueSceneAction(() =>
        {
            try
            {
                if (!_isLocalDowned) return;
                BattleSystem? bs = SafeGameApi.FindBattleSystem();
                SafeGameApi.SetPlayerHealth(bs, 1);
                PublishLocalStatusNow();
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[CoopBattleAdapter] EnterLocalDownedState scene action failed: {ex.Message}");
            }
        });
    }

    private void EnqueueClampDownedHealth()
    {
        EnqueueSceneAction(() =>
        {
            try
            {
                if (!_isLocalDowned) return;
                BattleSystem? bs = SafeGameApi.FindBattleSystem();
                SafeGameApi.SetPlayerHealth(bs, 1);
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[CoopBattleAdapter] clamp downed health failed: {ex.Message}");
            }
        });
    }

    private void EnsureDownedHealthClamped()
    {
        if (!_isLocalDowned) return;
        try
        {
            BattleSystem? bs = SafeGameApi.FindBattleSystem();
            (int currentHp, int _, int __) = SafeGameApi.GetPlayerHealth(bs);
            if (currentHp != 1)
                SafeGameApi.SetPlayerHealth(bs, 1);
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] EnsureDownedHealthClamped failed: {ex.Message}");
        }
    }

    /// <summary>调试命令入口：战斗中安全触发本地倒地观战状态。</summary>
    public bool SimulateLocalDowned()
    {
        try
        {
            if (_session.State != CoopSessionState.InBattle) return false;
            EnterLocalDownedState();
            return _isLocalDowned;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] SimulateLocalDowned failed: {ex.Message}");
            return false;
        }
    }

    private void OnTeamDefeated(TeamDefeatedMessage msg)
    {
        try
        {
            _teamDefeated = true;
            ClearEnemyPhaseWaiting();
            _executingEnemyPhaseName = null;
            _allowEnemyPhaseState = null;
            EnqueueSceneAction(() =>
            {
                try
                {
                    if (_session.State != CoopSessionState.InBattle) return;
                    BattleSystem? bs = SafeGameApi.FindBattleSystem();
                    if (bs == null) return;
                    if (bs.CurrentTurnState == BattleSystem.TurnState.LoseBattle) return;
                    bs.ChangeState(BattleSystem.TurnState.LoseBattle);
                }
                catch (Exception ex)
                {
                    MelonLogger.Warning($"[CoopBattleAdapter] TeamDefeated EnterLoseBattle failed: {ex.Message}");
                }
            });
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] OnTeamDefeated failed: {ex.Message}");
        }
    }

    private void OnBattleVictoryReviveReceived(BattleVictoryReviveMessage msg)
    {
        try
        {
            if (msg == null) return;
            EnqueueSceneAction(() => ApplyBattleVictoryRevive(msg));
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] OnBattleVictoryReviveReceived failed: {ex.Message}");
        }
    }

    private void ApplyBattleVictoryRevive(BattleVictoryReviveMessage msg)
    {
        try
        {
            _teamDefeated = false;
            int localId = _session.LocalPlayerId.Value;
            if (msg.RevivedPlayerHp != null && msg.RevivedPlayerHp.TryGetValue(localId, out int revivedHp))
            {
                _isLocalDowned = false;
                BattleSystem? bs = SafeGameApi.FindBattleSystem();
                int targetHp = Math.Max(1, revivedHp);
                SafeGameApi.SetPlayerHealth(bs, targetHp);
                PublishLocalStatusNow();
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] ApplyBattleVictoryRevive failed: {ex.Message}");
        }
    }

    private void OnDonateHealthAppliedReceived(DonateHealthAppliedMessage msg)
    {
        try
        {
            if (msg == null) return;
            EnqueueSceneAction(() => ApplyDonateHealth(msg));
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] OnDonateHealthAppliedReceived failed: {ex.Message}");
        }
    }

    private void ApplyDonateHealth(DonateHealthAppliedMessage msg)
    {
        try
        {
            int localId = _session.LocalPlayerId.Value;
            int? newHp = null;
            if (msg.FromPlayerId == localId) newHp = msg.FromNewHp;
            if (msg.ToPlayerId == localId) newHp = msg.ToNewHp;
            if (!newHp.HasValue) return;

            BattleSystem? bs = SafeGameApi.FindBattleSystem();
            int targetHp = Math.Max(0, newHp.Value);
            SafeGameApi.SetPlayerHealth(bs, targetHp);
            (int hp, int maxHp, int _) = SafeGameApi.GetPlayerHealth(bs);
            _session.RegisterPlayerHealth(localId, Math.Max(0, hp), Math.Max(0, maxHp));
            PublishLocalStatusNow();
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] ApplyDonateHealth failed: {ex.Message}");
        }
    }

    private void PublishLocalStatusNow(bool includeBoardSnapshot = true)
    {
        try
        {
            int localId = _session.LocalPlayerId.Value;
            if (localId <= 0) return;
            BattleSystem? bs = SafeGameApi.FindBattleSystem();
            (int sceneHp, int maxHp, int block) = SafeGameApi.GetPlayerHealth(bs);
            bool downed = _isLocalDowned;
            int hp = downed ? 0 : Math.Max(0, sceneHp);
            int outBlock = downed ? 0 : Math.Max(0, block);
            int energy = 0;
            int handCount = 0;
            int boardCount = 0;
            List<BoardSlotSyncDto>? boardSlots = null;
            List<HandDiceSyncDto>? handDice = null;
            string boardVisualName = string.Empty;
            float boardViewportW = 0f;
            float boardViewportH = 0f;
            if (!downed && _session.State == CoopSessionState.InBattle)
            {
                try
                {
                    DiceManager? diceManager = DiceManager.Instance;
                    if (diceManager != null)
                    {
                        energy = diceManager.currentEnergy;
                        handCount = diceManager.diceInHand != null ? diceManager.diceInHand.DiceAmount : 0;
                        boardCount = diceManager.diceOnBoard != null ? diceManager.diceOnBoard.DiceAmount : 0;
                    }
                }
                catch (Exception ex)
                {
                    MelonLogger.Warning($"[CoopBattleAdapter] read DiceManager for status failed: {ex.Message}");
                }
                if (includeBoardSnapshot)
                {
                    try
                    {
                        List<BoardSlotSnapshot> boardFrames = SafeGameApi.ReadBoardSnapshot(bs, BuildGiftedSlotOwners());
                        List<HandDiceSnapshot> handFrames = SafeGameApi.ReadHandSnapshot(bs);
                        boardSlots = MapBoardSnapshots(boardFrames);
                        handDice = MapHandSnapshots(handFrames);
                        SafeGameApi.ReadBoardVisualInfo(out boardVisualName, out boardViewportW, out boardViewportH);
                        string sig = BuildBoardSnapshotSignature(boardSlots, handDice, energy, boardVisualName);
                        _lastBoardSnapshotHash = sig;
                        _lastBoardSnapshotCheckMs = Environment.TickCount64;
                    }
                    catch (Exception ex)
                    {
                        MelonLogger.Warning($"[CoopBattleAdapter] build board snapshot failed: {ex.Message}");
                    }
                }
            }

            _session.RegisterPlayerHealth(localId, hp, Math.Max(0, maxHp));
            _session.PublishLocalStatus(new TeammateStatusMessage(
                localId,
                hp,
                Math.Max(0, maxHp),
                outBlock,
                energy,
                handCount,
                boardCount,
                downed,
                _localReady,
                boardSlots,
                handDice,
                boardVisualName,
                boardViewportW,
                boardViewportH));
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] PublishLocalStatusNow failed: {ex.Message}");
        }
    }

    private Dictionary<IntPtr, int> BuildGiftedSlotOwners()
    {
        var map = new Dictionary<IntPtr, int>();
        foreach (KeyValuePair<string, ReceivedGiftEntry> pair in _receivedGiftedDice)
        {
            ReceivedGiftEntry entry = pair.Value;
            if (entry == null) continue;
            IntPtr slotPtr = IntPtr.Zero;
            try
            {
                if (entry.Go != null && entry.Go.Pointer != IntPtr.Zero && entry.Go.CurrentBoardSlot != null)
                    slotPtr = entry.Go.CurrentBoardSlot.Pointer;
            }
            catch { }
            if (slotPtr == IntPtr.Zero && entry.Slot != null) slotPtr = entry.Slot.Pointer;
            if (slotPtr != IntPtr.Zero)
                map[slotPtr] = entry.FromPlayerId;
        }
        return map;
    }

    private static List<BoardSlotSyncDto> MapBoardSnapshots(List<BoardSlotSnapshot>? source)
    {
        var result = new List<BoardSlotSyncDto>();
        if (source == null) return result;
        foreach (BoardSlotSnapshot s in source)
        {
            if (s == null) continue;
            result.Add(new BoardSlotSyncDto(
                s.X, s.Y, s.Active, s.Locked, s.Occupied, s.CompressedDice, s.DiceType,
                s.FaceIndex, s.FaceValue, s.EffectiveValue,
                s.Properties != null ? new List<string>(s.Properties) : null,
                s.FromPlayerId, s.VisualX, s.VisualY, s.HasVisualPos, s.VisualWidth, s.VisualHeight));
        }
        return result;
    }

    private static List<HandDiceSyncDto> MapHandSnapshots(List<HandDiceSnapshot>? source)
    {
        var result = new List<HandDiceSyncDto>();
        if (source == null) return result;
        foreach (HandDiceSnapshot h in source)
        {
            if (h == null) continue;
            result.Add(new HandDiceSyncDto(
                h.HandIndex, h.CompressedDice, h.DiceType, h.FaceIndex, h.FaceValue, h.EnergyCost,
                h.Properties != null ? new List<string>(h.Properties) : null));
        }
        return result;
    }

    private static string BuildBoardSnapshotSignature(List<BoardSlotSyncDto>? slots, List<HandDiceSyncDto>? hand, int energy, string? boardVisualName = null)
    {
        int hash = 17;
        unchecked
        {
            hash = hash * 31 + energy;
            hash = hash * 31 + (boardVisualName ?? string.Empty).GetHashCode(StringComparison.Ordinal);
            if (slots != null)
            {
                foreach (BoardSlotSyncDto s in slots)
                {
                    if (s == null) continue;
                    hash = hash * 31 + s.X;
                    hash = hash * 31 + s.Y;
                    hash = hash * 31 + (s.Active ? 1 : 0);
                    hash = hash * 31 + (s.Locked ? 1 : 0);
                    hash = hash * 31 + (s.Occupied ? 1 : 0);
                    hash = hash * 31 + s.FaceIndex;
                    hash = hash * 31 + s.FaceValue;
                    hash = hash * 31 + s.EffectiveValue;
                    hash = hash * 31 + s.FromPlayerId;
                    hash = hash * 31 + (s.HasVisualPos ? 1 : 0);
                    hash = hash * 31 + s.VisualX.GetHashCode();
                    hash = hash * 31 + s.VisualY.GetHashCode();
                    hash = hash * 31 + s.VisualWidth.GetHashCode();
                    hash = hash * 31 + s.VisualHeight.GetHashCode();
                    hash = hash * 31 + (s.CompressedDice ?? string.Empty).GetHashCode(StringComparison.Ordinal);
                    hash = hash * 31 + (s.DiceType ?? string.Empty).GetHashCode(StringComparison.Ordinal);
                }
            }
            if (hand != null)
            {
                foreach (HandDiceSyncDto h in hand)
                {
                    if (h == null) continue;
                    hash = hash * 31 + h.HandIndex;
                    hash = hash * 31 + h.FaceIndex;
                    hash = hash * 31 + h.FaceValue;
                    hash = hash * 31 + h.EnergyCost;
                    hash = hash * 31 + (h.CompressedDice ?? string.Empty).GetHashCode(StringComparison.Ordinal);
                    hash = hash * 31 + (h.DiceType ?? string.Empty).GetHashCode(StringComparison.Ordinal);
                }
            }
        }
        return hash.ToString("X8", CultureInfo.InvariantCulture);
    }

    private void CheckBoardSnapshotPush()
    {
        if (_session.State != CoopSessionState.InBattle) return;
        long now = Environment.TickCount64;
        if (_lastBoardSnapshotCheckMs != 0 && now - _lastBoardSnapshotCheckMs < BoardSnapshotPushIntervalMs) return;
        _lastBoardSnapshotCheckMs = now;
        try
        {
            BattleSystem? bs = SafeGameApi.FindBattleSystem();
            if (bs == null) return;
            List<BoardSlotSnapshot> boardFrames = SafeGameApi.ReadBoardSnapshot(bs, BuildGiftedSlotOwners());
            List<HandDiceSnapshot> handFrames = SafeGameApi.ReadHandSnapshot(bs);
            List<BoardSlotSyncDto> slots = MapBoardSnapshots(boardFrames);
            List<HandDiceSyncDto> hand = MapHandSnapshots(handFrames);
            SafeGameApi.ReadBoardVisualInfo(out string boardVisualName, out _, out _);
            int energy = 0;
            try { DiceManager? dm = DiceManager.Instance; if (dm != null) energy = dm.currentEnergy; } catch { }
            string sig = BuildBoardSnapshotSignature(slots, hand, energy, boardVisualName);
            if (string.Equals(sig, _lastBoardSnapshotHash, StringComparison.Ordinal)) return;
            PublishLocalStatusNow(includeBoardSnapshot: true);
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] CheckBoardSnapshotPush failed: {ex.Message}");
        }
    }

    public Dictionary<string, object?> GetGiftLifecycleStats()
    {
        return new Dictionary<string, object?>
        {
            ["sent_to_discard"] = _giftSentToDiscardCount,
            ["refunded_to_hand"] = _giftRefundedToHandCount,
            ["returned_out_of_board"] = _giftReturnedOutOfBoardCount,
            ["overwritten_by_receiver"] = _giftOverwrittenByReceiverCount,
            ["moved_on_board"] = _giftMovedOnBoardCount,
            ["received_purged"] = _receivedGiftPurgedCount,
            ["last_returned_pile"] = _lastReturnedGiftPile,
        };
    }

    /// <summary>
    /// 看门狗由 CoopRuntimeController 每帧驱动：屏障等待超时自动重发并请求 resync，
    /// 敌方阶段等待超时自动 resync，同时修复全灭敌人后仍停留在 SelectDice 的空场卡死。
    /// </summary>
    public void UpdateWatchdog()
    {
        if (_disposed) return;
        try
        {
            if (_isLocalDowned) EnsureDownedHealthClamped();
            CheckPendingSelectResolution();
            CheckAllEnemiesDefeatedWhileSelectDice();
            CheckEnemyPhaseWatchdog();
            CheckHostSlowWaitWarning();
            ProcessPendingNextTurnCleanup();
            CheckBoardSnapshotPush();
            CheckReceivedGiftInHandGuard();

            long waitStart = -1;
            if (_localReady && _localReadyWaitStartMs >= 0)
                waitStart = _localReadyWaitStartMs;
            if (_waitingEndTurnBarrier && _endTurnWaitStartMs >= 0
                && (waitStart < 0 || _endTurnWaitStartMs < waitStart))
                waitStart = _endTurnWaitStartMs;
            if (waitStart < 0)
            {
                _barrierWait8sLogged = false;
                return;
            }

            long now = Environment.TickCount64;
            double waitedSec = (now - waitStart) / 1000.0;
            if (waitedSec >= 8.0 && !_barrierWait8sLogged)
            {
                _barrierWait8sLogged = true;
                CoopDiagnosticsProbe.Record("barrier", "wait_8s", new
                {
                    wait_sec = Math.Round(waitedSec, 2),
                    local_ready = _localReady,
                    waiting_end_turn = _waitingEndTurnBarrier,
                    waiting_enemy_phase = _waitingEnemyPhaseName ?? string.Empty,
                    remote_connected = _session.RemoteConnected,
                    remote_players = _session.Teammates.Keys.ToArray(),
                    state_hash = ComputeLocalHash(),
                    authoritative_hash = _session.LatestEnemySnapshot?.StateHash ?? string.Empty,
                    revision = _session.LatestEnemySnapshot?.Revision ?? 0,
                }, _session.CurrentBattleId, ResolveCurrentTurn(), _session.LatestEnemySnapshot?.Revision ?? 0);
            }
            if (waitedSec < BarrierWatchdogDelaySeconds) return;
            if (_lastWatchdogActionMs != long.MinValue
                && (now - _lastWatchdogActionMs) / 1000.0 < BarrierWatchdogIntervalSeconds)
                return;

            _lastWatchdogActionMs = now;
            MelonLogger.Warning($"[CoopBattleAdapter][WATCHDOG] barrier wait {waitedSec:F1}s, resending state and requesting resync");
            _session.ResendPendingBarrierState();
            _session.RequestResync("watchdog");
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] UpdateWatchdog failed: {ex.Message}");
        }
    }

    private void CheckEnemyPhaseWatchdog()
    {
        if (string.IsNullOrEmpty(_waitingEnemyPhaseName) || _enemyPhaseWaitStartMs < 0) return;
        long now = Environment.TickCount64;
        double waitedSec = (now - _enemyPhaseWaitStartMs) / 1000.0;
        if (waitedSec < EnemyPhaseWatchdogDelaySeconds) return;
        if (_lastEnemyPhaseWatchdogMs != long.MinValue
            && (now - _lastEnemyPhaseWatchdogMs) / 1000.0 < EnemyPhaseWatchdogIntervalSeconds)
            return;

        _lastEnemyPhaseWatchdogMs = now;
        MelonLogger.Warning($"[CoopBattleAdapter][WATCHDOG] enemy phase wait {waitedSec:F1}s phase={_waitingEnemyPhaseName}, requesting resync");
        _session.RequestResync("enemy_phase_watchdog");
    }

    private void CheckHostSlowWaitWarning()
    {
        if (!_session.IsHost) return;
        long start = -1;
        if (_waitingEndTurnBarrier && _endTurnWaitStartMs >= 0)
            start = _endTurnWaitStartMs;
        if (!string.IsNullOrEmpty(_waitingEnemyPhaseName) && _enemyPhaseWaitStartMs >= 0
            && (start < 0 || _enemyPhaseWaitStartMs < start))
            start = _enemyPhaseWaitStartMs;
        if (start < 0)
        {
            _hostSlowWaitWarned = false;
            return;
        }
        if (_hostSlowWaitWarned) return;
        if ((Environment.TickCount64 - start) / 1000.0 < HostSlowWaitWarnSeconds) return;

        _hostSlowWaitWarned = true;
        MelonLogger.Warning("[CoopBattleAdapter][WATCHDOG] host waiting EndTurn/EnemyPhase over 12s, check peer state");
    }

    private void ProcessPendingNextTurnCleanup()
    {
        if (!_pendingNextTurnCleanup) return;
        try
        {
            BattleSystem? bs = SafeGameApi.FindBattleSystem();
            if (bs == null) return;
            BattleSystem.TurnState state = bs.CurrentTurnState;
            bool reached = state == BattleSystem.TurnState.SelectDice || state == BattleSystem.TurnState.StartTurn;
            bool timedFallback = _pendingNextTurnCleanupSinceMs > 0
                && Environment.TickCount64 - _pendingNextTurnCleanupSinceMs > 4000
                && state != BattleSystem.TurnState.EndTurn;
            if (!reached && !timedFallback) return;
            _pendingNextTurnCleanup = false;
            _pendingNextTurnCleanupSinceMs = 0;
            EnqueueCleanupSupportState("next_turn");
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] ProcessPendingNextTurnCleanup failed: {ex.Message}");
        }
    }

    /// <summary>手动逃生阀：请求 Host 重发权威状态，并将当前快照补刷到场景。</summary>
    public void ForceResync()
    {
        try
        {
            _session.RequestResync("manual_ui");
            EnemyStateDeltaMessage? snapshot = _session.LatestEnemySnapshot;
            if (snapshot != null)
                ApplyEnemyDeltaToScene(snapshot);
            MelonLogger.Msg("[CoopBattleAdapter][ESCAPE] ForceResync applied latest authoritative snapshot");
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] ForceResync failed: {ex.Message}");
        }
    }

    /// <summary>解除本地 FinishTurn/StartTurn/敌方阶段拦截；若卡在 EndTurn 则安全放行到 StartTurn。</summary>
    public void ForceUnlockLocalBarriers(string reason)
    {
        try
        {
            SetLocalReadyInternal(false);
            SetWaitingEndTurn(false);
            ClearEnemyPhaseWaiting();
            _allowEnemyPhaseState = null;
            _executingEnemyPhaseName = null;
            _executingEnemyPhaseTurn = 0;
            _executingEnemyPhaseBattleId = 0;
            _allowFinishTurnOnce = false;
            _localTurnEnded = false;
            _lastEndTurnReportedTurn = -1;
            _pendingNextTurnReleaseForTurn = -1;
            _pendingSelectResolutionForTurn = -1;
            _lastWatchdogActionMs = long.MinValue;
            _lastEnemyPhaseWatchdogMs = long.MinValue;
            MelonLogger.Warning($"[CoopBattleAdapter][ESCAPE] ForceUnlockLocalBarriers reason={reason}");

            BattleSystem? bs = SafeGameApi.FindBattleSystem();
            if (bs != null && bs.CurrentTurnState == BattleSystem.TurnState.EndTurn)
            {
                _allowNextTurnOnce = true;
                try
                {
                    bs.ChangeState(BattleSystem.TurnState.StartTurn);
                }
                finally
                {
                    _allowNextTurnOnce = false;
                }
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] ForceUnlockLocalBarriers failed: {ex.Message}");
        }
    }

    /// <summary>战斗结束返回地图或进入战后奖励时清理上一战场景映射与屏障瞬态，供多战循环零污染复用。</summary>
    public void OnReturnedToMap()
    {
        try
        {
            if (_disposed) return;
            ResetBattleSceneState();
            _currentActiveBattleId = 0;
            _pendingEnemyDelta = null;
            _isLocalDowned = false;
            _teamDefeated = false;
            _victoryNotifiedBattleId = 0;
            MelonLogger.Msg("[CoopBattleAdapter] returned to map, battle state reset");
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] OnReturnedToMap failed: {ex.Message}");
        }
    }

    private void CheckPendingSelectResolution()
    {
        if (_pendingSelectResolutionForTurn < 0) return;
        if (_session.State != CoopSessionState.InBattle) return;
        BattleSystem? bs = SafeGameApi.FindBattleSystem();
        if (bs == null || bs.CurrentTurnState != BattleSystem.TurnState.SelectDice) return;
        if (_pendingSelectResolutionForTurn != ResolveCurrentTurn()) return;
        if (TryInvokeFinishTurnResolution())
            _pendingSelectResolutionForTurn = -1;
    }

    private void CheckAllEnemiesDefeatedWhileSelectDice()
    {
        if (_session.State != CoopSessionState.InBattle) return;
        if (_session.LatestEnemySnapshot?.AllEnemiesDefeated != true) return;

        BattleSystem? bs = SafeGameApi.FindBattleSystem();
        if (bs == null || bs.CurrentTurnState != BattleSystem.TurnState.SelectDice) return;

        List<Enemy> enemies = SafeGameApi.GetActiveEnemies(bs);
        if (enemies.Count == 0) return;
        if (!enemies.All(e => e.IsDead)) return;

        MelonLogger.Warning("[CoopBattleAdapter][WATCHDOG] all enemies dead in SelectDice, advancing to DefeatedAllEnemies");
        EnqueueSceneAction(() =>
        {
            try
            {
                BattleSystem? current = SafeGameApi.FindBattleSystem();
                if (current == null || current.CurrentTurnState != BattleSystem.TurnState.SelectDice) return;
                current.ChangeState(BattleSystem.TurnState.DefeatedAllEnemies);
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[CoopBattleAdapter] watchdog DefeatedAllEnemies failed: {ex.Message}");
            }
        });
    }

    private void OnPeerDisconnected(string reason)
    {
        try
        {
            _peerDisconnectedNotice = "Peer disconnected - barriers unlocked";
            ForceUnlockLocalBarriers($"peer_disconnected:{reason}");
            // 队友断线后退出单人兜底限制，避免永久锁在倒地 HP=1 与团灭态。
            _isLocalDowned = false;
            _teamDefeated = false;
            _victoryNotifiedBattleId = 0;
            EnqueueCleanupSupportState("peer_disconnected");
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] OnPeerDisconnected failed: {ex.Message}");
        }
    }

    private void OnPotionClicking(object? sender, PotionClickEventArgs e)
    {
        try
        {
            if (e.IsApplyingRemote || SyncGuard.IsApplyingRemote) return;
            if (_session.State != CoopSessionState.InBattle) return;
            if (!IsInSelectDicePhase()) return;
            bool shift = false;
            try { shift = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift); }
            catch { }
            if (!shift) return;
            ActivePotion? potion = e.ActivePotion;
            if (potion == null || potion.Pointer == IntPtr.Zero) return;
            int potionIndex = ResolvePotionIndexByPointer(potion);
            if (potionIndex < 0) return;
            if (!TrySendSupportPotion(potionIndex, null, out string _, out string message))
            {
                MelonLogger.Warning($"[CoopBattleAdapter] Shift+click support potion rejected: {message}");
                return;
            }
            // 已转为跨玩家支援，取消原生自用逻辑
            e.Cancel = true;
            MelonLogger.Msg($"[CoopBattleAdapter] Shift+click support potion index={potionIndex} sent to teammate");
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] OnPotionClicking failed: {ex.Message}");
        }
    }

    private static int ResolvePotionIndexByPointer(ActivePotion potion)
    {
        try
        {
            Runestones? runes = Runestones.Instance;
            if (runes == null) return -1;
            var list = runes.CurrentRunestones;
            if (list == null) return -1;
            for (int i = 0; i < list.Count; i++)
            {
                ActivePotion? item = list[i];
                if (item != null && item.Pointer == potion.Pointer) return i;
            }
        }
        catch { }
        return -1;
    }

    private void TryCheckpoint(string reason)
    {
        try
        {
            if (!ProfileAndComplianceService.IsIsolationEnabled) return;
            if (!SafeGameApi.TrySaveCoopActiveRun(out string error))
            {
                if (!string.IsNullOrWhiteSpace(error))
                    MelonLogger.Warning($"[CoopBattleAdapter] checkpoint save failed reason={reason}: {error}");
                return;
            }
            MelonLogger.Msg($"[CoopBattleAdapter] checkpoint saved reason={reason}");
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] TryCheckpoint failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Client 重连进入同一场战斗后，在 ApplyingRemote 作用域下对齐权威敌人快照、
    /// 倒地/Ready/受击顺序状态与本地玩家最后已知 HP，并返回用于 RejoinComplete 的摘要。
    /// </summary>
    public bool TryApplyRejoinBattleSnapshot(
        RunRejoinSnapshotMessage snapshot,
        out int battleId,
        out long revision,
        out string stateHash)
    {
        battleId = 0;
        revision = 0;
        stateHash = string.Empty;
        if (snapshot?.ActiveBattle == null) return false;
        BattleRejoinSnapshot battle = snapshot.ActiveBattle;
        try
        {
            BattleSystem? bs = SafeGameApi.FindBattleSystem();
            if (bs == null) return false;
            List<Enemy> sceneEnemies = SafeGameApi.GetActiveEnemies(bs);
            if (sceneEnemies.Count == 0) return false;
            List<EnemySnapshotDto> sortedSnapshot = (battle.Enemies ?? new List<EnemySnapshotDto>())
                .OrderBy(e => e.Index)
                .ToList();

            // 按名称 + 存活态匹配场景敌人到快照逻辑索引，不假设场景数组位置与索引一一对应
            // （客户端正常流程会移除已死亡敌人导致列表压缩）。
            var mapping = new Dictionary<int, IntPtr>();
            var usedPointers = new HashSet<IntPtr>();
            foreach (EnemySnapshotDto dto in sortedSnapshot)
            {
                Enemy? match = null;
                foreach (Enemy candidate in sceneEnemies)
                {
                    if (candidate == null) continue;
                    IntPtr ptr = IntPtr.Zero;
                    try { ptr = candidate.Pointer; } catch { }
                    if (ptr == IntPtr.Zero || usedPointers.Contains(ptr)) continue;
                    bool candidateDead = false;
                    try { candidateDead = candidate.IsDead; } catch { }
                    if (candidateDead != dto.IsDead) continue;
                    string candidateName = string.Empty;
                    try { candidateName = candidate.EnemyName.ToString(); } catch { }
                    if (!string.IsNullOrEmpty(dto.Name)
                        && !string.Equals(candidateName, dto.Name, StringComparison.OrdinalIgnoreCase))
                        continue;
                    match = candidate;
                    break;
                }
                if (match == null)
                {
                    if (dto.IsDead) continue;
                    MelonLogger.Warning($"[CoopBattleAdapter] rejoin missing live enemy index={dto.Index} name={dto.Name} scene={sceneEnemies.Count}");
                    return false;
                }
                IntPtr matchedPtr = IntPtr.Zero;
                try { matchedPtr = match.Pointer; } catch { }
                if (matchedPtr == IntPtr.Zero) return false;
                mapping[dto.Index] = matchedPtr;
                usedPointers.Add(matchedPtr);
            }
            foreach (Enemy sceneEnemy in sceneEnemies)
            {
                if (sceneEnemy == null) continue;
                IntPtr ptr = IntPtr.Zero;
                try { ptr = sceneEnemy.Pointer; } catch { }
                if (ptr != IntPtr.Zero && !usedPointers.Contains(ptr))
                {
                    MelonLogger.Warning("[CoopBattleAdapter] rejoin scene has extra enemy not present in snapshot");
                    return false;
                }
            }

            using (SyncGuard.ApplyingRemote())
            {
                _currentActiveBattleId = battle.BattleId;
                _battleRegisteredForCurrentScene = true;
                _pendingEnemyDelta = _session.LatestEnemySnapshot;
                _handledEnemyPhaseKeys.Clear();
                _enemyPhaseStateAdvancedKeys.Clear();
                SetLocalReadyInternal(false);
                SetWaitingEndTurn(false);
                ClearEnemyPhaseWaiting();
                _allowEnemyPhaseState = null;
                _executingEnemyPhaseName = null;
                _executingEnemyPhaseTurn = 0;
                _executingEnemyPhaseBattleId = 0;
                _allowFinishTurnOnce = false;
                _allowNextTurnOnce = false;
                _pendingNextTurnCleanup = false;
                _pendingNextTurnCleanupSinceMs = 0;
                _lastEndTurnReportedTurn = -1;
                _localTurnEnded = false;
                _pendingNextTurnReleaseForTurn = -1;
                _pendingSelectResolutionForTurn = -1;
                _lastWatchdogActionMs = long.MinValue;
                _lastEnemyPhaseWatchdogMs = long.MinValue;
                _victoryNotifiedBattleId = 0;
                _teamDefeated = false;

                _enemyLogicalToPointer.Clear();
                foreach (KeyValuePair<int, IntPtr> pair in mapping)
                    _enemyLogicalToPointer[pair.Key] = pair.Value;

                foreach (EnemySnapshotDto dto in sortedSnapshot)
                {
                    Enemy? enemy = ResolveEnemyByLogicalIndex(sceneEnemies, dto.Index);
                    if (enemy == null)
                    {
                        if (dto.IsDead) continue;
                        MelonLogger.Warning($"[CoopBattleAdapter] rejoin cannot map live enemy index={dto.Index}");
                        return false;
                    }
                    var targetModifiers = new List<(int Type, int Value, int TurnsLeft)>();
                    if (dto.Modifiers != null)
                    {
                        foreach (ModifierStateDto modifier in dto.Modifiers)
                            targetModifiers.Add((modifier.ModifierType, modifier.Value, modifier.TurnsLeft));
                    }
                    if (dto.IsDead)
                    {
                        bool wasAlive = false;
                        try { wasAlive = !enemy.IsDead; } catch { }
                        if (wasAlive) SafeGameApi.KillEnemyAuthoritatively(enemy);
                        SafeGameApi.SetEnemyHealth(enemy, dto.ScaledMaxHp, 0);
                        SafeGameApi.SetEnemyBlock(enemy, dto.CurrentBlock);
                        SafeGameApi.SyncEnemyModifiers(enemy, targetModifiers);
                        if (wasAlive) SafeGameApi.RemoveEnemyFromBattle(bs, enemy);
                    }
                    else
                    {
                        SafeGameApi.SetEnemyHealth(enemy, dto.ScaledMaxHp, dto.CurrentHp);
                        SafeGameApi.SetEnemyBlock(enemy, dto.CurrentBlock);
                        SafeGameApi.SyncEnemyModifiers(enemy, targetModifiers);
                    }
                }

                int localId = _session.LocalPlayerId.Value;
                _isLocalDowned = battle.DownedPlayerIds != null && battle.DownedPlayerIds.Contains(localId);
                if (battle.ReadyPlayerIds != null && battle.ReadyPlayerIds.Contains(localId))
                    SetLocalReadyInternal(true);
                if (!_isLocalDowned && (battle.RejoiningPlayerLastHp > 0 || battle.RejoiningPlayerLastMaxHp > 0))
                {
                    SafeGameApi.ApplyPlayerRejoinSnapshot(
                        bs,
                        battle.RejoiningPlayerLastMaxHp,
                        battle.RejoiningPlayerLastHp,
                        battle.RejoiningPlayerLastBlock);
                }
                SafeGameApi.SetCurrentTurnNumber(bs, battle.TurnNumber);

                battleId = battle.BattleId;
                revision = battle.EnemyRevision;
                List<EnemyStateDto>? localDtos = BuildLocalEnemyDtos(out int hashBattleId);
                string localHash = localDtos != null && localDtos.Count > 0
                    ? EnemyLedger.ComputeCanonicalStateHash(hashBattleId, localDtos)
                    : string.Empty;
                List<EnemyStateDto> authoritativeDtos = sortedSnapshot
                    .Select(e => new EnemyStateDto(
                        e.Index,
                        e.Name,
                        e.BaseMaxHp,
                        e.ScaledMaxHp,
                        e.CurrentHp,
                        e.CurrentBlock,
                        e.IsDead,
                        e.Modifiers != null ? new List<ModifierStateDto>(e.Modifiers) : null,
                        e.IsSummon))
                    .ToList();
                if (!string.IsNullOrWhiteSpace(battle.StateHash)
                    && string.Equals(localHash, battle.StateHash, StringComparison.OrdinalIgnoreCase))
                {
                    stateHash = localHash;
                }
                else if (localDtos != null
                    && !string.IsNullOrWhiteSpace(battle.StateHash)
                    && AreEnemyStatesEquivalentIgnoringModifierTurns(localDtos, authoritativeDtos))
                {
                    // 实体血量/格挡/Modifier 类型与层数一致，仅剩余回合数差异：与正常同步保持同等容忍，
                    // 使用权威 Hash 回报，避免 Host 误判失步进入重发快照循环。
                    stateHash = battle.StateHash!;
                    MelonLogger.Msg($"[CoopBattleAdapter] rejoin local hash differs only by modifier turns local={localHash} authoritative={battle.StateHash}");
                }
                else
                {
                    stateHash = string.IsNullOrWhiteSpace(localHash) ? (battle.StateHash ?? string.Empty) : localHash;
                    if (!string.IsNullOrWhiteSpace(battle.StateHash))
                        MelonLogger.Warning($"[CoopBattleAdapter] rejoin local hash={stateHash} differs from authoritative={battle.StateHash}; Host will resync if needed");
                }
                MelonLogger.Msg($"[CoopBattleAdapter] rejoin battle aligned battle={battleId} rev={revision} enemies={sortedSnapshot.Count} downed={string.Join(',', battle.DownedPlayerIds ?? new List<int>())} hash={stateHash}");
            }
            return true;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] TryApplyRejoinBattleSnapshot failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>供调试命令按逻辑索引定位当前场景敌人。</summary>
    public Enemy? FindEnemyByLogicalIndex(int logicalIndex)
    {
        try
        {
            BattleSystem? bs = SafeGameApi.FindBattleSystem();
            if (bs == null) return null;
            List<Enemy> enemies = SafeGameApi.GetActiveEnemies(bs);
            return ResolveEnemyByLogicalIndex(enemies, logicalIndex);
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] FindEnemyByLogicalIndex failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>调试命令：对逻辑索引敌人施加真实原生 Modifier（非 SyncGuard，触发原生 Hook 上报）。</summary>
    public bool ApplyEnemyModifierLocal(int logicalIndex, int modifierType, int value)
    {
        Enemy? enemy = FindEnemyByLogicalIndex(logicalIndex);
        if (enemy == null) return false;
        return SafeGameApi.ApplyEnemyModifierLocal(enemy, modifierType, value);
    }

    /// <summary>调试命令：对逻辑索引敌人调用原生 ChangeBlockValue（非 SyncGuard，触发原生 Hook 上报）。</summary>
    public bool ApplyEnemyBlockLocal(int logicalIndex, int newBlock)
    {
        Enemy? enemy = FindEnemyByLogicalIndex(logicalIndex);
        if (enemy == null) return false;
        return SafeGameApi.ApplyEnemyBlockLocal(enemy, newBlock);
    }

    private static bool ShouldAdvanceToDefeatedAllEnemies(BattleSystem.TurnState state)
    {
        return state != BattleSystem.TurnState.None
            && state != BattleSystem.TurnState.DefeatedAllEnemies
            && state != BattleSystem.TurnState.WinBattle
            && state != BattleSystem.TurnState.SelectReward
            && state != BattleSystem.TurnState.ContinueAfterWin
            && state != BattleSystem.TurnState.CompleteArea
            && state != BattleSystem.TurnState.CompleteRun
            && state != BattleSystem.TurnState.EndlessProposal
            && state != BattleSystem.TurnState.LoseBattle;
    }

    private static string PhaseNameForState(BattleSystem.TurnState state)
    {
        if (state == BattleSystem.TurnState.EnemyPhaseBeforePlayer) return "BeforePlayer";
        if (state == BattleSystem.TurnState.EnemyPhaseAfterPlayer) return "AfterPlayer";
        return string.Empty;
    }

    private static BattleSystem.TurnState StateForPhaseName(string phaseName)
    {
        if (string.Equals(phaseName, "BeforePlayer", StringComparison.OrdinalIgnoreCase))
            return BattleSystem.TurnState.EnemyPhaseBeforePlayer;
        if (string.Equals(phaseName, "AfterPlayer", StringComparison.OrdinalIgnoreCase))
            return BattleSystem.TurnState.EnemyPhaseAfterPlayer;
        return BattleSystem.TurnState.None;
    }

    private static bool IsEnemyPhaseExecutionFinished(string phaseName, BattleSystem.TurnState next)
    {
        if (phaseName == "BeforePlayer")
        {
            return next == BattleSystem.TurnState.PreExecuteDice
                || next == BattleSystem.TurnState.ExecuteDice
                || next == BattleSystem.TurnState.DefeatedAllEnemies
                || next == BattleSystem.TurnState.WinBattle
                || next == BattleSystem.TurnState.LoseBattle;
        }
        if (phaseName == "AfterPlayer")
        {
            return next == BattleSystem.TurnState.EndTurn
                || next == BattleSystem.TurnState.DefeatedAllEnemies
                || next == BattleSystem.TurnState.WinBattle
                || next == BattleSystem.TurnState.LoseBattle;
        }
        return false;
    }

    private static bool HasReachedPreExecuteDice(BattleSystem.TurnState state)
    {
        // 只把已经跨过 EnemyPhaseBeforePlayer 的状态视为已到达，
        // 早期回合状态仍停在敌方阶段之前时必须推进到 PreExecuteDice，否则会永久卡死。
        return state == BattleSystem.TurnState.PreExecuteDice
            || state == BattleSystem.TurnState.ExecuteDice
            || state == BattleSystem.TurnState.EnemyPhaseAfterPlayer
            || state == BattleSystem.TurnState.EndTurn
            || IsTerminalBattleState(state);
    }

    private static bool HasReachedEndTurn(BattleSystem.TurnState state)
    {
        return state == BattleSystem.TurnState.EndTurn
            || IsTerminalBattleState(state);
    }

    private static bool IsTerminalBattleState(BattleSystem.TurnState state)
    {
        return state == BattleSystem.TurnState.DefeatedAllEnemies
            || state == BattleSystem.TurnState.WinBattle
            || state == BattleSystem.TurnState.LoseBattle
            || state == BattleSystem.TurnState.SelectReward
            || state == BattleSystem.TurnState.ContinueAfterWin
            || state == BattleSystem.TurnState.CompleteArea
            || state == BattleSystem.TurnState.CompleteRun
            || state == BattleSystem.TurnState.EndlessProposal;
    }

    private void ClearEnemyPhaseWaiting()
    {
        _waitingEnemyPhaseName = null;
        _waitingEnemyPhaseTurn = 0;
        _waitingEnemyPhaseBattleId = 0;
        _enemyPhaseWaitStartMs = -1;
        _lastEnemyPhaseWatchdogMs = long.MinValue;
        _hostSlowWaitWarned = false;
    }

    private void MarkEnemyPhaseHandled(int battleId, int turnNumber, string phaseName)
    {
        if (battleId <= 0 || turnNumber <= 0 || string.IsNullOrEmpty(phaseName)) return;
        _handledEnemyPhaseKeys.Add((battleId, turnNumber, phaseName));
    }

    private bool IsEnemyPhaseHandled(int battleId, int turnNumber, string phaseName)
    {
        if (battleId <= 0 || turnNumber <= 0 || string.IsNullOrEmpty(phaseName)) return false;
        return _handledEnemyPhaseKeys.Contains((battleId, turnNumber, phaseName));
    }

    private void MarkEnemyPhaseAdvanced(int battleId, int turnNumber, string phaseName)
    {
        if (battleId <= 0 || turnNumber <= 0 || string.IsNullOrEmpty(phaseName)) return;
        _enemyPhaseStateAdvancedKeys.Add((battleId, turnNumber, phaseName));
    }

    private bool IsEnemyPhaseAdvanced(int battleId, int turnNumber, string phaseName)
    {
        if (battleId <= 0 || turnNumber <= 0 || string.IsNullOrEmpty(phaseName)) return false;
        return _enemyPhaseStateAdvancedKeys.Contains((battleId, turnNumber, phaseName));
    }

    private void ResetBattleSceneState()
    {
        _pendingNextTurnCleanup = false;
        _pendingNextTurnCleanupSinceMs = 0;
        _receivedGiftCompressedHistory.Clear();
        _preGiftLocalPointers.Clear();
        _battleRegisteredForCurrentScene = false;
        _enemyLogicalToPointer.Clear();
        _handledEnemyPhaseKeys.Clear();
        _enemyPhaseStateAdvancedKeys.Clear();
        SetLocalReadyInternal(false);
        SetWaitingEndTurn(false);
        ClearEnemyPhaseWaiting();
        _allowEnemyPhaseState = null;
        _executingEnemyPhaseName = null;
        _executingEnemyPhaseTurn = 0;
        _executingEnemyPhaseBattleId = 0;
        _allowFinishTurnOnce = false;
        _allowNextTurnOnce = false;
        _lastEndTurnReportedTurn = -1;
        _localTurnEnded = false;
        _pendingNextTurnReleaseForTurn = -1;
        _pendingSelectResolutionForTurn = -1;
        _pendingEnemyDelta = null;
        _lastWatchdogActionMs = long.MinValue;
        _lastEnemyPhaseWatchdogMs = long.MinValue;
        EnqueueCleanupSupportState("reset_scene");
    }

    private int ResolveCurrentBattleId()
    {
        if (_session.CurrentBattleId > 0) return _session.CurrentBattleId;
        return _currentActiveBattleId;
    }

    private int ResolveCurrentTurn()
    {
        int gameTurn = SafeGameApi.GetCurrentTurnNumber(SafeGameApi.FindBattleSystem());
        int sessionTurn = _session.CurrentTurnNumber;
        // 重连对齐后会话回合号为权威；若场景回合号落后（从隔离存档恢复）以会话为准
        if (_session.State == CoopSessionState.InBattle && sessionTurn > gameTurn) return sessionTurn;
        if (gameTurn > 0) return gameTurn;
        return Math.Max(1, sessionTurn);
    }

    /// <summary>按当前场景敌人状态计算规范 FNV-1a 哈希，与权威 delta.StateHash 校验失步。</summary>
    private string ComputeLocalStateHash()
    {
        try
        {
            List<EnemyStateDto>? dtos = BuildLocalEnemyDtos(out int battleId);
            if (dtos == null || dtos.Count == 0)
                return _session.LatestEnemySnapshot?.StateHash ?? string.Empty;
            return EnemyLedger.ComputeCanonicalStateHash(battleId, dtos);
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] ComputeLocalStateHash failed: {ex.Message}");
            return _session.LatestEnemySnapshot?.StateHash ?? string.Empty;
        }
    }

    private List<EnemyStateDto>? BuildLocalEnemyDtos(out int battleId)
    {
        battleId = ResolveCurrentBattleId();
        try
        {
            BattleSystem? bs = SafeGameApi.FindBattleSystem();
            if (bs == null) return null;

            List<Enemy> enemies = SafeGameApi.GetActiveEnemies(bs);
            if (enemies.Count == 0) return null;

            var dtos = new List<EnemyStateDto>();
            IReadOnlyList<EnemyStateDto>? snapshotEnemies = _session.LatestEnemySnapshot?.Enemies;
            var indexSet = new HashSet<int>(_enemyLogicalToPointer.Keys);
            if (snapshotEnemies != null)
            {
                foreach (EnemyStateDto snapshotDto in snapshotEnemies)
                    indexSet.Add(snapshotDto.Index);
            }
            List<int> indices = indexSet.OrderBy(i => i).ToList();
            if (indices.Count == 0) return null;
            foreach (int logicalIndex in indices)
            {
                Enemy? enemy = ResolveEnemyByLogicalIndex(enemies, logicalIndex);
                if (enemy == null)
                {
                    // 场景已移除的死亡敌人按权威死亡态参与哈希，保留权威格挡/词条字段避免误报失步
                    if (snapshotEnemies != null)
                    {
                        foreach (EnemyStateDto snapshotDto in snapshotEnemies)
                        {
                            if (snapshotDto.Index != logicalIndex || !snapshotDto.IsDead) continue;
                            dtos.Add(snapshotDto with { CurrentHp = 0, IsDead = true });
                            break;
                        }
                    }
                    continue;
                }

                int maxHp = 0;
                int hp = 0;
                int block = 0;
                bool dead = false;
                string name = "Unknown";
                try
                {
                    maxHp = enemy.MaxHealth;
                    hp = enemy.CurrentHealth;
                    block = enemy.CurrentBlock;
                    dead = enemy.IsDead;
                    name = enemy.EnemyName.ToString();
                }
                catch
                {
                    // 单个实体异常不影响整局哈希计算
                }

                var modifiers = new List<ModifierStateDto>();
                foreach ((int type, int value, int turnsLeft) in SafeGameApi.ReadEnemyModifiers(enemy))
                {
                    if (type <= 0 || value <= 0) continue;
                    modifiers.Add(new ModifierStateDto(type, value, turnsLeft));
                }

                dtos.Add(new EnemyStateDto(
                    logicalIndex,
                    name,
                    maxHp,
                    maxHp,
                    Math.Max(0, hp),
                    Math.Max(0, block),
                    dead,
                    modifiers,
                    false));
            }

            return dtos;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] BuildLocalEnemyDtos failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>按当前场景敌人状态计算 FNV-1a 哈希，供 EndTurn 屏障与状态查询使用。</summary>
    private string ComputeLocalHash()
    {
        string hash = ComputeLocalStateHash();
        if (!string.IsNullOrWhiteSpace(hash)) return hash;
        return _session.LatestEnemySnapshot?.StateHash ?? string.Empty;
    }

    // ------------------------------------------------------------------
    // Phase 2.5: 赠骰与跨玩家药水支援
    // ------------------------------------------------------------------

    /// <summary>仅 SelectDice 阶段且 SelectReady 屏障尚未释放时允许赠骰与药水支援。</summary>
    public bool IsInSelectDicePhase()
    {
        try
        {
            if (_session.State != CoopSessionState.InBattle || _isLocalDowned) return false;
            BattleSystem? bs = SafeGameApi.FindBattleSystem();
            if (bs == null || bs.CurrentTurnState != BattleSystem.TurnState.SelectDice) return false;
            int turn = ResolveCurrentTurn();
            if (_session.IsBarrierReleased(_session.CurrentBattleId, turn, TurnBarrierPhase.SelectReady)) return false;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool TrySendGiftDice(int handIndex, int? toPlayerId, int prefX, int prefY, out string giftId, out string message)
    {
        giftId = string.Empty;
        message = string.Empty;
        try
        {
            if (_session.State != CoopSessionState.InBattle) { message = "battle_not_active"; return false; }
            if (!IsInSelectDicePhase()) { message = "not_select_dice_phase"; return false; }
            int localId = _session.LocalPlayerId.Value;
            int target = toPlayerId ?? ResolveDefaultTeammate(localId);
            if (target <= 0 || target == localId) { message = "invalid_target"; return false; }

            BattleSystem? bs = SafeGameApi.FindBattleSystem();
            if (!SafeGameApi.TakeHandDiceForGift(bs, handIndex, out GiftedDiceSnapshot? snapshot, out ActiveDice? takenDice, out string error)
                || snapshot == null || takenDice == null)
            {
                message = string.IsNullOrEmpty(error) ? "take_hand_dice_failed" : error;
                return false;
            }

            int battleId = _session.CurrentBattleId;
            int turn = Math.Max(1, _session.CurrentTurnNumber);
            string id = $"gift_{localId}_{battleId}_{turn}_{Guid.NewGuid():N}";
            var entry = new SentGiftEntry
            {
                Dice = takenDice,
                EnergyCost = snapshot.EnergyCost,
                BattleId = battleId,
                TurnNumber = turn,
                FromPlayerId = localId,
                ToPlayerId = target,
                DiceType = snapshot.DiceType,
                FaceValue = snapshot.FaceValue,
                Status = "Pending",
            };
            // 先登记再发送：Host 本地同步 Reject 时事件处理器才能找到该条目
            _sentGiftedDice[id] = entry;
            try
            {
                _session.SendGiftDice(
                    target,
                    snapshot.CompressedDice,
                    snapshot.FaceIndex,
                    snapshot.DiceType,
                    snapshot.FaceValue,
                    snapshot.EnergyCost,
                    prefX,
                    prefY,
                    giftId: id,
                    properties: snapshot.Properties);
            }
            catch (Exception ex)
            {
                _sentGiftedDice.Remove(id);
                SafeGameApi.RefundGiftedDiceToHand(bs, takenDice, snapshot.EnergyCost);
                message = ex.Message;
                return false;
            }
            giftId = id;
            message = "sent";
            CoopDiagnosticsProbe.Record("gift", "sent", new
            {
                gift_id = id,
                from = localId,
                to = target,
                dice_type = snapshot.DiceType,
                face_value = snapshot.FaceValue,
                energy_cost = snapshot.EnergyCost,
                pref_x = prefX,
                pref_y = prefY,
            }, battleId, turn);
            PublishLocalStatusNow();
            return true;
        }
        catch (Exception ex)
        {
            message = ex.Message;
            MelonLogger.Warning($"[CoopBattleAdapter] TrySendGiftDice failed: {ex.Message}");
            return false;
        }
    }

    public bool TryRejectReceivedGift(string giftId, string reason, out string message)
    {
        message = string.Empty;
        if (!IsInSelectDicePhase())
        {
            message = "not_select_dice_phase";
            return false;
        }
        if (string.IsNullOrWhiteSpace(giftId) || !_receivedGiftedDice.TryGetValue(giftId, out ReceivedGiftEntry? entry) || entry == null)
        {
            message = "gift_not_found";
            return false;
        }
        string normalizedReason = string.IsNullOrWhiteSpace(reason) ? "rejected_by_receiver" : reason.Trim();
        EnqueueSceneAction(() => RemoveReceivedGiftCore(giftId, normalizedReason, notifySender: true));
        message = "reject_queued";
        return true;
    }

    public bool TrySendSupportPotion(int potionIndex, int? toPlayerId, out string supportId, out string message)
    {
        supportId = string.Empty;
        message = string.Empty;
        try
        {
            if (_session.State != CoopSessionState.InBattle) { message = "battle_not_active"; return false; }
            if (!IsInSelectDicePhase()) { message = "not_select_dice_phase"; return false; }
            int localId = _session.LocalPlayerId.Value;
            int target = toPlayerId ?? ResolveDefaultTeammate(localId);
            if (target <= 0 || target == localId) { message = "invalid_target"; return false; }

            if (!SafeGameApi.ConsumeLocalPotionForSupport(potionIndex, out string potionTitle, out List<DitdFramework.SupportEffectDto> effects, out _, out string error))
            {
                message = string.IsNullOrEmpty(error) ? "consume_potion_failed" : error;
                return false;
            }

            var protocolEffects = new List<DitdCoop.Protocol.SupportEffectDto>();
            foreach (DitdFramework.SupportEffectDto effect in effects)
            {
                protocolEffects.Add(new DitdCoop.Protocol.SupportEffectDto(
                    (DitdCoop.Protocol.SupportEffectKind)(int)effect.Kind,
                    effect.Amount,
                    effect.ModifierType));
            }

            int battleId = _session.CurrentBattleId;
            int turn = Math.Max(1, _session.CurrentTurnNumber);
            string id = $"support_{localId}_{battleId}_{turn}_{Guid.NewGuid():N}";
            _pendingSupportPotions[id] = new PendingSupportPotion
            {
                SupportId = id,
                PotionTitle = potionTitle,
                ToPlayerId = target,
            };
            try
            {
                _session.SendSupportPotion(target, potionTitle, protocolEffects, supportId: id);
            }
            catch (Exception ex)
            {
                _pendingSupportPotions.Remove(id);
                SafeGameApi.RefundLocalPotion(potionTitle);
                message = ex.Message;
                return false;
            }
            supportId = id;
            message = "sent";
            CoopDiagnosticsProbe.Record("gift", "potion_support_sent", new
            {
                support_id = id,
                from = localId,
                to = target,
                potion = potionTitle,
            }, battleId, turn);
            PublishLocalStatusNow();
            return true;
        }
        catch (Exception ex)
        {
            message = ex.Message;
            MelonLogger.Warning($"[CoopBattleAdapter] TrySendSupportPotion failed: {ex.Message}");
            return false;
        }
    }

    public List<Dictionary<string, object?>> GetSentGiftSummaries()
    {
        var list = new List<Dictionary<string, object?>>();
        foreach (KeyValuePair<string, SentGiftEntry> pair in _sentGiftedDice.OrderBy(p => p.Key))
        {
            SentGiftEntry e = pair.Value;
            list.Add(new Dictionary<string, object?>
            {
                ["gift_id"] = pair.Key,
                ["status"] = e.Status,
                ["from"] = e.FromPlayerId,
                ["to"] = e.ToPlayerId,
                ["slot_x"] = e.SlotX,
                ["slot_y"] = e.SlotY,
                ["dice_type"] = e.DiceType,
                ["face_value"] = e.FaceValue,
                ["energy_cost"] = e.EnergyCost,
                ["refunded"] = e.Refunded,
            });
        }
        return list;
    }

    public List<Dictionary<string, object?>> GetReceivedGiftSummaries()
    {
        var list = new List<Dictionary<string, object?>>();
        foreach (KeyValuePair<string, ReceivedGiftEntry> pair in _receivedGiftedDice.OrderBy(p => p.Key))
        {
            ReceivedGiftEntry e = pair.Value;
            list.Add(new Dictionary<string, object?>
            {
                ["gift_id"] = pair.Key,
                ["status"] = e.Status,
                ["from"] = e.FromPlayerId,
                ["to"] = e.ToPlayerId,
                ["slot_x"] = e.SlotX,
                ["slot_y"] = e.SlotY,
                ["dice_type"] = e.DiceType,
                ["face_value"] = e.FaceValue,
            });
        }
        return list;
    }

    public int PendingSupportPotionCount => _pendingSupportPotions.Count;
    public int SupportPotionAckCount => _supportPotionAckCount;

    private int ResolveDefaultTeammate(int localId)
    {
        foreach (int id in _session.AttackOrder)
        {
            if (id > 0 && id != localId) return id;
        }
        foreach (int id in _session.Teammates.Keys.OrderBy(k => k))
        {
            if (id > 0 && id != localId) return id;
        }
        return 0;
    }

    private void OnGiftDicePlaceReceived(GiftDicePlaceMessage msg)
    {
        try
        {
            if (msg == null) return;
            string giftId = msg.GiftId;
            EnqueueSceneAction(() => HandleGiftDicePlaceDeferred(msg));
            MelonLogger.Msg($"[CoopBattleAdapter] gift place queued id={giftId}");
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] OnGiftDicePlaceReceived failed: {ex.Message}");
        }
    }

    private void CapturePreGiftLocalPointers()
    {
        if (_preGiftLocalPointers.Count > 0) return;
        try
        {
            DiceManager? dm = DiceManager.Instance;
            if (dm == null) return;
            Il2Cpp.DiceManager.DiceList?[] lists =
            {
                dm.diceInDrawPile,
                dm.diceInHand,
                dm.diceInDiscardPile,
                dm.diceOnBoard,
                dm.diceInExilePile,
            };
            foreach (Il2Cpp.DiceManager.DiceList? list in lists)
            {
                if (list == null) continue;
                try
                {
                    Il2CppSystem.Collections.Generic.List<ActiveDice> all = list.AllDice;
                    if (all == null) continue;
                    for (int i = 0; i < all.Count; i++)
                    {
                        ActiveDice d = all[i];
                        if (d != null && d.Pointer != IntPtr.Zero) _preGiftLocalPointers.Add(d.Pointer);
                    }
                }
                catch { }
            }
        }
        catch { }
    }

    private void HandleGiftDicePlaceDeferred(GiftDicePlaceMessage msg)
    {
        try
        {
            CapturePreGiftLocalPointers();
            if (msg.ToPlayerId != _session.LocalPlayerId.Value) return;
            if (_receivedGiftedDice.TryGetValue(msg.GiftId, out ReceivedGiftEntry? existing) && existing != null)
            {
                _session.AckGiftDice(msg.GiftId, msg.BattleId, msg.TurnNumber, msg.FromPlayerId, existing.SlotX, existing.SlotY);
                return;
            }
            BattleSystem? bs = SafeGameApi.FindBattleSystem();
            if (bs == null || bs.CurrentTurnState != BattleSystem.TurnState.SelectDice || _isLocalDowned)
            {
                _session.RejectGiftDice(msg.GiftId, msg.BattleId, msg.TurnNumber, msg.FromPlayerId, "invalid_state");
                return;
            }
            if (!SafeGameApi.PlaceGiftedDiceOnBoard(
                    bs,
                    msg.CompressedDice,
                    msg.FaceIndex,
                    msg.PreferredSlotX,
                    msg.PreferredSlotY,
                    out BoardSlot? slot,
                    out GameObjectDice? go,
                    out ActiveDice? active,
                    out int actualX,
                    out int actualY,
                    out string error,
                    msg.Properties)
                || slot == null || go == null || active == null)
            {
                string reason = error == "board_full" ? "board_full" : (string.IsNullOrEmpty(error) ? "place_failed" : error);
                _session.RejectGiftDice(msg.GiftId, msg.BattleId, msg.TurnNumber, msg.FromPlayerId, reason);
                return;
            }

            var entry = new ReceivedGiftEntry
            {
                GiftId = msg.GiftId,
                Dice = active,
                Slot = slot,
                Go = go,
                FromPlayerId = msg.FromPlayerId,
                ToPlayerId = msg.ToPlayerId,
                SlotX = actualX,
                SlotY = actualY,
                BattleId = msg.BattleId,
                TurnNumber = msg.TurnNumber,
                DiceType = msg.DiceType,
                CompressedDice = msg.CompressedDice,
                FaceValue = msg.FaceValue,
                Status = "Placed",
            };
            _receivedGiftedDice[msg.GiftId] = entry;
            if (!string.IsNullOrWhiteSpace(msg.CompressedDice)) _receivedGiftCompressedHistory.Add(msg.CompressedDice);
            if (slot.Pointer != IntPtr.Zero) _receivedGiftBySlot[slot.Pointer] = msg.GiftId;
            if (go.Pointer != IntPtr.Zero) _receivedGiftByDice[go.Pointer] = msg.GiftId;
            _session.AckGiftDice(msg.GiftId, msg.BattleId, msg.TurnNumber, msg.FromPlayerId, actualX, actualY);
            MelonLogger.Msg($"[CoopBattleAdapter] received gift placed id={msg.GiftId} slot=({actualX},{actualY}) type={msg.DiceType} face={msg.FaceValue}");
            CoopDiagnosticsProbe.Record("gift", "placed", new
            {
                gift_id = msg.GiftId,
                from = msg.FromPlayerId,
                to = msg.ToPlayerId,
                slot = new[] { actualX, actualY },
                dice_type = msg.DiceType,
                face_value = msg.FaceValue,
            }, msg.BattleId, msg.TurnNumber);
            PublishLocalStatusNow();
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] HandleGiftDicePlaceDeferred failed: {ex.Message}");
            try { _session.RejectGiftDice(msg.GiftId, msg.BattleId, msg.TurnNumber, msg.FromPlayerId, "place_exception"); } catch { }
        }
    }

    private void OnGiftDiceAckReceived(GiftDiceAckMessage msg)
    {
        try
        {
            if (msg == null) return;
            if (!_sentGiftedDice.TryGetValue(msg.GiftId, out SentGiftEntry? entry) || entry == null)
            {
                MelonLogger.Warning($"[CoopBattleAdapter] ack for unknown gift id={msg.GiftId}");
                return;
            }
            entry.Status = "Placed";
            entry.SlotX = msg.ActualSlotX;
            entry.SlotY = msg.ActualSlotY;
            MelonLogger.Msg($"[CoopBattleAdapter] gift acked id={msg.GiftId} slot=({msg.ActualSlotX},{msg.ActualSlotY})");
            CoopDiagnosticsProbe.Record("gift", "acked", new
            {
                gift_id = msg.GiftId,
                slot = new[] { msg.ActualSlotX, msg.ActualSlotY },
            }, msg.BattleId, msg.TurnNumber);
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] OnGiftDiceAckReceived failed: {ex.Message}");
        }
    }

    private void OnGiftDiceRejectReceived(GiftDiceRejectMessage msg)
    {
        try
        {
            if (msg == null) return;
            int localId = _session.LocalPlayerId.Value;
            if (msg.FromPlayerId == localId)
            {
                string giftId = msg.GiftId;
                if (!_sentGiftedDice.TryGetValue(giftId, out SentGiftEntry? entry) || entry == null)
                {
                    MelonLogger.Msg($"[CoopBattleAdapter] reject for unknown/expired gift id={giftId}");
                    return;
                }
                // Host 已在屏障中取消 Ready；本地同步清标记，避免继续显示 Ready
                if (msg.Reason != GiftRejectReasons.UnconfirmedAtResolution && _localReady)
                {
                    SetLocalReadyInternal(false);
                }
                if (entry.Refunded) return;
                entry.Status = "Rejected";
                entry.SlotX = -1;
                entry.SlotY = -1;
                EnqueueSceneAction(() =>
                {
                    if (entry.Refunded) return;
                    try
                    {
                        if (entry.Dice != null)
                        {
                            SafeGameApi.PurgeGiftedDiceFromAllPiles(entry.Dice);
                            SafeGameApi.RefundGiftedDiceToHand(SafeGameApi.FindBattleSystem(), entry.Dice, entry.EnergyCost);
                        }
                        entry.Refunded = true;
                        _giftRefundedToHandCount++;
                        MelonLogger.Msg($"[CoopBattleAdapter] gift rejected/refunded id={giftId} reason={msg.Reason} energy+={entry.EnergyCost}");
                        CoopDiagnosticsProbe.Record("gift", "refunded_to_hand", new
                        {
                            gift_id = giftId,
                            reason = msg.Reason,
                            energy_refund = entry.EnergyCost,
                        }, entry.BattleId, entry.TurnNumber);
                        PublishLocalStatusNow();
                    }
                    catch (Exception ex)
                    {
                        MelonLogger.Warning($"[CoopBattleAdapter] refund gift failed id={giftId}: {ex.Message}");
                    }
                });
                return;
            }
            if (msg.ToPlayerId == localId && msg.Reason == GiftRejectReasons.UnconfirmedAtResolution)
            {
                string giftId = msg.GiftId;
                EnqueueSceneAction(() => RemoveReceivedGiftCore(giftId, msg.Reason, notifySender: false));
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] OnGiftDiceRejectReceived failed: {ex.Message}");
        }
    }

    private void OnSupportPotionReceived(SupportPotionUseMessage msg)
    {
        try
        {
            if (msg == null) return;
            EnqueueSceneAction(() =>
            {
                try
                {
                    var effects = new List<DitdFramework.SupportEffectDto>();
                    foreach (DitdCoop.Protocol.SupportEffectDto e in msg.Effects)
                    {
                        effects.Add(new DitdFramework.SupportEffectDto(
                            (DitdFramework.SupportEffectKind)(int)e.Kind,
                            e.Amount,
                            e.ModifierType));
                    }
                    bool ok = SafeGameApi.ApplySupportPotionEffects(SafeGameApi.FindBattleSystem(), effects, out string summary);
                    MelonLogger.Msg($"[CoopBattleAdapter] support potion applied id={msg.SupportId} title={msg.PotionTitle} ok={ok} summary={summary}");
                    PublishLocalStatusNow();
                }
                catch (Exception ex)
                {
                    MelonLogger.Warning($"[CoopBattleAdapter] apply support potion failed: {ex.Message}");
                }
            });
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] OnSupportPotionReceived failed: {ex.Message}");
        }
    }

    private void OnSupportPotionAckReceived(SupportPotionAckMessage msg)
    {
        try
        {
            if (msg == null) return;
            if (_pendingSupportPotions.Remove(msg.SupportId))
            {
                _supportPotionAckCount++;
                MelonLogger.Msg($"[CoopBattleAdapter] support potion acked id={msg.SupportId}");
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] OnSupportPotionAckReceived failed: {ex.Message}");
        }
    }

    private void OnSupportPotionRejectReceived(SupportPotionRejectMessage msg)
    {
        try
        {
            if (msg == null) return;
            if (!_pendingSupportPotions.TryGetValue(msg.SupportId, out PendingSupportPotion? pending) || pending == null)
                return;
            _pendingSupportPotions.Remove(msg.SupportId);
            string title = pending.PotionTitle;
            EnqueueSceneAction(() =>
            {
                try
                {
                    SafeGameApi.RefundLocalPotion(title);
                    MelonLogger.Msg($"[CoopBattleAdapter] support potion rejected/refunded id={msg.SupportId} reason={msg.Reason} title={title}");
                    PublishLocalStatusNow();
                }
                catch (Exception ex)
                {
                    MelonLogger.Warning($"[CoopBattleAdapter] refund support potion failed: {ex.Message}");
                }
            });
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] OnSupportPotionRejectReceived failed: {ex.Message}");
        }
    }

    private void OnBoardSlotClicking(object? sender, BoardSlotClickEventArgs e)
    {
        // 受赠骰子允许接收方像自己骰子一样自由拿取/换格，不再一碰即退回。
    }

    private void OnBoardDiceSelecting(object? sender, BoardDiceSelectEventArgs e)
    {
        // 同上：保留原生选骰流程，能量白嫖由 DiceEnergyReturning 钩子阻断。
    }

    private bool TryFindReceivedGiftIdByGo(GameObjectDice? dice, out string giftId)
    {
        giftId = string.Empty;
        if (dice == null || dice.Pointer == IntPtr.Zero) return false;
        if (_receivedGiftByDice.TryGetValue(dice.Pointer, out string? byGo) && !string.IsNullOrEmpty(byGo))
        {
            giftId = byGo;
            return true;
        }
        try
        {
            ActiveDice? active = SafeGameApi.TryGetActiveDice(dice);
            if (active != null && active.Pointer != IntPtr.Zero
                && TryFindReceivedGiftIdByActiveDice(active, out string byActive))
            {
                giftId = byActive;
                return true;
            }
        }
        catch { }
        return false;
    }

    private bool TryFindReceivedGiftIdByActiveDice(ActiveDice? active, out string giftId)
    {
        giftId = string.Empty;
        if (active == null || active.Pointer == IntPtr.Zero) return false;
        foreach (KeyValuePair<string, ReceivedGiftEntry> pair in _receivedGiftedDice)
        {
            ReceivedGiftEntry entry = pair.Value;
            if (entry == null) continue;
            if (entry.Dice != null && entry.Dice.Pointer == active.Pointer)
            {
                giftId = pair.Key;
                return true;
            }
            try
            {
                ActiveDice? goActive = SafeGameApi.TryGetActiveDice(entry.Go);
                if (goActive != null && goActive.Pointer == active.Pointer)
                {
                    giftId = pair.Key;
                    return true;
                }
            }
            catch { }
        }
        return false;
    }

    private void OnBoardDiceReturningToHand(object? sender, BoardDiceReturningToHandEventArgs e)
    {
        try
        {
            if (e == null || e.IsApplyingRemote || SyncGuard.IsApplyingRemote) return;
            if (!IsInSelectDicePhase()) return;
            if (!TryFindReceivedGiftIdByGo(e.Dice, out string giftId)) return;
            e.Cancel = true;
            MelonLogger.Msg($"[CoopBattleAdapter] blocked PlaceInHand for received gift {giftId}");
            string captured = giftId;
            EnqueueSceneAction(() => RemoveReceivedGiftCore(captured, "returned_out_of_board", notifySender: true));
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] OnBoardDiceReturningToHand failed: {ex.Message}");
        }
    }

    private void OnActiveDiceReturningToHand(object? sender, ActiveDiceReturningToHandEventArgs e)
    {
        try
        {
            if (e == null || e.IsApplyingRemote || SyncGuard.IsApplyingRemote) return;
            if (!IsInSelectDicePhase()) return;
            if (!TryFindReceivedGiftIdByActiveDice(e.ActiveDice, out string giftId)) return;
            e.Cancel = true;
            MelonLogger.Msg($"[CoopBattleAdapter] blocked MoveDiceFromBoardToHand for received gift {giftId}");
            string captured = giftId;
            EnqueueSceneAction(() => RemoveReceivedGiftCore(captured, "returned_out_of_board", notifySender: true));
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] OnActiveDiceReturningToHand failed: {ex.Message}");
        }
    }

    private void OnDiceEnergyReturning(object? sender, DiceEnergyReturningEventArgs e)
    {
        try
        {
            if (e == null || e.IsApplyingRemote || SyncGuard.IsApplyingRemote) return;
            if (!IsInSelectDicePhase()) return;
            bool matched = TryFindReceivedGiftIdByGo(e.Dice, out string giftId);
            if (!matched) return;
            // 阻断受赠骰子被拿起/移出时给受赠方白嫖能量
            e.Cancel = true;
            MelonLogger.Msg($"[CoopBattleAdapter] blocked ReturnAttachedEnergyCost for received gift {giftId}");
            CoopDiagnosticsProbe.Record("gift", "energy_refund_blocked", new { gift_id = giftId });
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] OnDiceEnergyReturning failed: {ex.Message}");
        }
    }

    private void CheckReceivedGiftInHandGuard()
    {
        if (_receivedGiftedDice.Count == 0) return;
        if (!IsInSelectDicePhase()) return;
        try
        {
            DiceManager? dm = DiceManager.Instance;
            if (dm == null) return;
            bool foundInHand = false;
            string foundGiftId = string.Empty;
            void CheckActive(ActiveDice? ad)
            {
                if (foundInHand || ad == null) return;
                if (TryFindReceivedGiftIdByActiveDice(ad, out string gid))
                {
                    foundInHand = true;
                    foundGiftId = gid;
                }
            }
            try
            {
                var hand = dm.GetAllGODicesOnHand();
                if (hand != null)
                {
                    for (int i = 0; i < hand.Length && !foundInHand; i++)
                    {
                        GameObjectDice go = hand[i];
                        if (go == null) continue;
                        if (TryFindReceivedGiftIdByGo(go, out string gid)) { foundInHand = true; foundGiftId = gid; break; }
                        CheckActive(SafeGameApi.TryGetActiveDice(go));
                    }
                }
            }
            catch { }
            if (!foundInHand)
            {
                try
                {
                    var all = dm.diceInHand?.AllDice;
                    if (all != null)
                    {
                        for (int i = 0; i < all.Count && !foundInHand; i++)
                            CheckActive(all[i]);
                    }
                }
                catch { }
            }
            if (foundInHand && !string.IsNullOrEmpty(foundGiftId))
            {
                string captured = foundGiftId;
                EnqueueSceneAction(() => RemoveReceivedGiftCore(captured, "returned_out_of_board", notifySender: true));
            }
        }
        catch { }
    }

    private void OnBoardSlotCanPlaceChecking(object? sender, BoardSlotCanPlaceEventArgs e)
    {
        try
        {
            if (!IsInSelectDicePhase()) return;
            if (e.Slot == null) return;
            IntPtr pointer = e.Slot.Pointer;
            if (pointer == IntPtr.Zero) return;
            if (_receivedGiftBySlot.ContainsKey(pointer))
                e.Result = true;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] OnBoardSlotCanPlaceChecking failed: {ex.Message}");
        }
    }

    private void OnBoardDicePlacing(object? sender, BoardDicePlacingEventArgs e)
    {
        try
        {
            if (e.IsApplyingRemote || SyncGuard.IsApplyingRemote) return;
            if (!IsInSelectDicePhase()) return;
            if (e.Slot == null || e.Dice == null) return;
            IntPtr slotPtr = e.Slot.Pointer;
            if (slotPtr == IntPtr.Zero) return;

            // 受赠骰子在接收方自己棋盘内自由换格：不驱逐、不扣能量，更新槽位映射后立即推送状态
            if (TryFindReceivedGiftIdByGo(e.Dice, out string movingGiftId)
                && _receivedGiftedDice.TryGetValue(movingGiftId, out ReceivedGiftEntry? movingEntry)
                && movingEntry != null)
            {
                int energyBefore = 0;
                try { DiceManager? dm = DiceManager.Instance; if (dm != null) energyBefore = dm.currentEnergy; } catch { }
                int oldX = movingEntry.SlotX;
                int oldY = movingEntry.SlotY;
                BoardSlot? oldSlot = movingEntry.Slot;
                int newX = oldX;
                int newY = oldY;
                try { newX = e.Slot.coord.x; newY = e.Slot.coord.y; } catch { }
                if (_receivedGiftBySlot.TryGetValue(slotPtr, out string? occupantGift)
                    && !string.IsNullOrEmpty(occupantGift)
                    && occupantGift != movingGiftId)
                {
                    EvictReceivedGiftBeforePlacement(occupantGift, "overwritten_by_receiver");
                }
                RemoveReverseGiftMaps(movingEntry, movingGiftId);
                movingEntry.Slot = e.Slot;
                movingEntry.Go = e.Dice;
                movingEntry.SlotX = newX;
                movingEntry.SlotY = newY;
                _receivedGiftBySlot[slotPtr] = movingGiftId;
                if (e.Dice.Pointer != IntPtr.Zero) _receivedGiftByDice[e.Dice.Pointer] = movingGiftId;
                string capturedMoveGift = movingGiftId;
                int capturedSlotX = newX;
                int capturedSlotY = newY;
                int capturedEnergy = energyBefore;
                long capturedSlotPtr = slotPtr.ToInt64();
                BoardSlot? capturedOldSlot = oldSlot;
                EnqueueSceneAction(() =>
                {
                    try
                    {
                        IntPtr actualSlotPtr = IntPtr.Zero;
                        try { if (movingEntry.Go != null && movingEntry.Go.CurrentBoardSlot != null) actualSlotPtr = movingEntry.Go.CurrentBoardSlot.Pointer; } catch { }
                        if (actualSlotPtr == IntPtr.Zero || actualSlotPtr.ToInt64() != capturedSlotPtr)
                        {
                            RemoveReverseGiftMaps(movingEntry, capturedMoveGift);
                            movingEntry.Slot = capturedOldSlot;
                            movingEntry.SlotX = oldX;
                            movingEntry.SlotY = oldY;
                            if (capturedOldSlot != null && capturedOldSlot.Pointer != IntPtr.Zero)
                                _receivedGiftBySlot[capturedOldSlot.Pointer] = capturedMoveGift;
                            if (movingEntry.Go != null && movingEntry.Go.Pointer != IntPtr.Zero)
                                _receivedGiftByDice[movingEntry.Go.Pointer] = capturedMoveGift;
                            PublishLocalStatusNow();
                            return;
                        }
                        DiceManager? dm = DiceManager.Instance;
                        if (dm != null && capturedEnergy > dm.currentEnergy)
                            dm.AddEnergy(capturedEnergy - dm.currentEnergy);
                        _giftMovedOnBoardCount++;
                        CoopDiagnosticsProbe.Record("gift", "moved_on_board", new
                        {
                            gift_id = capturedMoveGift,
                            from_slot = new[] { oldX, oldY },
                            to_slot = new[] { capturedSlotX, capturedSlotY },
                        });
                        PublishLocalStatusNow();
                    }
                    catch (Exception ex)
                    {
                        MelonLogger.Warning($"[CoopBattleAdapter] move gift deferred failed: {ex.Message}");
                    }
                });
                return;
            }

            if (!_receivedGiftBySlot.TryGetValue(slotPtr, out string? giftId) || string.IsNullOrEmpty(giftId)) return;
            if (!_receivedGiftedDice.TryGetValue(giftId, out ReceivedGiftEntry? entry) || entry == null) return;
            // 自己放置赠骰本身时不触发驱逐
            if (entry.Go != null && entry.Go.Pointer != IntPtr.Zero && e.Dice.Pointer == entry.Go.Pointer) return;

            EvictReceivedGiftBeforePlacement(giftId, "overwritten_by_receiver");
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] OnBoardDicePlacing failed: {ex.Message}");
        }
    }

    private int PurgeReceivedGiftCopies(ReceivedGiftEntry? entry, ActiveDice? goActive)
    {
        if (entry == null) return 0;
        int removed = 0;
        IntPtr primaryPtr = entry.Dice != null ? entry.Dice.Pointer : IntPtr.Zero;
        removed += SafeGameApi.PurgeGiftedDiceFromAllPiles(entry.Dice, includeRunDeck: true);
        if (goActive != null && goActive.Pointer != IntPtr.Zero && goActive.Pointer != primaryPtr)
            removed += SafeGameApi.PurgeGiftedDiceFromAllPiles(goActive, includeRunDeck: true);
        return removed;
    }

    private static int CaptureLocalEnergyForGiftCleanup()
    {
        try { return SafeGameApi.GetPlayerEnergy(SafeGameApi.FindBattleSystem()); }
        catch { return -1; }
    }

    // 移除受赠骰时原版可能顺带退还能量，接收方不应因此白赚能量；若钩子未拦住则恢复移除前数值。
    private static void ClampGiftCleanupEnergyRefund(int energyBefore, string context)
    {
        if (energyBefore < 0) return;
        try
        {
            int now = SafeGameApi.GetPlayerEnergy(SafeGameApi.FindBattleSystem());
            if (now <= energyBefore) return;
            DiceManager? dm = DiceManager.Instance;
            if (dm == null) return;
            int refund = now - energyBefore;
            dm.RemoveEnergy(ref refund);
            MelonLogger.Msg($"[CoopBattleAdapter] clamped gift energy refund context={context} refund={now - energyBefore} energy={energyBefore}->{SafeGameApi.GetPlayerEnergy(SafeGameApi.FindBattleSystem())}");
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] clamp gift energy refund failed: {ex.Message}");
        }
    }

    private void EvictReceivedGiftBeforePlacement(string giftId, string reason)
    {
        if (!_receivedGiftedDice.TryGetValue(giftId, out ReceivedGiftEntry? entry) || entry == null) return;
        // 必须在原版落子前同步清空该槽，网络 Reject 延后到帧边界发送；
        // 先保留映射再移除棋盘，确保原版退能钩子仍能识别该受赠骰。
        int energyBefore = CaptureLocalEnergyForGiftCleanup();
        ActiveDice? goActive = SafeGameApi.TryGetActiveDice(entry.Go);
        SafeGameApi.DestroyGiftedDiceFromBoard(null, entry.Slot, entry.Go);
        PurgeReceivedGiftCopies(entry, goActive);
        int ghosts = SafeGameApi.DestroyGiftVisualGhosts(entry.Go, entry.Dice, goActive);
        _receivedGiftedDice.Remove(giftId);
        RemoveReverseGiftMaps(entry, giftId);
        ClampGiftCleanupEnergyRefund(energyBefore, "evict:" + giftId);
        _receivedGiftPurgedCount++;
        int battleId = entry.BattleId;
        int turn = entry.TurnNumber;
        int from = entry.FromPlayerId;
        EnqueueSceneAction(() =>
        {
            try
            {
                _giftOverwrittenByReceiverCount++;
                _session.RejectGiftDice(giftId, battleId, turn, from, reason);
                MelonLogger.Msg($"[CoopBattleAdapter] gifted die overwritten by receiver id={giftId}");
                CoopDiagnosticsProbe.Record("gift", "overwritten", new { gift_id = giftId, reason }, battleId, turn);
                PublishLocalStatusNow();
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[CoopBattleAdapter] overwritten gift reject failed: {ex.Message}");
            }
        });
    }

    private void RemoveReceivedGiftCore(string giftId, string reason, bool notifySender)
    {
        try
        {
            if (!_receivedGiftedDice.TryGetValue(giftId, out ReceivedGiftEntry? entry) || entry == null) return;
            int energyBefore = CaptureLocalEnergyForGiftCleanup();
            ActiveDice? goActive = SafeGameApi.TryGetActiveDice(entry.Go);
            MelonLogger.Msg($"[CoopBattleAdapter] RemoveReceivedGiftCore {giftId} entryPtr={(entry.Dice != null ? entry.Dice.Pointer.ToInt64() : 0):X} goPtr={(goActive != null ? goActive.Pointer.ToInt64() : 0):X}");
            // 保留映射直到移除棋盘完成，让退能钩子能识别并阻断受赠骰退款；之后清映射并兑底夹紧。
            SafeGameApi.DestroyGiftedDiceFromBoard(null, entry.Slot, entry.Go);
            int purged = PurgeReceivedGiftCopies(entry, goActive);
            int ghosts = SafeGameApi.DestroyGiftVisualGhosts(entry.Go, entry.Dice, goActive);
            _receivedGiftedDice.Remove(giftId);
            RemoveReverseGiftMaps(entry, giftId);
            ClampGiftCleanupEnergyRefund(energyBefore, "remove:" + giftId);
            if (_receivedGiftCompressedHistory.Count > 0)
                purged += SafeGameApi.PurgeForeignGiftCopiesFromMainPiles(_receivedGiftCompressedHistory, _preGiftLocalPointers);
            MelonLogger.Msg($"[CoopBattleAdapter] RemoveReceivedGiftCore {giftId} purged={purged} ghosts={ghosts} piles={SafeGameApi.ReadDicePileCounts()["draw"]}/{SafeGameApi.ReadDicePileCounts()["hand"]}/{SafeGameApi.ReadDicePileCounts()["discard"]}/{SafeGameApi.ReadDicePileCounts()["board"]}/{SafeGameApi.ReadDicePileCounts()["exile"]}");
            _receivedGiftPurgedCount++;
            if (string.Equals(reason, "returned_out_of_board", StringComparison.OrdinalIgnoreCase))
                _giftReturnedOutOfBoardCount++;
            if (notifySender)
                _session.RejectGiftDice(giftId, entry.BattleId, entry.TurnNumber, entry.FromPlayerId, reason);
            MelonLogger.Msg($"[CoopBattleAdapter] received gift removed id={giftId} reason={reason} notify={notifySender}");
            CoopDiagnosticsProbe.Record("gift", "received_removed", new
            {
                gift_id = giftId,
                reason,
                notify_sender = notifySender,
                from = entry.FromPlayerId,
            }, entry.BattleId, entry.TurnNumber);
            PublishLocalStatusNow();
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] RemoveReceivedGiftCore failed: {ex.Message}");
        }
    }

    private void RemoveReverseGiftMaps(ReceivedGiftEntry entry, string giftId)
    {
        if (entry.Slot != null && entry.Slot.Pointer != IntPtr.Zero)
        {
            if (_receivedGiftBySlot.TryGetValue(entry.Slot.Pointer, out string? slotGift) && slotGift == giftId)
                _receivedGiftBySlot.Remove(entry.Slot.Pointer);
        }
        if (entry.Go != null && entry.Go.Pointer != IntPtr.Zero)
        {
            if (_receivedGiftByDice.TryGetValue(entry.Go.Pointer, out string? diceGift) && diceGift == giftId)
                _receivedGiftByDice.Remove(entry.Go.Pointer);
        }
    }

    private void EnqueueCleanupSupportState(string reason)
    {
        EnqueueSceneAction(() => CleanupSupportStateNow(reason));
    }

    private void CleanupSupportStateNow(string reason)
    {
        try
        {
            BattleSystem? bs = SafeGameApi.FindBattleSystem();
            // 成功赠出的骰子只归还实体不返能量；未确认/断线的赠骰同时退还手牌与能量，避免永久丢失
            foreach (KeyValuePair<string, SentGiftEntry> pair in _sentGiftedDice.ToList())
            {
                SentGiftEntry entry = pair.Value;
                if (entry.Refunded || entry.Dice == null) continue;
                try
                {
                    bool wasPlaced = entry.Status == "Placed";
                    if (wasPlaced && string.Equals(reason, "next_turn", StringComparison.OrdinalIgnoreCase))
                    {
                        // 留在队友棋盘并打出的赠骰：归还赠出方弃牌堆，绝不塞回手牌多占一张
                        SafeGameApi.ReturnPlayedGiftedDiceToDiscardPile(entry.Dice);
                        entry.Refunded = true;
                        entry.Status = "Discarded";
                        _giftSentToDiscardCount++;
                        _lastReturnedGiftPile = SafeGameApi.GetDicePileLocation(entry.Dice);
                        MelonLogger.Msg($"[CoopBattleAdapter] cleanup returned played gift to discard id={pair.Key} reason={reason} pile={_lastReturnedGiftPile}");
                        CoopDiagnosticsProbe.Record("gift", "returned_to_discard", new
                        {
                            gift_id = pair.Key,
                            dice_type = entry.DiceType,
                            face_value = entry.FaceValue,
                            reason,
                        }, entry.BattleId, entry.TurnNumber);
                    }
                    else
                    {
                        if (!wasPlaced)
                        {
                            SafeGameApi.PurgeGiftedDiceFromAllPiles(entry.Dice);
                            SafeGameApi.RefundGiftedDiceToHand(bs, entry.Dice, entry.EnergyCost);
                            entry.Refunded = true;
                            entry.Status = "Rejected";
                            _giftRefundedToHandCount++;
                            CoopDiagnosticsProbe.Record("gift", "refunded_to_hand", new
                            {
                                gift_id = pair.Key,
                                reason,
                                was_placed = false,
                                energy_refund = entry.EnergyCost,
                            }, entry.BattleId, entry.TurnNumber);
                        }
                        else
                        {
                            // 战斗结束/场景重置时已打出的赠骰只清理临时副本，绝不塞回赠出方手牌；
                            // 整局 CurrentRunDeck 保留，后续战斗牌堆自然重建。
                            SafeGameApi.PurgeGiftedDiceFromAllPiles(entry.Dice);
                            entry.Refunded = true;
                            entry.Status = "Discarded";
                            _giftSentToDiscardCount++;
                            _lastReturnedGiftPile = SafeGameApi.GetDicePileLocation(entry.Dice);
                            CoopDiagnosticsProbe.Record("gift", "played_cleared_on_reset", new
                            {
                                gift_id = pair.Key,
                                reason,
                            }, entry.BattleId, entry.TurnNumber);
                        }
                    }
                    MelonLogger.Msg($"[CoopBattleAdapter] cleanup gift id={pair.Key} wasPlaced={wasPlaced} reason={reason}");
                }
                catch (Exception ex)
                {
                    MelonLogger.Warning($"[CoopBattleAdapter] cleanup return gift {pair.Key} failed: {ex.Message}");
                }
            }
            foreach (KeyValuePair<string, PendingSupportPotion> pair in _pendingSupportPotions.ToList())
            {
                try
                {
                    SafeGameApi.RefundLocalPotion(pair.Value.PotionTitle);
                    MelonLogger.Msg($"[CoopBattleAdapter] cleanup refunded potion id={pair.Key} title={pair.Value.PotionTitle} reason={reason}");
                }
                catch (Exception ex)
                {
                    MelonLogger.Warning($"[CoopBattleAdapter] cleanup refund potion {pair.Key} failed: {ex.Message}");
                }
            }
            var receivedCompressed = new List<string>(_receivedGiftCompressedHistory);
            foreach (KeyValuePair<string, ReceivedGiftEntry> pair in _receivedGiftedDice.ToList())
            {
                ReceivedGiftEntry entry = pair.Value;
                try
                {
                    if (!string.IsNullOrWhiteSpace(entry.CompressedDice)) receivedCompressed.Add(entry.CompressedDice);
                    ActiveDice? goActive = SafeGameApi.TryGetActiveDice(entry.Go);
                    SafeGameApi.DestroyGiftedDiceFromBoard(null, entry.Slot, entry.Go);
                    PurgeReceivedGiftCopies(entry, goActive);
                    _receivedGiftPurgedCount++;
                    CoopDiagnosticsProbe.Record("gift", "receiver_purged", new
                    {
                        gift_id = pair.Key,
                        reason,
                    }, entry.BattleId, entry.TurnNumber);
                }
                catch (Exception ex)
                {
                    MelonLogger.Warning($"[CoopBattleAdapter] cleanup gift {pair.Key} failed: {ex.Message}");
                }
            }
            try
            {
                int foreignRemoved = SafeGameApi.PurgeForeignGiftCopiesFromMainPiles(receivedCompressed, _preGiftLocalPointers);
                if (foreignRemoved > 0)
                    CoopDiagnosticsProbe.Record("gift", "receiver_foreign_copies_purged", new { count = foreignRemoved, reason });
            }
            catch { }
            _receivedGiftedDice.Clear();
            _receivedGiftBySlot.Clear();
            _receivedGiftByDice.Clear();
            _receivedGiftCompressedHistory.Clear();
            _preGiftLocalPointers.Clear();
            _sentGiftedDice.Clear();
            _pendingSupportPotions.Clear();
            _lastBoardSnapshotHash = string.Empty;
            MelonLogger.Msg($"[CoopBattleAdapter] support state cleaned reason={reason}");
            try { PublishLocalStatusNow(); } catch { }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] CleanupSupportStateNow failed: {ex.Message}");
        }
    }

    /// <summary>DevBridge 测试辅助：模拟原生 PlaceInHand / MoveDiceFromBoardToHand 触发受赠骰退还。</summary>
    public bool TryTestReturnReceivedGift(string giftId, string mode, out string message)
    {
        message = string.Empty;
        if (string.IsNullOrWhiteSpace(giftId) || !_receivedGiftedDice.TryGetValue(giftId, out ReceivedGiftEntry? entry) || entry == null)
        {
            message = "received_gift_not_found";
            return false;
        }
        try
        {
            bool useMove = string.Equals(mode, "move", StringComparison.OrdinalIgnoreCase);
            int energyBefore = 0;
            try { DiceManager? dmNow = DiceManager.Instance; if (dmNow != null) energyBefore = dmNow.currentEnergy; } catch { }
            if (useMove)
            {
                DiceManager? dm = DiceManager.Instance;
                if (dm == null) { message = "dice_manager_missing"; return false; }
                ActiveDice? active = entry.Dice ?? SafeGameApi.TryGetActiveDice(entry.Go);
                if (active == null) { message = "gift_active_dice_missing"; return false; }
                dm.MoveDiceFromBoardToHand(active);
            }
            else
            {
                if (entry.Go == null || entry.Go.Pointer == IntPtr.Zero) { message = "gift_go_missing"; return false; }
                entry.Go.PlaceInHand(true);
            }
            int energyAfter = 0;
            try { DiceManager? dmAfter = DiceManager.Instance; if (dmAfter != null) energyAfter = dmAfter.currentEnergy; } catch { }
            MelonLogger.Msg($"[CoopBattleAdapter] test return gift {giftId} mode={mode} energy {energyBefore}->{energyAfter}");
            message = "triggered";
            return true;
        }
        catch (Exception ex)
        {
            message = ex.Message;
            return false;
        }
    }

    /// <summary>DevBridge 测试辅助：把受赠骰子移动到接收方棋盘另一个空位。</summary>
    public bool TryTestMoveReceivedGiftToEmptySlot(string giftId, out int newX, out int newY, out string message)
    {
        newX = -1;
        newY = -1;
        message = string.Empty;
        if (string.IsNullOrWhiteSpace(giftId) || !_receivedGiftedDice.TryGetValue(giftId, out ReceivedGiftEntry? entry) || entry == null)
        {
            message = "received_gift_not_found";
            return false;
        }
        try
        {
            BattleBoard? board = SafeGameApi.FindBattleBoard();
            BattleSystem? bs = SafeGameApi.FindBattleSystem();
            if (board == null || bs == null) { message = "board_or_battle_missing"; return false; }
            Player? player = SafeGameApi.FindActivePlayer(bs);
            if (player == null) { message = "player_missing"; return false; }
            BoardSlot? target = null;
            var slots = board.boardSlots;
            if (slots != null)
            {
                for (int i = 0; i < slots.Count; i++)
                {
                    BoardSlot s = slots[i];
                    if (s == null || s.Pointer == IntPtr.Zero) continue;
                    if (entry.Slot != null && s.Pointer == entry.Slot.Pointer) continue;
                    if (!s.IsSlotActive) continue;
                    bool locked = false;
                    try { locked = s.Locked; } catch { }
                    if (locked) continue;
                    bool empty = false;
                    try { empty = s.IsEmptyAndAvailable(); } catch { }
                    if (empty) { target = s; break; }
                }
            }
            if (target == null) { message = "no_empty_slot"; return false; }
            if (entry.Go == null || entry.Go.Pointer == IntPtr.Zero) { message = "gift_go_missing"; return false; }
            int energyBefore = 0;
            try { DiceManager? dm = DiceManager.Instance; if (dm != null) energyBefore = dm.currentEnergy; } catch { }
            MelonLogger.Msg($"[CoopBattleAdapter] test move gift {giftId} energyBefore={energyBefore} from=({entry.SlotX},{entry.SlotY}) target=({target.coord.x},{target.coord.y})");
            board.PlaceDiceOnBoard(target, entry.Go, player, BattleBoard.PlaceDiceContext.Player);
            int energyAfter = 0;
            try { DiceManager? dm2 = DiceManager.Instance; if (dm2 != null) energyAfter = dm2.currentEnergy; } catch { }
            MelonLogger.Msg($"[CoopBattleAdapter] test move gift {giftId} after place energy={energyAfter} trackedSlot=({entry.SlotX},{entry.SlotY}) goSlot={(entry.Go.CurrentBoardSlot != null ? entry.Go.CurrentBoardSlot.coord.ToString() : "null")}");
            newX = entry.SlotX;
            newY = entry.SlotY;
            message = "triggered";
            return true;
        }
        catch (Exception ex)
        {
            message = ex.Message;
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _deferredSceneActions.Clear();

        GameEventHub.BattleStateChanging -= OnBattleStateChanging;
        GameEventHub.BattleStateChanged -= OnBattleStateChanged;
        GameEventHub.EnemiesSpawned -= OnEnemiesSpawned;
        GameEventHub.EnemySpawned -= OnEnemySpawned;
        GameEventHub.EnemyDamaging -= OnEnemyDamaging;
        GameEventHub.EnemyDying -= OnEnemyDying;
        GameEventHub.FinishTurnClicking -= OnFinishTurnClicking;
        GameEventHub.EnemyBlockChanged -= OnEnemyBlockChanged;
        GameEventHub.EnemyModifierAdded -= OnEnemyModifierAdded;
        GameEventHub.EnemyModifierRemoved -= OnEnemyModifierRemoved;
        GameEventHub.PlayerDeathCompleting -= OnPlayerDeathCompleting;
        GameEventHub.PlayerDamaging -= OnPlayerDamaging;
        GameEventHub.BattleLoseEntering -= OnBattleLoseEntering;
        GameEventHub.BoardSlotClicking -= OnBoardSlotClicking;
        GameEventHub.BoardDiceSelecting -= OnBoardDiceSelecting;
        GameEventHub.BoardSlotCanPlaceChecking -= OnBoardSlotCanPlaceChecking;
        GameEventHub.BoardDicePlacing -= OnBoardDicePlacing;
        GameEventHub.PotionClicking -= OnPotionClicking;
        GameEventHub.BoardDiceReturningToHand -= OnBoardDiceReturningToHand;
        GameEventHub.ActiveDiceReturningToHand -= OnActiveDiceReturningToHand;
        GameEventHub.DiceEnergyReturning -= OnDiceEnergyReturning;

        _session.RunStartReceived -= OnRunStartReceived;
        _session.BattleInitialized -= OnBattleInitialized;
        _session.EnemyStateUpdated -= OnEnemyStateUpdated;
        _session.TurnResolutionReleased -= OnTurnResolutionReleased;
        _session.NextTurnReleased -= OnNextTurnReleased;
        _session.PeerDisconnected -= OnPeerDisconnected;
        _session.EnemySummoned -= OnEnemySummoned;
        _session.EnemyPhaseTurnGranted -= OnEnemyPhaseTurnGranted;
        _session.TeamDefeated -= OnTeamDefeated;
        _session.BattleVictoryReviveReceived -= OnBattleVictoryReviveReceived;
        _session.DonateHealthAppliedReceived -= OnDonateHealthAppliedReceived;
        _session.GiftDicePlaceReceived -= OnGiftDicePlaceReceived;
        _session.GiftDiceAckReceived -= OnGiftDiceAckReceived;
        _session.GiftDiceRejectReceived -= OnGiftDiceRejectReceived;
        _session.SupportPotionReceived -= OnSupportPotionReceived;
        _session.SupportPotionAckReceived -= OnSupportPotionAckReceived;
        _session.SupportPotionRejectReceived -= OnSupportPotionRejectReceived;
        _sentGiftedDice.Clear();
        _receivedGiftedDice.Clear();
        _receivedGiftBySlot.Clear();
        _receivedGiftByDice.Clear();
        _receivedGiftCompressedHistory.Clear();
        _preGiftLocalPointers.Clear();
        _pendingSupportPotions.Clear();
    }
}
