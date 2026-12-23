using System;
using System.IO;
using System.Linq;
using DitdCoop.Core;
using DitdCoop.Protocol;
using DitdFramework;

namespace DitdCoop.Tests;

public class Phase5VersionTests
{
    [Fact]
    public void Versions_MatchPhase5Release()
    {
        Assert.Equal("0.4.0", ProtocolVersions.ProtocolVersion);
        Assert.Equal("0.2.0", ProtocolVersions.FrameworkVersion);
        Assert.Equal("0.5.2", ProtocolVersions.CoopVersion);
        Assert.Equal("120.0f2", ProtocolVersions.TargetGameVersion);
    }
}

public class Phase5GiftDedupTests
{
    [Fact]
    public void SameHandWithinWindow_SecondTriggerSuppressed()
    {
        var gate = new UiGiftTriggerGate(300);
        Assert.True(gate.TryAcquire(2, 1000));
        Assert.False(gate.TryAcquire(2, 1050));
        Assert.False(gate.TryAcquire(2, 1299));
    }

    [Fact]
    public void SameHandAfterWindow_Allowed()
    {
        var gate = new UiGiftTriggerGate(300);
        Assert.True(gate.TryAcquire(2, 1000));
        Assert.True(gate.TryAcquire(2, 1300));
    }

    [Fact]
    public void DifferentHand_AllowedImmediately()
    {
        var gate = new UiGiftTriggerGate(300);
        Assert.True(gate.TryAcquire(2, 1000));
        Assert.True(gate.TryAcquire(3, 1000));
    }

    [Fact]
    public void ReleaseAfterFailure_AllowsImmediateRetry()
    {
        var gate = new UiGiftTriggerGate(300);
        Assert.True(gate.TryAcquire(1, 1000));
        gate.Release(1);
        Assert.True(gate.TryAcquire(1, 1001));
    }

    [Fact]
    public void NegativeHandIndex_Rejected()
    {
        var gate = new UiGiftTriggerGate(300);
        Assert.False(gate.TryAcquire(-1, 1000));
    }

    [Fact]
    public void DifferentTargetOrSlot_AllowedWithinWindow()
    {
        var gate = new UiGiftTriggerGate(300);
        Assert.True(gate.TryAcquire(2, 1000, targetPlayerId: 2, slotX: 4, slotY: 4));
        Assert.True(gate.TryAcquire(2, 1010, targetPlayerId: 2, slotX: 5, slotY: 4));
        Assert.True(gate.TryAcquire(2, 1020, targetPlayerId: 3, slotX: 5, slotY: 4));
        Assert.False(gate.TryAcquire(2, 1030, targetPlayerId: 3, slotX: 5, slotY: 4));
    }
}

public class Phase5GiftPointerTrackerTests
{
    [Fact]
    public void SelectionVisible_HighlightsAndTracksDrag()
    {
        var tracker = new GiftPointerTracker();
        tracker.Update(selectDice: true, hasSelected: true, handIndex: 2, "Attack", 3, avatarsPresent: true,
            pointerDown: true, pointerHeld: true, pointerUp: false, frame: 10);
        Assert.True(tracker.GiftHighlightActive);
        Assert.Equal(2, tracker.SelectedHandIndex);
        Assert.Equal("Attack", tracker.SelectedDiceType);
        Assert.Equal(3, tracker.SelectedFaceValue);
        Assert.True(tracker.DragActive);
        Assert.False(tracker.TryGetReleaseHand(10, out _, out _, out _));
    }

    [Fact]
    public void ReleasedRacingNativeClear_UsesPreviousFrameSelection()
    {
        var tracker = new GiftPointerTracker();
        tracker.Update(true, true, 3, "Boost", 2, true, true, true, false, 20);
        // 原生在松手同帧先清空 SelectedDice：当前无选中，但必须用上一帧缓存产出释放候选
        tracker.Update(true, false, -1, "", 0, true, false, false, true, 21);
        Assert.False(tracker.GiftHighlightActive);
        Assert.Equal(3, tracker.PreviousSelectedHandIndex);
        Assert.True(tracker.PointerUpThisFrame);
        Assert.True(tracker.TryGetReleaseHand(21, out int handIndex, out string diceType, out int faceValue));
        Assert.Equal(3, handIndex);
        Assert.Equal("Boost", diceType);
        Assert.Equal(2, faceValue);
        Assert.Equal(3, tracker.LastReleaseHandIndex);
        // 下一帧缓存过期
        tracker.Update(true, false, -1, "", 0, true, false, false, false, 22);
        Assert.False(tracker.TryGetReleaseHand(22, out _, out _, out _));
    }

