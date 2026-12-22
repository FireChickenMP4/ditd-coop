using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using DitdCoop.Core;
using DitdCoop.Protocol;
using MelonLoader;

namespace DitdCoop.Transport.Steam;

/// <summary>
/// Steam P2P 运行时传输入口：组合 Il2CppSteamworksBackend 与核心状态机 SteamP2PTransportCore，
/// 并把 GameLobbyJoinRequested 邀请回调上抛给大厅控制器。
/// </summary>
public sealed class SteamP2PTransport : ITransport, IDisposable
{
    private readonly Il2CppSteamworksBackend _backend;
    private readonly SteamP2PTransportCore _core;

    private SteamP2PTransport(Il2CppSteamworksBackend backend, bool isHost, ulong lobbyId, int maxMembers)
    {
        _backend = backend;
        _core = new SteamP2PTransportCore(backend, isHost, lobbyId, maxMembers);
    }

    public static SteamP2PTransport CreateHost(int maxMembers = 2)
    {
        var backend = new Il2CppSteamworksBackend();
        return new SteamP2PTransport(backend, isHost: true, lobbyId: 0, maxMembers: maxMembers);
    }

    public static SteamP2PTransport CreateClient(ulong lobbyId)
    {
        var backend = new Il2CppSteamworksBackend();
        return new SteamP2PTransport(backend, isHost: false, lobbyId: lobbyId, maxMembers: 2);
    }

    /// <summary>无副作用的 Steam 可用性探针：离线或未登录时返回 false 且不创建任何回调对象。</summary>
    public static bool ProbeAvailable(out ulong localSteamId, out string personaName)
    {
        localSteamId = 0;
        personaName = "Offline";
        try
        {
            if (!Il2Cpp.SteamManager.Initialized) return false;
            Il2CppSteamworks.CSteamID id = Il2CppSteamworks.SteamUser.GetSteamID();
            if (!id.IsValid()) return false;
            localSteamId = (ulong)id;
            try { personaName = Il2CppSteamworks.SteamFriends.GetPersonaName() ?? "SteamUser"; } catch { }
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool IsAvailable => _backend.IsAvailable;
    public ulong LocalSteamId => _backend.LocalSteamId;
    public string LocalPersonaName => _backend.LocalPersonaName;
    public ulong LobbyId => _core.LobbyId;
    public ulong RemoteSteamId => _core.RemoteSteamId;
    public string LastError => _core.LastError;
    public bool IsConnected => _core.IsConnected;

    public event Action? Connected
    {
        add => _core.Connected += value;
        remove => _core.Connected -= value;
    }

    public event Action<string>? Disconnected
    {
        add => _core.Disconnected += value;
        remove => _core.Disconnected -= value;
    }

    /// <summary>好友在 Steam Overlay 中点击加入邀请时触发。</summary>
    public event Action<ulong>? LobbyJoinRequested
    {
        add => _backend.LobbyJoinRequested += value;
        remove => _backend.LobbyJoinRequested -= value;
    }

    public Task StartAsync(CancellationToken ct = default) => _core.StartAsync(ct);
    public Task StopAsync() => _core.StopAsync();
    public Task SendAsync(byte[] payload, CancellationToken ct = default) => _core.SendAsync(payload, ct);
    public bool TryDequeue(out byte[] payload) => _core.TryDequeue(out payload);

    /// <summary>主线程每帧泵出 Steam 回调期间到达的 P2P 消息帧。</summary>
    public void Tick() => _core.Tick();

    public void OpenInviteOverlay() => _core.OpenInviteOverlay();
    public IReadOnlyList<SteamFriendInfo> GetOnlineFriends() => _core.GetOnlineFriends();
    public bool InviteFriend(ulong friendSteamId) => _core.InviteFriend(friendSteamId);

    public void Dispose()
    {
        try { _core.Dispose(); } catch (Exception ex) { MelonLogger.Warning($"[SteamTransport] core dispose failed: {ex.Message}"); }
        try { _backend.Dispose(); } catch (Exception ex) { MelonLogger.Warning($"[SteamTransport] backend dispose failed: {ex.Message}"); }
    }
}
