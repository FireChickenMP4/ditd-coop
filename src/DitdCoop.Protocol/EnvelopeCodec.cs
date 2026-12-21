using System;
using System.Buffers.Binary;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace DitdCoop.Protocol;

public static class EnvelopeCodec
{
    // 单帧上限 4MB，防止畸形长度前缀导致过量内存分配
    public const int MaxFrameSize = 4 * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
    };

    public static byte[] EncodeEnvelope(NetEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        return JsonSerializer.SerializeToUtf8Bytes(envelope, JsonOptions);
    }

    public static NetEnvelope DecodeEnvelope(ReadOnlySpan<byte> payload)
    {
        NetEnvelope? envelope = JsonSerializer.Deserialize<NetEnvelope>(payload, JsonOptions);
        return envelope ?? throw new InvalidDataException("envelope payload is null");
    }

    /// <summary>按信封统一 JSON 选项序列化业务消息体。</summary>
    public static string EncodePayload<T>(T msg)
    {
        ArgumentNullException.ThrowIfNull(msg);
        return JsonSerializer.Serialize(msg, JsonOptions);
    }

    /// <summary>反序列化业务消息体；空载荷或 JSON null 视为非法数据。</summary>
    public static T DecodePayload<T>(string payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
            throw new InvalidDataException("payload json is empty");

        T? result = JsonSerializer.Deserialize<T>(payloadJson, JsonOptions);
        return result is null ? throw new InvalidDataException("payload json is null") : result;
    }

    /// <summary>打包 4 字节大端长度前缀与消息体。</summary>
    public static byte[] PackFrame(byte[] payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (payload.Length == 0 || payload.Length > MaxFrameSize)
            throw new InvalidDataException($"frame size {payload.Length} is invalid (allowed 1..{MaxFrameSize})");

        byte[] frame = new byte[4 + payload.Length];
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(0, 4), payload.Length);
        Buffer.BlockCopy(payload, 0, frame, 4, payload.Length);
        return frame;
    }

    /// <summary>
    /// 从流读取一个完整帧；在帧边界处遇到流关闭返回 null，
    /// 头部或帧体截断、长度非法时抛出异常以便调用方断开连接。
    /// </summary>
    public static async Task<byte[]?> ReadFrameAsync(Stream stream, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stream);

        byte[] header = new byte[4];
        int headerRead = await ReadExactAsync(stream, header, allowCleanEof: true, ct).ConfigureAwait(false);
        if (headerRead == 0) return null;

        int length = BinaryPrimitives.ReadInt32BigEndian(header);
        if (length <= 0 || length > MaxFrameSize)
            throw new InvalidDataException($"invalid frame length {length}");

        byte[] body = new byte[length];
        await ReadExactAsync(stream, body, allowCleanEof: false, ct).ConfigureAwait(false);
        return body;
    }

    // 返回实际读取字节数；allowCleanEof 时在尚未读到任何字节的 EOF 返回 0
    private static async Task<int> ReadExactAsync(Stream stream, byte[] buffer, bool allowCleanEof, CancellationToken ct)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct).ConfigureAwait(false);
            if (n == 0)
            {
                if (total == 0 && allowCleanEof) return 0;
                throw new EndOfStreamException("stream ended mid-frame");
            }
            total += n;
        }
        return total;
    }
}
