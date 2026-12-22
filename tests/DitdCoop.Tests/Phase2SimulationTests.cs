using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using DitdCoop.Core;
using DitdCoop.Protocol;

namespace DitdCoop.Tests;

public class Phase2SimulationTests
{
    private sealed class SimPair
    {
        public InMemoryTransportPair Transports { get; } = new();
        public CoopSession Host { get; }
        public CoopSession Client { get; }

        public List<AttackOrderUpdateMessage> HostOrders { get; } = new();
        public List<AttackOrderUpdateMessage> ClientOrders { get; } = new();
        public List<EnemySummonedMessage> HostSummons { get; } = new();
        public List<EnemySummonedMessage> ClientSummons { get; } = new();
        public List<EnemyPhaseTurnGrantMessage> HostGrants { get; } = new();
        public List<EnemyPhaseTurnGrantMessage> ClientGrants { get; } = new();
        public List<PlayerDownedMessage> HostDowned { get; } = new();
        public List<PlayerDownedMessage> ClientDowned { get; } = new();
        public List<TeamDefeatedMessage> HostDefeated { get; } = new();
        public List<TeamDefeatedMessage> ClientDefeated { get; } = new();
        public List<BattleVictoryReviveMessage> HostRevives { get; } = new();
        public List<BattleVictoryReviveMessage> ClientRevives { get; } = new();
        public List<DonateHealthAppliedMessage> HostDonations { get; } = new();
        public List<DonateHealthAppliedMessage> ClientDonations { get; } = new();
        public List<TurnBarrierReleaseMessage> HostTurnReleases { get; } = new();
        public List<TurnBarrierReleaseMessage> ClientTurnReleases { get; } = new();
        public List<TurnBarrierReleaseMessage> HostNextTurns { get; } = new();
        public List<TurnBarrierReleaseMessage> ClientNextTurns { get; } = new();
        public List<EnemyStateDeltaMessage> ClientDeltas { get; } = new();

        public SimPair()
        {
            Host = new CoopSession(Transports.HostEnd, isHost: true, "HostPlayer");
            Client = new CoopSession(Transports.ClientEnd, isHost: false, "ClientPlayer");

            Host.AttackOrderUpdated += HostOrders.Add;
            Client.AttackOrderUpdated += ClientOrders.Add;
            Host.EnemySummoned += HostSummons.Add;
            Client.EnemySummoned += ClientSummons.Add;
            Host.EnemyPhaseTurnGranted += HostGrants.Add;
            Client.EnemyPhaseTurnGranted += ClientGrants.Add;
            Host.PlayerDownedReceived += HostDowned.Add;
            Client.PlayerDownedReceived += ClientDowned.Add;
            Host.TeamDefeated += HostDefeated.Add;
            Client.TeamDefeated += ClientDefeated.Add;
            Host.BattleVictoryReviveReceived += HostRevives.Add;
            Client.BattleVictoryReviveReceived += ClientRevives.Add;
            Host.DonateHealthAppliedReceived += HostDonations.Add;
            Client.DonateHealthAppliedReceived += ClientDonations.Add;
            Host.TurnResolutionReleased += HostTurnReleases.Add;
            Client.TurnResolutionReleased += ClientTurnReleases.Add;
            Host.NextTurnReleased += HostNextTurns.Add;
            Client.NextTurnReleased += ClientNextTurns.Add;
            Client.EnemyStateUpdated += ClientDeltas.Add;
        }

        public async Task ConnectAsync()
        {
            await Host.StartAsync();
            await Client.StartAsync();
            Pump();
        }

        public void Pump()
        {
            for (int i = 0; i < 8; i++)
            {
                Host.Tick();
                Client.Tick();
            }
        }

        public async Task SetupBattleAsync(int battleId = 7, int turnNumber = 1)
        {
            await ConnectAsync();
            Host.RequestStartRun(424242);
            Pump();
            Host.HostInitializeBattle(battleId, turnNumber, new[] { new BaseEnemyInit(0, "Fly", 8) });
            Pump();
        }
    }

    private static CombatEffectIntentMessage ForceKillIntent(int battleId, int turnNumber, int enemyIndex = 0) =>
        new(battleId, turnNumber, 1, enemyIndex, CombatEffectKind.ForceKill, 0, false, false);

