using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DitdCoop.Protocol;

namespace DitdCoop.Core;

/// <summary>
/// 基于 ISteamP2PBackend 的纯逻辑 Steam P2P 传输：
/// 负责 Lobby 创建/加入、协议元数据校验、成员变更与断线重连、可靠消息收发队列。
/// 不引用任何 Unity/IL2CPP 类型，可在 L1 单测中配合 Fake 后端完整验证。
/// </summary>
public class SteamP2PTransportCore : ITransport, IDisposable
{
    public const int MaxPayloadBytes = 512 * 1024;
    public const int DefaultChannel = 0;

    private readonly ISteamP2PBackend _backend;
    private readonly bool _isHost;
    private readonly ulong _targetLobbyId;
    private readonly int _maxMembers;
    private readonly object _stateLock = new object();
    private readonly ConcurrentQueue<byte[]> _received = new ConcurrentQueue<byte[]>();

    private bool _started;
    private bool _connected;
    private bool _disposed;
    private bool _disconnectRaised;
    private ulong _lobbyId;
    private ulong _hostSteamId;
    private ulong _remoteSteamId;
    private string _lastError = string.Empty;

    public SteamP2PTransportCore(
        ISteamP2PBackend backend,
        bool isHost,
        ulong targetLobbyId = 0,
        int maxMembers = 2)
    {
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        if (maxMembers < 2) throw new ArgumentOutOfRangeException(nameof(maxMembers));
        _isHost = isHost;
        _targetLobbyId = targetLobbyId;
        _maxMembers = maxMembers;

        _backend.LobbyMemberChanged += OnLobbyMemberChanged;
        _backend.SessionRequested += OnSessionRequested;
        _backend.SessionFailed += OnSessionFailed;
    }

    public bool IsConnected
    {
        get { lock (_stateLock) return _connected; }
    }

    public ulong LobbyId
    {
        get { lock (_stateLock) return _lobbyId; }
    }

    public ulong HostSteamId
    {
        get { lock (_stateLock) return _hostSteamId; }
    }

    public ulong RemoteSteamId
    {
        get { lock (_stateLock) return _remoteSteamId; }
    }

    public string LastError
    {
        get { lock (_stateLock) return _lastError; }
    }

    public bool IsHost => _isHost;
    public ISteamP2PBackend Backend => _backend;

    public event Action? Connected;
    public event Action<string>? Disconnected;

