using System;
using System.Collections.Generic;
using DitdCoop.Core;
using DitdCoop.Protocol;

namespace DitdCoop.Tests;

public class EnemyLedgerTests
{
    private static CombatEffectIntentMessage Intent(
        CombatEffectKind kind,
        int amount,
        int battleId = 1,
        int turn = 1,
        int sourcePlayerId = 1,
        int enemyIndex = 0,
        bool ignoreBlock = false,
        bool forceKill = false) =>
        new(battleId, turn, sourcePlayerId, enemyIndex, kind, amount, ignoreBlock, forceKill);

    [Fact]
    public void InitializeBattle_TwoPlayers_ScalesEightToSeventeen()
    {
        var ledger = new EnemyLedger();
        var (battleInit, initialDelta) = ledger.InitializeBattle(
            10,
            new[] { new BaseEnemyInit(0, "Fly", 8) },
            2);

        Assert.Equal(10, battleInit.BattleId);
        Assert.Equal(1, battleInit.TurnNumber);
        Assert.Equal(1, battleInit.Enemies.Count);
        Assert.Equal(8, battleInit.Enemies[0].BaseMaxHp);
        Assert.Equal(17, battleInit.Enemies[0].ScaledMaxHp);
        Assert.Equal(17, battleInit.Enemies[0].CurrentHp);

        Assert.Equal(10, initialDelta.BattleId);
        Assert.Equal(1L, initialDelta.Revision);
        Assert.Equal(1, initialDelta.Enemies.Count);
        Assert.Equal(17, initialDelta.Enemies[0].CurrentHp);
        Assert.False(initialDelta.AllEnemiesDefeated);
        Assert.Equal(16, initialDelta.StateHash.Length);
        Assert.Equal(initialDelta.StateHash.ToLowerInvariant(), initialDelta.StateHash);

        Assert.Equal(17, ledger.Enemies[0].ScaledMaxHp);
        Assert.Equal(10, ledger.CurrentBattleId);
        Assert.False(ledger.AreAllEnemiesDefeated);
    }

    [Fact]
    public void Damage_ConsumesBlockBeforeHp()
    {
        var ledger = new EnemyLedger();
        ledger.InitializeBattle(1, new[] { new BaseEnemyInit(0, "Fly", 8, CurrentBlock: 3) }, 2);

        EnemyStateDeltaMessage delta = ledger.ApplyIntent(Intent(CombatEffectKind.Damage, 5));

        Assert.Equal(0, delta.Enemies[0].CurrentBlock);
        Assert.Equal(15, delta.Enemies[0].CurrentHp);
        Assert.False(delta.Enemies[0].IsDead);
        Assert.Equal(2L, delta.Revision);
    }

    [Fact]
    public void Damage_IgnoreBlock_BypassesBlockWithoutConsumingIt()
    {
        var ledger = new EnemyLedger();
        ledger.InitializeBattle(1, new[] { new BaseEnemyInit(0, "Fly", 8, CurrentBlock: 3) }, 2);

        EnemyStateDeltaMessage delta = ledger.ApplyIntent(Intent(CombatEffectKind.Damage, 5, ignoreBlock: true));

        Assert.Equal(3, delta.Enemies[0].CurrentBlock);
        Assert.Equal(12, delta.Enemies[0].CurrentHp);
    }

