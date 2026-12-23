using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using DitdCoop.Core;
using DitdCoop.Protocol;
using DitdFramework;
using Il2Cpp;
using MelonLoader;
using UnityEngine;

namespace DitdCoop.GameAdapter;

/// <summary>
/// 极简 IMGUI 联机面板：默认右上角常驻状态条 + 紧凑队友 HUD 卡片，F9 或点击状态条按钮展开主面板。
/// 所有绘制与交互都包裹异常保护，避免 UI 异常影响游戏渲染。
/// </summary>
public sealed class CoopOverlayUi
{
    private const float BarWidth = 480f;
    private const float BarHeight = 28f;
    private const float BarRightMargin = 120f;
    public const float PanelWidth = CoopOverlayGeometry.PanelWidth;
    public const float PanelHeight = CoopOverlayGeometry.PanelHeight;
    public const float PanelTop = CoopOverlayGeometry.PanelTop;
    public const float PanelRightMargin = CoopOverlayGeometry.PanelRightMargin;
    // 高分屏下 IMGUI 默认 12px 字号偏小，整体等比放大并允许面板内切换。
    public const float DefaultUiScale = CoopOverlayGeometry.DefaultUiScale;
    private static readonly float[] UiScaleOptions = { 1f, 1.25f, 1.5f, 1.75f };
    private static readonly string[] SelectableCharacters = { "Cinder", "Lisver", "Nera", "Mango" };
    private static readonly string[] DifficultyOptions = { "D0", "D1", "D2", "D3" };

    private readonly CoopRuntimeController _controller;
    private bool _expanded;
    private string _hostInput = "127.0.0.1";
    private string _portInput = "17900";
    private string _transportMode = "steam";
    private string _lobbyIdInput = string.Empty;
    private string _lastLobbyId = string.Empty;
    private string _lastResult = string.Empty;
    private long _lastErrorLogMs;
    private Vector2 _panelScroll;
    private GUIStyle? _statusLabelStyle;
    private float _uiScale;
    // IMGUI 每帧至少 Layout+Repaint 两次回调，开面板时的昂贵查询必须节流缓存，否则会明显掉帧。
    private const long PanelDataRefreshMs = 500;
    private const long FriendsRefreshMs = 2000;
    private long _panelDataRefreshedAtMs = -PanelDataRefreshMs;
    private RunProgressInfo? _cachedRunProgress;
    private MapStatusSnapshot? _cachedMapStatus;
    private string _cachedSceneName = string.Empty;
    private (int Hp, int MaxHp, int Block) _cachedLocalHealth;
    private bool _cachedSteamAvailable;
    private List<HandDiceSummary> _cachedHandDice = new();
    private List<LocalPotionSummary> _cachedPotions = new();
    private List<Dictionary<string, object?>> _cachedReceivedGifts = new();
    private long _friendsRefreshedAtMs = -FriendsRefreshMs;
    private IReadOnlyList<SteamFriendInfo> _cachedFriends = Array.Empty<SteamFriendInfo>();
    private static readonly RunProgressInfo EmptyRunProgress = new("-", "-", 0, "-", "-", 0, 0, 0, 0);
    private static readonly MapStatusSnapshot EmptyMapStatus = new("-", "-", 0, "-", 0, 0, "-", false, new List<MapTileSummary>(), new List<MapTileSummary>(), new Dictionary<string, int>());

    public CoopOverlayUi(CoopRuntimeController controller)
    {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _uiScale = LoadUiScale();
        _controller.OverlayUiScale = _uiScale;
    }

    public void OnGui()
    {
        Matrix4x4 previousMatrix = GUI.matrix;
        try
        {
            float scale = _uiScale;
            if (Math.Abs(scale - 1f) > 0.001f)
                GUI.matrix = Matrix4x4.TRS(Vector3.zero, Quaternion.identity, new Vector3(scale, scale, 1f));
            float viewWidth = Screen.width / scale;
            float viewHeight = Screen.height / scale;

            Event? evt = Event.current;
            KeyCode toggleKey = _controller.OverlayToggleKey;
            if (evt != null && evt.type == EventType.KeyDown && evt.keyCode == toggleKey)
            {
                SetExpanded(!_expanded);
                evt.Use();
            }

            if (ShouldShowStatusBar())
                DrawStatusBar(viewWidth, viewHeight);
            if (!_controller.NativeHudActive)
            {
                DrawTeammateHud(viewWidth);
                DrawBlockerNotice(viewWidth);
            }
            if (_expanded)
                DrawPanel(viewWidth, viewHeight);
        }
        catch (Exception ex)
        {
            long now = Environment.TickCount64;
            if (now - _lastErrorLogMs > 1000)
            {
                _lastErrorLogMs = now;
                MelonLogger.Warning($"[CoopOverlay] OnGUI failed: {ex.Message}");
            }
        }
        finally
        {
            GUI.matrix = previousMatrix;
        }
    }

    private static float LoadUiScale()
    {
        float scale = CoopPreferences.Read("OverlayUiScale", DefaultUiScale, "IMGUI overlay scale factor");
        string? env = Environment.GetEnvironmentVariable("DITD_COOP_UI_SCALE");
        if (!string.IsNullOrWhiteSpace(env)
            && float.TryParse(env.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed)
            && parsed >= 0.5f && parsed <= 3f)
            scale = parsed;
        return scale >= 0.5f && scale <= 3f ? scale : DefaultUiScale;
    }

