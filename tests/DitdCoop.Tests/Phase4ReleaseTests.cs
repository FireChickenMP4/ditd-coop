using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DitdCoop.Core;
using DitdCoop.Protocol;

namespace DitdCoop.Tests;

public class Phase4ProtocolTests
{
    [Fact]
    public void VersionConstants_KeepProtocol040AndBumpCoop041()
    {
        Assert.Equal("0.4.0", ProtocolVersions.ProtocolVersion);
        Assert.Equal("0.5.1", ProtocolVersions.CoopVersion);
        Assert.Equal("0.2.0", ProtocolVersions.FrameworkVersion);
        Assert.Equal("120.0f2", ProtocolVersions.TargetGameVersion);
    }

    [Fact]
    public void Hello_RejoinFields_RoundTrip()
    {
        var hello = new HelloMessage
        {
            ProtocolVersion = ProtocolVersions.ProtocolVersion,
            TargetGameVersion = ProtocolVersions.TargetGameVersion,
            FrameworkVersion = ProtocolVersions.FrameworkVersion,
            CoopVersion = ProtocolVersions.CoopVersion,
            PlayerName = "Client",
            RejoinToken = "abc12345",
            RequestedPlayerId = 2,
        };
        HelloMessage decoded = EnvelopeCodec.DecodePayload<HelloMessage>(EnvelopeCodec.EncodePayload(hello));
        Assert.Equal("abc12345", decoded.RejoinToken);
        Assert.Equal(2, decoded.RequestedPlayerId);
        Assert.Equal("Client", decoded.PlayerName);
    }

    [Fact]
    public void HelloAck_RejoinFields_RoundTrip()
    {
        var ack = new HelloAckMessage
        {
            Accepted = true,
            AssignedPlayerId = 2,
            RejectReason = string.Empty,
            HostGameVersion = ProtocolVersions.TargetGameVersion,
            IsRejoin = true,
            SessionToken = "deadbeef",
        };
        HelloAckMessage decoded = EnvelopeCodec.DecodePayload<HelloAckMessage>(EnvelopeCodec.EncodePayload(ack));
        Assert.True(decoded.Accepted);
        Assert.Equal(2, decoded.AssignedPlayerId);
        Assert.True(decoded.IsRejoin);
        Assert.Equal("deadbeef", decoded.SessionToken);
    }

    [Fact]
    public void RejoinRequest_RoundTrip()
    {
        var msg = new RejoinRequestMessage(2, "tok123", 7, 4);
        RejoinRequestMessage decoded = EnvelopeCodec.DecodePayload<RejoinRequestMessage>(EnvelopeCodec.EncodePayload(msg));
        Assert.Equal(msg, decoded);
    }

    [Fact]
    public void BattleRejoinSnapshot_RoundTrip_WithEnemiesModifiersAndGifts()
    {
        var snapshot = new BattleRejoinSnapshot(
            7,
            3,
            "SelectDice",
            9,
            "hash-abc",
            new List<EnemySnapshotDto>
            {
                new(0, "Fly", 8, 17, 12, 4, false, new List<ModifierStateDto> { new(21, 2, 1) }),
                new(1, "Bug", 6, 13, 0, 0, true, null, true),
            },
            new List<int> { 2 },
            new List<int> { 1 },
            new List<int> { 2, 1 },
            new List<GiftDiceSnapshotDto>
            {
                new("g1", 7, 3, 1, 2, "Attack", 3, 1, 2, 2, 1, new List<string> { "Sharp" }),
            },
            7,
            20,
            4);
        BattleRejoinSnapshot decoded = EnvelopeCodec.DecodePayload<BattleRejoinSnapshot>(EnvelopeCodec.EncodePayload(snapshot));
        Assert.Equal(7, decoded.BattleId);
        Assert.Equal(2, decoded.Enemies.Count);
        Assert.Equal(12, decoded.Enemies[0].CurrentHp);
        Assert.Equal(1, decoded.Enemies[0].Modifiers!.Count);
        Assert.True(decoded.Enemies[1].IsDead);
        Assert.True(decoded.Enemies[1].IsSummon);
        Assert.Equal("g1", decoded.ActiveGifts[0].GiftId);
        Assert.Equal(7, decoded.RejoiningPlayerLastHp);
    }

    [Fact]
    public void RunRejoinSnapshot_RoundTrip_WithPendingNodeBarrierAndBattle()
    {
        var battle = new BattleRejoinSnapshot(
            4, 2, "Resolving", 5, "hash-x",
            new List<EnemySnapshotDto> { new(0, "Fly", 8, 17, 17, 0, false) },
            new List<int>(), new List<int>(), new List<int> { 1, 2 },
            new List<GiftDiceSnapshotDto>(), 10, 20, 0);
        var snapshot = new RunRejoinSnapshotMessage(
            "tok",
            424242,
            "D1",
            2,
            "MonarchsGrove",
            3,
            4,
            6,
            5,
            new List<LobbyPlayerInfo> { new(1, "Host", "Cinder", false), new(2, "Client", "Lisver", false) },
            new List<int> { 1, 2 },
            new NodeBarrierSnapshotDto(3, "Shop", 2, 2, new List<int> { 1 }, new List<int> { 2 }, false),
            battle);
        RunRejoinSnapshotMessage decoded = EnvelopeCodec.DecodePayload<RunRejoinSnapshotMessage>(EnvelopeCodec.EncodePayload(snapshot));
        Assert.Equal("tok", decoded.SessionToken);
        Assert.Equal(424242, decoded.SessionSeed);
        Assert.Equal("Shop", decoded.PendingNodeBarrier!.NodeType);
        Assert.Equal(3, decoded.CurrentCoordX);
        Assert.Equal(5, decoded.BattlesWon);
        Assert.NotNull(decoded.ActiveBattle);
        Assert.Equal(4, decoded.ActiveBattle!.BattleId);
    }

    [Fact]
    public void RunRejoinSnapshot_RoundTrip_NonBattle()
    {
        var snapshot = new RunRejoinSnapshotMessage(
            "tok2", 12345, "D2", 1, "Forest", 1, 1, 2, 1,
            new List<LobbyPlayerInfo> { new(1, "Host", "Cinder", false), new(2, "Client", "Nera", false) },
            new List<int> { 1, 2 }, null, null);
        RunRejoinSnapshotMessage decoded = EnvelopeCodec.DecodePayload<RunRejoinSnapshotMessage>(EnvelopeCodec.EncodePayload(snapshot));
        Assert.Null(decoded.ActiveBattle);
        Assert.Null(decoded.PendingNodeBarrier);
        Assert.Equal("D2", decoded.Difficulty);
    }

    [Fact]
    public void RejoinComplete_RoundTrip()
    {
        var msg = new RejoinCompleteMessage(2, 7, 4, "hash", true);
        RejoinCompleteMessage decoded = EnvelopeCodec.DecodePayload<RejoinCompleteMessage>(EnvelopeCodec.EncodePayload(msg));
        Assert.Equal(msg, decoded);
    }

    [Fact]
    public void AttackOrderSwapRequest_RoundTrip()
    {
        var msg = new AttackOrderSwapRequestMessage(2);
        AttackOrderSwapRequestMessage decoded = EnvelopeCodec.DecodePayload<AttackOrderSwapRequestMessage>(EnvelopeCodec.EncodePayload(msg));
        Assert.Equal(2, decoded.PlayerId);
    }

    [Fact]
    public void MessageTypes_Phase4ConstantsDistinct()
    {
        var names = new[]
        {
            MessageTypes.RejoinRequest,
            MessageTypes.RunRejoinSnapshot,
            MessageTypes.RejoinComplete,
            MessageTypes.AttackOrderSwapRequest,
            MessageTypes.Hello,
            MessageTypes.HelloAck,
        };
        Assert.Equal(names.Length, names.Distinct().Count());
    }

    [Fact]
    public void HandshakeValidator_RejectsOld030()
    {
        var hello = new HelloMessage
        {
            ProtocolVersion = "0.3.0",
            TargetGameVersion = ProtocolVersions.TargetGameVersion,
            FrameworkVersion = ProtocolVersions.FrameworkVersion,
            CoopVersion = "0.3.0",
            PlayerName = "Old",
        };
        var (ok, reason) = VersionHandshakeValidator.Validate(hello);
        Assert.False(ok);
        Assert.True(reason.Contains("protocol_version"), reason);
    }

    [Fact]
    public void HandshakeValidator_AcceptsRejoinHello040()
    {
        var hello = new HelloMessage
        {
            ProtocolVersion = ProtocolVersions.ProtocolVersion,
            TargetGameVersion = ProtocolVersions.TargetGameVersion,
            FrameworkVersion = ProtocolVersions.FrameworkVersion,
            CoopVersion = ProtocolVersions.CoopVersion,
            PlayerName = "Rejoin",
            RejoinToken = "tok",
            RequestedPlayerId = 2,
        };
        var (ok, reason) = VersionHandshakeValidator.Validate(hello);
        Assert.True(ok, reason);
    }
}