    [Fact]
    public async Task EnemyPhase_DefaultAttackOrder_GrantsP1ThenP2ThenCompletes()
    {
        var pair = new SimPair();
        await pair.SetupBattleAsync();

        pair.Host.EnterEnemyPhase(7, 1, "BeforePlayer");
        pair.Client.EnterEnemyPhase(7, 1, "BeforePlayer");
        pair.Pump();

        Assert.Equal(1, pair.HostGrants.Count);
        Assert.Equal(1, pair.ClientGrants.Count);
        Assert.Equal(1, pair.HostGrants[0].ActiveDefenderPlayerId);
        Assert.Equal(1, pair.ClientGrants[0].ActiveDefenderPlayerId);
        Assert.Equal(1, pair.Host.ActiveEnemyPhaseDefenderId);
        Assert.Equal("BeforePlayer", pair.Host.ActiveEnemyPhaseName);

        pair.Host.ReportEnemyPhaseDone(7, 1, "BeforePlayer");
        pair.Pump();
        Assert.Equal(2, pair.HostGrants.Count);
        Assert.Equal(2, pair.HostGrants[1].ActiveDefenderPlayerId);
        Assert.Equal(2, pair.ClientGrants[^1].ActiveDefenderPlayerId);

        pair.Client.ReportEnemyPhaseDone(7, 1, "BeforePlayer");
        pair.Pump();
        Assert.Equal(3, pair.HostGrants.Count);
        Assert.Equal(0, pair.HostGrants[2].ActiveDefenderPlayerId);
        Assert.Equal(0, pair.ClientGrants[^1].ActiveDefenderPlayerId);
        Assert.Equal(0, pair.Host.ActiveEnemyPhaseDefenderId);
        Assert.Equal(0, pair.Client.ActiveEnemyPhaseDefenderId);
    }

    [Fact]
    public async Task SetAttackOrder_Reversed_GrantsP2FirstAndBroadcastsOrder()
    {
        var pair = new SimPair();
        await pair.SetupBattleAsync();

        pair.Host.SetAttackOrder(new[] { 2, 1 });
        pair.Pump();

        Assert.Equal(2, pair.Host.AttackOrder[0]);
        Assert.Equal(1, pair.Host.AttackOrder[1]);
        Assert.Equal(2, pair.Client.AttackOrder[0]);
        Assert.Equal(1, pair.HostOrders.Count);
        Assert.Equal(1, pair.ClientOrders.Count);
        Assert.Equal(2, pair.ClientOrders[0].AttackOrder[0]);

        pair.Host.EnterEnemyPhase(7, 1, "BeforePlayer");
        pair.Client.EnterEnemyPhase(7, 1, "BeforePlayer");
        pair.Pump();

        Assert.Equal(1, pair.HostGrants.Count);
        Assert.Equal(2, pair.HostGrants[0].ActiveDefenderPlayerId);
        Assert.Equal(2, pair.ClientGrants[0].ActiveDefenderPlayerId);

        pair.Client.ReportEnemyPhaseDone(7, 1, "BeforePlayer");
        pair.Pump();
        Assert.Equal(1, pair.HostGrants[^1].ActiveDefenderPlayerId);

        pair.Host.ReportEnemyPhaseDone(7, 1, "BeforePlayer");
        pair.Pump();
        Assert.Equal(0, pair.HostGrants[^1].ActiveDefenderPlayerId);
    }

    [Fact]
    public async Task EnemyPhase_AllEnemiesDefeatedByCounterattack_EndsPhaseImmediately()
    {
        var pair = new SimPair();
        await pair.SetupBattleAsync();

        pair.Host.EnterEnemyPhase(7, 1, "BeforePlayer");
        pair.Client.EnterEnemyPhase(7, 1, "BeforePlayer");
        pair.Pump();
        Assert.Equal(1, pair.HostGrants[^1].ActiveDefenderPlayerId);

        // 前排反伤击杀全部敌人：立即授权 0，后排玩家无需再进入/结束阶段
        pair.Host.SubmitCombatIntent(ForceKillIntent(7, 1));
        pair.Pump();

        Assert.True(pair.HostGrants.Count >= 2);
        Assert.Equal(0, pair.HostGrants[^1].ActiveDefenderPlayerId);
        Assert.Equal(0, pair.ClientGrants[^1].ActiveDefenderPlayerId);
        Assert.False(pair.HostGrants.Any(g => g.ActiveDefenderPlayerId == 2));
        Assert.False(pair.ClientGrants.Any(g => g.ActiveDefenderPlayerId == 2));
        Assert.True(pair.Client.LatestEnemySnapshot!.AllEnemiesDefeated);
    }