    [Fact]
    public void Damage_DeadOrOutOfRangeTarget_RedirectsToFirstAliveEnemy()
    {
        var ledger = new EnemyLedger();
        ledger.InitializeBattle(
            1,
            new[]
            {
                new BaseEnemyInit(0, "A", 2), // 双人缩放后 5 HP
                new BaseEnemyInit(1, "B", 3), // 双人缩放后 7 HP
            },
            2);

        // 先击杀 0 号敌人
        EnemyStateDeltaMessage afterKill = ledger.ApplyIntent(Intent(CombatEffectKind.ForceKill, 0, enemyIndex: 0));
        Assert.True(afterKill.Enemies[0].IsDead);
        Assert.Equal(0, afterKill.Enemies[0].CurrentHp);
        Assert.False(afterKill.Enemies[1].IsDead);

        // 再对已死 0 号敌人输出 7 点伤害，应顺延并击杀 1 号存活敌人
        EnemyStateDeltaMessage afterRedirect = ledger.ApplyIntent(Intent(CombatEffectKind.Damage, 7, enemyIndex: 0));
        Assert.True(afterRedirect.Enemies[0].IsDead);
        Assert.True(afterRedirect.Enemies[1].IsDead);
        Assert.Equal(0, afterRedirect.Enemies[1].CurrentHp);
        Assert.True(afterRedirect.AllEnemiesDefeated);

        // 越界索引同样顺延到首个存活目标
        var ledger2 = new EnemyLedger();
        ledger2.InitializeBattle(1, new[] { new BaseEnemyInit(0, "A", 2) }, 2);
        EnemyStateDeltaMessage outOfRange = ledger2.ApplyIntent(Intent(CombatEffectKind.Damage, 2, enemyIndex: 99));
        Assert.Equal(3, outOfRange.Enemies[0].CurrentHp);
    }

    [Fact]
    public void Damage_ResolvesTargetByEnemyIndexField_NotListPosition()
    {
        var ledger = new EnemyLedger();
        ledger.InitializeBattle(
            1,
            new[]
            {
                new BaseEnemyInit(5, "Five", 2), // 双人缩放 5 HP
                new BaseEnemyInit(9, "Nine", 3), // 双人缩放 7 HP
            },
            2);

        EnemyStateDeltaMessage delta = ledger.ApplyIntent(Intent(CombatEffectKind.Damage, 2, enemyIndex: 9));

        Assert.Equal(5, delta.Enemies[0].CurrentHp);
        Assert.Equal(5, delta.Enemies[1].CurrentHp);
    }

    [Fact]
    public void ForceKill_MarksTargetDead_AndAllEnemiesDefeatedWhenEveryEnemyDead()
    {
        var ledger = new EnemyLedger();
        ledger.InitializeBattle(
            1,
            new[]
            {
                new BaseEnemyInit(0, "A", 2),
                new BaseEnemyInit(1, "B", 3),
            },
            2);

        EnemyStateDeltaMessage first = ledger.ApplyIntent(Intent(CombatEffectKind.ForceKill, 0, enemyIndex: 1));
        Assert.False(first.Enemies[0].IsDead);
        Assert.True(first.Enemies[1].IsDead);
        Assert.Equal(0, first.Enemies[1].CurrentHp);
        Assert.False(first.AllEnemiesDefeated);

        EnemyStateDeltaMessage second = ledger.ApplyIntent(Intent(CombatEffectKind.ForceKill, 0, enemyIndex: 0));
        Assert.True(second.Enemies[0].IsDead);
        Assert.True(second.AllEnemiesDefeated);
        Assert.True(ledger.AreAllEnemiesDefeated);
    }

    [Fact]
    public void Heal_ClampsToScaledMaxHp_AndDoesNotReviveDead()
    {
        var ledger = new EnemyLedger();
        ledger.InitializeBattle(1, new[] { new BaseEnemyInit(0, "Fly", 8) }, 2);

        ledger.ApplyIntent(Intent(CombatEffectKind.Damage, 10));
        EnemyStateDeltaMessage healed = ledger.ApplyIntent(Intent(CombatEffectKind.Heal, 100));
        Assert.Equal(17, healed.Enemies[0].CurrentHp);
        Assert.False(healed.Enemies[0].IsDead);

        ledger.ApplyIntent(Intent(CombatEffectKind.ForceKill, 0));
        EnemyStateDeltaMessage dead = ledger.ApplyIntent(Intent(CombatEffectKind.Heal, 10));
        Assert.Equal(0, dead.Enemies[0].CurrentHp);
        Assert.True(dead.Enemies[0].IsDead);
    }

