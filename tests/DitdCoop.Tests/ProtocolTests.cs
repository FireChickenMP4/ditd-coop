using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using DitdCoop.Core;
using DitdCoop.Protocol;

namespace DitdCoop.Tests;

public class ProtocolTests
{
    [Fact]
    public void Envelope_JsonRoundTrip_PreservesAllFields()
    {
        var original = new NetEnvelope
        {
            MsgType = "ping",
            Seq = 42,
            Ack = 41,
            SenderId = 2,
            TimestampMs = 1700000000123,
            PayloadJson = "{\"nonce\":7}",
        };

        byte[] encoded = EnvelopeCodec.EncodeEnvelope(original);
        NetEnvelope decoded = EnvelopeCodec.DecodeEnvelope(encoded);

        Assert.Equal(original.MsgType, decoded.MsgType);
        Assert.Equal(original.Seq, decoded.Seq);
        Assert.Equal(original.Ack, decoded.Ack);
        Assert.Equal(original.SenderId, decoded.SenderId);
        Assert.Equal(original.TimestampMs, decoded.TimestampMs);
        Assert.Equal(original.PayloadJson, decoded.PayloadJson);
    }

    [Fact]
    public void PackFrame_UsesBigEndianLengthPrefix()
    {
        byte[] payload = { 0xAA, 0xBB, 0xCC };
        byte[] frame = EnvelopeCodec.PackFrame(payload);

        Assert.Equal(7, frame.Length);
        Assert.Equal((byte)0, frame[0]);
        Assert.Equal((byte)0, frame[1]);
        Assert.Equal((byte)0, frame[2]);
        Assert.Equal((byte)3, frame[3]);
        Assert.Equal((byte)0xAA, frame[4]);
        Assert.Equal((byte)0xBB, frame[5]);
        Assert.Equal((byte)0xCC, frame[6]);
    }

    [Fact]
    public async Task ReadFrameAsync_ReadsMultipleFrames_ThenReturnsNullAtEof()
    {
        byte[] payloadA = Encoding.UTF8.GetBytes("first");
        byte[] payloadB = Encoding.UTF8.GetBytes("second");
        byte[] combined = Concat(EnvelopeCodec.PackFrame(payloadA), EnvelopeCodec.PackFrame(payloadB));

        using var stream = new MemoryStream(combined);
        byte[]? readA = await EnvelopeCodec.ReadFrameAsync(stream);
        byte[]? readB = await EnvelopeCodec.ReadFrameAsync(stream);
        byte[]? readEnd = await EnvelopeCodec.ReadFrameAsync(stream);

        Assert.NotNull(readA);
        Assert.NotNull(readB);
        Assert.Null(readEnd);
        CollectionEqual(payloadA, readA!);
        CollectionEqual(payloadB, readB!);
    }

    [Fact]
    public async Task ReadFrameAsync_TruncatedHeader_ThrowsEndOfStream()
    {
        using var partialHeader = new MemoryStream(new byte[] { 0, 0 });
        await Assert.ThrowsAsync<EndOfStreamException>(() => EnvelopeCodec.ReadFrameAsync(partialHeader));
    }

    [Fact]
    public async Task ReadFrameAsync_TruncatedBody_ThrowsEndOfStream()
    {
        // 声明长度 5 但只给出 2 字节帧体
        byte[] truncated = { 0, 0, 0, 5, 1, 2 };
        using var stream = new MemoryStream(truncated);
        await Assert.ThrowsAsync<EndOfStreamException>(() => EnvelopeCodec.ReadFrameAsync(stream));
    }

    [Fact]
    public async Task ReadFrameAsync_ZeroLengthFrame_IsRejected()
    {
        using var stream = new MemoryStream(new byte[] { 0, 0, 0, 0 });
        await Assert.ThrowsAsync<InvalidDataException>(() => EnvelopeCodec.ReadFrameAsync(stream));
    }

    [Fact]
    public async Task ReadFrameAsync_OversizedFrame_IsRejected()
    {
        int length = EnvelopeCodec.MaxFrameSize + 1;
        byte[] header =
        {
            (byte)(length >> 24), (byte)(length >> 16), (byte)(length >> 8), (byte)length,
        };
        using var stream = new MemoryStream(header);
        await Assert.ThrowsAsync<InvalidDataException>(() => EnvelopeCodec.ReadFrameAsync(stream));
    }

    [Fact]
    public void PackFrame_OversizedPayload_IsRejected()
    {
        byte[] payload = new byte[EnvelopeCodec.MaxFrameSize + 1];
        Assert.Throws<InvalidDataException>(() => EnvelopeCodec.PackFrame(payload));
    }

    [Fact]
    public void PackFrame_EmptyPayload_IsRejected()
    {
        Assert.Throws<InvalidDataException>(() => EnvelopeCodec.PackFrame(Array.Empty<byte>()));
    }

    private static void CollectionEqual(byte[] expected, byte[] actual)
    {
        Assert.Equal(expected.Length, actual.Length);
        for (int i = 0; i < expected.Length; i++) Assert.Equal(expected[i], actual[i]);
    }

    private static byte[] Concat(byte[] a, byte[] b)
    {
        byte[] result = new byte[a.Length + b.Length];
        Buffer.BlockCopy(a, 0, result, 0, a.Length);
        Buffer.BlockCopy(b, 0, result, a.Length, b.Length);
        return result;
    }
}

public class HandshakeValidatorTests
{
    private static HelloMessage MatchingHello() => new()
    {
        ProtocolVersion = ProtocolVersions.ProtocolVersion,
        TargetGameVersion = ProtocolVersions.TargetGameVersion,
        FrameworkVersion = ProtocolVersions.FrameworkVersion,
        CoopVersion = ProtocolVersions.CoopVersion,
        PlayerName = "host",
    };

    [Fact]
    public void Validate_AllVersionsMatch_ReturnsOk()
    {
        var result = VersionHandshakeValidator.Validate(MatchingHello());
        Assert.True(result.Ok);
        Assert.Equal(string.Empty, result.RejectReason);
    }

    [Fact]
    public void Validate_ProtocolVersionMismatch_RejectedWithReason()
    {
        HelloMessage hello = MatchingHello();
        hello.ProtocolVersion = "9.9.9";
        var result = VersionHandshakeValidator.Validate(hello);
        Assert.False(result.Ok);
        Assert.True(result.RejectReason.Contains("protocol_version"), result.RejectReason);
    }

    [Fact]
    public void Validate_TargetGameVersionMismatch_RejectedWithReason()
    {
        HelloMessage hello = MatchingHello();
        hello.TargetGameVersion = "119.0f1";
        var result = VersionHandshakeValidator.Validate(hello);
        Assert.False(result.Ok);
        Assert.True(result.RejectReason.Contains("target_game_version"), result.RejectReason);
    }

    [Fact]
    public void Validate_FrameworkVersionMismatch_RejectedWithReason()
    {
        HelloMessage hello = MatchingHello();
        hello.FrameworkVersion = "9.9.9";
        var result = VersionHandshakeValidator.Validate(hello);
        Assert.False(result.Ok);
        Assert.True(result.RejectReason.Contains("framework_version"), result.RejectReason);
    }

    [Fact]
    public void Validate_CoopVersionMismatch_RejectedWithReason()
    {
        HelloMessage hello = MatchingHello();
        hello.CoopVersion = "9.9.9";
        var result = VersionHandshakeValidator.Validate(hello);
        Assert.False(result.Ok);
        Assert.True(result.RejectReason.Contains("coop_version"), result.RejectReason);
    }
}
