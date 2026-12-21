using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using DitdCoop.Core;
using DitdCoop.Protocol;
using DitdCoop.Transport.Lan;

namespace DitdCoop.Tests;

public class TransportTests
{
    [Fact]
    public async Task LoopbackHostClient_BidirectionalOrderedEnvelopes_AndCleanShutdown()
    {
        await using LanTcpTransport host = LanTcpTransport.CreateHost(IPAddress.Loopback, 0);
        var hostConnected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var hostDisconnected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Connected += () => hostConnected.TrySetResult(true);
        host.Disconnected += _ => hostDisconnected.TrySetResult(true);

        await host.StartAsync();
        Assert.True(host.BoundPort > 0, "host should expose assigned port when started with port=0");

        await using LanTcpTransport client = LanTcpTransport.CreateClient("127.0.0.1", host.BoundPort);
        await client.StartAsync();
        await WaitAsync(hostConnected.Task, 3000, "host accept connection");
        Assert.True(host.IsConnected);
        Assert.True(client.IsConnected);

        // 客户端 -> 主机 三条消息，验证顺序与内容
        var clientToHost = new List<NetEnvelope>();
        for (int i = 0; i < 3; i++)
        {
            var env = new NetEnvelope
            {
                MsgType = "c2h",
                Seq = i + 1,
                Ack = i,
                SenderId = 1,
                TimestampMs = 1000 + i,
                PayloadJson = $"{{\"index\":{i}}}",
            };
            clientToHost.Add(env);
            await client.SendAsync(EnvelopeCodec.EncodeEnvelope(env));
        }

        for (int i = 0; i < clientToHost.Count; i++)
        {
            byte[] frame = await WaitForFrameAsync(host, 3000, $"host frame {i}");
            NetEnvelope decoded = EnvelopeCodec.DecodeEnvelope(frame);
            Assert.Equal(clientToHost[i].MsgType, decoded.MsgType);
            Assert.Equal(clientToHost[i].Seq, decoded.Seq);
            Assert.Equal(clientToHost[i].Ack, decoded.Ack);
            Assert.Equal(clientToHost[i].SenderId, decoded.SenderId);
            Assert.Equal(clientToHost[i].TimestampMs, decoded.TimestampMs);
            Assert.Equal(clientToHost[i].PayloadJson, decoded.PayloadJson);
        }

        // 主机 -> 客户端 三条消息，验证反向通道同样保序
        var hostToClient = new List<NetEnvelope>();
        for (int i = 0; i < 3; i++)
        {
            var env = new NetEnvelope
            {
                MsgType = "h2c",
                Seq = 100 + i,
                Ack = i,
                SenderId = 0,
                TimestampMs = 2000 + i,
                PayloadJson = $"{{\"reply\":{i}}}",
            };
            hostToClient.Add(env);
            await host.SendAsync(EnvelopeCodec.EncodeEnvelope(env));
        }

        for (int i = 0; i < hostToClient.Count; i++)
        {
            byte[] frame = await WaitForFrameAsync(client, 3000, $"client frame {i}");
            NetEnvelope decoded = EnvelopeCodec.DecodeEnvelope(frame);
            Assert.Equal(hostToClient[i].MsgType, decoded.MsgType);
            Assert.Equal(hostToClient[i].Seq, decoded.Seq);
            Assert.Equal(hostToClient[i].SenderId, decoded.SenderId);
            Assert.Equal(hostToClient[i].TimestampMs, decoded.TimestampMs);
            Assert.Equal(hostToClient[i].PayloadJson, decoded.PayloadJson);
        }

        await client.StopAsync();
        await WaitAsync(hostDisconnected.Task, 3000, "host observes disconnect");
        await host.StopAsync();

        Assert.False(client.IsConnected);
        Assert.False(host.IsConnected);
    }

    [Fact]
    public void Factory_ValidatesPortRanges()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => LanTcpTransport.CreateHost(IPAddress.Loopback, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => LanTcpTransport.CreateHost(IPAddress.Loopback, 65536));
        Assert.Throws<ArgumentOutOfRangeException>(() => LanTcpTransport.CreateClient("127.0.0.1", 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => LanTcpTransport.CreateClient("127.0.0.1", 65536));
    }

    [Fact]
    public async Task ClientConnectFailure_LeavesNoDirtyState_AndCanRetry()
    {
        int freePort = ReserveClosedLoopbackPort();
        await using LanTcpTransport client = LanTcpTransport.CreateClient("127.0.0.1", freePort);

        await Assert.ThrowsAsync<SocketException>(() => client.StartAsync());
        Assert.False(client.IsConnected);

        // 第一次失败后 _started 已重置，重试应再次尝试连接而非报 already started
        await Assert.ThrowsAsync<SocketException>(() => client.StartAsync());
        Assert.False(client.IsConnected);

        await client.StopAsync();
        Assert.False(client.IsConnected);
    }

    [Fact]
    public async Task ConcurrentStopAsync_IsSafeAndAllCallersComplete()
    {
        await using LanTcpTransport host = LanTcpTransport.CreateHost(IPAddress.Loopback, 0);
        await host.StartAsync();

        Task s1 = host.StopAsync();
        Task s2 = host.StopAsync();
        Task s3 = Task.Run(() => host.StopAsync());
        await Task.WhenAll(s1, s2, s3);

        Assert.False(host.IsConnected);
    }

    [Fact]
    public async Task Host_AcceptsNewConnection_ReplacingExistingConnection()
    {
        await using LanTcpTransport host = LanTcpTransport.CreateHost(IPAddress.Loopback, 0);
        int connectedCount = 0;
        var firstConnected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondConnected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Connected += () =>
        {
            int count = Interlocked.Increment(ref connectedCount);
            if (count == 1) firstConnected.TrySetResult(true);
            else if (count == 2) secondConnected.TrySetResult(true);
        };

        await host.StartAsync();

        await using LanTcpTransport client1 = LanTcpTransport.CreateClient("127.0.0.1", host.BoundPort);
        await client1.StartAsync();
        await WaitAsync(firstConnected.Task, 3000, "host accepts first connection");

        // 旧连接保持存活时再接入新连接，监听端应切换到新连接
        await using LanTcpTransport client2 = LanTcpTransport.CreateClient("127.0.0.1", host.BoundPort);
        await client2.StartAsync();
        await WaitAsync(secondConnected.Task, 3000, "host accepts replacement connection");
        Assert.True(host.IsConnected);

        byte[] payload = EnvelopeCodec.EncodeEnvelope(new NetEnvelope { MsgType = "replace", Seq = 7 });
        await client2.SendAsync(payload);
        byte[] frame = await WaitForFrameAsync(host, 3000, "host frame from replacement connection");
        NetEnvelope decoded = EnvelopeCodec.DecodeEnvelope(frame);
        Assert.Equal("replace", decoded.MsgType);
        Assert.Equal(7, decoded.Seq);
    }

    private static int ReserveClosedLoopbackPort()
    {
        TcpListener probe = new(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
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
}
