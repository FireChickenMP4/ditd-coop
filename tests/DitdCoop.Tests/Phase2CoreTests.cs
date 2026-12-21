using System;
using System.Collections.Generic;
using DitdCoop.Core;
using DitdCoop.Protocol;

namespace DitdCoop.Tests;

public class Phase2ProtocolCompatibilityTests
{
    [Fact]
    public void LegacyPayloadsWithoutPhase2Fields_DeserializeWithDefaults()
    {
        string enemyJson =
            "{\"Index\":0,\"Name\":\"Fly\",\"BaseMaxHp\":8,\"ScaledMaxHp\":17,\"CurrentHp\":17,\"CurrentBlock\":0,\"IsDead\":false}";
        EnemyStateDto enemy = EnvelopeCodec.DecodePayload<EnemyStateDto>(enemyJson);
        Assert.Null(enemy.Modifiers);
        Assert.False(enemy.IsSummon);

        string intentJson =
            "{\"BattleId\":1,\"TurnNumber\":1,\"SourcePlayerId\":1,\"EnemyIndex\":0,\"EffectKind\":0,\"Amount\":5,\"IgnoreBlock\":false,\"ForceKill\":false}";
        CombatEffectIntentMessage intent = EnvelopeCodec.DecodePayload<CombatEffectIntentMessage>(intentJson);
        Assert.Equal(0, intent.ModifierType);
        Assert.Equal(0, intent.ModifierTurns);

        string releaseJson =
            "{\"BattleId\":1,\"TurnNumber\":1,\"Phase\":0,\"NextTurnNumber\":1,\"Enemies\":[],\"StateHash\":\"abc\"}";
        TurnBarrierReleaseMessage release = EnvelopeCodec.DecodePayload<TurnBarrierReleaseMessage>(releaseJson);
        Assert.Equal(0L, release.Revision);
    }

    [Fact]
    public void Phase2Messages_RoundTripThroughJson()
    {
        var enemies = new List<EnemyStateDto>
        {
            new(0, "Imp", 4, 9, 9, 2, false, new List<ModifierStateDto> { new(3, 2, 4) }, true),
        };
        var grant = new EnemyPhaseTurnGrantMessage(7, 1, "AfterPlayer", 2, enemies, 5, "0123456789abcdef");
        EnemyPhaseTurnGrantMessage decoded =
            EnvelopeCodec.DecodePayload<EnemyPhaseTurnGrantMessage>(EnvelopeCodec.EncodePayload(grant));

        Assert.Equal(grant.BattleId, decoded.BattleId);
        Assert.Equal(grant.ActiveDefenderPlayerId, decoded.ActiveDefenderPlayerId);
        Assert.Equal(grant.Revision, decoded.Revision);
        Assert.Equal(1, decoded.Enemies.Count);
        Assert.True(decoded.Enemies[0].IsSummon);
        Assert.Equal(1, decoded.Enemies[0].Modifiers!.Count);
        Assert.Equal(3, decoded.Enemies[0].Modifiers![0].ModifierType);
    }
}

public class Phase2EnemyLedgerTests
{
    private static CombatEffectIntentMessage Intent(
        CombatEffectKind kind,
        int amount,
        int enemyIndex = 0,
        int modifierType = 0,
        int modifierTurns = 0,
        int battleId = 1) =>
        new(battleId, 1, 1, enemyIndex, kind, amount, false, false, modifierType, modifierTurns);

    [Fact]
    public void ForceKill_RepeatedOnDeadTarget_DoesNotKillNextAliveEnemy()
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

        EnemyStateDeltaMessage first = ledger.ApplyIntent(Intent(CombatEffectKind.ForceKill, 0, enemyIndex: 0));
        Assert.True(first.Enemies[0].IsDead);
        Assert.False(first.Enemies[1].IsDead);
        long revisionAfterFirst = first.Revision;

