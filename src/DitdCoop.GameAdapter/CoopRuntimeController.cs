using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using DitdCoop.Core;
using DitdCoop.Protocol;
using DitdCoop.Transport.Lan;
using DitdFramework;
using Il2Cpp;
using MelonLoader;

namespace DitdCoop.GameAdapter;

/// <summary>
/// 联机运行时控制器：管理会话与传输层生命周期、主线程帧泵、状态查询及 DevBridge 命令注册。
/// 命令统一返回单行 JSON，便于自动化脚本直接解析。
/// </summary>
public sealed class CoopRuntimeController
{
    private const int DefaultPort = 17900;
    private const long StatusPushIntervalMs = 500;

    private ITransport? _transport;
    private CoopSession? _session;
    private CoopBattleAdapter? _battleAdapter;
    private string _role = "offline";
    private int _boundPort;
    private string? _lastError;
    private long _lastStatusPushMs;

    public CoopRuntimeController()
    {
        CommandBridgeRegistry.Register("coop_host", args => SafeCommand(() => HostCommand(args)));
        CommandBridgeRegistry.Register("coop_join", args => SafeCommand(() => JoinCommand(args)));
        CommandBridgeRegistry.Register("coop_start", args => SafeCommand(() => StartCommand(args)));
        CommandBridgeRegistry.Register("coop_ready", args => SafeCommand(() => ReadyCommand(args)));
        CommandBridgeRegistry.Register("coop_stop", _ => SafeCommand(StopCommand));
        CommandBridgeRegistry.Register("coop_resync", _ => SafeCommand(ResyncCommand));
        CommandBridgeRegistry.Register("coop_unlock", _ => SafeCommand(UnlockCommand));
        CommandBridgeRegistry.Register("coop_status", _ => SafeCommand(GetStatusJson));
    }

    public CoopSession? Session => _session;
    public CoopBattleAdapter? BattleAdapter => _battleAdapter;