    [Fact]
    public void ReleaseWhileStillSelected_FallsBackToCurrentSelection()
    {
        var tracker = new GiftPointerTracker();
        tracker.Update(true, true, 1, "Attack", 1, true, true, true, false, 30);
        tracker.Update(true, true, 1, "Attack", 1, true, false, false, true, 31);
        Assert.True(tracker.TryGetReleaseHand(31, out int handIndex, out string diceType, out int faceValue));
        Assert.Equal(1, handIndex);
        Assert.Equal("Attack", diceType);
        Assert.Equal(1, faceValue);
    }

    [Fact]
    public void SelectionLostWhileHolding_DoesNotUseStaleDragIndex()
    {
        var tracker = new GiftPointerTracker();
        tracker.Update(true, true, 4, "Heal", 1, true, true, true, false, 40);
        tracker.Update(true, false, -1, "", 0, true, false, true, false, 41);
        Assert.False(tracker.DragActive);
        tracker.Update(true, false, -1, "", 0, true, false, false, true, 42);
        Assert.False(tracker.TryGetReleaseHand(42, out _, out _, out _));
    }

    [Fact]
    public void OutsideSelectDice_ClearsHighlightAndDrag()
    {
        var tracker = new GiftPointerTracker();
        tracker.Update(true, true, 0, "Block", 2, true, true, true, false, 50);
        tracker.Update(false, true, 0, "Block", 2, true, false, false, true, 51);
        Assert.False(tracker.GiftHighlightActive);
        Assert.False(tracker.DragActive);
        Assert.False(tracker.TryGetReleaseHand(51, out _, out _, out _));
    }
}

public class Phase5CompliancePolicyTests
{
    [Fact]
    public void DefaultState_OutsideIsolationDoesNotBlock()
    {
        var policy = new CompliancePolicyCore();
        Assert.False(policy.IsIsolationEnabled);
        Assert.False(policy.ForceAllUnlocked);
        Assert.False(policy.AllowAchievementsInCoop);
        Assert.True(policy.BlockAchievements);
        Assert.True(policy.BlockLeaderboardsAndStats);
        Assert.False(policy.ShouldBlockAchievement);
        Assert.False(policy.ShouldBlockLeaderboard);
        Assert.False(policy.ShouldBlockStat);
        Assert.False(policy.BlockAchievementsAndLeaderboards);
    }

    [Fact]
    public void EnableDefault_BlocksAchievementsLeaderboardsAndStats()
    {
        var policy = new CompliancePolicyCore();
        policy.Enable(forceAllUnlocked: false, allowAchievements: false);
        Assert.True(policy.IsIsolationEnabled);
        Assert.False(policy.ForceAllUnlocked);
        Assert.False(policy.AllowAchievementsInCoop);
        Assert.True(policy.BlockAchievements);
        Assert.True(policy.BlockLeaderboardsAndStats);
        Assert.True(policy.ShouldBlockAchievement);
        Assert.True(policy.ShouldBlockLeaderboard);
        Assert.True(policy.ShouldBlockStat);
    }

