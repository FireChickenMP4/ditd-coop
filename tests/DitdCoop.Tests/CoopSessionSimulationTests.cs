using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Threading.Tasks;
using DitdCoop.Core;
using DitdCoop.Protocol;
using DitdCoop.Transport.Lan;

namespace DitdCoop.Tests;

public class CoopSessionSimulationTests
{
    private sealed class SimPair
    {
        public InMemoryTransportPair Transports { get; } = new();
        public CoopSession Host { get; }
        public CoopSession Client { get; }

        public List<LobbyStateMessage> HostLobbies { get; } = new();
        public List<LobbyStateMessage> ClientLobbies { get; } = new();
        public List<string> HostRejections { get; } = new();
        public List<string> ClientRejections { get; } = new();
        public List<RunStartMessage> HostRuns { get; } = new();
        public List<RunStartMessage> ClientRuns { get; } = new();
        public List<BattleInitMessage> HostBattleInits { get; } = new();
        public List<BattleInitMessage> ClientBattleInits { get; } = new();
        public List<EnemyStateDeltaMessage> HostDeltas { get; } = new();
        public List<EnemyStateDeltaMessage> ClientDeltas { get; } = new();
        public List<TurnBarrierReleaseMessage> HostTurnReleases { get; } = new();
        public List<TurnBarrierReleaseMessage> ClientTurnReleases { get; } = new();
        public List<TurnBarrierReleaseMessage> HostNextTurns { get; } = new();
        public List<TurnBarrierReleaseMessage> ClientNextTurns { get; } = new();
        public List<TeammateStatusMessage> HostStatuses { get; } = new();
        public List<TeammateStatusMessage> ClientStatuses { get; } = new();

        public SimPair()
        {
            Host = new CoopSession(Transports.HostEnd, isHost: true, "HostPlayer");
            Client = new CoopSession(Transports.ClientEnd, isHost: false, "ClientPlayer");

            Host.LobbyUpdated += HostLobbies.Add;
            Client.LobbyUpdated += ClientLobbies.Add;
            Host.HandshakeRejected += HostRejections.Add;
            Client.HandshakeRejected += ClientRejections.Add;
            Host.RunStartReceived += HostRuns.Add;
            Client.RunStartReceived += ClientRuns.Add;
            Host.BattleInitialized += HostBattleInits.Add;
            Client.BattleInitialized += ClientBattleInits.Add;
            Host.EnemyStateUpdated += HostDeltas.Add;
            Client.EnemyStateUpdated += ClientDeltas.Add;
            Host.TurnResolutionReleased += HostTurnReleases.Add;
            Client.TurnResolutionReleased += ClientTurnReleases.Add;
            Host.NextTurnReleased += HostNextTurns.Add;
            Client.NextTurnReleased += ClientNextTurns.Add;
            Host.TeammateStatusReceived += HostStatuses.Add;
            Client.TeammateStatusReceived += ClientStatuses.Add;
        }

        public async Task ConnectAsync()
        {
            await Host.StartAsync();
            await Client.StartAsync();
            Pump();
        }

        public void Pump()
        {
            // 内存传输同步入队，多泵几轮保证双向消息完全结算
            for (int i = 0; i < 8; i++)
            {
                Host.Tick();
                Client.Tick();
            }
        }
    }

    private static BaseEnemyInit Fly(int baseHp = 8) => new(0, "Fly", baseHp);

    private static CombatEffectIntentMessage DamageIntent(
        int battleId,
        int turn,
        int sourcePlayerId,
        int amount,
        int enemyIndex = 0) =>
        new(battleId, turn, sourcePlayerId, enemyIndex, CombatEffectKind.Damage, amount, false, false);

    [Fact]
    public async Task Handshake_InMemory_LobbyContainsHostAndClientWithAssignedIds()
    {
        var pair = new SimPair();
        await pair.ConnectAsync();

        Assert.Equal(CoopSessionState.Lobby, pair.Host.State);
        Assert.Equal(CoopSessionState.Lobby, pair.Client.State);
        Assert.Equal(1, pair.Host.LocalPlayerId.Value);
        Assert.Equal(2, pair.Client.LocalPlayerId.Value);
        Assert.True(pair.Host.RemoteConnected);
        Assert.True(pair.Client.RemoteConnected);

        Assert.NotNull(pair.Host.LobbyState);
        Assert.NotNull(pair.Client.LobbyState);
        Assert.Equal(2, pair.Host.LobbyState!.Players.Count);
        Assert.Equal(2, pair.Client.LobbyState!.Players.Count);
        Assert.Equal(2, pair.Host.LobbyState!.MaxPlayers);
        Assert.Equal("HostPlayer", pair.Host.LobbyState!.Players[0].Name);
        Assert.Equal("ClientPlayer", pair.Host.LobbyState!.Players[1].Name);
        Assert.Equal(2, pair.Host.LobbyState!.AttackOrder.Count);
        Assert.Equal(1, pair.Host.LobbyState!.AttackOrder[0]);
        Assert.Equal(2, pair.Host.LobbyState!.AttackOrder[1]);

        Assert.True(pair.HostLobbies.Count >= 2);
        Assert.True(pair.ClientLobbies.Count >= 1);
        Assert.Equal(0, pair.HostRejections.Count);
        Assert.Equal(0, pair.ClientRejections.Count);
    }

