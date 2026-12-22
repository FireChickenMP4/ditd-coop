using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using MelonLoader;

namespace DitdFramework;

/// <summary>统一封装 Harmony Patch 注册并统计成功/失败，供各 Mod 共享排查能力。</summary>
public sealed class SafePatchRegistry
{
    private readonly object _sync = new();
    private readonly HarmonyLib.Harmony _harmony;
    private readonly List<string> _failures = new();
    private int _successCount;
    private int _failureCount;

    public SafePatchRegistry(HarmonyLib.Harmony harmony)
    {
        _harmony = harmony ?? throw new ArgumentNullException(nameof(harmony));
    }

    public int SuccessCount
    {
        get { lock (_sync) return _successCount; }
    }

    public int FailureCount
    {
        get { lock (_sync) return _failureCount; }
    }

    public IReadOnlyList<string> Failures
    {
        get { lock (_sync) return _failures.ToArray(); }
    }

    /// <summary>单个 Patch 失败时捕获异常并记录，不影响其余 Patch 安装。</summary>
    public bool TryPatch(
        string id,
        MethodBase original,
        HarmonyMethod? prefix = null,
        HarmonyMethod? postfix = null,
        HarmonyMethod? transpiler = null)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("patch id is required", nameof(id));
        if (original == null) throw new ArgumentNullException(nameof(original));

        try
        {
            _harmony.Patch(original, prefix, postfix, transpiler);
            lock (_sync) _successCount++;
            return true;
        }
        catch (Exception ex)
        {
            lock (_sync)
            {
                _failureCount++;
                _failures.Add($"{id}: {ex.Message}");
            }
            MelonLogger.Error($"Patch '{id}' failed: {ex}");
            return false;
        }
    }

    public void RecordFailure(string id, string reason)
    {
        string safeId = string.IsNullOrWhiteSpace(id) ? "unknown" : id;
        string safeReason = string.IsNullOrWhiteSpace(reason) ? "unknown" : reason;
        lock (_sync)
        {
            _failureCount++;
            _failures.Add($"{safeId}: {safeReason}");
        }
        MelonLogger.Warning($"Patch '{safeId}' failed: {safeReason}");
    }

    public void ResetStats()
    {
        lock (_sync)
        {
            _successCount = 0;
            _failureCount = 0;
            _failures.Clear();
        }
    }
}
