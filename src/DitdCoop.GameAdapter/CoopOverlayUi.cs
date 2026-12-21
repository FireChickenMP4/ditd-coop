using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using DitdCoop.Core;
using DitdCoop.Protocol;
using MelonLoader;
using UnityEngine;

namespace DitdCoop.GameAdapter;

/// <summary>
/// 极简 IMGUI 联机面板：默认右上角显示一行状态条，F8 展开后可建房/加入/开局/Ready/停止。
/// 所有绘制与交互都包裹异常保护，避免 UI 异常影响游戏渲染。
/// </summary>
public sealed class CoopOverlayUi
{
    private const float BarWidth = 460f;
    private const float PanelWidth = 380f;

    private readonly CoopRuntimeController _controller;
    private bool _expanded;
    private string _hostInput = "127.0.0.1";
    private string _portInput = "17900";
    private string _lastResult = string.Empty;
    private long _lastErrorLogMs;

    public CoopOverlayUi(CoopRuntimeController controller)
    {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
    }

    public void OnGui()
    {
        try
        {
            Event? evt = Event.current;
            if (evt != null && evt.type == EventType.KeyDown && evt.keyCode == KeyCode.F8)
            {
                _expanded = !_expanded;
                evt.Use();
            }

            DrawStatusBar();
            if (_expanded)
                DrawPanel();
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
    }

    private void DrawStatusBar()
    {
        float x = Math.Max(8f, Screen.width - BarWidth - 8f);
        var rect = new Rect(x, 8f, BarWidth, 24f);
        GUI.Box(rect, string.Empty);
        GUI.Label(new Rect(rect.x + 8f, rect.y + 4f, rect.width - 16f, rect.height - 8f), BuildStatusLine());
    }

    private string BuildStatusLine()
    {
        CoopSession? session = _controller.Session;
        if (session == null || session.State == CoopSessionState.Disconnected)
            return "Co-op: Offline";

        string role = session.IsHost ? "Host" : "Client";
        string connected = session.RemoteConnected ? "Connected" : "Waiting";
        string seed = session.SessionSeed.ToString();
        bool ready = _controller.BattleAdapter?.LocalReady ?? false;

        var sb = new StringBuilder();
        sb.Append(role).Append(" | ").Append(connected)
          .Append(" | Seed ").Append(seed)
          .Append(" | Ready ").Append(ready ? "Y" : "N");

        IReadOnlyDictionary<int, TeammateStatusMessage> teammates = session.Teammates;
        if (teammates.Count > 0)
        {
            sb.Append(" |");
            foreach (TeammateStatusMessage status in teammates.Values.OrderBy(t => t.PlayerId))
            {
                sb.Append(" P").Append(status.PlayerId)
                  .Append(' ').Append(status.Hp).Append('/').Append(status.MaxHp)
                  .Append(" B").Append(status.Block);
            }
        }

        string notice = _controller.BattleAdapter?.PeerDisconnectedNotice ?? string.Empty;
        if (!string.IsNullOrEmpty(notice))
            sb.Append(" | ").Append(notice);
        return sb.ToString();
    }

    private void DrawPanel()
    {
        float x = Math.Max(8f, Screen.width - PanelWidth - 8f);
        var area = new Rect(x, 38f, PanelWidth, 276f);
        GUILayout.BeginArea(area, GUI.skin.box);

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

        GUILayout.BeginHorizontal();
        if (GUILayout.Button("Start Run"))
            _lastResult = RunSafely(() => _controller.RequestStartRun(null, null));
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

        GUILayout.BeginHorizontal();
        if (GUILayout.Button("[Force Resync]"))
            _lastResult = RunSafely(() =>
            {
                if (_controller.Session == null)
                    return "ERR no active session";
                _controller.ForceResync();
                return "force resync sent";
            });
        if (GUILayout.Button("[Force Unlock Turn]"))
            _lastResult = RunSafely(() =>
            {
                if (_controller.BattleAdapter == null)
                    return "ERR no active battle adapter";
                _controller.ForceUnlockLocalBarriers("ui");
                return "local barriers unlocked";
            });
        GUILayout.EndHorizontal();

        GUILayout.Label(_controller.GetStatusJson());
        if (!string.IsNullOrEmpty(_lastResult))
            GUILayout.Label(_lastResult);

        GUILayout.EndArea();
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