public sealed class FakeSteamHub
{
    private ulong _nextLobbyId = 1000;
    public readonly Dictionary<ulong, FakeSteamLobby> Lobbies = new();
    public readonly Dictionary<ulong, FakeSteamBackend> Backends = new();

    public void Register(FakeSteamBackend backend)
    {
        Backends[backend.LocalSteamId] = backend;
    }

    public FakeSteamLobby CreateLobby(ulong owner, int maxMembers)
    {
        ulong id = _nextLobbyId++;
        var lobby = new FakeSteamLobby(id, owner, maxMembers);
        lobby.Members.Add(owner);
        Lobbies[id] = lobby;
        return lobby;
    }

    public bool JoinLobby(FakeSteamBackend backend, ulong lobbyId)
    {
        if (!Lobbies.TryGetValue(lobbyId, out FakeSteamLobby? lobby)) return false;
        if (lobby.Members.Count >= lobby.MaxMembers && !lobby.Members.Contains(backend.LocalSteamId)) return false;
        bool added = lobby.Members.Add(backend.LocalSteamId);
        foreach (ulong memberId in lobby.Members)
        {
            if (Backends.TryGetValue(memberId, out FakeSteamBackend? member))
                member.RaiseLobbyMemberChanged(lobbyId, backend.LocalSteamId, true);
        }
        return added || lobby.Members.Contains(backend.LocalSteamId);
    }

    public void LeaveLobby(FakeSteamBackend backend, ulong lobbyId)
    {
        if (!Lobbies.TryGetValue(lobbyId, out FakeSteamLobby? lobby)) return;
        if (!lobby.Members.Remove(backend.LocalSteamId)) return;
        foreach (ulong memberId in lobby.Members.ToList())
        {
            if (Backends.TryGetValue(memberId, out FakeSteamBackend? member))
                member.RaiseLobbyMemberChanged(lobbyId, backend.LocalSteamId, false);
        }
        backend.RaiseLobbyMemberChanged(lobbyId, backend.LocalSteamId, false);
    }
}

public sealed class FakeSteamLobby
{
    public FakeSteamLobby(ulong id, ulong owner, int maxMembers)
    {
        Id = id;
        Owner = owner;
        MaxMembers = maxMembers;
    }

    public ulong Id { get; }
    public ulong Owner { get; set; }
    public int MaxMembers { get; }
    public HashSet<ulong> Members { get; } = new();
    public Dictionary<string, string> Data { get; } = new();
}

public sealed class FakeSteamBackend : ISteamP2PBackend
{
    private readonly FakeSteamHub _hub;
    private readonly ConcurrentQueue<(ulong Remote, byte[] Payload)> _inbox = new();
    public readonly HashSet<ulong> AcceptedSessions = new();
    public readonly List<ulong> ClosedSessions = new();
    public readonly List<ulong> InvitedFriends = new();
    public readonly List<FakeSteamLobby> JoinedLobbies = new();
    public bool InviteOverlayOpened;
    public bool FailSend;
    public List<SteamFriendInfo> Friends = new();

    public FakeSteamBackend(FakeSteamHub hub, ulong localId, string personaName, bool available = true)
    {
        _hub = hub;
        LocalSteamId = localId;
        LocalPersonaName = personaName;
        Available = available;
        hub.Register(this);
    }

    public bool Available { get; set; }
    public bool IsAvailable => Available;
    public ulong LocalSteamId { get; }
    public string LocalPersonaName { get; }

    public event Action<ulong, ulong, bool>? LobbyMemberChanged;
    public event Action<ulong>? LobbyJoinRequested;
    public event Action<ulong>? SessionRequested;
    public event Action<ulong, string>? SessionFailed;

    public Task<ulong> CreateLobbyAsync(int maxMembers, bool friendsOnly)
    {
        if (!Available) return Task.FromResult(0UL);
        FakeSteamLobby lobby = _hub.CreateLobby(LocalSteamId, maxMembers);
        JoinedLobbies.Add(lobby);
        return Task.FromResult(lobby.Id);
    }

    public Task<bool> JoinLobbyAsync(ulong lobbyId)
    {
        if (!Available) return Task.FromResult(false);
        bool ok = _hub.JoinLobby(this, lobbyId);
        if (ok && _hub.Lobbies.TryGetValue(lobbyId, out FakeSteamLobby? lobby)) JoinedLobbies.Add(lobby);
        return Task.FromResult(ok);
    }

    public void LeaveLobby(ulong lobbyId)
    {
        _hub.LeaveLobby(this, lobbyId);
    }

    public void SetLobbyData(ulong lobbyId, string key, string value)
    {
        if (_hub.Lobbies.TryGetValue(lobbyId, out FakeSteamLobby? lobby))
            lobby.Data[key] = value;
    }

    public string GetLobbyData(ulong lobbyId, string key)
    {
        if (!_hub.Lobbies.TryGetValue(lobbyId, out FakeSteamLobby? lobby)) return string.Empty;
        return lobby.Data.TryGetValue(key, out string? value) ? value : string.Empty;
    }

    public ulong GetLobbyOwner(ulong lobbyId)
    {
        return _hub.Lobbies.TryGetValue(lobbyId, out FakeSteamLobby? lobby) ? lobby.Owner : 0;
    }

    public IReadOnlyList<ulong> GetLobbyMembers(ulong lobbyId)
    {
        return _hub.Lobbies.TryGetValue(lobbyId, out FakeSteamLobby? lobby)
            ? lobby.Members.ToList()
            : new List<ulong>();
    }

    public void OpenInviteOverlay(ulong lobbyId)
    {
        InviteOverlayOpened = true;
    }

    public IReadOnlyList<SteamFriendInfo> GetOnlineFriends() => Friends;

    public bool InviteFriend(ulong lobbyId, ulong friendSteamId)
    {
        InvitedFriends.Add(friendSteamId);
        return true;
    }

    public bool AcceptSession(ulong remoteSteamId)
    {
        AcceptedSessions.Add(remoteSteamId);
        return true;
    }

    public void CloseSession(ulong remoteSteamId)
    {
        ClosedSessions.Add(remoteSteamId);
        AcceptedSessions.Remove(remoteSteamId);
    }

    public bool SendReliable(ulong remoteSteamId, byte[] payload, int channel)
    {
        if (!Available || FailSend) return false;
        if (!_hub.Backends.TryGetValue(remoteSteamId, out FakeSteamBackend? target) || !target.Available)
            return false;
        target.RaiseSessionRequested(LocalSteamId);
        if (!target.AcceptedSessions.Contains(LocalSteamId))
            return false;
        byte[] copy = (byte[])payload.Clone();
        target._inbox.Enqueue((LocalSteamId, copy));
        return true;
    }

    public void PollMessages(int channel, Action<ulong, byte[]> onMessage)
    {
        while (_inbox.TryDequeue(out (ulong Remote, byte[] Payload) item))
            onMessage(item.Remote, item.Payload);
    }

    public void RaiseLobbyMemberChanged(ulong lobbyId, ulong memberId, bool joined)
        => LobbyMemberChanged?.Invoke(lobbyId, memberId, joined);

    public void RaiseLobbyJoinRequested(ulong lobbyId) => LobbyJoinRequested?.Invoke(lobbyId);

    public void RaiseSessionRequested(ulong remoteId) => SessionRequested?.Invoke(remoteId);

    public void RaiseSessionFailed(ulong remoteId, string reason) => SessionFailed?.Invoke(remoteId, reason);

    public void Dispose()
    {
    }
}

public class SteamP2PTransportCoreTests
{
    private static async Task<(FakeSteamBackend HostBackend, FakeSteamBackend ClientBackend, SteamP2PTransportCore Host, SteamP2PTransportCore Client, ulong LobbyId)> ConnectAsync(ulong lobbyIdOverride = 0)
    {
        var hub = new FakeSteamHub();
        var hostBackend = new FakeSteamBackend(hub, 11, "HostPersona");
        var clientBackend = new FakeSteamBackend(hub, 22, "ClientPersona");
        var host = new SteamP2PTransportCore(hostBackend, isHost: true, maxMembers: 2);
        await host.StartAsync();
        ulong lobbyId = lobbyIdOverride != 0 ? lobbyIdOverride : host.LobbyId;
        var client = new SteamP2PTransportCore(clientBackend, isHost: false, targetLobbyId: lobbyId, maxMembers: 2);
        await client.StartAsync();
        return (hostBackend, clientBackend, host, client, lobbyId);
    }

    [Fact]
    public async Task OfflineBackend_StartThrowsSteamUnavailable()
    {
        var hub = new FakeSteamHub();
        var offline = new FakeSteamBackend(hub, 33, "Offline", available: false);
        var core = new SteamP2PTransportCore(offline, isHost: true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => core.StartAsync());
        Assert.False(core.IsConnected);
    }

