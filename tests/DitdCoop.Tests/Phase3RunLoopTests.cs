using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DitdCoop.Core;
using DitdCoop.Protocol;

namespace DitdCoop.Tests;

public class Phase3ProtocolTests
{
    [Fact]
    public void Phase3Messages_RoundTripThroughJson()
    {
        var update = new LobbyUpdateMessage(2, "Client", "Lisver", true, "D2");
        Assert.Equal(update, EnvelopeCodec.DecodePayload<LobbyUpdateMessage>(EnvelopeCodec.EncodePayload(update)));

        var mapMove = new MapMoveMessage(3, 1, 2, 4, "Shop");
        Assert.Equal(mapMove, EnvelopeCodec.DecodePayload<MapMoveMessage>(EnvelopeCodec.EncodePayload(mapMove)));

        var barrier = new NodeBarrierMessage(5, "BattleReward", 1, 2, 2, true);
        Assert.Equal(barrier, EnvelopeCodec.DecodePayload<NodeBarrierMessage>(EnvelopeCodec.EncodePayload(barrier)));

        var release = new NodeBarrierReleaseMessage(5, "BattleReward", 1, 2);
        Assert.Equal(release, EnvelopeCodec.DecodePayload<NodeBarrierReleaseMessage>(EnvelopeCodec.EncodePayload(release)));

        var transition = new AreaTransitionMessage(1, 2, "Area 2");
        Assert.Equal(transition, EnvelopeCodec.DecodePayload<AreaTransitionMessage>(EnvelopeCodec.EncodePayload(transition)));

        var finished = new RunFinishedMessage(true, "victory", 2, 3);
        Assert.Equal(finished, EnvelopeCodec.DecodePayload<RunFinishedMessage>(EnvelopeCodec.EncodePayload(finished)));
    }

    [Fact]
    public void ProtocolVersions_Are040()
    {
        Assert.Equal("0.4.0", ProtocolVersions.ProtocolVersion);
        Assert.Equal("0.4.0", ProtocolVersions.CoopVersion);
        Assert.Equal("120.0f2", ProtocolVersions.TargetGameVersion);
    }

    [Fact]
    public void HandshakeValidator_RejectsOldProtocolVersion020()
    {
        var hello = new HelloMessage
        {
            ProtocolVersion = "0.2.0",
            TargetGameVersion = ProtocolVersions.TargetGameVersion,
            FrameworkVersion = ProtocolVersions.FrameworkVersion,
            CoopVersion = "0.2.0",
            PlayerName = "Old",
        };
        var (ok, reason) = VersionHandshakeValidator.Validate(hello);
        Assert.False(ok);
        Assert.True(reason.Contains("protocol_version"), reason);
    }

    [Fact]
    public void HandshakeValidator_AcceptsCurrentVersions()
    {
        var hello = new HelloMessage
        {
            ProtocolVersion = ProtocolVersions.ProtocolVersion,
            TargetGameVersion = ProtocolVersions.TargetGameVersion,
            FrameworkVersion = ProtocolVersions.FrameworkVersion,
            CoopVersion = ProtocolVersions.CoopVersion,
            PlayerName = "New",
        };
        var (ok, reason) = VersionHandshakeValidator.Validate(hello);
        Assert.True(ok, reason);
    }
}

public class NodeBarrierCoordinatorTests
{
    private static readonly IReadOnlyCollection<PlayerId> TwoPlayers =
        new[] { new PlayerId(1), new PlayerId(2) };

    [Fact]
    public void AllReady_ReleasesExactlyOnce()
    {
        var c = new NodeBarrierCoordinator();
        Assert.False(c.SetPlayerReady(3, "Shop", 1, 1, new PlayerId(1), true, TwoPlayers));
        Assert.True(c.SetPlayerReady(3, "Shop", 1, 1, new PlayerId(2), true, TwoPlayers));
        Assert.True(c.IsReleased);
        Assert.False(c.SetPlayerReady(3, "Shop", 1, 1, new PlayerId(2), true, TwoPlayers));
    }