    [Fact]
    public void SetBlock_ClampsNegativeAmountToZero()
    {
        var ledger = new EnemyLedger();
        ledger.InitializeBattle(1, new[] { new BaseEnemyInit(0, "Fly", 8) }, 2);

        EnemyStateDeltaMessage set = ledger.ApplyIntent(Intent(CombatEffectKind.SetBlock, 6));
        Assert.Equal(6, set.Enemies[0].CurrentBlock);

        EnemyStateDeltaMessage cleared = ledger.ApplyIntent(Intent(CombatEffectKind.SetBlock, -9));
        Assert.Equal(0, cleared.Enemies[0].CurrentBlock);
    }

    [Fact]
    public void StateHash_IsDeterministicAcrossInstances_AndChangesWithState()
    {
        var ledgerA = new EnemyLedger();
        var ledgerB = new EnemyLedger();
        BaseEnemyInit[] enemies = { new(0, "Fly", 8), new(1, "Spider", 5) };

        ledgerA.InitializeBattle(7, enemies, 2);
        ledgerB.InitializeBattle(7, enemies, 2);
        Assert.Equal(ledgerA.CreateSnapshot().StateHash, ledgerB.CreateSnapshot().StateHash);

        EnemyStateDeltaMessage deltaA = ledgerA.ApplyIntent(Intent(CombatEffectKind.Damage, 6, battleId: 7));
        EnemyStateDeltaMessage deltaB = ledgerB.ApplyIntent(Intent(CombatEffectKind.Damage, 6, battleId: 7));
        Assert.Equal(deltaA.StateHash, deltaB.StateHash);
        Assert.Equal(16, deltaA.StateHash.Length);
        Assert.Equal(deltaA.StateHash.ToLowerInvariant(), deltaA.StateHash);
        foreach (char c in deltaA.StateHash)
            Assert.True((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'), $"unexpected hash char {c}");

        EnemyStateDeltaMessage different = ledgerA.ApplyIntent(Intent(CombatEffectKind.Damage, 2, battleId: 7));
        Assert.True(different.StateHash != deltaA.StateHash);
    }

    [Fact]
    public void ApplyIntent_WrongBattleOrNoAliveEnemies_IsIgnoredWithoutRevisionBump()
    {
        var ledger = new EnemyLedger();
        ledger.InitializeBattle(1, new[] { new BaseEnemyInit(0, "Fly", 8) }, 2);
        EnemyStateDeltaMessage before = ledger.CreateSnapshot();

        EnemyStateDeltaMessage wrongBattle = ledger.ApplyIntent(Intent(CombatEffectKind.Damage, 5, battleId: 99));
        Assert.Equal(before.Revision, wrongBattle.Revision);
        Assert.Equal(before.StateHash, wrongBattle.StateHash);
        Assert.Equal(17, wrongBattle.Enemies[0].CurrentHp);

        ledger.ApplyIntent(Intent(CombatEffectKind.ForceKill, 0));
        EnemyStateDeltaMessage allDead = ledger.CreateSnapshot();
        Assert.True(allDead.AllEnemiesDefeated);

        EnemyStateDeltaMessage afterAllDead = ledger.ApplyIntent(Intent(CombatEffectKind.Damage, 5));
        Assert.Equal(allDead.Revision, afterAllDead.Revision);
        Assert.Equal(allDead.StateHash, afterAllDead.StateHash);
    }
}

public class TurnBarrierCoordinatorTests
{
    private static readonly PlayerId P1 = new(1);
    private static readonly PlayerId P2 = new(2);

    [Fact]
    public void SinglePlayerReady_DoesNotReleaseUntilAllActiveReady()
    {
        var coordinator = new TurnBarrierCoordinator();
        coordinator.Reset(1, 1, TurnBarrierPhase.SelectReady);

        bool released = coordinator.SetPlayerReady(
            1, 1, TurnBarrierPhase.SelectReady, P1, true, new[] { P1, P2 });

        Assert.False(released);
        Assert.True(coordinator.IsPlayerReady(P1));
        Assert.False(coordinator.IsPlayerReady(P2));
    }

    [Fact]
    public void CancelReady_RemovesPlayerFromReadySet()
    {
        var coordinator = new TurnBarrierCoordinator();
        coordinator.Reset(1, 1, TurnBarrierPhase.SelectReady);
        PlayerId[] players = { P1, P2 };

        coordinator.SetPlayerReady(1, 1, TurnBarrierPhase.SelectReady, P1, true, players);
        coordinator.SetPlayerReady(1, 1, TurnBarrierPhase.SelectReady, P1, false, players);

        Assert.False(coordinator.IsPlayerReady(P1));

        // 取消后必须重新就绪才会放行
        Assert.False(coordinator.SetPlayerReady(1, 1, TurnBarrierPhase.SelectReady, P2, true, players));
        Assert.True(coordinator.SetPlayerReady(1, 1, TurnBarrierPhase.SelectReady, P1, true, players));
    }

    [Fact]
    public void AllReady_ReleasesExactlyOnce_AndIgnoresDuplicates()
    {
        var coordinator = new TurnBarrierCoordinator();
        coordinator.Reset(1, 1, TurnBarrierPhase.SelectReady);
        PlayerId[] players = { P1, P2 };

        Assert.False(coordinator.SetPlayerReady(1, 1, TurnBarrierPhase.SelectReady, P1, true, players));
        Assert.True(coordinator.SetPlayerReady(1, 1, TurnBarrierPhase.SelectReady, P2, true, players));
        Assert.False(coordinator.SetPlayerReady(1, 1, TurnBarrierPhase.SelectReady, P2, true, players));
        Assert.False(coordinator.SetPlayerReady(1, 1, TurnBarrierPhase.SelectReady, P1, true, players));
    }

    [Fact]
    public void StalePhaseMessage_AfterAdvance_IsIgnoredWithoutResettingCurrentBarrier()
    {
        var coordinator = new TurnBarrierCoordinator();
        PlayerId[] players = { P1, P2 };
        coordinator.Reset(1, 1, TurnBarrierPhase.SelectReady);
        Assert.False(coordinator.SetPlayerReady(1, 1, TurnBarrierPhase.SelectReady, P1, true, players));
        Assert.True(coordinator.SetPlayerReady(1, 1, TurnBarrierPhase.SelectReady, P2, true, players));

        coordinator.Reset(1, 1, TurnBarrierPhase.EndTurn);
        Assert.False(coordinator.SetPlayerReady(1, 1, TurnBarrierPhase.SelectReady, P1, true, players));
        Assert.Equal(TurnBarrierPhase.EndTurn, coordinator.CurrentPhase);
        Assert.False(coordinator.IsPlayerReady(P1));

        Assert.False(coordinator.SetPlayerReady(1, 1, TurnBarrierPhase.EndTurn, P1, true, players));
        Assert.True(coordinator.SetPlayerReady(1, 1, TurnBarrierPhase.EndTurn, P2, true, players));
    }

    [Fact]
    public void Reset_EnablesNextBarrierPhase_AndSupportsThreePlayers()
    {
        var coordinator = new TurnBarrierCoordinator();
        PlayerId[] players = { P1, P2, new PlayerId(3) };
        coordinator.Reset(2, 4, TurnBarrierPhase.EndTurn);

        Assert.False(coordinator.SetPlayerReady(2, 4, TurnBarrierPhase.EndTurn, P1, true, players));
        Assert.False(coordinator.SetPlayerReady(2, 4, TurnBarrierPhase.EndTurn, P2, true, players));
        Assert.True(coordinator.SetPlayerReady(2, 4, TurnBarrierPhase.EndTurn, new PlayerId(3), true, players));

        // 下一阶段相同玩家需要重新就绪
        coordinator.Reset(2, 5, TurnBarrierPhase.SelectReady);
        Assert.False(coordinator.IsPlayerReady(P1));
        Assert.False(coordinator.SetPlayerReady(2, 5, TurnBarrierPhase.SelectReady, P1, true, players));
    }
}
