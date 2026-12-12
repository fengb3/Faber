using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Faber.Drivers.Bambu;

// RFC 3550 sections 6.4 and 6.5. The reader records packets while the one TLS writer
// periodically sends a compound receiver report and a session-local, anonymous CNAME.
internal sealed class RtcpReceiver(TimeProvider clock)
{
    private readonly Lock gate = new();
    private readonly byte[] receiver = RandomNumberGenerator.GetBytes(4);
    private readonly byte[] cname = Encoding.ASCII.GetBytes(Convert.ToHexString(RandomNumberGenerator.GetBytes(4)));
    private uint? source;
    private uint highest;
    private long expected;
    private long received;
    private long previousExpected;
    private long previousReceived;
    private long lastArrival;
    private uint lastTimestamp;
    private double jitter;
    private uint sender;
    private uint lastReport;
    private long reportArrival;

    internal void ObserveVideo(ReadOnlySpan<byte> packet, int payloadType)
    {
        if (packet.Length < 12 || packet[0] >> 6 != 2 || (packet[1] & 127) != payloadType)
            return;
        var ssrc = BinaryPrimitives.ReadUInt32BigEndian(packet[8..]);
        var sequence = BinaryPrimitives.ReadUInt16BigEndian(packet[2..]);
        var timestamp = BinaryPrimitives.ReadUInt32BigEndian(packet[4..]);
        var now = clock.GetTimestamp();
        lock (gate)
        {
            if (source == null)
            {
                source = ssrc;
                highest = sequence;
                expected = 1;
            }
            else
            {
                if (ssrc != source)
                    return;
                // Signed differences account for sequence and timestamp wraparound.
                var delta = unchecked((short)(sequence - highest));
                if (delta > 0)
                {
                    highest += (uint)delta;
                    expected += delta;
                }
                var elapsed = clock.GetElapsedTime(lastArrival, now).TotalSeconds * 90000;
                var transit = elapsed - unchecked((int)(timestamp - lastTimestamp));
                jitter += (Math.Abs(transit) - jitter) / 16;
            }
            received++;
            lastArrival = now;
            lastTimestamp = timestamp;
        }
    }

    internal void ObserveControl(ReadOnlySpan<byte> packet)
    {
        // The sender report, if present, is the first packet of the compound message.
        if (packet.Length < 28 || packet[0] >> 6 != 2 || packet[1] != 200)
            return;
        var length = (BinaryPrimitives.ReadUInt16BigEndian(packet[2..]) + 1) * 4;
        if (length < 28 || length > packet.Length)
            return;
        lock (gate)
        {
            sender = BinaryPrimitives.ReadUInt32BigEndian(packet[4..]);
            lastReport = BinaryPrimitives.ReadUInt32BigEndian(packet[10..]);
            reportArrival = clock.GetTimestamp();
        }
    }

    internal byte[]? CreateReport(byte channel)
    {
        lock (gate)
        {
            if (source == null)
                return null;

            // 4-byte interleave header, 32-byte RR, 20-byte SDES with one 8-byte CNAME.
            var message = new byte[56];
            message[0] = (byte)'$';
            message[1] = channel;
            message[3] = 52;
            var rr = message.AsSpan(4, 32);
            rr[0] = 0x81;
            rr[1] = 201;
            rr[3] = 7;
            receiver.CopyTo(rr[4..]);
            BinaryPrimitives.WriteUInt32BigEndian(rr[8..], source.Value);
            BinaryPrimitives.WriteInt32BigEndian(rr[12..], (int)Math.Clamp(expected - received, -0x800000, 0x7fffff));
            var count = expected - previousExpected;
            var lost = count - (received - previousReceived);
            rr[12] = lost > 0 ? (byte)(lost * 256 / count) : (byte)0;
            previousExpected = expected;
            previousReceived = received;
            BinaryPrimitives.WriteUInt32BigEndian(rr[16..], highest);
            BinaryPrimitives.WriteUInt32BigEndian(rr[20..], (uint)jitter);
            if (sender == source && lastReport != 0)
            {
                BinaryPrimitives.WriteUInt32BigEndian(rr[24..], lastReport);
                BinaryPrimitives.WriteUInt32BigEndian(rr[28..], (uint)(clock.GetElapsedTime(reportArrival).TotalSeconds * 65536));
            }
            var sdes = message.AsSpan(36);
            sdes[0] = 0x81;
            sdes[1] = 202;
            sdes[3] = 4;
            receiver.CopyTo(sdes[4..]);
            sdes[8] = 1;
            sdes[9] = (byte)cname.Length;
            cname.CopyTo(sdes[10..]);
            return message;
        }
    }
}
