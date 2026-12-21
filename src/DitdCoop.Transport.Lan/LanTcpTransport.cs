using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using DitdCoop.Core;
using DitdCoop.Protocol;

namespace DitdCoop.Transport.Lan;

/// <summary>
/// 基于 TCP 的局域网传输实现：使用长度前缀帧收发，收到的负载进入线程安全队列。
/// 发送走有界 Channel 与独立写循环，调用线程只做非阻塞入队，避免对端阻塞拖住主线程。
/// </summary>
public sealed class LanTcpTransport : ITransport, IAsyncDisposable, IDisposable
{
    public const int WriteTimeoutMs = 5000;
    public const int OutboxCapacity = 256;

    private readonly bool _isHost;
    private readonly IPAddress? _bindAddress;
    private readonly string? _connectHost;
    private readonly int _port;

    private readonly ConcurrentQueue<byte[]> _received = new();
    private readonly object _stateLock = new();
    private readonly List<Task> _retiredTasks = new();

    private TcpListener? _listener;
    private Connection? _connection;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;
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
            _connection = null;
            _connected = false;
            _retiredTasks.Clear();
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

    /// <summary>
    /// 非阻塞入队：帧只写入当前连接的有界发送队列，由后台 WriteLoopAsync 顺序落网。
    /// 无连接时静默丢弃，队列满代表对端已死或严重阻塞，直接断开当前连接而不阻塞调用线程。
    /// </summary>
    public Task SendAsync(byte[] payload, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (ct.IsCancellationRequested) return Task.FromCanceled(ct);

        byte[] frame = EnvelopeCodec.PackFrame(payload);
        Connection? fullConnection = null;
        lock (_stateLock)
        {
            if (!_connected || _connection == null)
                return Task.CompletedTask;

            try
            {
                if (!_connection.Outbox.Writer.TryWrite(frame))
                    fullConnection = _connection;
            }
            catch (ChannelClosedException)
            {
                // 写循环刚好关闭队列时视为连接失效，按断开处理
                fullConnection = _connection;
            }
        }

        if (fullConnection != null)
            CloseConnectionIfSame(fullConnection, "send_queue_full");
        return Task.CompletedTask;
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
            Connection? connection;
            Task[] retired;
            lock (_stateLock)
            {
                cts = _cts;
                _cts = null;
                listener = _listener;
                _listener = null;
                acceptTask = _acceptTask;
                _acceptTask = null;
                connection = _connection;
                _connection = null;
                retired = _retiredTasks.ToArray();
                _retiredTasks.Clear();
                _connected = false;
            }

            try { cts?.Cancel(); } catch { }
            try { listener?.Stop(); } catch { }
            if (connection != null)
            {
                connection.Outbox.Writer.TryComplete();
                try { connection.Client.Dispose(); } catch { }
            }

            await AwaitIgnoreAsync(acceptTask).ConfigureAwait(false);
            if (connection != null)
            {
                await AwaitIgnoreAsync(connection.ReceiveTask).ConfigureAwait(false);
                await AwaitIgnoreAsync(connection.WriteTask).ConfigureAwait(false);
            }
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

            // 单连接模型：新连接顶掉旧连接（含半开连接），接收与写入循环独立后台运行
            if (!AttachClient(accepted, ct))
            {
                if (_stopping || ct.IsCancellationRequested) break;
                continue;
            }
        }
    }

    private async Task ReceiveLoopAsync(Connection conn, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                byte[]? frame = await EnvelopeCodec.ReadFrameAsync(conn.Stream, ct).ConfigureAwait(false);
                if (frame == null)
                {
                    CloseConnectionIfSame(conn, "remote_closed");
                    return;
                }

                // 仅当前连接（未被新连接顶替且未停止）的帧才允许入队
                bool isCurrent;
                lock (_stateLock)
                    isCurrent = ReferenceEquals(_connection, conn) && _connected && !_stopping;
                if (!isCurrent)
                {
                    try { conn.Client.Dispose(); } catch { }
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
            CloseConnectionIfSame(conn, ex.Message);
        }
    }

    private async Task WriteLoopAsync(Connection conn, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                byte[] frame;
                try
                {
                    frame = await conn.Outbox.Reader.ReadAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { break; }
                catch (ChannelClosedException) { break; }

                // 每次实际写入单独设置超时，防止对端停读时写循环被内核长期卡住
                using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(WriteTimeoutMs);
                try
                {
                    Task writeTask = conn.Stream.WriteAsync(frame, timeoutCts.Token).AsTask();
                    try
                    {
                        await writeTask.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
                    }
                    catch
                    {
                        ObserveFailure(writeTask);
                        throw;
                    }

                    Task flushTask = conn.Stream.FlushAsync(timeoutCts.Token);
                    try
                    {
                        await flushTask.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
                    }
                    catch
                    {
                        ObserveFailure(flushTask);
                        throw;
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    CloseConnectionIfSame(conn, "write_timeout");
                    return;
                }
                catch (ObjectDisposedException) { return; }
                catch (Exception ex)
                {
                    if (!ct.IsCancellationRequested)
                        CloseConnectionIfSame(conn, $"write_failed: {ex.Message}");
                    return;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (IOException) when (_stopping) { }
    }

    private bool AttachClient(TcpClient client, CancellationToken ct)
    {
        Connection? previous = null;
        bool attached = false;
        lock (_stateLock)
        {
            if (!_stopping && !ct.IsCancellationRequested)
            {
                Connection? oldConnection = _connection;
                bool oldConnected = _connected;
                try
                {
                    client.NoDelay = true;
                    NetworkStream stream = client.GetStream();
                    Connection next = new(client, stream);
                    previous = oldConnection;
                    _connection = next;
                    _connected = true;
                    next.ReceiveTask = Task.Run(() => ReceiveLoopAsync(next, ct));
                    next.WriteTask = Task.Run(() => WriteLoopAsync(next, ct));
                    if (previous != null)
                    {
                        if (previous.ReceiveTask != null && !previous.ReceiveTask.IsCompleted)
                            _retiredTasks.Add(previous.ReceiveTask);
                        if (previous.WriteTask != null && !previous.WriteTask.IsCompleted)
                            _retiredTasks.Add(previous.WriteTask);
                    }
                    _retiredTasks.RemoveAll(t => t.IsCompleted);
                    attached = true;
                }
                catch
                {
                    _connection = oldConnection;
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

        if (previous != null)
            RetireConnection(previous);

        bool stillCurrent;
        lock (_stateLock)
            stillCurrent = _connection != null && _connected && !_stopping;
        if (stillCurrent) RaiseConnected();
        return true;
    }

    private void RetireConnection(Connection conn)
    {
        conn.Outbox.Writer.TryComplete();
        try { conn.Client.Dispose(); } catch { }
    }

    private void CloseConnectionIfSame(Connection conn, string reason)
    {
        bool shouldNotify = false;
        lock (_stateLock)
        {
            if (!ReferenceEquals(_connection, conn)) return;
            bool wasConnected = _connected;
            _connection = null;
            _connected = false;
            if (conn.ReceiveTask != null && !conn.ReceiveTask.IsCompleted)
                _retiredTasks.Add(conn.ReceiveTask);
            if (conn.WriteTask != null && !conn.WriteTask.IsCompleted)
                _retiredTasks.Add(conn.WriteTask);
            shouldNotify = wasConnected && !_stopping;
        }
        conn.Outbox.Writer.TryComplete();
        try { conn.Client.Dispose(); } catch { }
        if (shouldNotify) RaiseDisconnected(reason);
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

    private static void ObserveFailure(Task task)
    {
        if (task.IsCompleted)
        {
            _ = task.Exception;
            return;
        }
        _ = task.ContinueWith(
            t => { _ = t.Exception; },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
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

    private sealed class Connection
    {
        public Connection(TcpClient client, NetworkStream stream)
        {
            Client = client;
            Stream = stream;
            Outbox = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(OutboxCapacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait,
            });
        }

        public TcpClient Client { get; }
        public NetworkStream Stream { get; }
        public Channel<byte[]> Outbox { get; }
        public Task? ReceiveTask { get; set; }
        public Task? WriteTask { get; set; }
    }
}
