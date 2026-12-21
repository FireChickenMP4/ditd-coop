using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using HarmonyLib;
using Il2Cpp;
using MelonLoader;
using MelonLoader.Utils;
using UnityEngine;
using UnityEngine.SceneManagement;
using Il2CppCollections = Il2CppSystem.Collections.Generic;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine.UI;

[assembly: MelonInfo(typeof(DitdProbe.ProbeMod), "DITD Probe", "0.1.0", "DITD PoC")]
[assembly: MelonGame("ATICO", "Die in the Dungeon")]

namespace DitdProbe;

public class ProbeMod : MelonMod
{
    public const int DefaultPort = 17890;

    public static int ActivePort { get; } = ResolvePort();
    public static int Port => ActivePort;
    public static string InstanceTag { get; } = ResolveInstanceTag();

    private static TcpListener _listener;
    private static Thread _acceptThread;
    private static volatile bool _running;
    private static readonly ConcurrentQueue<PendingCommand> CommandQueue = new();
    private static readonly Queue<string> RecentEvents = new();
    private static readonly object EventLock = new();
    private static string _logPath;

    public static volatile bool Ready;

    private sealed class PendingCommand
    {
        public string Line;
        public readonly ManualResetEventSlim Done = new(false);
        public volatile bool Cancelled;
        public string Response = "ERR no_response";
    }

    public override void OnInitializeMelon()
    {
        try
        {
            Directory.CreateDirectory(LogDir);
            _logPath = Path.Combine(LogDir, "events.log");
            LogEvent($"mod init; game={MelonEnvironment.GameRootDirectory}");
            // Keep update loop running while the game window is on an inactive workspace.
            Application.runInBackground = true;
            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = 60;
            Ready = true;
            StartServer();
            LoggerInstance.Msg($"DITD Probe listening on 127.0.0.1:{ActivePort}, logs at {LogDir}");
        }
        catch (Exception ex)
        {
            LoggerInstance.Error($"probe init failed: {ex}");
        }
    }

    public override void OnLateInitializeMelon()
    {
        try
        {
            int patched = ProbePatches.Install(HarmonyInstance);
            LogEvent($"harmony patches installed: {patched}");
            LoggerInstance.Msg($"DITD Probe installed {patched} harmony patches.");
        }
        catch (Exception ex)
        {
            LogEvent($"harmony install failed: {ex}");
            LoggerInstance.Error($"probe harmony install failed: {ex}");
        }
    }

    public override void OnUpdate()
    {
        while (CommandQueue.TryDequeue(out PendingCommand cmd))
        {
            if (cmd.Cancelled)
            {
                cmd.Done.Set();
                continue;
            }
            try
            {
                cmd.Response = Execute(cmd.Line);
            }
            catch (Exception ex)
            {
                cmd.Response = "ERR " + Esc(ex.GetType().Name + ": " + ex.Message);
                LogEvent($"command '{cmd.Line}' failed: {ex}");
            }
            cmd.Done.Set();
        }
    }

    public override void OnApplicationQuit()
    {
        _running = false;
        try { _listener?.Stop(); } catch { }
    }

    public static string LogDir => string.IsNullOrEmpty(InstanceTag)
        ? Path.Combine(MelonEnvironment.UserDataDirectory, "DitdProbe")
        : Path.Combine(MelonEnvironment.UserDataDirectory, "DitdProbe", InstanceTag);

    private static int ResolvePort()
    {
        string raw = Environment.GetEnvironmentVariable("DITD_BRIDGE_PORT");
        return int.TryParse(raw, out int port) && port > 0 && port <= 65535 ? port : DefaultPort;
    }

    private static string ResolveInstanceTag()
    {
        string raw = Environment.GetEnvironmentVariable("DITD_INSTANCE_TAG") ?? string.Empty;
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var sb = new StringBuilder(raw.Length);
        foreach (char ch in raw.Trim())
        {
            // 与 scripts/launch-instance.sh 的校验保持一致：仅允许 ASCII [a-zA-Z0-9_-]
            bool allowed = (ch >= 'a' && ch <= 'z')
                || (ch >= 'A' && ch <= 'Z')
                || (ch >= '0' && ch <= '9')
                || ch == '-'
                || ch == '_';
            if (allowed) sb.Append(ch);
        }
        string tag = sb.ToString();
        return tag.Length > 64 ? tag.Substring(0, 64) : tag;
    }

    public static void LogEvent(string message)
    {
        string line = $"{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()} {message}";
        lock (EventLock)
        {
            RecentEvents.Enqueue(line);
            while (RecentEvents.Count > 1000) RecentEvents.Dequeue();
            try
            {
                if (_logPath != null) File.AppendAllText(_logPath, line + "\n");
            }
            catch { }
        }
    }

    private static void StartServer()
    {
        _listener = new TcpListener(IPAddress.Loopback, ActivePort);
        _listener.Start();
        _running = true;
        _acceptThread = new Thread(AcceptLoop) { IsBackground = true, Name = "DitdProbeServer" };
        _acceptThread.Start();
    }