    [Fact]
    public void CancelReady_RemovesPlayerFromReadySet()
    {
        var c = new NodeBarrierCoordinator();
        Assert.False(c.SetPlayerReady(4, "Event", 2, 2, new PlayerId(1), true, TwoPlayers));
        Assert.False(c.SetPlayerReady(4, "Event", 2, 2, new PlayerId(1), false, TwoPlayers));
        Assert.False(c.IsPlayerReady(new PlayerId(1)));
        Assert.False(c.SetPlayerReady(4, "Event", 2, 2, new PlayerId(2), true, TwoPlayers));
        Assert.True(c.SetPlayerReady(4, "Event", 2, 2, new PlayerId(1), true, TwoPlayers));
    }

    [Fact]
    public void NewerNodeSeq_ResetsContext_AndStaleSeqIgnored()
    {
        var c = new NodeBarrierCoordinator();
        c.SetPlayerReady(10, "Shop", 1, 1, new PlayerId(1), true, TwoPlayers);
        Assert.False(c.SetPlayerReady(9, "Event", 5, 5, new PlayerId(1), true, TwoPlayers));
        Assert.Equal(10, c.NodeSeq);
        Assert.Equal("Shop", c.NodeType);

        Assert.False(c.SetPlayerReady(11, "Rest", 6, 6, new PlayerId(2), true, TwoPlayers));
        Assert.Equal(11, c.NodeSeq);
        Assert.Equal("Rest", c.NodeType);
        Assert.False(c.IsPlayerReady(new PlayerId(1)));
    }

    [Fact]
    public void ThreePlayers_RequireAllThreeReady()
    {
        var three = new[] { new PlayerId(1), new PlayerId(2), new PlayerId(3) };
        var c = new NodeBarrierCoordinator();
        Assert.False(c.SetPlayerReady(1, "Shop", 0, 0, new PlayerId(1), true, three));
        Assert.False(c.SetPlayerReady(1, "Shop", 0, 0, new PlayerId(2), true, three));
        Assert.True(c.SetPlayerReady(1, "Shop", 0, 0, new PlayerId(3), true, three));
    }

    [Fact]
    public void WaitingPlayers_ListsNotReadyPlayers()
    {
        var c = new NodeBarrierCoordinator();
        c.SetPlayerReady(1, "Shop", 0, 0, new PlayerId(1), true, TwoPlayers);
        IReadOnlyList<PlayerId> waiting = c.WaitingPlayers(TwoPlayers);
        Assert.Equal(1, waiting.Count);
        Assert.Equal(2, waiting[0].Value);
    }

    [Fact]
    public void Reset_ClearsContextAndReleasedFlag()
    {
        var c = new NodeBarrierCoordinator();
        c.SetPlayerReady(1, "Shop", 0, 0, new PlayerId(1), true, TwoPlayers);
        c.SetPlayerReady(1, "Shop", 0, 0, new PlayerId(2), true, TwoPlayers);
        c.Reset();
        Assert.False(c.HasKey);
        Assert.False(c.IsReleased);
        c.Reset(2, "Rest", 3, 4);
        Assert.True(c.Matches(2, "Rest", 3, 4));
        Assert.False(c.IsReleased);
    }
}

public class Phase3SessionSimulationTests
{
    private sealed class SimPair
    {
        public InMemoryTransportPair Transports { get; } = new();
        public CoopSession Host { get; }
        public CoopSession Client { get; }
        public List<LobbyStateMessage> HostLobbies { get; } = new();
        public List<LobbyStateMessage> ClientLobbies { get; } = new();
        public List<MapMoveMessage> HostMapMoves { get; } = new();
        public List<MapMoveMessage> ClientMapMoves { get; } = new();
        public List<NodeBarrierStatus> HostBarriers { get; } = new();
        public List<NodeBarrierStatus> ClientBarriers { get; } = new();
        public List<NodeBarrierReleaseMessage> HostReleases { get; } = new();
        public List<NodeBarrierReleaseMessage> ClientReleases { get; } = new();
        public List<AreaTransitionMessage> HostTransitions { get; } = new();
        public List<AreaTransitionMessage> ClientTransitions { get; } = new();
        public List<RunFinishedMessage> HostFinished { get; } = new();
        public List<RunFinishedMessage> ClientFinished { get; } = new();