        // 同一目标重复上报处决必须幂等返回当前快照，绝不能顺延误杀 B
        EnemyStateDeltaMessage repeated = ledger.ApplyIntent(Intent(CombatEffectKind.ForceKill, 0, enemyIndex: 0));
        Assert.True(repeated.Enemies[0].IsDead);
        Assert.False(repeated.Enemies[1].IsDead);
        Assert.Equal(7, repeated.Enemies[1].CurrentHp);
        Assert.Equal(revisionAfterFirst, repeated.Revision);
        Assert.Equal(first.StateHash, repeated.StateHash);
    }

    [Fact]
    public void Damage_TargetingDeadEnemy_StillRedirectsToNextAliveEnemy()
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

        ledger.ApplyIntent(Intent(CombatEffectKind.ForceKill, 0, enemyIndex: 0));
        EnemyStateDeltaMessage delta = ledger.ApplyIntent(Intent(CombatEffectKind.Damage, 7, enemyIndex: 0));

        Assert.True(delta.Enemies[0].IsDead);
        Assert.True(delta.Enemies[1].IsDead);
        Assert.Equal(0, delta.Enemies[1].CurrentHp);
        Assert.True(delta.AllEnemiesDefeated);
    }

    [Fact]
    public void BlockDelta_AddsAndClampsAtZero()
    {
        var ledger = new EnemyLedger();
        ledger.InitializeBattle(1, new[] { new BaseEnemyInit(0, "A", 8, 3) }, 2);

        EnemyStateDeltaMessage added = ledger.ApplyIntent(Intent(CombatEffectKind.BlockDelta, 5));
        Assert.Equal(8, added.Enemies[0].CurrentBlock);

        EnemyStateDeltaMessage reduced = ledger.ApplyIntent(Intent(CombatEffectKind.BlockDelta, -3));
        Assert.Equal(5, reduced.Enemies[0].CurrentBlock);

        EnemyStateDeltaMessage clamped = ledger.ApplyIntent(Intent(CombatEffectKind.BlockDelta, -99));
        Assert.Equal(0, clamped.Enemies[0].CurrentBlock);
    }

    [Fact]
    public void AddModifier_StacksValue_KeepsLargerTurns_AndRemovesWhenNonPositive()
    {
        var ledger = new EnemyLedger();
        ledger.InitializeBattle(1, new[] { new BaseEnemyInit(0, "A", 8) }, 2);

        EnemyStateDeltaMessage added = ledger.ApplyIntent(
            Intent(CombatEffectKind.AddModifier, 2, modifierType: 5, modifierTurns: 2));
        Assert.Equal(1, added.Enemies[0].Modifiers!.Count);
        Assert.Equal(5, added.Enemies[0].Modifiers![0].ModifierType);
        Assert.Equal(2, added.Enemies[0].Modifiers![0].Value);
        Assert.Equal(2, added.Enemies[0].Modifiers![0].TurnsLeft);

        EnemyStateDeltaMessage stacked = ledger.ApplyIntent(
            Intent(CombatEffectKind.AddModifier, 3, modifierType: 5, modifierTurns: 1));
        Assert.Equal(1, stacked.Enemies[0].Modifiers!.Count);
        Assert.Equal(5, stacked.Enemies[0].Modifiers![0].Value);
        Assert.Equal(2, stacked.Enemies[0].Modifiers![0].TurnsLeft);

        EnemyStateDeltaMessage removed = ledger.ApplyIntent(
            Intent(CombatEffectKind.AddModifier, -10, modifierType: 5, modifierTurns: 9));
        Assert.Equal(0, removed.Enemies[0].Modifiers!.Count);
    }

    [Fact]
    public void RemoveModifier_ReducesLayers_ZeroOrNonPositiveAmountRemovesEntry()
    {
        var ledger = new EnemyLedger();
        ledger.InitializeBattle(1, new[] { new BaseEnemyInit(0, "A", 8) }, 2);
        ledger.ApplyIntent(Intent(CombatEffectKind.AddModifier, 5, modifierType: 2, modifierTurns: 3));

        EnemyStateDeltaMessage partial = ledger.ApplyIntent(
            Intent(CombatEffectKind.RemoveModifier, 2, modifierType: 2));
        Assert.Equal(1, partial.Enemies[0].Modifiers!.Count);
        Assert.Equal(3, partial.Enemies[0].Modifiers![0].Value);
        Assert.Equal(3, partial.Enemies[0].Modifiers![0].TurnsLeft);

        EnemyStateDeltaMessage zeroAmount = ledger.ApplyIntent(
            Intent(CombatEffectKind.RemoveModifier, 0, modifierType: 2));
        Assert.Equal(0, zeroAmount.Enemies[0].Modifiers!.Count);

        ledger.ApplyIntent(Intent(CombatEffectKind.AddModifier, 4, modifierType: 2, modifierTurns: 2));
        EnemyStateDeltaMessage overRemoved = ledger.ApplyIntent(
            Intent(CombatEffectKind.RemoveModifier, 10, modifierType: 2));
        Assert.Equal(0, overRemoved.Enemies[0].Modifiers!.Count);
    }

    [Fact]
    public void SummonEnemy_ScalesByPlayerCount_AndAssignsMonotonicLogicalIndex()
    {
        var ledger = new EnemyLedger();
        ledger.InitializeBattle(7, new[] { new BaseEnemyInit(5, "Boss", 10) }, 2);

        var (first, firstDelta) = ledger.SummonEnemy(7, "Imp", 4, 2, playerCount: 2);
        Assert.Equal(6, first.Index);
        Assert.Equal(9, first.ScaledMaxHp);
        Assert.Equal(9, first.CurrentHp);
        Assert.Equal(2, first.CurrentBlock);
        Assert.True(first.IsSummon);
        Assert.Equal(2L, firstDelta.Revision);
        Assert.Equal(2, firstDelta.Enemies.Count);

        var (second, secondDelta) = ledger.SummonEnemy(7, "Imp2", 4, 0, playerCount: 3);
        Assert.Equal(7, second.Index);
        Assert.Equal(13, second.ScaledMaxHp);
        Assert.Equal(3L, secondDelta.Revision);
        Assert.Equal(3, secondDelta.Enemies.Count);

        Assert.Throws<InvalidOperationException>(() => ledger.SummonEnemy(99, "Bad", 4, 0, 2));
    }

    [Fact]
    public void InitializeBattle_CarriesBaseEnemyModifiers()
    {
        var ledger = new EnemyLedger();
        var (_, delta) = ledger.InitializeBattle(
            1,
            new[]
            {
                new BaseEnemyInit(
                    0,
                    "A",
                    8,
                    0,
                    new[] { new ModifierStateDto(3, 2, 4) }),
            },
            2);

        Assert.Equal(1, delta.Enemies[0].Modifiers!.Count);
        Assert.Equal(3, delta.Enemies[0].Modifiers![0].ModifierType);
        Assert.Equal(2, delta.Enemies[0].Modifiers![0].Value);
        Assert.Equal(4, delta.Enemies[0].Modifiers![0].TurnsLeft);
    }

    [Fact]
    public void ComputeCanonicalStateHash_IsOrderIndependent_AndSensitiveToModifiers()
    {
        EnemyStateDto Make(int index, List<ModifierStateDto> modifiers) =>
            new(index, $"E{index}", 10, 21, 21, 0, false, modifiers, false);

        var modifiersA = new List<ModifierStateDto>
        {
            new(2, 1, 2),
            new(1, 3, 4),
        };
        var modifiersB = new List<ModifierStateDto>
        {
            new(1, 3, 4),
            new(2, 1, 2),
        };

        var enemiesA = new List<EnemyStateDto> { Make(1, modifiersA), Make(0, new List<ModifierStateDto>()) };
        var enemiesB = new List<EnemyStateDto> { Make(0, new List<ModifierStateDto>()), Make(1, modifiersB) };

        string hashA = EnemyLedger.ComputeCanonicalStateHash(7, enemiesA);
        string hashB = EnemyLedger.ComputeCanonicalStateHash(7, enemiesB);
        Assert.Equal(16, hashA.Length);
        Assert.Equal(hashA, hashB);

        var changedModifiers = new List<ModifierStateDto>
        {
            new(1, 3, 5),
            new(2, 1, 2),
        };
        var enemiesChanged = new List<EnemyStateDto> { Make(0, new List<ModifierStateDto>()), Make(1, changedModifiers) };
        Assert.True(EnemyLedger.ComputeCanonicalStateHash(7, enemiesChanged) != hashA);

        // 非正层数 Modifier 不参与 Hash，等价于该 Modifier 不存在
        var enemiesNonPositive = new List<EnemyStateDto>
        {
            Make(1, new List<ModifierStateDto> { new(1, 3, 4), new(2, 0, 2) }),
            Make(0, new List<ModifierStateDto>()),
        };
        var enemiesAbsent = new List<EnemyStateDto>
        {
            Make(1, new List<ModifierStateDto> { new(1, 3, 4) }),
            Make(0, new List<ModifierStateDto>()),
        };
        Assert.Equal(
            EnemyLedger.ComputeCanonicalStateHash(7, enemiesAbsent),
            EnemyLedger.ComputeCanonicalStateHash(7, enemiesNonPositive));
    }

    [Fact]
    public void SetModifier_SetsAbsoluteLayers_WithoutDoublingAcrossRapidStacking()
    {
        var ledger = new EnemyLedger();
        ledger.InitializeBattle(1, new[] { new BaseEnemyInit(0, "A", 8) }, 2);

        EnemyStateDeltaMessage first = ledger.ApplyIntent(
            Intent(CombatEffectKind.SetModifier, 1, modifierType: 21, modifierTurns: 3));
        Assert.Equal(1, first.Enemies[0].Modifiers![0].Value);

        EnemyStateDeltaMessage second = ledger.ApplyIntent(
            Intent(CombatEffectKind.SetModifier, 2, modifierType: 21, modifierTurns: 3));
        Assert.Equal(1, second.Enemies[0].Modifiers!.Count);
        Assert.Equal(2, second.Enemies[0].Modifiers![0].Value);

        EnemyStateDeltaMessage third = ledger.ApplyIntent(
            Intent(CombatEffectKind.SetModifier, 3, modifierType: 21, modifierTurns: 3));
        Assert.Equal(3, third.Enemies[0].Modifiers![0].Value);

        EnemyStateDeltaMessage cleared = ledger.ApplyIntent(
            Intent(CombatEffectKind.SetModifier, 0, modifierType: 21, modifierTurns: 0));
        Assert.Equal(0, cleared.Enemies[0].Modifiers!.Count);
    }

    [Fact]
    public void NoOpOperations_DoNotIncrementRevision_WhileAddAndSetDo()
    {
        var ledger = new EnemyLedger();
        ledger.InitializeBattle(1, new[] { new BaseEnemyInit(0, "A", 8, 6) }, 2);
        long baseline = ledger.Revision;

        EnemyStateDeltaMessage sameBlock = ledger.ApplyIntent(Intent(CombatEffectKind.SetBlock, 6));
        Assert.Equal(baseline, sameBlock.Revision);

        EnemyStateDeltaMessage absentRemove = ledger.ApplyIntent(
            Intent(CombatEffectKind.RemoveModifier, 0, modifierType: 77));
        Assert.Equal(baseline, absentRemove.Revision);

        EnemyStateDeltaMessage absentSetZero = ledger.ApplyIntent(
            Intent(CombatEffectKind.SetModifier, 0, modifierType: 77));
        Assert.Equal(baseline, absentSetZero.Revision);

        EnemyStateDeltaMessage fullHeal = ledger.ApplyIntent(Intent(CombatEffectKind.Heal, 5));
        Assert.Equal(baseline, fullHeal.Revision);

        EnemyStateDeltaMessage added = ledger.ApplyIntent(
            Intent(CombatEffectKind.AddModifier, 1, modifierType: 7, modifierTurns: 2));
        Assert.Equal(baseline + 1, added.Revision);

        EnemyStateDeltaMessage setSame = ledger.ApplyIntent(
            Intent(CombatEffectKind.SetModifier, 1, modifierType: 7, modifierTurns: 2));
        Assert.Equal(baseline + 1, setSame.Revision);

        EnemyStateDeltaMessage removed = ledger.ApplyIntent(
            Intent(CombatEffectKind.RemoveModifier, 0, modifierType: 7));
        Assert.Equal(baseline + 2, removed.Revision);

        EnemyStateDeltaMessage removedAgain = ledger.ApplyIntent(
            Intent(CombatEffectKind.RemoveModifier, 0, modifierType: 7));
        Assert.Equal(baseline + 2, removedAgain.Revision);
    }

    [Fact]
    public void Snapshots_DeepCopyModifierLists_SoCallerMutationCannotCorruptLedger()
    {
        var ledger = new EnemyLedger();
        ledger.InitializeBattle(
            1,
            new[] { new BaseEnemyInit(0, "A", 8, 0, new[] { new ModifierStateDto(3, 2, 4) }) },
            2);

        EnemyStateDeltaMessage snapshot = ledger.CreateSnapshot();
        snapshot.Enemies[0].Modifiers!.Add(new ModifierStateDto(99, 1, 1));
        snapshot.Enemies[0].Modifiers![0] = new ModifierStateDto(99, 9, 9);

        IReadOnlyList<EnemyStateDto> enemies = ledger.Enemies;
        Assert.Equal(1, enemies[0].Modifiers!.Count);
        Assert.Equal(3, enemies[0].Modifiers![0].ModifierType);
        Assert.Equal(2, enemies[0].Modifiers![0].Value);
        enemies[0].Modifiers!.Clear();

        EnemyStateDeltaMessage fresh = ledger.CreateSnapshot();
        Assert.Equal(1, fresh.Enemies[0].Modifiers!.Count);
        Assert.Equal(3, fresh.Enemies[0].Modifiers![0].ModifierType);
        Assert.Equal(2, fresh.Enemies[0].Modifiers![0].Value);
        Assert.Equal(4, fresh.Enemies[0].Modifiers![0].TurnsLeft);
    }
}