    [Fact]
    public async Task SinglePlayerDowned_DoesNotTeamDefeat_AndReleasesWaitingSelectReadyBarrier()
    {
        var pair = new SimPair();
        await pair.SetupBattleAsync();

        pair.Host.SetTurnReady(7, 1, true);
        pair.Pump();
        Assert.Equal(0, pair.HostTurnReleases.Count);

        pair.Client.ReportLocalPlayerDowned(7, 1);
        pair.Pump();

        Assert.Equal(1, pair.HostDowned.Count);
        Assert.True(pair.Host.DownedPlayerIds.Contains(2));
        Assert.Equal(0, pair.HostDefeated.Count);
        Assert.Equal(0, pair.ClientDefeated.Count);
        Assert.Equal(1, pair.HostTurnReleases.Count);
        Assert.Equal(1, pair.ClientTurnReleases.Count);
        Assert.Equal(TurnBarrierPhase.SelectReady, pair.ClientTurnReleases[0].Phase);
    }

    [Fact]
    public async Task DownedPlayer_ReleasesWaitingEndTurnBarrier()
    {
        var pair = new SimPair();
        await pair.SetupBattleAsync();

        pair.Host.SetTurnReady(7, 1, true);
        pair.Client.SetTurnReady(7, 1, true);
        pair.Pump();
        Assert.Equal(1, pair.HostTurnReleases.Count);

        pair.Host.ReportTurnEnded(7, 1, pair.Host.LatestEnemySnapshot!.StateHash);
        pair.Pump();
        Assert.Equal(0, pair.HostNextTurns.Count);

        pair.Client.ReportLocalPlayerDowned(7, 1);
        pair.Pump();

        Assert.Equal(1, pair.HostNextTurns.Count);
        Assert.Equal(1, pair.ClientNextTurns.Count);
        Assert.Equal(2, pair.Client.CurrentTurnNumber);
    }

    [Fact]
    public async Task DownedPlayer_DuringEnemyPhase_AdvancesToNextDefender()
    {
        var pair = new SimPair();
        await pair.SetupBattleAsync();

        pair.Host.EnterEnemyPhase(7, 1, "BeforePlayer");
        pair.Client.EnterEnemyPhase(7, 1, "BeforePlayer");
        pair.Pump();
        Assert.Equal(1, pair.HostGrants[^1].ActiveDefenderPlayerId);

        pair.Host.ReportLocalPlayerDowned(7, 1);
        pair.Pump();

        Assert.Equal(2, pair.ClientGrants[^1].ActiveDefenderPlayerId);
        Assert.Equal(0, pair.HostDefeated.Count);
        Assert.Equal(0, pair.ClientDefeated.Count);

        pair.Client.ReportEnemyPhaseDone(7, 1, "BeforePlayer");
        pair.Pump();
        Assert.Equal(0, pair.HostGrants[^1].ActiveDefenderPlayerId);
    }

    [Fact]
    public async Task AllPlayersDowned_BroadcastsTeamDefeated()
    {
        var pair = new SimPair();
        await pair.SetupBattleAsync();

        pair.Host.ReportLocalPlayerDowned(7, 1);
        pair.Pump();
        Assert.Equal(0, pair.HostDefeated.Count);
        Assert.Equal(1, pair.Host.DownedPlayerIds.Count);

        pair.Client.ReportLocalPlayerDowned(7, 1);
        pair.Pump();

        Assert.Equal(1, pair.HostDefeated.Count);
        Assert.Equal(1, pair.ClientDefeated.Count);
        Assert.Equal(2, pair.Host.DownedPlayerIds.Count);
        Assert.True(pair.ClientDefeated[0].Reason.Length > 0);
    }