    private static void AcceptLoop()
    {
        while (_running)
        {
            try
            {
                TcpClient client = _listener.AcceptTcpClient();
                new Thread(() => HandleClient(client)) { IsBackground = true }.Start();
            }
            catch
            {
                if (!_running) return;
            }
        }
    }

    private static void HandleClient(TcpClient client)
    {
        try
        {
            using NetworkStream stream = client.GetStream();
            using var reader = new StreamReader(stream, new UTF8Encoding(false));
            using var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
            string line;
            while ((line = reader.ReadLine()) != null)
            {
                line = line.Trim();
                if (line.Length == 0) continue;
                if (line == "ping")
                {
                    writer.WriteLine("pong");
                    continue;
                }
                var pending = new PendingCommand { Line = line };
                CommandQueue.Enqueue(pending);
                if (!pending.Done.Wait(TimeSpan.FromSeconds(15)))
                {
                    pending.Cancelled = true;
                    writer.WriteLine("ERR timeout");
                    continue;
                }
                writer.WriteLine(pending.Response);
            }
        }
        catch
        {
            // client disconnect
        }
        finally
        {
            try { client.Close(); } catch { }
        }
    }

    private static string Execute(string line)
    {
        string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string cmd = parts[0].ToLowerInvariant();
        switch (cmd)
        {
            case "ping":
                return "pong";
            case "status":
                return StatusJson();
            case "startrun":
                return StartRun(parts);
            case "loadrun":
                return LoadRun();
            case "board":
                return BoardJson();
            case "slot":
                return SlotJson(parts);
            case "ui_list":
                return UiList(parts);
            case "ui_click":
                return UiClick(parts);
            case "ui_newrun":
                return UiNewRun();
            case "charstate":
                return CharState();
            case "startchar":
                return StartChar(parts);
            case "selectchar":
                return SelectChar(parts);
            case "place":
                return PlaceDice(parts);
            case "finish":
                return FinishTurn();
            case "gen_seed":
                return GenSeed(parts);
            case "init_seed":
                return InitSeed();
            case "debugkill":
                return DebugKill();
            case "save":
                return SaveActiveRun();
            case "savegame":
                return SaveGameData();
            case "seed":
                return SeedStatus();
            case "force_seed":
                return ForceSeed(parts);
            case "rng_reset":
                return RngReset();
            case "events":
                return EventsResponse(parts.Length > 1 ? int.Parse(parts[1]) : 20);
            case "types":
                return DumpTypes(parts);
            case "help":
                return "commands: ping status startrun loadrun board place finish gen_seed init_seed debugkill save savegame seed force_seed rng_reset events [n] types [filter] quit";
            case "quit":
                LogEvent("quit requested");
                new Thread(() => { Thread.Sleep(200); Application.Quit(); }) { IsBackground = true }.Start();
                return "OK quitting";
            default:
                // 透传其他 Mod 注册的控制命令，测试桥无需直接引用业务 Mod
                if (DitdFramework.CommandBridgeRegistry.TryExecute(cmd, parts.Skip(1).ToArray(), out string bridged))
                    return bridged;
                return "ERR unknown command '" + cmd + "'";
        }
    }

    private static string StartRun(string[] parts)
    {
        GameManager gm = GameManager.Instance;
        if (gm == null) return "ERR GameManager.Instance is null";
        Player.CharacterName character = Player.CharacterName.Cinder;
        Difficulty.Level difficulty = Difficulty.Level.D1;
        if (parts.Length > 1 && Enum.TryParse(parts[1], true, out Player.CharacterName c)) character = c;
        if (parts.Length > 2 && Enum.TryParse(parts[2], true, out Difficulty.Level d)) difficulty = d;
        bool transition = parts.Length > 3 && bool.TryParse(parts[3], out bool t) && t;
        var relics = new Il2CppCollections.List<RelicData.Title>();
        var nrd = new RunInfo.NewRunData(
            character,
            PlayerSkinData.Name.CinderDefault,
            Companion.Name.None,
            relics,
            difficulty,
            RunInfo.NewRunData.TutorialMode.ForceTutorialInactive);
        LogEvent($"startrun requested char={character} diff={difficulty}");
        gm.StartRun(nrd, null, transition);
        return "{\"ok\":true,\"requested\":\"" + character + "\",\"transition\":" + (transition ? "true" : "false") + "}";
    }

    private static string LoadRun()
    {
        SaveData data = SaveDataManager.SavedData;
        if (data == null) return "ERR SavedData is null";
        GameManager.Instance.LoadRun(data);
        LogEvent("loadrun requested");
        return "{\"ok\":true}";
    }

    private static string SaveActiveRun()
    {
        SaveDataManager.SaveActiveRun();
        LogEvent("saveactive requested");
        return "{\"ok\":true}";
    }

    private static string SaveGameData()
    {
        SaveDataManager.SaveGameData();
        LogEvent("savegame requested");
        return "{\"ok\":true}";
    }