    [Fact]
    public async Task Handshake_VersionMismatch_RejectedWithReasonAndAck()
    {
        var transports = new InMemoryTransportPair();
        var host = new CoopSession(transports.HostEnd, isHost: true, "HostPlayer");
        var rejections = new List<string>();
        host.HandshakeRejected += rejections.Add;

        await host.StartAsync();
        await transports.ClientEnd.StartAsync();

        var badHello = new HelloMessage
        {
            ProtocolVersion = "9.9.9",
            TargetGameVersion = ProtocolVersions.TargetGameVersion,
            FrameworkVersion = ProtocolVersions.FrameworkVersion,
            CoopVersion = ProtocolVersions.CoopVersion,
            PlayerName = "BadClient",
        };
        var envelope = new NetEnvelope
        {
            MsgType = MessageTypes.Hello,
            Seq = 1,
            SenderId = 0,
            PayloadJson = EnvelopeCodec.EncodePayload(badHello),
        };
        await transports.ClientEnd.SendAsync(EnvelopeCodec.EncodeEnvelope(envelope));

        host.Tick();

        Assert.Equal(1, rejections.Count);
        Assert.True(rejections[0].Contains("protocol_version"), rejections[0]);
        Assert.False(host.RemoteConnected);
        Assert.Equal(1, host.LobbyState!.Players.Count);
        Assert.True(host.LastError != null && host.LastError.Contains("protocol_version"), host.LastError);

        Assert.True(transports.ClientEnd.TryDequeue(out byte[] ackFrame));
        NetEnvelope ackEnvelope = EnvelopeCodec.DecodeEnvelope(ackFrame);
        Assert.Equal(MessageTypes.HelloAck, ackEnvelope.MsgType);
        HelloAckMessage ack = EnvelopeCodec.DecodePayload<HelloAckMessage>(ackEnvelope.PayloadJson);
        Assert.False(ack.Accepted);
        Assert.True(ack.RejectReason.Contains("protocol_version"), ack.RejectReason);
        Assert.Equal(0, ack.AssignedPlayerId);
    }

    [Fact]
    public async Task RequestStartRun_BroadcastsSeedAndBothSidesRaiseRunStart()
    {
        var pair = new SimPair();
        await pair.ConnectAsync();

        pair.Host.RequestStartRun(424242);
        pair.Pump();

        Assert.Equal(424242, pair.Host.SessionSeed);
        Assert.Equal(424242, pair.Client.SessionSeed);
        Assert.Equal(1, pair.HostRuns.Count);
        Assert.Equal(1, pair.ClientRuns.Count);
        Assert.Equal(424242, pair.HostRuns[0].SessionSeed);
        Assert.Equal(424242, pair.ClientRuns[0].SessionSeed);
        Assert.Equal("D1", pair.ClientRuns[0].Difficulty);
        Assert.Equal(2, pair.ClientRuns[0].Players.Count);
        Assert.Equal(CoopSessionState.InRun, pair.Host.State);
        Assert.Equal(CoopSessionState.InRun, pair.Client.State);

        // 重复开局应在状态机层被拒绝，避免双端重复触发 RunStart
        Assert.Throws<InvalidOperationException>(() => pair.Host.RequestStartRun(1234));
        Assert.Equal(1, pair.HostRuns.Count);
        Assert.Equal(1, pair.ClientRuns.Count);
    }

    [Fact]
    public async Task RequestStartRun_InvalidSeedOrNonHostCall_IsRejected()
    {
        var pair = new SimPair();
        await pair.ConnectAsync();

        Assert.Throws<ArgumentException>(() => pair.Host.RequestStartRun(-1));
        Assert.Throws<ArgumentException>(() => pair.Host.RequestStartRun(999));
        Assert.Throws<InvalidOperationException>(() => pair.Client.RequestStartRun(1234));
        Assert.Equal(0, pair.HostRuns.Count);
        Assert.Equal(0, pair.ClientRuns.Count);
    }