public class Phase2EnemyPhaseCoordinatorTests
{
    [Fact]
    public void TwoPlayers_WaitForAllReady_ThenGrantInOrderAndComplete()
    {
        var coordinator = new EnemyPhaseCoordinator();
        EnemyPhaseStep begin = coordinator.Begin(1, 1, "BeforePlayer", new[] { 1, 2 });
        Assert.True(begin.Completed == false);
        Assert.Equal(0, begin.ActiveDefenderPlayerId);

        EnemyPhaseStep readyOne = coordinator.MarkReady(1);
        Assert.False(readyOne.GrantIssued);
        Assert.Equal(0, readyOne.ActiveDefenderPlayerId);

        EnemyPhaseStep readyBoth = coordinator.MarkReady(2);
        Assert.True(readyBoth.GrantIssued);
        Assert.Equal(1, readyBoth.ActiveDefenderPlayerId);

        EnemyPhaseStep wrongDone = coordinator.MarkTurnDone(2);
        Assert.False(wrongDone.GrantIssued);
        Assert.False(wrongDone.Completed);
        Assert.Equal(1, coordinator.ActiveDefenderPlayerId);

        EnemyPhaseStep second = coordinator.MarkTurnDone(1);
        Assert.True(second.GrantIssued);
        Assert.Equal(2, second.ActiveDefenderPlayerId);

        EnemyPhaseStep completed = coordinator.MarkTurnDone(2);
        Assert.True(completed.Completed);
        Assert.Equal(0, completed.ActiveDefenderPlayerId);
        Assert.True(coordinator.Completed);
    }