    private static string CharState()
    {
        var sb = new StringBuilder("{\"ok\":true");
        CharacterSelection cs = UnityEngine.Object.FindObjectOfType<CharacterSelection>();
        if (cs == null) sb.Append(",\"character_selection\":null");
        else
        {
            sb.Append(",\"character_selection\":{\"displayed\":").Append(cs.isSelectionDisplayed ? "true" : "false")
              .Append(",\"can_select\":").Append(cs.canSelectCharacter ? "true" : "false")
              .Append(",\"characters\":").Append(cs.GetNumberOfAvailableCharacters())
              .Append(",\"current\":\"").Append(cs.currentlySelectedCharacter != null ? Esc(cs.currentlySelectedCharacter.name) : "") .Append("\"}");
        }
        CharacterSelectorStartButtonController btn = UnityEngine.Object.FindObjectOfType<CharacterSelectorStartButtonController>();
        if (btn == null) sb.Append(",\"start_button\":null");
        else sb.Append(",\"start_button\":{\"go\":\"").Append(Esc(btn.gameObject.name)).Append("\",\"active\":").Append(btn.gameObject.activeInHierarchy ? "true" : "false").Append(",\"enabled\":").Append(btn.enabled ? "true" : "false").Append('}');
        sb.Append('}');
        return sb.ToString();
    }

    private static string SelectChar(string[] parts)
    {
        CharacterSelection cs = UnityEngine.Object.FindObjectOfType<CharacterSelection>();
        if (cs == null) return "ERR CharacterSelection not found";
        int index = parts.Length > 1 ? int.Parse(parts[1]) : 0;
        var list = cs.allSelectableCharacters;
        if (list == null || index < 0 || index >= list.Count) return "ERR character index out of range (count=" + (list?.Count ?? 0) + ")";
        SelectableCharacter sc = list[index];
        ProbeMod.LogEvent($"selectchar {index} name={sc.CharacterName}");
        cs.SelectedCharacter(sc);
        return "{\"ok\":true,\"character\":\"" + Esc(sc.CharacterName.ToString()) + "\"}";
    }

    private static string StartChar(string[] parts)
    {
        CharacterSelectorStartButtonController btn = UnityEngine.Object.FindObjectOfType<CharacterSelectorStartButtonController>();
        if (btn == null) return "ERR start button controller not found";
        ProbeMod.LogEvent($"startchar requested method={(parts.Length > 1 ? parts[1] : "input")}");
        if (parts.Length > 1 && parts[1] == "response") btn.OnStarRunResponse(null, null);
        else btn.OnStarRunInputResponse(null, true);
        return "{\"ok\":true}";
    }

    private static string UiList(string[] parts)
    {
        string filter = parts.Length > 1 ? parts[1] : "";
        var paths = new List<string>();
        Button[] buttons = UnityEngine.Object.FindObjectsOfType<Button>();
        if (buttons != null)
        {
            foreach (Button b in buttons)
            {
                if (b == null || b.gameObject == null) continue;
                string path = b.gameObject.name;
                Transform t = b.transform.parent;
                int depth = 0;
                while (t != null && depth++ < 4) { path = t.name + "/" + path; t = t.parent; }
                if (filter.Length > 0 && path.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0) continue;
                paths.Add(path + " active=" + (b.gameObject.activeInHierarchy ? "1" : "0") + " interactable=" + (b.interactable ? "1" : "0"));
            }
        }
        var outSb = new StringBuilder("[");
        for (int i = 0; i < paths.Count; i++) { if (i > 0) outSb.Append(','); outSb.Append('"').Append(Esc(paths[i])).Append('"'); }
        outSb.Append(']');
        return outSb.ToString();
    }

    private static string UiClick(string[] parts)
    {
        if (parts.Length < 2) return "ERR usage: ui_click <substr>";
        string filter = parts[1];
        Button[] buttons = UnityEngine.Object.FindObjectsOfType<Button>();
        if (buttons != null)
        {
            foreach (Button b in buttons)
            {
                if (b == null || b.gameObject == null || !b.gameObject.activeInHierarchy) continue;
                string path = b.gameObject.name;
                Transform t = b.transform.parent;
                int depth = 0;
                while (t != null && depth++ < 4) { path = t.name + "/" + path; t = t.parent; }
                if (path.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0) continue;
                ProbeMod.LogEvent($"ui_click {path} interactable={b.interactable}");
                b.onClick.Invoke();
                return "{\"ok\":true,\"clicked\":\"" + Esc(path) + "\"}";
            }
        }
        return "ERR button not found: " + filter;
    }

    private static string UiNewRun()
    {
        CanvasTitleScreen title = UnityEngine.Object.FindObjectOfType<CanvasTitleScreen>();
        if (title == null) return "ERR CanvasTitleScreen not found";
        ProbeMod.LogEvent("ui_newrun: CanvasTitleScreen.OnClickNewRunButton");
        title.OnClickNewRunButton();
        return "{\"ok\":true}";
    }

