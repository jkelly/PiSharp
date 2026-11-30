// Decision 0021: a small PNG encoder for screenshots, so capture needs no imaging package. 8-bit RGB (colour type 2; the capture's alpha is
// dropped), one IDAT, zlib through System.IO.Compression at the fastest level. Each row is filtered with None or Sub, whichever has the
// smaller sum of absolute signed bytes (the usual heuristic); Sub alone suits screen content well and costs little.
using System.Buffers.Binary;
using System.IO.Compression;

namespace PiSharp.Desktop.Computer;

internal static class Png
{
    private static readonly byte[] Signature = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly uint[] CrcTable = BuildCrcTable();

    /// <summary>Encodes <paramref name="bgra"/> (top-down rows of <paramref name="width"/> 32-bit B, G, R, A pixels) as a PNG.</summary>
    public static byte[] Encode(ReadOnlySpan<byte> bgra, int width, int height)
    {
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width), "The image must be at least 1 by 1 pixel.");
        if (bgra.Length < (long)width * height * 4) throw new ArgumentException("The pixel buffer is smaller than width * height * 4.", nameof(bgra));
        var stride = width * 3;
        var rgb = new byte[stride];
        var sub = new byte[stride];
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
        {
            for (var y = 0; y < height; y++)
            {
                var row = bgra.Slice(y * width * 4, width * 4);
                for (int x = 0, i = 0, o = 0; x < width; x++, i += 4, o += 3)
                {
                    rgb[o] = row[i + 2]; rgb[o + 1] = row[i + 1]; rgb[o + 2] = row[i];
                }
                long noneCost = 0, subCost = 0;
                for (var i = 0; i < stride; i++)
                {
                    var value = (byte)(rgb[i] - (i >= 3 ? rgb[i - 3] : 0));
                    sub[i] = value;
                    noneCost += Math.Abs((int)(sbyte)rgb[i]);
                    subCost += Math.Abs((int)(sbyte)value);
                }
                if (subCost < noneCost) { zlib.WriteByte(1); zlib.Write(sub); }
                else { zlib.WriteByte(0); zlib.Write(rgb); }
            }
        }
        using var png = new MemoryStream((int)compressed.Length + 64);
        png.Write(Signature);
        Span<byte> header = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header[4..], height);
        header[8] = 8; header[9] = 2; header[10] = 0; header[11] = 0; header[12] = 0;
        WriteChunk(png, "IHDR"u8, header);
        WriteChunk(png, "IDAT"u8, compressed.GetBuffer().AsSpan(0, (int)compressed.Length));
        WriteChunk(png, "IEND"u8, []);
        return png.ToArray();
    }

    /// <summary>The PNG (ISO-HDLC) CRC-32 of <paramref name="data"/>, continuing from <paramref name="crc"/> (start at 0).</summary>
    public static uint Crc32(ReadOnlySpan<byte> data, uint crc = 0)
    {
        crc = ~crc;
        foreach (var b in data) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return ~crc;
    }

    private static void WriteChunk(Stream stream, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> word = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(word, data.Length);
        stream.Write(word);
        stream.Write(type);
        stream.Write(data);
        BinaryPrimitives.WriteUInt32BigEndian(word, Crc32(data, Crc32(type)));
        stream.Write(word);
    }

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }
}