    [Fact]
    public async Task HostInitializeBattle_ScalesFlyToSeventeenOnBothEnds()
    {
        var pair = new SimPair();
        await pair.ConnectAsync();
        pair.Host.RequestStartRun(424242);
        pair.Pump();

        pair.Host.HostInitializeBattle(7, 1, new[] { Fly(8) });
        pair.Pump();

        Assert.Equal(1, pair.HostBattleInits.Count);
        Assert.Equal(1, pair.ClientBattleInits.Count);
        Assert.NotNull(pair.Host.LatestEnemySnapshot);
        Assert.NotNull(pair.Client.LatestEnemySnapshot);

        Assert.Equal(7, pair.Host.LatestEnemySnapshot!.BattleId);
        Assert.Equal(7, pair.Client.LatestEnemySnapshot!.BattleId);
        Assert.Equal(1, pair.Host.LatestEnemySnapshot!.Enemies.Count);
        Assert.Equal(1, pair.Client.LatestEnemySnapshot!.Enemies.Count);
        Assert.Equal(17, pair.Host.LatestEnemySnapshot!.Enemies[0].ScaledMaxHp);
        Assert.Equal(17, pair.Host.LatestEnemySnapshot!.Enemies[0].CurrentHp);
        Assert.Equal(17, pair.Client.LatestEnemySnapshot!.Enemies[0].ScaledMaxHp);
        Assert.Equal(17, pair.Client.LatestEnemySnapshot!.Enemies[0].CurrentHp);
        Assert.Equal(pair.Host.LatestEnemySnapshot!.StateHash, pair.Client.LatestEnemySnapshot!.StateHash);

        Assert.Equal(CoopSessionState.InBattle, pair.Host.State);
        Assert.Equal(CoopSessionState.InBattle, pair.Client.State);
        Assert.Equal(1, pair.Host.CurrentTurnNumber);
        Assert.Equal(1, pair.Client.CurrentTurnNumber);
        Assert.True(pair.HostDeltas.Count >= 1);
        Assert.True(pair.ClientDeltas.Count >= 1);
    }

    [Fact]
    public async Task TurnBarrier_ClientReadyAloneDoesNotRelease_ThenBothReadyReleasesAndCancelWorks()
    {
        var pair = new SimPair();
        await pair.ConnectAsync();
        pair.Host.RequestStartRun(424242);
        pair.Pump();
        pair.Host.HostInitializeBattle(7, 1, new[] { Fly(8) });
        pair.Pump();

        // 取消就绪链路：Client 先 Ready 再取消，不应残留 Ready
        pair.Client.SetTurnReady(7, 1, true);
        pair.Pump();
        Assert.Equal(0, pair.HostTurnReleases.Count);
        Assert.Equal(0, pair.ClientTurnReleases.Count);

        pair.Client.SetTurnReady(7, 1, false);
        pair.Pump();

        pair.Host.SetTurnReady(7, 1, true);
        pair.Pump();
        Assert.Equal(0, pair.HostTurnReleases.Count);
        Assert.Equal(0, pair.ClientTurnReleases.Count);

        // Client 重新就绪 + Host 已就绪 -> 双方同时释放
        pair.Client.SetTurnReady(7, 1, true);
        pair.Pump();
        Assert.Equal(1, pair.HostTurnReleases.Count);
        Assert.Equal(1, pair.ClientTurnReleases.Count);
        Assert.Equal(TurnBarrierPhase.SelectReady, pair.HostTurnReleases[0].Phase);
        Assert.Equal(TurnBarrierPhase.SelectReady, pair.ClientTurnReleases[0].Phase);
        Assert.Equal(1, pair.ClientTurnReleases[0].NextTurnNumber);
        Assert.Equal(17, pair.ClientTurnReleases[0].Enemies[0].CurrentHp);

        // 释放后延迟到达的旧 SelectReady 消息不得再次触发释放或重置 EndTurn 屏障
        pair.Client.SetTurnReady(7, 1, true);
        pair.Pump();
        Assert.Equal(1, pair.HostTurnReleases.Count);
        Assert.Equal(1, pair.ClientTurnReleases.Count);
    }

    [Fact]
    public async Task TurnBarrier_FabricatedPlayerId_IsOverriddenByEnvelopeSender()
    {
        var pair = new SimPair();
        await pair.ConnectAsync();
        pair.Host.RequestStartRun(424242);
        pair.Pump();
        pair.Host.HostInitializeBattle(7, 1, new[] { Fly(8) });
        pair.Pump();

        // Client 在载荷中冒充 Host(1) 发送 Ready，但信封 SenderId 仍为 Client(2)
        var fake = new TurnBarrierMessage(7, 1, TurnBarrierPhase.SelectReady, 1, true, string.Empty);
        var envelope = new NetEnvelope
        {
            MsgType = MessageTypes.TurnBarrier,
            Seq = 999,
            SenderId = 2,
            PayloadJson = EnvelopeCodec.EncodePayload(fake),
        };
        await pair.Transports.ClientEnd.SendAsync(EnvelopeCodec.EncodeEnvelope(envelope));
        pair.Pump();
        Assert.Equal(0, pair.HostTurnReleases.Count);

        pair.Host.SetTurnReady(7, 1, true);
        pair.Pump();
        Assert.Equal(1, pair.HostTurnReleases.Count);
        Assert.Equal(1, pair.ClientTurnReleases.Count);
    }