    [Fact]
    public async Task Host_CreateLobby_WritesProtocolAndHostMetadata()
    {
        var hub = new FakeSteamHub();
        var hostBackend = new FakeSteamBackend(hub, 11, "HostPersona");
        var host = new SteamP2PTransportCore(hostBackend, isHost: true, maxMembers: 2);
        await host.StartAsync();
        Assert.True(host.LobbyId != 0);
        Assert.Equal(11UL, host.HostSteamId);
        Assert.Equal(ProtocolVersions.ProtocolVersion, hostBackend.GetLobbyData(host.LobbyId, "ditd_coop_proto"));
        Assert.Equal("HostPersona", hostBackend.GetLobbyData(host.LobbyId, "ditd_coop_host_name"));
        Assert.Equal("11", hostBackend.GetLobbyData(host.LobbyId, "ditd_coop_host_steamid"));
        Assert.True(hub.Lobbies.ContainsKey(host.LobbyId));
    }

    [Fact]
    public async Task Client_Join_RejectsProtocolMismatch_AndLeavesLobby()
    {
        var hub = new FakeSteamHub();
        var hostBackend = new FakeSteamBackend(hub, 11, "Host");
        var host = new SteamP2PTransportCore(hostBackend, isHost: true);
        await host.StartAsync();
        hostBackend.SetLobbyData(host.LobbyId, "ditd_coop_proto", "0.3.0");

        var clientBackend = new FakeSteamBackend(hub, 22, "Client");
        var client = new SteamP2PTransportCore(clientBackend, isHost: false, targetLobbyId: host.LobbyId);
        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(() => client.StartAsync());
        Assert.True(ex.Message.Contains("protocol_version"), ex.Message);
        Assert.False(client.IsConnected);
        Assert.False(hub.Lobbies[host.LobbyId].Members.Contains(22UL));
    }

    [Fact]
    public async Task Client_Join_ValidatesHostAndConnects()
    {
        var connected = false;
        var (_, clientBackend, _, client, lobbyId) = await ConnectAsync();
        client.Connected += () => connected = true;
        // 连接事件在 StartAsync 内触发，重新构造以捕捉事件
        var hub = new FakeSteamHub();
        var hostBackend = new FakeSteamBackend(hub, 11, "Host");
        var host = new SteamP2PTransportCore(hostBackend, isHost: true);
        await host.StartAsync();
        var cb = new FakeSteamBackend(hub, 22, "Client");
        var c = new SteamP2PTransportCore(cb, isHost: false, targetLobbyId: host.LobbyId);
        c.Connected += () => connected = true;
        await c.StartAsync();
        Assert.True(connected);
        Assert.True(c.IsConnected);
        Assert.Equal(11UL, c.RemoteSteamId);
        Assert.Equal(11UL, c.HostSteamId);
        Assert.True(lobbyId != 0 && clientBackend.LocalSteamId == 22);
    }

    [Fact]
    public async Task ReliableMessages_Bidirectional_AfterSessionAccepted()
    {
        var (_, _, host, client, _) = await ConnectAsync();
        bool hostConnected = false;
        host.Connected += () => hostConnected = true;
        byte[] hello = EnvelopeCodec.EncodeEnvelope(new NetEnvelope { MsgType = "Hello", Seq = 1, SenderId = 2, PayloadJson = "{}" });
        await client.SendAsync(hello);
        Assert.True(hostConnected, "client message should trigger SessionRequested and AcceptSession on host");
        host.Tick();
        Assert.True(host.TryDequeue(out byte[] received));
        Assert.Equal("Hello", EnvelopeCodec.DecodeEnvelope(received).MsgType);

        byte[] ack = EnvelopeCodec.EncodeEnvelope(new NetEnvelope { MsgType = "HelloAck", Seq = 2, SenderId = 1, PayloadJson = "{}" });
        await host.SendAsync(ack);
        client.Tick();
        Assert.True(client.TryDequeue(out byte[] clientReceived));
        Assert.Equal("HelloAck", EnvelopeCodec.DecodeEnvelope(clientReceived).MsgType);
    }

    [Fact]
    public async Task SessionRequested_NonMemberRejected()
    {
        var hub = new FakeSteamHub();
        var hostBackend = new FakeSteamBackend(hub, 11, "Host");
        var host = new SteamP2PTransportCore(hostBackend, isHost: true);
        await host.StartAsync();
        hostBackend.RaiseSessionRequested(99);
        Assert.False(host.IsConnected);
        Assert.Equal(0, hostBackend.AcceptedSessions.Count);
    }

    [Fact]
    public async Task SendLargePayload_ThrowsInvalidData()
    {
        var (_, _, host, _, _) = await ConnectAsync();
        byte[] large = new byte[SteamP2PTransportCore.MaxPayloadBytes + 1];
        await Assert.ThrowsAsync<InvalidDataException>(() => host.SendAsync(large));
    }

    [Fact]
    public async Task SendFailure_RaisesDisconnectedAndRecordsError()
    {
        var (hostBackend, clientBackend, _, client, _) = await ConnectAsync();
        int disconnects = 0;
        client.Disconnected += _ => disconnects++;
        clientBackend.FailSend = true;
        await client.SendAsync(new byte[] { 1, 2, 3 });
        Assert.Equal(1, disconnects);
        Assert.False(client.IsConnected);
        Assert.Equal("send_reliable_failed", client.LastError);
    }

    [Fact]
    public async Task MemberLeave_RaisesDisconnected_LeavesLobbyReusable()
    {
        var (_, clientBackend, host, client, lobbyId) = await ConnectAsync();
        byte[] hello = EnvelopeCodec.EncodeEnvelope(new NetEnvelope { MsgType = "Hello", Seq = 1, SenderId = 2 });
        await client.SendAsync(hello);
        Assert.True(host.IsConnected);
        int disconnects = 0;
        string reason = string.Empty;
        host.Disconnected += r => { disconnects++; reason = r; };
        clientBackend.LeaveLobby(lobbyId);
        Assert.Equal(1, disconnects);
        Assert.Equal("lobby_member_left", reason);
        Assert.False(host.IsConnected);
        Assert.Equal(lobbyId, host.LobbyId);
        Assert.False(client.IsConnected);
    }

    [Fact]
    public async Task ClientRejoinSameLobby_RaisesConnectedAgain()
    {
        var hub = new FakeSteamHub();
        var hostBackend = new FakeSteamBackend(hub, 11, "Host");
        var host = new SteamP2PTransportCore(hostBackend, isHost: true);
        await host.StartAsync();
        ulong lobbyId = host.LobbyId;

        var client1Backend = new FakeSteamBackend(hub, 22, "Client");
        var client1 = new SteamP2PTransportCore(client1Backend, isHost: false, targetLobbyId: lobbyId);
        await client1.StartAsync();
        await client1.SendAsync(new byte[] { 1, 2, 3 });
        Assert.True(host.IsConnected);

        int hostReconnects = 0;
        host.Connected += () => hostReconnects++;
        client1Backend.LeaveLobby(lobbyId);
        Assert.False(host.IsConnected);

        var client2Backend = new FakeSteamBackend(hub, 22, "Client");
        var client2 = new SteamP2PTransportCore(client2Backend, isHost: false, targetLobbyId: lobbyId);
        await client2.StartAsync();
        await client2.SendAsync(new byte[] { 4, 5, 6 });
        Assert.Equal(1, hostReconnects);
        Assert.True(host.IsConnected);
        Assert.Equal(22UL, host.RemoteSteamId);
    }

    [Fact]
    public async Task InviteOverlayAndFriendHelpers_Work()
    {
        var (hostBackend, _, host, _, lobbyId) = await ConnectAsync();
        hostBackend.Friends = new List<SteamFriendInfo> { new(99, "Friend", 1) };
        host.OpenInviteOverlay();
        Assert.True(hostBackend.InviteOverlayOpened);
        Assert.Equal(1, host.GetOnlineFriends().Count);
        Assert.True(host.InviteFriend(99));
        Assert.Equal("99", string.Join(",", hostBackend.InvitedFriends));
        Assert.True(lobbyId != 0);
    }

    [Fact]
    public async Task Stop_LeavesLobbyAndClosesSession()
    {
        var (hostBackend, clientBackend, host, client, lobbyId) = await ConnectAsync();
        await client.SendAsync(new byte[] { 7 });
        Assert.True(clientBackend.ClosedSessions.Count == 0);
        await client.StopAsync();
        Assert.Contains(11UL, clientBackend.ClosedSessions);
        Assert.False(hubContains(hostBackend, lobbyId, 22UL));
        await host.StopAsync();
        Assert.False(host.IsConnected);
    }

    private static bool hubContains(FakeSteamBackend backend, ulong lobbyId, ulong memberId)
    {
        IReadOnlyList<ulong> members = backend.GetLobbyMembers(lobbyId);
        return members.Contains(memberId);
    }

    [Fact]
    public async Task LobbyJoinRequested_EventForwarded()
    {
        var hub = new FakeSteamHub();
        var backend = new FakeSteamBackend(hub, 11, "Host");
        var core = new SteamP2PTransportCore(backend, isHost: true);
        await core.StartAsync();
        ulong seen = 0;
        backend.LobbyJoinRequested += id => seen = id;
        backend.RaiseLobbyJoinRequested(core.LobbyId);
        Assert.Equal(core.LobbyId, seen);
        backend.RaiseSessionFailed(0, "ignored");
    }