    private static BoardSlot FirstEmptySlot(BattleBoard board, int x = int.MinValue, int y = int.MinValue)
    {
        var slots = board.boardSlots;
        if (slots == null) return null;
        if (x != int.MinValue && y != int.MinValue)
        {
            BoardSlot exact = board.FindSlotWithThisCoord(new Vector2Int(x, y));
            return exact != null && exact.IsEmptyAndAvailable() ? exact : null;
        }
        var available = board.GetAvailableEmptySlots();
        if (available != null && available.Length > 0)
        {
            for (int i = 0; i < available.Length; i++)
                if (available[i] != null) return available[i];
        }
        for (int i = 0; i < slots.Count; i++)
        {
            BoardSlot slot = slots[i];
            if (slot != null && slot.gameObject != null && slot.gameObject.activeInHierarchy && slot.IsEmptyAndAvailable())
                return slot;
        }
        return null;
    }

    private static string PlaceDice(string[] parts)
    {
        int index = parts.Length > 1 ? int.Parse(parts[1]) : 0;
        int x = parts.Length > 3 ? int.Parse(parts[2]) : int.MinValue;
        int y = parts.Length > 3 ? int.Parse(parts[3]) : int.MinValue;
        DiceManager dm = DiceManager.Instance;
        BattleSystem bs = UnityEngine.Object.FindObjectOfType<BattleSystem>();
        BattleBoard board = UnityEngine.Object.FindObjectOfType<BattleBoard>();
        if (dm == null || bs == null || board == null) return "ERR missing dm/bs/board";
        Player player = bs.Player ?? bs.battleInfo?.player;
        var activeHand = dm.diceInHand?.allDice;
        if (activeHand == null || index < 0 || index >= activeHand.Count) return "ERR hand index out of range (count=" + (activeHand?.Count ?? 0) + ")";
        ActiveDice activeDice = activeHand[index];
        BoardSlot slot = FirstEmptySlot(board, x, y);
        if (slot == null) return "ERR no empty board slot";
        string diceDesc = activeDice.FirstType + ":" + activeDice.CurrentFaceValue;
        ProbeMod.LogEvent($"place hand[{index}]={diceDesc} -> slot({slot.coord.x},{slot.coord.y}) energyBefore={dm.currentEnergy}");
        GameObjectDice placed = board.PlaceDiceOnSlot(activeDice, player, slot, BattleBoard.PlaceDiceContext.Player, false, null);
        if (placed == null) return "ERR PlaceDiceOnSlot returned null";
        return "{\"ok\":true,\"dice\":\"" + Esc(diceDesc) + "\",\"slot\":[" + slot.coord.x + "," + slot.coord.y + "],\"energy\":" + dm.currentEnergy + ",\"placed\":true}";
    }

    private static string SlotJson(string[] parts)
    {
        if (parts.Length < 3) return "ERR usage: slot x y";
        BattleBoard board = UnityEngine.Object.FindObjectOfType<BattleBoard>();
        if (board == null) return "ERR no board";
        BoardSlot slot = board.FindSlotWithThisCoord(new Vector2Int(int.Parse(parts[1]), int.Parse(parts[2])));
        if (slot == null) return "ERR slot not found";
        var sb = new StringBuilder("{\"ok\":true");
        sb.Append(",\"coord\":[").Append(slot.coord.x).Append(',').Append(slot.coord.y).Append(']');
        sb.Append(",\"hasPlacedDice_prop\":").Append(slot.HasPlacedDice ? "true" : "false");
        sb.Append(",\"locked\":").Append(slot.locked ? "true" : "false");
        sb.Append(",\"emptyAvailable\":").Append(slot.IsEmptyAndAvailable() ? "true" : "false");
        bool got = slot.TryGetPlacedDice(out GameObjectDice placed);
        sb.Append(",\"tryGet\":").Append(got ? "true" : "false");
        if (got && placed != null)
        {
            sb.Append(",\"go_name\":\"").Append(Esc(placed.gameObject.name)).Append('"');
            if (placed.activeDice != null)
                sb.Append(",\"dice\":\"").Append(placed.activeDice.FirstType).Append(':').Append(placed.activeDice.CurrentFaceValue).Append('"');
        }
        sb.Append('}');
        return sb.ToString();
    }

    private static string FinishTurn()
    {
        FinishTurnUI ui = UnityEngine.Object.FindObjectOfType<FinishTurnUI>();
        if (ui == null) return "ERR FinishTurnUI not found";
        ProbeMod.LogEvent($"finish requested interactable={ui.IsFinishTurnButtonInteractable()}");
        ui.OnClickFinishTurnButton();
        return "{\"ok\":true,\"interactable\":" + (ui.IsFinishTurnButtonInteractable() ? "true" : "false") + "}";
    }

    private static string BoardJson()
    {
        var sb = new StringBuilder("{");
        try
        {
            BattleBoard board = UnityEngine.Object.FindObjectOfType<BattleBoard>();
            if (board == null || SceneManager.GetActiveScene().name != "Battle")
            {
                return "{\"ok\":true,\"board\":null}";
            }
            sb.Append("\"ok\":true,\"board_class\":\"").Append(Esc(board.GetType().Name)).Append('"');
            sb.Append(",\"slots\":[");
            bool first = true;
            var slots = board.boardSlots;
            if (slots != null)
            {
                for (int i = 0; i < slots.Count; i++)
                {
                    BoardSlot s = slots[i];
                    if (s == null) continue;
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append("{\"x\":").Append(s.coord.x).Append(",\"y\":").Append(s.coord.y)
                      .Append(",\"active\":").Append(s.gameObject != null && s.gameObject.activeInHierarchy ? "true" : "false")
                      .Append(",\"locked\":").Append(s.locked ? "true" : "false")
                      .Append(",\"dice\":").Append(DiceOnSlotJson(s))
                      .Append('}');
                }
            }
            sb.Append("]}");
        }
        catch (Exception ex)
        {
            return "ERR " + Esc(ex.Message);
        }
        return sb.ToString();
    }