    [Fact]
    public async Task CombatIntents_HostAndClientShareLedgerPath_HpSynchronizedOnBothEnds()
    {
        var pair = new SimPair();
        await pair.ConnectAsync();
        pair.Host.RequestStartRun(424242);
        pair.Pump();
        pair.Host.HostInitializeBattle(7, 1, new[] { Fly(8) });
        pair.Pump();

        pair.Host.SubmitCombatIntent(DamageIntent(7, 1, 1, 6));
        pair.Pump();
        Assert.Equal(11, pair.Host.LatestEnemySnapshot!.Enemies[0].CurrentHp);
        Assert.Equal(11, pair.Client.LatestEnemySnapshot!.Enemies[0].CurrentHp);

        pair.Client.SubmitCombatIntent(DamageIntent(7, 1, 2, 6));
        pair.Pump();
        Assert.Equal(5, pair.Host.LatestEnemySnapshot!.Enemies[0].CurrentHp);
        Assert.Equal(5, pair.Client.LatestEnemySnapshot!.Enemies[0].CurrentHp);
        Assert.Equal(pair.Host.LatestEnemySnapshot!.StateHash, pair.Client.LatestEnemySnapshot!.StateHash);
        Assert.Equal(pair.Host.LatestEnemySnapshot!.Revision, pair.Client.LatestEnemySnapshot!.Revision);
        Assert.Equal(3L, pair.Host.LatestEnemySnapshot!.Revision);

        // 初始 BattleInit 的初始 Delta 与两次伤害更新各触发一次，共三次
        Assert.Equal(3, pair.HostDeltas.Count);
        Assert.Equal(3, pair.ClientDeltas.Count);
    }

    [Fact]
    public async Task FullFirstBattleSimulation_SynchronizesRunBarrierCombatTurnAndKill()
    {
        // 步骤 1：握手建房
        var pair = new SimPair();
        await pair.ConnectAsync();
        Assert.Equal(CoopSessionState.Lobby, pair.Host.State);
        Assert.Equal(CoopSessionState.Lobby, pair.Client.State);
        Assert.Equal(2, pair.Host.LobbyState!.Players.Count);

        // 步骤 2：下发种子 424242
        pair.Host.RequestStartRun(424242);
        pair.Pump();
        Assert.Equal(424242, pair.Host.SessionSeed);
        Assert.Equal(424242, pair.Client.SessionSeed);
        Assert.Equal(1, pair.HostRuns.Count);
        Assert.Equal(1, pair.ClientRuns.Count);

        // 步骤 3：首战 Fly(8) 按双人 2n+1 缩放为 17
        const int battleId = 101;
        pair.Host.HostInitializeBattle(battleId, 1, new[] { Fly(8) });
        pair.Pump();
        Assert.Equal(17, pair.Host.LatestEnemySnapshot!.Enemies[0].ScaledMaxHp);
        Assert.Equal(17, pair.Host.LatestEnemySnapshot!.Enemies[0].CurrentHp);
        Assert.Equal(17, pair.Client.LatestEnemySnapshot!.Enemies[0].ScaledMaxHp);
        Assert.Equal(17, pair.Client.LatestEnemySnapshot!.Enemies[0].CurrentHp);

        // 步骤 4：Client 先 Ready，双方均不释放
        pair.Client.SetTurnReady(battleId, 1, true);
        pair.Pump();
        Assert.Equal(0, pair.HostTurnReleases.Count);
        Assert.Equal(0, pair.ClientTurnReleases.Count);

        // 步骤 5：Host Ready 后双方同时收到释放
        pair.Host.SetTurnReady(battleId, 1, true);
        pair.Pump();
        Assert.Equal(1, pair.HostTurnReleases.Count);
        Assert.Equal(1, pair.ClientTurnReleases.Count);
        Assert.Equal(TurnBarrierPhase.SelectReady, pair.ClientTurnReleases[0].Phase);

        // 步骤 6：Host 6 点 + Client 6 点伤害 -> Fly HP = 5
        pair.Host.SubmitCombatIntent(DamageIntent(battleId, 1, 1, 6));
        pair.Pump();
        pair.Client.SubmitCombatIntent(DamageIntent(battleId, 1, 2, 6));
        pair.Pump();
        Assert.Equal(5, pair.Host.LatestEnemySnapshot!.Enemies[0].CurrentHp);
        Assert.Equal(5, pair.Client.LatestEnemySnapshot!.Enemies[0].CurrentHp);
        Assert.False(pair.Client.LatestEnemySnapshot!.Enemies[0].IsDead);

        // 步骤 7：双方上报结束回合 -> 同步进入 Turn 2
        pair.Client.ReportTurnEnded(battleId, 1, pair.Client.LatestEnemySnapshot!.StateHash);
        pair.Pump();
        Assert.Equal(0, pair.HostNextTurns.Count);
        Assert.Equal(0, pair.ClientNextTurns.Count);

        pair.Host.ReportTurnEnded(battleId, 1, pair.Host.LatestEnemySnapshot!.StateHash);
        pair.Pump();
        Assert.Equal(1, pair.HostNextTurns.Count);
        Assert.Equal(1, pair.ClientNextTurns.Count);
        Assert.Equal(2, pair.HostNextTurns[0].NextTurnNumber);
        Assert.Equal(2, pair.ClientNextTurns[0].NextTurnNumber);
        Assert.Equal(TurnBarrierPhase.EndTurn, pair.ClientNextTurns[0].Phase);
        Assert.Equal(2, pair.Host.CurrentTurnNumber);
        Assert.Equal(2, pair.Client.CurrentTurnNumber);
        Assert.Equal(5, pair.Host.LatestEnemySnapshot!.Enemies[0].CurrentHp);
        Assert.Equal(5, pair.Client.LatestEnemySnapshot!.Enemies[0].CurrentHp);
        Assert.Equal(pair.Host.LatestEnemySnapshot!.StateHash, pair.Client.LatestEnemySnapshot!.StateHash);

        // 过期回合意图应被 Host 忽略，不得作用到 Turn 2
        pair.Host.SubmitCombatIntent(DamageIntent(battleId, 1, 1, 5));
        pair.Pump();
        Assert.Equal(5, pair.Host.LatestEnemySnapshot!.Enemies[0].CurrentHp);
        Assert.Equal(3L, pair.Host.LatestEnemySnapshot!.Revision);

        // 步骤 8：Turn 2 双方再打伤害击杀 Fly -> 两端同步死亡与胜利标记
        pair.Host.SubmitCombatIntent(DamageIntent(battleId, 2, 1, 3));
        pair.Pump();
        Assert.Equal(2, pair.Host.LatestEnemySnapshot!.Enemies[0].CurrentHp);
        Assert.Equal(2, pair.Client.LatestEnemySnapshot!.Enemies[0].CurrentHp);

        pair.Client.SubmitCombatIntent(DamageIntent(battleId, 2, 2, 2));
        pair.Pump();
        EnemyStateDto hostEnemy = pair.Host.LatestEnemySnapshot!.Enemies[0];
        EnemyStateDto clientEnemy = pair.Client.LatestEnemySnapshot!.Enemies[0];
        Assert.Equal(0, hostEnemy.CurrentHp);
        Assert.Equal(0, clientEnemy.CurrentHp);
        Assert.True(hostEnemy.IsDead);
        Assert.True(clientEnemy.IsDead);
        Assert.True(pair.Host.LatestEnemySnapshot!.AllEnemiesDefeated);
        Assert.True(pair.Client.LatestEnemySnapshot!.AllEnemiesDefeated);
        Assert.Equal(pair.Host.LatestEnemySnapshot!.StateHash, pair.Client.LatestEnemySnapshot!.StateHash);
        Assert.Equal(5L, pair.Host.LatestEnemySnapshot!.Revision);
        Assert.Equal(5L, pair.Client.LatestEnemySnapshot!.Revision);
    }

