using System.Buffers.Binary;
using Faber.Drivers.Bambu;

namespace Faber.Tests;

public sealed class H264FramesTests
{
    private static readonly DateTimeOffset Received = DateTimeOffset.UnixEpoch;
    private static readonly byte[][] ParameterSets = [[0x67, 1], [0x68, 2]];
    private static readonly byte[] Prefix = [0, 0, 0, 1, 0x67, 1, 0, 0, 0, 1, 0x68, 2];

    [Fact]
    public void StartsWithIdrAndIncludesSdpHeadersOnlyOnKeyFrames()
    {
        var frames = new H264Frames(96, ParameterSets);
        Assert.Null(frames.Push(Packet(1, [0x41, 0]), Received));
        var key = frames.Push(Packet(2, [0x65, 3]), Received);
        Assert.NotNull(key);
        Assert.True(key.IsKeyFrame);
        Assert.Equal<byte>([.. Prefix, 0, 0, 0, 1, 0x65, 3], key.Data);
        var delta = frames.Push(Packet(3, [0x41, 4]), Received);
        Assert.NotNull(delta);
        Assert.False(delta.IsKeyFrame);
        Assert.Equal<byte>([0, 0, 0, 1, 0x41, 4], delta.Data);
    }

    [Fact]
    public void RequiresBothParameterSetsAndReusesCompleteInBandUpdates()
    {
        var frames = new H264Frames(96, []);
        Assert.Null(frames.Push(Packet(1, [0x65, 3]), Received));
        Assert.Null(frames.Push(Packet(2, [0x67, 1]), Received));
        Assert.Null(frames.Push(Packet(3, [0x65, 3]), Received));
        Assert.Null(frames.Push(Packet(4, [0x68, 2]), Received));
        var key = frames.Push(Packet(5, [0x65, 3]), Received);
        Assert.Equal<byte>([.. Prefix, 0, 0, 0, 1, 0x65, 3], key!.Data);
    }

    [Fact]
    public void SplitsStapAIntoAnnexBUnitsWithoutDuplicatingSpsOrPps()
    {
        var frames = new H264Frames(96, []);
        var key = frames.Push(Packet(1, [0x78, 0, 2, 0x67, 1, 0, 2, 0x68, 2, 0, 2, 0x65, 3]), Received);
        Assert.Equal<byte>([.. Prefix, 0, 0, 0, 1, 0x65, 3], key!.Data);
    }

    [Theory]
    [InlineData("780002670100026503")]
    [InlineData("780002680200026503")]
    public void MergesPartialInBandUpdatesWithSdpInDecodeOrder(string hex)
    {
        var frames = new H264Frames(96, ParameterSets);
        var key = frames.Push(Packet(1, Convert.FromHexString(hex)), Received);
        Assert.Equal<byte>([.. Prefix, 0, 0, 0, 1, 0x65, 3], key!.Data);
    }

    [Fact]
    public void DamagedAggregateCannotChangeCachedParameterSets()
    {
        var frames = new H264Frames(96, ParameterSets);
        Assert.Null(frames.Push(Packet(1, [0x78, 0, 2, 0x67, 9, 0, 2, 0x68]), Received));
        var key = frames.Push(Packet(2, [0x65, 3]), Received);
        Assert.Equal<byte>([.. Prefix, 0, 0, 0, 1, 0x65, 3], key!.Data);
    }

    [Fact]
    public void ReassemblesFuAcrossWrapAndWaitsForMarkerOnLastSlice()
    {
        var frames = new H264Frames(96, ParameterSets);
        Assert.Null(frames.Push(Packet(65534, [0x7c, 0x85, 1], false), Received));
        Assert.Null(frames.Push(Packet(65535, [0x7c, 5, 2], false), Received));
        Assert.Null(frames.Push(Packet(0, [0x7c, 0x45, 3], false), Received));
        var key = frames.Push(Packet(1, [0x65, 4]), Received.AddSeconds(1));
        Assert.Equal(Received.AddSeconds(1), key!.ReceivedAt);
        Assert.Equal<byte>([.. Prefix, 0, 0, 0, 1, 0x65, 1, 2, 3, 0, 0, 0, 1, 0x65, 4], key.Data);
    }

    [Fact]
    public void SkipsCsrcExtensionAndPadding()
    {
        var frames = new H264Frames(96, ParameterSets);
        byte[] packet = [0xb1, 0xe0, 0, 1, 0, 0, 0, 2, 0, 0, 0, 3,
            0, 0, 0, 4, 0xab, 0xcd, 0, 1, 1, 2, 3, 4, 0x65, 5, 0, 2];
        var key = frames.Push(packet, Received);
        Assert.Equal<byte>([.. Prefix, 0, 0, 0, 1, 0x65, 5], key!.Data);
    }

