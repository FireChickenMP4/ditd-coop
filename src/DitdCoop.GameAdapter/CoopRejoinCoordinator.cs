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
/// Client 断线重连恢复协调器：收到 Host 权威 RunRejoinSnapshot 后，
/// 依次执行隔离存档恢复/降级重开、等待场景、必要时进入目标战斗、对齐敌人快照并回报 RejoinComplete。
/// </summary>
public sealed class CoopRejoinCoordinator : System.IDisposable
{
    private const long SceneTimeoutMs = 20000;
    private const long PollIntervalMs = 150;
    private const long EnterBattleRetryMs = 600;

    private enum Phase
    {
        Idle,
        Preparing,
        WaitingScene,
        Complete,
        Failed,
    }

    private readonly CoopRuntimeController _controller;
    private readonly CoopSession _session;
    private readonly CoopBattleAdapter _battleAdapter;
    private readonly CoopRunAdapter _runAdapter;
    private Phase _phase = Phase.Idle;
    private RunRejoinSnapshotMessage? _snapshot;
    private long _startedMs;
    private long _lastPollMs;
    private long _lastEnterAttemptMs;
    private bool _usedLocalSave;
    private string _lastError = string.Empty;
    private int _appliedRevision;
    private string _appliedHash = string.Empty;
    private bool _disposed;

    public CoopRejoinCoordinator(
        CoopRuntimeController controller,
        CoopSession session,
        CoopBattleAdapter battleAdapter,
        CoopRunAdapter runAdapter)
    {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _battleAdapter = battleAdapter ?? throw new ArgumentNullException(nameof(battleAdapter));
        _runAdapter = runAdapter ?? throw new ArgumentNullException(nameof(runAdapter));
        _session.RunRejoinSnapshotReceived += OnRunRejoinSnapshotReceived;
    }

    public string StateName => _phase.ToString().ToLowerInvariant();
    public bool UsedLocalSave => _usedLocalSave;
    public string LastError => _lastError;
    public int AppliedRevision => _appliedRevision;
    public string AppliedHash => _appliedHash;
    public bool IsRejoinActive => _phase == Phase.Preparing || _phase == Phase.WaitingScene;

    private void OnRunRejoinSnapshotReceived(RunRejoinSnapshotMessage message)
    {
        if (_disposed || _session.IsHost || message == null) return;
        _snapshot = message;
        _phase = Phase.Preparing;
        _lastError = string.Empty;
        _usedLocalSave = false;
        _appliedRevision = 0;
        _appliedHash = string.Empty;
        _startedMs = Environment.TickCount64;
        _lastPollMs = 0;
        _lastEnterAttemptMs = 0;
        RunRejoinSnapshotMessage captured = message;
        DitdFrameworkMod.Dispatcher.Enqueue(() => BeginRestore(captured));
        MelonLogger.Msg($"[CoopRejoin] snapshot received seed={message.SessionSeed} battle={(message.ActiveBattle?.BattleId ?? 0)} coord=({message.CurrentCoordX},{message.CurrentCoordY})");
        CoopDiagnosticsProbe.Record("net", "rejoin_snapshot_applied", new
        {
            seed = message.SessionSeed,
            battle_id = message.ActiveBattle?.BattleId ?? 0,
            coord = new[] { message.CurrentCoordX, message.CurrentCoordY },
            turn = message.ActiveBattle?.TurnNumber ?? 0,
        }, message.ActiveBattle?.BattleId ?? 0, message.ActiveBattle?.TurnNumber ?? 0, message.ActiveBattle?.EnemyRevision ?? 0);
    }