    [Fact]
    public async Task SendWhenDisconnected_IsSafeNoOp()
    {
        var hub = new FakeSteamHub();
        var backend = new FakeSteamBackend(hub, 11, "Host");
        var core = new SteamP2PTransportCore(backend, isHost: true);
        await core.StartAsync();
        // Host 尚未连接远端，发送应为安全空操作
        await core.SendAsync(new byte[] { 1 });
        Assert.False(backend.FailSend);
        Assert.False(core.IsConnected);
    }

    [Fact]
    public async Task HostLobbyMemberJoin_DoesNotDisconnect()
    {
        var hub = new FakeSteamHub();
        var hostBackend = new FakeSteamBackend(hub, 11, "Host");
        var host = new SteamP2PTransportCore(hostBackend, isHost: true);
        await host.StartAsync();
        int disconnected = 0;
        host.Disconnected += _ => disconnected++;
        var clientBackend = new FakeSteamBackend(hub, 22, "Client");
        var client = new SteamP2PTransportCore(clientBackend, isHost: false, targetLobbyId: host.LobbyId);
        await client.StartAsync();
        await client.SendAsync(new byte[] { 1 });
        Assert.Equal(0, disconnected);
        Assert.True(host.IsConnected);
    }
}

public class CoopSessionRejoinTests
{
    private sealed class SessionPair
    {
        public InMemoryTransportPair Transports { get; } = new();
        public CoopSession Host { get; }
        public CoopSession Client { get; }

        public SessionPair()
        {
            Host = new CoopSession(Transports.HostEnd, true, "Host");
            Client = new CoopSession(Transports.ClientEnd, false, "Client");
        }

        public async Task ConnectAsync()
        {
            await Host.StartAsync();
            await Client.StartAsync();
            Pump();
        }

        public void Pump(int rounds = 8)
        {
            for (int i = 0; i < rounds; i++)
            {
                Host.Tick();
                Client.Tick();
            }
        }
    }

    private static async Task<SessionPair> SetupBattleAsync(int battleId = 7, bool twoEnemies = true)
    {
        var pair = new SessionPair();
        await pair.ConnectAsync();
        pair.Host.RequestStartRun(424242, "D1");
        pair.Pump();
        pair.Client.PublishLocalStatus(new TeammateStatusMessage(2, 7, 20, 4, 0, 0, 0, false, false));
        pair.Pump();
        var enemies = twoEnemies
            ? new[] { new BaseEnemyInit(0, "Fly", 8), new BaseEnemyInit(1, "Bug", 6) }
            : new[] { new BaseEnemyInit(0, "Fly", 8) };
        pair.Host.HostInitializeBattle(battleId, 1, enemies);
        pair.Pump();
        return pair;
    }

    [Fact]
    public async Task BattleRejoin_FullFlow_RestoresSnapshotAndContinuesVictory()
    {
        var pair = await SetupBattleAsync();
        int hostBattleId = pair.Host.CurrentBattleId;
        // 击杀第 2 只，打残第 1 只
        pair.Host.SubmitCombatIntent(new CombatEffectIntentMessage(hostBattleId, 1, 1, 1, CombatEffectKind.ForceKill, 0, true, true));
        pair.Pump();
        pair.Host.SubmitCombatIntent(new CombatEffectIntentMessage(hostBattleId, 1, 1, 0, CombatEffectKind.Damage, 5, false, false));
        pair.Pump();
        Assert.Equal(12, pair.Host.LatestEnemySnapshot!.Enemies[0].CurrentHp);
        Assert.True(pair.Host.LatestEnemySnapshot.Enemies[1].IsDead);
        string token = pair.Host.SessionToken;
        Assert.False(string.IsNullOrEmpty(token));

        // Client 强退断线
        await pair.Transports.ClientEnd.StopAsync();
        pair.Host.Tick();
        Assert.Equal(CoopSessionState.InBattle, pair.Host.State);
        Assert.Equal("2", string.Join(",", pair.Host.DisconnectedPlayerIds));
        Assert.Equal(token, pair.Host.SessionToken);
        Assert.Equal(7, pair.Host.Teammates[2].Hp);

        // 新客户端使用新传输重连同一 Lobby/会话
        InMemoryTransport freshEnd = pair.Transports.CreateFreshClientEnd();
        var rejoined = new CoopSession(freshEnd, false, "Client2", maxPlayers: 2, rejoinToken: token, requestedPlayerId: 2);
        var snapshots = new List<RunRejoinSnapshotMessage>();
        var rejoinedEvents = new List<string>();
        rejoined.RunRejoinSnapshotReceived += snapshots.Add;
        pair.Host.PeerRejoined += rejoinedEvents.Add;
        var hostDeltas = new List<EnemyStateDeltaMessage>();
        rejoined.EnemyStateUpdated += hostDeltas.Add;
        await rejoined.StartAsync();
        for (int i = 0; i < 10; i++)
        {
            pair.Host.Tick();
            rejoined.Tick();
        }

        Assert.True(rejoined.LastJoinWasRejoin);
        Assert.Equal(token, rejoined.SessionToken);
        Assert.True(snapshots.Count >= 1);
        RunRejoinSnapshotMessage snapshot = snapshots[^1];
        Assert.Equal(424242, snapshot.SessionSeed);
        Assert.NotNull(snapshot.ActiveBattle);
        Assert.Equal(12, snapshot.ActiveBattle!.Enemies.First(e => e.Index == 0).CurrentHp);
        Assert.True(snapshot.ActiveBattle.Enemies.First(e => e.Index == 1).IsDead);
        Assert.Equal(7, snapshot.ActiveBattle.RejoiningPlayerLastHp);
        Assert.Equal(20, snapshot.ActiveBattle.RejoiningPlayerLastMaxHp);
        Assert.Equal(CoopSessionState.InBattle, rejoined.State);
        Assert.Equal(12, rejoined.LatestEnemySnapshot!.Enemies.First(e => e.Index == 0).CurrentHp);
        // RejoinComplete 之前 Host 仍保留掉线标记
        Assert.Equal("2", string.Join(",", pair.Host.DisconnectedPlayerIds));

        rejoined.SendRejoinComplete(snapshot.ActiveBattle.BattleId, snapshot.ActiveBattle.EnemyRevision, snapshot.ActiveBattle.StateHash, true);
        for (int i = 0; i < 8; i++)
        {
            pair.Host.Tick();
            rejoined.Tick();
        }
        Assert.Equal(0, pair.Host.DisconnectedPlayerIds.Count);
        Assert.Equal(1, rejoinedEvents.Count);
        Assert.True(hostDeltas.Count >= 1, "host should resend EnemyStateDelta after RejoinComplete");

        // 继续结算击杀剩余敌人并获胜
        pair.Host.SubmitCombatIntent(new CombatEffectIntentMessage(hostBattleId, 1, 1, 0, CombatEffectKind.ForceKill, 0, true, true));
        for (int i = 0; i < 8; i++)
        {
            pair.Host.Tick();
            rejoined.Tick();
        }
        Assert.True(pair.Host.LatestEnemySnapshot!.AllEnemiesDefeated);
        Assert.True(rejoined.LatestEnemySnapshot!.AllEnemiesDefeated);
    }

    [Fact]
    public async Task HostDisconnectInBattle_MarksDisconnectedAndPreservesBarrierState()
    {
        var pair = await SetupBattleAsync();
        await pair.Transports.ClientEnd.StopAsync();
        pair.Host.Tick();
        Assert.Equal(CoopSessionState.InBattle, pair.Host.State);
        Assert.Single(pair.Host.DisconnectedPlayerIds);
        Assert.Equal(2, pair.Host.DisconnectedPlayerIds[0]);
        Assert.Equal(2, pair.Host.LobbyState!.Players.Count);
        Assert.Equal(7, pair.Host.CurrentBattleId);
        Assert.NotNull(pair.Host.LatestEnemySnapshot);
    }

    [Fact]
    public async Task HostDisconnectInRun_RetainsRunStateAndBuildsNonBattleSnapshot()
    {
        var pair = new SessionPair();
        await pair.ConnectAsync();
        pair.Host.RequestStartRun(555555, "D2");
        pair.Pump();
        pair.Host.HostReportRunProgress(3, 4, 2);
        await pair.Transports.ClientEnd.StopAsync();
        pair.Host.Tick();
        Assert.Equal(CoopSessionState.InRun, pair.Host.State);
        Assert.Equal("2", string.Join(",", pair.Host.DisconnectedPlayerIds));
        Assert.Equal(555555, pair.Host.SessionSeed);

        InMemoryTransport freshEnd = pair.Transports.CreateFreshClientEnd();
        var rejoined = new CoopSession(freshEnd, false, "Client2", maxPlayers: 2, rejoinToken: pair.Host.SessionToken, requestedPlayerId: 2);
        RunRejoinSnapshotMessage? snapshot = null;
        rejoined.RunRejoinSnapshotReceived += m => snapshot = m;
        await rejoined.StartAsync();
        for (int i = 0; i < 8; i++) { pair.Host.Tick(); rejoined.Tick(); }
        Assert.NotNull(snapshot);
        Assert.Null(snapshot!.ActiveBattle);
        Assert.Equal(3, snapshot.CurrentCoordX);
        Assert.Equal(4, snapshot.CurrentCoordY);
        Assert.Equal(2, snapshot.BattlesWon);
        Assert.Equal("D2", snapshot.Difficulty);
        Assert.Equal(CoopSessionState.InRun, rejoined.State);
    }

