using System;
using System.Collections.Generic;
using UnityEngine;

namespace DitdFramework;

public sealed record GameVersionCheck(bool Ok, string GameVersion, bool TypesAvailable, bool VersionMatches, string Message);

/// <summary>记录运行时游戏版本并核验关键类型可用性，供启动日志和兼容性判断使用。</summary>
public static class GameVersionGuard
{
    public const string ExpectedGameVersion = "120.0f2";

    public static string DetectedVersion
    {
        get
        {
            try { return Application.version ?? string.Empty; }
            catch { return string.Empty; }
        }
    }

    public static GameVersionCheck Verify()
    {
        string version = string.Empty;
        List<string> missing = new();

        try
        {
            version = DetectedVersion;
            CheckType("Il2Cpp.GameManager", missing);
            CheckType("Il2Cpp.BattleSystem", missing);
            CheckType("Il2Cpp.BattleBoard", missing);
            CheckType("Il2Cpp.DiceManager", missing);
        }
        catch (Exception ex)
        {
            return new GameVersionCheck(false, version, false, false, $"version check failed: {ex.Message}");
        }

        bool typesAvailable = missing.Count == 0;
        bool versionMatches = string.Equals(version, ExpectedGameVersion, StringComparison.Ordinal);
        string message = typesAvailable
            ? (versionMatches
                ? $"game version {version} matches expected {ExpectedGameVersion}; key types available"
                : $"game version mismatch: detected '{version}', expected '{ExpectedGameVersion}'; key types available")
            : $"missing key types: {string.Join(", ", missing)}";

        return new GameVersionCheck(typesAvailable && versionMatches, version, typesAvailable, versionMatches, message);
    }

    private static void CheckType(string fullName, List<string> missing)
    {
        // 通过反射解析类型，避免直接引用游戏类型在缺失时触发 JIT TypeLoadException
        try
        {
            Type? type = Type.GetType($"{fullName}, Assembly-CSharp", throwOnError: false);
            if (type == null) missing.Add(fullName);
        }
        catch
        {
            missing.Add(fullName);
        }
    }
}