    [Fact]
    public async Task BattleVictoryRevive_OnlyDownedGetsOneHp_SurvivorUnchanged()
    {
        var pair = new SimPair();
        await pair.SetupBattleAsync();
        pair.Host.PublishLocalStatus(new TeammateStatusMessage(1, 12, 20, 0, 0, 0, 0, false, true));
        pair.Client.PublishLocalStatus(new TeammateStatusMessage(2, 0, 20, 0, 0, 0, 0, true, false));
        pair.Pump();

        pair.Client.ReportLocalPlayerDowned(7, 1);
        pair.Pump();
        pair.Host.HostNotifyBattleVictory(7);
        pair.Pump();

        Assert.Equal(1, pair.HostRevives.Count);
        Assert.Equal(1, pair.ClientRevives.Count);
        Dictionary<int, int> revived = pair.ClientRevives[0].RevivedPlayerHp;
        Assert.Equal(1, revived.Count);
        Assert.True(revived.ContainsKey(2));
        Assert.Equal(1, revived[2]);
        Assert.False(revived.ContainsKey(1));
        Assert.Equal(12, pair.Host.Teammates[1].Hp);
        Assert.Equal(1, pair.Host.Teammates[2].Hp);
        Assert.Equal(0, pair.Host.DownedPlayerIds.Count);
    }

    [Fact]
    public async Task DonateHealth_IsLosslessOneToOne_AndClampedWhenDonorAtOneHp()
    {
        var pair = new SimPair();
        await pair.SetupBattleAsync();
        pair.Host.HostNotifyBattleVictory(7);
        pair.Pump();
        pair.Host.RegisterPlayerHealth(1, 10, 20);
        pair.Host.RegisterPlayerHealth(2, 5, 20);

        pair.Host.RequestDonateHealth(2, 4);
        pair.Pump();

        Assert.Equal(1, pair.HostDonations.Count);
        Assert.Equal(1, pair.ClientDonations.Count);
        DonateHealthAppliedMessage first = pair.ClientDonations[0];
        Assert.Equal(4, first.AppliedAmount);
        Assert.Equal(6, first.FromNewHp);
        Assert.Equal(9, first.ToNewHp);
        Assert.Equal(6, pair.Host.Teammates[1].Hp);
        Assert.Equal(9, pair.Host.Teammates[2].Hp);

        pair.Host.RegisterPlayerHealth(1, 1, 20);
        pair.Host.RegisterPlayerHealth(2, 5, 20);
        pair.Host.RequestDonateHealth(2, 5);
        pair.Pump();

        Assert.Equal(2, pair.HostDonations.Count);
        DonateHealthAppliedMessage second = pair.HostDonations[1];
        Assert.Equal(0, second.AppliedAmount);
        Assert.Equal(1, second.FromNewHp);
        Assert.Equal(5, second.ToNewHp);
        Assert.Equal(1, pair.Host.Teammates[1].Hp);
    }

    [Fact]
    public async Task DonateHealth_DuplicateDonationId_IsIdempotent()
    {
        var pair = new SimPair();
        await pair.SetupBattleAsync();
        pair.Host.HostNotifyBattleVictory(7);
        pair.Pump();
        pair.Host.RegisterPlayerHealth(1, 5, 20);
        pair.Host.RegisterPlayerHealth(2, 10, 20);

        var intent = new DonateHealthIntentMessage("dup-1", 7, 2, 1, 3);
        await SendFromClientAsync(pair.Transports, MessageTypes.DonateHealthIntent, intent);
        await SendFromClientAsync(pair.Transports, MessageTypes.DonateHealthIntent, intent);
        pair.Pump();

        Assert.Equal(1, pair.HostDonations.Count);
        Assert.Equal(1, pair.ClientDonations.Count);
        Assert.Equal(3, pair.HostDonations[0].AppliedAmount);
        Assert.Equal(8, pair.Host.Teammates[1].Hp);
        Assert.Equal(7, pair.Host.Teammates[2].Hp);
    }