        public SimPair()
        {
            Host = new CoopSession(Transports.HostEnd, isHost: true, "HostPlayer");
            Client = new CoopSession(Transports.ClientEnd, isHost: false, "ClientPlayer");
            Host.LobbyUpdated += HostLobbies.Add;
            Client.LobbyUpdated += ClientLobbies.Add;
            Host.MapMoveReceived += HostMapMoves.Add;
            Client.MapMoveReceived += ClientMapMoves.Add;
            Host.NodeBarrierUpdated += HostBarriers.Add;
            Client.NodeBarrierUpdated += ClientBarriers.Add;
            Host.NodeBarrierReleased += HostReleases.Add;
            Client.NodeBarrierReleased += ClientReleases.Add;
            Host.AreaTransitionReceived += HostTransitions.Add;
            Client.AreaTransitionReceived += ClientTransitions.Add;
            Host.RunFinishedReceived += HostFinished.Add;
            Client.RunFinishedReceived += ClientFinished.Add;
        }

        public async Task ConnectAsync()
        {
            await Host.StartAsync();
            await Client.StartAsync();
            Pump();
        }

        public async Task ConnectAndRunAsync(int seed = 424242, string diff = "D1")
        {
            await ConnectAsync();
            Host.RequestStartRun(seed, diff);
            Pump();
        }

        public void Pump()
        {
            for (int i = 0; i < 10; i++)
            {
                Host.Tick();
                Client.Tick();
            }
        }
    }

    [Fact]
    public async Task InitialLobby_DefaultsBothPlayersToCinder()
    {
        var pair = new SimPair();
        await pair.ConnectAsync();
        Assert.Equal("Cinder", pair.Host.LobbyState!.Players[0].CharacterName);
        Assert.Equal("Cinder", pair.Host.LobbyState!.Players[1].CharacterName);
        Assert.Equal("Cinder", pair.Client.LobbyState!.Players[1].CharacterName);
    }

    [Fact]
    public async Task ClientSelectsEachWhitelistedCharacter_NormalizesCase()
    {
        foreach (string raw in new[] { "lisver", "NERA", "mango", "Cinder" })
        {
            var pair = new SimPair();
            await pair.ConnectAsync();
            pair.Client.UpdateLocalLobbyProfile(raw, null, null);
            pair.Pump();
            string expected = char.ToUpperInvariant(raw[0]) + raw.Substring(1).ToLowerInvariant();
            LobbyPlayerInfo clientInfo = pair.Client.LobbyState!.Players.First(p => p.PlayerId == 2);
            Assert.Equal(expected, clientInfo.CharacterName);
        }
    }

    [Fact]
    public async Task HostSelectsCharacter_AndDifficulty_BroadcastsLobbyState()
    {
        var pair = new SimPair();
        await pair.ConnectAsync();
        Assert.True(pair.Host.UpdateLocalLobbyProfile("Nera", null, "D3"));
        pair.Pump();
        Assert.Equal("Nera", pair.Host.LobbyState!.Players[0].CharacterName);
        Assert.Equal("Nera", pair.Client.LobbyState!.Players[0].CharacterName);
        Assert.Equal("D3", pair.Client.LobbyState!.Difficulty);
    }

    [Fact]
    public async Task InvalidCharacterName_HostRejectsAndRecordsLastError()
    {
        var pair = new SimPair();
        await pair.ConnectAsync();
        Assert.False(pair.Host.UpdateLocalLobbyProfile("InvalidHero", null, null));
        Assert.Equal("invalid_character", pair.Host.LastError);
        Assert.Equal("Cinder", pair.Host.LobbyState!.Players[0].CharacterName);

        pair.Client.UpdateLocalLobbyProfile("Bogus", null, null);
        pair.Pump();
        Assert.Equal("invalid_character", pair.Host.LastError);
        Assert.Equal("Cinder", pair.Host.LobbyState!.Players[1].CharacterName);
    }

