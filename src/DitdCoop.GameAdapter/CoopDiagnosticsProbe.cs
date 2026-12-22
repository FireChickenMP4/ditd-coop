using System;
using System.Collections.Generic;
using System.IO;
using DitdCoop.Core;
using MelonLoader;
using MelonLoader.Utils;

namespace DitdCoop.GameAdapter;

/// <summary>
/// 轻量事件驱动诊断探针：仅在业务事件发生时追加紧凑 JSONL，并保留最近 120 条内存环形缓冲。
/// 严禁在帧更新中无条件写盘，确保长局与高帧率下几乎零开销。
/// </summary>
public static class CoopDiagnosticsProbe
{
    private static readonly object Sync = new();
    private static readonly CoopDiagnosticsRingBuffer Ring = new(CoopDiagnosticsRingBuffer.DefaultCapacity);
    private static string _path = string.Empty;
    private static bool _initialized;
    private static string _role = "offline";
    private static int _battleId;
    private static int _turn;
    private static long _revision;

    public static string FilePath
    {
        get
        {
            EnsureInitialized();
            return _path;
        }
    }

    public static void SetRole(string? role)
    {
        _role = string.IsNullOrWhiteSpace(role) ? "offline" : role!.Trim();
    }

    public static void SetContext(int battleId, int turn, long revision)
    {
        _battleId = battleId;
        _turn = turn;
        _revision = revision;
    }

    public static void Initialize()
    {
        EnsureInitialized();
    }

    private static void EnsureInitialized()
    {
        if (_initialized) return;
        lock (Sync)
        {
            if (_initialized) return;
            try
            {
                string baseDir = MelonEnvironment.UserDataDirectory;
                if (string.IsNullOrWhiteSpace(baseDir))
                    baseDir = Path.Combine(AppContext.BaseDirectory, "UserData");
                Directory.CreateDirectory(baseDir);
                _path = Path.Combine(baseDir, "DitdCoop_Diagnostics.jsonl");
                CoopDiagnosticsFilePolicy.RotateOnStart(_path, CoopDiagnosticsFilePolicy.DefaultKeepFiles);
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"[CoopDiag] init failed: {ex.Message}");
                _path = string.Empty;
            }
            finally
            {
                _initialized = true;
            }
        }
    }

    public static void Record(
        string category,
        string eventName,
        object? data = null,
        int? battleId = null,
        int? turn = null,
        long? revision = null)
    {
        try
        {
            EnsureInitialized();
            var ev = new CoopDiagEvent(
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                string.IsNullOrWhiteSpace(category) ? "misc" : category,
                eventName ?? string.Empty,
                _role,
                battleId ?? _battleId,
                turn ?? _turn,
                revision ?? _revision,
                CoopDiagnosticsFormat.SerializeData(data));
            lock (Sync)
            {
                Ring.Add(ev);
                if (!string.IsNullOrEmpty(_path))
                    CoopDiagnosticsFilePolicy.AppendLine(_path, CoopDiagnosticsFormat.FormatLine(ev));
            }
        }
        catch (Exception ex)
        {
            // 诊断路径自身异常绝不能影响游戏主流程
            try { MelonLogger.Warning($"[CoopDiag] record failed: {ex.Message}"); } catch { }
        }
    }

    public static List<CoopDiagEvent> GetRecentEvents()
    {
        lock (Sync)
        {
            return Ring.Snapshot();
        }
    }

    public static List<Dictionary<string, object?>> GetRecentEventPayloads()
    {
        var list = new List<Dictionary<string, object?>>();
        foreach (CoopDiagEvent ev in GetRecentEvents())
        {
            list.Add(new Dictionary<string, object?>
            {
                ["ts_ms"] = ev.TsMs,
                ["cat"] = ev.Category,
                ["ev"] = ev.EventName,
                ["role"] = ev.Role,
                ["battle_id"] = ev.BattleId,
                ["turn"] = ev.Turn,
                ["rev"] = ev.Revision,
                ["data"] = ev.DataJson,
            });
        }
        return list;
    }

    public static long CurrentFileBytes()
    {
        try
        {
            string path = FilePath;
            return !string.IsNullOrEmpty(path) && File.Exists(path) ? new FileInfo(path).Length : 0;
        }
        catch
        {
            return 0;
        }
    }
}