    [Fact]
    public async Task HostSummonEnemy_BroadcastsSummonAndScaledDelta()
    {
        var pair = new SimPair();
        await pair.SetupBattleAsync();

        pair.Host.HostSummonEnemy(7, 1, "Imp", 4, 2);
        pair.Pump();

        Assert.Equal(1, pair.HostSummons.Count);
        Assert.Equal(1, pair.ClientSummons.Count);
        Assert.Equal(1, pair.ClientSummons[0].LogicalIndex);
        Assert.Equal("Imp", pair.ClientSummons[0].EnemyName);
        Assert.Equal(9, pair.ClientSummons[0].ScaledMaxHp);
        Assert.Equal(2, pair.Host.LatestEnemySnapshot!.Enemies.Count);
        Assert.Equal(2, pair.Client.LatestEnemySnapshot!.Enemies.Count);
        Assert.Equal(9, pair.Client.LatestEnemySnapshot!.Enemies[1].CurrentHp);
        Assert.Equal(pair.Host.LatestEnemySnapshot!.StateHash, pair.Client.LatestEnemySnapshot!.StateHash);
    }

    [Fact]
    public async Task ResyncDuringEnemyPhase_RebroadcastsCurrentTurnGrant()
    {
        var pair = new SimPair();
        await pair.SetupBattleAsync();

        pair.Host.EnterEnemyPhase(7, 1, "BeforePlayer");
        pair.Client.EnterEnemyPhase(7, 1, "BeforePlayer");
        pair.Host.Tick();
        Assert.Equal(1, pair.HostGrants.Count);
        Assert.Equal(1, pair.HostGrants[0].ActiveDefenderPlayerId);

        // 模拟 Client 丢失授权帧
        while (pair.Transports.ClientEnd.TryDequeue(out _)) { }
        pair.Client.Tick();
        Assert.Equal(0, pair.ClientGrants.Count);

        pair.Client.RequestResync("lost_grant");
        pair.Pump();

        Assert.Equal(1, pair.ClientGrants.Count);
        Assert.Equal(1, pair.ClientGrants[0].ActiveDefenderPlayerId);
        Assert.True(pair.Client.LastResyncRequestUtcMs > 0);
        Assert.True(pair.Host.LastResyncRequestUtcMs > 0);
    }

    [Fact]
    public async Task TurnBarrierRelease_PreservesRevisionInClientSnapshot()
    {
        var pair = new SimPair();
        await pair.SetupBattleAsync();

        pair.Host.SubmitCombatIntent(new CombatEffectIntentMessage(
            7, 1, 1, 0, CombatEffectKind.Damage, 3, false, false));
        // 丢弃伤害 Delta，仅让释放帧携带 Revision 与快照
        while (pair.Transports.ClientEnd.TryDequeue(out _)) { }
        pair.Client.Tick();
        Assert.Equal(17, pair.Client.LatestEnemySnapshot!.Enemies[0].CurrentHp);

        pair.Host.SetTurnReady(7, 1, true);
        pair.Client.SetTurnReady(7, 1, true);
        pair.Host.Tick();
        pair.Client.Tick();

        Assert.Equal(1, pair.ClientTurnReleases.Count);
        Assert.Equal(2L, pair.ClientTurnReleases[0].Revision);
        Assert.Equal(2L, pair.Client.LatestEnemySnapshot!.Revision);
        Assert.Equal(14, pair.Client.LatestEnemySnapshot!.Enemies[0].CurrentHp);
    }

    [Fact]
    public async Task HandshakeTimeout_ClientTriggersRejectionAndDisconnects()
    {
        var transports = new InMemoryTransportPair();
        var host = new CoopSession(transports.HostEnd, isHost: true, "HostPlayer");
        var client = new CoopSession(transports.ClientEnd, isHost: false, "ClientPlayer");
        var rejections = new List<string>();
        client.HandshakeRejected += rejections.Add;

        await host.StartAsync();
        await client.StartAsync();
        client.Tick();
        Assert.Equal(CoopSessionState.Connecting, client.State);
        Assert.Equal(0, rejections.Count);

        FieldInfo? field = typeof(CoopSession).GetField(
            "_connectingStartedUtcMs",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field, "_connectingStartedUtcMs field not found");
        long stale = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - CoopSession.HandshakeTimeoutMs - 1000;
        field!.SetValue(client, stale);

        client.Tick();

        Assert.Equal(1, rejections.Count);
        Assert.Equal("handshake timeout", rejections[0]);
        Assert.Equal(CoopSessionState.Disconnected, client.State);
        Assert.False(client.RemoteConnected);
        Assert.True(client.LastError == "handshake timeout", client.LastError);

        // 停止后再次 Tick 不得重复触发拒绝
        client.Tick();
        Assert.Equal(1, rejections.Count);
    }