    private string CycleUiScale()
    {
        int next = 0;
        for (int i = 0; i < UiScaleOptions.Length; i++)
        {
            if (Math.Abs(UiScaleOptions[i] - _uiScale) < 0.01f)
            {
                next = (i + 1) % UiScaleOptions.Length;
                break;
            }
        }
        _uiScale = UiScaleOptions[next];
        _controller.OverlayUiScale = _uiScale;
        CoopPreferences.Write("OverlayUiScale", _uiScale, DefaultUiScale, "IMGUI overlay scale factor");
        return $"ui_scale={Mathf.RoundToInt(_uiScale * 100f)}%";
    }

    private void SetExpanded(bool expanded)
    {
        _expanded = expanded;
        _controller.SetOverlayExpanded(expanded);
    }

    private bool ShouldShowStatusBar()
    {
        if (_expanded) return true;
        CoopSession? session = _controller.Session;
        if (session == null || session.State == CoopSessionState.Disconnected) return true;
        if (!_controller.NativeHudActive) return true;
        if (!session.RemoteConnected) return true;
        if (session.DisconnectedPlayerIds.Count > 0) return true;
        return false;
    }

    private void DrawStatusBar(float viewWidth, float viewHeight)
    {
        float rightMargin = Math.Max(BarRightMargin, viewHeight * BarRightMargin / 720f);
        float x = Math.Max(8f, viewWidth - BarWidth - rightMargin);
        var rect = new Rect(x, 6f, BarWidth, BarHeight);
        GUI.Box(rect, string.Empty);
        float buttonWidth = 104f;
        if (_statusLabelStyle == null)
        {
            _statusLabelStyle = new GUIStyle(GUI.skin.label)
            {
                alignment = TextAnchor.MiddleLeft,
                wordWrap = false,
                clipping = TextClipping.Clip,
                fontSize = 12,
                padding = new RectOffset(0, 0, 0, 0),
            };
        }
        GUI.Label(new Rect(rect.x + 8f, rect.y + 3f, rect.width - buttonWidth - 16f, 22f), BuildStatusLine(), _statusLabelStyle);
        string hotkey = _controller.OverlayToggleKey.ToString();
        string buttonText = _expanded ? $"[Hide {hotkey}]" : $"[Co-op {hotkey}]";
        if (GUI.Button(new Rect(rect.x + rect.width - buttonWidth - 4f, rect.y + 3f, buttonWidth, 22f), buttonText))
            SetExpanded(!_expanded);
    }

    private string BuildStatusLine()
    {
        CoopSession? session = _controller.Session;
        if (session == null || session.State == CoopSessionState.Disconnected)
            return "Co-op: Offline";

        string role = session.IsHost ? "Host" : "Client";
        string connected = session.RemoteConnected ? "Connected" : "Waiting";
        string seed = session.SessionSeed.ToString();
        int area = session.CurrentAreaIndex > 0 ? session.CurrentAreaIndex : 1;

        var sb = new StringBuilder();
        sb.Append(role).Append(" | ").Append(connected)
          .Append(" | Seed ").Append(seed)
          .Append(" | Area ").Append(area);

        string notice = _controller.RunAdapter?.StatusNotice ?? string.Empty;
        if (!string.IsNullOrEmpty(notice))
            sb.Append(" | ").Append(notice);

        if (_controller.BattleAdapter?.IsLocalDowned == true)
            sb.Append(" [DOWNED]");
        return sb.ToString();
    }

    private void DrawTeammateHud(float viewWidth)
    {
        CoopSession? session = _controller.Session;
        if (session == null || session.State == CoopSessionState.Disconnected)
            return;

        float x = Math.Max(8f, viewWidth - BarWidth - 8f);
        string blocker = _controller.RunAdapter?.StatusNotice ?? string.Empty;
        float y = 36f + (string.IsNullOrEmpty(blocker) ? 0f : 28f);
        float width = 360f;
        LobbyStateMessage? lobby = session.LobbyState;
        IReadOnlyDictionary<int, TeammateStatusMessage> teammates = session.Teammates;
        CoopRunAdapter? run = _controller.RunAdapter;
        CoopBattleAdapter? battle = _controller.BattleAdapter;

        var rows = new List<(int Id, string Name, string Character, TeammateStatusMessage? Status)>();
        if (lobby?.Players != null)
        {
            foreach (LobbyPlayerInfo p in lobby.Players)
            {
                teammates.TryGetValue(p.PlayerId, out TeammateStatusMessage? st);
                rows.Add((p.PlayerId, p.Name, p.CharacterName, st));
            }
        }
        else
        {
            foreach (TeammateStatusMessage st in teammates.Values.OrderBy(t => t.PlayerId))
                rows.Add((st.PlayerId, $"P{st.PlayerId}", "?", st));
        }
        if (rows.Count == 0) return;

        float rowHeight = 22f;
        var boxRect = new Rect(x, y, width, rows.Count * rowHeight + 6f);
        GUI.Box(boxRect, string.Empty);
        int localId = session.LocalPlayerId.Value;
        for (int i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            TeammateStatusMessage? st = row.Status;
            string hp = st != null ? $"{st.Hp}/{st.MaxHp}" : "-/-";
            string blk = st != null ? st.Block.ToString() : "-";
            string energy = st != null ? st.Energy.ToString() : "-";
            string hand = st != null ? $"{st.HandCount}/{st.BoardCount}" : "-/-";
            string badge = BuildTeammateBadge(session, run, battle, row.Id, localId, st);
            string line = $"P{row.Id} ({row.Character}) {row.Name} | HP {hp} Blk {blk} E {energy} H/B {hand}";
            if (!string.IsNullOrEmpty(badge))
                line += " | " + badge;
            GUI.Label(new Rect(x + 6f, y + 3f + i * rowHeight, width - 12f, rowHeight - 2f), line);
        }
    }