    [Fact]
    public async Task ClientCannotChangeDifficulty_OnlyHostApplies()
    {
        var pair = new SimPair();
        await pair.ConnectAsync();
        pair.Client.UpdateLocalLobbyProfile("Lisver", null, "D3");
        pair.Pump();
        Assert.Equal("D1", pair.Host.LobbyState!.Difficulty);
        Assert.Equal("Lisver", pair.Client.LobbyState!.Players[1].CharacterName);
    }

    [Fact]
    public async Task LobbyReadyUpdate_IsStoredInLobbyState()
    {
        var pair = new SimPair();
        await pair.ConnectAsync();
        pair.Client.UpdateLocalLobbyProfile(null, true, null);
        pair.Pump();
        Assert.True(pair.Host.LobbyState!.Players[1].Ready);
        Assert.True(pair.Client.LobbyState!.Players[1].Ready);
    }

    [Fact]
    public async Task RunStart_CarriesMixedCharacters()
    {
        var pair = new SimPair();
        await pair.ConnectAsync();
        pair.Host.UpdateLocalLobbyProfile("Mango", null, "D2");
        pair.Client.UpdateLocalLobbyProfile("Lisver", null, null);
        pair.Pump();
        pair.Host.RequestStartRun(424242, "D2");
        pair.Pump();
        Assert.Equal("Mango", pair.Host.LobbyState!.Players[0].CharacterName);
        Assert.Equal("Lisver", pair.Host.LobbyState!.Players[1].CharacterName);
    }

    [Fact]
    public async Task RequestMapMove_HostOnly_BroadcastsAndIncrementsSeq()
    {
        var pair = new SimPair();
        await pair.ConnectAndRunAsync();
        pair.Host.RequestMapMove(1, 2, 3, "Shop");
        pair.Pump();
        Assert.Equal(1, pair.Host.MapMoveSeq);
        Assert.Equal(1, pair.Client.MapMoveSeq);
        Assert.Equal(1, pair.HostMapMoves.Count);
        Assert.Equal(1, pair.ClientMapMoves.Count);
        Assert.Equal("Shop", pair.ClientMapMoves[0].TileType);
        Assert.Equal(2, pair.ClientMapMoves[0].TargetX);
        Assert.Equal(1, pair.Client.CurrentAreaIndex);
        Assert.NotNull(pair.Client.LatestMapMove);
    }

    [Fact]
    public async Task RequestMapMove_ClientThrows()
    {
        var pair = new SimPair();
        await pair.ConnectAndRunAsync();
        Assert.Throws<InvalidOperationException>(() => pair.Client.RequestMapMove(1, 0, 0, "Shop"));
    }

    [Fact]
    public async Task RequestMapMove_OutsideRunThrows()
    {
        var pair = new SimPair();
        await pair.ConnectAsync();
        Assert.Throws<InvalidOperationException>(() => pair.Host.RequestMapMove(1, 0, 0, "Shop"));
    }

    [Fact]
    public async Task NodeBarrier_HostWaitsThenClientReleasesBoth()
    {
        var pair = new SimPair();
        await pair.ConnectAndRunAsync();
        pair.Host.SetNodeBarrierReady(1, "BattleReward", 1, 1, true);
        pair.Pump();
        Assert.Equal(0, pair.HostReleases.Count);
        Assert.Equal(0, pair.ClientReleases.Count);
        Assert.True(pair.Host.IsNodeBarrierWaiting);
        Assert.True(pair.HostBarriers.Count >= 1);

        pair.Client.SetNodeBarrierReady(1, "BattleReward", 1, 1, true);
        pair.Pump();
        Assert.Equal(1, pair.HostReleases.Count);
        Assert.Equal(1, pair.ClientReleases.Count);
        Assert.Equal("BattleReward", pair.ClientReleases[0].NodeType);
        Assert.False(pair.Host.IsNodeBarrierWaiting);
    }