    [Fact]
    public async Task SkippedSelectReady_DirectEndTurn_AdvancesAndReleasesWithoutDeadlock()
    {
        var pair = new SimPair();
        await pair.SetupBattleAsync();

        // 模拟某回合因自动切态或技能跳过 SelectReady 直接进入 EndTurn
        pair.Client.ReportLocalPlayerDowned(7, 1);
        pair.Pump();

        pair.Host.ReportTurnEnded(7, 1, pair.Host.LatestEnemySnapshot!.StateHash);
        pair.Pump();

        Assert.Equal(1, pair.HostNextTurns.Count);
        Assert.Equal(1, pair.ClientNextTurns.Count);
        Assert.Equal(2, pair.Host.CurrentTurnNumber);
        Assert.Equal(2, pair.Client.CurrentTurnNumber);
    }

    [Fact]
    public async Task SetModifier_AbsoluteSync_DoesNotDouble_AndNoOpKeepsRevision()
    {
        var pair = new SimPair();
        await pair.SetupBattleAsync();

        pair.Host.SubmitCombatIntent(new CombatEffectIntentMessage(
            7, 1, 1, 0, CombatEffectKind.SetModifier, 1, false, false, 21, 3));
        pair.Host.SubmitCombatIntent(new CombatEffectIntentMessage(
            7, 1, 1, 0, CombatEffectKind.SetModifier, 2, false, false, 21, 3));
        pair.Host.SubmitCombatIntent(new CombatEffectIntentMessage(
            7, 1, 1, 0, CombatEffectKind.SetModifier, 3, false, false, 21, 3));
        pair.Pump();

        Assert.Equal(3, pair.Host.LatestEnemySnapshot!.Enemies[0].Modifiers![0].Value);
        Assert.Equal(3, pair.Client.LatestEnemySnapshot!.Enemies[0].Modifiers![0].Value);
        Assert.Equal(pair.Host.LatestEnemySnapshot!.StateHash, pair.Client.LatestEnemySnapshot!.StateHash);
        long revision = pair.Host.LatestEnemySnapshot!.Revision;

        pair.Host.SubmitCombatIntent(new CombatEffectIntentMessage(
            7, 1, 1, 0, CombatEffectKind.SetModifier, 3, false, false, 21, 3));
        pair.Pump();
        Assert.Equal(revision, pair.Host.LatestEnemySnapshot!.Revision);

        pair.Host.SubmitCombatIntent(new CombatEffectIntentMessage(
            7, 1, 1, 0, CombatEffectKind.RemoveModifier, 0, false, false, 21, 0));
        pair.Pump();
        Assert.Equal(revision + 1, pair.Host.LatestEnemySnapshot!.Revision);
        Assert.Equal(0, pair.Host.LatestEnemySnapshot!.Enemies[0].Modifiers!.Count);

        pair.Host.SubmitCombatIntent(new CombatEffectIntentMessage(
            7, 1, 1, 0, CombatEffectKind.RemoveModifier, 0, false, false, 21, 0));
        pair.Pump();
        Assert.Equal(revision + 1, pair.Host.LatestEnemySnapshot!.Revision);
        Assert.Equal(revision + 1, pair.Client.LatestEnemySnapshot!.Revision);
    }

    [Fact]
    public async Task NegativeSeed_RequestStartRun_Rejected_AndStateStaysLobby()
    {
        var pair = new SimPair();
        await pair.ConnectAsync();

        Assert.Equal(CoopSessionState.Lobby, pair.Host.State);
        Assert.Throws<ArgumentException>(() => pair.Host.RequestStartRun(-2));
        Assert.Equal(CoopSessionState.Lobby, pair.Host.State);
        Assert.Equal(0, pair.Host.SessionSeed);

        pair.Pump();
        Assert.Equal(CoopSessionState.Lobby, pair.Client.State);
    }