    public async Task StartAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_stateLock)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(SteamP2PTransportCore));
            if (_started) throw new InvalidOperationException("transport already started");
            _started = true;
            _connected = false;
            _disconnectRaised = false;
        }

        if (!_backend.IsAvailable)
        {
            lock (_stateLock) { _started = false; _lastError = "steam_unavailable"; }
            throw new InvalidOperationException("steam_unavailable");
        }

        if (_isHost)
        {
            ulong lobbyId = await _backend.CreateLobbyAsync(_maxMembers, true).ConfigureAwait(true);
            if (lobbyId == 0)
            {
                lock (_stateLock) { _started = false; _lastError = "create_lobby_failed"; }
                throw new InvalidOperationException("create_lobby_failed");
            }
            lock (_stateLock)
            {
                _lobbyId = lobbyId;
                _hostSteamId = _backend.LocalSteamId;
            }
            _backend.SetLobbyData(lobbyId, "ditd_coop_proto", ProtocolVersions.ProtocolVersion);
            _backend.SetLobbyData(lobbyId, "ditd_coop_host_name", _backend.LocalPersonaName ?? string.Empty);
            _backend.SetLobbyData(lobbyId, "ditd_coop_host_steamid", _backend.LocalSteamId.ToString());
        }
        else
        {
            if (_targetLobbyId == 0)
            {
                lock (_stateLock) { _started = false; _lastError = "invalid_lobby_id"; }
                throw new ArgumentException("target lobby id is required", nameof(_targetLobbyId));
            }
            bool joined = await _backend.JoinLobbyAsync(_targetLobbyId).ConfigureAwait(true);
            if (!joined)
            {
                lock (_stateLock) { _started = false; _lastError = "join_lobby_failed"; }
                throw new InvalidOperationException("join_lobby_failed");
            }

            string proto = _backend.GetLobbyData(_targetLobbyId, "ditd_coop_proto") ?? string.Empty;
            if (!string.Equals(proto, ProtocolVersions.ProtocolVersion, StringComparison.Ordinal))
            {
                _backend.LeaveLobby(_targetLobbyId);
                lock (_stateLock) { _started = false; _lastError = "protocol_version_mismatch"; }
                throw new InvalidOperationException(
                    $"protocol_version mismatch: expected {ProtocolVersions.ProtocolVersion}, got {proto}");
            }

            ulong hostId = _backend.GetLobbyOwner(_targetLobbyId);
            if (hostId == 0)
            {
                string raw = _backend.GetLobbyData(_targetLobbyId, "ditd_coop_host_steamid") ?? string.Empty;
                ulong.TryParse(raw, out hostId);
            }
            if (hostId == 0 || hostId == _backend.LocalSteamId)
            {
                _backend.LeaveLobby(_targetLobbyId);
                lock (_stateLock) { _started = false; _lastError = "invalid_host_id"; }
                throw new InvalidOperationException("invalid_host_id");
            }

            lock (_stateLock)
            {
                _lobbyId = _targetLobbyId;
                _hostSteamId = hostId;
                _remoteSteamId = hostId;
            }
            // 客户端主动向主机发起会话握手，便于主机侧 SessionRequested 路径统一接受。
            _backend.AcceptSession(hostId);
            MarkConnected(hostId);
        }
    }

    public Task StopAsync()
    {
        ulong lobby;
        ulong remote;
        lock (_stateLock)
        {
            if (!_started)
                return Task.CompletedTask;
            _started = false;
            _connected = false;
            lobby = _lobbyId;
            remote = _remoteSteamId;
            _disconnectRaised = true;
        }

        try
        {
            if (remote != 0) _backend.CloseSession(remote);
        }
        catch (Exception ex)
        {
            lock (_stateLock) _lastError = ex.Message;
        }
        try
        {
            if (lobby != 0) _backend.LeaveLobby(lobby);
        }
        catch (Exception ex)
        {
            lock (_stateLock) _lastError = ex.Message;
        }
        return Task.CompletedTask;
    }

    public Task SendAsync(byte[] payload, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ct.ThrowIfCancellationRequested();
        if (payload.Length == 0 || payload.Length > MaxPayloadBytes)
            throw new InvalidDataException($"payload size {payload.Length} exceeds limit {MaxPayloadBytes}");

        ulong remote;
        bool connected;
        lock (_stateLock)
        {
            if (!_started)
            {
                lock (_stateLock) _lastError = "transport_not_started";
                return Task.CompletedTask;
            }
            connected = _connected;
            remote = _remoteSteamId;
        }
        if (!connected || remote == 0)
            return Task.CompletedTask;

        byte[] copy = new byte[payload.Length];
        Buffer.BlockCopy(payload, 0, copy, 0, payload.Length);
        bool ok;
        try
        {
            ok = _backend.SendReliable(remote, copy, DefaultChannel);
        }
        catch (Exception ex)
        {
            lock (_stateLock) _lastError = ex.Message;
            TriggerDisconnected("send_failed");
            return Task.CompletedTask;
        }
        if (!ok)
        {
            lock (_stateLock) _lastError = "send_reliable_failed";
            TriggerDisconnected("send_failed");
        }
        return Task.CompletedTask;
    }

    public bool TryDequeue(out byte[] payload) => _received.TryDequeue(out payload!);

    /// <summary>由游戏主线程每帧调用，把 Steam 回调线程收到的消息帧泵入队列。</summary>
    public virtual void Tick()
    {
        if (_disposed) return;
        try
        {
            _backend.PollMessages(DefaultChannel, (remote, data) =>
            {
                if (data == null || data.Length == 0 || data.Length > MaxPayloadBytes) return;
                byte[] copy = new byte[data.Length];
                Buffer.BlockCopy(data, 0, copy, 0, data.Length);
                _received.Enqueue(copy);
            });
        }
        catch (Exception ex)
        {
            lock (_stateLock) _lastError = ex.Message;
        }
    }

    public void OpenInviteOverlay()
    {
        ulong lobby = LobbyId;
        if (lobby != 0) _backend.OpenInviteOverlay(lobby);
    }

    public IReadOnlyList<SteamFriendInfo> GetOnlineFriends()
    {
        try { return _backend.GetOnlineFriends() ?? Array.Empty<SteamFriendInfo>(); }
        catch (Exception ex)
        {
            lock (_stateLock) _lastError = ex.Message;
            return Array.Empty<SteamFriendInfo>();
        }
    }

    public bool InviteFriend(ulong friendSteamId)
    {
        ulong lobby = LobbyId;
        if (lobby == 0 || friendSteamId == 0) return false;
        try { return _backend.InviteFriend(lobby, friendSteamId); }
        catch (Exception ex)
        {
            lock (_stateLock) _lastError = ex.Message;
            return false;
        }
    }

    private void OnLobbyMemberChanged(ulong lobbyId, ulong memberId, bool joined)
    {
        bool shouldDisconnect = false;
        string reason = string.Empty;
        lock (_stateLock)
        {
            if (!_started || lobbyId != _lobbyId) return;
            if (_isHost)
            {
                if (memberId == _backend.LocalSteamId) return;
                if (!joined && memberId == _remoteSteamId)
                {
                    _connected = false;
                    shouldDisconnect = !_disconnectRaised;
                    _disconnectRaised = true;
                    reason = "lobby_member_left";
                }
            }
            else
            {
                if ((memberId == _remoteSteamId && !joined) || (memberId == _backend.LocalSteamId && !joined))
                {
                    _connected = false;
                    shouldDisconnect = !_disconnectRaised;
                    _disconnectRaised = true;
                    reason = memberId == _remoteSteamId ? "host_left" : "left_lobby";
                }
            }
        }
        if (shouldDisconnect) RaiseDisconnected(reason);
    }

    private void OnSessionRequested(ulong remoteSteamId)
    {
        if (remoteSteamId == 0) return;
        bool accept = false;
        lock (_stateLock)
        {
            if (!_started) return;
            if (_isHost)
            {
                accept = remoteSteamId != _backend.LocalSteamId;
            }
            else
            {
                accept = remoteSteamId == _hostSteamId;
            }
        }
        if (!accept) return;

        if (_isHost)
        {
            // 仅接受当前 Lobby 成员的会话请求，防止陌生 SteamID 直连。
            bool member = false;
            try
            {
                IReadOnlyList<ulong> members = _backend.GetLobbyMembers(_lobbyId);
                if (members != null) member = members.Contains(remoteSteamId);
            }
            catch
            {
                member = false;
            }
            if (!member)
            {
                lock (_stateLock) _lastError = $"session_request_rejected_non_member:{remoteSteamId}";
                return;
            }
        }

        bool accepted = false;
        try { accepted = _backend.AcceptSession(remoteSteamId); }
        catch (Exception ex) { lock (_stateLock) _lastError = ex.Message; }
        if (!accepted) return;

        MarkConnected(remoteSteamId);
    }

    private void OnSessionFailed(ulong remoteSteamId, string reason)
    {
        bool shouldDisconnect = false;
        lock (_stateLock)
        {
            if (!_started) return;
            bool matches = _isHost
                ? remoteSteamId == _remoteSteamId
                : remoteSteamId == _hostSteamId || remoteSteamId == _remoteSteamId;
            if (!matches) return;
            _connected = false;
            if (!_disconnectRaised)
            {
                _disconnectRaised = true;
                shouldDisconnect = true;
            }
            if (!string.IsNullOrWhiteSpace(reason)) _lastError = reason;
        }
        if (shouldDisconnect)
            RaiseDisconnected(string.IsNullOrWhiteSpace(reason) ? "session_failed" : $"session_failed:{reason}");
    }

    private void MarkConnected(ulong remoteSteamId)
    {
        bool raise = false;
        lock (_stateLock)
        {
            if (!_started) return;
            if (remoteSteamId != 0) _remoteSteamId = remoteSteamId;
            if (!_connected)
            {
                _connected = true;
                raise = true;
            }
            _disconnectRaised = false;
        }
        if (raise) RaiseConnected();
    }

    private void TriggerDisconnected(string reason)
    {
        bool raise;
        lock (_stateLock)
        {
            _connected = false;
            raise = !_disconnectRaised;
            _disconnectRaised = true;
        }
        if (raise) RaiseDisconnected(reason);
    }

    private void RaiseConnected()
    {
        try { Connected?.Invoke(); } catch { }
    }

    private void RaiseDisconnected(string reason)
    {
        try { Disconnected?.Invoke(reason); } catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        // Dispose 时若仍处于 started，先关闭会话并离开 Lobby，避免 Steam 侧残留幽灵房间。
        try { StopAsync().GetAwaiter().GetResult(); } catch { }
        _disposed = true;
        _backend.LobbyMemberChanged -= OnLobbyMemberChanged;
        _backend.SessionRequested -= OnSessionRequested;
        _backend.SessionFailed -= OnSessionFailed;
        lock (_stateLock)
        {
            _started = false;
            _connected = false;
        }
    }
}
