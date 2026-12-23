using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DitdCoop.Core;
using DitdCoop.Protocol;
using DitdCoop.Transport.Lan;
using DitdCoop.Transport.Steam;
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
    private CoopRunAdapter? _runAdapter;
    private string _role = "offline";
    private int _boundPort;
    private string? _lastError;
    private long _lastStatusPushMs;
    private string _transportMode = "offline";
    private SteamP2PTransport? _steamTransport;
    private CoopTeammateVisualManager? _teammateVisual;
    private CoopNativeHud? _nativeHud;
    private CoopRejoinCoordinator? _rejoinCoordinator;
    private ulong _pendingSteamJoinLobby;
    private string _rejoinCredentialTarget = string.Empty;
    private string _lanJoinHost = string.Empty;
    private int _lanJoinPort;
    private string _lastPersistedRejoinTarget = string.Empty;
    private string _lastPersistedRejoinToken = string.Empty;
    private int _lastPersistedRejoinPlayerId;
    private readonly UiGiftTriggerGate _uiGiftGate = new();
    private bool _forceAllUnlockedDebug;
    private bool _allowCoopAchievements;

    private sealed class RejoinCredentialFile
    {
        public string Target { get; set; } = string.Empty;
        public string Token { get; set; } = string.Empty;
        public int PlayerId { get; set; }
    }

    public UnityEngine.KeyCode OverlayToggleKey { get; set; } = UnityEngine.KeyCode.F9;
    public bool OverlayExpanded { get; private set; }
    public void SetOverlayExpanded(bool expanded) => OverlayExpanded = expanded;
    public float OverlayUiScale { get; set; } = CoopOverlayUi.DefaultUiScale;
    // 正式发布默认隐藏面板里的调试入口，开发/排错时设 DITD_COOP_DEBUG_UI=1 重新显示。
    public bool DebugUiEnabled { get; } =
        string.Equals(Environment.GetEnvironmentVariable("DITD_COOP_DEBUG_UI"), "1", StringComparison.Ordinal);

    public CoopRuntimeController()
    {
        _forceAllUnlockedDebug = CoopPreferences.Read("ForceAllUnlockedDebug", false, "Force unlock all (debug watermark)");
        if (string.Equals(Environment.GetEnvironmentVariable("DITD_COOP_FORCE_UNLOCK"), "1", StringComparison.Ordinal))
            _forceAllUnlockedDebug = true;
        _allowCoopAchievements = CoopPreferences.Read("AllowCoopAchievements", false, "Allow co-op achievements (leaderboards/stats stay blocked)");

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
        CommandBridgeRegistry.Register("coop_gift_dice", args => SafeCommand(() => GiftDiceCommand(args)));
        CommandBridgeRegistry.Register("coop_reject_gift", args => SafeCommand(() => RejectGiftCommand(args)));
        CommandBridgeRegistry.Register("coop_gift_potion", args => SafeCommand(() => GiftPotionCommand(args)));
        CommandBridgeRegistry.Register("coop_give_potion", args => SafeCommand(() => GivePotionCommand(args)));
        CommandBridgeRegistry.Register("coop_test_compliance", _ => SafeCommand(TestComplianceCommand));
        CommandBridgeRegistry.Register("coop_trigger_save", _ => SafeCommand(TriggerSaveCommand));
        CommandBridgeRegistry.Register("coop_select_char", args => SafeCommand(() => SelectCharCommand(args)));
        CommandBridgeRegistry.Register("coop_map_status", _ => SafeCommand(MapStatusCommand));
        CommandBridgeRegistry.Register("coop_map_move", args => SafeCommand(() => MapMoveCommand(args)));
        CommandBridgeRegistry.Register("coop_node_finish", args => SafeCommand(() => NodeFinishCommand(args)));
        CommandBridgeRegistry.Register("coop_run_status", _ => SafeCommand(RunStatusCommand));
        CommandBridgeRegistry.Register("coop_ui_status", _ => SafeCommand(UiStatusCommand));
        CommandBridgeRegistry.Register("coop_steam_status", _ => SafeCommand(GetSteamStatusJson));
        CommandBridgeRegistry.Register("coop_rejoin_status", _ => SafeCommand(RejoinStatusCommand));
        CommandBridgeRegistry.Register("coop_back_to_lobby", _ => SafeCommand(BackToLobbyCommand));
        CommandBridgeRegistry.Register("coop_avatar_swap_order", _ => SafeCommand(AvatarSwapOrderCommand));
        CommandBridgeRegistry.Register("coop_avatar_gift_selected", _ => SafeCommand(AvatarGiftSelectedCommand));
        CommandBridgeRegistry.Register("coop_select_hand_dice", args => SafeCommand(() => SelectHandDiceCommand(args)));
        CommandBridgeRegistry.Register("coop_use_attached_potion", args => SafeCommand(() => UseAttachedPotionCommand(args)));
        CommandBridgeRegistry.Register("coop_save_status", _ => SafeCommand(SaveStatusCommand));
        CommandBridgeRegistry.Register("coop_set_hud_lang", args => SafeCommand(() => SetHudLangCommand(args)));
        CommandBridgeRegistry.Register("coop_set_game_lang", args => SafeCommand(() => SetGameLangCommand(args)));
        CommandBridgeRegistry.Register("coop_toggle_party_panel", args => SafeCommand(() => TogglePartyPanelCommand(args)));
        CommandBridgeRegistry.Register("coop_toggle_teammate_board", args => SafeCommand(() => ToggleTeammateBoardCommand(args)));
        CommandBridgeRegistry.Register("coop_dump_diag", _ => SafeCommand(DumpDiagnosticsCommand));
        CommandBridgeRegistry.Register("coop_test_gift_return", args => SafeCommand(() => TestGiftReturnCommand(args)));
        CommandBridgeRegistry.Register("coop_test_gift_move", args => SafeCommand(() => TestGiftMoveCommand(args)));
        CommandBridgeRegistry.Register("coop_set_allow_achievements", args => SafeCommand(() => SetAllowAchievementsCommand(args)));
        CommandBridgeRegistry.Register("coop_set_force_unlock", args => SafeCommand(() => SetForceUnlockCommand(args)));
        CommandBridgeRegistry.Register("coop_compliance_status", _ => SafeCommand(ComplianceStatusCommand));
        CommandBridgeRegistry.Register("compliance_status", _ => SafeCommand(ComplianceStatusCommand));
        CommandBridgeRegistry.Register("coop_test_ui_drag_release", args => SafeCommand(() => TestUiDragReleaseCommand(args)));
        _teammateVisual = new CoopTeammateVisualManager(this);
        _nativeHud = new CoopNativeHud(this);
        CoopDiagnosticsProbe.Initialize();
        CoopDiagnosticsProbe.Record("net", "probe_initialized", new
        {
            protocol = ProtocolVersions.ProtocolVersion,
            coop = ProtocolVersions.CoopVersion,
        });
    }

    public CoopSession? Session => _session;
    public CoopBattleAdapter? BattleAdapter => _battleAdapter;
    public CoopRunAdapter? RunAdapter => _runAdapter;
    public CoopTeammateVisualManager TeammateVisual => _teammateVisual ??= new CoopTeammateVisualManager(this);
    public CoopNativeHud NativeHud => _nativeHud ??= new CoopNativeHud(this);
    public CoopRejoinCoordinator? RejoinCoordinator => _rejoinCoordinator;
    public string TransportMode => _transportMode;
    public bool NativeHudActive => _nativeHud?.IsActive ?? false;
    public string HudFontMode => NativeHud.FontMode;
    public string HudLanguageMode => NativeHud.HudLanguageMode;
    public string HudLanguageResolved => NativeHud.HudLanguageResolved;
    public bool PartyPanelExpanded => NativeHud.PartyPanelExpanded;
    public bool ForceAllUnlockedDebug => ProfileAndComplianceService.IsIsolationEnabled
        ? ProfileAndComplianceService.ForceAllUnlocked
        : _forceAllUnlockedDebug;
    public bool AllowCoopAchievements => ProfileAndComplianceService.IsIsolationEnabled
        ? ProfileAndComplianceService.AllowAchievementsInCoop
        : _allowCoopAchievements;

    public bool IsPointerOverOverlayPanel(UnityEngine.Vector2 screenPoint)
    {
        return CoopOverlayGeometry.IsOverPanel(
            UnityEngine.Screen.width,
            UnityEngine.Screen.height,
            OverlayUiScale,
            screenPoint.x,
            screenPoint.y,
            OverlayExpanded);
    }

    public bool SetForceAllUnlockedDebug(bool enabled)
    {
        _forceAllUnlockedDebug = enabled;
        CoopPreferences.Write("ForceAllUnlockedDebug", enabled, false, "Force unlock all (debug watermark)");
        ProfileAndComplianceService.SetForceAllUnlocked(enabled);
        return enabled;
    }

    public bool ToggleForceAllUnlockedDebug() => SetForceAllUnlockedDebug(!_forceAllUnlockedDebug);

    public bool SetAllowCoopAchievements(bool allow)
    {
        _allowCoopAchievements = allow;
        CoopPreferences.Write("AllowCoopAchievements", allow, false, "Allow co-op achievements (leaderboards/stats stay blocked)");
        ProfileAndComplianceService.SetAllowAchievements(allow);
        return allow;
    }

    public bool ToggleAllowCoopAchievements() => SetAllowCoopAchievements(!_allowCoopAchievements);

    public string ToggleHudFontMode()
    {
        string mode = NativeHud.ToggleFontMode();
        return $"hud_font={mode}";
    }

    public string SetHudLanguageMode(string mode) => NativeHud.SetLanguageMode(mode);
    public string CycleHudLanguageMode() => NativeHud.CycleLanguageMode();
    public bool SetPartyPanelExpanded(bool expanded) => NativeHud.SetPartyPanelExpanded(expanded);
    public bool TogglePartyPanel() => NativeHud.TogglePartyPanel();
    public bool SetGameLanguage(bool chinese)
    {
        bool ok = SafeGameApi.SetGameLanguage(chinese);
        if (ok) NativeHud.RefreshLanguageFromGame();
        return ok;
    }
    public ulong CurrentLobbyId => _steamTransport?.LobbyId ?? 0;
    public string CurrentSteamPersona => _steamTransport?.LocalPersonaName ?? string.Empty;
    public bool SteamAvailable { get; private set; }
    public void ShowToast(string message, bool ok) => NativeHud.ShowToast(message, ok);

    public void OnUpdate()
    {
        try
        {
            _steamTransport?.Tick();
            _session?.Tick();
            TryPersistClientRejoinCredentials();
            _runAdapter?.ProcessDeferredActions();
            _battleAdapter?.ProcessDeferredActions();
            ProcessPendingSteamJoin();
            _runAdapter?.Update();
            _battleAdapter?.UpdateWatchdog();
            _rejoinCoordinator?.Update();
            _teammateVisual?.Update();
            _nativeHud?.Update();
            CoopDiagnosticsProbe.SetContext(
                _session?.CurrentBattleId ?? 0,
                _session?.CurrentTurnNumber ?? 0,
                _session?.LatestEnemySnapshot?.Revision ?? 0);
            TryPushLocalStatusThrottled();
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopRuntime] OnUpdate failed: {ex.Message}");
        }
    }

    private void ProcessPendingSteamJoin()
    {
        if (_pendingSteamJoinLobby == 0) return;
        ulong lobby = _pendingSteamJoinLobby;
        _pendingSteamJoinLobby = 0;
        if (_session != null && (_session.State == CoopSessionState.InRun || _session.State == CoopSessionState.InBattle))
        {
            MelonLogger.Warning($"[CoopRuntime] ignore Steam join request lobby={lobby} while in active run");
            CoopDiagnosticsProbe.Record("net", "steam_join_request_ignored", new { lobby_id = lobby.ToString() });
            return;
        }
        string result = JoinSteamLobby(lobby);
        MelonLogger.Msg($"[CoopRuntime] auto join from Steam invite lobby={lobby} result={result}");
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
        try { _nativeHud?.Dispose(); } catch { }
        try { _teammateVisual?.Dispose(); } catch { }
    }

    public string StartHost(int port)
    {
        if (port < 0 || port > 65535)
            return ErrorJson("host port must be between 0 and 65535");

        StopActiveSession(waitForStop: true);
        ProfileAndComplianceService.EnableProfileIsolation(
            "COOP",
            forceAllUnlocked: _forceAllUnlockedDebug,
            allowAchievements: _allowCoopAchievements);

        LanTcpTransport? transport = null;
        CoopSession? session = null;
        CoopBattleAdapter? adapter = null;
        CoopRunAdapter? runAdapter = null;
        try
        {
            transport = LanTcpTransport.CreateHost(IPAddress.Any, port);
            session = new CoopSession(transport, isHost: true, localPlayerName: "Host");
            adapter = new CoopBattleAdapter(session);
            runAdapter = new CoopRunAdapter(session, adapter);
            session.LogMessage += OnSessionLog;
            session.StartAsync().GetAwaiter().GetResult();
        }
        catch
        {
            if (session != null) session.LogMessage -= OnSessionLog;
            runAdapter?.Dispose();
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
        _runAdapter = runAdapter;
        _rejoinCoordinator = new CoopRejoinCoordinator(this, session, adapter, runAdapter);
        _role = "host";
        _transportMode = "lan";
        _boundPort = transport.BoundPort;
        _lastError = null;
        _lastStatusPushMs = 0;
        CoopDiagnosticsProbe.SetRole(_role);
        CoopDiagnosticsProbe.Record("net", "host_start", new { mode = "lan", port = _boundPort, coop = ProtocolVersions.CoopVersion });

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

        string targetHost = host.Trim();
        // 重复点击 Join 到同一目标时幂等返回当前会话，避免重复断开重建导致丢大厅/状态。
        if (_session != null && _role == "client" && _transportMode == "lan"
            && _session.State != CoopSessionState.Disconnected
            && string.Equals(_lanJoinHost, targetHost, StringComparison.OrdinalIgnoreCase)
            && _lanJoinPort == port)
        {
            return Json(new Dictionary<string, object?>
            {
                ["ok"] = true,
                ["role"] = "client",
                ["host"] = targetHost,
                ["port"] = port,
                ["state"] = _session.State.ToString(),
                ["idempotent"] = true,
            });
        }

        StopActiveSession(waitForStop: true);
        ProfileAndComplianceService.EnableProfileIsolation(
            "COOP",
            forceAllUnlocked: _forceAllUnlockedDebug,
            allowAchievements: _allowCoopAchievements);

        string credentialTarget = $"lan:{targetHost.ToLowerInvariant()}:{port}";
        RejoinCredentialFile? credential = LoadRejoinCredential(credentialTarget);
        LanTcpTransport transport = LanTcpTransport.CreateClient(targetHost, port);
        var session = new CoopSession(
            transport,
            isHost: false,
            localPlayerName: "Client",
            rejoinToken: credential?.Token,
            requestedPlayerId: credential?.PlayerId);
        var adapter = new CoopBattleAdapter(session);
        var runAdapter = new CoopRunAdapter(session, adapter);
        session.LogMessage += OnSessionLog;

        _transport = transport;
        _session = session;
        _battleAdapter = adapter;
        _runAdapter = runAdapter;
        _rejoinCoordinator = new CoopRejoinCoordinator(this, session, adapter, runAdapter);
        _role = "client";
        _transportMode = "lan";
        _boundPort = 0;
        _lanJoinHost = targetHost;
        _lanJoinPort = port;
        _rejoinCredentialTarget = credentialTarget;
        _lastError = null;
        _lastStatusPushMs = 0;
        CoopDiagnosticsProbe.SetRole(_role);
        CoopDiagnosticsProbe.Record("net", "client_join", new
        {
            mode = "lan",
            host = targetHost,
            port,
            rejoin = credential != null,
            coop = ProtocolVersions.CoopVersion,
        });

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

    public string StartSteamHost()
    {
        bool available = SteamP2PTransport.ProbeAvailable(out _, out _);
        if (!available)
        {
            _lastError = "steam_offline";
            CoopDiagnosticsProbe.Record("net", "steam_offline_fallback", new { op = "steam_host" });
            return ErrorJson("Steam offline - switch to LAN mode");
        }

        StopActiveSession(waitForStop: true);
        ProfileAndComplianceService.EnableProfileIsolation(
            "COOP",
            forceAllUnlocked: _forceAllUnlockedDebug,
            allowAchievements: _allowCoopAchievements);

        SteamP2PTransport? transport = null;
        CoopSession? session = null;
        CoopBattleAdapter? adapter = null;
        CoopRunAdapter? runAdapter = null;
        try
        {
            transport = SteamP2PTransport.CreateHost(2);
            if (!transport.IsAvailable)
            {
                transport.Dispose();
                RestoreProfileIsolationIfInactive();
                _lastError = "steam_offline";
                return ErrorJson("Steam offline - switch to LAN mode");
            }
            string localName = string.IsNullOrWhiteSpace(transport.LocalPersonaName) ? "Host" : transport.LocalPersonaName;
            session = new CoopSession(transport, isHost: true, localPlayerName: localName);
            adapter = new CoopBattleAdapter(session);
            runAdapter = new CoopRunAdapter(session, adapter);
            session.LogMessage += OnSessionLog;
            _rejoinCoordinator = new CoopRejoinCoordinator(this, session, adapter, runAdapter);
            _steamTransport = transport;
            _steamTransport.LobbyJoinRequested += OnSteamLobbyJoinRequested;
            _transport = transport;
            _session = session;
            _battleAdapter = adapter;
            _runAdapter = runAdapter;
            _role = "host";
            _transportMode = "steam";
            _boundPort = 0;
            _rejoinCredentialTarget = string.Empty;
            _lastError = null;
            _lastStatusPushMs = 0;
            CoopDiagnosticsProbe.SetRole(_role);
            CoopDiagnosticsProbe.Record("net", "steam_lobby_created", new { lobby_id = transport.LobbyId.ToString() });
            StartTransportAsync(transport, session, "host");
            return Json(new Dictionary<string, object?>
            {
                ["ok"] = true,
                ["role"] = "host",
                ["transport_mode"] = "steam",
                ["lobby_id"] = transport.LobbyId.ToString(),
            });
        }
        catch (Exception ex)
        {
            if (session != null) session.LogMessage -= OnSessionLog;
            _rejoinCoordinator?.Dispose();
            _rejoinCoordinator = null;
            runAdapter?.Dispose();
            adapter?.Dispose();
            try { session?.StopAsync().GetAwaiter().GetResult(); } catch { }
            try { transport?.Dispose(); } catch { }
            _session = null; _battleAdapter = null; _runAdapter = null; _transport = null; _steamTransport = null;
            _transportMode = "offline";
            RestoreProfileIsolationIfInactive();
            _lastError = ex.Message;
            return ErrorJson($"steam_host_failed: {ex.Message}");
        }
    }

    public string JoinSteamLobby(ulong lobbyId)
    {
        if (lobbyId == 0) return ErrorJson("lobby_id is required");
        bool available = SteamP2PTransport.ProbeAvailable(out _, out _);
        if (!available)
        {
            _lastError = "steam_offline";
            CoopDiagnosticsProbe.Record("net", "steam_offline_fallback", new { op = "steam_join", lobby_id = lobbyId.ToString() });
            return ErrorJson("Steam offline - switch to LAN mode");
        }

        StopActiveSession(waitForStop: true);
        ProfileAndComplianceService.EnableProfileIsolation(
            "COOP",
            forceAllUnlocked: _forceAllUnlockedDebug,
            allowAchievements: _allowCoopAchievements);

        SteamP2PTransport? transport = null;
        CoopSession? session = null;
        CoopBattleAdapter? adapter = null;
        CoopRunAdapter? runAdapter = null;
        try
        {
            transport = SteamP2PTransport.CreateClient(lobbyId);
            if (!transport.IsAvailable)
            {
                transport.Dispose();
                RestoreProfileIsolationIfInactive();
                _lastError = "steam_offline";
                return ErrorJson("Steam offline - switch to LAN mode");
            }
            string localName = string.IsNullOrWhiteSpace(transport.LocalPersonaName) ? "Client" : transport.LocalPersonaName;
            string credentialTarget = $"steam:{lobbyId}";
            RejoinCredentialFile? credential = LoadRejoinCredential(credentialTarget);
            session = new CoopSession(
                transport,
                isHost: false,
                localPlayerName: localName,
                rejoinToken: credential?.Token,
                requestedPlayerId: credential?.PlayerId);
            adapter = new CoopBattleAdapter(session);
            runAdapter = new CoopRunAdapter(session, adapter);
            session.LogMessage += OnSessionLog;
            _rejoinCoordinator = new CoopRejoinCoordinator(this, session, adapter, runAdapter);
            _steamTransport = transport;
            _steamTransport.LobbyJoinRequested += OnSteamLobbyJoinRequested;
            _transport = transport;
            _session = session;
            _battleAdapter = adapter;
            _runAdapter = runAdapter;
            _role = "client";
            _transportMode = "steam";
            _boundPort = 0;
            _rejoinCredentialTarget = $"steam:{lobbyId}";
            _lastError = null;
            _lastStatusPushMs = 0;
            CoopDiagnosticsProbe.SetRole(_role);
            CoopDiagnosticsProbe.Record("net", "steam_lobby_join", new { lobby_id = lobbyId.ToString() });
            StartTransportAsync(transport, session, "client");
            return Json(new Dictionary<string, object?>
            {
                ["ok"] = true,
                ["role"] = "client",
                ["transport_mode"] = "steam",
                ["lobby_id"] = lobbyId.ToString(),
            });
        }
        catch (Exception ex)
        {
            if (session != null) session.LogMessage -= OnSessionLog;
            _rejoinCoordinator?.Dispose();
            _rejoinCoordinator = null;
            runAdapter?.Dispose();
            adapter?.Dispose();
            try { session?.StopAsync().GetAwaiter().GetResult(); } catch { }
            try { transport?.Dispose(); } catch { }
            _session = null; _battleAdapter = null; _runAdapter = null; _transport = null; _steamTransport = null;
            _transportMode = "offline";
            RestoreProfileIsolationIfInactive();
            _lastError = ex.Message;
            return ErrorJson($"steam_join_failed: {ex.Message}");
        }
    }

    private void StartTransportAsync(ITransport transport, CoopSession session, string roleLabel)
    {
        void HandleFailure(Exception ex)
        {
            DitdFrameworkMod.Dispatcher.Enqueue(() =>
            {
                if (!ReferenceEquals(_session, session)) return;
                _lastError = ex.Message;
                MelonLogger.Warning($"[CoopRuntime] steam {roleLabel} start failed: {ex.Message}");
                CoopDiagnosticsProbe.Record("net", "transport_start_failed", new { role = roleLabel, error = ex.Message });
                StopActiveSession(waitForStop: false);
                RestoreProfileIsolationIfInactive();
            });
        }
        try
        {
            // Steam 大厅创建/加入需要调用 IL2CPP/Steamworks 原生 API：在主线程发起，
            // 仅把回调等待交给 TCS；失败时在主线程收口会话并恢复隔离状态。
            Task startTask = transport.StartAsync();
            _ = startTask.ContinueWith(
                t =>
                {
                    Exception? fault = t.Exception?.GetBaseException();
                    if (fault != null) HandleFailure(fault);
                },
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
        catch (Exception ex)
        {
            HandleFailure(ex);
        }
    }

    private static string RejoinCredentialPath()
    {
        try
        {
            string dir = UnityEngine.Application.persistentDataPath;
            if (string.IsNullOrWhiteSpace(dir)) return string.Empty;
            return Path.Combine(dir, "coop_rejoin_credential.json");
        }
        catch { return string.Empty; }
    }

    private RejoinCredentialFile? LoadRejoinCredential(string target)
    {
        try
        {
            string path = RejoinCredentialPath();
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
            RejoinCredentialFile? file = JsonSerializer.Deserialize<RejoinCredentialFile>(File.ReadAllText(path));
            if (file == null) return null;
            if (!string.Equals(file.Target, target, StringComparison.Ordinal)) return null;
            if (string.IsNullOrWhiteSpace(file.Token) || file.PlayerId <= 0) return null;
            return file;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopRuntime] load rejoin credential failed: {ex.Message}");
            return null;
        }
    }

    private void TryPersistClientRejoinCredentials()
    {
        CoopSession? session = _session;
        if (session == null || session.IsHost || _role != "client" || string.IsNullOrEmpty(_rejoinCredentialTarget)) return;
        string token = session.SessionToken;
        int playerId = session.LocalPlayerId.Value;
        if (string.IsNullOrWhiteSpace(token) || playerId <= 0) return;
        if (string.Equals(_rejoinCredentialTarget, _lastPersistedRejoinTarget, StringComparison.Ordinal)
            && string.Equals(token, _lastPersistedRejoinToken, StringComparison.Ordinal)
            && playerId == _lastPersistedRejoinPlayerId)
            return;
        try
        {
            string path = RejoinCredentialPath();
            if (string.IsNullOrEmpty(path)) return;
            var file = new RejoinCredentialFile
            {
                Target = _rejoinCredentialTarget,
                Token = token,
                PlayerId = playerId,
            };
            File.WriteAllText(path, JsonSerializer.Serialize(file));
            _lastPersistedRejoinTarget = _rejoinCredentialTarget;
            _lastPersistedRejoinToken = token;
            _lastPersistedRejoinPlayerId = playerId;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopRuntime] persist rejoin credential failed: {ex.Message}");
        }
    }

    private void OnSteamLobbyJoinRequested(ulong lobbyId)
    {
        if (lobbyId == 0) return;
        _pendingSteamJoinLobby = lobbyId;
        MelonLogger.Msg($"[CoopRuntime] Steam lobby join requested lobby={lobbyId}");
        CoopDiagnosticsProbe.Record("net", "steam_lobby_join_requested", new { lobby_id = lobbyId.ToString() });
    }

    public bool OpenSteamInviteOverlay()
    {
        if (_steamTransport == null || !_steamTransport.IsAvailable) return false;
        _steamTransport.OpenInviteOverlay();
        CoopDiagnosticsProbe.Record("net", "steam_invite_overlay", new { ok = true });
        return true;
    }

    public bool InviteSteamFriend(ulong friendSteamId)
    {
        if (_steamTransport == null || !_steamTransport.IsAvailable || friendSteamId == 0) return false;
        bool ok = _steamTransport.InviteFriend(friendSteamId);
        CoopDiagnosticsProbe.Record("net", "steam_invite_friend", new { friend = friendSteamId.ToString(), ok });
        return ok;
    }

    public IReadOnlyList<SteamFriendInfo> GetOnlineSteamFriends()
    {
        if (_steamTransport == null || !_steamTransport.IsAvailable) return Array.Empty<SteamFriendInfo>();
        return _steamTransport.GetOnlineFriends();
    }

    public string GetSteamStatusJson()
    {
        bool available = _steamTransport != null
            ? _steamTransport.IsAvailable
            : SteamP2PTransport.ProbeAvailable(out _, out _);
        SteamAvailable = available;
        ulong steamId = 0;
        string persona = string.Empty;
        if (_steamTransport != null)
        {
            steamId = _steamTransport.LocalSteamId;
            persona = _steamTransport.LocalPersonaName;
        }
        else
        {
            SteamP2PTransport.ProbeAvailable(out steamId, out persona);
        }
        ulong lobbyId = _steamTransport?.LobbyId ?? 0;
        var friends = new List<Dictionary<string, object?>>();
        foreach (SteamFriendInfo friend in GetOnlineSteamFriends())
        {
            friends.Add(new Dictionary<string, object?>
            {
                ["steam_id"] = friend.SteamId.ToString(),
                ["name"] = friend.PersonaName,
                ["state"] = friend.PersonaState,
            });
        }
        return Json(new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["steam_available"] = available,
            ["steam_id"] = steamId.ToString(),
            ["persona_name"] = persona ?? string.Empty,
            ["lobby_id"] = lobbyId.ToString(),
            ["transport_mode"] = _transportMode,
            ["online_friends"] = friends,
            ["last_error"] = _lastError ?? string.Empty,
        });
    }

    public bool RequestAttackOrderSwap()
    {
        CoopSession? session = _session;
        if (session == null) return false;
        try { return session.RequestAttackOrderSwap(); }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            MelonLogger.Warning($"[CoopRuntime] RequestAttackOrderSwap failed: {ex.Message}");
            return false;
        }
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
        CoopSession? session = _session;
        // 大厅阶段的 Ready 是开局准备状态，与战斗内回合屏障分离。
        if (session != null && session.State == CoopSessionState.Lobby)
        {
            bool current = false;
            int localId = session.LocalPlayerId.Value;
            if (session.LobbyState?.Players != null)
            {
                foreach (LobbyPlayerInfo p in session.LobbyState.Players)
                {
                    if (p.PlayerId == localId) { current = p.Ready; break; }
                }
            }
            bool targetLobbyReady = requested ?? !current;
            session.UpdateLocalLobbyProfile(null, targetLobbyReady, null);
            return targetLobbyReady;
        }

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
        _runAdapter?.ForceUnlockLocalBarriers(reason);
        _battleAdapter?.ForceUnlockLocalBarriers(reason);
    }

    public bool SelectCharacter(string characterName)
    {
        CoopSession? session = _session;
        if (session == null) return false;
        return session.UpdateLocalLobbyProfile(characterName, null, null);
    }

    public bool SetLobbyDifficulty(string difficulty)
    {
        CoopSession? session = _session;
        if (session == null || !session.IsHost) return false;
        return session.UpdateLocalLobbyProfile(null, null, difficulty);
    }

    public void BackToLobby()
    {
        _runAdapter?.ProcessDeferredActions();
        try { _session?.ReturnToLobby(); } catch (Exception ex) { MelonLogger.Warning($"[CoopRuntime] ReturnToLobby failed: {ex.Message}"); }
        DitdFrameworkMod.Dispatcher.Enqueue(() =>
        {
            try { SafeGameApi.ReturnToTitleScreen(); }
            catch (Exception ex) { MelonLogger.Warning($"[CoopRuntime] ReturnToTitleScreen failed: {ex.Message}"); }
        });
        _session?.RequestResync("back_to_lobby");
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
        (int localHp, int localMaxHp, int localBlock) = GetLocalHealthSnapshot();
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
        {            ["ok"] = true,
            ["active"] = session != null && session.State != CoopSessionState.Disconnected,
            ["role"] = _role,
            ["transport_mode"] = _transportMode,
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
            ["isolation_sticky"] = ProfileAndComplianceService.IsStickyUntilRestart,
            ["force_all_unlocked"] = ProfileAndComplianceService.ForceAllUnlocked,
            ["allow_achievements_in_coop"] = ProfileAndComplianceService.AllowAchievementsInCoop,
            ["block_achievements"] = ProfileAndComplianceService.BlockAchievements,
            ["block_leaderboards_and_stats"] = ProfileAndComplianceService.BlockLeaderboardsAndStats,
            ["seeded_from_vanilla"] = ProfileAndComplianceService.SeededFromVanilla,
            ["seeded_source_path"] = ProfileAndComplianceService.SeededSourcePath,
            ["seeded_target_path"] = ProfileAndComplianceService.SeededTargetPath,
            ["compliance_status"] = BuildComplianceStatusDictionary(),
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
            ["local_player_hp"] = localHp,
            ["local_player_max_hp"] = localMaxHp,
            ["local_player_block"] = localDowned ? 0 : localBlock,
            ["steam_available"] = _steamTransport != null ? _steamTransport.IsAvailable : SteamP2PTransport.ProbeAvailable(out _, out _),
            ["session_token"] = session?.SessionToken ?? string.Empty,
            ["is_rejoin"] = session?.LastJoinWasRejoin ?? false,
            ["disconnected_players"] = session?.DisconnectedPlayerIds.ToList() ?? new List<int>(),
            ["native_hud_active"] = _nativeHud?.IsActive ?? false,
            ["avatar_count"] = _teammateVisual?.AvatarCount ?? 0,
            ["native_entity_canvas_count"] = CoopTeammateVisualManager.CountSceneEntityCanvases(),
            ["gift_lifecycle"] = adapter?.GetGiftLifecycleStats() ?? new Dictionary<string, object?>(),
            ["diagnostics_path"] = CoopDiagnosticsProbe.FilePath,
            ["scene_name"] = SafeGameApi.GetActiveSceneName(),
        };

        AppendRunStatusFields(payload, session, adapter);
        AppendSupportAndDiagnosticStatus(payload, adapter, session);
        return Json(payload);
    }

    private static void AppendSupportAndDiagnosticStatus(
        Dictionary<string, object?> payload,
        CoopBattleAdapter? adapter,
        CoopSession? session)
    {
        BattleSystem? bs = null;
        var localHand = new List<Dictionary<string, object?>>();
        var localPotions = new List<Dictionary<string, object?>>();
        int energy = 0;
        try
        {
            bs = SafeGameApi.FindBattleSystem();
            if (bs != null)
            {
                energy = SafeGameApi.GetPlayerEnergy(bs);
                foreach (HandDiceSummary die in SafeGameApi.ReadHandDice(bs))
                {
                    localHand.Add(new Dictionary<string, object?>
                    {
                        ["hand_index"] = die.HandIndex,
                        ["dice_type"] = die.DiceType,
                        ["face_value"] = die.FaceValue,
                        ["face_index"] = die.FaceIndex,
                        ["energy_cost"] = die.EnergyCost,
                        ["properties"] = die.Properties,
                    });
                }
            }
            if (bs != null || session != null)
            {
                foreach (LocalPotionSummary potion in SafeGameApi.ReadLocalPotions())
                {
                    var effects = new List<Dictionary<string, object?>>();
                    foreach (DitdFramework.SupportEffectDto effect in potion.Effects)
                    {
                        effects.Add(new Dictionary<string, object?>
                        {
                            ["kind"] = effect.Kind.ToString(),
                            ["amount"] = effect.Amount,
                            ["modifier_type"] = effect.ModifierType,
                        });
                    }
                    localPotions.Add(new Dictionary<string, object?>
                    {
                        ["index"] = potion.Index,
                        ["title"] = potion.Title,
                        ["base_value"] = potion.BaseValue,
                        ["can_target_teammate"] = potion.CanTargetTeammate,
                        ["reject_reason"] = potion.RejectReason,
                        ["effects"] = effects,
                    });
                }
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopRuntime] read local hand/potions failed: {ex.Message}");
        }

        payload["local_energy"] = energy;
        payload["local_hand_count"] = localHand.Count;
        payload["local_hand"] = localHand;
        payload["local_potions"] = localPotions;
        Dictionary<string, int> pileCounts = SafeGameApi.ReadDicePileCounts();
        payload["local_piles"] = pileCounts;
        int exileCount = pileCounts.TryGetValue("exile", out int exileVal) ? exileVal : 0;
        payload["local_total_dice"] = pileCounts["draw"] + pileCounts["hand"] + pileCounts["discard"] + pileCounts["board"] + pileCounts["temp"] + exileCount;
        payload["sent_gifts"] = adapter?.GetSentGiftSummaries() ?? new List<Dictionary<string, object?>>();
        payload["received_gifts"] = adapter?.GetReceivedGiftSummaries() ?? new List<Dictionary<string, object?>>();
        payload["pending_support_potions"] = adapter?.PendingSupportPotionCount ?? 0;
        payload["support_potion_acks"] = adapter?.SupportPotionAckCount ?? 0;

        int patchSucceeded = 0;
        int patchFailed = 0;
        var patchFailures = new List<string>();
        try
        {
            SafePatchRegistry? registry = DitdFrameworkMod.PatchRegistry;
            if (registry != null)
            {
                patchSucceeded = registry.SuccessCount;
                patchFailed = registry.FailureCount;
                patchFailures = registry.Failures.ToList();
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopRuntime] read patch registry failed: {ex.Message}");
        }
        payload["patch_succeeded"] = patchSucceeded;
        payload["patch_failed"] = patchFailed;
        payload["patch_failures"] = patchFailures;

        (int blockedAchievements, int blockedLeaderboards, int blockedStats) =
            ProfileAndComplianceService.GetComplianceBlockedCounts();
        payload["compliance_blocked"] = blockedAchievements + blockedLeaderboards + blockedStats;
        payload["compliance_blocked_counts"] = new Dictionary<string, object?>
        {
            ["achievements"] = blockedAchievements,
            ["leaderboards"] = blockedLeaderboards,
            ["stats"] = blockedStats,
        };

        int unlockedCharacters = 0;
        try
        {
            if (Unlockables.IsUnlockable(Player.CharacterName.Cinder)) unlockedCharacters++;
            if (Unlockables.IsUnlockable(Player.CharacterName.Lisver)) unlockedCharacters++;
            if (Unlockables.IsUnlockable(Player.CharacterName.Nera)) unlockedCharacters++;
            if (Unlockables.IsUnlockable(Player.CharacterName.Mango)) unlockedCharacters++;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopRuntime] read Unlockables.IsUnlockable failed: {ex.Message}");
        }
        string forceModeNow = string.Empty;
        try { forceModeNow = Unlockables.ForceMode.ToString(); } catch { }
        payload["unlocked_characters"] = unlockedCharacters;
        payload["unlockables_verified"] = string.Equals(forceModeNow, "ForceAllUnlockedAndSeen", StringComparison.Ordinal)
            || unlockedCharacters >= 4;
    }

    private void AppendRunStatusFields(
        Dictionary<string, object?> payload,
        CoopSession? session,
        CoopBattleAdapter? adapter)
    {
        try
        {
            MapStatusSnapshot mapStatus = SafeGameApi.ReadMapStatus();
            RunProgressInfo progress = SafeGameApi.ReadRunProgress();
            payload["game_state"] = progress.GameState ?? string.Empty;
            payload["map_state"] = progress.MapState ?? string.Empty;
            payload["area_index"] = progress.AreaIndex;
            payload["area_title"] = progress.AreaTitle ?? string.Empty;
            payload["current_coord"] = new[] { mapStatus.CurrentX, mapStatus.CurrentY };
            payload["current_tile_type"] = mapStatus.CurrentTileType ?? string.Empty;
            payload["battles_won"] = progress.BattlesWon;
            payload["gold"] = progress.Gold;
            payload["character"] = progress.Character ?? string.Empty;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopRuntime] read map/run progress failed: {ex.Message}");
            payload["game_state"] = string.Empty;
            payload["map_state"] = string.Empty;
            payload["area_index"] = 0;
            payload["area_title"] = string.Empty;
            payload["current_coord"] = new[] { 0, 0 };
            payload["current_tile_type"] = string.Empty;
            payload["battles_won"] = 0;
        }

        CoopRunAdapter? runAdapter = _runAdapter;
        payload["overlay_hotkey"] = OverlayToggleKey.ToString();
        payload["overlay_expanded"] = OverlayExpanded;
        payload["local_character"] = session?.LocalCharacter ?? string.Empty;
        payload["lobby_players"] = session != null ? BuildLobbyPlayers(session) : new List<Dictionary<string, object?>>();
        payload["node_barrier_waiting"] = runAdapter?.NodeBarrierWaiting ?? session?.IsNodeBarrierWaiting ?? false;
        payload["node_barrier_type"] = runAdapter?.NodeBarrierType ?? session?.CurrentNodeBarrierType ?? string.Empty;
        payload["node_barrier_seq"] = runAdapter?.NodeBarrierSeq ?? 0;
        payload["node_barrier_coord"] = new[] { runAdapter?.NodeBarrierCoordX ?? 0, runAdapter?.NodeBarrierCoordY ?? 0 };
        payload["node_ready_players"] = runAdapter?.NodeReadyPlayers?.ToList() ?? new List<int>();
        payload["node_waiting_players"] = runAdapter?.NodeWaitingPlayers?.ToList() ?? new List<int>();
        payload["battles_won"] = Math.Max(payload.TryGetValue("battles_won", out object? bw) && bw is int bwi ? bwi : 0, runAdapter?.BattlesWon ?? 0);
        payload["run_finished"] = runAdapter?.RunFinished ?? false;
        payload["last_run_summary"] = runAdapter?.LastRunSummary
            ?? (session?.LastRunSummary != null
                ? $"{(session.LastRunSummary.Victory ? "Victory" : "Defeat")}: {session.LastRunSummary.Reason} | Area {session.LastRunSummary.AreaIndex} | Battles {session.LastRunSummary.BattlesWon}"
                : string.Empty);
        payload["status_notice"] = runAdapter?.StatusNotice ?? string.Empty;
        MapMoveMessage? move = session?.LatestMapMove;
        payload["last_map_move"] = move == null ? null : new Dictionary<string, object?>
        {
            ["move_seq"] = move.MoveSeq,
            ["area_index"] = move.AreaIndex,
            ["target_x"] = move.TargetX,
            ["target_y"] = move.TargetY,
            ["tile_type"] = move.TileType,
        };
    }

    private string SetHudLangCommand(string[] args)
    {
        string raw = args != null && args.Length > 0 ? args[0] : "auto";
        string mode = SetHudLanguageMode(raw);
        return Json(new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["hud_lang_mode"] = mode,
            ["hud_lang_resolved"] = HudLanguageResolved,
        });
    }

    private string SetGameLangCommand(string[] args)
    {
        string raw = args != null && args.Length > 0 ? args[0].Trim().ToLowerInvariant() : "en";
        bool chinese = raw == "zh" || raw == "zh-cn" || raw == "cn" || raw == "chinese";
        bool ok = SetGameLanguage(chinese);
        return Json(new Dictionary<string, object?>
        {
            ["ok"] = ok,
            ["game_chinese"] = SafeGameApi.IsGameChineseLanguage(),
            ["hud_lang_mode"] = HudLanguageMode,
            ["hud_lang_resolved"] = HudLanguageResolved,
        });
    }

    public bool TryGiftDiceToSlotFromUi(int handIndex, int? toPlayerId, int slotX, int slotY, out string message)
    {
        CoopBattleAdapter? adapter = _battleAdapter;
        if (adapter == null) { message = "no_active_battle_adapter"; return false; }
        if (handIndex < 0) { message = "invalid_hand_index"; return false; }
        if (!_uiGiftGate.TryAcquire(handIndex, Environment.TickCount64, toPlayerId ?? 0, slotX, slotY))
        {
            message = "duplicate_suppressed";
            CoopDiagnosticsProbe.Record("gift", "ui_trigger_duplicate", new { hand_index = handIndex, target = toPlayerId ?? 0, slot_x = slotX, slot_y = slotY });
            return false;
        }
        bool ok = adapter.TrySendGiftDice(handIndex, toPlayerId, slotX, slotY, out _, out message);
        if (!ok) _uiGiftGate.Release(handIndex);
        else CoopDiagnosticsProbe.Record("gift", "ui_gift", new { hand_index = handIndex, target = toPlayerId ?? 0, slot_x = slotX, slot_y = slotY, ok = true });
        return ok;
    }

    private string ToggleTeammateBoardCommand(string[] args)
    {
        CoopNativeHud hud = NativeHud;
        CoopTeammateBoardViewer viewer = hud.BoardViewer;
        string raw = args != null && args.Length > 0 ? args[0].Trim().ToLowerInvariant() : string.Empty;
        bool open;
        if (raw == "on" || raw == "true" || raw == "1" || raw == "open")
            open = viewer.SetOpen(true, null);
        else if (raw == "off" || raw == "false" || raw == "0" || raw == "close")
        {
            viewer.Close();
            open = false;
        }
        else if (int.TryParse(raw, out int targetPlayer) && targetPlayer > 0)
            open = viewer.SetOpen(true, targetPlayer);
        else
            open = viewer.SetOpen(!viewer.IsOpen, null);
        return Json(new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["teammate_board_open"] = open,
            ["teammate_board_player_id"] = viewer.PlayerId,
            ["teammate_board_slot_count"] = viewer.SlotCount,
            ["teammate_board_dice_count"] = viewer.DiceCount,
            ["teammate_board_hand_count"] = viewer.HandCount,
            ["teammate_board_visual_mode"] = viewer.VisualMode,
            ["teammate_board_face_ratio"] = Math.Round(viewer.FaceRatio, 3),
        });
    }

    private string DumpDiagnosticsCommand()
    {
        return Json(DumpDiagnosticsSnapshot());
    }

    public Dictionary<string, object?> DumpDiagnosticsSnapshot()
    {
        var payload = new Dictionary<string, object?>
        {
            ["role"] = _role,
            ["transport_mode"] = _transportMode,
            ["session"] = _session == null ? null : new Dictionary<string, object?>
            {
                ["state"] = _session.State.ToString(),
                ["local_player_id"] = _session.LocalPlayerId.Value,
                ["remote_connected"] = _session.RemoteConnected,
                ["session_seed"] = _session.SessionSeed,
                ["battle_id"] = _session.CurrentBattleId,
                ["turn"] = _session.CurrentTurnNumber,
                ["revision"] = _session.LatestEnemySnapshot?.Revision ?? 0,
                ["state_hash"] = _session.LatestEnemySnapshot?.StateHash ?? string.Empty,
                ["disconnected_players"] = _session.DisconnectedPlayerIds.ToList(),
                ["downed_players"] = _session.DownedPlayerIds.ToList(),
                ["attack_order"] = _session.AttackOrder.ToList(),
                ["last_error"] = _session.LastError ?? string.Empty,
            },
            ["teammates"] = BuildDiagnosticsTeammates(),
            ["piles"] = SafeGameApi.ReadDicePileCounts(),
            ["board_snapshot"] = BuildDiagnosticsLocalBoard(),
            ["hand_snapshot"] = BuildDiagnosticsLocalHand(),
            ["sent_gifts"] = _battleAdapter?.GetSentGiftSummaries() ?? new List<Dictionary<string, object?>>(),
            ["received_gifts"] = _battleAdapter?.GetReceivedGiftSummaries() ?? new List<Dictionary<string, object?>>(),
            ["gift_lifecycle"] = _battleAdapter?.GetGiftLifecycleStats() ?? new Dictionary<string, object?>(),
            ["avatars"] = _teammateVisual?.GetSnapshots()?.Select(s => new Dictionary<string, object?>
            {
                ["player_id"] = s.PlayerId,
                ["world"] = new[] { Math.Round(s.WorldX, 3), Math.Round(s.WorldY, 3), Math.Round(s.WorldZ, 3) },
                ["head_canvas_clone"] = s.HeadCanvasClone,
                ["head_heart_mode"] = s.HeadHeartMode,
                ["head_hp_text"] = s.HeadHpText,
                ["head_block_visible"] = s.HeadBlockVisible,
                ["head_block_text"] = s.HeadBlockText,
            }).ToList() ?? new List<Dictionary<string, object?>>(),
            ["native_entity_canvas_count"] = CoopTeammateVisualManager.CountSceneEntityCanvases(),
            ["hud"] = new Dictionary<string, object?>
            {
                ["missing_cjk_count"] = _nativeHud?.MissingCjkCount ?? -1,
                ["missing_cjk_chars"] = _nativeHud?.MissingCjkChars ?? string.Empty,
                ["board_open"] = _nativeHud?.BoardViewer.IsOpen ?? false,
                ["board_player_id"] = _nativeHud?.BoardViewer.PlayerId ?? 0,
                ["hud_lang_resolved"] = _nativeHud?.HudLanguageResolved ?? "en",
            },
            ["recent_events"] = CoopDiagnosticsProbe.GetRecentEventPayloads(),
        };
        CoopDiagnosticsProbe.Record("diag", "dump_snapshot", payload);
        string path = CoopDiagnosticsProbe.FilePath;
        return new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["path"] = path,
            ["bytes"] = CoopDiagnosticsProbe.CurrentFileBytes(),
            ["recent_events"] = CoopDiagnosticsProbe.GetRecentEvents().Count,
        };
    }

    private List<Dictionary<string, object?>> BuildDiagnosticsTeammates()
    {
        var list = new List<Dictionary<string, object?>>();
        CoopSession? session = _session;
        if (session == null) return list;
        foreach (TeammateStatusMessage status in session.Teammates.Values.OrderBy(t => t.PlayerId))
        {
            list.Add(new Dictionary<string, object?>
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
                ["board_slots"] = status.BoardSlots,
                ["hand_dice"] = status.HandDice,
            });
        }
        return list;
    }

    private List<BoardSlotSnapshot> BuildDiagnosticsLocalBoard()
    {
        try
        {
            BattleSystem? bs = SafeGameApi.FindBattleSystem();
            return SafeGameApi.ReadBoardSnapshot(bs, null);
        }
        catch { return new List<BoardSlotSnapshot>(); }
    }

    private List<HandDiceSnapshot> BuildDiagnosticsLocalHand()
    {
        try { return SafeGameApi.ReadHandSnapshot(SafeGameApi.FindBattleSystem()); }
        catch { return new List<HandDiceSnapshot>(); }
    }

    private string TestGiftReturnCommand(string[] args)
    {
        if (_battleAdapter == null) return ErrorJson("no active battle adapter");
        if (args == null || args.Length < 1 || string.IsNullOrWhiteSpace(args[0]))
            return ErrorJson("usage: coop_test_gift_return <giftId> [hand|move]");
        string mode = args.Length >= 2 ? args[1] : "hand";
        bool ok = _battleAdapter.TryTestReturnReceivedGift(args[0], mode, out string message);
        return Json(new Dictionary<string, object?>
        {
            ["ok"] = ok,
            ["gift_id"] = args[0],
            ["mode"] = mode,
            ["message"] = message,
        });
    }

    private string TestGiftMoveCommand(string[] args)
    {
        if (_battleAdapter == null) return ErrorJson("no active battle adapter");
        if (args == null || args.Length < 1 || string.IsNullOrWhiteSpace(args[0]))
            return ErrorJson("usage: coop_test_gift_move <giftId>");
        bool ok = _battleAdapter.TryTestMoveReceivedGiftToEmptySlot(args[0], out int newX, out int newY, out string message);
        return Json(new Dictionary<string, object?>
        {
            ["ok"] = ok,
            ["gift_id"] = args[0],
            ["new_slot_x"] = newX,
            ["new_slot_y"] = newY,
            ["message"] = message,
        });
    }

    private static bool ParseToggleOnOff(string[] args, out bool enabled)
    {
        string raw = args != null && args.Length > 0 ? args[0].Trim().ToLowerInvariant() : string.Empty;
        if (raw == "on" || raw == "true" || raw == "1" || raw == "allow" || raw == "yes")
        {
            enabled = true;
            return true;
        }
        if (raw == "off" || raw == "false" || raw == "0" || raw == "block" || raw == "no")
        {
            enabled = false;
            return true;
        }
        enabled = false;
        return false;
    }

    private string SetAllowAchievementsCommand(string[] args)
    {
        if (!ParseToggleOnOff(args, out bool allow))
            return ErrorJson("usage: coop_set_allow_achievements <on|off>");
        bool applied = SetAllowCoopAchievements(allow);
        return Json(new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["allow_coop_achievements"] = applied,
            ["allow_achievements_in_coop"] = ProfileAndComplianceService.AllowAchievementsInCoop,
            ["block_achievements"] = ProfileAndComplianceService.BlockAchievements,
            ["block_leaderboards_and_stats"] = ProfileAndComplianceService.BlockLeaderboardsAndStats,
        });
    }

    private string SetForceUnlockCommand(string[] args)
    {
        if (!ParseToggleOnOff(args, out bool enabled))
            return ErrorJson("usage: coop_set_force_unlock <on|off>");
        bool applied = SetForceAllUnlockedDebug(enabled);
        string forceModeNow = string.Empty;
        try { forceModeNow = Unlockables.ForceMode.ToString(); } catch { }
        return Json(new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["force_all_unlocked_debug"] = applied,
            ["force_all_unlocked"] = ProfileAndComplianceService.ForceAllUnlocked,
            ["unlock_force_mode"] = forceModeNow,
        });
    }

    private Dictionary<string, object?> BuildComplianceStatusDictionary()
    {
        (int blockedAchievements, int blockedLeaderboards, int blockedStats) = ProfileAndComplianceService.GetComplianceBlockedCounts();
        string forceModeNow = string.Empty;
        try { forceModeNow = Unlockables.ForceMode.ToString(); } catch { }
        return new Dictionary<string, object?>
        {
            ["isolation_enabled"] = ProfileAndComplianceService.IsIsolationEnabled,
            ["isolation_sticky"] = ProfileAndComplianceService.IsStickyUntilRestart,
            ["allow_achievements_in_coop"] = ProfileAndComplianceService.AllowAchievementsInCoop,
            ["block_achievements"] = ProfileAndComplianceService.BlockAchievements,
            ["block_leaderboards_and_stats"] = ProfileAndComplianceService.BlockLeaderboardsAndStats,
            ["force_all_unlocked"] = ProfileAndComplianceService.ForceAllUnlocked,
            ["force_all_unlocked_debug_pref"] = _forceAllUnlockedDebug,
            ["allow_coop_achievements_pref"] = _allowCoopAchievements,
            ["seeded_from_vanilla"] = ProfileAndComplianceService.SeededFromVanilla,
            ["seeded_source_path"] = ProfileAndComplianceService.SeededSourcePath,
            ["seeded_target_path"] = ProfileAndComplianceService.SeededTargetPath,
            ["unlock_force_mode"] = forceModeNow,
            ["blocked_counts"] = new Dictionary<string, object?>
            {
                ["achievements"] = blockedAchievements,
                ["leaderboards"] = blockedLeaderboards,
                ["stats"] = blockedStats,
            },
        };
    }

    private string ComplianceStatusCommand()
    {
        Dictionary<string, object?> payload = BuildComplianceStatusDictionary();
        payload["ok"] = true;
        return Json(payload);
    }

    private string TestUiDragReleaseCommand(string[] args)
    {
        if (args == null || args.Length < 2
            || !float.TryParse(args[0], out float sx) || !float.TryParse(args[1], out float sy))
            return ErrorJson("usage: coop_test_ui_drag_release <screenX> <screenY> [handIndex]");
        CoopTeammateVisualManager visual = TeammateVisual;
        visual.Update();
        int handIndex = visual.SelectedGiftHandIndex;
        if (args.Length >= 3 && int.TryParse(args[2], out int explicitHand)) handIndex = explicitHand;
        if (handIndex < 0) return ErrorJson("no_selected_dice");
        UnityEngine.Vector2 screenPos = new UnityEngine.Vector2(sx, sy);
        string message;
        int targetId = 0;
        int slotX = -1;
        int slotY = -1;
        bool ok;
        string path;
        string diceType = visual.SelectedDiceType;
        int faceValue = visual.SelectedFaceValue;
        CoopNativeHud hud = NativeHud;
        if (hud.BoardViewer.IsOpen)
        {
            path = "board_viewer";
            ok = hud.BoardViewer.TryHandleGiftReleaseAt(screenPos, handIndex, diceType, faceValue, out targetId, out slotX, out slotY, out message);
        }
        else
        {
            path = "native_hud";
            ok = hud.TryHandleGiftReleaseAt(screenPos, handIndex, diceType, faceValue, out targetId, out message);
        }
        return Json(new Dictionary<string, object?>
        {
            ["ok"] = ok,
            ["flow"] = path,
            ["hand_index"] = handIndex,
            ["to_player_id"] = targetId,
            ["slot_x"] = slotX,
            ["slot_y"] = slotY,
            ["message"] = message ?? string.Empty,
        });
    }

    private string TogglePartyPanelCommand(string[] args)
    {
        bool expanded;
        string raw = args != null && args.Length > 0 ? args[0].Trim().ToLowerInvariant() : string.Empty;
        if (raw == "on" || raw == "true" || raw == "1" || raw == "expand") expanded = SetPartyPanelExpanded(true);
        else if (raw == "off" || raw == "false" || raw == "0" || raw == "collapse") expanded = SetPartyPanelExpanded(false);
        else expanded = TogglePartyPanel();
        return Json(new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["party_panel_expanded"] = expanded,
        });
    }

    private string UiStatusCommand()
    {
        var avatars = new List<Dictionary<string, object?>>();
        CoopTeammateVisualManager? visual = _teammateVisual;
        if (visual != null)
        {
            foreach (TeammateAvatarSnapshot snap in visual.GetSnapshots())
            {
                avatars.Add(new Dictionary<string, object?>
                {
                    ["player_id"] = snap.PlayerId,
                    ["character"] = snap.CharacterName,
                    ["player_name"] = snap.PlayerName,
                    ["render_mode"] = snap.RenderMode,
                    ["sprite_driven"] = snap.SpriteDriven,
                    ["clone_mode"] = snap.CloneMode,
                    ["sprite_name"] = snap.SpriteName,
                    ["world"] = new[] { Math.Round(snap.WorldX, 3), Math.Round(snap.WorldY, 3), Math.Round(snap.WorldZ, 3) },
                    ["screen"] = new[] { Math.Round(snap.ScreenX, 1), Math.Round(snap.ScreenY, 1) },
                    ["body_screen"] = new[] { Math.Round(snap.BodyScreenX, 1), Math.Round(snap.BodyScreenY, 1) },
                    ["head_screen"] = new[] { Math.Round(snap.HeadScreenX, 1), Math.Round(snap.HeadScreenY, 1) },
                    ["foot_screen"] = new[] { Math.Round(snap.FootScreenX, 1), Math.Round(snap.FootScreenY, 1) },
                    ["order_index"] = snap.OrderIndex,
                    ["slot"] = snap.OrderIndex == 0 ? "1st" : snap.OrderIndex == 1 ? "2nd" : $"{snap.OrderIndex + 1}th",
                    ["is_downed"] = snap.IsDowned,
                    ["highlighted"] = snap.IsHighlighted,
                    ["on_screen"] = snap.OnScreen,
                    ["head_canvas_clone"] = snap.HeadCanvasClone,
                    ["head_heart_mode"] = snap.HeadHeartMode,
                    ["head_hp_text"] = snap.HeadHpText,
                    ["head_block_visible"] = snap.HeadBlockVisible,
                    ["head_block_text"] = snap.HeadBlockText,
                });
            }
        }
        int supportablePotions = 0;
        try
        {
            if (_battleAdapter?.IsInSelectDicePhase() == true)
            {
                foreach (LocalPotionSummary p in SafeGameApi.ReadLocalPotions())
                {
                    if (p.CanTargetTeammate && p.Effects != null && p.Effects.Count > 0)
                        supportablePotions++;
                }
            }
        }
        catch { }
        return Json(new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["native_hud_active"] = _nativeHud?.IsActive ?? false,
            ["avatars"] = avatars,
            ["avatar_count"] = avatars.Count,
            ["gift_highlight"] = visual?.GiftHighlightActive ?? false,
            ["gift_highlight_visible_count"] = _nativeHud?.GiftHighlightVisibleCount ?? 0,
            ["selected_gift_hand_index"] = visual?.SelectedGiftHandIndex ?? -1,
            ["selected_dice_type"] = visual?.SelectedDiceType ?? string.Empty,
            ["gift_drag_active"] = visual?.GiftDragActive ?? false,
            ["gift_previous_hand_index"] = visual?.PreviousSelectedGiftHandIndex ?? -1,
            ["gift_release_hand_index"] = visual?.LastReleaseGiftHandIndex ?? -1,
            ["gift_hotzones"] = _nativeHud?.BuildHotZoneScreenRects() ?? new List<Dictionary<string, object?>>(),
            ["teammate_board_slot_hits"] = _nativeHud?.BoardViewer.BuildSlotHitScreenRects() ?? new List<Dictionary<string, object?>>(),
            ["supportable_potion_count"] = supportablePotions,
            ["donate_bar_visible"] = _nativeHud?.DonateBarVisible ?? false,
            ["local_order_index"] = visual?.LocalOrderIndex ?? 0,
            ["party_panel_expanded"] = _nativeHud?.PartyPanelExpanded ?? false,
            ["hud_lang_mode"] = _nativeHud?.HudLanguageMode ?? "auto",
            ["hud_lang_resolved"] = _nativeHud?.HudLanguageResolved ?? "en",
            ["native_entity_canvas_count"] = CoopTeammateVisualManager.CountSceneEntityCanvases(),
            ["missing_cjk_count"] = _nativeHud?.MissingCjkCount ?? -1,
            ["missing_cjk_chars"] = _nativeHud?.MissingCjkChars ?? string.Empty,
            ["teammate_board_open"] = _nativeHud?.BoardViewer.IsOpen ?? false,
            ["teammate_board_player_id"] = _nativeHud?.BoardViewer.PlayerId ?? 0,
            ["teammate_board_slot_count"] = _nativeHud?.BoardViewer.SlotCount ?? 0,
            ["teammate_board_dice_count"] = _nativeHud?.BoardViewer.DiceCount ?? 0,
            ["teammate_board_hand_count"] = _nativeHud?.BoardViewer.HandCount ?? 0,
            ["teammate_board_visual_mode"] = _nativeHud?.BoardViewer.VisualMode ?? "fallback_tile",
            ["teammate_board_sprite_source"] = _nativeHud?.BoardViewer.SpriteResolution ?? "none",
            ["teammate_board_native_dice_count"] = _nativeHud?.BoardViewer.NativeDiceCount ?? 0,
            ["teammate_board_fallback_dice_count"] = _nativeHud?.BoardViewer.FallbackDiceCount ?? 0,
            ["teammate_board_face_ratio"] = Math.Round(_nativeHud?.BoardViewer.FaceRatio ?? 0f, 3),
            ["scene_name"] = SafeGameApi.GetActiveSceneName(),
        });
    }

    private string RejoinStatusCommand()
    {
        CoopSession? session = _session;
        return Json(new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["session_token"] = session?.SessionToken ?? string.Empty,
            ["is_rejoin"] = session?.LastJoinWasRejoin ?? false,
            ["disconnected_players"] = session?.DisconnectedPlayerIds.ToList() ?? new List<int>(),
            ["rejoin_state"] = _rejoinCoordinator?.StateName ?? "idle",
            ["used_local_save"] = _rejoinCoordinator?.UsedLocalSave ?? false,
            ["last_error"] = _rejoinCoordinator?.LastError ?? string.Empty,
            ["applied_revision"] = _rejoinCoordinator?.AppliedRevision ?? 0,
            ["applied_hash"] = _rejoinCoordinator?.AppliedHash ?? string.Empty,
            ["scene_name"] = SafeGameApi.GetActiveSceneName(),
        });
    }

    private string BackToLobbyCommand()
    {
        BackToLobby();
        return Json(new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["scene_name"] = SafeGameApi.GetActiveSceneName(),
            ["state"] = _session?.State.ToString() ?? "Disconnected",
        });
    }

    private string AvatarSwapOrderCommand()
    {
        bool swapped = RequestAttackOrderSwap();
        return Json(new Dictionary<string, object?>
        {
            ["ok"] = swapped,
            ["attack_order"] = _session?.AttackOrder.ToList() ?? new List<int>(),
            ["error"] = swapped ? string.Empty : "swap_failed",
        });
    }

    private string AvatarGiftSelectedCommand()
    {
        CoopSession? session = _session;
        CoopBattleAdapter? adapter = _battleAdapter;
        if (session == null || adapter == null) return ErrorJson("no active session");
        CoopTeammateVisualManager visual = TeammateVisual;
        visual.Update();
        int handIndex = visual.SelectedGiftHandIndex;
        if (handIndex < 0)
        {
            if (!SafeGameApi.TryGetSelectedHandDice(out handIndex, out _, out _, out _))
                return ErrorJson("no_selected_dice");
        }
        int localId = session.LocalPlayerId.Value;
        int targetId = 0;
        foreach (int id in session.AttackOrder)
        {
            if (id != localId) { targetId = id; break; }
        }
        if (targetId == 0)
        {
            foreach (int id in session.Teammates.Keys.OrderBy(k => k))
            {
                if (id != localId) { targetId = id; break; }
            }
        }
        if (targetId == 0) return ErrorJson("no_teammate_target");
        bool ok = adapter.TrySendGiftDice(handIndex, targetId, -1, -1, out string giftId, out string message);
        if (ok)
        {
            SafeGameApi.ClearSelectedHandDice();
            ShowToast(CoopHudStrings.GiftedDieToast(targetId, NativeHud.ResolvedLanguage), true);
        }
        else
        {
            ShowToast(CoopHudStrings.GiftFailedToast(message, NativeHud.ResolvedLanguage), false);
        }
        return Json(new Dictionary<string, object?>
        {
            ["ok"] = ok,
            ["hand_index"] = handIndex,
            ["to_player_id"] = targetId,
            ["gift_id"] = giftId ?? string.Empty,
            ["message"] = message ?? string.Empty,
        });
    }

    private string SelectHandDiceCommand(string[] args)
    {
        if (args == null || args.Length < 1 || !int.TryParse(args[0], out int handIndex) || handIndex < 0)
            return ErrorJson("usage: coop_select_hand_dice <handIndex>");
        try
        {
            DiceManager? dm = DiceManager.Instance;
            if (dm == null) return ErrorJson("dice_manager_missing");
            SafeGameApi.ClearSelectedHandDice();
            var hand = dm.GetAllGODicesOnHand();
            if (hand == null || handIndex >= hand.Length) return ErrorJson("hand_index_out_of_range");
            GameObjectDice? target = hand[handIndex];
            if (target == null || target.Pointer == IntPtr.Zero) return ErrorJson("hand_dice_missing");
            target.Select();
            bool selected = dm.HasDiceSelected && dm.SelectedDice != null && dm.SelectedDice.Pointer == target.Pointer;
            if (!selected)
            {
                // 测试桥模拟手牌点选：原生 Select 在无指针事件上下文时可能不写入 DiceManager 选中态
                try { dm.SelectedDice = target; } catch { }
                selected = dm.HasDiceSelected && dm.SelectedDice != null && dm.SelectedDice.Pointer == target.Pointer;
            }
            string diceType = string.Empty;
            int faceValue = 0;
            foreach (HandDiceSummary summary in SafeGameApi.ReadHandDice(SafeGameApi.FindBattleSystem()))
            {
                if (summary.HandIndex == handIndex)
                {
                    diceType = summary.DiceType;
                    faceValue = summary.FaceValue;
                    break;
                }
            }
            return Json(new Dictionary<string, object?>
            {
                ["ok"] = selected,
                ["hand_index"] = handIndex,
                ["selected"] = selected,
                ["dice_type"] = diceType,
                ["face_value"] = faceValue,
                ["error"] = selected ? string.Empty : "select_failed",
            });
        }
        catch (Exception ex)
        {
            return ErrorJson($"select_hand_dice_failed: {ex.Message}");
        }
    }

    private string UseAttachedPotionCommand(string[] args)
    {
        CoopSession? session = _session;
        CoopBattleAdapter? adapter = _battleAdapter;
        if (session == null || adapter == null) return ErrorJson("no active battle adapter");
        if (args == null || args.Length < 1 || !int.TryParse(args[0], out int potionIndex) || potionIndex < 0)
            return ErrorJson("usage: coop_use_attached_potion <potionIdx> [toPlayerId]");
        int? targetId = null;
        if (args.Length >= 2 && int.TryParse(args[1], out int parsedTarget) && parsedTarget > 0)
            targetId = parsedTarget;
        bool ok = adapter.TrySendSupportPotion(potionIndex, targetId, out string supportId, out string message);
        ShowToast(ok
            ? CoopHudStrings.UsedAttachedPotionToast(potionIndex, NativeHud.ResolvedLanguage)
            : CoopHudStrings.PotionFailedToast(message, NativeHud.ResolvedLanguage), ok);
        return Json(new Dictionary<string, object?>
        {
            ["ok"] = ok,
            ["potion_index"] = potionIndex,
            ["to_player_id"] = targetId ?? 0,
            ["support_id"] = supportId ?? string.Empty,
            ["message"] = message ?? string.Empty,
        });
    }

    private string SaveStatusCommand()
    {
        bool isolation = ProfileAndComplianceService.IsIsolationEnabled;
        bool shouldLoad = false;
        bool savedNull = true;
        bool activeNull = true;
        int activeSeed = 0;
        int activeSlot = -1;
        string savePath = string.Empty;
        try { savedNull = SaveDataManager.SavedData == null; } catch { }
        try { activeSeed = SafeGameApi.ReadIsolatedActiveRunSeed(); activeNull = activeSeed == 0; } catch { }
        try { shouldLoad = SaveDataManager.ShouldLoadActiveRun(); } catch { }
        try { activeSlot = SaveDataManager.CurrentActiveSlot; } catch { }
        try { savePath = SaveDataManager.GetSavePath(activeSlot >= 0 ? activeSlot : 1) ?? string.Empty; } catch { }
        return Json(new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["isolation_enabled"] = isolation,
            ["saved_data_null"] = savedNull,
            ["active_run_null"] = activeNull,
            ["active_seed"] = activeSeed,
            ["should_load_active_run"] = shouldLoad,
            ["current_active_slot"] = activeSlot,
            ["save_path"] = savePath,
        });
    }

    private string SelectCharCommand(string[] args)
    {
        CoopSession? session = _session;
        if (session == null) return ErrorJson("no active session");
        if (args == null || args.Length < 1 || string.IsNullOrWhiteSpace(args[0]))
            return ErrorJson("usage: coop_select_char <Cinder|Lisver|Nera|Mango>");
        bool ok = session.UpdateLocalLobbyProfile(args[0], null, null);
        if (!ok) return ErrorJson(session.LastError ?? "character update rejected");
        if (session.IsHost) _lastError = null;
        return Json(new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["local_character"] = session.LocalCharacter,
            ["lobby_players"] = BuildLobbyPlayers(session),
        });
    }

    private string MapStatusCommand()
    {
        MapStatusSnapshot status = SafeGameApi.ReadMapStatus();
        return Json(new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["game_state"] = status.GameState,
            ["map_state"] = status.MapState,
            ["area_index"] = status.AreaIndex,
            ["area_title"] = status.AreaTitle,
            ["current_coord"] = new[] { status.CurrentX, status.CurrentY },
            ["current_tile_type"] = status.CurrentTileType,
            ["waiting_to_choose_next_path"] = status.WaitingToChooseNextPath,
            ["next_selectable_tiles"] = status.NextSelectableTiles.Select(t => new Dictionary<string, object?>
            {
                ["x"] = t.X,
                ["y"] = t.Y,
                ["tile_type"] = t.TileType,
                ["is_boss"] = t.IsBoss,
                ["is_elite"] = t.IsElite,
                ["is_required"] = t.IsRequired,
                ["next_coords"] = (t.NextCoords ?? new List<(int X, int Y)>())
                    .Select(c => new[] { c.X, c.Y }).ToList(),
            }).ToList(),
            ["all_tiles"] = status.AllTiles.Select(t => new Dictionary<string, object?>
            {
                ["x"] = t.X,
                ["y"] = t.Y,
                ["tile_type"] = t.TileType,
                ["is_boss"] = t.IsBoss,
                ["is_elite"] = t.IsElite,
                ["is_required"] = t.IsRequired,
                ["next_coords"] = (t.NextCoords ?? new List<(int X, int Y)>())
                    .Select(c => new[] { c.X, c.Y }).ToList(),
            }).ToList(),
            ["tile_counts"] = status.TileCounts,
        });
    }

    private string MapMoveCommand(string[] args)
    {
        CoopSession? session = _session;
        if (session == null) return ErrorJson("no active session");
        if (!session.IsHost) return ErrorJson("only host can move map");
        if (session.State != CoopSessionState.InRun) return ErrorJson("run not active");
        if (args == null || args.Length < 2)
            return ErrorJson("usage: coop_map_move <x> <y>");
        if (!int.TryParse(args[0], out int x) || !int.TryParse(args[1], out int y))
            return ErrorJson("x and y must be integers");
        if (!SafeGameApi.TryClickMapTileByCoord(x, y, out string tileType, out string error))
            return ErrorJson($"map_move_failed: {error}");

        MapMoveMessage? latest = session.LatestMapMove;
        return Json(new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["x"] = x,
            ["y"] = y,
            ["tile_type"] = tileType,
            ["move_seq"] = latest?.MoveSeq ?? session.MapMoveSeq,
            ["area_index"] = latest?.AreaIndex ?? session.CurrentAreaIndex,
        });
    }

    private string NodeFinishCommand(string[] args)
    {
        CoopSession? session = _session;
        if (session == null) return ErrorJson("no active session");
        int optionIndex = 0;
        if (args != null && args.Length >= 1 && int.TryParse(args[0], out int parsed) && parsed >= 0)
            optionIndex = parsed;

        bool ok = false;
        bool continuing = false;
        string error = string.Empty;
        string action = string.Empty;

        RunProgressInfo progress = SafeGameApi.ReadRunProgress();
        MapStatusSnapshot mapNow = SafeGameApi.ReadMapStatus();
        bool mapInteractiveNow = string.Equals(mapNow.MapState, "SelectTile", StringComparison.OrdinalIgnoreCase)
            || string.Equals(mapNow.MapState, "MovePlayer", StringComparison.OrdinalIgnoreCase);
        if ((progress.GameState == "FloorEndSuccess" || progress.GameState == "Map") && mapInteractiveNow)
        {
            return Json(new Dictionary<string, object?>
            {
                ["ok"] = true,
                ["action"] = "noop",
                ["continuing"] = false,
                ["node_barrier_waiting"] = _runAdapter?.NodeBarrierWaiting ?? session.IsNodeBarrierWaiting,
                ["node_barrier_type"] = _runAdapter?.NodeBarrierType ?? session.CurrentNodeBarrierType,
                ["node_barrier_seq"] = _runAdapter?.NodeBarrierSeq ?? 0,
                ["coord"] = new[] { mapNow.CurrentX, mapNow.CurrentY },
                ["game_state"] = mapNow.GameState,
                ["map_state"] = mapNow.MapState,
            });
        }
        BattleSystem? bs = SafeGameApi.FindBattleSystem();
        BattleSystem.TurnState battleState = BattleSystem.TurnState.None;
        if (bs != null)
        {
            try { battleState = bs.CurrentTurnState; } catch { }
        }

        // BattleSystem 结束战斗后 turn_state 会停留在 ContinueAfterWin，进入非战斗楼层时
        // 不能按残留战斗状态路由，否则会在 Event/Shop/Loot 层误调 RewardsUI.EndRewards 触发旧 BattleReward 屏障。
        bool isBattleReward = progress.GameState != "EventFloor"
            && progress.GameState != "ShopFloor"
            && progress.GameState != "LootFloor"
            && battleState == BattleSystem.TurnState.SelectReward;

        if (progress.GameState == "ShopFloor")
        {
            action = "shop";
            ok = SafeGameApi.TryFinishCurrentShop(out error);
        }
        else if (progress.GameState == "EventFloor")
        {
            action = "event";
            ok = SafeGameApi.TryFinishCurrentEvent(optionIndex, out error, out continuing);
        }
        else if (progress.GameState == "LootFloor")
        {
            action = "loot";
            ok = SafeGameApi.TryFinishCurrentLoot(out error);
        }
        else if (progress.GameState == "MapAreaFinish")
        {
            action = "area_finish";
            ok = SafeGameApi.TryFinishCurrentArea(out error);
        }
        else if (isBattleReward)
        {
            action = "battle_reward";
            ok = SafeGameApi.TryFinishCurrentBattleReward(out error);
        }
        else if (progress.GameState == "BattleFloor")
        {
            return ErrorJson($"battle_reward_not_ready:{battleState}");
        }
        else
        {
            // 某些节点场景已结束但 State 尚未切换时按当前地图节点类型走通用收尾
            action = "generic";
            if (SafeGameApi.TryFinishCurrentBattleReward(out error)) ok = true;
            else if (SafeGameApi.TryFinishCurrentShop(out error)) ok = true;
            else if (SafeGameApi.TryFinishCurrentLoot(out error)) ok = true;
            else ok = SafeGameApi.TryFinishCurrentEvent(optionIndex, out error, out continuing);
        }

        if (!ok) return ErrorJson($"node_finish_failed: {error}");

        MapStatusSnapshot mapStatus = SafeGameApi.ReadMapStatus();
        CoopRunAdapter? runAdapter = _runAdapter;
        return Json(new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["action"] = action,
            ["continuing"] = continuing,
            ["node_barrier_waiting"] = runAdapter?.NodeBarrierWaiting ?? session.IsNodeBarrierWaiting,
            ["node_barrier_type"] = runAdapter?.NodeBarrierType ?? session.CurrentNodeBarrierType,
            ["node_barrier_seq"] = runAdapter?.NodeBarrierSeq ?? 0,
            ["coord"] = new[] { mapStatus.CurrentX, mapStatus.CurrentY },
            ["game_state"] = mapStatus.GameState,
            ["map_state"] = mapStatus.MapState,
        });
    }

    private string RunStatusCommand()
    {
        CoopSession? session = _session;
        CoopRunAdapter? runAdapter = _runAdapter;
        RunProgressInfo progress = SafeGameApi.ReadRunProgress();
        MapStatusSnapshot mapStatus = SafeGameApi.ReadMapStatus();
        return Json(new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["state"] = session?.State.ToString() ?? "Disconnected",
            ["role"] = _role,
            ["local_character"] = session?.LocalCharacter ?? string.Empty,
            ["game_state"] = progress.GameState,
            ["map_state"] = progress.MapState,
            ["area_index"] = progress.AreaIndex,
            ["area_title"] = progress.AreaTitle,
            ["current_coord"] = new[] { mapStatus.CurrentX, mapStatus.CurrentY },
            ["current_tile_type"] = mapStatus.CurrentTileType,
            ["battles_won"] = Math.Max(progress.BattlesWon, runAdapter?.BattlesWon ?? 0),
            ["gold"] = progress.Gold,
            ["hp"] = progress.Hp,
            ["max_hp"] = progress.MaxHp,
            ["character"] = progress.Character,
            ["node_barrier_waiting"] = runAdapter?.NodeBarrierWaiting ?? false,
            ["node_barrier_type"] = runAdapter?.NodeBarrierType ?? string.Empty,
            ["node_barrier_seq"] = runAdapter?.NodeBarrierSeq ?? 0,
            ["run_finished"] = runAdapter?.RunFinished ?? false,
            ["last_run_summary"] = runAdapter?.LastRunSummary ?? string.Empty,
            ["status_notice"] = runAdapter?.StatusNotice ?? string.Empty,
            ["lobby_players"] = session != null ? BuildLobbyPlayers(session) : new List<Dictionary<string, object?>>(),
        });
    }

    private static List<Dictionary<string, object?>> BuildLobbyPlayers(CoopSession session)
    {
        var result = new List<Dictionary<string, object?>>();
        LobbyStateMessage? lobby = session.LobbyState;
        if (lobby?.Players == null) return result;
        foreach (LobbyPlayerInfo player in lobby.Players)
        {
            result.Add(new Dictionary<string, object?>
            {
                ["player_id"] = player.PlayerId,
                ["name"] = player.Name,
                ["character"] = player.CharacterName,
                ["ready"] = player.Ready,
            });
        }
        return result;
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

    public bool TryGiftDiceFromUi(int handIndex, int? toPlayerId, out string message)
    {
        CoopBattleAdapter? adapter = _battleAdapter;
        if (adapter == null) { message = "no_active_battle_adapter"; return false; }
        if (handIndex < 0) { message = "invalid_hand_index"; return false; }
        if (!_uiGiftGate.TryAcquire(handIndex, Environment.TickCount64, toPlayerId ?? 0, -1, -1))
        {
            message = "duplicate_suppressed";
            CoopDiagnosticsProbe.Record("gift", "ui_trigger_duplicate", new { hand_index = handIndex, target = toPlayerId ?? 0 });
            return false;
        }
        bool ok = adapter.TrySendGiftDice(handIndex, toPlayerId, -1, -1, out _, out message);
        if (!ok) _uiGiftGate.Release(handIndex);
        else CoopDiagnosticsProbe.Record("gift", "ui_gift", new { hand_index = handIndex, target = toPlayerId ?? 0, ok = true });
        return ok;
    }

    public bool TryRejectGiftFromUi(string giftId, out string message)
    {
        CoopBattleAdapter? adapter = _battleAdapter;
        if (adapter == null) { message = "no_active_battle_adapter"; return false; }
        return adapter.TryRejectReceivedGift(giftId, "rejected_by_receiver", out message);
    }

    public bool TryUseSupportPotionFromUi(int potionIndex, int? toPlayerId, out string message)
    {
        CoopBattleAdapter? adapter = _battleAdapter;
        if (adapter == null) { message = "no_active_battle_adapter"; return false; }
        return adapter.TrySendSupportPotion(potionIndex, toPlayerId, out _, out message);
    }

    private string GiftDiceCommand(string[] args)
    {
        if (_battleAdapter == null) return ErrorJson("no active battle adapter");
        if (args == null || args.Length < 1 || !int.TryParse(args[0], out int handIndex) || handIndex < 0)
            return ErrorJson("usage: coop_gift_dice <handIdx> [toPlayerId] [slotX] [slotY]");
        int? toPlayerId = null;
        if (args.Length >= 2 && int.TryParse(args[1], out int parsedTo) && parsedTo > 0)
            toPlayerId = parsedTo;
        int prefX = -1;
        int prefY = -1;
        if (args.Length >= 4)
        {
            if (!int.TryParse(args[2], out prefX) || !int.TryParse(args[3], out prefY))
                return ErrorJson("slotX and slotY must be integers");
        }
        if (!_battleAdapter.TrySendGiftDice(handIndex, toPlayerId, prefX, prefY, out string giftId, out string message))
            return ErrorJson($"gift_dice_failed: {message}");
        return Json(new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["gift_id"] = giftId,
            ["hand_index"] = handIndex,
            ["to_player_id"] = toPlayerId ?? 0,
            ["preferred_slot_x"] = prefX,
            ["preferred_slot_y"] = prefY,
        });
    }

    private string RejectGiftCommand(string[] args)
    {
        if (_battleAdapter == null) return ErrorJson("no active battle adapter");
        if (args == null || args.Length < 1 || string.IsNullOrWhiteSpace(args[0]))
            return ErrorJson("usage: coop_reject_gift <giftId> [reason]");
        string reason = args.Length >= 2 ? string.Join(" ", args.Skip(1)) : "rejected_by_receiver";
        if (!_battleAdapter.TryRejectReceivedGift(args[0], reason, out string message))
            return ErrorJson($"reject_gift_failed: {message}");
        return Json(new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["gift_id"] = args[0],
            ["reason"] = reason,
        });
    }

    private string GiftPotionCommand(string[] args)
    {
        if (_battleAdapter == null) return ErrorJson("no active battle adapter");
        if (args == null || args.Length < 1 || !int.TryParse(args[0], out int potionIndex) || potionIndex < 0)
            return ErrorJson("usage: coop_gift_potion <potionIdx> [toPlayerId]");
        int? toPlayerId = null;
        if (args.Length >= 2 && int.TryParse(args[1], out int parsedTo) && parsedTo > 0)
            toPlayerId = parsedTo;
        if (!_battleAdapter.TrySendSupportPotion(potionIndex, toPlayerId, out string supportId, out string message))
            return ErrorJson($"gift_potion_failed: {message}");
        return Json(new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["support_id"] = supportId,
            ["potion_index"] = potionIndex,
            ["to_player_id"] = toPlayerId ?? 0,
        });
    }

    private string GivePotionCommand(string[] args)
    {
        if (!ProfileAndComplianceService.IsIsolationEnabled)
            return ErrorJson("give_potion requires profile isolation");
        if (_session == null || _session.State != CoopSessionState.InBattle)
            return ErrorJson("battle not active");
        if (args == null || args.Length < 1 || string.IsNullOrWhiteSpace(args[0]))
            return ErrorJson("usage: coop_give_potion <title>");
        string title = string.Join(" ", args).Trim();
        if (!SafeGameApi.GrantRunestoneLocal(title, out string error))
            return ErrorJson($"give_potion_failed: {error}");
        return Json(new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["title"] = title,
        });
    }

    private string TestComplianceCommand()
    {
        if (!ProfileAndComplianceService.IsIsolationEnabled)
            return ErrorJson("compliance probe requires profile isolation");
        ProfileAndComplianceService.ComplianceProbeResult delta = ProfileAndComplianceService.RunComplianceProbe();
        if (delta.AchievementsDelta + delta.LeaderboardsDelta + delta.StatsDelta <= 0)
            return ErrorJson("compliance probe blocked nothing");
        (int a, int l, int s) = ProfileAndComplianceService.GetComplianceBlockedCounts();
        return Json(new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["achievements_delta"] = delta.AchievementsDelta,
            ["leaderboards_delta"] = delta.LeaderboardsDelta,
            ["stats_delta"] = delta.StatsDelta,
            ["allow_achievements_in_coop"] = ProfileAndComplianceService.AllowAchievementsInCoop,
            ["block_achievements"] = ProfileAndComplianceService.BlockAchievements,
            ["block_leaderboards_and_stats"] = ProfileAndComplianceService.BlockLeaderboardsAndStats,
            ["counts"] = new Dictionary<string, object?>
            {
                ["achievements"] = a,
                ["leaderboards"] = l,
                ["stats"] = s,
            },
        });
    }

    private string TriggerSaveCommand()
    {
        if (!ProfileAndComplianceService.IsIsolationEnabled)
            return ErrorJson("save probe requires profile isolation");
        string path = SafeGameApi.TriggerSaveForIsolationProbe();
        if (string.IsNullOrEmpty(path))
            return ErrorJson("save probe failed to obtain isolated path");
        return Json(new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["save_path"] = path,
            ["isolation_enabled"] = ProfileAndComplianceService.IsIsolationEnabled,
            ["isolation_sticky"] = ProfileAndComplianceService.IsStickyUntilRestart,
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
        try
        {
            if (string.IsNullOrWhiteSpace(message)) return;
            string low = message.ToLowerInvariant();
            if (low.Contains("disconnect") || low.Contains("heartbeat") || low.Contains("handshake")
                || low.Contains("rejoin") || low.Contains("version") || low.Contains("connected"))
            {
                CoopDiagnosticsProbe.Record("net", "session_log", new { message });
            }
        }
        catch { }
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
        CoopRunAdapter? runAdapter = _runAdapter;

        _session = null;
        _battleAdapter = null;
        _runAdapter = null;
        _transport = null;
        _role = "offline";
        _transportMode = "offline";
        _boundPort = 0;
        _lastStatusPushMs = 0;
        _rejoinCredentialTarget = string.Empty;
        _lastPersistedRejoinTarget = string.Empty;
        _lastPersistedRejoinToken = string.Empty;
        _lastPersistedRejoinPlayerId = 0;

        try { _rejoinCoordinator?.Dispose(); } catch { }
        _rejoinCoordinator = null;
        try { _nativeHud?.BoardViewer.Close(); } catch { }
        try { _teammateVisual?.Cleanup(); } catch { }
        CoopDiagnosticsProbe.Record("net", "session_stop", new { wait_for_stop = waitForStop });
        CoopDiagnosticsProbe.SetRole("offline");

        SteamP2PTransport? steam = _steamTransport;
        _steamTransport = null;
        if (steam != null)
        {
            try { steam.LobbyJoinRequested -= OnSteamLobbyJoinRequested; } catch { }
        }

        if (session != null)
        {
            session.LogMessage -= OnSessionLog;
        }

        try
        {
            runAdapter?.Dispose();
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopRuntime] dispose run adapter failed: {ex.Message}");
        }

        try
        {
            adapter?.Dispose();
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopRuntime] dispose battle adapter failed: {ex.Message}");
        }

        // 必须先停止会话（触发传输层 CloseSession/LeaveLobby），再 Dispose Steam 传输，
        // 否则 Dispose 先置 _started=false 会导致 StopAsync 早退、房间无法离开。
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

        if (steam != null)
        {
            try { steam.Dispose(); } catch (Exception ex) { MelonLogger.Warning($"[CoopRuntime] dispose steam transport failed: {ex.Message}"); }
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
