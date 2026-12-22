using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;

namespace DitdCoop.Core;

/// <summary>单条轻量诊断事件，字段名与 JSONL 行保持一一对应。</summary>
public sealed record CoopDiagEvent(
    long TsMs,
    string Category,
    string EventName,
    string Role,
    int BattleId,
    int Turn,
    long Revision,
    string DataJson);

/// <summary>诊断事件内存环形缓冲：限制条数避免长局无限占用内存，供快照导出附带上下文。</summary>
public sealed class CoopDiagnosticsRingBuffer
{
    public const int DefaultCapacity = 120;

    private readonly Queue<CoopDiagEvent> _events;
    private readonly int _capacity;

    public CoopDiagnosticsRingBuffer(int capacity = DefaultCapacity)
    {
        _capacity = Math.Max(1, capacity);
        _events = new Queue<CoopDiagEvent>(_capacity + 1);
    }

    public int Count => _events.Count;
    public int Capacity => _capacity;

    public void Add(CoopDiagEvent ev)
    {
        if (ev == null) throw new ArgumentNullException(nameof(ev));
        _events.Enqueue(ev);
        while (_events.Count > _capacity)
            _events.Dequeue();
    }

    public List<CoopDiagEvent> Snapshot()
    {
        return new List<CoopDiagEvent>(_events);
    }

    public List<CoopDiagEvent> SnapshotOldestFirst() => Snapshot();

    public void Clear() => _events.Clear();
}

/// <summary>诊断事件 JSONL 序列化与滚动文件策略（纯 .NET 实现，便于 L1 单测覆盖）。</summary>
public static class CoopDiagnosticsFormat
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
    };

    public static string FormatLine(CoopDiagEvent ev)
    {
        if (ev == null) throw new ArgumentNullException(nameof(ev));
        string dataJson = string.IsNullOrWhiteSpace(ev.DataJson) ? "{}" : ev.DataJson!;
        JsonElement dataElement;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(dataJson);
            dataElement = doc.RootElement.Clone();
        }
        catch
        {
            dataElement = JsonSerializer.SerializeToElement(dataJson, JsonOptions);
        }

        // 按固定字段顺序输出紧凑单行 JSON，避免外层重复转义 data 对象
        var payload = new Dictionary<string, object?>
        {
            ["ts_ms"] = ev.TsMs,
            ["cat"] = ev.Category ?? string.Empty,
            ["ev"] = ev.EventName ?? string.Empty,
            ["role"] = ev.Role ?? string.Empty,
            ["battle_id"] = ev.BattleId,
            ["turn"] = ev.Turn,
            ["rev"] = ev.Revision,
            ["data"] = dataElement,
        };
        return JsonSerializer.Serialize(payload, JsonOptions);
    }

    public static string SerializeData(object? data)
    {
        if (data == null) return "{}";
        if (data is string s) return string.IsNullOrWhiteSpace(s) ? "{}" : s;
        try
        {
            return JsonSerializer.Serialize(data, JsonOptions);
        }
        catch
        {
            return "{}";
        }
    }
}

/// <summary>诊断日志启动轮转与 5MB 超限滚动策略。</summary>
public static class CoopDiagnosticsFilePolicy
{
    public const int DefaultKeepFiles = 3;
    public const long DefaultMaxBytes = 5L * 1024 * 1024;

    public static string BackupPath(string path, int index)
    {
        return $"{path}.{index}";
    }

    /// <summary>启动时把现有日志依次向后滚动，仅保留 keep 份（含当前文件）。</summary>
    public static void RotateOnStart(string path, int keep = DefaultKeepFiles)
    {
        Rotate(path, keep);
    }

    private static void Rotate(string path, int keep)
    {
        int total = Math.Max(1, keep);
        int maxBackup = total - 1;
        try
        {
            // 清理超出保留份数的历史备份
            for (int i = total + 1; i <= total + 3; i++)
            {
                string stale = BackupPath(path, i);
                if (File.Exists(stale)) File.Delete(stale);
            }
            if (!File.Exists(path)) return;
            if (maxBackup <= 0)
            {
                File.Delete(path);
                return;
            }
            string oldest = BackupPath(path, maxBackup);
            if (File.Exists(oldest)) File.Delete(oldest);
            for (int i = maxBackup - 1; i >= 1; i--)
            {
                string src = BackupPath(path, i);
                string dst = BackupPath(path, i + 1);
                if (File.Exists(dst)) File.Delete(dst);
                if (File.Exists(src)) File.Move(src, dst);
            }
            string first = BackupPath(path, 1);
            if (File.Exists(first)) File.Delete(first);
            File.Move(path, first);
        }
        catch
        {
            // 轮转失败不阻断诊断初始化
        }
    }

    public static bool AppendLine(string path, string line, long maxBytes = DefaultMaxBytes, int keep = DefaultKeepFiles)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrEmpty(line)) return false;
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            byte[] bytes = Encoding.UTF8.GetBytes(line + "\n");
            if (maxBytes > 0 && File.Exists(path))
            {
                long size = new FileInfo(path).Length;
                if (size + bytes.Length > maxBytes)
                    Rotate(path, keep);
            }
            using FileStream stream = new(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            stream.Write(bytes, 0, bytes.Length);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