    [Fact]
    public async Task PublishLocalStatus_SendsToPeerAndUpdatesLocalRecord()
    {
        var pair = new SimPair();
        await pair.ConnectAsync();

        var hostStatus = new TeammateStatusMessage(1, 20, 20, 3, 2, 4, 1, false, true);
        pair.Host.PublishLocalStatus(hostStatus);
        pair.Pump();

        Assert.Equal(20, pair.Host.Teammates[1].Hp);
        Assert.NotNull(pair.Client.Teammates[1]);
        Assert.Equal(20, pair.Client.Teammates[1].Hp);
        Assert.Equal(3, pair.Client.Teammates[1].Block);
        Assert.Equal(1, pair.ClientStatuses.Count);
        Assert.Equal(1, pair.ClientStatuses[0].PlayerId);

        var clientStatus = new TeammateStatusMessage(2, 14, 20, 0, 1, 3, 2, false, false);
        pair.Client.PublishLocalStatus(clientStatus);
        pair.Pump();

        Assert.Equal(14, pair.Client.Teammates[2].Hp);
        Assert.Equal(14, pair.Host.Teammates[2].Hp);
        Assert.Equal(1, pair.HostStatuses.Count);
        Assert.Equal(2, pair.HostStatuses[0].PlayerId);
    }