    [Fact]
    public async Task PeerDisconnected_HostInBattle_RetainsAuthoritativeStateAndMarksDisconnectedPlayer()
    {
        var pair = new SimPair();
        await pair.SetupBattleAsync();

        pair.Host.PublishLocalStatus(new TeammateStatusMessage(1, 10, 20, 0, 0, 0, 0, false, false));
        pair.Client.PublishLocalStatus(new TeammateStatusMessage(2, 8, 20, 0, 0, 0, 0, false, false));
        pair.Pump();
        pair.Host.EnterEnemyPhase(7, 1, "BeforePlayer");
        pair.Client.EnterEnemyPhase(7, 1, "BeforePlayer");
        pair.Pump();
        pair.Client.ReportLocalPlayerDowned(7, 1);
        pair.Pump();

        Assert.True(pair.Host.DownedPlayerIds.Contains(2));
        Assert.True(pair.Host.Teammates.Count > 0);
        Assert.Equal(1, pair.Host.ActiveEnemyPhaseDefenderId);
        Assert.Equal("BeforePlayer", pair.Host.ActiveEnemyPhaseName);

        await pair.Transports.ClientEnd.StopAsync();
        pair.Host.Tick();

        // 局内断线不炸局：Host 保留战斗状态与槽位，等待 Client 重连
        Assert.Equal(CoopSessionState.InBattle, pair.Host.State);
        Assert.False(pair.Host.RemoteConnected);
        Assert.True(pair.Host.DownedPlayerIds.Contains(2));
        Assert.Equal(1, pair.Host.ActiveEnemyPhaseDefenderId);
        Assert.Equal("BeforePlayer", pair.Host.ActiveEnemyPhaseName);
        Assert.True(pair.Host.Teammates.Count > 0);
        Assert.Equal(2, pair.Host.LobbyState!.Players.Count);
        Assert.True(pair.Host.DisconnectedPlayerIds.Contains(2));
        Assert.True(pair.Host.HasDisconnectedPeer);
        Assert.False(string.IsNullOrEmpty(pair.Host.SessionToken));
    }

    [Fact]
    public async Task PeerDisconnected_Client_ClearsDownedEnemyPhaseTeammatesAndLobby()
    {
        var pair = new SimPair();
        await pair.SetupBattleAsync();

        pair.Host.PublishLocalStatus(new TeammateStatusMessage(1, 10, 20, 0, 0, 0, 0, false, false));
        pair.Host.EnterEnemyPhase(7, 1, "BeforePlayer");
        pair.Host.Tick();
        pair.Client.EnterEnemyPhase(7, 1, "BeforePlayer");
        pair.Pump();
        pair.Host.ReportLocalPlayerDowned(7, 1);
        pair.Pump();

        Assert.True(pair.Client.DownedPlayerIds.Contains(1));
        Assert.True(pair.Client.Teammates.Count > 0);
        Assert.NotNull(pair.Client.LobbyState);

        await pair.Transports.HostEnd.StopAsync();
        pair.Client.Tick();

        Assert.Equal(CoopSessionState.Disconnected, pair.Client.State);
        Assert.Equal(0, pair.Client.DownedPlayerIds.Count);
        Assert.Equal(0, pair.Client.ActiveEnemyPhaseDefenderId);
        Assert.Equal(string.Empty, pair.Client.ActiveEnemyPhaseName);
        Assert.Equal(0, pair.Client.Teammates.Count);
        Assert.Null(pair.Client.LobbyState);
    }