    [Fact]
    public async Task Rejoin_SnapshotContainsEnemyBlockModifiersAndDowned()
    {
        var pair = await SetupBattleAsync(twoEnemies: false);
        int battleId = pair.Host.CurrentBattleId;
        pair.Host.SubmitCombatIntent(new CombatEffectIntentMessage(battleId, 1, 1, 0, CombatEffectKind.BlockDelta, 3, false, false));
        pair.Host.SubmitCombatIntent(new CombatEffectIntentMessage(battleId, 1, 1, 0, CombatEffectKind.AddModifier, 2, false, false, 21, 2));
        pair.Client.ReportLocalPlayerDowned(battleId, 1);
        pair.Pump();
        await pair.Transports.ClientEnd.StopAsync();
        pair.Host.Tick();

        InMemoryTransport freshEnd = pair.Transports.CreateFreshClientEnd();
        var rejoined = new CoopSession(freshEnd, false, "Client2", maxPlayers: 2, rejoinToken: pair.Host.SessionToken, requestedPlayerId: 2);
        RunRejoinSnapshotMessage? snapshot = null;
        rejoined.RunRejoinSnapshotReceived += m => snapshot = m;
        await rejoined.StartAsync();
        for (int i = 0; i < 8; i++) { pair.Host.Tick(); rejoined.Tick(); }
        Assert.NotNull(snapshot?.ActiveBattle);
        Assert.Equal(3, snapshot!.ActiveBattle!.Enemies[0].CurrentBlock);
        Assert.Equal(1, snapshot.ActiveBattle.Enemies[0].Modifiers!.Count);
        Assert.Equal(21, snapshot.ActiveBattle.Enemies[0].Modifiers![0].ModifierType);
        Assert.Contains(2, snapshot.ActiveBattle.DownedPlayerIds);
    }

    [Fact]
    public async Task Rejoin_SnapshotContainsAttackOrderAndReadyPlayers()
    {
        var pair = await SetupBattleAsync(twoEnemies: false);
        pair.Host.SetAttackOrder(new[] { 2, 1 });
        pair.Pump();
        pair.Host.SetTurnReady(pair.Host.CurrentBattleId, 1, true);
        pair.Pump();
        await pair.Transports.ClientEnd.StopAsync();
        pair.Host.Tick();

        InMemoryTransport freshEnd = pair.Transports.CreateFreshClientEnd();
        var rejoined = new CoopSession(freshEnd, false, "Client2", maxPlayers: 2, rejoinToken: pair.Host.SessionToken, requestedPlayerId: 2);
        RunRejoinSnapshotMessage? snapshot = null;
        rejoined.RunRejoinSnapshotReceived += m => snapshot = m;
        await rejoined.StartAsync();
        for (int i = 0; i < 8; i++) { pair.Host.Tick(); rejoined.Tick(); }
        Assert.NotNull(snapshot);
        Assert.Equal("2,1", string.Join(",", snapshot!.AttackOrder));
        Assert.Contains(1, snapshot.ActiveBattle!.ReadyPlayerIds);
        Assert.Equal("2,1", string.Join(",", rejoined.AttackOrder));
    }

    [Fact]
    public async Task Rejoin_SnapshotContainsPendingNodeBarrier()
    {
        var pair = new SessionPair();
        await pair.ConnectAsync();
        pair.Host.RequestStartRun(424242);
        pair.Pump();
        pair.Host.SetNodeBarrierReady(3, "Shop", 1, 2, true);
        pair.Pump();
        Assert.True(pair.Host.IsNodeBarrierWaiting);
        await pair.Transports.ClientEnd.StopAsync();
        pair.Host.Tick();

        InMemoryTransport freshEnd = pair.Transports.CreateFreshClientEnd();
        var rejoined = new CoopSession(freshEnd, false, "Client2", maxPlayers: 2, rejoinToken: pair.Host.SessionToken, requestedPlayerId: 2);
        RunRejoinSnapshotMessage? snapshot = null;
        rejoined.RunRejoinSnapshotReceived += m => snapshot = m;
        await rejoined.StartAsync();
        for (int i = 0; i < 8; i++) { pair.Host.Tick(); rejoined.Tick(); }
        Assert.NotNull(snapshot?.PendingNodeBarrier);
        Assert.Equal(3, snapshot!.PendingNodeBarrier!.NodeSeq);
        Assert.Equal("Shop", snapshot.PendingNodeBarrier.NodeType);
        Assert.Contains(1, snapshot.PendingNodeBarrier.ReadyPlayers);
        Assert.Contains(2, snapshot.PendingNodeBarrier.WaitingPlayers);
    }

    [Fact]
    public async Task Rejoin_RequestedPlayerIdUsedForAssignment()
    {
        var pair = await SetupBattleAsync(twoEnemies: false);
        await pair.Transports.ClientEnd.StopAsync();
        pair.Host.Tick();
        InMemoryTransport freshEnd = pair.Transports.CreateFreshClientEnd();
        var rejoined = new CoopSession(freshEnd, false, "Client2", maxPlayers: 2, rejoinToken: pair.Host.SessionToken, requestedPlayerId: 2);
        await rejoined.StartAsync();
        for (int i = 0; i < 8; i++) { pair.Host.Tick(); rejoined.Tick(); }
        Assert.Equal(2, rejoined.LocalPlayerId.Value);
        Assert.True(rejoined.LastJoinWasRejoin);
    }

    [Fact]
    public async Task Rejoin_RejoinCompleteClearsDisconnectedAndRaisesEvents()
    {
        var pair = await SetupBattleAsync(twoEnemies: false);
        await pair.Transports.ClientEnd.StopAsync();
        pair.Host.Tick();
        InMemoryTransport freshEnd = pair.Transports.CreateFreshClientEnd();
        var rejoined = new CoopSession(freshEnd, false, "Client2", maxPlayers: 2, rejoinToken: pair.Host.SessionToken, requestedPlayerId: 2);
        RunRejoinSnapshotMessage? snapshot = null;
        rejoined.RunRejoinSnapshotReceived += m => snapshot = m;
        int peerRejoined = 0;
        var completed = new List<RejoinCompleteMessage>();
        pair.Host.PeerRejoined += _ => peerRejoined++;
        pair.Host.RejoinCompleted += completed.Add;
        await rejoined.StartAsync();
        for (int i = 0; i < 8; i++) { pair.Host.Tick(); rejoined.Tick(); }
        Assert.NotNull(snapshot);
        Assert.Single(pair.Host.DisconnectedPlayerIds);
        rejoined.SendRejoinComplete(snapshot!.ActiveBattle!.BattleId, snapshot.ActiveBattle.EnemyRevision, snapshot.ActiveBattle.StateHash, false);
        for (int i = 0; i < 8; i++) { pair.Host.Tick(); rejoined.Tick(); }
        Assert.Equal(0, pair.Host.DisconnectedPlayerIds.Count);
        Assert.Equal(1, peerRejoined);
        Assert.Equal(1, completed.Count);
        Assert.False(completed[0].UsedLocalSave);
    }

    [Fact]
    public async Task Rejoin_DuplicateRejoinRequestDoesNotResendSnapshot()
    {
        var pair = await SetupBattleAsync(twoEnemies: false);
        await pair.Transports.ClientEnd.StopAsync();
        pair.Host.Tick();
        InMemoryTransport freshEnd = pair.Transports.CreateFreshClientEnd();
        var rejoined = new CoopSession(freshEnd, false, "Client2", maxPlayers: 2, rejoinToken: pair.Host.SessionToken, requestedPlayerId: 2);
        int snapshotCount = 0;
        rejoined.RunRejoinSnapshotReceived += _ => snapshotCount++;
        await rejoined.StartAsync();
        for (int i = 0; i < 8; i++) { pair.Host.Tick(); rejoined.Tick(); }
        // 客户端握手会发送一次 RejoinRequest；Host 已在 Hello 时下发快照，不应重复推送
        Assert.Equal(1, snapshotCount);
    }

    [Fact]
    public async Task Rejoin_ClientSnapshotRestoresSessionStateFields()
    {
        var pair = await SetupBattleAsync(twoEnemies: false);
        int battleId = pair.Host.CurrentBattleId;
        pair.Host.SubmitCombatIntent(new CombatEffectIntentMessage(battleId, 1, 1, 0, CombatEffectKind.Damage, 4, false, false));
        pair.Pump();
        await pair.Transports.ClientEnd.StopAsync();
        pair.Host.Tick();
        InMemoryTransport freshEnd = pair.Transports.CreateFreshClientEnd();
        var rejoined = new CoopSession(freshEnd, false, "Client2", maxPlayers: 2, rejoinToken: pair.Host.SessionToken, requestedPlayerId: 2);
        RunRejoinSnapshotMessage? snapshot = null;
        rejoined.RunRejoinSnapshotReceived += m => snapshot = m;
        await rejoined.StartAsync();
        for (int i = 0; i < 8; i++) { pair.Host.Tick(); rejoined.Tick(); }
        Assert.NotNull(snapshot);
        Assert.Equal(CoopSessionState.InBattle, rejoined.State);
        Assert.Equal(424242, rejoined.SessionSeed);
        Assert.Equal(battleId, rejoined.CurrentBattleId);
        Assert.Equal(1, rejoined.CurrentTurnNumber);
        Assert.Equal(13, rejoined.LatestEnemySnapshot!.Enemies[0].CurrentHp);
        Assert.Equal(snapshot!.ActiveBattle!.StateHash, rejoined.LatestEnemySnapshot.StateHash);
        Assert.Equal(7, rejoined.LastRejoinLocalHp);
        Assert.Equal(20, rejoined.LastRejoinLocalMaxHp);
        Assert.Equal(4, rejoined.LastRejoinLocalBlock);
    }