    [Fact]
    public async Task NodeBarrier_ClientResendAfterRelease_GetsIdempotentRelease()
    {
        var pair = new SimPair();
        await pair.ConnectAndRunAsync();
        pair.Host.SetNodeBarrierReady(2, "Shop", 4, 4, true);
        pair.Client.SetNodeBarrierReady(2, "Shop", 4, 4, true);
        pair.Host.Tick();
        Assert.Equal(1, pair.HostReleases.Count);
        // 模拟 Client 丢失释放帧
        while (pair.Transports.ClientEnd.TryDequeue(out _)) { }
        pair.Client.Tick();
        Assert.Equal(0, pair.ClientReleases.Count);

        // Client 重发同一节点屏障，Host 幂等补发释放
        pair.Client.ResendPendingNodeBarrierState();
        pair.Pump();
        Assert.Equal(1, pair.HostReleases.Count);
        Assert.Equal(1, pair.ClientReleases.Count);
    }

    [Fact]
    public async Task NodeBarrier_CancelReady_DoesNotRelease()
    {
        var pair = new SimPair();
        await pair.ConnectAndRunAsync();
        pair.Client.SetNodeBarrierReady(3, "Event", 2, 2, true);
        pair.Pump();
        pair.Client.SetNodeBarrierReady(3, "Event", 2, 2, false);
        pair.Pump();
        pair.Host.SetNodeBarrierReady(3, "Event", 2, 2, true);
        pair.Pump();
        Assert.Equal(0, pair.HostReleases.Count);
    }

    [Fact]
    public async Task NotifyBattleEnded_ReturnsToInRun_PreservesRunStateAndClearsLedger()
    {
        var pair = new SimPair();
        await pair.ConnectAndRunAsync();
        pair.Host.SetAttackOrder(new[] { 2, 1 });
        pair.Host.RequestMapMove(1, 3, 4, "Event");
        pair.Host.HostInitializeBattle(10, 1, new[] { new BaseEnemyInit(0, "Fly", 8) });
        pair.Pump();
        Assert.Equal(CoopSessionState.InBattle, pair.Host.State);
        Assert.NotNull(pair.Host.LatestEnemySnapshot);

        pair.Host.NotifyBattleEnded(10);
        pair.Client.NotifyBattleEnded(10);
        Assert.Equal(CoopSessionState.InRun, pair.Host.State);
        Assert.Equal(CoopSessionState.InRun, pair.Client.State);
        Assert.Equal(424242, pair.Host.SessionSeed);
        Assert.Equal("2,1", string.Join(",", pair.Host.AttackOrder));
        Assert.Equal(2, pair.Host.LobbyState!.Players.Count);
        Assert.Equal(1, pair.Host.MapMoveSeq);
        Assert.NotNull(pair.Host.LatestMapMove);
        Assert.Null(pair.Host.LatestEnemySnapshot);
        Assert.Null(pair.Client.LatestEnemySnapshot);
        Assert.Equal(0, pair.Host.CurrentBattleId);
    }

    [Fact]
    public async Task NotifyBattleEnded_AllowsSecondBattleWithCleanLedger()
    {
        var pair = new SimPair();
        await pair.ConnectAndRunAsync();
        pair.Host.HostInitializeBattle(11, 1, new[] { new BaseEnemyInit(0, "Fly", 8) });
        pair.Pump();
        pair.Host.SubmitCombatIntent(new CombatEffectIntentMessage(11, 1, 1, 0, CombatEffectKind.Damage, 5, false, false));
        pair.Pump();
        pair.Host.NotifyBattleEnded(11);
        pair.Client.NotifyBattleEnded(11);
        pair.Pump();

        pair.Host.HostInitializeBattle(12, 1, new[] { new BaseEnemyInit(0, "Boss", 20) });
        pair.Pump();
        Assert.Equal(CoopSessionState.InBattle, pair.Host.State);
        Assert.Equal(1, pair.Host.LatestEnemySnapshot!.Enemies.Count);
        Assert.Equal(41, pair.Host.LatestEnemySnapshot!.Enemies[0].ScaledMaxHp);
        Assert.Equal(41, pair.Host.LatestEnemySnapshot!.Enemies[0].CurrentHp);
        Assert.Equal(pair.Host.LatestEnemySnapshot!.StateHash, pair.Client.LatestEnemySnapshot!.StateHash);
    }