    [Fact]
    public void PacketLossDropsAllRemainingSlicesAndRequiresAnotherKeyFrame()
    {
        var frames = new H264Frames(96, ParameterSets);
        Assert.NotNull(frames.Push(Packet(0, [0x65, 1]), Received));
        Assert.Null(frames.Push(Packet(1, [0x7c, 0x85, 1], false), Received));
        var incompleteFrame = frames.Push(Packet(3, [0x7c, 0x45, 2], false), Received);
        Assert.Null(incompleteFrame);
        Assert.Null(frames.Push(Packet(4, [0x65, 3]), Received));
        Assert.Null(frames.Push(Packet(5, [0x41, 4]), Received));
        var key = frames.Push(Packet(6, [0x65, 5]), Received);
        Assert.Equal<byte>([.. Prefix, 0, 0, 0, 1, 0x65, 5], key!.Data);
    }

    [Fact]
    public void RecoveryAfterMissingPacketWaitsForAnEntireNewIdrPicture()
    {
        var frames = new H264Frames(96, ParameterSets);
        Assert.NotNull(frames.Push(Packet(1, [0x65, 0x88], timestamp: 1), Received));
        Assert.Null(frames.Push(Packet(3, [0x65, 0x40], timestamp: 2), Received));
        Assert.Null(frames.Push(Packet(4, [0x41, 0x80], timestamp: 3), Received));
        Assert.Null(frames.Push(Packet(5, [0x65, 0x88], false, 4), Received));
        var recovered = frames.Push(Packet(6, [0x65, 0x40], timestamp: 4), Received.AddSeconds(1));
        Assert.NotNull(recovered);
        Assert.True(recovered.IsKeyFrame);
        Assert.Equal(Received.AddSeconds(1), recovered.ReceivedAt);
        Assert.Equal<byte>([.. Prefix, 0, 0, 0, 1, 0x65, 0x88, 0, 0, 0, 1, 0x65, 0x40], recovered.Data);
    }

    [Fact]
    public void NeverJoinsSlicesFromDifferentRtpTimestamps()
    {
        var frames = new H264Frames(96, ParameterSets);
        Assert.Null(frames.Push(Packet(1, [0x65, 1], false), Received));
        var key = frames.Push(Packet(2, [0x65, 2], timestamp: 9), Received);
        Assert.Equal<byte>([.. Prefix, 0, 0, 0, 1, 0x65, 2], key!.Data);
    }

    [Theory]
    [InlineData("78 00 02 65 01 00 05 68")]
    [InlineData("78 00 02 65 01 00 00")]
    [InlineData("78 00 02 78 01")]
    [InlineData("7c 85 01")]
    [InlineData("7c c5 01")]
    [InlineData("7c 45 01")]
    [InlineData("7c 85")]
    [InlineData("7c")]
    [InlineData("e5 01")]
    [InlineData("65")]
    public void RejectsMalformedPayloadEvenAfterValidSlice(string hex)
    {
        var frames = new H264Frames(96, ParameterSets);
        Assert.Null(frames.Push(Packet(1, [0x65, 1], false), Received));
        Assert.Null(frames.Push(Packet(2, Convert.FromHexString(hex.Replace(" ", "", StringComparison.Ordinal))), Received));
        Assert.NotNull(frames.Push(Packet(3, [0x65, 3]), Received));
    }

    [Theory]
    [InlineData("7c4102")]
    [InlineData("5c4502")]
    [InlineData("6502")]
    public void RejectsInconsistentFragmentHeaders(string hex)
    {
        var frames = new H264Frames(96, ParameterSets);
        Assert.Null(frames.Push(Packet(1, [0x7c, 0x85, 1], false), Received));
        Assert.Null(frames.Push(Packet(2, Convert.FromHexString(hex)), Received));
    }

    [Theory]
    [InlineData(0x40, 0xe0)]
    [InlineData(0x80, 0xe1)]
    [InlineData(0x8f, 0xe0)]
    [InlineData(0x90, 0xe0)]
    [InlineData(0xa0, 0xe0)]
    public void RejectsInvalidRtpHeaders(byte flags, byte type)
    {
        var frames = new H264Frames(96, ParameterSets);
        Assert.Null(frames.Push([0x80], Received));
        var packet = Packet(1, [0x65, 9]);
        packet[0] = flags;
        packet[1] = type;
        Assert.Null(frames.Push(packet, Received));
    }

    [Fact]
    public void RejectsOversizedFrameIncludingAnnexBAndParameterSets()
    {
        var frames = new H264Frames(96, ParameterSets);
        var payload = new byte[(8 * 1024 * 1024) - Prefix.Length - 3];
        payload[0] = 0x65;
        var error = Assert.Throws<IOException>(() => frames.Push(Packet(1, payload), Received));
        Assert.Contains("8 MiB", error.Message);
    }

    private static byte[] Packet(ushort sequence, byte[] payload, bool marker = true, uint timestamp = 0)
    {
        var packet = new byte[12 + payload.Length];
        packet[0] = 0x80;
        packet[1] = marker ? (byte)0xe0 : (byte)96;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), sequence);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4), timestamp);
        payload.CopyTo(packet, 12);
        return packet;
    }
}