    private static string DiceOnSlotJson(BoardSlot s)
    {
        try
        {
            if (s.TryGetPlacedDice(out GameObjectDice placed) && placed != null && placed.activeDice != null)
                return "\"" + placed.activeDice.FirstType + ":" + placed.activeDice.CurrentFaceValue + "\"";
        }
        catch { }
        return "null";
    }

    private static string GenSeed(string[] parts)
    {
        bool mapGen = parts.Length > 1 && bool.TryParse(parts[1], out bool mg) && mg;
        int result = RunInfo.CurrentRun?.Seed?.Seed(mapGen) ?? -1;
        ProbeMod.LogEvent($"GenSeed(mapGeneration={mapGen}) -> {result}");
        return "{\"ok\":true,\"seed_result\":" + result + ",\"run_seed\":" + (RunInfo.CurrentRun?.Seed?.seed ?? -999) + "}";
    }

    private static string InitSeed()
    {
        SeedSystem seed = RunInfo.CurrentRun?.Seed;
        if (seed == null) return "ERR no active run";
        seed.InitSeed();
        ProbeMod.LogEvent($"InitSeed called -> seed={seed.seed}");
        return "{\"ok\":true,\"seed\":" + seed.seed + "}";
    }

    private static string DebugKill()
    {
        BattleSystem bs = UnityEngine.Object.FindObjectOfType<BattleSystem>();
        if (bs == null) return "ERR BattleSystem not found";
        bs.DebugKillAllEnemies();
        ProbeMod.LogEvent("DebugKillAllEnemies called");
        return "{\"ok\":true}";
    }

    private static string SeedStatus()
    {
        var sb = new StringBuilder();
        sb.Append("{\"ok\":true");
        try
        {
            CurrentRunData run = RunInfo.CurrentRun;
            if (run != null)
            {
                sb.Append(",\"seed\":").Append(run.Seed.seed)
                  .Append(",\"seed_null_value\":").Append(SeedSystem.Null_Seed_Value)
                  .Append(",\"seed_first_value\":").Append(SeedSystem.First_Seed_Value);
            }
        }
        catch (Exception ex) { sb.Append(",\"seed_err\":\"").Append(Esc(ex.Message)).Append('"'); }
        sb.Append(",\"rng\":").Append(RngStepsJson());
        sb.Append('}');
        return sb.ToString();
    }

    private static string ForceSeed(string[] parts)
    {
        if (parts.Length < 2 || !int.TryParse(parts[1], out int value)) return "ERR usage: force_seed <int>";
        CurrentRunData run = RunInfo.CurrentRun;
        if (run?.Seed == null) return "ERR no active run";
        int v = value;
        run.Seed.ForceSeed(ref v);
        LogEvent($"force_seed {value} -> seed.now={run.Seed.seed}");
        return "{\"ok\":true,\"seed\":" + run.Seed.seed + "}";
    }

    private static string RngReset()
    {
        try
        {
            SeedSystem.Rng.ResetSteps();
            return "{\"ok\":true,\"rng\":" + RngStepsJson() + "}";
        }
        catch (Exception ex)
        {
            return "ERR " + Esc(ex.Message);
        }
    }

    private static string EventsResponse(int count)
    {
        var lines = new List<string>();
        lock (EventLock)
        {
            int skip = Math.Max(0, RecentEvents.Count - count);
            int i = 0;
            foreach (string e in RecentEvents)
            {
                if (i++ < skip) continue;
                lines.Add(e);
            }
        }
        var sb = new StringBuilder("[");
        for (int i = 0; i < lines.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append('"').Append(Esc(lines[i])).Append('"');
        }
        sb.Append(']');
        return sb.ToString();
    }

    private static string DumpTypes(string[] parts)
    {
        string filter = parts.Length > 1 ? parts[1] : "";
        var sb = new StringBuilder();
        try
        {
            Assembly asm = typeof(GameManager).Assembly;
            Type[] types = asm.GetTypes();
            Array.Sort(types, (a, b) => string.CompareOrdinal(a.FullName, b.FullName));
            int count = 0;
            foreach (Type t in types)
            {
                if (filter.Length > 0 && t.Name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0) continue;
                AppendType(sb, t);
                count++;
                if (count > 400) { sb.Append("... truncated\n"); break; }
            }
        }
        catch (ReflectionTypeLoadException ex)
        {
            foreach (Type t in ex.Types) { if (t != null) AppendType(sb, t); }
        }
        catch (Exception ex)
        {
            return "ERR " + Esc(ex.Message);
        }
        return "\"" + Esc(sb.ToString()) + "\"";
    }