    private static string BuildTeammateBadge(
        CoopSession session,
        CoopRunAdapter? run,
        CoopBattleAdapter? battle,
        int playerId,
        int localId,
        TeammateStatusMessage? status)
    {
        bool downed = status?.IsDowned == true || (playerId == localId && battle?.IsLocalDowned == true);
        if (downed && session.State == CoopSessionState.InBattle) return "DOWNED";
        if (run != null && run.NodeBarrierWaiting)
        {
            if (run.NodeWaitingPlayers.Contains(playerId))
                return "WAITING " + run.NodeBarrierType;
            if (run.NodeReadyPlayers.Contains(playerId))
                return "READY";
        }
        if (run != null && !session.IsHost && run.StatusNotice.StartsWith("Waiting for Host", StringComparison.OrdinalIgnoreCase)
            && playerId == 1)
            return "HOST PICKING MAP";
        if (playerId == localId && battle?.LocalReady == true) return "READY";
        if (status?.IsReady == true) return "READY";
        return string.Empty;
    }

    private void DrawBlockerNotice(float viewWidth)
    {
        string notice = _controller.RunAdapter?.StatusNotice ?? string.Empty;
        if (string.IsNullOrEmpty(notice)) return;
        float width = Math.Min(620f, viewWidth - 32f);
        float x = Math.Max(8f, (viewWidth - width) / 2f);
        var rect = new Rect(x, 38f, width, 24f);
        GUI.Box(rect, string.Empty);
        GUI.Label(new Rect(rect.x + 8f, rect.y + 3f, rect.width - 16f, rect.height - 6f), notice);
    }

    private void RefreshPanelDataIfDue()
    {
        long now = Environment.TickCount64;
        if (now - _panelDataRefreshedAtMs < PanelDataRefreshMs)
            return;
        _panelDataRefreshedAtMs = now;
        // 查询失败时保留上次缓存或空默认值，避免下帧重复触发昂贵查询。
        try { _cachedRunProgress = SafeGameApi.ReadRunProgress() ?? _cachedRunProgress ?? EmptyRunProgress; } catch { }
        try { _cachedMapStatus = SafeGameApi.ReadMapStatus() ?? _cachedMapStatus ?? EmptyMapStatus; } catch { }
        try { _cachedSceneName = SafeGameApi.GetActiveSceneName() ?? string.Empty; } catch { }
        try { _cachedLocalHealth = _controller.GetLocalHealthSnapshot(); } catch { }
        try { _cachedSteamAvailable = _controller.SteamAvailable || (_transportMode == "steam" && SteamProbe(out _)); } catch { }
        CoopBattleAdapter? adapter = _controller.BattleAdapter;
        if (adapter != null)
        {
            try
            {
                BattleSystem? bs = SafeGameApi.FindBattleSystem();
                _cachedHandDice = bs != null ? SafeGameApi.ReadHandDice(bs) : new List<HandDiceSummary>();
                _cachedPotions = DitdFramework.SafeGameApi.ReadLocalPotions();
            }
            catch { }
            try { _cachedReceivedGifts = adapter.GetReceivedGiftSummaries() ?? new List<Dictionary<string, object?>>(); } catch { }
        }
        else
        {
            _cachedHandDice = new List<HandDiceSummary>();
            _cachedPotions = new List<LocalPotionSummary>();
            _cachedReceivedGifts = new List<Dictionary<string, object?>>();
        }
    }

    private IReadOnlyList<SteamFriendInfo> GetCachedFriends()
    {
        long now = Environment.TickCount64;
        if (now - _friendsRefreshedAtMs >= FriendsRefreshMs)
        {
            _friendsRefreshedAtMs = now;
            try { _cachedFriends = _controller.GetOnlineSteamFriends() ?? Array.Empty<SteamFriendInfo>(); }
            catch { _cachedFriends = Array.Empty<SteamFriendInfo>(); }
        }
        return _cachedFriends;
    }

    private void DrawPanel(float viewWidth, float viewHeight)
    {
        RefreshPanelDataIfDue();
        float x = Math.Max(PanelRightMargin, viewWidth - PanelWidth - PanelRightMargin);
        float maxHeight = Math.Max(260f, viewHeight - 48f);
        float panelHeight = Math.Min(PanelHeight, maxHeight);
        var area = new Rect(x, PanelTop, PanelWidth, panelHeight);
        GUILayout.BeginArea(area, GUI.skin.box);
        _panelScroll = GUILayout.BeginScrollView(_panelScroll);

        DrawTransportSection();
        DrawLobbySection();

        GUILayout.BeginHorizontal();
        bool allLobbyReady = true;
        if (_controller.Session?.State == CoopSessionState.Lobby && _controller.Session.LobbyState?.Players != null)
        {
            foreach (LobbyPlayerInfo player in _controller.Session.LobbyState.Players)
            {
                if (!player.Ready) { allLobbyReady = false; break; }
            }
        }
        bool prevStartEnabled = GUI.enabled;
        GUI.enabled = prevStartEnabled && allLobbyReady;
        if (GUILayout.Button(allLobbyReady ? "Start Run" : "Start Run (wait ready)"))
            _lastResult = RunSafely(() => _controller.RequestStartRun(null, null));
        GUI.enabled = prevStartEnabled;
        if (GUILayout.Button("Ready"))
            _lastResult = RunSafely(() =>
            {
                bool ready = _controller.ToggleOrSetReady(null);
                return ready ? "ready=true" : "ready=false";
            });
        if (GUILayout.Button("Stop"))
            _lastResult = RunSafely(() =>
            {
                _controller.StopAllAndRestore();
                return "stopped";
            });
        GUILayout.EndHorizontal();

        DrawRunProgressSection();
        DrawAttackOrderSection();
        DrawDonationSection();
        DrawSupportSection();

        bool debugUi = _controller.DebugUiEnabled;
        if (debugUi)
        {
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("[Force Resync]"))
                _lastResult = RunSafely(() =>
                {
                    if (_controller.Session == null)
                        return "ERR no active session";
                    _controller.ForceResync();
                    return "force resync sent";
                });
            if (GUILayout.Button("[Force Unlock]"))
                _lastResult = RunSafely(() =>
                {
                    if (_controller.BattleAdapter == null && _controller.RunAdapter == null)
                        return "ERR no active adapter";
                    _controller.ForceUnlockLocalBarriers("ui");
                    return "local barriers unlocked";
                });
            GUILayout.EndHorizontal();
        }

