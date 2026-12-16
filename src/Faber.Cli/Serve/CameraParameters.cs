using Faber.Sdk;

namespace Faber.Serve;

// One instance per upstream connection. Later IDRs may rely on parameter sets
// carried by earlier pictures, but a new viewer must receive a standalone IDR.
internal sealed class CameraParameters
{
    private byte[]? sps;
    private byte[]? pps;

    internal byte[] Decode(CameraStreamFrame frame, string lens)
    {
        byte[] bytes = CameraFrameValidation.Decode(frame, lens, first: sps is null);
        ReadOnlySpan<byte> data = bytes;
        bool hasSps = false;
        bool hasPps = false;
        int delimiterEnd = 0;
        int spsEnd = 0;
        while (!data.IsEmpty)
        {
            int start = bytes.Length - data.Length;
            var nal = CameraFrameValidation.ReadNal(ref data);
            int end = bytes.Length - data.Length;
            switch (nal[0] & 31)
            {
                case 9:
                    delimiterEnd = end;
                    break;
                case 7:
                    sps = bytes[start..end];
                    spsEnd = end;
                    hasSps = true;
                    break;
                case 8:
                    pps = bytes[start..end];
                    hasPps = true;
                    break;
                case 1 or 2 or 5:
                    if (!frame.IsKeyFrame || (hasSps && hasPps)) return bytes;
                    return Insert(bytes, hasSps ? spsEnd : delimiterEnd, hasSps, hasPps);
            }
        }
        throw new IOException("相机缺少画面。");
    }

    private byte[] Insert(byte[] bytes, int offset, bool hasSps, bool hasPps)
    {
        ReadOnlySpan<byte> sequence = hasSps ? [] : sps;
        ReadOnlySpan<byte> picture = hasPps ? [] : pps;
        if (bytes.Length + sequence.Length + picture.Length > CameraFrameValidation.MaxSize)
            throw new IOException("补齐解码参数后相机帧超过 8 MiB。");
        var body = bytes.AsSpan();
        return [.. body[..offset], .. sequence, .. picture, .. body[offset..]];
    }
}
