using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using DitdCoop.Core;
using Il2Cpp;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Il2CppSteamworks;
using MelonLoader;

namespace DitdCoop.Transport.Steam;

/// <summary>
/// Steamworks.NET（IL2CPP）后端薄适配：仅封装 SteamMatchmaking / SteamNetworkingMessages /
/// SteamFriends / SteamUser，所有回调对象保存在实例字段防止 GC，Dispose 时统一释放。
/// 游戏未初始化 Steam 或离线时所有入口安全降级，不抛出未捕获的原生异常。
/// </summary>
public sealed class Il2CppSteamworksBackend : ISteamP2PBackend
{
    private const int MaxBatchMessages = 32;
    private const int MaxMessageBytes = 512 * 1024;

    private readonly bool _available;
    private readonly ulong _localSteamId;
    private readonly string _localPersonaName = "Offline";

    // 持久持有回调对象，避免被 GC 回收导致原生回调悬空。
    private Callback<LobbyChatUpdate_t>? _lobbyChatUpdateCallback;
    private Callback<GameLobbyJoinRequested_t>? _gameLobbyJoinRequestedCallback;
    private Callback<SteamNetworkingMessagesSessionRequest_t>? _sessionRequestCallback;
    private Callback<SteamNetworkingMessagesSessionFailed_t>? _sessionFailedCallback;
    private CallResult<LobbyCreated_t>? _createLobbyResult;
    private CallResult<LobbyEnter_t>? _joinLobbyResult;
    private readonly List<object> _pendingApiCallResults = new();
    private readonly Il2CppStructArray<IntPtr> _receiveBuffer = new Il2CppStructArray<IntPtr>(MaxBatchMessages);
    private bool _disposed;

    public Il2CppSteamworksBackend()
    {
        bool available = false;
        ulong localId = 0;
        string persona = "Offline";
        try
        {
            available = SteamManager.Initialized;
            if (available)
            {
                CSteamID id = SteamUser.GetSteamID();
                if (id.IsValid())
                {
                    localId = (ulong)id;
                    persona = SteamFriends.GetPersonaName() ?? "SteamUser";
                }
                else
                {
                    available = false;
                }
            }
        }
        catch (Exception ex)
        {
            available = false;
            MelonLogger.Warning($"[SteamBackend] init probe failed: {ex.Message}");
        }

        _available = available;
        _localSteamId = localId;
        _localPersonaName = persona;
        if (_available)
            TryRegisterCallbacks();
    }

    public bool IsAvailable => _available && !_disposed;
    public ulong LocalSteamId => _localSteamId;
    public string LocalPersonaName => _localPersonaName;

    public event Action<ulong, ulong, bool>? LobbyMemberChanged;
    public event Action<ulong>? LobbyJoinRequested;
    public event Action<ulong>? SessionRequested;
    public event Action<ulong, string>? SessionFailed;