    [Fact]
    public async Task Rejoin_NonBattleSnapshotClearsPreviousBattleState()
    {
        var pair = new SessionPair();
        await pair.ConnectAsync();
        pair.Host.RequestStartRun(424242);
        pair.Pump();
        pair.Host.HostReportRunProgress(2, 3, 1);
        await pair.Transports.ClientEnd.StopAsync();
        pair.Host.Tick();
        InMemoryTransport freshEnd = pair.Transports.CreateFreshClientEnd();
        var rejoined = new CoopSession(freshEnd, false, "Client2", maxPlayers: 2, rejoinToken: pair.Host.SessionToken, requestedPlayerId: 2);
        await rejoined.StartAsync();
        for (int i = 0; i < 8; i++) { pair.Host.Tick(); rejoined.Tick(); }
        Assert.Equal(CoopSessionState.InRun, rejoined.State);
        Assert.Equal(0, rejoined.CurrentBattleId);
        Assert.Null(rejoined.LatestEnemySnapshot);
    }

    [Fact]
    public async Task Rejoin_HostLobbyAfterPeerLeaveStillDisconnectsAndRemovesPlayer()
    {
        var pair = new SessionPair();
        await pair.ConnectAsync();
        Assert.Equal(2, pair.Host.LobbyState!.Players.Count);
        await pair.Transports.ClientEnd.StopAsync();
        pair.Host.Tick();
        Assert.Equal(CoopSessionState.Disconnected, pair.Host.State);
        Assert.Equal(1, pair.Host.LobbyState!.Players.Count);
        Assert.Equal(0, pair.Host.DisconnectedPlayerIds.Count);
    }

    [Fact]
    public async Task Rejoin_SecondRejoinAfterCompleteWorksAgain()
    {
        var pair = await SetupBattleAsync(twoEnemies: false);
        await pair.Transports.ClientEnd.StopAsync();
        pair.Host.Tick();
        InMemoryTransport end1 = pair.Transports.CreateFreshClientEnd();
        var client1 = new CoopSession(end1, false, "Client2", maxPlayers: 2, rejoinToken: pair.Host.SessionToken, requestedPlayerId: 2);
        RunRejoinSnapshotMessage? snap1 = null;
        client1.RunRejoinSnapshotReceived += m => snap1 = m;
        await client1.StartAsync();
        for (int i = 0; i < 8; i++) { pair.Host.Tick(); client1.Tick(); }
        Assert.NotNull(snap1);
        client1.SendRejoinComplete(snap1!.ActiveBattle!.BattleId, snap1.ActiveBattle.EnemyRevision, snap1.ActiveBattle.StateHash, true);
        for (int i = 0; i < 8; i++) { pair.Host.Tick(); client1.Tick(); }
        Assert.Equal(0, pair.Host.DisconnectedPlayerIds.Count);

        // 再次断开并重连
        await end1.StopAsync();
        pair.Host.Tick();
        Assert.Single(pair.Host.DisconnectedPlayerIds);
        InMemoryTransport end2 = pair.Transports.CreateFreshClientEnd();
        var client2 = new CoopSession(end2, false, "Client3", maxPlayers: 2, rejoinToken: pair.Host.SessionToken, requestedPlayerId: 2);
        int snaps2 = 0;
        client2.RunRejoinSnapshotReceived += _ => snaps2++;
        await client2.StartAsync();
        for (int i = 0; i < 8; i++) { pair.Host.Tick(); client2.Tick(); }
        Assert.True(snaps2 >= 1);
        Assert.True(client2.LastJoinWasRejoin);
    }

    [Fact]
    public async Task Rejoin_InvalidTokenRejectedAndSnapshotNotSent()
    {
        var pair = await SetupBattleAsync(twoEnemies: false);
        await pair.Transports.ClientEnd.StopAsync();
        pair.Host.Tick();
        InMemoryTransport freshEnd = pair.Transports.CreateFreshClientEnd();
        var bad = new CoopSession(freshEnd, false, "Attacker", maxPlayers: 2, rejoinToken: "wrong-token", requestedPlayerId: 2);
        int snapshots = 0;
        bool rejected = false;
        bad.RunRejoinSnapshotReceived += _ => snapshots++;
        bad.HandshakeRejected += _ => rejected = true;
        await bad.StartAsync();
        for (int i = 0; i < 10; i++) { pair.Host.Tick(); bad.Tick(); }
        Assert.True(rejected);
        Assert.Equal(0, snapshots);
        Assert.Equal(CoopSessionState.InBattle, pair.Host.State);
        Assert.Equal("2", string.Join(",", pair.Host.DisconnectedPlayerIds));
    }

    [Fact]
    public async Task Rejoin_SecondClientCannotHijackConnectedSlot()
    {
        var pair = await SetupBattleAsync(twoEnemies: false);
        string token = pair.Host.SessionToken;
        Assert.True(pair.Host.RemoteConnected);
        // 在线玩家仍在时，新连接即使携带正确 token/槽位也必须被拒绝
        InMemoryTransport extra = pair.Transports.CreateFreshClientEnd();
        var attacker = new CoopSession(extra, false, "Extra", maxPlayers: 2, rejoinToken: token, requestedPlayerId: 2);
        bool rejected = false;
        attacker.HandshakeRejected += _ => rejected = true;
        await attacker.StartAsync();
        for (int i = 0; i < 10; i++) { pair.Host.Tick(); attacker.Tick(); }
        Assert.True(rejected);
        Assert.Equal(2, pair.Host.LobbyState!.Players.Count);
        Assert.Equal("1,2", string.Join(",", pair.Host.LobbyState.AttackOrder));
        Assert.Equal(1, pair.Host.LobbyState.Players.Count(p => p.PlayerId == 2));
    }

    [Fact]
    public async Task Rejoin_RequestedHostOrUnknownSlotRejected()
    {
        var pair = await SetupBattleAsync(twoEnemies: false);
        await pair.Transports.ClientEnd.StopAsync();
        pair.Host.Tick();
        InMemoryTransport end = pair.Transports.CreateFreshClientEnd();
        var bad = new CoopSession(end, false, "Bad", maxPlayers: 2, rejoinToken: pair.Host.SessionToken, requestedPlayerId: 1);
        bool rejected = false;
        bad.HandshakeRejected += _ => rejected = true;
        await bad.StartAsync();
        for (int i = 0; i < 10; i++) { pair.Host.Tick(); bad.Tick(); }
        Assert.True(rejected);
        Assert.Equal(CoopSessionState.InBattle, pair.Host.State);
    }

    [Fact]
    public async Task RejoinComplete_WrongHashKeepsDisconnectedAndResendsSnapshot()
    {
        var pair = await SetupBattleAsync(twoEnemies: false);
        await pair.Transports.ClientEnd.StopAsync();
        pair.Host.Tick();
        InMemoryTransport freshEnd = pair.Transports.CreateFreshClientEnd();
        var rejoined = new CoopSession(freshEnd, false, "Client2", maxPlayers: 2, rejoinToken: pair.Host.SessionToken, requestedPlayerId: 2);
        int snapshots = 0;
        rejoined.RunRejoinSnapshotReceived += _ => snapshots++;
        await rejoined.StartAsync();
        for (int i = 0; i < 8; i++) { pair.Host.Tick(); rejoined.Tick(); }
        Assert.Equal(1, snapshots);
        rejoined.SendRejoinComplete(pair.Host.CurrentBattleId, 1, "wrong-hash", true);
        for (int i = 0; i < 8; i++) { pair.Host.Tick(); rejoined.Tick(); }
        Assert.Equal("2", string.Join(",", pair.Host.DisconnectedPlayerIds));
        Assert.True(snapshots >= 2);
    }

    [Fact]
    public async Task AbortRejoin_ClearsClientRejoinTransient()
    {
        var pair = await SetupBattleAsync(twoEnemies: false);
        await pair.Transports.ClientEnd.StopAsync();
        pair.Host.Tick();
        InMemoryTransport freshEnd = pair.Transports.CreateFreshClientEnd();
        var rejoined = new CoopSession(freshEnd, false, "Client2", maxPlayers: 2, rejoinToken: pair.Host.SessionToken, requestedPlayerId: 2);
        await rejoined.StartAsync();
        for (int i = 0; i < 8; i++) { pair.Host.Tick(); rejoined.Tick(); }
        Assert.True(rejoined.IsRejoining);
        rejoined.AbortRejoin("test_fail");
        Assert.False(rejoined.IsRejoining);
        Assert.Equal("test_fail", rejoined.LastError);
    }
}