    public void OnUpdate()
    {
        try
        {
            _session?.Tick();
            _battleAdapter?.UpdateWatchdog();
            TryPushLocalStatusThrottled();
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopRuntime] OnUpdate failed: {ex.Message}");
        }
    }

    public void Shutdown()
    {
        try
        {
            StopActiveSession(waitForStop: true);
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopRuntime] Shutdown stop failed: {ex.Message}");
        }

        try
        {
            SeedOverrideService.SetForcedSeed(null);
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopRuntime] clear forced seed failed: {ex.Message}");
        }

        try
        {
            if (ProfileAndComplianceService.IsIsolationEnabled)
                ProfileAndComplianceService.DisableProfileIsolation();
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopRuntime] disable profile isolation failed: {ex.Message}");
        }
    }

    public string StartHost(int port)
    {
        if (port < 0 || port > 65535)
            return ErrorJson("host port must be between 0 and 65535");

        StopActiveSession(waitForStop: true);
        ProfileAndComplianceService.EnableProfileIsolation(
            "COOP",
            forceAllUnlocked: true,
            blockAchievementsAndLeaderboards: true);

        LanTcpTransport transport = LanTcpTransport.CreateHost(IPAddress.Any, port);
        var session = new CoopSession(transport, isHost: true, localPlayerName: "Host");
        var adapter = new CoopBattleAdapter(session);
        session.LogMessage += OnSessionLog;

        try
        {
            session.StartAsync().GetAwaiter().GetResult();
        }
        catch
        {
            session.LogMessage -= OnSessionLog;
            adapter.Dispose();
            try { session.StopAsync().GetAwaiter().GetResult(); } catch { }
            throw;
        }

        _transport = transport;
        _session = session;
        _battleAdapter = adapter;
        _role = "host";
        _boundPort = transport.BoundPort;
        _lastError = null;
        _lastStatusPushMs = 0;

        return Json(new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["role"] = "host",
            ["port"] = _boundPort,
        });
    }

    public string StartJoin(string host, int port)
    {
        if (string.IsNullOrWhiteSpace(host))
            return ErrorJson("host is required");
        if (port < 1 || port > 65535)
            return ErrorJson("client port must be between 1 and 65535");

        StopActiveSession(waitForStop: true);
        ProfileAndComplianceService.EnableProfileIsolation(
            "COOP",
            forceAllUnlocked: true,
            blockAchievementsAndLeaderboards: true);

        string targetHost = host.Trim();
        LanTcpTransport transport = LanTcpTransport.CreateClient(targetHost, port);
        var session = new CoopSession(transport, isHost: false, localPlayerName: "Client");
        var adapter = new CoopBattleAdapter(session);
        session.LogMessage += OnSessionLog;

        _transport = transport;
        _session = session;
        _battleAdapter = adapter;
        _role = "client";
        _boundPort = 0;
        _lastError = null;
        _lastStatusPushMs = 0;

        // 后台线程只做 TCP Socket 握手，不触碰会话状态与 _nextSeq；
        // 建连后的 Hello 由主线程 Tick() 自动发送，避免与主线程并发竞争。
        _ = Task.Run(async () =>
        {
            try
            {
                await transport.StartAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                DitdFrameworkMod.Dispatcher.Enqueue(() =>
                {
                    if (ReferenceEquals(_session, session))
                        _lastError = ex.Message;
                });
            }
        });

        return Json(new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["role"] = "client",
            ["host"] = targetHost,
            ["port"] = port,
        });
    }

    public string RequestStartRun(int? seed, string? difficulty)
    {
        CoopSession? session = _session;
        if (session == null)
            return ErrorJson("no active session");
        if (!session.IsHost)
            return ErrorJson("only host can start run");
        if (session.State != CoopSessionState.Lobby)
            return ErrorJson("run can only be started from lobby");

        int actualSeed = seed ?? Random.Shared.Next(1000, int.MaxValue);
        if (actualSeed == -1 || actualSeed == 999)
            return ErrorJson("seed must not be -1 or 999");

        string diff = string.IsNullOrWhiteSpace(difficulty) ? "D1" : difficulty.Trim();
        session.RequestStartRun(actualSeed, diff);
        return Json(new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["seed"] = actualSeed,
            ["difficulty"] = diff,
        });
    }

    public bool ToggleOrSetReady(bool? requested)
    {
        CoopBattleAdapter? adapter = _battleAdapter;
        if (adapter == null)
            throw new InvalidOperationException("no active battle adapter");

        bool target = requested ?? !adapter.LocalReady;
        return adapter.SetLocalTurnReady(target);
    }

    public void StopAllAndRestore()
    {
        StopActiveSession(waitForStop: true);
        try
        {
            SeedOverrideService.SetForcedSeed(null);
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopRuntime] clear forced seed failed: {ex.Message}");
        }
        try
        {
            ProfileAndComplianceService.DisableProfileIsolation();
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopRuntime] disable profile isolation failed: {ex.Message}");
        }
    }

    public void ForceResync()
    {
        CoopBattleAdapter? adapter = _battleAdapter;
        if (adapter != null)
        {
            adapter.ForceResync();
            return;
        }
        _session?.RequestResync("manual_ui");
    }

    public void ForceUnlockLocalBarriers(string reason)
    {
        _battleAdapter?.ForceUnlockLocalBarriers(reason);
    }

    public string GetStatusJson()
    {
        CoopSession? session = _session;
        string forceMode = string.Empty;
        try
        {
            forceMode = Unlockables.ForceMode.ToString();
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopRuntime] read Unlockables.ForceMode failed: {ex.Message}");
        }

        int availableCharacters = 0;
        try
        {
            availableCharacters = SafeGameApi.GetAvailableCharacterCount();
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopRuntime] GetAvailableCharacterCount failed: {ex.Message}");
        }

        string sessionError = session?.LastError ?? string.Empty;
        string lastError = !string.IsNullOrWhiteSpace(sessionError) ? sessionError : (_lastError ?? string.Empty);

        var enemies = new List<Dictionary<string, object?>>();
        IReadOnlyList<EnemyStateDto>? snapshotEnemies = session?.LatestEnemySnapshot?.Enemies;
        if (snapshotEnemies != null)
        {
            foreach (EnemyStateDto dto in snapshotEnemies)
            {
                enemies.Add(new Dictionary<string, object?>
                {
                    ["index"] = dto.Index,
                    ["name"] = dto.Name,
                    ["base_max_hp"] = dto.BaseMaxHp,
                    ["scaled_max_hp"] = dto.ScaledMaxHp,
                    ["hp"] = dto.CurrentHp,
                    ["block"] = dto.CurrentBlock,
                    ["dead"] = dto.IsDead,
                });
            }
        }

        var teammates = new List<Dictionary<string, object?>>();
        if (session != null)
        {
            foreach (TeammateStatusMessage status in session.Teammates.Values.OrderBy(t => t.PlayerId))
            {
                teammates.Add(new Dictionary<string, object?>
                {
                    ["player_id"] = status.PlayerId,
                    ["hp"] = status.Hp,
                    ["max_hp"] = status.MaxHp,
                    ["block"] = status.Block,
                    ["energy"] = status.Energy,
                    ["hand_count"] = status.HandCount,
                    ["board_count"] = status.BoardCount,
                    ["is_downed"] = status.IsDowned,
                    ["is_ready"] = status.IsReady,
                });
            }
        }

        var payload = new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["active"] = session != null && session.State != CoopSessionState.Disconnected,
            ["role"] = _role,
            ["state"] = session?.State.ToString() ?? "Disconnected",
            ["local_player_id"] = session?.LocalPlayerId.Value ?? 0,
            ["remote_connected"] = session?.RemoteConnected ?? false,
            ["bound_port"] = _boundPort,
            ["session_seed"] = session?.SessionSeed ?? 0,
            ["battle_id"] = session?.CurrentBattleId ?? 0,
            ["turn"] = session?.CurrentTurnNumber ?? 0,
            ["local_ready"] = _battleAdapter?.LocalReady ?? false,
            ["waiting_end_turn"] = _battleAdapter?.WaitingEndTurnBarrier ?? false,
            ["barrier_wait_sec"] = _battleAdapter != null ? Math.Round(_battleAdapter.BarrierWaitSeconds, 3) : 0d,
            ["peer_disconnected_reason"] = session?.PeerDisconnectedReason ?? string.Empty,
            ["isolation_enabled"] = ProfileAndComplianceService.IsIsolationEnabled,
            ["unlock_force_mode"] = forceMode,
            ["available_characters"] = availableCharacters,
            ["last_error"] = lastError,
            ["enemies"] = enemies,
            ["teammates"] = teammates,
        };

        return Json(payload);
    }

    private string HostCommand(string[] args)
    {
        int port = ParsePort(args, 0, DefaultPort, allowZero: true, argName: "port");
        return StartHost(port);
    }

    private string JoinCommand(string[] args)
    {
        if (args.Length < 1 || string.IsNullOrWhiteSpace(args[0]))
            return ErrorJson("usage: coop_join <host> [port]");
        int port = ParsePort(args, 1, DefaultPort, allowZero: false, argName: "port");
        return StartJoin(args[0], port);
    }

    private string StartCommand(string[] args)
    {
        int? seed = null;
        if (args.Length > 0)
        {
            if (!int.TryParse(args[0], out int parsedSeed))
                return ErrorJson("seed must be an integer");
            seed = parsedSeed;
        }
        string? difficulty = args.Length > 1 ? args[1] : null;
        return RequestStartRun(seed, difficulty);
    }

    private string ReadyCommand(string[] args)
    {
        if (_battleAdapter == null)
            return ErrorJson("no active session");

        bool? requested = null;
        if (args.Length > 0)
        {
            if (!bool.TryParse(args[0], out bool parsed))
                return ErrorJson("usage: coop_ready [true|false]");
            requested = parsed;
        }
        bool ready = ToggleOrSetReady(requested);
        return Json(new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["ready"] = ready,
        });
    }

    private string StopCommand()
    {
        StopAllAndRestore();
        return Json(new Dictionary<string, object?>
        {
            ["ok"] = true,
        });
    }

    private string ResyncCommand()
    {
        if (_session == null)
            return ErrorJson("no active session");
        ForceResync();
        return Json(new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["resynced"] = true,
        });
    }

    private string UnlockCommand()
    {
        if (_battleAdapter == null)
            return ErrorJson("no active battle adapter");
        ForceUnlockLocalBarriers("cmd");
        return Json(new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["unlocked"] = true,
        });
    }

    private static int ParsePort(string[] args, int index, int defaultPort, bool allowZero, string argName)
    {
        if (args.Length <= index) return defaultPort;
        if (!int.TryParse(args[index], out int port))
            throw new ArgumentException($"{argName} must be an integer");
        int min = allowZero ? 0 : 1;
        if (port < min || port > 65535)
            throw new ArgumentOutOfRangeException(argName, port, $"{argName} must be between {min} and 65535");
        return port;
    }

    private static string SafeCommand(Func<string> action)
    {
        try
        {
            return action();
        }
        catch (Exception ex)
        {
            return ErrorJson(ex.Message);
        }
    }

    private static string ErrorJson(string message)
    {
        return Json(new Dictionary<string, object?>
        {
            ["ok"] = false,
            ["error"] = message ?? string.Empty,
        });
    }

    private static string Json(Dictionary<string, object?> payload)
    {
        return JsonSerializer.Serialize(payload);
    }

    private void OnSessionLog(string message)
    {
        MelonLogger.Msg($"[CoopSession] {message}");
    }

    private void StopActiveSession(bool waitForStop)
    {
        CoopSession? session = _session;
        CoopBattleAdapter? adapter = _battleAdapter;

        _session = null;
        _battleAdapter = null;
        _transport = null;
        _role = "offline";
        _boundPort = 0;
        _lastStatusPushMs = 0;

        if (session != null)
        {
            session.LogMessage -= OnSessionLog;
        }

        try
        {
            adapter?.Dispose();
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopRuntime] dispose battle adapter failed: {ex.Message}");
        }

        if (session != null)
        {
            try
            {
                Task stopTask = session.StopAsync();
                if (waitForStop)
                    stopTask.GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[CoopRuntime] stop session failed: {ex.Message}");
            }
        }
    }

    private void TryPushLocalStatusThrottled()
    {
        CoopSession? session = _session;
        if (session == null || session.State != CoopSessionState.InBattle) return;

        long now = Environment.TickCount64;
        if (now - _lastStatusPushMs < StatusPushIntervalMs) return;
        _lastStatusPushMs = now;

        try
        {
            BattleSystem? bs = SafeGameApi.FindBattleSystem();
            if (bs == null) return;

            Player? player = bs.Player;
            if (player == null)
            {
                BattleInfo? info = bs.battleInfo;
                player = info?.player;
            }
            if (player == null) return;

            int energy = 0;
            int handCount = 0;
            int boardCount = 0;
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
                MelonLogger.Warning($"[CoopRuntime] read DiceManager for status failed: {ex.Message}");
            }

            var status = new TeammateStatusMessage(
                session.LocalPlayerId.Value,
                Math.Max(0, player.CurrentHealth),
                Math.Max(0, player.MaxHealth),
                Math.Max(0, player.CurrentBlock),
                energy,
                handCount,
                boardCount,
                player.IsDead,
                _battleAdapter?.LocalReady ?? false);
            session.PublishLocalStatus(status);
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopRuntime] push teammate status failed: {ex.Message}");
        }
    }
}
