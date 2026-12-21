using System.Collections.Generic;
using DitdCoop.Core;
using DitdCoop.Protocol;

namespace DitdCoop.Tests;

public class HealthRulesTests
{
    [Fact]
    public void FreeReviveHp_IsOne()
    {
        Assert.Equal(1, CoopHealthRules.FreeReviveHp);
    }

    [Fact]
    public void ScaleEnemyMaxHp_TwoAndThreePlayers_AddsOneOverLinearScale()
    {
        Assert.Equal(21, CoopHealthRules.ScaleEnemyMaxHp(10, 2));
        Assert.Equal(31, CoopHealthRules.ScaleEnemyMaxHp(10, 3));
    }

    [Fact]
    public void ScaleEnemyMaxHp_SinglePlayer_KeepsOriginalHp()
    {
        Assert.Equal(10, CoopHealthRules.ScaleEnemyMaxHp(10, 1));
        Assert.Equal(10, CoopHealthRules.ScaleEnemyMaxHp(10, 0));
        Assert.Equal(10, CoopHealthRules.ScaleEnemyMaxHp(10, -2));
    }

    [Fact]
    public void ScaleEnemyMaxHp_Overflow_ClampedToIntMax()
    {
        Assert.Equal(int.MaxValue, CoopHealthRules.ScaleEnemyMaxHp(int.MaxValue, 2));
        Assert.Equal(int.MaxValue, CoopHealthRules.ScaleEnemyMaxHp(2_000_000_000, 2));
    }

    [Fact]
    public void ScaleEnemyMaxHp_NonPositiveBaseHp_Unchanged()
    {
        Assert.Equal(0, CoopHealthRules.ScaleEnemyMaxHp(0, 2));
        Assert.Equal(-3, CoopHealthRules.ScaleEnemyMaxHp(-3, 3));
    }

    [Fact]
    public void Donation_IsOneToOneLossless()
    {
        Assert.Equal(10, CoopHealthRules.ComputeVoluntaryDonation(20, 5, 20, 10));
    }

    [Fact]
    public void Donation_DonorMustKeepAtLeastOneHp()
    {
        Assert.Equal(0, CoopHealthRules.ComputeVoluntaryDonation(1, 5, 20, 10));
        Assert.Equal(4, CoopHealthRules.ComputeVoluntaryDonation(5, 0, 20, 10));
    }

    [Fact]
    public void Donation_ClampedByRecipientGapAndDonorSurplus()
    {
        // 受赠方只差 5 点，请求 10 点被缺口截断
        Assert.Equal(5, CoopHealthRules.ComputeVoluntaryDonation(20, 15, 20, 10));
        // 捐赠方只剩 4 点可给，同时受赠方缺口 20，被 donorHp-1 截断
        Assert.Equal(4, CoopHealthRules.ComputeVoluntaryDonation(5, 0, 20, 10));
    }

    [Fact]
    public void Donation_FullRecipientOrInvalidAmount_ReturnsZero()
    {
        Assert.Equal(0, CoopHealthRules.ComputeVoluntaryDonation(20, 20, 20, 10));
        Assert.Equal(0, CoopHealthRules.ComputeVoluntaryDonation(20, 5, 20, 0));
        Assert.Equal(0, CoopHealthRules.ComputeVoluntaryDonation(20, 5, 20, -4));
        Assert.Equal(0, CoopHealthRules.ComputeVoluntaryDonation(20, 5, 0, 10));
        Assert.Equal(0, CoopHealthRules.ComputeVoluntaryDonation(20, 5, -20, 10));
    }

    [Fact]
    public void Donation_NegativeRecipientHp_ClampedToZeroBeforeGap()
    {
        // 负血量按 0 计算，缺口不能超过 recipientMaxHp
        Assert.Equal(10, CoopHealthRules.ComputeVoluntaryDonation(20, -5, 20, 10));
        Assert.Equal(10, CoopHealthRules.ComputeVoluntaryDonation(20, int.MinValue, 20, 10));
    }

    [Fact]
    public void PostBattleRevive_DeadPlayerGetsOneHpAliveUnchanged()
    {
        Assert.Equal(1, CoopHealthRules.ComputePostBattleReviveHp(0, 20));
        Assert.Equal(1, CoopHealthRules.ComputePostBattleReviveHp(-8, 20));
        Assert.Equal(7, CoopHealthRules.ComputePostBattleReviveHp(7, 20));
        Assert.Equal(25, CoopHealthRules.ComputePostBattleReviveHp(25, 20));
    }

    [Fact]
    public void PostBattleRevive_NonPositiveMaxHp_ReturnsZero()
    {
        Assert.Equal(0, CoopHealthRules.ComputePostBattleReviveHp(0, 0));
        Assert.Equal(0, CoopHealthRules.ComputePostBattleReviveHp(-1, 0));
        Assert.Equal(0, CoopHealthRules.ComputePostBattleReviveHp(5, -10));
    }
}

public class EnemyTargetPolicyTests
{
    [Fact]
    public void AllPlayersOrderedPolicy_PreservesTwoPlayerOrder()
    {
        var policy = new AllPlayersOrderedPolicy();
        var players = new[] { new PlayerId(1), new PlayerId(2) };

        EnemyAttackPlan plan = policy.BuildTurnPlan(players);

        Assert.True(plan.HitsAllPlayers);
        Assert.Equal(2, plan.OrderedDefenders.Count);
        Assert.Equal(new PlayerId(1), plan.OrderedDefenders[0]);
        Assert.Equal(new PlayerId(2), plan.OrderedDefenders[1]);
    }

    [Fact]
    public void AllPlayersOrderedPolicy_PreservesThreePlayerOrder()
    {
        var policy = new AllPlayersOrderedPolicy();
        var players = new List<PlayerId> { new(3), new(1), new(2) };

        EnemyAttackPlan plan = policy.BuildTurnPlan(players);

        Assert.True(plan.HitsAllPlayers);
        Assert.Equal(3, plan.OrderedDefenders.Count);
        Assert.Equal(new PlayerId(3), plan.OrderedDefenders[0]);
        Assert.Equal(new PlayerId(1), plan.OrderedDefenders[1]);
        Assert.Equal(new PlayerId(2), plan.OrderedDefenders[2]);
        Assert.Equal(AllPlayersOrderedPolicy.DefaultPolicyId, policy.PolicyId);
    }
}
