using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using DitdCoop.Core;
using DitdCoop.Protocol;

namespace DitdCoop.Transport.Lan;

/// <summary>
/// 基于 TCP 的局域网传输实现：使用长度前缀帧收发，收到的负载进入线程安全队列。
/// 监听端与客户端共用同一实现，通过工厂方法区分启动方式。
/// </summary>
public sealed class LanTcpTransport : ITransport, IAsyncDisposable, IDisposable
{
    private readonly bool _isHost;
    private readonly IPAddress? _bindAddress;
    private readonly string? _connectHost;
    private readonly int _port;

    private readonly ConcurrentQueue<byte[]> _received = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly object _stateLock = new();
    private readonly List<Task> _retiredReceiveTasks = new();

    private TcpListener? _listener;
    private TcpClient? _client;
    private NetworkStream? _stream;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;
    private Task? _receiveTask;
    private Task? _stopTask;

    private volatile bool _connected;
    private volatile bool _stopping;
    private bool _started;
    private bool _disposed;

    private LanTcpTransport(bool isHost, IPAddress? bindAddress, string? connectHost, int port)
    {
        _isHost = isHost;
        _bindAddress = bindAddress;
        _connectHost = connectHost;
        _port = port;
    }

    public bool IsConnected => _connected;

    /// <summary>监听端绑定后的实际端口；port=0 时启动后读取。</summary>
    public int BoundPort { get; private set; }

    public event Action? Connected;
    public event Action<string>? Disconnected;

    public static LanTcpTransport CreateHost(IPAddress bindAddress, int port)
    {
        ArgumentNullException.ThrowIfNull(bindAddress);
        if (port < 0 || port > 65535)
            throw new ArgumentOutOfRangeException(nameof(port), port, "host port must be between 0 and 65535");
        return new LanTcpTransport(isHost: true, bindAddress, connectHost: null, port);
    }

    public static LanTcpTransport CreateClient(string host, int port)
    {
        if (string.IsNullOrWhiteSpace(host)) throw new ArgumentException("host is required", nameof(host));
        if (port < 1 || port > 65535)
            throw new ArgumentOutOfRangeException(nameof(port), port, "client port must be between 1 and 65535");
        return new LanTcpTransport(isHost: false, bindAddress: null, connectHost: host, port);
    }