    private void BeginRestore(RunRejoinSnapshotMessage snapshot)
    {
        if (_disposed) return;
        try
        {
            SeedOverrideService.SetForcedSeed(snapshot.SessionSeed);
            _usedLocalSave = SafeGameApi.TryLoadCoopActiveRun(snapshot.SessionSeed, out string loadError);
            if (!_usedLocalSave)
            {
                MelonLogger.Warning($"[CoopRejoin] isolated save restore failed ({loadError}), falling back to fresh run with same seed");
                int localId = _session.LocalPlayerId.Value;
                string charName = "Cinder";
                if (snapshot.Players != null)
                {
                    foreach (LobbyPlayerInfo p in snapshot.Players)
                    {
                        if (p.PlayerId == localId) { charName = p.CharacterName; break; }
                    }
                }
                Player.CharacterName character = Player.CharacterName.Cinder;
                if (!Enum.TryParse(charName, true, out character))
                    character = Player.CharacterName.Cinder;
                Difficulty.Level difficulty = Difficulty.Level.D1;
                if (!Enum.TryParse(snapshot.Difficulty, true, out difficulty))
                    difficulty = Difficulty.Level.D1;
                if (!SafeGameApi.StartRunProgrammatically(character, difficulty, skipTransition: true))
                {
                    Fail("fallback_run_start_failed");
                    return;
                }
            }
            _phase = Phase.WaitingScene;
            _startedMs = Environment.TickCount64;
            _lastPollMs = 0;
            MelonLogger.Msg($"[CoopRejoin] restore started usedLocalSave={_usedLocalSave} seed={snapshot.SessionSeed} battle={(snapshot.ActiveBattle?.BattleId ?? 0)}");
            CoopDiagnosticsProbe.Record("net", "rejoin_start", new
            {
                used_local_save = _usedLocalSave,
                seed = snapshot.SessionSeed,
                battle_id = snapshot.ActiveBattle?.BattleId ?? 0,
            }, snapshot.ActiveBattle?.BattleId ?? 0, snapshot.ActiveBattle?.TurnNumber ?? 0);
        }
        catch (Exception ex)
        {
            Fail($"begin_restore_exception:{ex.Message}");
        }
    }

