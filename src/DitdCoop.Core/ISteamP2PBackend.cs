using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace DitdCoop.Core;

/// <summary>Steam 在线好友摘要，供大厅 UI 展示与一键邀请。</summary>
public sealed record SteamFriendInfo(ulong SteamId, string PersonaName, int PersonaState);

/// <summary>
/// Steam P2P 能力抽象：只暴露 Lobby、好友邀请与点对点可靠消息接口，
/// 由 Core 的状态机在纯 .NET 环境下完整仿真，游戏侧只提供薄适配实现。
/// </summary>
public interface ISteamP2PBackend : IDisposable
{
    bool IsAvailable { get; }
    ulong LocalSteamId { get; }
    string LocalPersonaName { get; }

    Task<ulong> CreateLobbyAsync(int maxMembers, bool friendsOnly);
    Task<bool> JoinLobbyAsync(ulong lobbyId);
    void LeaveLobby(ulong lobbyId);
    void SetLobbyData(ulong lobbyId, string key, string value);
    string GetLobbyData(ulong lobbyId, string key);
    ulong GetLobbyOwner(ulong lobbyId);
    IReadOnlyList<ulong> GetLobbyMembers(ulong lobbyId);

    void OpenInviteOverlay(ulong lobbyId);
    IReadOnlyList<SteamFriendInfo> GetOnlineFriends();
    bool InviteFriend(ulong lobbyId, ulong friendSteamId);

    bool AcceptSession(ulong remoteSteamId);
    void CloseSession(ulong remoteSteamId);
    bool SendReliable(ulong remoteSteamId, byte[] payload, int channel);
    void PollMessages(int channel, Action<ulong, byte[]> onMessage);

    /// <summary>lobbyId, memberSteamId, joined；成员离开时 joined=false。</summary>
    event Action<ulong, ulong, bool>? LobbyMemberChanged;
    /// <summary>收到好友通过 Steam 邀请点击加入大厅的请求。</summary>
    event Action<ulong>? LobbyJoinRequested;
    /// <summary>远端向本端发起 P2P 会话请求。</summary>
    event Action<ulong>? SessionRequested;
    /// <summary>与指定远端的 P2P 会话失败或断开。</summary>
    event Action<ulong, string>? SessionFailed;
}