    [Fact]
    public async Task NotifyBattleEnded_OutsideBattle_IsSafeNoOp()
    {
        var pair = new SimPair();
        await pair.ConnectAndRunAsync();
        pair.Host.NotifyBattleEnded(99);
        Assert.Equal(CoopSessionState.InRun, pair.Host.State);
    }

    [Fact]
    public async Task AreaTransition_BroadcastsAndUpdatesBoth()
    {
        var pair = new SimPair();
        await pair.ConnectAndRunAsync();
        pair.Host.HostNotifyAreaTransition(1, 2, "Area 2");
        pair.Pump();
        Assert.Equal(1, pair.HostTransitions.Count);
        Assert.Equal(1, pair.ClientTransitions.Count);
        Assert.Equal(2, pair.Client.CurrentAreaIndex);
        Assert.Equal("Area 2", pair.Client.CurrentAreaTitle);
        Assert.Equal(2, pair.Host.CurrentAreaIndex);
    }

    [Fact]
    public async Task AreaTransition_ClientThrows()
    {
        var pair = new SimPair();
        await pair.ConnectAndRunAsync();
        Assert.Throws<InvalidOperationException>(() => pair.Client.HostNotifyAreaTransition(1, 2, "Area 2"));
    }

    [Fact]
    public async Task RunFinished_Victory_RecordsSummaryAndReturnsToLobby()
    {
        var pair = new SimPair();
        await pair.ConnectAndRunAsync();
        pair.Host.HostNotifyRunFinished(true, "boss_defeated", 2, 3);
        pair.Pump();
        Assert.Equal(CoopSessionState.Lobby, pair.Host.State);
        Assert.Equal(CoopSessionState.Lobby, pair.Client.State);
        Assert.Equal(1, pair.HostFinished.Count);
        Assert.Equal(1, pair.ClientFinished.Count);
        Assert.True(pair.Client.LastRunSummary!.Victory);
        Assert.Equal(3, pair.Client.LastRunSummary!.BattlesWon);
        Assert.Equal("boss_defeated", pair.Host.LastRunSummary!.Reason);
    }

    [Fact]
    public async Task RunFinished_AllowsStartingNextRunFromLobby()
    {
        var pair = new SimPair();
        await pair.ConnectAndRunAsync();
        pair.Host.HostNotifyRunFinished(false, "team_defeated", 1, 1);
        pair.Pump();
        pair.Host.RequestStartRun(525252, "D2");
        pair.Pump();
        Assert.Equal(CoopSessionState.InRun, pair.Host.State);
        Assert.Equal(CoopSessionState.InRun, pair.Client.State);
        Assert.Equal(525252, pair.Client.SessionSeed);
    }

    [Fact]
    public async Task ResyncRequest_InRun_ResendsLobbyMapAndNodeRelease()
    {
        var pair = new SimPair();
        await pair.ConnectAndRunAsync();
        pair.Host.RequestMapMove(1, 3, 2, "Shop");
        pair.Host.SetNodeBarrierReady(1, "Shop", 3, 2, true);
        pair.Client.SetNodeBarrierReady(1, "Shop", 3, 2, true);
        pair.Pump();

        pair.Client.RequestResync("run_test");
        pair.Pump();
        Assert.NotNull(pair.Client.LatestMapMove);
        Assert.Equal(1, pair.Client.LatestMapMove!.MoveSeq);
        Assert.NotNull(pair.Client.LatestNodeBarrierRelease);
        Assert.Equal("Shop", pair.Client.LatestNodeBarrierRelease!.NodeType);
        Assert.NotNull(pair.Client.LobbyState);
    }

