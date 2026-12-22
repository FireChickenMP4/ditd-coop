using System;
using MelonLoader;

namespace DitdCoop.GameAdapter;

/// <summary>
/// MelonPreferences 安全读写封装：CreateEntry 在条目已存在时会抛异常，
/// 统一先查已有条目再创建，保证展开状态与语言设置真正落盘。
/// </summary>
internal static class CoopPreferences
{
    private const string CategoryId = "DitdCoop";

    public static T Read<T>(string key, T defaultValue, string description)
    {
        MelonPreferences_Entry<T>? entry = GetOrCreate(key, defaultValue, description);
        if (entry == null) return defaultValue;
        try { return entry.Value; }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopPrefs] read {key} failed: {ex.Message}");
            return defaultValue;
        }
    }

    public static bool Write<T>(string key, T value, T defaultValue, string description)
    {
        MelonPreferences_Entry<T>? entry = GetOrCreate(key, defaultValue, description);
        if (entry == null) return false;
        try
        {
            entry.Value = value;
            MelonPreferences.Save();
            return true;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopPrefs] write {key} failed: {ex.Message}");
            return false;
        }
    }

    private static MelonPreferences_Entry<T>? GetOrCreate<T>(string key, T defaultValue, string description)
    {
        try
        {
            MelonPreferences_Category? category = MelonPreferences.GetCategory(CategoryId);
            if (category == null)
                category = MelonPreferences.CreateCategory(CategoryId, "DITD Co-op");
            if (category == null) return null;
            MelonPreferences_Entry<T>? existing = category.GetEntry<T>(key);
            if (existing != null) return existing;
            return category.CreateEntry<T>(key, defaultValue, null, description);
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[CoopPrefs] get/create {key} failed: {ex.Message}");
            return null;
        }
    }
}
