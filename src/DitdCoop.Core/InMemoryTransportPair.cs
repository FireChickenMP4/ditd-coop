using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace DitdCoop.Core;

/// <summary>
/// 一对直连内存传输端点，供无 Socket 双端仿真测试使用；
/// 两端共享连接状态与各自收件队列，收发语义与 LAN 传输保持一致。
/// </summary>
public sealed class InMemoryTransportPair
{
    private readonly InMemoryTransportLink _link = new();

    public InMemoryTransportPair()
    {
        HostEnd = new InMemoryTransport(_link, 0);
        ClientEnd = new InMemoryTransport(_link, 1);
        _link.Ends = new InMemoryTransport[] { HostEnd, ClientEnd };
    }

    public InMemoryTransport HostEnd { get; }
    public InMemoryTransport ClientEnd { get; }

    /// <summary>模拟 Client 断线重连：丢弃旧客户端端点并创建可重新建连的新端点，Host 端保持不变。</summary>
    public InMemoryTransport CreateFreshClientEnd()
    {
        lock (_link.Gate)
        {
            _link.Started[1] = false;
            _link.Connected = false;
            while (_link.Inbox[0].TryDequeue(out _)) { }
            while (_link.Inbox[1].TryDequeue(out _)) { }
            var fresh = new InMemoryTransport(_link, 1);
            _link.Ends[1] = fresh;
            return fresh;
        }
    }
}

internal sealed class InMemoryTransportLink
{
    public readonly object Gate = new();
    public readonly bool[] Started = new bool[2];
    public readonly ConcurrentQueue<byte[]>[] Inbox = { new(), new() };
    public bool Connected;
    public InMemoryTransport[] Ends = Array.Empty<InMemoryTransport>();
}

public sealed class InMemoryTransport : ITransport
{
    private readonly InMemoryTransportLink _link;
    private readonly int _index;

    internal InMemoryTransport(InMemoryTransportLink link, int index)
    {
        _link = link;
        _index = index;
    }

    public bool IsConnected
    {
        get
        {
            lock (_link.Gate) return _link.Connected;
        }
    }

    public event Action? Connected;
    public event Action<string>? Disconnected;

    public Task StartAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        InMemoryTransport[]? toNotify = null;
        lock (_link.Gate)
        {
            if (_link.Started[_index])
                throw new InvalidOperationException("transport already started");
            _link.Started[_index] = true;

            // 两端都启动后自动建立连接（模拟 TCP 建连完成）
            if (_link.Started[0] && _link.Started[1] && !_link.Connected)
            {
                _link.Connected = true;
                toNotify = _link.Ends;
            }
        }

        if (toNotify != null)
        {
            foreach (InMemoryTransport end in toNotify)
                end.RaiseConnected();
        }
        return Task.CompletedTask;
    }

    public Task StopAsync()
    {
        InMemoryTransport? peerToNotify = null;
        lock (_link.Gate)
        {
            _link.Started[_index] = false;
            if (_link.Connected)
            {
                _link.Connected = false;
                peerToNotify = _link.Ends[1 - _index];
            }
        }

        peerToNotify?.RaiseDisconnected("peer_stopped");
        return Task.CompletedTask;
    }

    public Task SendAsync(byte[] payload, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ct.ThrowIfCancellationRequested();

        byte[] copy = (byte[])payload.Clone();
        lock (_link.Gate)
        {
            if (!_link.Connected)
                throw new InvalidOperationException("transport is not connected");
            _link.Inbox[1 - _index].Enqueue(copy);
        }
        return Task.CompletedTask;
    }

    public bool TryDequeue(out byte[] payload) => _link.Inbox[_index].TryDequeue(out payload!);

    private void RaiseConnected()
    {
        try { Connected?.Invoke(); } catch { }
    }

    private void RaiseDisconnected(string reason)
    {
        try { Disconnected?.Invoke(reason); } catch { }
    }
}