        bool zhUi = string.Equals(_controller.HudLanguageResolved, "zh-CN", StringComparison.OrdinalIgnoreCase);
        string boardToggleLabel = CoopHudStrings.TeammateBoardToggleLabel(_controller.NativeHud.BoardViewer.IsOpen, _controller.NativeHud.ResolvedLanguage);
        if (debugUi)
        {
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(zhUi ? "[导出日志快照]" : "[Dump Snapshot]"))
                _lastResult = RunSafely(() =>
                {
                    Dictionary<string, object?> result = _controller.DumpDiagnosticsSnapshot();
                    string path = result.TryGetValue("path", out object? p) && p is string s ? s : string.Empty;
                    _controller.ShowToast(CoopHudStrings.DumpSnapshotToast(path, _controller.NativeHud.ResolvedLanguage), true);
                    return $"snapshot saved: {path}";
                });
            if (GUILayout.Button(boardToggleLabel))
                _lastResult = RunSafely(() => ToggleTeammateBoard());
            GUILayout.EndHorizontal();
        }
        else if (GUILayout.Button(boardToggleLabel))
        {
            _lastResult = RunSafely(() => ToggleTeammateBoard());
        }

        if (GUILayout.Button($"HUD Font: {(_controller.NativeHud.IsPixelFontMode ? "Pixel" : "HD (CJK)")}"))
            _lastResult = RunSafely(() => _controller.ToggleHudFontMode());

        string uiScaleLabel = zhUi
            ? $"面板缩放: {Mathf.RoundToInt(_uiScale * 100f)}%"
            : $"UI Scale: {Mathf.RoundToInt(_uiScale * 100f)}%";
        if (GUILayout.Button(uiScaleLabel))
            _lastResult = RunSafely(() => CycleUiScale());

        bool zhResolved = string.Equals(_controller.HudLanguageResolved, "zh-CN", StringComparison.OrdinalIgnoreCase);
        bool gameChinese = zhResolved;
        CoopHudLanguageMode langMode = CoopHudStrings.ParseMode(_controller.HudLanguageMode);
        if (GUILayout.Button(CoopHudStrings.LanguageButtonLabel(langMode, gameChinese)))
            _lastResult = RunSafely(() => $"hud_lang={_controller.CycleHudLanguageMode()}");

        string partyLabel = zhResolved
            ? $"队友面板: {(_controller.PartyPanelExpanded ? "展开" : "收起")}"
            : $"Party Panel: {(_controller.PartyPanelExpanded ? "Expanded" : "Collapsed")}";
        if (GUILayout.Button(partyLabel))
            _lastResult = RunSafely(() =>
            {
                bool expanded = _controller.TogglePartyPanel();
                return expanded ? "party_panel=expanded" : "party_panel=collapsed";
            });

        GUILayout.Label("--- Settings ---");
        string achLabel = zhResolved
            ? $"联机成就: {(_controller.AllowCoopAchievements ? "允许" : "禁用 (默认)")}"
            : $"Co-op Achievements: {(_controller.AllowCoopAchievements ? "Allowed" : "Blocked (Default)")}";
        if (GUILayout.Button(achLabel))
            _lastResult = RunSafely(() =>
            {
                bool allow = _controller.ToggleAllowCoopAchievements();
                return allow
                    ? "co-op achievements allowed; leaderboards/stats still blocked"
                    : "co-op achievements blocked (default)";
            });

        if (debugUi)
        {
            string unlockLabel = zhResolved
                ? $"全解锁 (调试): {(_controller.ForceAllUnlockedDebug ? "开" : "关")}"
                : $"Unlock All (Debug): {(_controller.ForceAllUnlockedDebug ? "On" : "Off")}";
            if (GUILayout.Button(unlockLabel))
                _lastResult = RunSafely(() =>
                {
                    bool on = _controller.ToggleForceAllUnlockedDebug();
                    return on ? "unlock_all_debug=on" : "unlock_all_debug=off";
                });
        }

        if (debugUi)
        {
            GUILayout.Label("--- Status ---");
            GUILayout.Label(BuildCompactStatusSummary());
        }
        if (DitdFramework.ProfileAndComplianceService.IsStickyUntilRestart)
            GUILayout.Label("Co-op save isolation stays on until you restart the game.");
        if (!string.IsNullOrEmpty(_lastResult))
            GUILayout.Label(_lastResult);

        GUILayout.EndScrollView();
        GUILayout.EndArea();
    }

    private string ToggleTeammateBoard()
    {
        CoopTeammateBoardViewer viewer = _controller.NativeHud.BoardViewer;
        bool open = viewer.SetOpen(!viewer.IsOpen, null);
        return open ? "teammate_board=open" : "teammate_board=closed";
    }

    private void DrawTransportSection()
    {
        GUILayout.Label("--- Connection ---");
        GUILayout.BeginHorizontal();
        if (GUILayout.Button(string.Equals(_transportMode, "steam", StringComparison.OrdinalIgnoreCase) ? "*Steam P2P" : "Steam P2P"))
            _transportMode = "steam";
        if (GUILayout.Button(string.Equals(_transportMode, "lan", StringComparison.OrdinalIgnoreCase) ? "*LAN TCP" : "LAN TCP"))
            _transportMode = "lan";
        GUILayout.EndHorizontal();

        if (string.Equals(_transportMode, "steam", StringComparison.OrdinalIgnoreCase))
        {
            bool steamAvailable = _cachedSteamAvailable;
            if (!steamAvailable)
            {
                GUILayout.Label("Steam offline - switch to LAN mode");
            }
            else
            {
                GUILayout.Label($"Steam Online | {(_controller.CurrentSteamPersona ?? "SteamUser")}");
                GUILayout.BeginHorizontal();
                if (GUILayout.Button("Create Steam Lobby"))
                    _lastResult = RunSafely(() => _controller.StartSteamHost());
                if (GUILayout.Button("Invite Friend"))
                    _lastResult = RunSafely(() => _controller.OpenSteamInviteOverlay() ? "invite overlay opened" : "ERR invite overlay unavailable");
                GUILayout.EndHorizontal();

                ulong lobbyId = _controller.CurrentLobbyId;
                if (lobbyId != 0)
                {
                    string lobbyText = lobbyId.ToString();
                    _lastLobbyId = lobbyText;
                    GUILayout.BeginHorizontal();
                    GUILayout.Label("Lobby ID: " + lobbyText, GUILayout.ExpandWidth(true));
                    if (GUILayout.Button("Copy", GUILayout.Width(56f)))
                    {
                        try { GUIUtility.systemCopyBuffer = lobbyText; _lastResult = "lobby id copied"; }
                        catch (Exception ex) { _lastResult = "ERR copy failed: " + ex.Message; }
                    }
                    GUILayout.EndHorizontal();
                }

                IReadOnlyList<SteamFriendInfo> friends = GetCachedFriends();
                GUILayout.Label($"Online friends ({friends.Count})");
                int shown = 0;
                foreach (SteamFriendInfo friend in friends)
                {
                    if (shown >= 4) break;
                    shown++;
                    ulong fid = friend.SteamId;
                    GUILayout.BeginHorizontal();
                    GUILayout.Label(friend.PersonaName, GUILayout.ExpandWidth(true));
                    bool prev = GUI.enabled;
                    GUI.enabled = prev && lobbyId != 0;
                    if (GUILayout.Button("Invite", GUILayout.Width(64f)))
                        _lastResult = RunSafely(() => _controller.InviteSteamFriend(fid) ? "friend invited" : "ERR invite failed");
                    GUI.enabled = prev;
                    GUILayout.EndHorizontal();
                }

                GUILayout.BeginHorizontal();
                GUILayout.Label("ID", GUILayout.Width(22f));
                _lobbyIdInput = GUILayout.TextField(_lobbyIdInput ?? string.Empty);
                if (GUILayout.Button("Join Lobby", GUILayout.Width(88f)))
                {
                    _lastResult = RunSafely(() =>
                    {
                        if (!ulong.TryParse((_lobbyIdInput ?? string.Empty).Trim(), out ulong parsedLobby) || parsedLobby == 0)
                            return "ERR invalid lobby id";
                        return _controller.JoinSteamLobby(parsedLobby);
                    });
                }
                GUILayout.EndHorizontal();
            }
        }
        else
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label("IP", GUILayout.Width(28f));
            _hostInput = GUILayout.TextField(_hostInput ?? string.Empty);
            GUILayout.Label("Port", GUILayout.Width(36f));
            _portInput = GUILayout.TextField(_portInput ?? string.Empty, GUILayout.Width(64f));
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Host"))
                _lastResult = RunSafely(() => ParsePort(out int port) ? _controller.StartHost(port) : "invalid port");
            if (GUILayout.Button("Join"))
                _lastResult = RunSafely(() => ParsePort(out int port) ? _controller.StartJoin(_hostInput, port) : "invalid port");
            GUILayout.EndHorizontal();
        }
    }

    private static bool SteamProbe(out ulong steamId)
    {
        steamId = 0;
        try
        {
            return DitdCoop.Transport.Steam.SteamP2PTransport.ProbeAvailable(out steamId, out _);
        }
        catch
        {
            return false;
        }
    }

    private void DrawLobbySection()
    {
        CoopSession? session = _controller.Session;
        GUILayout.Label("--- Lobby ---");
        if (session == null || session.State == CoopSessionState.Disconnected)
        {
            GUILayout.Label("Offline");
            return;
        }

        string current = session.LocalCharacter;
        GUILayout.BeginHorizontal();
        foreach (string name in SelectableCharacters)
        {
            string label = string.Equals(current, name, StringComparison.OrdinalIgnoreCase) ? $"*{name}" : name;
            bool prev = GUI.enabled;
            GUI.enabled = prev && session.State == CoopSessionState.Lobby;
            if (GUILayout.Button(label))
            {
                _lastResult = RunSafely(() =>
                {
                    bool ok = _controller.SelectCharacter(name);
                    return ok ? $"selected {name}" : $"ERR select {name} rejected";
                });
            }
            GUI.enabled = prev;
        }
        GUILayout.EndHorizontal();

        if (session.IsHost)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label("Difficulty:", GUILayout.Width(72f));
            string curDiff = session.LobbyState?.Difficulty ?? "D1";
            foreach (string diff in DifficultyOptions)
            {
                string label = string.Equals(curDiff, diff, StringComparison.OrdinalIgnoreCase) ? $"*{diff}" : diff;
                bool prev = GUI.enabled;
                GUI.enabled = prev && session.State == CoopSessionState.Lobby;
                if (GUILayout.Button(label, GUILayout.Width(48f)))
                {
                    _lastResult = RunSafely(() =>
                    {
                        bool ok = _controller.SetLobbyDifficulty(diff);
                        return ok ? $"difficulty={diff}" : "ERR difficulty update failed";
                    });
                }
                GUI.enabled = prev;
            }
            GUILayout.EndHorizontal();
        }

        LobbyStateMessage? lobby = session.LobbyState;
        if (lobby?.Players != null)
        {
            foreach (LobbyPlayerInfo p in lobby.Players)
            {
                string hostTag = p.PlayerId == 1 ? " Host" : " Client";
                GUILayout.Label($"P{p.PlayerId}{hostTag} [{p.CharacterName}] {p.Name}{(p.Ready ? " *" : string.Empty)}");
            }
        }
    }

    private void DrawRunProgressSection()
    {
        CoopSession? session = _controller.Session;
        if (session == null || session.State == CoopSessionState.Disconnected)
            return;
        CoopRunAdapter? run = _controller.RunAdapter;
        RunProgressInfo progress = _cachedRunProgress ?? EmptyRunProgress;
        MapStatusSnapshot mapStatus = _cachedMapStatus ?? EmptyMapStatus;
        GUILayout.Label("--- Run Progress ---");
        GUILayout.Label($"Area {progress.AreaIndex} {progress.AreaTitle} | State {progress.GameState}/{progress.MapState} | Coord ({mapStatus.CurrentX},{mapStatus.CurrentY})");
        GUILayout.Label($"Battles won: {Math.Max(progress.BattlesWon, run?.BattlesWon ?? 0)} | Gold {progress.Gold} | Node wait: {(run?.NodeBarrierWaiting == true ? run.NodeBarrierType : "-")}");
        string notice = run?.StatusNotice ?? string.Empty;
        if (!string.IsNullOrEmpty(notice))
            GUILayout.Label(notice);
        string sceneName = _cachedSceneName;
        bool onEndScene = string.Equals(sceneName, "GAME_WIN", StringComparison.OrdinalIgnoreCase)
            || string.Equals(sceneName, "GAME_OVER", StringComparison.OrdinalIgnoreCase);
        if (run?.RunFinished == true || onEndScene || (session.State == CoopSessionState.Lobby && !string.IsNullOrEmpty(run?.LastRunSummary)))
        {
            GUILayout.Label(run?.LastRunSummary ?? string.Empty);
            if (GUILayout.Button("[Back to Lobby]"))
                _lastResult = RunSafely(() =>
                {
                    _controller.BackToLobby();
                    return "returning to title lobby";
                });
        }
    }

    private void DrawSupportSection()
    {
        CoopSession? session = _controller.Session;
        CoopBattleAdapter? adapter = _controller.BattleAdapter;
        if (session == null || adapter == null)
            return;

        GUILayout.Label("--- Teammate Support ---");
        bool inSelectDice = adapter.IsInSelectDicePhase();
        if (!inSelectDice)
            GUILayout.Label("Gift dice and teammate potions are only usable during SelectDice.");

        int localId = session.LocalPlayerId.Value;
        var otherIds = new List<int>();
        foreach (int id in session.AttackOrder)
        {
            if (id != localId && !otherIds.Contains(id)) otherIds.Add(id);
        }
        foreach (int id in session.Teammates.Keys.OrderBy(k => k))
        {
            if (id != localId && !otherIds.Contains(id)) otherIds.Add(id);
        }
        if (otherIds.Count == 0)
        {
            GUILayout.Label("No teammate yet.");
            return;
        }
        int targetId = otherIds[0];

        GUILayout.BeginHorizontal();
        GUILayout.Label($"Gift Hand Die -> P{targetId}", GUILayout.ExpandWidth(true));
        GUILayout.EndHorizontal();
        List<HandDiceSummary> hand = _cachedHandDice;
        if (hand.Count == 0)
        {
            GUILayout.Label("No hand dice.");
        }
        else
        {
            foreach (HandDiceSummary die in hand.Take(8))
            {
                GUILayout.BeginHorizontal();
                GUILayout.Label($"#{die.HandIndex} {die.DiceType} {die.FaceValue} ({die.EnergyCost}E)", GUILayout.ExpandWidth(true));
                bool prev = GUI.enabled;
                GUI.enabled = prev && inSelectDice;
                if (GUILayout.Button($"[Gift -> P{targetId}]", GUILayout.Width(110f)))
                {
                    int idx = die.HandIndex;
                    _lastResult = RunSafely(() =>
                    {
                        bool ok = _controller.TryGiftDiceFromUi(idx, targetId, out string msg);
                        return ok ? $"gifted hand[{idx}] to P{targetId}" : $"ERR {msg}";
                    });
                }
                GUI.enabled = prev;
                GUILayout.EndHorizontal();
            }
        }

        List<Dictionary<string, object?>> received = _cachedReceivedGifts;
        GUILayout.Label($"Received Gifts ({received.Count})");
        if (received.Count > 0)
        {
            foreach (Dictionary<string, object?> gift in received)
            {
                string giftId = gift.TryGetValue("gift_id", out object? gidObj) ? gidObj?.ToString() ?? string.Empty : string.Empty;
                string from = gift.TryGetValue("from", out object? fromObj) ? fromObj?.ToString() ?? "?" : "?";
                string dtype = gift.TryGetValue("dice_type", out object? typeObj) ? typeObj?.ToString() ?? "?" : "?";
                string face = gift.TryGetValue("face_value", out object? faceObj) ? faceObj?.ToString() ?? "?" : "?";
                string sx = gift.TryGetValue("slot_x", out object? sxObj) ? sxObj?.ToString() ?? "?" : "?";
                string sy = gift.TryGetValue("slot_y", out object? syObj) ? syObj?.ToString() ?? "?" : "?";
                GUILayout.BeginHorizontal();
                GUILayout.Label($"From P{from}: {dtype} {face} @({sx},{sy})", GUILayout.ExpandWidth(true));
                bool prevReject = GUI.enabled;
                GUI.enabled = prevReject && inSelectDice;
                if (GUILayout.Button("[Reject]", GUILayout.Width(80f)))
                {
                    string id = giftId;
                    _lastResult = RunSafely(() =>
                    {
                        bool ok = _controller.TryRejectGiftFromUi(id, out string msg);
                        return ok ? $"reject queued {id}" : $"ERR {msg}";
                    });
                }
                GUI.enabled = prevReject;
                GUILayout.EndHorizontal();
            }
        }

        GUILayout.Label($"Support Potion -> P{targetId}");
        List<LocalPotionSummary> potions = _cachedPotions;
        if (potions.Count == 0)
        {
            GUILayout.Label("No potions.");
        }
        else
        {
            foreach (LocalPotionSummary potion in potions.Take(8))
            {
                GUILayout.BeginHorizontal();
                GUILayout.Label($"[{potion.Index}] {potion.Title} ({potion.BaseValue})", GUILayout.ExpandWidth(true));
                bool prev = GUI.enabled;
                GUI.enabled = prev && inSelectDice && potion.CanTargetTeammate;
                if (GUILayout.Button($"[Use on P{targetId}]", GUILayout.Width(110f)))
                {
                    int idx = potion.Index;
                    _lastResult = RunSafely(() =>
                    {
                        bool ok = _controller.TryUseSupportPotionFromUi(idx, targetId, out string msg);
                        return ok ? $"used potion[{idx}] on P{targetId}" : $"ERR {msg}";
                    });
                }
                GUI.enabled = prev;
                GUILayout.EndHorizontal();
            }
        }
    }

    private void DrawAttackOrderSection()
    {
        CoopSession? session = _controller.Session;
        IReadOnlyList<int> order = session?.AttackOrder ?? Array.Empty<int>();
        string orderText = order.Count > 0 ? FormatAttackOrder(order) : "-";

        GUILayout.Label("--- Turn & Order ---");
        GUILayout.BeginHorizontal();
        GUILayout.Label("Order: " + orderText, GUILayout.ExpandWidth(true));

        bool previousEnabled = GUI.enabled;
        GUI.enabled = previousEnabled && session != null && session.IsHost && order.Count > 1;
        if (GUILayout.Button("[Swap Order]", GUILayout.Width(110f)))
        {
            _lastResult = RunSafely(() =>
            {
                bool swapped = _controller.SwapOrRotateAttackOrder();
                return swapped ? "attack order rotated" : "ERR cannot swap order";
            });
        }
        GUI.enabled = previousEnabled;
        GUILayout.EndHorizontal();
    }

    private void DrawDonationSection()
    {
        CoopSession? session = _controller.Session;
        CoopBattleAdapter? adapter = _controller.BattleAdapter;
        if (session == null || adapter == null || !adapter.IsPostBattleDonationAllowed)
            return;

        int localId = session.LocalPlayerId.Value;
        var otherIds = new List<int>();
        foreach (int id in session.AttackOrder)
        {
            if (id != localId && !otherIds.Contains(id)) otherIds.Add(id);
        }
        foreach (int id in session.Teammates.Keys.OrderBy(k => k))
        {
            if (id != localId && !otherIds.Contains(id)) otherIds.Add(id);
        }
        if (otherIds.Count == 0) return;

        GUILayout.Label("--- Post-Battle Donation ---");
        GUILayout.Label("Free 1 HP revive; 1:1 lossless donation (keep >= 1 HP)");

        (int localHp, int _, int __) = _cachedLocalHealth;
        foreach (int targetId in otherIds)
        {
            session.Teammates.TryGetValue(targetId, out TeammateStatusMessage? status);
            int targetHp = status?.Hp ?? 0;
            int targetMaxHp = status?.MaxHp ?? 0;
            bool fullHp = targetMaxHp > 0 && targetHp >= targetMaxHp;
            bool canDonate = localHp > 1 && targetMaxHp > 0 && !fullHp;
            int evenAmount = 0;
            if (canDonate)
            {
                evenAmount = Math.Max(0, (localHp - targetHp) / 2);
                evenAmount = Math.Min(evenAmount, localHp - 1);
                evenAmount = Math.Min(evenAmount, Math.Max(0, targetMaxHp - targetHp));
                if (evenAmount <= 0) canDonate = false;
            }

            GUILayout.BeginHorizontal();
            GUILayout.Label($"P{targetId} {targetHp}/{targetMaxHp}", GUILayout.Width(100f));

            bool previousEnabled = GUI.enabled;
            GUI.enabled = previousEnabled && localHp > 1 && targetMaxHp > 0 && !fullHp;
            if (GUILayout.Button("[+1 HP]", GUILayout.Width(64f)))
            {
                _lastResult = RunSafely(() =>
                {
                    string id = _controller.RequestDonateHealth(targetId, 1);
                    return $"donate +1 to P{targetId}: {id}";
                });
            }
            if (GUILayout.Button("[+3 HP]", GUILayout.Width(64f)))
            {
                _lastResult = RunSafely(() =>
                {
                    string id = _controller.RequestDonateHealth(targetId, 3);
                    return $"donate +3 to P{targetId}: {id}";
                });
            }
            GUI.enabled = previousEnabled && canDonate;
            if (GUILayout.Button($"[Even{evenAmount}]", GUILayout.Width(76f)))
            {
                _lastResult = RunSafely(() =>
                {
                    string id = _controller.RequestDonateHealth(targetId, evenAmount);
                    return $"donate even {evenAmount} to P{targetId}: {id}";
                });
            }
            GUI.enabled = previousEnabled;
            GUILayout.EndHorizontal();
        }
    }

    private string BuildCompactStatusSummary()
    {
        CoopSession? session = _controller.Session;
        if (session == null)
            return "Offline";

        CoopBattleAdapter? adapter = _controller.BattleAdapter;
        CoopRunAdapter? run = _controller.RunAdapter;
        (int localHp, int localMaxHp, int localBlock) = _cachedLocalHealth;
        IReadOnlyList<int> attackOrder = session.AttackOrder;
        IReadOnlyList<EnemyStateDto>? snapshotEnemies = session.LatestEnemySnapshot?.Enemies;
        string stateHash = session.LatestEnemySnapshot?.StateHash ?? string.Empty;
        string localHash = adapter?.LocalStateHash ?? string.Empty;
        long revision = session.LatestEnemySnapshot?.Revision ?? 0;
        MapStatusSnapshot mapStatus = _cachedMapStatus ?? EmptyMapStatus;

        var sb = new StringBuilder();
        sb.Append("State: ").Append(session.State)
          .Append(" | Role: ").Append(session.IsHost ? "Host" : "Client")
          .Append(" | P").Append(session.LocalPlayerId.Value)
          .Append(" | Char ").Append(session.LocalCharacter)
          .Append(" | Seed ").Append(session.SessionSeed).AppendLine();
        sb.Append("Battle: ").Append(session.CurrentBattleId)
          .Append(" | Turn: ").Append(session.CurrentTurnNumber)
          .Append(" | Ready: ").Append(adapter?.LocalReady ?? false)
          .Append(" | WaitEndTurn: ").Append(adapter?.WaitingEndTurnBarrier ?? false).AppendLine();
        sb.Append("Local: ").Append(localHp).Append('/').Append(localMaxHp)
          .Append(" B").Append(localBlock)
          .Append(" | Downed: ").Append(adapter?.IsLocalDowned ?? false)
          .Append(" | Donate: ").Append(adapter?.IsPostBattleDonationAllowed ?? false).AppendLine();
        sb.Append("Room: ").Append(mapStatus.GameState).Append('/').Append(mapStatus.MapState)
          .Append(" | Area ").Append(mapStatus.AreaIndex).Append(' ').Append(mapStatus.AreaTitle)
          .Append(" | Coord (").Append(mapStatus.CurrentX).Append(',').Append(mapStatus.CurrentY).Append(')')
          .Append(" | NodeWait: ").Append(run?.NodeBarrierWaiting == true ? run.NodeBarrierType : "-").AppendLine();
        sb.Append("Order: ").Append(attackOrder.Count > 0 ? FormatAttackOrder(attackOrder) : "-")
          .Append(" | Defender: P").Append(session.ActiveEnemyPhaseDefenderId)
          .Append(" | Phase: ").Append(string.IsNullOrEmpty(session.ActiveEnemyPhaseName) ? "-" : session.ActiveEnemyPhaseName).AppendLine();
        sb.Append("Enemies: ").Append(snapshotEnemies?.Count ?? 0)
          .Append(" | Rev: ").Append(revision)
          .Append(" | Hash: ").Append(ShortHash(stateHash))
          .Append(" | LocalHash: ").Append(ShortHash(localHash));
        string lastError = session.LastError ?? string.Empty;
        if (!string.IsNullOrEmpty(lastError))
            sb.AppendLine().Append("LastError: ").Append(lastError);
        return sb.ToString();
    }

    private static string FormatAttackOrder(IReadOnlyList<int> order)
    {
        return string.Join("->", order.Select(id => "P" + id));
    }

    private static string ShortHash(string hash)
    {
        if (string.IsNullOrEmpty(hash)) return "-";
        return hash.Length > 8 ? hash.Substring(0, 8) : hash;
    }

    private bool ParsePort(out int port)
    {
        return int.TryParse(_portInput, out port) && port >= 0 && port <= 65535;
    }

    private static string RunSafely(Func<string> action)
    {
        try
        {
            return action();
        }
        catch (Exception ex)
        {
            return $"ERR {ex.Message}";
        }
    }
}
