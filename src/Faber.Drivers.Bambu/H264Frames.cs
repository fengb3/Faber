using System.Buffers;
using System.Buffers.Binary;

namespace Faber.Drivers.Bambu;

internal sealed record VideoFrame(byte[] Data, bool IsKeyFrame, DateTimeOffset ReceivedAt);

internal sealed class H264Frames
{
    private const int MaxFrame = 8 * 1024 * 1024;
    private static ReadOnlySpan<byte> StartCode => [0, 0, 0, 1];

    private readonly int payloadType;
    private readonly ArrayBufferWriter<byte> data = new();
    private byte[]? sps;
    private byte[]? pps;
    private byte[]? pendingSps;
    private byte[]? pendingPps;
    private ushort? nextSequence;
    private uint? timestamp;
    private uint? source;
    private int fragmentStart;
    private int spsEnd;
    private bool damaged;
    private bool synchronized;
    private bool hasSlice;
    private bool keyFrame;

    internal H264Frames(int payloadType, byte[][] parameterSets)
    {
        this.payloadType = payloadType;
        foreach (var nal in parameterSets)
        {
            if (nal.Length < 2 || (nal[0] & 0x80) != 0)
                continue;
            switch (nal[0] & 31)
            {
                case 7: sps = [.. StartCode, .. nal]; break;
                case 8: pps = [.. StartCode, .. nal]; break;
            }
        }
    }

    internal VideoFrame? Push(byte[] packet, DateTimeOffset receivedAt)
    {
        if (packet.Length < 12)
        {
            damaged = true;
            synchronized = false;
            return null;
        }

        var time = BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(4));
        if (time != timestamp)
            BeginFrame(time);

        var sequence = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(2));
        var ssrc = BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(8));
        source ??= ssrc;
        if (ssrc != source || (nextSequence.HasValue && nextSequence != sequence))
            damaged = true;
        nextSequence = unchecked((ushort)(sequence + 1));

        if (!damaged && !AddPayload(Payload(packet)))
            damaged = true;
        if ((packet[1] & 0x80) == 0)
            return null;

        timestamp = null;
        if (damaged || fragmentStart != 0)
        {
            synchronized = false;
            return null;
        }
        return FinishFrame(receivedAt);
    }

    private ReadOnlySpan<byte> Payload(ReadOnlySpan<byte> packet)
    {
        if ((packet[0] >> 6) != 2 || (packet[1] & 127) != payloadType)
            return [];

        var offset = 12 + (4 * (packet[0] & 15));
        if ((packet[0] & 0x10) != 0)
        {
            if (packet.Length < offset + 4)
                return [];
            offset += 4 + (4 * BinaryPrimitives.ReadUInt16BigEndian(packet[(offset + 2)..]));
        }
        var padding = 0;
        if ((packet[0] & 0x20) != 0)
        {
            padding = packet[^1];
            if (padding == 0)
                return [];
        }
        return offset + padding < packet.Length ? packet[offset..^padding] : [];
    }

    private void BeginFrame(uint time)
    {
        // A timestamp change without a marker means the previous access unit was incomplete.
        if (timestamp.HasValue)
            synchronized = false;
        timestamp = time;
        data.ResetWrittenCount();
        spsEnd = 0;
        pendingSps = null;
        pendingPps = null;
        fragmentStart = 0;
        damaged = false;
        hasSlice = false;
        keyFrame = false;
    }

    private bool AddPayload(ReadOnlySpan<byte> payload)
    {
        if (payload.IsEmpty || (payload[0] & 0x80) != 0)
            return false;
        var type = payload[0] & 31;
        if (type == 28)
            return AddFragment(payload);
        if (fragmentStart != 0)
            return false;
        if (type != 24)
            return AddNal(payload);

        // STAP-A wraps length-prefixed single NAL units.
        payload = payload[1..];
        if (payload.IsEmpty)
            return false;
        while (!payload.IsEmpty)
        {
            if (payload.Length < 2)
                return false;
            var length = BinaryPrimitives.ReadUInt16BigEndian(payload);
            payload = payload[2..];
            if (length > payload.Length || !AddNal(payload[..length]))
                return false;
            payload = payload[length..];
        }
        return true;
    }

    private bool AddNal(ReadOnlySpan<byte> nal)
    {
        if (nal.Length < 2 || (nal[0] & 0x80) != 0 || (nal[0] & 31) is 0 or > 23)
            return false;
        Append(StartCode);
        Append(nal);
        RecordNal(nal);
        return true;
    }

    private bool AddFragment(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 3)
            return false;
        var type = payload[1] & 31;
        var start = (payload[1] & 0x80) != 0;
        var end = (payload[1] & 0x40) != 0;
        if (type is 0 or > 23 || (start && end) || start != (fragmentStart == 0))
            return false;

        var header = (byte)((payload[0] & 0xe0) | type);
        if (start)
        {
            Append(StartCode);
            fragmentStart = data.WrittenCount;
            Append([header]);
        }
        else if (data.WrittenSpan[fragmentStart] != header)
        {
            return false;
        }

        Append(payload[2..]);
        if (end)
        {
            RecordNal(data.WrittenSpan[fragmentStart..]);
            fragmentStart = 0;
        }
        return true;
    }

    private void RecordNal(ReadOnlySpan<byte> nal)
    {
        switch (nal[0] & 31)
        {
            case >= 1 and <= 4: hasSlice = true; break;
            case 5: hasSlice = true; keyFrame = true; break;
            case 7:
                pendingSps = [.. StartCode, .. nal];
                spsEnd = data.WrittenCount;
                break;
            case 8:
                pendingPps = [.. StartCode, .. nal];
                break;
        }
    }

    private void Append(ReadOnlySpan<byte> bytes)
    {
        CheckSize((long)data.WrittenCount + bytes.Length);
        data.Write(bytes);
    }

    private static void CheckSize(long length)
    {
        if (length > MaxFrame)
            throw new IOException("相机视频帧超过 8 MiB，已停止取流。");
    }

    private VideoFrame? FinishFrame(DateTimeOffset receivedAt)
    {
        // Commit in-band configuration only after the complete unit passed validation.
        sps = pendingSps ?? sps;
        pps = pendingPps ?? pps;
        if (!hasSlice || sps is null || pps is null || (!synchronized && !keyFrame))
            return null;

        synchronized = true;
        if (!keyFrame || (pendingSps is not null && pendingPps is not null))
            return new VideoFrame(data.WrittenSpan.ToArray(), keyFrame, receivedAt);

        // Insert missing configuration in decode order, even if the stream repeated only the SPS.
        ReadOnlySpan<byte> prefix = pendingSps is null ? sps : [];
        ReadOnlySpan<byte> insert = pendingPps is null ? pps : [];
        var body = data.WrittenSpan;
        CheckSize((long)body.Length + prefix.Length + insert.Length);
        return new VideoFrame([.. prefix, .. body[..spsEnd], .. insert, .. body[spsEnd..]], true, receivedAt);
    }
}