    private static void AppendType(StringBuilder sb, Type t)
    {
        sb.Append("TYPE ").Append(t.FullName).Append(" : ").Append(t.BaseType?.FullName ?? "-").Append('\n');
        try
        {
            foreach (FieldInfo f in t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                sb.Append("  F ").Append(f.IsStatic ? "static " : "").Append(f.FieldType.Name).Append(' ').Append(f.Name).Append('\n');
            foreach (PropertyInfo p in t.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                sb.Append("  P ").Append(p.PropertyType.Name).Append(' ').Append(p.Name).Append('\n');
            foreach (MethodInfo m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                if (m.IsSpecialName) continue;
                sb.Append("  M ").Append(m.IsStatic ? "static " : "").Append(m.ReturnType.Name).Append(' ').Append(m.Name).Append('(');
                ParameterInfo[] ps = m.GetParameters();
                for (int i = 0; i < ps.Length; i++)
                {
                    if (i > 0) sb.Append(", ");
                    sb.Append(ps[i].ParameterType.Name).Append(' ').Append(ps[i].Name);
                }
                sb.Append(")\n");
            }
        }
        catch { }
    }

    public static string StatusJson()
    {
        var sb = new StringBuilder();
        sb.Append("{\"ok\":true");
        sb.Append(",\"t\":").Append(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        sb.Append(",\"instance_tag\":\"").Append(Esc(InstanceTag)).Append('"');
        sb.Append(",\"bridge_port\":").Append(ActivePort);
        try { sb.Append(",\"scene\":\"").Append(Esc(SceneManager.GetActiveScene().name)).Append('"'); } catch { }
        try
        {
            GameManager gm = GameManager.Instance;
            if (gm != null)
            {
                sb.Append(",\"game_state\":\"").Append(gm.GetCurrentGameState()).Append('"');

            }
        }
        catch (Exception ex) { sb.Append(",\"gm_err\":\"").Append(Esc(ex.Message)).Append('"'); }

        sb.Append(",\"run\":");
        try
        {
            CurrentRunData run = RunInfo.CurrentRun;
            if (run == null) sb.Append("null");
            else
            {
                sb.Append('{');
                sb.Append("\"seed\":").Append(run.Seed?.seed ?? -999);
                sb.Append(",\"currency\":").Append(run.currencyAmount);
                sb.Append(",\"player\":\"").Append(run.playerName).Append('"');
                sb.Append(",\"difficulty\":\"").Append(run.difficultyLevel).Append('"');
                sb.Append(",\"rng\":").Append(RngStepsJson());
                sb.Append('}');
            }
        }
        catch (Exception ex) { sb.Append("{\"err\":\"").Append(Esc(ex.Message)).Append("\"}"); }

        sb.Append(",\"floor\":");
        try
        {
            Floor floor = RunInfo.CurrentFloor;
            if (floor == null) sb.Append("null");
            else
            {
                sb.Append("{\"battle\":").Append(floor.IsRoomBattle ? "true" : "false")
                  .Append(",\"event\":").Append(floor.IsRoomEvent ? "true" : "false")
                  .Append(",\"loot\":").Append(floor.IsRoomLoot ? "true" : "false")
                  .Append(",\"shop\":").Append(floor.IsRoomShop ? "true" : "false")
                  .Append(",\"name\":\"").Append(Esc(floor.GetStrName())).Append("\"}");
            }
        }
        catch (Exception ex) { sb.Append("{\"err\":\"").Append(Esc(ex.Message)).Append("\"}"); }

        sb.Append(",\"battle\":");
        try
        {
            BattleSystem bs = UnityEngine.Object.FindObjectOfType<BattleSystem>();
            if (SceneManager.GetActiveScene().name != "Battle" || bs == null || bs.gameObject == null || !bs.isActiveAndEnabled || bs.battleInfo == null)
            {
                sb.Append("null");
            }
            else
            {
                BattleInfo bi = bs.battleInfo;
                sb.Append("{\"go\":\"").Append(Esc(bs.gameObject.name)).Append('"')
                  .Append(",\"turn_state\":\"").Append(bs.CurrentTurnState).Append('"')
                  .Append(",\"turn_count\":").Append(bi.CurrentTurnNumber)
                  .Append(",\"random_battle_seed\":").Append(bi.RandomBattleSeed)
                  .Append(",\"random_turn_seed\":").Append(bi.RandomTurnSeed);
                Player player = bs.Player ?? bi.player;
                if (player != null)
                    sb.Append(",\"player\":{\"hp\":").Append(player.CurrentHealth)
                      .Append(",\"block\":").Append(player.CurrentBlock)
                      .Append(",\"max\":").Append(player.MaxHealth)
                      .Append(",\"dead\":").Append(player.IsDead ? "true" : "false").Append('}');
                sb.Append(",\"enemies\":[");
                bool first = true;
                var enemies = bi.CurrentActiveEnemies;
                if (enemies != null)
                {
                    for (int i = 0; i < enemies.Count; i++)
                    {
                        Enemy e = enemies[i];
                        if (e == null) continue;
                        if (!first) sb.Append(',');
                        first = false;
                        sb.Append("{\"name\":\"").Append(e.EnemyName).Append('"')
                          .Append(",\"hp\":").Append(e.CurrentHealth)
                          .Append(",\"block\":").Append(e.CurrentBlock)
                          .Append(",\"max\":").Append(e.MaxHealth)
                          .Append(",\"dead\":").Append(e.IsDead ? "true" : "false").Append('}');
                    }
                }
                sb.Append("]}");
            }
        }
        catch (Exception ex) { sb.Append("{\"err\":\"").Append(Esc(ex.Message)).Append("\"}"); }

        sb.Append(",\"dice\":");
        try
        {
            DiceManager dm = DiceManager.Instance;
            if (dm == null) sb.Append("null");
            else
            {
                sb.Append("{\"energy\":").Append(dm.currentEnergy);
                sb.Append(",\"hand\":").Append(DiceListJson(dm.diceInHand));
                sb.Append(",\"board\":").Append(DiceListJson(dm.diceOnBoard));
                sb.Append('}');
            }
        }
        catch (Exception ex) { sb.Append("{\"err\":\"").Append(Esc(ex.Message)).Append("\"}"); }

        sb.Append('}');
        return sb.ToString();
    }

    private static string DiceListJson(DiceManager.DiceList list)
    {
        if (list == null) return "null";
        var sb = new StringBuilder("[");
        var all = list.allDice;
        bool first = true;
        if (all != null)
        {
            for (int i = 0; i < all.Count; i++)
            {
                ActiveDice d = all[i];
                if (d == null) continue;
                if (!first) sb.Append(',');
                first = false;
                sb.Append("{\"uid\":").Append(d.uid)
                  .Append(",\"type\":\"").Append(d.FirstType).Append('"')
                  .Append(",\"face\":\"").Append(d.CurrentFace).Append('"')
                  .Append(",\"value\":").Append(d.CurrentFaceValue).Append('}');
            }
        }
        sb.Append(']');
        return sb.ToString();
    }

    private static string RngStepsJson()
    {
        try
        {
            RngSteps steps = SeedSystem.Rng.CurrentRNGSteps;
            if (steps == null) return "null";
            return "{\"general\":" + steps.generalRngStep
                 + ",\"hand\":" + steps.handRngStep
                 + ",\"battle\":" + steps.battleRngStep
                 + ",\"dice\":" + steps.diceRngStep
                 + ",\"enemy\":" + steps.enemyRngStep
                 + ",\"relic\":" + steps.relicRngStep
                 + ",\"event\":" + steps.eventRngStep
                 + ",\"map\":" + steps.mapRngStep
                 + ",\"reward\":" + steps.rewardRngStep
                 + ",\"potion\":" + steps.potionRngStep + "}";
        }
        catch (Exception ex)
        {
            return "{\"err\":\"" + Esc(ex.Message) + "\"}";
        }
    }

    private static string Esc(string s)
    {
        if (s == null) return "";
        return s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "");
    }
}

public static class ProbePatches
{
    public static int Install(HarmonyLib.Harmony harmony)
    {
        int patched = 0;
        patched += TryPatch(harmony,
            AccessTools.Method(typeof(GameManager), "StartRun", new[] { typeof(RunInfo.NewRunData), typeof(ActiveCustomRun), typeof(bool) }),
            prefix: AccessTools.Method(typeof(ProbePatches), nameof(StartRunPrefix)),
            postfix: AccessTools.Method(typeof(ProbePatches), nameof(StartRunPostfix)));
        patched += TryPatch(harmony,
            AccessTools.Method(typeof(GameManager), "LoadRun", new[] { typeof(SaveData) }),
            prefix: AccessTools.Method(typeof(ProbePatches), nameof(LoadRunPrefix)));
        patched += TryPatch(harmony,
            AccessTools.Method(typeof(GameManager), "OnEnterBattle"),
            prefix: AccessTools.Method(typeof(ProbePatches), nameof(EnterBattlePrefix)));
        patched += TryPatch(harmony,
            AccessTools.Method(typeof(GameManager), "OnEnterRunMap"),
            prefix: AccessTools.Method(typeof(ProbePatches), nameof(EnterRunMapPrefix)));
        patched += TryPatch(harmony,
            AccessTools.Method(typeof(BattleSystem), "ChangeState", new[] { typeof(BattleSystem.TurnState) }),
            prefix: AccessTools.Method(typeof(ProbePatches), nameof(BattleChangeStatePrefix)));
        patched += TryPatch(harmony,
            AccessTools.Method(typeof(SeedSystem), "Seed", new[] { typeof(bool) }),
            postfix: AccessTools.Method(typeof(ProbePatches), nameof(SeedPostfix)));
        patched += TryPatch(harmony,
            AccessTools.Method(typeof(SeedSystem), "ForceSeed", new[] { typeof(int).MakeByRefType() }),
            prefix: AccessTools.Method(typeof(ProbePatches), nameof(ForceSeedPrefix)));
        patched += TryPatch(harmony,
            AccessTools.Method(typeof(SeedSystem), "InitSeed"),
            postfix: AccessTools.Method(typeof(ProbePatches), nameof(InitSeedPostfix)));
        patched += TryPatch(harmony,
            AccessTools.Method(typeof(SeedSystem), "StartRun", new[] { typeof(RunInfo.NewRunData), typeof(ActiveCustomRun) }),
            postfix: AccessTools.Method(typeof(ProbePatches), nameof(SeedStartRunPostfix)));
        patched += TryPatch(harmony,
            AccessTools.Method(typeof(SeedSystem), "ForceRngStepsFromSaveData"),
            postfix: AccessTools.Method(typeof(ProbePatches), nameof(ForceRngStepsPostfix)));
        patched += TryPatch(harmony,
            AccessTools.Method(typeof(FloorSystem), "FloorStart"),
            postfix: AccessTools.Method(typeof(ProbePatches), nameof(FloorStartPostfix)));
        patched += TryPatch(harmony,
            AccessTools.Method(typeof(SaveDataManager), "SaveActiveRun"),
            postfix: AccessTools.Method(typeof(ProbePatches), nameof(SaveActiveRunPostfix)));
        return patched;
    }

    private static int TryPatch(HarmonyLib.Harmony harmony, MethodInfo target, MethodInfo prefix = null, MethodInfo postfix = null)
    {
        if (target == null)
        {
            ProbeMod.LogEvent("patch SKIP target=null");
            return 0;
        }
        try
        {
            harmony.Patch(target, prefix: prefix == null ? null : new HarmonyMethod(prefix), postfix: postfix == null ? null : new HarmonyMethod(postfix));
            ProbeMod.LogEvent($"patch OK {target.DeclaringType?.Name}.{target.Name}");
            return 1;
        }
        catch (Exception ex)
        {
            ProbeMod.LogEvent($"patch FAIL {target.DeclaringType?.Name}.{target.Name}: {ex.Message}");
            return 0;
        }
    }

    private static void StartRunPrefix(RunInfo.NewRunData newRunData, ActiveCustomRun customRun, bool playTransition)
    {
        ProbeMod.LogEvent($"GM.StartRun prefix char={newRunData?.playerName} diff={newRunData?.chosenDifficulty}");
    }

    private static void StartRunPostfix()
    {
        ProbeMod.LogEvent($"GM.StartRun postfix seed={SafeSeed()} state={SafeState()}");
    }

    private static void LoadRunPrefix(SaveData saveData)
    {
        ProbeMod.LogEvent($"GM.LoadRun prefix hasSave={saveData != null}");
    }

    private static void EnterBattlePrefix()
    {
        ProbeMod.LogEvent($"GM.OnEnterBattle seed={SafeSeed()} rng={SafeRng()}");
    }

    private static void EnterRunMapPrefix()
    {
        ProbeMod.LogEvent($"GM.OnEnterRunMap seed={SafeSeed()}");
    }

    private static void BattleChangeStatePrefix(BattleSystem.TurnState newTurnState)
    {
        ProbeMod.LogEvent($"Battle.ChangeState -> {newTurnState} seed={SafeSeed()} rng={SafeRng()}");
    }

    private static void SeedPostfix(ref int __result)
    {
        ProbeMod.LogEvent($"Seed postfix: {__result}");
    }

    private static void ForceSeedPrefix(ref int seed)
    {
        ProbeMod.LogEvent($"SeedSystem.ForceSeed called with {seed}");
    }

    private static void InitSeedPostfix()
    {
        ProbeMod.LogEvent($"SeedSystem.InitSeed postfix seed={SafeSeed()} rng={SafeRng()}");
    }

    private static void SeedStartRunPostfix()
    {
        ProbeMod.LogEvent($"SeedSystem.StartRun postfix seed={SafeSeed()} rng={SafeRng()}");
    }

    private static void ForceRngStepsPostfix()
    {
        ProbeMod.LogEvent($"SeedSystem.ForceRngStepsFromSaveData postfix seed={SafeSeed()} rng={SafeRng()}");
    }

    private static void FloorStartPostfix()
    {
        ProbeMod.LogEvent($"FloorSystem.FloorStart seed={SafeSeed()} rng={SafeRng()}");
    }

    private static void SaveActiveRunPostfix()
    {
        ProbeMod.LogEvent("SaveDataManager.SaveActiveRun postfix");
    }

    private static string SafeSeed()
    {
        try { return RunInfo.CurrentRun?.Seed?.seed.ToString() ?? "null"; }
        catch { return "err"; }
    }

    private static string SafeState()
    {
        try { return GameManager.Instance?.GetCurrentGameState().ToString() ?? "null"; }
        catch { return "err"; }
    }

    private static string SafeRng()
    {
        try
        {
            RngSteps s = SeedSystem.Rng.CurrentRNGSteps;
            if (s == null) return "null";
            return $"g{s.generalRngStep}/h{s.handRngStep}/b{s.battleRngStep}/d{s.diceRngStep}/e{s.enemyRngStep}/r{s.relicRngStep}/ev{s.eventRngStep}/m{s.mapRngStep}/rw{s.rewardRngStep}/p{s.potionRngStep}";
        }
        catch { return "err"; }
    }
}
