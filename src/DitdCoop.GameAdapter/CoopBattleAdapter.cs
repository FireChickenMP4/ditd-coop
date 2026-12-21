using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using DitdCoop.Core;
using DitdCoop.Protocol;
using DitdFramework;
using Il2Cpp;
using MelonLoader;

namespace DitdCoop.GameAdapter;

/// <summary>
/// 战斗同步桥接层：把游戏事件翻译成 CoopSession 意图，并在主线程把权威快照写回场景。
/// 所有 Unity/IL2CPP 访问均在主线程进行，并通过 SyncGuard 防止远端写回触发再次上报。
/// </summary>
public sealed class CoopBattleAdapter : System.IDisposable
{
    private const double BarrierWatchdogDelaySeconds = 3.0;
    private const double BarrierWatchdogIntervalSeconds = 3.0;

    private readonly CoopSession _session;
    // 逻辑敌人索引 -> IL2CPP 原生指针：尸体移位后仍能精确找到同一实体
    private readonly Dictionary<int, IntPtr> _enemyLogicalToPointer = new();

    private EnemyStateDeltaMessage? _pendingEnemyDelta;
    private int _localBattleSeq;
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
    private bool _disposed;

    public CoopBattleAdapter(CoopSession session)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));

        GameEventHub.BattleStateChanging += OnBattleStateChanging;
        GameEventHub.BattleStateChanged += OnBattleStateChanged;
        GameEventHub.EnemiesSpawned += OnEnemiesSpawned;
        GameEventHub.EnemyDamaging += OnEnemyDamaging;
        GameEventHub.EnemyDying += OnEnemyDying;
        GameEventHub.FinishTurnClicking += OnFinishTurnClicking;

        _session.RunStartReceived += OnRunStartReceived;
        _session.EnemyStateUpdated += OnEnemyStateUpdated;
        _session.TurnResolutionReleased += OnTurnResolutionReleased;
        _session.NextTurnReleased += OnNextTurnReleased;
        _session.PeerDisconnected += OnPeerDisconnected;
    }

    public bool LocalReady => _localReady;
    public bool WaitingEndTurnBarrier => _waitingEndTurnBarrier;
    public string? PeerDisconnectedNotice => _peerDisconnectedNotice;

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
            return waited;
        }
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
            _localBattleSeq = 0;
            _pendingEnemyDelta = null;
            _enemyLogicalToPointer.Clear();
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

            Difficulty.Level diff = Difficulty.Level.D1;
            if (!Enum.TryParse(msg.Difficulty, true, out diff))
                diff = Difficulty.Level.D1;

            if (!SafeGameApi.StartRunProgrammatically(Player.CharacterName.Cinder, diff, skipTransition: true))
                MelonLogger.Warning("[CoopBattleAdapter] StartRunProgrammatically failed on RunStart");
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] OnRunStartReceived failed: {ex.Message}");
        }
    }

    private void OnEnemiesSpawned(object? sender, EnemiesSpawnedEventArgs e)
    {
        try
        {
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

                // 早到的 SelectReady 放行在此时补触发；仅在调用成功后才清标记，防止 UI 尚未就绪时永久丢失
                if (next == BattleSystem.TurnState.SelectDice
                    && _pendingSelectResolutionForTurn >= 0
                    && _pendingSelectResolutionForTurn == ResolveCurrentTurn())
                {
                    if (TryInvokeFinishTurnResolution())
                        _pendingSelectResolutionForTurn = -1;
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

    private void OnBattleStateChanging(object? sender, BattleStateChangeEventArgs e)
    {
        try
        {
            if (_session.State != CoopSessionState.InBattle) return;
            // 断线后不再拦截 StartTurn，存活玩家可继续本地推进
            if (!_session.RemoteConnected) return;
            if (e.NextState != BattleSystem.TurnState.StartTurn) return;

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
            if (_lastEndTurnReportedTurn != currentTurn)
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
            var baseEnemies = new List<BaseEnemyInit>(enemies.Count);
            for (int i = 0; i < enemies.Count; i++)
            {
                Enemy enemy = enemies[i];
                int baseMaxHp = 1;
                int block = 0;
                string name = "Unknown";
                try
                {
                    if (enemy != null)
                    {
                        baseMaxHp = Math.Max(1, enemy.MaxHealth);
                        block = Math.Max(0, enemy.CurrentBlock);
                        name = enemy.EnemyName.ToString();
                    }
                }
                catch (Exception ex)
                {
                    MelonLogger.Warning($"[CoopBattleAdapter] read enemy {i} failed: {ex.Message}");
                }
                baseEnemies.Add(new BaseEnemyInit(i, name, baseMaxHp, block));
            }

            // Host 本地也会收到 EnemyStateUpdated 回调，从而把 N*n+1 血量应用到实体
            _session.HostInitializeBattle(_localBattleSeq, 1, baseEnemies);
        }
        else if (_pendingEnemyDelta != null)
        {
            // Client 在敌人实体生成前可能已收到权威快照，此时立刻补刷缩放后的血量
            ApplyEnemyDeltaToScene(_pendingEnemyDelta);
        }
    }

    private void OnEnemyStateUpdated(EnemyStateDeltaMessage delta)
    {
        try
        {
            ApplyEnemyDeltaToScene(delta);
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] OnEnemyStateUpdated failed: {ex.Message}");
        }
    }

    private void ApplyEnemyDeltaToScene(EnemyStateDeltaMessage delta)
    {
        // 先缓存，供客户端敌人尚未生成时在 EnemiesSpawned/SelectDice 补刷
        _pendingEnemyDelta = delta;

        try
        {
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

                    if (dto.IsDead)
                    {
                        SafeGameApi.SetEnemyHealth(enemy, dto.ScaledMaxHp, 0);
                        SafeGameApi.SetEnemyBlock(enemy, 0);
                        if (!enemy.IsDead)
                            SafeGameApi.KillEnemyAuthoritatively(enemy);
                    }
                    else
                    {
                        SafeGameApi.SetEnemyHealth(enemy, dto.ScaledMaxHp, dto.CurrentHp);
                        SafeGameApi.SetEnemyBlock(enemy, dto.CurrentBlock);
                    }
                }

                // 任意阶段（含 SelectDice 期间 Flash 骰/药水/DebugKill）当权威判定全部敌人阵亡时，
                // 主动将仍停留在战斗进行态的本端 BattleSystem 推进到 DefeatedAllEnemies，防止客机卡死在空场。
                if (delta.AllEnemiesDefeated && ShouldAdvanceToDefeatedAllEnemies(bs.CurrentTurnState))
                {
                    MelonLogger.Msg($"[CoopBattleAdapter] all enemies defeated (state={bs.CurrentTurnState}), advancing to DefeatedAllEnemies");
                    bs.ChangeState(BattleSystem.TurnState.DefeatedAllEnemies);
                }
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] ApplyEnemyDeltaToScene failed: {ex.Message}");
        }
    }

    private Enemy? ResolveEnemyByLogicalIndex(List<Enemy> enemies, int logicalIndex)
    {
        // 优先按建战时的指针映射命中，即使前面敌人死亡导致列表移位也不会错位
        if (logicalIndex >= 0
            && _enemyLogicalToPointer.TryGetValue(logicalIndex, out IntPtr expectedPointer)
            && expectedPointer != IntPtr.Zero)
        {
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
                    // 单个实体指针读取异常不影响继续回退匹配
                }
            }
        }

        if (logicalIndex < 0 || logicalIndex >= enemies.Count) return null;
        return enemies[logicalIndex];
    }

    private int ResolveLogicalEnemyIndex(Enemy? enemy)
    {
        if (enemy == null) return -1;
        try
        {
            IntPtr pointer = enemy.Pointer;
            if (pointer != IntPtr.Zero)
            {
                foreach (KeyValuePair<int, IntPtr> kv in _enemyLogicalToPointer)
                {
                    if (kv.Value == pointer) return kv.Key;
                }
            }
        }
        catch
        {
            // 指针读取失败时回退到扫描当前场景列表
        }

        BattleSystem? bs = SafeGameApi.FindBattleSystem();
        return SafeGameApi.GetEnemyIndex(bs, enemy);
    }

    private void OnEnemyDamaging(object? sender, EnemyDamageEventArgs e)
    {
        try
        {
            // 断线后放行本地伤害，回到可正常打完本场战斗的单人兜底
            if (!_session.RemoteConnected) return;
            if (!_battleRegisteredForCurrentScene || _session.State != CoopSessionState.InBattle || SyncGuard.IsApplyingRemote) return;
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
            // 断线后放行本地死亡，避免单人兜底时敌人无法死亡而卡死
            if (!_session.RemoteConnected) return;
            if (!_battleRegisteredForCurrentScene || _session.State != CoopSessionState.InBattle || SyncGuard.IsApplyingRemote) return;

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

    private void OnFinishTurnClicking(object? sender, FinishTurnClickEventArgs e)
    {
        try
        {
            if (_allowFinishTurnOnce) return;
            if (!_battleRegisteredForCurrentScene || _session.State != CoopSessionState.InBattle) return;
            // 断线后不再拦截 FinishTurn，避免无对端应答时卡死按钮
            if (!_session.RemoteConnected) return;
            if (_session.LatestEnemySnapshot?.AllEnemiesDefeated == true) return;

            e.Cancel = true;
            SetLocalReadyInternal(!_localReady);
            int turn = ResolveCurrentTurn();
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
            SetLocalReadyInternal(false);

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
            MelonLogger.Warning($"[CoopBattleAdapter] OnTurnResolutionReleased failed: {ex.Message}");
        }
    }

    private bool TryInvokeFinishTurnResolution()
    {
        FinishTurnUI? ui = SafeGameApi.FindFinishTurnUI();
        if (ui == null) return false;

        // 仅在放行真实结算期间跳过 Ready 屏障拦截
        _allowFinishTurnOnce = true;
        try
        {
            ui.OnClickFinishTurnButton();
            return true;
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
            // 先用权威快照强制对齐本端敌人，再放行下一回合
            List<EnemyStateDto> enemies = msg.Enemies ?? new List<EnemyStateDto>();
            bool allDefeated = enemies.Count > 0 && enemies.All(en => en.IsDead);
            var delta = new EnemyStateDeltaMessage(
                msg.BattleId,
                _session.LatestEnemySnapshot?.Revision ?? 0,
                new List<EnemyStateDto>(enemies),
                allDefeated,
                msg.StateHash ?? string.Empty);
            ApplyEnemyDeltaToScene(delta);

            _localTurnEnded = false;
            SetWaitingEndTurn(false);
            SetLocalReadyInternal(false);
            _pendingNextTurnReleaseForTurn = -1;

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
            MelonLogger.Warning($"[CoopBattleAdapter] OnNextTurnReleased failed: {ex.Message}");
        }
    }

    /// <summary>
    /// 看门狗由 CoopRuntimeController 每帧驱动：屏障等待超时自动重发并请求 resync，
    /// 同时修复全灭敌人后仍停留在 SelectDice 的空场卡死。
    /// </summary>
    public void UpdateWatchdog()
    {
        if (_disposed) return;
        try
        {
            CheckAllEnemiesDefeatedWhileSelectDice();

            long waitStart = -1;
            if (_localReady && _localReadyWaitStartMs >= 0)
                waitStart = _localReadyWaitStartMs;
            if (_waitingEndTurnBarrier && _endTurnWaitStartMs >= 0
                && (waitStart < 0 || _endTurnWaitStartMs < waitStart))
                waitStart = _endTurnWaitStartMs;
            if (waitStart < 0) return;

            long now = Environment.TickCount64;
            double waitedSec = (now - waitStart) / 1000.0;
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

    /// <summary>解除本地 FinishTurn/StartTurn 拦截；若卡在 EndTurn 则安全放行到 StartTurn。</summary>
    public void ForceUnlockLocalBarriers(string reason)
    {
        try
        {
            SetLocalReadyInternal(false);
            SetWaitingEndTurn(false);
            _allowFinishTurnOnce = false;
            _localTurnEnded = false;
            _lastEndTurnReportedTurn = -1;
            _pendingNextTurnReleaseForTurn = -1;
            _pendingSelectResolutionForTurn = -1;
            _lastWatchdogActionMs = long.MinValue;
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
        using (SyncGuard.ApplyingRemote())
        {
            bs.ChangeState(BattleSystem.TurnState.DefeatedAllEnemies);
        }
    }

    private void OnPeerDisconnected(string reason)
    {
        try
        {
            _peerDisconnectedNotice = "Peer disconnected - barriers unlocked";
            ForceUnlockLocalBarriers($"peer_disconnected:{reason}");
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopBattleAdapter] OnPeerDisconnected failed: {ex.Message}");
        }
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

    private void ResetBattleSceneState()
    {
        _battleRegisteredForCurrentScene = false;
        _enemyLogicalToPointer.Clear();
        SetLocalReadyInternal(false);
        SetWaitingEndTurn(false);
        _allowFinishTurnOnce = false;
        _allowNextTurnOnce = false;
        _lastEndTurnReportedTurn = -1;
        _localTurnEnded = false;
        _pendingNextTurnReleaseForTurn = -1;
        _pendingSelectResolutionForTurn = -1;
        _pendingEnemyDelta = null;
        _lastWatchdogActionMs = long.MinValue;
    }

    private int ResolveCurrentTurn()
    {
        int gameTurn = SafeGameApi.GetCurrentTurnNumber(SafeGameApi.FindBattleSystem());
        if (gameTurn > 0) return gameTurn;
        return Math.Max(1, _session.CurrentTurnNumber);
    }

    /// <summary>按当前场景敌人状态计算 FNV-1a 哈希，供 EndTurn 屏障随释放消息上报。</summary>
    private string ComputeLocalHash()
    {
        try
        {
            BattleSystem? bs = SafeGameApi.FindBattleSystem();
            if (bs == null)
                return _session.LatestEnemySnapshot?.StateHash ?? string.Empty;

            List<Enemy> enemies = SafeGameApi.GetActiveEnemies(bs);
            if (enemies.Count == 0)
                return _session.LatestEnemySnapshot?.StateHash ?? string.Empty;

            const ulong offset = 14695981039346656037UL;
            const ulong prime = 1099511628211UL;
            ulong hash = offset;
            hash = MixInt32(hash, _session.CurrentBattleId, prime);
            hash = MixInt32(hash, enemies.Count, prime);
            for (int i = 0; i < enemies.Count; i++)
            {
                Enemy enemy = enemies[i];
                int maxHp = 0;
                int hp = 0;
                int block = 0;
                bool dead = false;
                try
                {
                    if (enemy != null)
                    {
                        maxHp = enemy.MaxHealth;
                        hp = enemy.CurrentHealth;
                        block = enemy.CurrentBlock;
                        dead = enemy.IsDead;
                    }
                }
                catch
                {
                    // 单个实体异常不影响整局哈希计算
                }
                hash = MixInt32(hash, i, prime);
                hash = MixInt32(hash, maxHp, prime);
                hash = MixInt32(hash, hp, prime);
                hash = MixInt32(hash, block, prime);
                hash = MixByte(hash, (byte)(dead ? 1 : 0), prime);
            }
            return hash.ToString("x16", CultureInfo.InvariantCulture);
        }
        catch
        {
            return _session.LatestEnemySnapshot?.StateHash ?? string.Empty;
        }
    }

    private static ulong MixInt32(ulong hash, int value, ulong prime)
    {
        uint bits = unchecked((uint)value);
        for (int i = 0; i < 4; i++)
            hash = MixByte(hash, (byte)(bits >> (i * 8)), prime);
        return hash;
    }

    private static ulong MixByte(ulong hash, byte value, ulong prime)
    {
        hash ^= value;
        hash *= prime;
        return hash;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        GameEventHub.BattleStateChanging -= OnBattleStateChanging;
        GameEventHub.BattleStateChanged -= OnBattleStateChanged;
        GameEventHub.EnemiesSpawned -= OnEnemiesSpawned;
        GameEventHub.EnemyDamaging -= OnEnemyDamaging;
        GameEventHub.EnemyDying -= OnEnemyDying;
        GameEventHub.FinishTurnClicking -= OnFinishTurnClicking;

        _session.RunStartReceived -= OnRunStartReceived;
        _session.EnemyStateUpdated -= OnEnemyStateUpdated;
        _session.TurnResolutionReleased -= OnTurnResolutionReleased;
        _session.NextTurnReleased -= OnNextTurnReleased;
        _session.PeerDisconnected -= OnPeerDisconnected;
    }
}