    private void TryRegisterCallbacks()
    {
        try
        {
            _lobbyChatUpdateCallback = Callback<LobbyChatUpdate_t>.Create(
                (Callback<LobbyChatUpdate_t>.DispatchDelegate)(cb =>
                {
                    try
                    {
                        ulong lobby = cb.m_ulSteamIDLobby;
                        ulong member = cb.m_ulSteamIDUserChanged;
                        bool joined = (cb.m_rgfChatMemberStateChange & (uint)EChatMemberStateChange.k_EChatMemberStateChangeEntered) != 0;
                        LobbyMemberChanged?.Invoke(lobby, member, joined);
                    }
                    catch (Exception ex)
                    {
                        MelonLogger.Warning($"[SteamBackend] LobbyChatUpdate callback failed: {ex.Message}");
                    }
                }));

            _gameLobbyJoinRequestedCallback = Callback<GameLobbyJoinRequested_t>.Create(
                (Callback<GameLobbyJoinRequested_t>.DispatchDelegate)(cb =>
                {
                    try
                    {
                        ulong lobby = (ulong)cb.m_steamIDLobby;
                        if (lobby != 0) LobbyJoinRequested?.Invoke(lobby);
                    }
                    catch (Exception ex)
                    {
                        MelonLogger.Warning($"[SteamBackend] GameLobbyJoinRequested callback failed: {ex.Message}");
                    }
                }));

            _sessionRequestCallback = Callback<SteamNetworkingMessagesSessionRequest_t>.Create(
                (Callback<SteamNetworkingMessagesSessionRequest_t>.DispatchDelegate)(cb =>
                {
                    try
                    {
                        SteamNetworkingIdentity identity = cb.m_identityRemote;
                        ulong remote = identity != null ? identity.GetSteamID64() : 0;
                        if (remote != 0) SessionRequested?.Invoke(remote);
                    }
                    catch (Exception ex)
                    {
                        MelonLogger.Warning($"[SteamBackend] SessionRequested callback failed: {ex.Message}");
                    }
                }));

            _sessionFailedCallback = Callback<SteamNetworkingMessagesSessionFailed_t>.Create(
                (Callback<SteamNetworkingMessagesSessionFailed_t>.DispatchDelegate)(cb =>
                {
                    try
                    {
                        ulong remote = 0;
                        try
                        {
                            SteamNetConnectionInfo_t info = cb.m_info;
                            if (info != null && info.m_identityRemote != null)
                                remote = info.m_identityRemote.GetSteamID64();
                        }
                        catch { }
                        string reason = "session_failed";
                        try { reason = info_safe(cb); } catch { }
                        SessionFailed?.Invoke(remote, reason);
                    }
                    catch (Exception ex)
                    {
                        MelonLogger.Warning($"[SteamBackend] SessionFailed callback failed: {ex.Message}");
                    }

                    static string info_safe(SteamNetworkingMessagesSessionFailed_t cb)
                    {
                        try
                        {
                            SteamNetConnectionInfo_t info = cb.m_info;
                            if (info != null && !string.IsNullOrWhiteSpace(info.m_szEndDebug))
                                return info.m_szEndDebug;
                        }
                        catch { }
                        return "session_failed";
                    }
                }));
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SteamBackend] register callbacks failed: {ex.Message}");
        }
    }

    public Task<ulong> CreateLobbyAsync(int maxMembers, bool friendsOnly)
    {
        if (!IsAvailable) return Task.FromResult(0UL);
        try
        {
            DisposeCallResult(ref _createLobbyResult);
            var result = CallResult<LobbyCreated_t>.Create();
            var tcs = new TaskCompletionSource<ulong>(TaskCreationOptions.RunContinuationsAsynchronously);
            result.Set(
                SteamMatchmaking.CreateLobby(
                    friendsOnly ? ELobbyType.k_ELobbyTypeFriendsOnly : ELobbyType.k_ELobbyTypePublic,
                    Math.Max(2, maxMembers)),
                (CallResult<LobbyCreated_t>.APIDispatchDelegate)((cb, ioFail) =>
                {
                    ulong lobby = 0;
                    try
                    {
                        if (!ioFail && cb.m_eResult == EResult.k_EResultOK)
                            lobby = cb.m_ulSteamIDLobby;
                    }
                    catch (Exception ex)
                    {
                        MelonLogger.Warning($"[SteamBackend] CreateLobby callback failed: {ex.Message}");
                    }
                    tcs.TrySetResult(lobby);
                }));
            _createLobbyResult = result;
            return tcs.Task;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SteamBackend] CreateLobby failed: {ex.Message}");
            return Task.FromResult(0UL);
        }
    }

    public Task<bool> JoinLobbyAsync(ulong lobbyId)
    {
        if (!IsAvailable || lobbyId == 0) return Task.FromResult(false);
        try
        {
            DisposeCallResult(ref _joinLobbyResult);
            var result = CallResult<LobbyEnter_t>.Create();
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            result.Set(
                SteamMatchmaking.JoinLobby(new CSteamID(lobbyId)),
                (CallResult<LobbyEnter_t>.APIDispatchDelegate)((cb, ioFail) =>
                {
                    bool entered = false;
                    try
                    {
                        // LobbyEnter 响应码 1 为成功（k_EChatRoomEnterResponseSuccess）。
                        entered = !ioFail && cb.m_EChatRoomEnterResponse == 1;
                    }
                    catch (Exception ex)
                    {
                        MelonLogger.Warning($"[SteamBackend] JoinLobby callback failed: {ex.Message}");
                    }
                    tcs.TrySetResult(entered);
                }));
            _joinLobbyResult = result;
            return tcs.Task;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SteamBackend] JoinLobby failed: {ex.Message}");
            return Task.FromResult(false);
        }
    }

    public void LeaveLobby(ulong lobbyId)
    {
        if (!_available || lobbyId == 0) return;
        try { SteamMatchmaking.LeaveLobby(new CSteamID(lobbyId)); }
        catch (Exception ex) { MelonLogger.Warning($"[SteamBackend] LeaveLobby failed: {ex.Message}"); }
    }

    public void SetLobbyData(ulong lobbyId, string key, string value)
    {
        if (!_available || lobbyId == 0) return;
        try { SteamMatchmaking.SetLobbyData(new CSteamID(lobbyId), key ?? string.Empty, value ?? string.Empty); }
        catch (Exception ex) { MelonLogger.Warning($"[SteamBackend] SetLobbyData failed: {ex.Message}"); }
    }

    public string GetLobbyData(ulong lobbyId, string key)
    {
        if (!_available || lobbyId == 0) return string.Empty;
        try { return SteamMatchmaking.GetLobbyData(new CSteamID(lobbyId), key ?? string.Empty) ?? string.Empty; }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SteamBackend] GetLobbyData failed: {ex.Message}");
            return string.Empty;
        }
    }

    public ulong GetLobbyOwner(ulong lobbyId)
    {
        if (!_available || lobbyId == 0) return 0;
        try { return (ulong)SteamMatchmaking.GetLobbyOwner(new CSteamID(lobbyId)); }
        catch { return 0; }
    }

    public IReadOnlyList<ulong> GetLobbyMembers(ulong lobbyId)
    {
        var members = new List<ulong>();
        if (!_available || lobbyId == 0) return members;
        try
        {
            CSteamID lobby = new CSteamID(lobbyId);
            int count = SteamMatchmaking.GetNumLobbyMembers(lobby);
            for (int i = 0; i < count; i++)
            {
                CSteamID member = SteamMatchmaking.GetLobbyMemberByIndex(lobby, i);
                ulong id = (ulong)member;
                if (id != 0) members.Add(id);
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SteamBackend] GetLobbyMembers failed: {ex.Message}");
        }
        return members;
    }

    public void OpenInviteOverlay(ulong lobbyId)
    {
        if (!_available || lobbyId == 0) return;
        try { SteamFriends.ActivateGameOverlayInviteDialog(new CSteamID(lobbyId)); }
        catch (Exception ex) { MelonLogger.Warning($"[SteamBackend] ActivateGameOverlayInviteDialog failed: {ex.Message}"); }
    }

    public IReadOnlyList<SteamFriendInfo> GetOnlineFriends()
    {
        var friends = new List<SteamFriendInfo>();
        if (!_available) return friends;
        try
        {
            int count = SteamFriends.GetFriendCount(EFriendFlags.k_EFriendFlagImmediate);
            for (int i = 0; i < count && friends.Count < 32; i++)
            {
                CSteamID friendId = SteamFriends.GetFriendByIndex(i, EFriendFlags.k_EFriendFlagImmediate);
                ulong id = (ulong)friendId;
                if (id == 0) continue;
                EPersonaState state = EPersonaState.k_EPersonaStateOffline;
                try { state = SteamFriends.GetFriendPersonaState(friendId); } catch { }
                if (state == EPersonaState.k_EPersonaStateOffline) continue;
                string name = "Friend";
                try { name = SteamFriends.GetFriendPersonaName(friendId) ?? "Friend"; } catch { }
                friends.Add(new SteamFriendInfo(id, name, (int)state));
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SteamBackend] GetOnlineFriends failed: {ex.Message}");
        }
        return friends;
    }

    public bool InviteFriend(ulong lobbyId, ulong friendSteamId)
    {
        if (!_available || lobbyId == 0 || friendSteamId == 0) return false;
        try
        {
            return SteamMatchmaking.InviteUserToLobby(new CSteamID(lobbyId), new CSteamID(friendSteamId));
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SteamBackend] InviteUserToLobby failed: {ex.Message}");
            return false;
        }
    }

    public bool AcceptSession(ulong remoteSteamId)
    {
        if (!_available || remoteSteamId == 0) return false;
        try
        {
            SteamNetworkingIdentity identity = BuildIdentity(remoteSteamId);
            return SteamNetworkingMessages.AcceptSessionWithUser(ref identity);
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SteamBackend] AcceptSessionWithUser failed: {ex.Message}");
            return false;
        }
    }

    public void CloseSession(ulong remoteSteamId)
    {
        if (!_available || remoteSteamId == 0) return;
        try
        {
            SteamNetworkingIdentity identity = BuildIdentity(remoteSteamId);
            SteamNetworkingMessages.CloseSessionWithUser(ref identity);
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SteamBackend] CloseSessionWithUser failed: {ex.Message}");
        }
    }

    public bool SendReliable(ulong remoteSteamId, byte[] payload, int channel)
    {
        if (!_available || remoteSteamId == 0 || payload == null || payload.Length == 0 || payload.Length > MaxMessageBytes)
            return false;
        IntPtr buffer = IntPtr.Zero;
        try
        {
            buffer = Marshal.AllocHGlobal(payload.Length);
            Marshal.Copy(payload, 0, buffer, payload.Length);
            SteamNetworkingIdentity identity = BuildIdentity(remoteSteamId);
            int flags = Constants.k_nSteamNetworkingSend_Reliable
                | Constants.k_nSteamNetworkingSend_AutoRestartBrokenSession;
            EResult result = SteamNetworkingMessages.SendMessageToUser(
                ref identity,
                buffer,
                (uint)payload.Length,
                flags,
                channel);
            return result == EResult.k_EResultOK;
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SteamBackend] SendMessageToUser failed: {ex.Message}");
            return false;
        }
        finally
        {
            if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
        }
    }

    public void PollMessages(int channel, Action<ulong, byte[]> onMessage)
    {
        if (!IsAvailable || onMessage == null) return;
        try
        {
            int count = SteamNetworkingMessages.ReceiveMessagesOnChannel(channel, _receiveBuffer, MaxBatchMessages);
            for (int i = 0; i < count; i++)
            {
                IntPtr ptr = _receiveBuffer[i];
                if (ptr == IntPtr.Zero) continue;
                try
                {
                    SteamNetworkingMessage_t message = SteamNetworkingMessage_t.FromIntPtr(ptr);
                    if (message == null) continue;
                    int size = message.m_cbSize;
                    if (size <= 0 || size > MaxMessageBytes) continue;
                    IntPtr data = message.m_pData;
                    if (data == IntPtr.Zero) continue;
                    byte[] copy = new byte[size];
                    Marshal.Copy(data, copy, 0, size);
                    ulong remote = 0;
                    try
                    {
                        SteamNetworkingIdentity peer = message.m_identityPeer;
                        if (peer != null) remote = peer.GetSteamID64();
                    }
                    catch { }
                    onMessage(remote, copy);
                }
                finally
                {
                    // SteamNetworkingMessage_t 由原生分配，必须显式 Release 避免泄漏。
                    try { SteamNetworkingMessage_t.Release(ptr); } catch { }
                }
            }
        }
        catch (Exception ex)
        {
            MelonLogger.Warning($"[SteamBackend] ReceiveMessagesOnChannel failed: {ex.Message}");
        }
    }

    private static SteamNetworkingIdentity BuildIdentity(ulong steamId)
    {
        var identity = new SteamNetworkingIdentity();
        identity.SetSteamID(new CSteamID(steamId));
        return identity;
    }

    private static void DisposeCallResult<T>(ref CallResult<T>? result)
    {
        if (result == null) return;
        try { result.Dispose(); } catch { }
        result = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        DisposeCallResult(ref _createLobbyResult);
        DisposeCallResult(ref _joinLobbyResult);
        try { _lobbyChatUpdateCallback?.Dispose(); } catch { }
        try { _gameLobbyJoinRequestedCallback?.Dispose(); } catch { }
        try { _sessionRequestCallback?.Dispose(); } catch { }
        try { _sessionFailedCallback?.Dispose(); } catch { }
        _lobbyChatUpdateCallback = null;
        _gameLobbyJoinRequestedCallback = null;
        _sessionRequestCallback = null;
        _sessionFailedCallback = null;
        _pendingApiCallResults.Clear();
    }
}