    public void Update()
    {
        if (_disposed) return;
        if (_phase != Phase.WaitingScene && _phase != Phase.Preparing) return;
        try
        {
            long now = Environment.TickCount64;
            if (_phase == Phase.Preparing) return;
            if (now - _lastPollMs < PollIntervalMs) return;
            _lastPollMs = now;
            if (now - _startedMs > SceneTimeoutMs)
            {
                Fail("rejoin_scene_timeout");
                return;
            }
            RunRejoinSnapshotMessage? snapshot = _snapshot;
            if (snapshot == null)
            {
                Fail("missing_snapshot");
                return;
            }

            if (snapshot.ActiveBattle == null)
            {
                UpdateNonBattleRestore(snapshot, now);
                return;
            }
            UpdateBattleRestore(snapshot, now);
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopRejoin] Update failed: {ex.Message}");
        }
    }

    private void UpdateNonBattleRestore(RunRejoinSnapshotMessage snapshot, long now)
    {
        MapStatusSnapshot status = SafeGameApi.ReadMapStatus();
        if (IsMapInteractive(status))
        {
            if ((status.CurrentX != snapshot.CurrentCoordX || status.CurrentY != snapshot.CurrentCoordY)
                && now - _lastEnterAttemptMs >= EnterBattleRetryMs)
            {
                _lastEnterAttemptMs = now;
                int targetX = snapshot.CurrentCoordX;
                int targetY = snapshot.CurrentCoordY;
                int curX = status.CurrentX;
                int curY = status.CurrentY;
                bool clicked = false;
                string err = string.Empty;
                using (SyncGuard.ApplyingRemote())
                {
                    clicked = SafeGameApi.TryClickMapTileByCoord(targetX, targetY, out _, out err);
                    if (!clicked)
                    {
                        // 离线期间 Host 可能已前进多格：从当前可选邻居中选更接近目标的下一格逐格追赶。
                        MapTileSummary? step = null;
                        int bestDistance = Math.Abs(curX - targetX) + Math.Abs(curY - targetY);
                        if (status.NextSelectableTiles != null)
                        {
                            foreach (MapTileSummary tile in status.NextSelectableTiles)
                            {
                                int distance = Math.Abs(tile.X - targetX) + Math.Abs(tile.Y - targetY);
                                if (distance >= bestDistance) continue;
                                bestDistance = distance;
                                step = tile;
                            }
                        }
                        if (step != null)
                            clicked = SafeGameApi.TryClickMapTileByCoord(step.X, step.Y, out _, out err);
                    }
                }
                MelonLogger.Msg($"[CoopRejoin] catch-up map move from ({curX},{curY}) -> ({targetX},{targetY}) clicked={clicked} err={err}");
                return;
            }
            CompleteRejoin(snapshot.ActiveBattle?.BattleId ?? 0, 0, string.Empty);
        }
    }

    private void UpdateBattleRestore(RunRejoinSnapshotMessage snapshot, long now)
    {
        BattleRejoinSnapshot battle = snapshot.ActiveBattle!;
        BattleSystem? bs = SafeGameApi.FindBattleSystem();
        if (bs != null)
        {
            List<Enemy> enemies = SafeGameApi.GetActiveEnemies(bs);
            BattleSystem.TurnState state = bs.CurrentTurnState;
            bool readyForAlign = enemies.Count > 0 && state != BattleSystem.TurnState.None
                && state != BattleSystem.TurnState.Intro
                && state != BattleSystem.TurnState.DefeatedAllEnemies
                && state != BattleSystem.TurnState.WinBattle
                && state != BattleSystem.TurnState.LoseBattle;
            if (readyForAlign)
            {
                if (_battleAdapter.TryApplyRejoinBattleSnapshot(snapshot, out int battleId, out long revision, out string stateHash))
                {
                    CompleteRejoin(battleId, revision, stateHash);
                    return;
                }
            }
        }

        MapStatusSnapshot mapStatus = SafeGameApi.ReadMapStatus();
        if (IsMapInteractive(mapStatus) && now - _lastEnterAttemptMs >= EnterBattleRetryMs)
        {
            _lastEnterAttemptMs = now;
            using (SyncGuard.ApplyingRemote())
            {
                bool clicked = SafeGameApi.TryClickMapTileByCoord(
                    snapshot.CurrentCoordX,
                    snapshot.CurrentCoordY,
                    out string tileType,
                    out string error);
                if (clicked)
                    MelonLogger.Msg($"[CoopRejoin] re-entering battle tile ({snapshot.CurrentCoordX},{snapshot.CurrentCoordY}) type={tileType}");
                else
                    MelonLogger.Warning($"[CoopRejoin] enter battle tile failed ({snapshot.CurrentCoordX},{snapshot.CurrentCoordY}): {error} map_state={mapStatus.MapState} game_state={mapStatus.GameState}");
            }
        }
    }

    private static bool IsMapInteractive(MapStatusSnapshot status)
    {
        if (status == null) return false;
        string mapState = status.MapState ?? string.Empty;
        return string.Equals(mapState, "SelectTile", StringComparison.OrdinalIgnoreCase)
            || string.Equals(mapState, "MovePlayer", StringComparison.OrdinalIgnoreCase);
    }

    private void CompleteRejoin(int battleId, long revision, string stateHash)
    {
        _appliedRevision = (int)Math.Min(int.MaxValue, Math.Max(0, revision));
        _appliedHash = stateHash ?? string.Empty;
        _phase = Phase.Complete;
        _session.SendRejoinComplete(battleId, revision, stateHash, _usedLocalSave);
        _session.ResendPendingNodeBarrierState();
        MelonLogger.Msg($"[CoopRejoin] complete battle={battleId} revision={revision} usedLocalSave={_usedLocalSave} hash={stateHash}");
        CoopDiagnosticsProbe.Record("net", "rejoin_complete", new
        {
            battle_id = battleId,
            revision,
            used_local_save = _usedLocalSave,
            state_hash = stateHash ?? string.Empty,
        }, battleId, _session.CurrentTurnNumber, revision);
    }

    private void Fail(string error)
    {
        _lastError = error;
        _phase = Phase.Failed;
        _session.AbortRejoin(error);
        MelonLogger.Warning($"[CoopRejoin] failed: {error}");
        CoopDiagnosticsProbe.Record("net", "rejoin_failed", new { error });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _session.RunRejoinSnapshotReceived -= OnRunRejoinSnapshotReceived;
    }
}