    [Fact]
    public void AllowAchievements_SplitsBlocksButKeepsLeaderboardStatsBlocked()
    {
        var policy = new CompliancePolicyCore();
        policy.Enable(forceAllUnlocked: false, allowAchievements: false);
        policy.SetAllowAchievements(true);
        Assert.True(policy.AllowAchievementsInCoop);
        Assert.False(policy.BlockAchievements);
        Assert.True(policy.BlockLeaderboardsAndStats);
        Assert.False(policy.ShouldBlockAchievement);
        Assert.True(policy.ShouldBlockLeaderboard);
        Assert.True(policy.ShouldBlockStat);
        Assert.True(policy.BlockAchievementsAndLeaderboards);

        policy.SetAllowAchievements(false);
        Assert.True(policy.BlockAchievements);
        Assert.True(policy.BlockLeaderboardsAndStats);
        Assert.True(policy.ShouldBlockAchievement);
    }

    [Fact]
    public void DisableAfterTaint_StaysIsolatedUntilRestart()
    {
        var policy = new CompliancePolicyCore();
        policy.Enable(false, false);
        policy.NotifyRunStarted();
        Assert.False(policy.Disable());
        Assert.True(policy.IsIsolationEnabled);
        Assert.True(policy.IsStickyUntilRestart);

        var fresh = new CompliancePolicyCore();
        fresh.Enable(false, false);
        Assert.True(fresh.Disable());
        Assert.False(fresh.IsIsolationEnabled);
        Assert.True(fresh.BlockAchievements);
        Assert.True(fresh.BlockLeaderboardsAndStats);
        Assert.False(fresh.AllowAchievementsInCoop);
        Assert.False(fresh.ForceAllUnlocked);
    }

    [Fact]
    public void ForceAllUnlocked_DefaultsFalseAndCanToggle()
    {
        var policy = new CompliancePolicyCore();
        policy.Enable(forceAllUnlocked: false, allowAchievements: false);
        Assert.False(policy.ForceAllUnlocked);
        policy.SetForceAllUnlocked(true);
        Assert.True(policy.ForceAllUnlocked);
        policy.SetForceAllUnlocked(false);
        Assert.False(policy.ForceAllUnlocked);
    }
}