    public async Task StartAsync(CancellationToken ct = default)
    {
        CancellationTokenSource cts;
        CancellationToken internalToken;
        lock (_stateLock)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(LanTcpTransport));
            if (_started) throw new InvalidOperationException("transport already started");
            if (_stopTask != null && !_stopTask.IsCompleted)
                throw new InvalidOperationException("transport is stopping");
            _started = true;
            _stopping = false;
            _stopTask = null;
            _acceptTask = null;
            _receiveTask = null;
            _retiredReceiveTasks.Clear();
            _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts = _cts;
            internalToken = cts.Token;
        }

        if (_isHost)
        {
            TcpListener? listener = null;
            try
            {
                listener = new TcpListener(_bindAddress!, _port);
                listener.Start();
                lock (_stateLock)
                {
                    if (_stopping || internalToken.IsCancellationRequested)
                        throw new OperationCanceledException("transport stopped during start");
                    _listener = listener;
                    BoundPort = ((IPEndPoint)listener.LocalEndpoint).Port;
                    _acceptTask = Task.Run(() => AcceptLoopAsync(listener, internalToken));
                }
            }
            catch
            {
                try { listener?.Stop(); } catch { }
                lock (_stateLock)
                {
                    if (ReferenceEquals(_listener, listener)) _listener = null;
                }
                CleanupStartFailure(cts);
                throw;
            }
            return;
        }

        TcpClient client = new();
        try
        {
            // 绑定内部 token，StopAsync 取消时可立即中断连接尝试
            await client.ConnectAsync(_connectHost!, _port).WaitAsync(internalToken).ConfigureAwait(false);
            if (!AttachClient(client, internalToken))
                throw new OperationCanceledException("transport stopped during start");
        }
        catch
        {
            try { client.Dispose(); } catch { }
            CleanupStartFailure(cts);
            throw;
        }
    }

    public async Task SendAsync(byte[] payload, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(payload);
        byte[] frame = EnvelopeCodec.PackFrame(payload);

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        CancellationTokenSource? linked = null;
        try
        {
            NetworkStream stream;
            lock (_stateLock)
            {
                if (!_connected || _stream == null)
                    throw new InvalidOperationException("transport is not connected");
                stream = _stream;
                CancellationToken internalToken = _cts?.Token ?? CancellationToken.None;
                linked = CancellationTokenSource.CreateLinkedTokenSource(ct, internalToken);
            }

            CancellationToken sendToken = linked.Token;
            await stream.WriteAsync(frame, sendToken).ConfigureAwait(false);
            await stream.FlushAsync(sendToken).ConfigureAwait(false);
        }
        finally
        {
            linked?.Dispose();
            _writeLock.Release();
        }
    }

    public bool TryDequeue(out byte[] payload) => _received.TryDequeue(out payload!);

    public Task StopAsync()
    {
        TaskCompletionSource<bool> tcs;
        lock (_stateLock)
        {
            if (_stopTask != null) return _stopTask;
            tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _stopTask = tcs.Task;
            _stopping = true;
        }
        _ = RunStopAsync(tcs);
        return tcs.Task;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { StopAsync().GetAwaiter().GetResult(); } catch { }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await StopAsync().ConfigureAwait(false);
    }

    private async Task RunStopAsync(TaskCompletionSource<bool> tcs)
    {
        try
        {
            CancellationTokenSource? cts;
            TcpListener? listener;
            Task? acceptTask;
            Task? receiveTask;
            Task[] retired;
            lock (_stateLock)
            {
                cts = _cts;
                _cts = null;
                listener = _listener;
                _listener = null;
                acceptTask = _acceptTask;
                _acceptTask = null;
                receiveTask = _receiveTask;
                _receiveTask = null;
                retired = _retiredReceiveTasks.ToArray();
                _retiredReceiveTasks.Clear();
                _connected = false;
            }

            try { cts?.Cancel(); } catch { }
            try { listener?.Stop(); } catch { }
            CloseClient();

            await AwaitIgnoreAsync(acceptTask).ConfigureAwait(false);
            await AwaitIgnoreAsync(receiveTask).ConfigureAwait(false);
            foreach (Task task in retired)
                await AwaitIgnoreAsync(task).ConfigureAwait(false);

            try { cts?.Dispose(); } catch { }
            BoundPort = 0;
            lock (_stateLock)
            {
                _started = false;
            }
            tcs.TrySetResult(true);
        }
        catch (Exception ex)
        {
            tcs.TrySetException(ex);
        }
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient accepted;
            try
            {
                accepted = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) when (ct.IsCancellationRequested || _stopping) { break; }
            catch (Exception ex)
            {
                if (!_stopping) RaiseDisconnected($"accept_failed: {ex.Message}");
                break;
            }

            // 单连接模型：新连接顶掉旧连接（含半开连接），接收循环独立后台运行
            if (!AttachClient(accepted, ct))
            {
                if (_stopping || ct.IsCancellationRequested) break;
                continue;
            }
        }
    }

    private async Task ReceiveLoopAsync(TcpClient client, CancellationToken ct)
    {
        try
        {
            Stream stream = client.GetStream();
            while (!ct.IsCancellationRequested)
            {
                byte[]? frame = await EnvelopeCodec.ReadFrameAsync(stream, ct).ConfigureAwait(false);
                if (frame == null)
                {
                    CloseClientIfSame(client, "remote_closed");
                    return;
                }

                // 仅当前连接（未被新连接顶替且未停止）的帧才允许入队
                bool isCurrent;
                lock (_stateLock)
                    isCurrent = ReferenceEquals(_client, client) && _connected && !_stopping;
                if (!isCurrent)
                {
                    try { client.Dispose(); } catch { }
                    return;
                }
                _received.Enqueue(frame);
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (IOException) when (_stopping) { }
        catch (Exception ex)
        {
            CloseClientIfSame(client, ex.Message);
        }
    }

    private bool AttachClient(TcpClient client, CancellationToken ct)
    {
        TcpClient? previous = null;
        bool attached = false;
        lock (_stateLock)
        {
            if (!_stopping && !ct.IsCancellationRequested)
            {
                TcpClient? oldClient = _client;
                NetworkStream? oldStream = _stream;
                bool oldConnected = _connected;
                try
                {
                    client.NoDelay = true;
                    NetworkStream stream = client.GetStream();
                    if (_receiveTask != null && !_receiveTask.IsCompleted)
                        _retiredReceiveTasks.Add(_receiveTask);
                    _retiredReceiveTasks.RemoveAll(t => t.IsCompleted);
                    _client = client;
                    _stream = stream;
                    _connected = true;
                    _receiveTask = Task.Run(() => ReceiveLoopAsync(client, ct));
                    previous = oldClient;
                    attached = true;
                }
                catch
                {
                    _client = oldClient;
                    _stream = oldStream;
                    _connected = oldConnected;
                    attached = false;
                }
            }
        }

        if (!attached)
        {
            try { client.Dispose(); } catch { }
            return false;
        }

        try { previous?.Dispose(); } catch { }
        bool stillCurrent;
        lock (_stateLock)
            stillCurrent = ReferenceEquals(_client, client) && _connected && !_stopping;
        if (stillCurrent) RaiseConnected();
        return true;
    }

    private void CloseClientIfSame(TcpClient client, string reason)
    {
        bool shouldNotify = false;
        lock (_stateLock)
        {
            if (!ReferenceEquals(_client, client)) return;
            bool wasConnected = _connected;
            _client = null;
            _stream = null;
            _connected = false;
            shouldNotify = wasConnected && !_stopping;
        }
        try { client.Dispose(); } catch { }
        if (shouldNotify) RaiseDisconnected(reason);
    }

    private void CloseClient()
    {
        TcpClient? client;
        lock (_stateLock)
        {
            client = _client;
            _client = null;
            _stream = null;
            _connected = false;
        }
        try { client?.Dispose(); } catch { }
    }

    private void CleanupStartFailure(CancellationTokenSource cts)
    {
        bool shouldDispose = false;
        lock (_stateLock)
        {
            if (ReferenceEquals(_cts, cts))
            {
                _cts = null;
                _started = false;
                shouldDispose = true;
            }
        }
        if (shouldDispose)
        {
            try { cts.Dispose(); } catch { }
        }
    }

    private static async Task AwaitIgnoreAsync(Task? task)
    {
        if (task == null) return;
        try { await task.ConfigureAwait(false); } catch { }
    }

    private void RaiseConnected()
    {
        try { Connected?.Invoke(); } catch { }
    }

    private void RaiseDisconnected(string reason)
    {
        try { Disconnected?.Invoke(reason); } catch { }
    }
}
