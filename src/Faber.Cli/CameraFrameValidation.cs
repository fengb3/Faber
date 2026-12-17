using System.Buffers.Text;
using System.Globalization;
using Faber.Sdk;

namespace Faber;

internal static class CameraFrameValidation
{
    internal const int MaxSize = 8 * 1024 * 1024;
    private const int MaxEncodedLength = ((MaxSize + 2) / 3) * 4;

    internal static byte[] Decode(CameraStreamFrame frame, string? expectedId, bool first)
    {
        if (frame is null || !IsCameraId(frame.CameraId) || (expectedId is not null && frame.CameraId != expectedId)
            || !DateTimeOffset.TryParseExact(frame.ObservedAt, "yyyy-MM-dd'T'HH:mm:ss.fffffffzzz",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            throw new IOException("驱动返回的镜头 ID 或采集时间无效。");
        if (frame.Format != "h264-annex-b")
            throw new IOException("不支持驱动返回的相机编码，请使用 H.264 Annex B。");

        string encoded = frame.DataBase64;
        if (string.IsNullOrEmpty(encoded) || encoded.Length > MaxEncodedLength
            || !Base64.IsValid(encoded, out int size) || size is 0 or > MaxSize)
            throw new IOException("驱动返回的相机帧数据无效或超过 8 MiB。");

        byte[] bytes = Convert.FromBase64String(encoded);
        ValidateAccessUnit(bytes, frame.IsKeyFrame, first);
        return bytes;
    }

    internal static bool IsCameraId(string? id)
    {
        const string prefix = "cameras/";
        if (id is null || !id.StartsWith(prefix, StringComparison.Ordinal) || id.Length == prefix.Length)
            return false;
        foreach (char c in id.AsSpan(prefix.Length))
        {
            if (c is '/' or '\\' || char.IsControl(c) || char.IsWhiteSpace(c))
                return false;
        }
        return true;
    }

    private static void ValidateAccessUnit(ReadOnlySpan<byte> data, bool key, bool first)
    {
        if (first && !key)
            throw InvalidFrame();

        // A later picture can reference parameter sets from earlier access units.
        bool hasDelimiter = false;
        bool hasSps = !first;
        bool hasPps = !first;
        while (!data.IsEmpty)
        {
            var nal = ReadNal(ref data);
            switch (nal[0] & 31)
            {
                case 9 when !hasDelimiter:
                    hasDelimiter = true;
                    break;
                case 7:
                    hasSps = true;
                    break;
                case 8 when hasSps:
                    hasPps = true;
                    break;
                case 1 or 2 or 5 when hasPps:
                    ValidateSlices(nal, data, key);
                    return;
                case >= 1 and <= 5 or 8 or 9 or 10 or 11:
                    throw InvalidFrame();
            }
        }
        throw InvalidFrame();
    }

    private static void ValidateSlices(ReadOnlySpan<byte> slice, ReadOnlySpan<byte> data, bool key)
    {
        int sliceType = slice[0] & 31;
        if ((sliceType == 5) != key)
            throw InvalidFrame();

        // The Exp-Golomb code for first_mb_in_slice == 0 is a single one bit.
        int firstSliceCount = slice[1] >> 7;
        while (!data.IsEmpty)
        {
            var nal = ReadNal(ref data);
            int type = nal[0] & 31;
            if (type == 12 || (sliceType == 2 && type is 3 or 4))
                continue; // Filler or additional partitions of a non-IDR slice.
            if (type is 10 or 11)
            {
                ValidateEnd(type, data);
                break;
            }
            if (type != sliceType)
                throw InvalidFrame();
            firstSliceCount += nal[1] >> 7;
        }
        if (firstSliceCount > 1 || (key && firstSliceCount == 0))
            throw InvalidFrame();
    }

    private static void ValidateEnd(int type, ReadOnlySpan<byte> data)
    {
        // An end-of-sequence marker may be followed by an end-of-stream marker.
        if (data.IsEmpty)
            return;
        var last = ReadNal(ref data);
        if (type != 10 || (last[0] & 31) != 11 || !data.IsEmpty)
            throw InvalidFrame();
    }

    internal static ReadOnlySpan<byte> ReadNal(ref ReadOnlySpan<byte> data)
    {
        // Leading and trailing zero bytes may surround a three- or four-byte start code.
        int one = data.IndexOfAnyExcept((byte)0);
        if (one < 2 || data[one] != 1)
            throw InvalidFrame();
        data = data[(one + 1)..];
        int next = data.IndexOf((ReadOnlySpan<byte>)[0, 0, 1]);
        int length = next < 0 ? data.Length : next;
        var nal = data[..length].TrimEnd((byte)0);
        data = data[length..];

        if (nal.Length < 2 || (nal[0] & 0x80) != 0)
            throw InvalidFrame();
        int type = nal[0] & 31;
        bool reference = (nal[0] & 0x60) != 0;
        if (type is 0 or 17 or 18 or >= 22 || (type is 5 or 7 or 8 && !reference)
            || (type is 6 or 9 or 10 or 11 or 12 && reference))
            throw InvalidFrame();
        return nal;
    }

    private static IOException InvalidFrame() => new("驱动返回的 H.264 相机帧结构无效或关键帧标志不符。");
}