    [Fact]
    public async Task LanTcpTransport_Loopback_HandshakeAndFirstBattleSync()
    {
        await using LanTcpTransport hostTransport = LanTcpTransport.CreateHost(IPAddress.Loopback, 0);
        var host = new CoopSession(hostTransport, isHost: true, "HostPlayer");
        var hostRuns = new List<RunStartMessage>();
        var clientRuns = new List<RunStartMessage>();
        host.RunStartReceived += hostRuns.Add;

        await host.StartAsync();
        Assert.True(hostTransport.BoundPort > 0, "host should expose assigned loopback port");

        await using LanTcpTransport clientTransport = LanTcpTransport.CreateClient("127.0.0.1", hostTransport.BoundPort);
        var client = new CoopSession(clientTransport, isHost: false, "ClientPlayer");
        client.RunStartReceived += clientRuns.Add;

        await client.StartAsync();

        await PumpUntilAsync(
            () => host.RemoteConnected && client.RemoteConnected
                && host.LobbyState?.Players.Count == 2
                && client.LobbyState?.Players.Count == 2
                && client.LocalPlayerId.Value == 2,
            host,
            client,
            5000,
            "tcp handshake and lobby sync");

        host.RequestStartRun(424242);
        await PumpUntilAsync(
            () => hostRuns.Count == 1 && clientRuns.Count == 1 && client.SessionSeed == 424242,
            host,
            client,
            5000,
            "tcp run start sync");

        host.HostInitializeBattle(55, 1, new[] { Fly(8) });
        await PumpUntilAsync(
            () => host.LatestEnemySnapshot?.Enemies.Count == 1
                && client.LatestEnemySnapshot?.Enemies.Count == 1
                && client.LatestEnemySnapshot!.Enemies[0].ScaledMaxHp == 17,
            host,
            client,
            5000,
            "tcp battle init sync");

        Assert.Equal(17, host.LatestEnemySnapshot!.Enemies[0].CurrentHp);
        Assert.Equal(17, client.LatestEnemySnapshot!.Enemies[0].CurrentHp);
        Assert.Equal(host.LatestEnemySnapshot!.StateHash, client.LatestEnemySnapshot!.StateHash);

        host.SubmitCombatIntent(DamageIntent(55, 1, 1, 5));
        await PumpUntilAsync(
            () => client.LatestEnemySnapshot?.Enemies[0].CurrentHp == 12,
            host,
            client,
            5000,
            "tcp damage delta sync");

        Assert.Equal(12, host.LatestEnemySnapshot!.Enemies[0].CurrentHp);
        Assert.Equal(host.LatestEnemySnapshot!.StateHash, client.LatestEnemySnapshot!.StateHash);

        await client.StopAsync();
        await host.StopAsync();
        Assert.Equal(CoopSessionState.Disconnected, client.State);
        Assert.Equal(CoopSessionState.Disconnected, host.State);
    }

    [Fact]
    public async Task ResyncRequest_HostRebroadcastsLatestDeltaAndReleasedBarrier()
    {
        var pair = new SimPair();
        await pair.ConnectAsync();
        pair.Host.RequestStartRun(424242);
        pair.Pump();
        pair.Host.HostInitializeBattle(7, 1, new[] { Fly(8) });
        pair.Pump();
        pair.Host.SubmitCombatIntent(DamageIntent(7, 1, 1, 6));
        pair.Pump();
        Assert.Equal(11, pair.Client.LatestEnemySnapshot!.Enemies[0].CurrentHp);

        // Client Ready 后宿主先接收，但宿主未 Ready，屏障暂不释放
        pair.Client.SetTurnReady(7, 1, true);
        pair.Host.Tick();
        Assert.Equal(0, pair.HostTurnReleases.Count);

        // 宿主 Ready 触发释放，但模拟 Client 丢失释放帧
        pair.Host.SetTurnReady(7, 1, true);
        Assert.Equal(1, pair.HostTurnReleases.Count);
        while (pair.Transports.ClientEnd.TryDequeue(out _)) { }
        pair.Client.Tick();
        Assert.Equal(0, pair.ClientTurnReleases.Count);

        int deltasBefore = pair.ClientDeltas.Count;
        pair.Client.RequestResync("test");
        pair.Pump();

        Assert.True(pair.ClientDeltas.Count > deltasBefore, "resync should rebroadcast enemy delta");
        Assert.Equal(1, pair.ClientTurnReleases.Count);
        Assert.Equal(7, pair.ClientTurnReleases[0].BattleId);
        Assert.Equal(TurnBarrierPhase.SelectReady, pair.ClientTurnReleases[0].Phase);
        Assert.Equal(11, pair.Client.LatestEnemySnapshot!.Enemies[0].CurrentHp);
    }

