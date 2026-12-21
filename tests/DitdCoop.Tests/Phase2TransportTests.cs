using System;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using DitdCoop.Core;
using DitdCoop.Protocol;
using DitdCoop.Transport.Lan;

namespace DitdCoop.Tests;

public class Phase2TransportTests
{
    [Fact]
    public async Task SendAsync_WithoutConnection_IsSafeNoOp()
    {
        await using LanTcpTransport transport = LanTcpTransport.CreateClient("127.0.0.1", 1);
        byte[] payload = EnvelopeCodec.EncodeEnvelope(new NetEnvelope { MsgType = "noop", Seq = 1 });

        Task send = transport.SendAsync(payload);
        Assert.True(send.IsCompleted, "disconnected SendAsync should complete immediately");
        await send;
        await transport.StopAsync();
    }

    [Fact]
    public async Task SendAsync_IsNonBlockingEnqueue_AndPreservesFrameOrder()
    {
        await using LanTcpTransport host = LanTcpTransport.CreateHost(IPAddress.Loopback, 0);
        var hostConnected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Connected += () => hostConnected.TrySetResult(true);
        await host.StartAsync();

        await using LanTcpTransport client = LanTcpTransport.CreateClient("127.0.0.1", host.BoundPort);
        await client.StartAsync();
        await WaitAsync(hostConnected.Task, 3000, "host accept connection");

        const int count = 120;
        Stopwatch sw = Stopwatch.StartNew();
        for (int i = 0; i < count; i++)
        {
            var envelope = new NetEnvelope
            {
                MsgType = "burst",
                Seq = i + 1,
                SenderId = 2,
                PayloadJson = $"{{\"i\":{i}}}",
            };
            Task send = client.SendAsync(EnvelopeCodec.EncodeEnvelope(envelope));
            Assert.True(send.IsCompleted, "SendAsync should enqueue and return without waiting for network write");
        }
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 2000, $"non-blocking enqueue took {sw.ElapsedMilliseconds}ms");

        for (int i = 0; i < count; i++)
        {
            byte[] frame = await WaitForFrameAsync(host, 5000, $"burst frame {i}");
            NetEnvelope decoded = EnvelopeCodec.DecodeEnvelope(frame);
            Assert.Equal("burst", decoded.MsgType);
            Assert.Equal(i + 1, decoded.Seq);
        }

        await client.StopAsync();
        await host.StopAsync();
    }

    [Fact]
    public async Task SendQueueFull_DisconnectsConnectionWithoutBlockingCaller()
    {
        await using LanTcpTransport host = LanTcpTransport.CreateHost(IPAddress.Loopback, 0);
        var hostConnected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var hostDisconnected = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Connected += () => hostConnected.TrySetResult(true);
        host.Disconnected += reason => hostDisconnected.TrySetResult(reason);
        await host.StartAsync();

        using var rawPeer = new TcpClient();
        await rawPeer.ConnectAsync(IPAddress.Loopback, host.BoundPort);
        await WaitAsync(hostConnected.Task, 3000, "host accept raw peer");

        byte[] largePayload = new byte[64 * 1024];
        for (int i = 0; i < 1024 && !hostDisconnected.Task.IsCompleted; i++)
        {
            Task send = host.SendAsync(largePayload);
            Assert.True(send.IsCompleted, "SendAsync must never block even when peer stops reading");
        }

        string reason = await WaitAsync(hostDisconnected.Task, 5000, "queue full disconnect");
        Assert.Equal("send_queue_full", reason);
        Assert.False(host.IsConnected);

        await host.StopAsync();
    }

    private static async Task<byte[]> WaitForFrameAsync(ITransport transport, int timeoutMs, string label)
    {
        Stopwatch sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (transport.TryDequeue(out byte[] payload)) return payload;
            await Task.Delay(10);
        }
        throw new TimeoutException($"timed out waiting for {label}");
    }

    private static async Task WaitAsync(Task task, int timeoutMs, string label)
    {
        Task completed = await Task.WhenAny(task, Task.Delay(timeoutMs));
        if (completed != task) throw new TimeoutException($"timed out waiting for {label}");
        await task;
    }

    private static async Task<T> WaitAsync<T>(Task<T> task, int timeoutMs, string label)
    {
        Task completed = await Task.WhenAny(task, Task.Delay(timeoutMs));
        if (completed != task) throw new TimeoutException($"timed out waiting for {label}");
        return await task;
    }
}