    [Fact]
    public async Task FullMultiBattleRunLoop_EndToEndInMemory()
    {
        var pair = new SimPair();
        await pair.ConnectAsync();
        pair.Host.UpdateLocalLobbyProfile("Cinder", null, "D1");
        pair.Client.UpdateLocalLobbyProfile("Lisver", null, null);
        pair.Pump();
        pair.Host.RequestStartRun(424242, "D1");
        pair.Pump();

        Assert.Equal("Cinder", pair.Host.LobbyState!.Players[0].CharacterName);
        Assert.Equal("Lisver", pair.Host.LobbyState!.Players[1].CharacterName);

        // Battle 1
        pair.Host.HostInitializeBattle(1, 1, new[] { new BaseEnemyInit(0, "Fly", 8) });
        pair.Pump();
        pair.Host.SubmitCombatIntent(new CombatEffectIntentMessage(1, 1, 1, 0, CombatEffectKind.ForceKill, 0, true, true));
        pair.Pump();
        pair.Host.NotifyBattleEnded(1);
        pair.Client.NotifyBattleEnded(1);
        pair.Pump();

        // BattleReward barrier
        pair.Host.SetNodeBarrierReady(1, "BattleReward", 1, 1, true);
        pair.Pump();
        Assert.Equal(0, pair.HostReleases.Count);
        pair.Client.SetNodeBarrierReady(1, "BattleReward", 1, 1, true);
        pair.Pump();
        Assert.Equal(1, pair.ClientReleases.Count);

        // MapMove Shop + Shop barrier
        pair.Host.RequestMapMove(1, 2, 2, "Shop");
        pair.Pump();
        Assert.Equal("Shop", pair.Client.LatestMapMove!.TileType);
        pair.Host.SetNodeBarrierReady(2, "Shop", 2, 2, true);
        pair.Client.SetNodeBarrierReady(2, "Shop", 2, 2, true);
        pair.Pump();
        Assert.Equal(2, pair.ClientReleases.Count);

        // MapMove Event + Event barrier
        pair.Host.RequestMapMove(1, 3, 3, "Event");
        pair.Pump();
        pair.Host.SetNodeBarrierReady(3, "Event", 3, 3, true);
        pair.Client.SetNodeBarrierReady(3, "Event", 3, 3, true);
        pair.Pump();
        Assert.Equal(3, pair.ClientReleases.Count);

        // Battle 2 Boss
        pair.Host.HostInitializeBattle(2, 1, new[] { new BaseEnemyInit(0, "Boss", 20) });
        pair.Pump();
        Assert.Equal(41, pair.Client.LatestEnemySnapshot!.Enemies[0].ScaledMaxHp);
        pair.Host.SubmitCombatIntent(new CombatEffectIntentMessage(2, 1, 2, 0, CombatEffectKind.ForceKill, 0, true, true));
        pair.Pump();
        pair.Host.NotifyBattleEnded(2);
        pair.Client.NotifyBattleEnded(2);
        pair.Pump();

        // AreaFinish barrier
        pair.Host.SetNodeBarrierReady(4, "AreaFinish", 4, 4, true);
        pair.Client.SetNodeBarrierReady(4, "AreaFinish", 4, 4, true);
        pair.Pump();
        Assert.Equal(4, pair.ClientReleases.Count);

        // AreaTransition 1 -> 2
        pair.Host.HostNotifyAreaTransition(1, 2, "Area 2");
        pair.Pump();
        Assert.Equal(2, pair.Client.CurrentAreaIndex);

        // RunFinished Victory
        pair.Host.HostNotifyRunFinished(true, "area2_cleared", 2, 2);
        pair.Pump();
        Assert.Equal(CoopSessionState.Lobby, pair.Client.State);
        Assert.True(pair.Client.LastRunSummary!.Victory);
        Assert.Equal(2, pair.Client.LastRunSummary!.BattlesWon);
    }

    [Fact]
    public async Task FullRunLoop_WithDifferentCharacterCombinations()
    {
        string[][] combos =
        {
            new[] { "Cinder", "Nera" },
            new[] { "Mango", "Lisver" },
            new[] { "Nera", "Mango" },
        };
        foreach (string[] combo in combos)
        {
            var pair = new SimPair();
            await pair.ConnectAsync();
            Assert.True(pair.Host.UpdateLocalLobbyProfile(combo[0], null, null));
            Assert.True(pair.Client.UpdateLocalLobbyProfile(combo[1], null, null));
            pair.Pump();
            Assert.Equal(combo[0], pair.Client.LobbyState!.Players[0].CharacterName);
            Assert.Equal(combo[1], pair.Host.LobbyState!.Players[1].CharacterName);
        }
    }
}