    [Fact]
    public async Task EnemyPhase_InvalidOrMismatchedReady_IsRejectedWithoutRebuildingContext()
    {
        var pair = new SimPair();
        await pair.SetupBattleAsync();

        pair.Host.EnterEnemyPhase(7, 1, "BeforePlayer");
        pair.Client.EnterEnemyPhase(7, 1, "BeforePlayer");
        pair.Pump();
        int grantsBefore = pair.HostGrants.Count;
        Assert.Equal(1, pair.Host.ActiveEnemyPhaseDefenderId);
        Assert.Equal("BeforePlayer", pair.Host.ActiveEnemyPhaseName);

        pair.Client.EnterEnemyPhase(7, 1, "NotAPhase");
        pair.Pump();
        Assert.Equal(grantsBefore, pair.HostGrants.Count);
        Assert.Equal("BeforePlayer", pair.Host.ActiveEnemyPhaseName);
        Assert.Equal(1, pair.Host.ActiveEnemyPhaseDefenderId);

        pair.Client.EnterEnemyPhase(7, 1, "AfterPlayer");
        pair.Pump();
        Assert.Equal(grantsBefore, pair.HostGrants.Count);
        Assert.Equal("BeforePlayer", pair.Host.ActiveEnemyPhaseName);
        Assert.Equal(1, pair.Host.ActiveEnemyPhaseDefenderId);

        pair.Host.ReportEnemyPhaseDone(7, 1, "BeforePlayer");
        pair.Pump();
        Assert.Equal(2, pair.Host.ActiveEnemyPhaseDefenderId);
    }

    [Fact]
    public async Task EnemyPhase_PhaseNameCase_NormalizesToCanonicalWhitelist()
    {
        var pair = new SimPair();
        await pair.SetupBattleAsync();

        pair.Host.EnterEnemyPhase(7, 1, "beforeplayer");
        pair.Client.EnterEnemyPhase(7, 1, "BEFOREPLAYER");
        pair.Pump();

        Assert.Equal("BeforePlayer", pair.Host.ActiveEnemyPhaseName);
        Assert.Equal(1, pair.Host.ActiveEnemyPhaseDefenderId);
        Assert.Equal(1, pair.HostGrants.Count);
    }

    [Fact]
    public async Task DownedPlayerEndTurn_DoesNotAdvanceSelectReadyBarrier()
    {
        var pair = new SimPair();
        await pair.SetupBattleAsync();

        pair.Client.ReportLocalPlayerDowned(7, 1);
        pair.Pump();

        await SendFromClientAsync(
            pair.Transports,
            MessageTypes.TurnBarrier,
            new TurnBarrierMessage(7, 1, TurnBarrierPhase.EndTurn, 2, true, string.Empty));
        pair.Pump();

        Assert.Equal(0, pair.HostNextTurns.Count);
        Assert.Equal(1, pair.Host.CurrentTurnNumber);

        pair.Host.SetTurnReady(7, 1, true);
        pair.Pump();

        Assert.Equal(1, pair.HostTurnReleases.Count);
        Assert.Equal(TurnBarrierPhase.SelectReady, pair.HostTurnReleases[0].Phase);
        Assert.Equal(0, pair.HostNextTurns.Count);
    }

    [Fact]
    public async Task DonateHealth_DuringBattleRejected_AfterVictorySucceeds()
    {
        var pair = new SimPair();
        await pair.SetupBattleAsync();
        pair.Host.RegisterPlayerHealth(1, 10, 20);
        pair.Host.RegisterPlayerHealth(2, 5, 20);

        pair.Host.RequestDonateHealth(2, 4);
        pair.Pump();
        Assert.Equal(0, pair.HostDonations.Count);
        Assert.Equal(0, pair.ClientDonations.Count);
        Assert.Equal(10, pair.Host.Teammates[1].Hp);
        Assert.Equal(5, pair.Host.Teammates[2].Hp);

        pair.Host.HostNotifyBattleVictory(7);
        pair.Pump();
        pair.Host.RequestDonateHealth(2, 4);
        pair.Pump();

        Assert.Equal(1, pair.HostDonations.Count);
        Assert.Equal(1, pair.ClientDonations.Count);
        Assert.Equal(4, pair.HostDonations[0].AppliedAmount);
        Assert.Equal(6, pair.Host.Teammates[1].Hp);
        Assert.Equal(9, pair.Host.Teammates[2].Hp);
    }

    private static async Task SendFromClientAsync<T>(InMemoryTransportPair transports, string msgType, T payload)
    {
        var envelope = new NetEnvelope
        {
            MsgType = msgType,
            Seq = 10000,
            Ack = 0,
            SenderId = 2,
            TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            PayloadJson = EnvelopeCodec.EncodePayload(payload),
        };
        await transports.ClientEnd.SendAsync(EnvelopeCodec.EncodeEnvelope(envelope));
    }
}