    [Fact]
    public async Task ResendPendingBarrierState_RecoversLostRelease_AndIsIdempotent()
    {
        var pair = new SimPair();
        await pair.ConnectAsync();
        pair.Host.RequestStartRun(424242);
        pair.Pump();
        pair.Host.HostInitializeBattle(7, 1, new[] { Fly(8) });
        pair.Pump();

        pair.Client.SetTurnReady(7, 1, true);
        pair.Host.Tick();

        // 未释放前重复重发屏障不得触发重复释放
        pair.Client.ResendPendingBarrierState();
        pair.Pump();
        Assert.Equal(0, pair.HostTurnReleases.Count);
        Assert.Equal(0, pair.ClientTurnReleases.Count);

        pair.Host.SetTurnReady(7, 1, true);
        Assert.Equal(1, pair.HostTurnReleases.Count);

        // 模拟 Client 丢失释放帧，再由幂等重发找回
        while (pair.Transports.ClientEnd.TryDequeue(out _)) { }
        pair.Client.Tick();
        Assert.Equal(0, pair.ClientTurnReleases.Count);

        pair.Client.ResendPendingBarrierState();
        pair.Pump();
        Assert.Equal(1, pair.ClientTurnReleases.Count);
        Assert.Equal(TurnBarrierPhase.SelectReady, pair.ClientTurnReleases[0].Phase);

        // 已释放后再次重发不应重复触发或破坏后续 EndTurn 屏障
        pair.Client.ResendPendingBarrierState();
        pair.Pump();
        Assert.Equal(1, pair.ClientTurnReleases.Count);
        Assert.Equal(1, pair.HostTurnReleases.Count);

        pair.Client.ReportTurnEnded(7, 1, pair.Client.LatestEnemySnapshot!.StateHash);
        pair.Host.Tick();
        Assert.Equal(0, pair.ClientNextTurns.Count);
        pair.Host.ReportTurnEnded(7, 1, pair.Host.LatestEnemySnapshot!.StateHash);
        pair.Pump();
        Assert.Equal(1, pair.ClientNextTurns.Count);
        Assert.Equal(2, pair.ClientNextTurns[0].NextTurnNumber);
        Assert.Equal(2, pair.Client.CurrentTurnNumber);
    }

    [Fact]
    public async Task HeartbeatTimeout_RaisesPeerDisconnected_AndMarksRemoteDisconnected()
    {
        var pair = new SimPair();
        await pair.ConnectAsync();

        var hostDisconnects = new List<string>();
        pair.Host.PeerDisconnected += hostDisconnects.Add;

        FieldInfo? field = typeof(CoopSession).GetField(
            "_lastPeerActivityUtcMs",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field, "_lastPeerActivityUtcMs field not found");
        long stale = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - CoopSession.HeartbeatTimeoutMs - 1000;
        field!.SetValue(pair.Host, stale);

        pair.Host.Tick();

        Assert.Equal(1, hostDisconnects.Count);
        Assert.Equal("heartbeat_timeout", hostDisconnects[0]);
        Assert.False(pair.Host.RemoteConnected);
        Assert.Equal(CoopSessionState.Disconnected, pair.Host.State);
        Assert.Equal(1, pair.Host.LobbyState!.Players.Count);
        Assert.False(pair.Transports.HostEnd.IsConnected);
        Assert.True(pair.Host.PeerDisconnectedReason == "heartbeat_timeout", pair.Host.PeerDisconnectedReason);

        // 重复 Tick 不得重复触发断线事件
        pair.Host.Tick();
        Assert.Equal(1, hostDisconnects.Count);
    }

    [Fact]
    public async Task Client_HelloSentOnMainThreadTick_NotBackgroundStartAsync()
    {
        var pair = new SimPair();
        await pair.Host.StartAsync();
        await pair.Client.StartAsync();

        // 后台 StartAsync 只完成传输建连，不得代替主线程发送 Hello
        pair.Host.Tick();
        Assert.False(pair.Host.RemoteConnected);
        Assert.Equal(1, pair.Host.LobbyState!.Players.Count);
        Assert.True(pair.Client.State != CoopSessionState.Lobby);

        // 主线程首个 Tick 才发送 Hello 并推动握手完成
        pair.Client.Tick();
        pair.Pump();
        Assert.True(pair.Host.RemoteConnected);
        Assert.True(pair.Client.RemoteConnected);
        Assert.Equal(CoopSessionState.Lobby, pair.Client.State);
        Assert.Equal(2, pair.Host.LobbyState!.Players.Count);
        Assert.Equal(2, pair.Client.LocalPlayerId.Value);
    }

    [Fact]
    public async Task Client_IgnoresStaleBattleOrTurnBarrierRelease()
    {
        var pair = new SimPair();
        await pair.ConnectAsync();
        pair.Host.RequestStartRun(424242);
        pair.Pump();
        pair.Host.HostInitializeBattle(7, 1, new[] { Fly(8) });
        pair.Pump();

        pair.Client.SetTurnReady(7, 1, true);
        pair.Host.SetTurnReady(7, 1, true);
        pair.Pump();
        Assert.Equal(1, pair.ClientTurnReleases.Count);

        pair.Client.ReportTurnEnded(7, 1, pair.Client.LatestEnemySnapshot!.StateHash);
        pair.Host.ReportTurnEnded(7, 1, pair.Host.LatestEnemySnapshot!.StateHash);
        pair.Pump();
        Assert.Equal(1, pair.ClientNextTurns.Count);
        Assert.Equal(2, pair.Client.CurrentTurnNumber);

        var deadEnemies = new List<EnemyStateDto>
        {
            new EnemyStateDto(0, "Fly", 8, 17, 0, 0, true),
        };
        var staleBattle = new TurnBarrierReleaseMessage(
            6, 2, TurnBarrierPhase.SelectReady, 2, deadEnemies, "stale_battle");
        await SendFromHostAsync(pair.Transports, MessageTypes.TurnBarrierRelease, staleBattle);
        pair.Client.Tick();

        var staleTurn = new TurnBarrierReleaseMessage(
            7, 0, TurnBarrierPhase.SelectReady, 1, deadEnemies, "stale_turn");
        await SendFromHostAsync(pair.Transports, MessageTypes.TurnBarrierRelease, staleTurn);
        pair.Client.Tick();

        Assert.Equal(1, pair.ClientTurnReleases.Count);
        Assert.Equal(2, pair.Client.CurrentTurnNumber);
        Assert.Equal(17, pair.Client.LatestEnemySnapshot!.Enemies[0].CurrentHp);
        Assert.False(pair.Client.LatestEnemySnapshot!.Enemies[0].IsDead);
    }