public class Phase5IsolatedSaveSeedTests
{
    private static string MakeTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ditd_phase5_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void SeedsFromOriginalPath_ReadOnlyAndIdempotent()
    {
        string dir = MakeTempDir();
        try
        {
            string original = Path.Combine(dir, "SaveData_RELEASE.bytes");
            string isolated = Path.Combine(dir, "SaveData_COOP_slot1.bytes");
            byte[] vanilla = { 1, 2, 3, 4, 5 };
            File.WriteAllBytes(original, vanilla);

            IsolatedSaveSeedOutcome first = IsolatedSaveSeedCore.SeedIfMissing(original, isolated);
            Assert.True(first.Seeded);
            Assert.Equal(original, first.SourcePath);
            Assert.Equal(isolated, first.TargetPath);
            Assert.Equal(string.Empty, first.Error);
            Assert.True(vanilla.SequenceEqual(File.ReadAllBytes(isolated)));
            Assert.True(vanilla.SequenceEqual(File.ReadAllBytes(original)));
            Assert.False(File.Exists(isolated + ".seed.tmp"));

            // 隔离档已存在时不再覆盖，保证幂等
            byte[] coopProgress = { 9, 9 };
            File.WriteAllBytes(isolated, coopProgress);
            IsolatedSaveSeedOutcome second = IsolatedSaveSeedCore.SeedIfMissing(original, isolated);
            Assert.False(second.Seeded);
            Assert.True(coopProgress.SequenceEqual(File.ReadAllBytes(isolated)));
            Assert.True(vanilla.SequenceEqual(File.ReadAllBytes(original)));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SeedsFromFallbackReleaseFile_WhenOriginalPathMissing()
    {
        string dir = MakeTempDir();
        try
        {
            string fallback = Path.Combine(dir, "SaveData_RELEASE.bytes");
            string isolated = Path.Combine(dir, "SaveData_COOP_slot1.bytes");
            byte[] vanilla = { 7, 8, 9 };
            File.WriteAllBytes(fallback, vanilla);

            IsolatedSaveSeedOutcome outcome = IsolatedSaveSeedCore.SeedIfMissing(Path.Combine(dir, "missing.bytes"), isolated);
            Assert.True(outcome.Seeded);
            Assert.Equal(fallback, outcome.SourcePath);
            Assert.True(vanilla.SequenceEqual(File.ReadAllBytes(isolated)));
            Assert.True(vanilla.SequenceEqual(File.ReadAllBytes(fallback)));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SeedsFromSlotSpecificReleaseFile()
    {
        string dir = MakeTempDir();
        try
        {
            string fallback = Path.Combine(dir, "SaveData_RELEASE_slot1.bytes");
            string isolated = Path.Combine(dir, "SaveData_COOP_slot1.bytes");
            byte[] vanilla = { 10, 11 };
            File.WriteAllBytes(fallback, vanilla);
            IsolatedSaveSeedOutcome outcome = IsolatedSaveSeedCore.SeedIfMissing(string.Empty, isolated);
            Assert.True(outcome.Seeded);
            Assert.Equal(fallback, outcome.SourcePath);
            Assert.True(vanilla.SequenceEqual(File.ReadAllBytes(isolated)));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void MissingSource_ReturnsNotSeededAndLeavesTargetAbsent()
    {
        string dir = MakeTempDir();
        try
        {
            string isolated = Path.Combine(dir, "SaveData_COOP_slot1.bytes");
            IsolatedSaveSeedOutcome outcome = IsolatedSaveSeedCore.SeedIfMissing(Path.Combine(dir, "nope.bytes"), isolated);
            Assert.False(outcome.Seeded);
            Assert.Equal(string.Empty, outcome.Error);
            Assert.False(File.Exists(isolated));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ParseSlot_ReadsIsolatedFileName()
    {
        Assert.Equal(1, IsolatedSaveSeedCore.ParseSlotFromIsolatedPath("/x/SaveData_COOP_slot1.bytes"));
        Assert.Equal(0, IsolatedSaveSeedCore.ParseSlotFromIsolatedPath("/x/SaveData_RELEASE.bytes"));
    }
}

public class Phase5OverlayGeometryTests
{
    // 1920x1080 默认 1.5x：虚拟面板 x=852..1272、y=38..638（屏幕坐标 y 从下往上 442..1042）
    [Fact]
    public void ScaledPanel_HitTest_MatchesVirtualRect()
    {
        // 虚拟面板左边缘内侧（换算回屏幕坐标）：旧未缩放判定会漏掉这里
        Assert.True(CoopOverlayGeometry.IsOverPanel(1920f, 1080f, 1.5f, 1280f, 1080f - 60f, true));
        // 虚拟面板右侧区域仍命中
        Assert.True(CoopOverlayGeometry.IsOverPanel(1920f, 1080f, 1.5f, 1900f, 1080f - 700f, true));
        // 面板左侧战场区域不命中
        Assert.False(CoopOverlayGeometry.IsOverPanel(1920f, 1080f, 1.5f, 1200f, 1080f - 300f, true));
        // 面板下方区域不命中（虚拟 y 超过 638）
        Assert.False(CoopOverlayGeometry.IsOverPanel(1920f, 1080f, 1.5f, 1600f, 60f, true));
        // 未展开不命中
        Assert.False(CoopOverlayGeometry.IsOverPanel(1920f, 1080f, 1.5f, 1600f, 1080f - 300f, false));
    }

    [Fact]
    public void ScaleOne_Panel_MatchesLegacyUnscaledRect()
    {
        Assert.True(CoopOverlayGeometry.IsOverPanel(1920f, 1080f, 1f, 1600f, 1080f - 300f, true));
        Assert.False(CoopOverlayGeometry.IsOverPanel(1920f, 1080f, 1f, 1480f, 1080f - 300f, true));
    }

    [Fact]
    public void SmallScreen_PanelHeightClampsToViewport()
    {
        // 1280x720 缩放 1.75x：虚拟高度 411.4，面板高度被裁到 363.4（虚拟 y 38..401.4）
        Assert.True(CoopOverlayGeometry.IsOverPanel(1280f, 720f, 1.75f, 1200f, 720f - 100f, true));
        Assert.False(CoopOverlayGeometry.IsOverPanel(1280f, 720f, 1.75f, 1200f, 5f, true));
    }
}
