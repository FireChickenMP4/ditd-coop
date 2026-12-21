using System;
using System.Threading;
using System.Threading.Tasks;

namespace DitdCoop.Core;

/// <summary>传输抽象：上层只关心整帧字节负载的收发，不绑定具体网络实现。</summary>
public interface ITransport
{
    bool IsConnected { get; }

    event Action? Connected;
    event Action<string>? Disconnected;

    Task StartAsync(CancellationToken ct = default);
    Task StopAsync();
    Task SendAsync(byte[] payload, CancellationToken ct = default);
    bool TryDequeue(out byte[] payload);
}
