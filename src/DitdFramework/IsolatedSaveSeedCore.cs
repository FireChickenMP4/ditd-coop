using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

namespace DitdFramework;

public sealed record IsolatedSaveSeedOutcome(bool Seeded, string SourcePath, string TargetPath, string Error);

/// <summary>
/// 纯 .NET 隔离存档初始继承逻辑：只读原版存档并原子拷贝到隔离档缺失位置，
/// 与 IL2CPP/MelonLoader 解耦以便离线单测。
/// </summary>
public static class IsolatedSaveSeedCore
{
    private static readonly Regex SlotPattern = new("_slot(\\d+)\\.", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static int ParseSlotFromIsolatedPath(string isolatedPath)
    {
        if (string.IsNullOrWhiteSpace(isolatedPath)) return 0;
        try
        {
            Match match = SlotPattern.Match(Path.GetFileName(isolatedPath));
            if (match.Success && int.TryParse(match.Groups[1].Value, out int slot) && slot >= 0)
                return slot;
        }
        catch { }
        return 0;
    }

    public static IsolatedSaveSeedOutcome SeedIfMissing(string originalPath, string isolatedPath)
    {
        if (string.IsNullOrWhiteSpace(isolatedPath))
            return new IsolatedSaveSeedOutcome(false, string.Empty, string.Empty, string.Empty);
        try
        {
            if (File.Exists(isolatedPath))
                return new IsolatedSaveSeedOutcome(false, string.Empty, isolatedPath, string.Empty);

            var candidates = new List<string>();
            if (!string.IsNullOrWhiteSpace(originalPath)) candidates.Add(originalPath);
            string? dir = Path.GetDirectoryName(isolatedPath);
            if (!string.IsNullOrEmpty(dir))
            {
                int slot = ParseSlotFromIsolatedPath(isolatedPath);
                // 通用 SaveData_RELEASE.bytes 仅对应默认 slot 1，避免把槽位 1 进度复制到其他槽位
                if (slot <= 1)
                    candidates.Add(Path.Combine(dir, "SaveData_RELEASE.bytes"));
                if (slot > 0)
                    candidates.Add(Path.Combine(dir, $"SaveData_RELEASE_slot{slot}.bytes"));
            }

            string? source = null;
            string fullTarget = Path.GetFullPath(isolatedPath);
            foreach (string candidate in candidates)
            {
                if (string.IsNullOrWhiteSpace(candidate)) continue;
                if (string.Equals(Path.GetFullPath(candidate), fullTarget, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (File.Exists(candidate)) { source = candidate; break; }
            }
            if (source == null)
                return new IsolatedSaveSeedOutcome(false, string.Empty, isolatedPath, string.Empty);

            string? targetDir = Path.GetDirectoryName(isolatedPath);
            if (!string.IsNullOrEmpty(targetDir)) Directory.CreateDirectory(targetDir);
            string tempPath = isolatedPath + ".seed.tmp";
            try
            {
                // File.Copy 只读取原版存档，不写入、不移动、不删除源文件
                File.Copy(source, tempPath, overwrite: true);
                File.Move(tempPath, isolatedPath);
            }
            catch
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                throw;
            }
            return new IsolatedSaveSeedOutcome(true, source, isolatedPath, string.Empty);
        }
        catch (Exception ex)
        {
            return new IsolatedSaveSeedOutcome(false, string.Empty, isolatedPath, ex.Message);
        }
    }
}