public class Phase4FormationAndLobbyTests
{
    [Fact]
    public void Formation_Slot0IsOrigin()
    {
        (float x, float y) = CoopFormationRules.ComputeSlotOffset(0);
        Assert.Equal(0f, x);
        Assert.Equal(0f, y);
    }

    [Fact]
    public void Formation_Slot1OffsetLeftSameRow()
    {
        (float x, float y) = CoopFormationRules.ComputeSlotOffset(1);
        Assert.Equal(-1.55f, x);
        Assert.Equal(0f, y);
    }

    [Fact]
    public void Formation_AllSlotsStayOnSameHorizontalLine()
    {
        for (int i = 0; i < 4; i++)
        {
            (_, float y) = CoopFormationRules.ComputeSlotOffset(i);
            Assert.Equal(0f, y);
        }
    }

    [Fact]
    public void Formation_NegativeOrderClampedToZero()
    {
        (float x, float y) = CoopFormationRules.ComputeSlotOffset(-5);
        Assert.Equal(0f, x);
        Assert.Equal(0f, y);
    }

    [Fact]
    public void Formation_OrderIndexResolvedFromAttackOrder()
    {
        var order = new[] { 2, 1 };
        Assert.Equal(0, CoopFormationRules.ResolveOrderIndex(order, 2));
        Assert.Equal(1, CoopFormationRules.ResolveOrderIndex(order, 1));
    }

    [Fact]
    public void Formation_OrderIndexFallbackWhenMissing()
    {
        var order = new[] { 2, 1 };
        Assert.Equal(3, CoopFormationRules.ResolveOrderIndex(order, 99, 3));
        Assert.Equal(0, CoopFormationRules.ResolveOrderIndex(null!, 99));
    }

    [Fact]
    public void Formation_SortingOrderDecreasesByTwoPerRow()
    {
        Assert.Equal(10, CoopFormationRules.SortingOrderForSlot(10, 0));
        Assert.Equal(8, CoopFormationRules.SortingOrderForSlot(10, 1));
        Assert.Equal(6, CoopFormationRules.SortingOrderForSlot(10, 2));
        Assert.Equal(10, CoopFormationRules.SortingOrderForSlot(10, -1));
    }

    [Fact]
    public void Formation_SlotLabels()
    {
        Assert.Equal("1st", CoopFormationRules.FormatSlotLabel(0));
        Assert.Equal("2nd", CoopFormationRules.FormatSlotLabel(1));
        Assert.Equal("3rd", CoopFormationRules.FormatSlotLabel(2));
        Assert.Equal("4th", CoopFormationRules.FormatSlotLabel(3));
    }

    [Fact]
    public async Task ReturnToLobby_ResetsStateFromInBattle()
    {
        var transports = new InMemoryTransportPair();
        var host = new CoopSession(transports.HostEnd, true, "Host");
        var client = new CoopSession(transports.ClientEnd, false, "Client");
        await host.StartAsync();
        await client.StartAsync();
        for (int i = 0; i < 8; i++) { host.Tick(); client.Tick(); }
        host.RequestStartRun(424242);
        host.HostInitializeBattle(7, 1, new[] { new BaseEnemyInit(0, "Fly", 8) });
        for (int i = 0; i < 8; i++) { host.Tick(); client.Tick(); }
        Assert.Equal(CoopSessionState.InBattle, host.State);
        host.ReturnToLobby();
        Assert.Equal(CoopSessionState.Lobby, host.State);
        Assert.Equal(0, host.CurrentBattleId);
        Assert.Null(host.LatestEnemySnapshot);
    }

    [Fact]
    public async Task ReturnToLobby_ClearsDisconnectedPlayers()
    {
        var transports = new InMemoryTransportPair();
        var host = new CoopSession(transports.HostEnd, true, "Host");
        var client = new CoopSession(transports.ClientEnd, false, "Client");
        await host.StartAsync();
        await client.StartAsync();
        for (int i = 0; i < 8; i++) { host.Tick(); client.Tick(); }
        host.RequestStartRun(424242);
        host.HostInitializeBattle(7, 1, new[] { new BaseEnemyInit(0, "Fly", 8) });
        for (int i = 0; i < 8; i++) { host.Tick(); client.Tick(); }
        await transports.ClientEnd.StopAsync();
        host.Tick();
        Assert.Single(host.DisconnectedPlayerIds);
        host.ReturnToLobby();
        Assert.Equal(0, host.DisconnectedPlayerIds.Count);
        Assert.Equal(CoopSessionState.Lobby, host.State);
    }

    [Fact]
    public async Task ReturnToLobby_PreservesSeedAndLobbyPlayers()
    {
        var transports = new InMemoryTransportPair();
        var host = new CoopSession(transports.HostEnd, true, "Host");
        var client = new CoopSession(transports.ClientEnd, false, "Client");
        await host.StartAsync();
        await client.StartAsync();
        for (int i = 0; i < 8; i++) { host.Tick(); client.Tick(); }
        host.RequestStartRun(424242);
        host.HostInitializeBattle(7, 1, new[] { new BaseEnemyInit(0, "Fly", 8) });
        for (int i = 0; i < 8; i++) { host.Tick(); client.Tick(); }
        host.ReturnToLobby();
        Assert.Equal(424242, host.SessionSeed);
        Assert.Equal(2, host.LobbyState!.Players.Count);
        Assert.True(host.SessionToken.Length > 0);
    }

    [Fact]
    public async Task AttackOrderSwap_HostRotatesAndBroadcasts()
    {
        var transports = new InMemoryTransportPair();
        var host = new CoopSession(transports.HostEnd, true, "Host");
        var client = new CoopSession(transports.ClientEnd, false, "Client");
        await host.StartAsync();
        await client.StartAsync();
        for (int i = 0; i < 8; i++) { host.Tick(); client.Tick(); }
        Assert.True(host.RequestAttackOrderSwap());
        for (int i = 0; i < 8; i++) { host.Tick(); client.Tick(); }
        Assert.Equal("2,1", string.Join(",", host.AttackOrder));
        Assert.Equal("2,1", string.Join(",", client.AttackOrder));
    }

    [Fact]
    public async Task AttackOrderSwap_ClientRequestHostRotates()
    {
        var transports = new InMemoryTransportPair();
        var host = new CoopSession(transports.HostEnd, true, "Host");
        var client = new CoopSession(transports.ClientEnd, false, "Client");
        await host.StartAsync();
        await client.StartAsync();
        for (int i = 0; i < 8; i++) { host.Tick(); client.Tick(); }
        Assert.True(client.RequestAttackOrderSwap());
        for (int i = 0; i < 8; i++) { host.Tick(); client.Tick(); }
        Assert.Equal("2,1", string.Join(",", host.AttackOrder));
        Assert.Equal("2,1", string.Join(",", client.AttackOrder));
    }

    [Fact]
    public async Task AttackOrderSwap_SinglePlayerReturnsFalse()
    {
        var transports = new InMemoryTransportPair();
        var host = new CoopSession(transports.HostEnd, true, "Host");
        await host.StartAsync();
        host.Tick();
        Assert.False(host.RequestAttackOrderSwap());
    }

    [Fact]
    public async Task HostReportRunProgress_IncludedInNonBattleRejoinSnapshot()
    {
        var transports = new InMemoryTransportPair();
        var host = new CoopSession(transports.HostEnd, true, "Host");
        var client = new CoopSession(transports.ClientEnd, false, "Client");
        await host.StartAsync();
        await client.StartAsync();
        for (int i = 0; i < 8; i++) { host.Tick(); client.Tick(); }
        host.RequestStartRun(424242);
        host.HostReportRunProgress(5, 6, 3);
        for (int i = 0; i < 8; i++) { host.Tick(); client.Tick(); }
        await transports.ClientEnd.StopAsync();
        host.Tick();
        InMemoryTransport fresh = transports.CreateFreshClientEnd();
        var rejoined = new CoopSession(fresh, false, "Client2", maxPlayers: 2, rejoinToken: host.SessionToken, requestedPlayerId: 2);
        RunRejoinSnapshotMessage? snap = null;
        rejoined.RunRejoinSnapshotReceived += m => snap = m;
        await rejoined.StartAsync();
        for (int i = 0; i < 8; i++) { host.Tick(); rejoined.Tick(); }
        Assert.NotNull(snap);
        Assert.Equal(5, snap!.CurrentCoordX);
        Assert.Equal(6, snap.CurrentCoordY);
        Assert.Equal(3, snap.BattlesWon);
    }

    [Fact]
    public void SessionHasDisconnectedPeer_DefaultFalse()
    {
        var transports = new InMemoryTransportPair();
        var host = new CoopSession(transports.HostEnd, true, "Host");
        Assert.False(host.HasDisconnectedPeer);
        Assert.Equal(0, host.DisconnectedPlayerIds.Count);
        Assert.Equal(string.Empty, host.SessionToken);
    }
}


