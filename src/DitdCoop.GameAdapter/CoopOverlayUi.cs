using System;
using System.Collections.Generic;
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
/// 极简 IMGUI 联机面板：默认右上角显示一行状态条，F8 展开后可建房/加入/开局/Ready/停止、
/// 调整受击顺序与战后 1:1 无损匀血。所有绘制与交互都包裹异常保护，避免 UI 异常影响游戏渲染。
/// </summary>
public sealed class CoopOverlayUi
{
    private const float BarWidth = 720f;
    private const float PanelWidth = 400f;
    private const float PanelHeight = 600f;

    private readonly CoopRuntimeController _controller;
    private bool _expanded;
    private string _hostInput = "127.0.0.1";
    private string _portInput = "17900";
    private string _lastResult = string.Empty;
    private long _lastErrorLogMs;
    private Vector2 _panelScroll;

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

        IReadOnlyList<int> attackOrder = session.AttackOrder;
        if (attackOrder != null && attackOrder.Count > 0)
            sb.Append(" | Order: ").Append(FormatAttackOrder(attackOrder));

        int activeDefender = session.ActiveEnemyPhaseDefenderId;
        if (activeDefender > 0)
            sb.Append(" | Def: P").Append(activeDefender);

        if (_controller.BattleAdapter?.IsLocalDowned == true)
            sb.Append(" [DOWNED]");

        IReadOnlyDictionary<int, TeammateStatusMessage> teammates = session.Teammates;
        if (teammates.Count > 0)
        {
            sb.Append(" |");
            foreach (TeammateStatusMessage status in teammates.Values.OrderBy(t => t.PlayerId))
            {
                sb.Append(" P").Append(status.PlayerId)
                  .Append(' ').Append(status.Hp).Append('/').Append(status.MaxHp)
                  .Append(" B").Append(status.Block);
                if (status.IsDowned)
                    sb.Append("[DOWNED]");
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
        var area = new Rect(x, 38f, PanelWidth, PanelHeight);
        GUILayout.BeginArea(area, GUI.skin.box);
        _panelScroll = GUILayout.BeginScrollView(_panelScroll);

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

        DrawAttackOrderSection();
        DrawDonationSection();
        DrawSupportSection();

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

        GUILayout.Label("--- Status ---");
        GUILayout.Label(BuildCompactStatusSummary());
        if (DitdFramework.ProfileAndComplianceService.IsStickyUntilRestart)
            GUILayout.Label("Co-op save isolation stays on until you restart the game.");
        if (!string.IsNullOrEmpty(_lastResult))
            GUILayout.Label(_lastResult);

        GUILayout.EndScrollView();
        GUILayout.EndArea();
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
        BattleSystem? bs = DitdFramework.SafeGameApi.FindBattleSystem();
        List<HandDiceSummary> hand = bs != null ? DitdFramework.SafeGameApi.ReadHandDice(bs) : new List<HandDiceSummary>();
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

        List<Dictionary<string, object?>> received = adapter.GetReceivedGiftSummaries();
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
        List<LocalPotionSummary> potions = bs != null ? DitdFramework.SafeGameApi.ReadLocalPotions() : new List<LocalPotionSummary>();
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

        (int localHp, int _, int __) = _controller.GetLocalHealthSnapshot();
        foreach (int targetId in otherIds)
        {
            session.Teammates.TryGetValue(targetId, out TeammateStatusMessage? status);
            int targetHp = status?.Hp ?? 0;
            int targetMaxHp = status?.MaxHp ?? 0;
            bool fullHp = targetMaxHp > 0 && targetHp >= targetMaxHp;
            bool canDonate = localHp > 1 && targetMaxHp > 0 && !fullHp;

            GUILayout.BeginHorizontal();
            GUILayout.Label($"P{targetId} {targetHp}/{targetMaxHp}", GUILayout.Width(120f));

            bool previousEnabled = GUI.enabled;
            GUI.enabled = previousEnabled && canDonate;
            if (GUILayout.Button("[+1 HP]", GUILayout.Width(74f)))
            {
                _lastResult = RunSafely(() =>
                {
                    string id = _controller.RequestDonateHealth(targetId, 1);
                    return $"donate +1 to P{targetId}: {id}";
                });
            }
            if (GUILayout.Button("[+3 HP]", GUILayout.Width(74f)))
            {
                _lastResult = RunSafely(() =>
                {
                    string id = _controller.RequestDonateHealth(targetId, 3);
                    return $"donate +3 to P{targetId}: {id}";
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
        (int localHp, int localMaxHp, int localBlock) = _controller.GetLocalHealthSnapshot();
        IReadOnlyList<int> attackOrder = session.AttackOrder;
        IReadOnlyList<EnemyStateDto>? snapshotEnemies = session.LatestEnemySnapshot?.Enemies;
        string stateHash = session.LatestEnemySnapshot?.StateHash ?? string.Empty;
        string localHash = adapter?.LocalStateHash ?? string.Empty;
        long revision = session.LatestEnemySnapshot?.Revision ?? 0;

        var sb = new StringBuilder();
        sb.Append("State: ").Append(session.State)
          .Append(" | Role: ").Append(session.IsHost ? "Host" : "Client")
          .Append(" | P").Append(session.LocalPlayerId.Value)
          .Append(" | Seed ").Append(session.SessionSeed).AppendLine();
        sb.Append("Battle: ").Append(session.CurrentBattleId)
          .Append(" | Turn: ").Append(session.CurrentTurnNumber)
          .Append(" | Ready: ").Append(adapter?.LocalReady ?? false)
          .Append(" | WaitEndTurn: ").Append(adapter?.WaitingEndTurnBarrier ?? false).AppendLine();
        sb.Append("Local: ").Append(localHp).Append('/').Append(localMaxHp)
          .Append(" B").Append(localBlock)
          .Append(" | Downed: ").Append(adapter?.IsLocalDowned ?? false)
          .Append(" | Donate: ").Append(adapter?.IsPostBattleDonationAllowed ?? false).AppendLine();
        sb.Append("Order: ").Append(attackOrder.Count > 0 ? FormatAttackOrder(attackOrder) : "-")
          .Append(" | Defender: P").Append(session.ActiveEnemyPhaseDefenderId)
          .Append(" | Phase: ").Append(string.IsNullOrEmpty(session.ActiveEnemyPhaseName) ? "-" : session.ActiveEnemyPhaseName).AppendLine();
        sb.Append("Phase wait: ").Append(adapter?.WaitingEnemyPhaseName ?? "-")
          .Append(" | Phase exec: ").Append(adapter?.ExecutingEnemyPhaseName ?? "-").AppendLine();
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