    [Fact]
    public void SinglePlayer_IsGrantedImmediatelyOnBegin()
    {
        var coordinator = new EnemyPhaseCoordinator();
        EnemyPhaseStep step = coordinator.Begin(1, 1, "AfterPlayer", new[] { 1 });

        Assert.True(step.GrantIssued);
        Assert.False(step.Completed);
        Assert.Equal(1, step.ActiveDefenderPlayerId);
        Assert.Equal(1, coordinator.ActiveDefenderPlayerId);
    }

    [Fact]
    public void DownedCurrentDefender_AdvancesToNextAliveDefender()
    {
        var coordinator = new EnemyPhaseCoordinator(1, 1, "BeforePlayer", new[] { 1, 2 });
        coordinator.MarkReady(1);
        coordinator.MarkReady(2);

        EnemyPhaseStep step = coordinator.MarkPlayerDowned(1);
        Assert.True(step.GrantIssued);
        Assert.Equal(2, step.ActiveDefenderPlayerId);
    }

    [Fact]
    public void DownedWaitingPlayer_RemainingPlayerAutoGranted()
    {
        var coordinator = new EnemyPhaseCoordinator(1, 1, "BeforePlayer", new[] { 1, 2 });
        coordinator.MarkReady(1);

        EnemyPhaseStep step = coordinator.MarkPlayerDowned(2);
        Assert.True(step.GrantIssued);
        Assert.Equal(1, step.ActiveDefenderPlayerId);
    }

    [Fact]
    public void AllDownedOrAllEnemiesDefeated_CompletesPhase()
    {
        var coordinator = new EnemyPhaseCoordinator(1, 1, "BeforePlayer", new[] { 1, 2 });
        coordinator.MarkPlayerDowned(1);
        EnemyPhaseStep completed = coordinator.MarkPlayerDowned(2);
        Assert.True(completed.Completed);
        Assert.Equal(0, coordinator.ActiveDefenderPlayerId);

        var coordinator2 = new EnemyPhaseCoordinator(1, 1, "BeforePlayer", new[] { 1, 2 });
        coordinator2.MarkReady(1);
        coordinator2.MarkReady(2);
        EnemyPhaseStep finished = coordinator2.CompleteByAllEnemiesDefeated();
        Assert.True(finished.Completed);
        Assert.Equal(0, coordinator2.ActiveDefenderPlayerId);
        Assert.False(finished.GrantIssued);
    }
}
