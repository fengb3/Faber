using System.Buffers.Binary;
using System.IO.Compression;

namespace Faber.Drivers.Bambu;

// The device's pick map uses the original, non-interlaced 8-bit PNG samples as IDs.
// Unsupported encodings leave the verified plate list usable without an image.
internal static class BambuPickImage
{
    internal static bool Matches(ReadOnlySpan<byte> png, HashSet<int> ids)
    {
        if (!png.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) return false;
        png = png[8..];
        if (!Chunk(ref png, out var type, out var header) || !type.SequenceEqual("IHDR"u8) || header.Length != 13) return false;
        int width = BinaryPrimitives.ReadInt32BigEndian(header);
        int height = BinaryPrimitives.ReadInt32BigEndian(header[4..]);
        int channels = header[9] switch { 2 => 3, 3 => 1, 6 => 4, _ => 0 };
        if (channels == 0 || width is <= 0 or > 4096 || height is <= 0 or > 4096 || header[8] != 8
            || header[10] != 0 || header[11] != 0 || header[12] != 0) return false;
        using var compressed = new MemoryStream();
        byte[] palette = [];
        while (Chunk(ref png, out type, out var data))
        {
            if (type.SequenceEqual("PLTE"u8)) palette = data.ToArray();
            else if (type.SequenceEqual("IDAT"u8)) compressed.Write(data);
            else if (type.SequenceEqual("IEND"u8))
                return png.IsEmpty && data.IsEmpty && Decode(compressed, width, height, channels, palette, ids);
            else if (type[0] < 'a') return false;
        }
        return false;
    }

    private static bool Chunk(ref ReadOnlySpan<byte> input, out ReadOnlySpan<byte> type, out ReadOnlySpan<byte> data)
    {
        type = default;
        data = default;
        if (input.Length < 12) return false;
        int length = BinaryPrimitives.ReadInt32BigEndian(input);
        if (length < 0 || length > input.Length - 12) return false;
        type = input.Slice(4, 4);
        data = input.Slice(8, length);
        uint crc = uint.MaxValue;
        foreach (byte value in input.Slice(4, length + 4))
        {
            crc ^= value;
            for (int bit = 0; bit < 8; bit++) crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0 : 0xedb88320u);
        }
        if (~crc != BinaryPrimitives.ReadUInt32BigEndian(input[(8 + length)..])) return false;
        input = input[(length + 12)..];
        return true;
    }

    private static bool Decode(MemoryStream compressed, int width, int height, int channels, byte[] palette, HashSet<int> expected)
    {
        compressed.Position = 0;
        using var pixels = new ZLibStream(compressed, CompressionMode.Decompress);
        var seen = new HashSet<int>();
        byte[] previous = new byte[width * channels];
        byte[] row = new byte[previous.Length];
        for (int y = 0; y < height; y++)
        {
            int filter = pixels.ReadByte();
            if (filter is < 0 or > 4) return false;
            pixels.ReadExactly(row);
            Unfilter(row, previous, channels, filter);
            if (!CheckRow(row, channels, palette, seen, expected)) return false;
            (previous, row) = (row, previous);
        }
        return pixels.ReadByte() == -1 && seen.SetEquals(expected);
    }

    private static bool CheckRow(byte[] row, int channels, byte[] palette, HashSet<int> seen, HashSet<int> expected)
    {
        for (int i = 0; i < row.Length; i += channels)
        {
            int offset = channels == 1 ? row[i] * 3 : i;
            var rgb = channels == 1 ? palette : row;
            if (offset + 2 >= rgb.Length) return false;
            int id = rgb[offset] | (rgb[offset + 1] << 8) | (rgb[offset + 2] << 16);
            if (id == 0) continue;
            if (!expected.Contains(id)) return false;
            seen.Add(id);
        }
        return true;
    }

    private static void Unfilter(byte[] row, byte[] previous, int channels, int filter)
    {
        for (int i = 0; i < row.Length; i++)
        {
            int left = i < channels ? 0 : row[i - channels];
            int up = previous[i];
            int corner = i < channels ? 0 : previous[i - channels];
            int prediction = filter switch { 1 => left, 2 => up, 3 => (left + up) / 2, 4 => Paeth(left, up, corner), _ => 0 };
            row[i] = unchecked((byte)(row[i] + prediction));
        }
    }

    private static int Paeth(int left, int up, int corner)
    {
        int horizontal = Math.Abs(up - corner);
        int vertical = Math.Abs(left - corner);
        int diagonal = Math.Abs(left + up - (2 * corner));
        if (horizontal <= vertical && horizontal <= diagonal) return left;
        return vertical <= diagonal ? up : corner;
    }
}