public class Phase41HudStringsTests
{
    [Fact]
    public void ParseMode_SupportsAutoZhEn()
    {
        Assert.Equal(CoopHudLanguageMode.Auto, CoopHudStrings.ParseMode(null));
        Assert.Equal(CoopHudLanguageMode.Auto, CoopHudStrings.ParseMode("auto"));
        Assert.Equal(CoopHudLanguageMode.ZhCN, CoopHudStrings.ParseMode("zh"));
        Assert.Equal(CoopHudLanguageMode.ZhCN, CoopHudStrings.ParseMode("zh-CN"));
        Assert.Equal(CoopHudLanguageMode.EnUS, CoopHudStrings.ParseMode("en"));
        Assert.Equal(CoopHudLanguageMode.EnUS, CoopHudStrings.ParseMode("en-US"));
    }

    [Fact]
    public void NormalizeMode_RoundTripsPreferences()
    {
        Assert.Equal("auto", CoopHudStrings.NormalizeMode(CoopHudLanguageMode.Auto));
        Assert.Equal("zh", CoopHudStrings.NormalizeMode(CoopHudLanguageMode.ZhCN));
        Assert.Equal("en", CoopHudStrings.NormalizeMode(CoopHudLanguageMode.EnUS));
    }

    [Fact]
    public void Resolve_AutoFollowsGameLanguageAndOverridesWork()
    {
        Assert.Equal(CoopHudLanguage.ZhCN, CoopHudStrings.Resolve(CoopHudLanguageMode.Auto, true));
        Assert.Equal(CoopHudLanguage.EnUS, CoopHudStrings.Resolve(CoopHudLanguageMode.Auto, false));
        Assert.Equal(CoopHudLanguage.ZhCN, CoopHudStrings.Resolve(CoopHudLanguageMode.ZhCN, false));
        Assert.Equal(CoopHudLanguage.EnUS, CoopHudStrings.Resolve(CoopHudLanguageMode.EnUS, true));
        Assert.Equal("zh-CN", CoopHudStrings.ResolveCode(CoopHudLanguage.ZhCN));
        Assert.Equal("en", CoopHudStrings.ResolveCode(CoopHudLanguage.EnUS));
    }

    [Fact]
    public void SlotLabels_LocalizeFrontBack()
    {
        Assert.Equal("1前", CoopHudStrings.FormatSlotLabel(0, CoopHudLanguage.ZhCN));
        Assert.Equal("2后", CoopHudStrings.FormatSlotLabel(1, CoopHudLanguage.ZhCN));
        Assert.Equal("1st", CoopHudStrings.FormatSlotLabel(0, CoopHudLanguage.EnUS));
        Assert.Equal("2nd", CoopHudStrings.FormatSlotLabel(1, CoopHudLanguage.EnUS));
    }

    [Fact]
    public void ButtonsAndBadges_AreNonEmptyInBothLanguages()
    {
        foreach (CoopHudLanguage lang in new[] { CoopHudLanguage.ZhCN, CoopHudLanguage.EnUS })
        {
            Assert.False(string.IsNullOrWhiteSpace(CoopHudStrings.SwapButton(lang)));
            Assert.False(string.IsNullOrWhiteSpace(CoopHudStrings.GiftHint(lang)));
            Assert.False(string.IsNullOrWhiteSpace(CoopHudStrings.EvenButton(lang)));
            Assert.False(string.IsNullOrWhiteSpace(CoopHudStrings.PartyLabel(lang)));
            Assert.False(string.IsNullOrWhiteSpace(CoopHudStrings.ReadyBadge(lang)));
            Assert.False(string.IsNullOrWhiteSpace(CoopHudStrings.DownedBadge(lang)));
            Assert.False(string.IsNullOrWhiteSpace(CoopHudStrings.OfflineBadge(lang)));
            Assert.False(string.IsNullOrWhiteSpace(CoopHudStrings.RejoinBadge(lang)));
            Assert.False(string.IsNullOrWhiteSpace(CoopHudStrings.FormatWaitBadge("Shop", lang)));
            Assert.False(string.IsNullOrWhiteSpace(CoopHudStrings.FormatWorldName("Cinder", 0, lang)));
            Assert.False(string.IsNullOrWhiteSpace(CoopHudStrings.FormatCardHp(18, 20, 4, lang)));
            Assert.False(string.IsNullOrWhiteSpace(CoopHudStrings.FormatCardBattle(3, 5, 0, 1, lang)));
        }
    }

    [Fact]
    public void NodeNames_LocalizeKnownNodes()
    {
        Assert.Equal("商店", CoopHudStrings.LocalizeNodeName("Shop", CoopHudLanguage.ZhCN));
        Assert.Equal("事件", CoopHudStrings.LocalizeNodeName("Event", CoopHudLanguage.ZhCN));
        Assert.Equal("战后奖励", CoopHudStrings.LocalizeNodeName("BattleReward", CoopHudLanguage.ZhCN));
        Assert.Equal("战利品", CoopHudStrings.LocalizeNodeName("Loot", CoopHudLanguage.ZhCN));
        Assert.Equal("区域切换", CoopHudStrings.LocalizeNodeName("AreaFinish", CoopHudLanguage.ZhCN));
        Assert.Equal("Shop", CoopHudStrings.LocalizeNodeName("Shop", CoopHudLanguage.EnUS));
    }

    [Fact]
    public void WaitBadge_UsesLocalizedNodeName()
    {
        Assert.Equal("等待:商店", CoopHudStrings.FormatWaitBadge("Shop", CoopHudLanguage.ZhCN));
        Assert.Equal("WAIT:Shop", CoopHudStrings.FormatWaitBadge("Shop", CoopHudLanguage.EnUS));
    }

    [Fact]
    public void PartyCollapsedSummary_CompactsRemoteHp()
    {
        Assert.Equal("[队友 P2:18/20 >]", CoopHudStrings.FormatPartyCollapsed(2, 18, 20, CoopHudLanguage.ZhCN));
        Assert.Equal("[Party P2:18/20 >]", CoopHudStrings.FormatPartyCollapsed(2, 18, 20, CoopHudLanguage.EnUS));
        Assert.Equal("[队友 P2:18/20 v]", CoopHudStrings.FormatPartyCollapsed(2, 18, 20, CoopHudLanguage.ZhCN, true));
        Assert.Equal("[Party >]", CoopHudStrings.FormatPartyCollapsed(0, 0, 0, CoopHudLanguage.EnUS));
    }

    [Fact]
    public void StatusNotices_TranslateToChineseAndKeepEnglish()
    {
        Assert.Equal("等待房主选择下一个地图节点...",
            CoopHudStrings.LocalizeStatusNotice("Waiting for Host to pick next map tile...", CoopHudLanguage.ZhCN));
        Assert.Equal("等待 P2 完成商店...",
            CoopHudStrings.LocalizeStatusNotice("Waiting for P2 to finish Shop...", CoopHudLanguage.ZhCN));
        Assert.Equal("Waiting for Host to pick next map tile...",
            CoopHudStrings.LocalizeStatusNotice("Waiting for Host to pick next map tile...", CoopHudLanguage.EnUS));
        Assert.Equal("正在应用房主地图移动...",
            CoopHudStrings.LocalizeStatusNotice("Applying host map move...", CoopHudLanguage.ZhCN));
        Assert.Equal("胜利: cleared | 区域 2 | 战斗 5",
            CoopHudStrings.LocalizeStatusNotice("Victory: cleared | Area 2 | Battles 5", CoopHudLanguage.ZhCN));
    }

    [Fact]
    public void Toasts_FormatLocalizedMessages()
    {
        Assert.True(CoopHudStrings.GiftedToast("Heal", 3, 2, CoopHudLanguage.ZhCN).Contains("已赠送"));
        Assert.True(CoopHudStrings.GiftedToast("Heal", 3, 2, CoopHudLanguage.EnUS).Contains("Gifted"));
        Assert.True(CoopHudStrings.GiftFailedToast("busy", CoopHudLanguage.ZhCN).Contains("赠骰失败"));
        Assert.True(CoopHudStrings.DonatedToast(1, 2, CoopHudLanguage.ZhCN).Contains("分血"));
        Assert.False(string.IsNullOrWhiteSpace(CoopHudStrings.SwapRequestedToast(CoopHudLanguage.ZhCN)));
        Assert.False(string.IsNullOrWhiteSpace(CoopHudStrings.TopDowned(CoopHudLanguage.EnUS)));
    }

    [Fact]
    public void LanguageButtonLabel_ShowsAutoResolvedAndManualModes()
    {
        Assert.Equal("HUD Lang: Auto (中文)", CoopHudStrings.LanguageButtonLabel(CoopHudLanguageMode.Auto, true));
        Assert.Equal("HUD Lang: Auto (EN)", CoopHudStrings.LanguageButtonLabel(CoopHudLanguageMode.Auto, false));
        Assert.Equal("HUD Lang: 中文", CoopHudStrings.LanguageButtonLabel(CoopHudLanguageMode.ZhCN, false));
        Assert.Equal("HUD Lang: EN", CoopHudStrings.LanguageButtonLabel(CoopHudLanguageMode.EnUS, true));
    }
}
