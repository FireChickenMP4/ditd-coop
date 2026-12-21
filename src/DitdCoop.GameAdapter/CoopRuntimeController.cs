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
        CommandBridgeRegistry.Register("coop_attack_order", args => SafeCommand(() => AttackOrderCommand(args)));
        CommandBridgeRegistry.Register("coop_donate", args => SafeCommand(() => DonateCommand(args)));
        CommandBridgeRegistry.Register("coop_down_self", _ => SafeCommand(DownSelfCommand));
        CommandBridgeRegistry.Register("coop_summon", args => SafeCommand(() => SummonCommand(args)));
        CommandBridgeRegistry.Register("coop_add_modifier", args => SafeCommand(() => AddModifierCommand(args)));
        CommandBridgeRegistry.Register("coop_set_block", args => SafeCommand(() => SetBlockCommand(args)));
        CommandBridgeRegistry.Register("coop_kill_all", _ => SafeCommand(KillAllCommand));
    }

    public CoopSession? Session => _session;
    public CoopBattleAdapter? BattleAdapter => _battleAdapter;

    public void OnUpdate()
    {
        try
        {
            _session?.Tick();
            _battleAdapter?.ProcessDeferredActions();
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

        LanTcpTransport? transport = null;
        CoopSession? session = null;
        CoopBattleAdapter? adapter = null;
        try
        {
            transport = LanTcpTransport.CreateHost(IPAddress.Any, port);
            session = new CoopSession(transport, isHost: true, localPlayerName: "Host");
            adapter = new CoopBattleAdapter(session);
            session.LogMessage += OnSessionLog;
            session.StartAsync().GetAwaiter().GetResult();
        }
        catch
        {
            if (session != null) session.LogMessage -= OnSessionLog;
            adapter?.Dispose();
            if (session != null)
            {
                try { session.StopAsync().GetAwaiter().GetResult(); } catch { }
            }
            RestoreProfileIsolationIfInactive();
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
                    if (!ReferenceEquals(_session, session)) return;
                    _lastError = ex.Message;
                    MelonLogger.Warning($"[CoopRuntime] client connect failed: {ex.Message}");
                    // 连接失败时清理残留会话与适配器，避免界面长期停在半连接状态
                    StopActiveSession(waitForStop: false);
                    RestoreProfileIsolationIfInactive();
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
        if (actualSeed < 0 || actualSeed == 999)
            return ErrorJson("seed must be non-negative and not 999");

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

    /// <summary>Host 调整受击顺序：轮转队列并广播，用于 UI 与调试命令。</summary>
    public bool SwapOrRotateAttackOrder()
    {
        try
        {
            CoopSession? session = _session;
            if (session == null || !session.IsHost) return false;
            IReadOnlyList<int> current = session.AttackOrder;
            if (current == null || current.Count < 2) return false;
            List<int> rotated = current.Skip(1).Concat(current.Take(1)).ToList();
            session.SetAttackOrder(rotated);
            return true;
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            MelonLogger.Warning($"[CoopRuntime] SwapOrRotateAttackOrder failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>发起战后 1:1 无损匀血：先刷新本端最新血量，再交由 Host 裁决。</summary>
    public string RequestDonateHealth(int toPlayerId, int amount)
    {
        CoopSession? session = _session;
        if (session == null) throw new InvalidOperationException("no active session");
        if (toPlayerId <= 0) throw new ArgumentException("toPlayerId must be positive", nameof(toPlayerId));
        if (toPlayerId == session.LocalPlayerId.Value) throw new ArgumentException("cannot donate to self", nameof(toPlayerId));
        if (amount <= 0) throw new ArgumentException("amount must be positive", nameof(amount));

        TryPushLocalStatusThrottled(force: true);
        return session.RequestDonateHealth(toPlayerId, amount);
    }

    /// <summary>读取本端当前血量/上限/格挡，供 UI 与状态摘要使用。</summary>
    public (int CurrentHp, int MaxHp, int CurrentBlock) GetLocalHealthSnapshot()
    {
        try
        {
            BattleSystem? bs = SafeGameApi.FindBattleSystem();
            (int hp, int maxHp, int block) = SafeGameApi.GetPlayerHealth(bs);
            if (_battleAdapter?.IsLocalDowned == true)
                hp = 0;
            return (Math.Max(0, hp), Math.Max(0, maxHp), Math.Max(0, block));
        }
        catch
        {
            return (0, 0, 0);
        }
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
        CoopBattleAdapter? adapter = _battleAdapter;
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
                var modifiers = new List<Dictionary<string, object?>>();
                if (dto.Modifiers != null)
                {
                    foreach (ModifierStateDto modifier in dto.Modifiers)
                    {
                        modifiers.Add(new Dictionary<string, object?>
                        {
                            ["type"] = modifier.ModifierType,
                            ["value"] = modifier.Value,
                            ["turns"] = modifier.TurnsLeft,
                        });
                    }
                }
                enemies.Add(new Dictionary<string, object?>
                {
                    ["index"] = dto.Index,
                    ["name"] = dto.Name,
                    ["base_max_hp"] = dto.BaseMaxHp,
                    ["scaled_max_hp"] = dto.ScaledMaxHp,
                    ["hp"] = dto.CurrentHp,
                    ["block"] = dto.CurrentBlock,
                    ["dead"] = dto.IsDead,
                    ["is_summon"] = dto.IsSummon,
                    ["modifiers"] = modifiers,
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

        bool localDowned = adapter?.IsLocalDowned ?? false;
        (int localHp, int localMaxHp, int _) = GetLocalHealthSnapshot();
        if (localDowned) localHp = 0;

        List<int> attackOrder = new();
        List<int> downedPlayers = new();
        string stateHash = string.Empty;
        string localStateHash = string.Empty;
        long revision = 0;
        int activeDefender = 0;
        string activeEnemyPhase = string.Empty;
        string waitingEnemyPhase = string.Empty;
        string executingEnemyPhase = string.Empty;
        bool postBattleDonationAllowed = false;

        if (session != null)
        {
            try { attackOrder = session.AttackOrder.ToList(); } catch { }
            try { downedPlayers = session.DownedPlayerIds.ToList(); } catch { }
            stateHash = session.LatestEnemySnapshot?.StateHash ?? string.Empty;
            revision = session.LatestEnemySnapshot?.Revision ?? 0;
            activeDefender = session.ActiveEnemyPhaseDefenderId;
            activeEnemyPhase = session.ActiveEnemyPhaseName ?? string.Empty;
        }
        if (adapter != null)
        {
            try { localStateHash = adapter.LocalStateHash; } catch { }
            waitingEnemyPhase = adapter.WaitingEnemyPhaseName ?? string.Empty;
            executingEnemyPhase = adapter.ExecutingEnemyPhaseName ?? string.Empty;
            try { postBattleDonationAllowed = adapter.IsPostBattleDonationAllowed; } catch { }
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
            ["local_ready"] = adapter?.LocalReady ?? false,
            ["waiting_end_turn"] = adapter?.WaitingEndTurnBarrier ?? false,
            ["barrier_wait_sec"] = adapter != null ? Math.Round(adapter.BarrierWaitSeconds, 3) : 0d,
            ["peer_disconnected_reason"] = session?.PeerDisconnectedReason ?? string.Empty,
            ["isolation_enabled"] = ProfileAndComplianceService.IsIsolationEnabled,
            ["unlock_force_mode"] = forceMode,
            ["available_characters"] = availableCharacters,
            ["last_error"] = lastError,
            ["state_hash"] = stateHash,
            ["local_state_hash"] = localStateHash,
            ["revision"] = revision,
            ["attack_order"] = attackOrder,
            ["active_defender"] = activeDefender,
            ["active_enemy_phase"] = activeEnemyPhase,
            ["downed_players"] = downedPlayers,
            ["local_downed"] = localDowned,
            ["local_hp"] = localHp,
            ["local_max_hp"] = localMaxHp,
            ["post_battle_donation_allowed"] = postBattleDonationAllowed,
            ["waiting_enemy_phase"] = waitingEnemyPhase,
            ["executing_enemy_phase"] = executingEnemyPhase,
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

    private string AttackOrderCommand(string[] args)
    {
        CoopSession? session = _session;
        if (session == null)
            return ErrorJson("no active session");
        if (!session.IsHost)
            return ErrorJson("only host can change attack order");
        if (args == null || args.Length == 0)
            return ErrorJson("usage: coop_attack_order <comma_or_space_separated_ids>");

        string joined = string.Join(" ", args);
        string[] tokens = joined.Split(
            new[] { ',', ' ', ';', '|', '-', '>', ':' },
            StringSplitOptions.RemoveEmptyEntries);
        var ids = new List<int>();
        foreach (string rawToken in tokens)
        {
            string token = rawToken.Trim();
            if (token.Length == 0) continue;
            if ((token[0] == 'P' || token[0] == 'p') && token.Length > 1)
                token = token.Substring(1);
            if (!int.TryParse(token, out int id) || id <= 0)
                return ErrorJson($"invalid player id: {rawToken}");
            if (!ids.Contains(id)) ids.Add(id);
        }
        if (ids.Count == 0)
            return ErrorJson("no player ids parsed");

        session.SetAttackOrder(ids);
        return Json(new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["attack_order"] = session.AttackOrder.ToList(),
        });
    }

    private string DonateCommand(string[] args)
    {
        if (_session == null)
            return ErrorJson("no active session");
        if (args == null || args.Length < 2)
            return ErrorJson("usage: coop_donate <toPlayerId> <amount>");
        if (!int.TryParse(args[0], out int toPlayerId) || toPlayerId <= 0)
            return ErrorJson("toPlayerId must be a positive integer");
        if (!int.TryParse(args[1], out int amount) || amount <= 0)
            return ErrorJson("amount must be a positive integer");

        string donationId = RequestDonateHealth(toPlayerId, amount);
        return Json(new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["donation_id"] = donationId,
            ["to_player_id"] = toPlayerId,
            ["amount"] = amount,
        });
    }

    private string DownSelfCommand()
    {
        if (_session == null)
            return ErrorJson("no active session");
        if (_battleAdapter == null)
            return ErrorJson("no active battle adapter");
        if (_session.State != CoopSessionState.InBattle)
            return ErrorJson("battle not active");
        bool downed = _battleAdapter.SimulateLocalDowned();
        return Json(new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["local_downed"] = downed,
        });
    }

    private string SummonCommand(string[] args)
    {
        CoopSession? session = _session;
        if (session == null)
            return ErrorJson("no active session");
        if (!session.IsHost)
            return ErrorJson("only host can summon enemy");
        if (session.State != CoopSessionState.InBattle)
            return ErrorJson("battle not active");
        if (args == null || args.Length < 1 || string.IsNullOrWhiteSpace(args[0]))
            return ErrorJson("usage: coop_summon <enemyName>");
        string enemyName = string.Join(" ", args).Trim();

        BattleSystem? bs = SafeGameApi.FindBattleSystem();
        if (bs == null)
            return ErrorJson("battle system not found");
        Enemy? enemy = SafeGameApi.SpawnSummonEnemy(bs, enemyName, suppressEvents: false);
        if (enemy == null)
            return ErrorJson($"failed to summon enemy: {enemyName}");

        return Json(new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["enemy"] = enemyName,
            ["hp"] = enemy.MaxHealth,
            ["block"] = enemy.CurrentBlock,
        });
    }

    private string AddModifierCommand(string[] args)
    {
        if (_session == null || _battleAdapter == null)
            return ErrorJson("no active session");
        if (_session.State != CoopSessionState.InBattle)
            return ErrorJson("battle not active");
        if (args == null || args.Length < 3)
            return ErrorJson("usage: coop_add_modifier <enemyIdx> <modifierTypeOrName> <value>");
        if (!int.TryParse(args[0], out int enemyIndex) || enemyIndex < 0)
            return ErrorJson("enemyIdx must be a non-negative integer");
        if (!int.TryParse(args[2], out int value) || value <= 0)
            return ErrorJson("value must be a positive integer");

        int modifierType = 0;
        if (int.TryParse(args[1], out int parsedType))
        {
            modifierType = parsedType;
        }
        else if (Enum.TryParse(args[1], true, out ModifierData.Modifier parsedModifier))
        {
            modifierType = (int)parsedModifier;
        }
        if (modifierType <= 0 || !Enum.IsDefined(typeof(ModifierData.Modifier), modifierType))
            return ErrorJson($"invalid modifier type or name: {args[1]}");

        bool applied = _battleAdapter.ApplyEnemyModifierLocal(enemyIndex, modifierType, value);
        if (!applied)
            return ErrorJson($"failed to apply modifier on enemy {enemyIndex}");

        return Json(new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["enemy_index"] = enemyIndex,
            ["modifier_type"] = modifierType,
            ["value"] = value,
        });
    }

    private string SetBlockCommand(string[] args)
    {
        if (_session == null || _battleAdapter == null)
            return ErrorJson("no active session");
        if (_session.State != CoopSessionState.InBattle)
            return ErrorJson("battle not active");
        if (args == null || args.Length < 2)
            return ErrorJson("usage: coop_set_block <enemyIdx> <block>");
        if (!int.TryParse(args[0], out int enemyIndex) || enemyIndex < 0)
            return ErrorJson("enemyIdx must be a non-negative integer");
        if (!int.TryParse(args[1], out int block) || block < 0)
            return ErrorJson("block must be a non-negative integer");

        bool applied = _battleAdapter.ApplyEnemyBlockLocal(enemyIndex, block);
        if (!applied)
            return ErrorJson($"failed to set block on enemy {enemyIndex}");

        return Json(new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["enemy_index"] = enemyIndex,
            ["block"] = block,
        });
    }

    private string KillAllCommand()
    {
        if (_session == null || _battleAdapter == null)
            return ErrorJson("no active session");
        if (_session.State != CoopSessionState.InBattle)
            return ErrorJson("battle not active");

        IReadOnlyList<EnemyStateDto>? enemies = _session.LatestEnemySnapshot?.Enemies;
        if (enemies == null || enemies.Count == 0)
            return ErrorJson("no enemies in ledger");

        int killed = 0;
        int battleId = _session.CurrentBattleId;
        int turn = Math.Max(1, _session.CurrentTurnNumber);
        int localId = _session.LocalPlayerId.Value;
        foreach (EnemyStateDto enemy in enemies)
        {
            if (enemy.IsDead) continue;
            _session.SubmitCombatIntent(new CombatEffectIntentMessage(
                battleId,
                turn,
                localId,
                enemy.Index,
                CombatEffectKind.ForceKill,
                0,
                true,
                true));
            killed++;
        }

        return Json(new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["killed"] = killed,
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

    private void RestoreProfileIsolationIfInactive()
    {
        if (_session != null) return;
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

    private void TryPushLocalStatusThrottled(bool force = false)
    {
        CoopSession? session = _session;
        if (session == null) return;
        // 战斗内与战后地图/奖励界面都需要持续同步玩家血量，Host 才能裁决 1:1 匀血
        if (session.State != CoopSessionState.InBattle && session.State != CoopSessionState.InRun) return;

        long now = Environment.TickCount64;
        if (!force && now - _lastStatusPushMs < StatusPushIntervalMs) return;
        _lastStatusPushMs = now;

        try
        {
            BattleSystem? bs = SafeGameApi.FindBattleSystem();
            (int sceneHp, int maxHp, int block) = SafeGameApi.GetPlayerHealth(bs);
            bool downed = _battleAdapter?.IsLocalDowned ?? false;
            int hp = downed ? 0 : Math.Max(0, sceneHp);

            int localId = session.LocalPlayerId.Value;
            if (maxHp <= 0 && session.Teammates.TryGetValue(localId, out TeammateStatusMessage? existing))
                maxHp = existing.MaxHp;
            if (maxHp <= 0 && hp <= 0 && !downed) return;

            int energy = 0;
            int handCount = 0;
            int boardCount = 0;
            if (session.State == CoopSessionState.InBattle)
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
                    MelonLogger.Warning($"[CoopRuntime] read DiceManager for status failed: {ex.Message}");
                }
            }

            bool isDowned = downed;
            if (!downed && session.State == CoopSessionState.InBattle)
            {
                try
                {
                    Player? player = SafeGameApi.FindActivePlayer(bs);
                    if (player != null && player.IsDead) isDowned = true;
                }
                catch
                {
                    // 读取玩家死亡态失败不影响状态推送
                }
            }

            session.RegisterPlayerHealth(localId, hp, Math.Max(0, maxHp));
            var status = new TeammateStatusMessage(
                localId,
                hp,
                Math.Max(0, maxHp),
                downed ? 0 : Math.Max(0, block),
                energy,
                handCount,
                boardCount,
                isDowned,
                _battleAdapter?.LocalReady ?? false);
            session.PublishLocalStatus(status);
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopRuntime] push teammate status failed: {ex.Message}");
        }
    }
}
