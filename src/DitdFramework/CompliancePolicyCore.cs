using System;

namespace DitdFramework;

/// <summary>
/// 合规与隔离策略纯状态机：拆分成就开关（默认禁用、可手动允许）与始终强制拦截的排行榜/统计，
/// 不依赖 Unity/IL2CPP，便于离线单测覆盖联机态切换规则。
/// </summary>
public sealed class CompliancePolicyCore
{
    public bool IsIsolationEnabled { get; private set; }
    public bool ForceAllUnlocked { get; private set; }
    public bool AllowAchievementsInCoop { get; private set; }
    public bool BlockAchievements { get; private set; } = true;
    public bool BlockLeaderboardsAndStats { get; private set; } = true;
    public bool IsSessionTainted { get; private set; }
    public bool IsStickyUntilRestart { get; private set; }

    /// <summary>兼容旧字段：隔离态下任一受保护写入通道被拦截即为 true。</summary>
    public bool BlockAchievementsAndLeaderboards => IsIsolationEnabled && (BlockAchievements || BlockLeaderboardsAndStats);

    public bool ShouldBlockAchievement => IsIsolationEnabled && BlockAchievements;
    public bool ShouldBlockLeaderboard => IsIsolationEnabled && BlockLeaderboardsAndStats;
    public bool ShouldBlockStat => IsIsolationEnabled && BlockLeaderboardsAndStats;

    public void Enable(bool forceAllUnlocked, bool allowAchievements)
    {
        IsIsolationEnabled = true;
        ForceAllUnlocked = forceAllUnlocked;
        AllowAchievementsInCoop = allowAchievements;
        BlockAchievements = !allowAchievements;
        BlockLeaderboardsAndStats = true;
    }

    public void SetForceAllUnlocked(bool enabled)
    {
        ForceAllUnlocked = enabled;
    }

    public void SetAllowAchievements(bool allow)
    {
        AllowAchievementsInCoop = allow;
        BlockAchievements = !allow;
        // 排行榜与统计在隔离态始终强制拦截，不开放关闭
        BlockLeaderboardsAndStats = true;
    }

    public void NotifyRunStarted()
    {
        if (IsIsolationEnabled) IsSessionTainted = true;
    }

    /// <summary>返回 true 表示已真正解除隔离；false 表示因内存态已污染而保持隔离至重启。</summary>
    public bool Disable()
    {
        if (IsIsolationEnabled && IsSessionTainted)
        {
            IsStickyUntilRestart = true;
            return false;
        }
        IsIsolationEnabled = false;
        ForceAllUnlocked = false;
        AllowAchievementsInCoop = false;
        BlockAchievements = true;
        BlockLeaderboardsAndStats = true;
        return true;
    }
}