    [Fact]
    public async Task StopAsync_ClearsSessionCachesAndReleasedBarriers()
    {
        var pair = new SimPair();
        await pair.ConnectAsync();
        pair.Host.RequestStartRun(424242);
        pair.Pump();
        pair.Host.HostInitializeBattle(7, 1, new[] { Fly(8) });
        pair.Pump();
        pair.Host.SubmitCombatIntent(DamageIntent(7, 1, 1, 3));
        pair.Pump();
        pair.Host.PublishLocalStatus(new TeammateStatusMessage(1, 20, 20, 0, 1, 1, 0, false, true));
        pair.Client.PublishLocalStatus(new TeammateStatusMessage(2, 18, 20, 0, 1, 1, 0, false, false));
        pair.Pump();
        pair.Host.SetTurnReady(7, 1, true);
        pair.Client.SetTurnReady(7, 1, true);
        pair.Pump();
        // 制造一个仍在等待的 EndTurn 屏障，验证 StopAsync 也会清理
        pair.Client.ReportTurnEnded(7, 1, pair.Client.LatestEnemySnapshot!.StateHash);
        pair.Host.Tick();
        Assert.NotNull(GetPrivateField(pair.Client, "_pendingBarrier"));
        Assert.True(pair.Host.Teammates.Count > 0);
        Assert.NotNull(pair.Host.LatestEnemySnapshot);

        await pair.Host.StopAsync();
        await pair.Client.StopAsync();

        Assert.Equal(CoopSessionState.Disconnected, pair.Host.State);
        Assert.Equal(CoopSessionState.Disconnected, pair.Client.State);
        Assert.False(pair.Host.RemoteConnected);
        Assert.False(pair.Client.RemoteConnected);
        Assert.Null(pair.Host.LatestEnemySnapshot);
        Assert.Null(pair.Host.LobbyState);
        Assert.Equal(0, pair.Host.Teammates.Count);
        Assert.Equal(0, pair.Host.CurrentBattleId);
        Assert.Equal(0, pair.Host.CurrentTurnNumber);
        Assert.Equal(0, pair.Host.SessionSeed);
        Assert.Equal(0, pair.Client.Teammates.Count);
        AssertCollectionsCleared(pair.Host);
        AssertCollectionsCleared(pair.Client);
        Assert.Null(GetPrivateField(pair.Host, "_pendingBarrier"));
        Assert.Null(GetPrivateField(pair.Client, "_pendingBarrier"));
    }

    private static object? GetPrivateField(CoopSession session, string name)
    {
        FieldInfo? field = typeof(CoopSession).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field, $"{name} field not found");
        return field!.GetValue(session);
    }

    private static void AssertCollectionsCleared(CoopSession session)
    {
        foreach (string name in new[] { "_releasedKeys", "_releasedMessages", "_teammates" })
        {
            object? value = GetPrivateField(session, name);
            Assert.NotNull(value, $"{name} should not be null after StopAsync");
            PropertyInfo? countProperty = value!.GetType().GetProperty("Count");
            Assert.NotNull(countProperty, $"{name}.Count property not found");
            Assert.Equal(0, (int)countProperty!.GetValue(value)!);
        }
        Assert.Null(GetPrivateField(session, "_latestEnemySnapshot"));
        Assert.Null(GetPrivateField(session, "_latestBarrierRelease"));
    }

    private static async Task SendFromHostAsync<T>(InMemoryTransportPair transports, string msgType, T payload)
    {
        var envelope = new NetEnvelope
        {
            MsgType = msgType,
            Seq = 10000,
            Ack = 0,
            SenderId = 1,
            TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            PayloadJson = EnvelopeCodec.EncodePayload(payload),
        };
        await transports.HostEnd.SendAsync(EnvelopeCodec.EncodeEnvelope(envelope));
    }

    private static async Task PumpUntilAsync(
        Func<bool> condition,
        CoopSession host,
        CoopSession client,
        int timeoutMs,
        string label)
    {
        Stopwatch sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            host.Tick();
            client.Tick();
            if (condition()) return;
            await Task.Delay(10);
        }

        host.Tick();
        client.Tick();
        if (condition()) return;
        throw new TimeoutException($"timed out waiting for {label}");
    }
}
