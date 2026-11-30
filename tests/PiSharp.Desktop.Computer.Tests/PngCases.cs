using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using PiSharp.Desktop.Computer;

// The PNG encoder, checked by an independent decoder written here: the signature, every chunk's CRC (a bitwise CRC-32, not the encoder's
// table), IHDR, zlib inflate of the IDAT data, and all five PNG filters undone, then every pixel compared with the BGRA source.
internal static partial class Program
{
    private static IEnumerable<(string, Func<Task>)> PngCases()
    {
        yield return Case("png.crc32", () =>
        {
            Equal(0xCBF43926u, Png.Crc32("123456789"u8), "the CRC-32 check value");
            Equal(0xAE426082u, Png.Crc32("IEND"u8), "the IEND chunk's CRC");
            Equal(BitwiseCrc(Encoding.ASCII.GetBytes("IHDRabc")), Png.Crc32("abc"u8, Png.Crc32("IHDR"u8)), "a CRC continued across two spans");
        });
        yield return Case("png.gradient", () =>
        {
            var (width, height) = (37, 23);
            var bgra = new byte[width * height * 4];
            for (var y = 0; y < height; y++)
                for (var x = 0; x < width; x++)
                {
                    var i = (y * width + x) * 4;
                    bgra[i] = (byte)(x * 7); bgra[i + 1] = (byte)(y * 11); bgra[i + 2] = (byte)(x + y); bgra[i + 3] = 255;
                }
            var filters = Decode(Png.Encode(bgra, width, height), bgra, width, height);
            Check(filters.Contains(1), "a smooth gradient uses the Sub filter on some row");
        });
        yield return Case("png.random", () =>
        {
            var random = new Random(21);
            foreach (var (width, height) in new[] { (64, 40), (1, 1), (1, 9), (9, 1), (333, 7) })
            {
                var bgra = new byte[width * height * 4];
                random.NextBytes(bgra);
                Decode(Png.Encode(bgra, width, height), bgra, width, height);
            }
        });
        yield return Case("png.screen-like", () =>
        {
            // Flat areas with a few edges, like a window, larger than one zlib block.
            var (width, height) = (640, 400);
            var bgra = new byte[width * height * 4];
            for (var y = 0; y < height; y++)
                for (var x = 0; x < width; x++)
                {
                    var i = (y * width + x) * 4;
                    var title = y < 32; var button = x is > 500 and < 600 && y is > 300 and < 340;
                    bgra[i] = (byte)(title ? 40 : button ? 200 : 250); bgra[i + 1] = (byte)(title ? 40 : button ? 120 : 250);
                    bgra[i + 2] = (byte)(title ? 40 : button ? 0 : 250); bgra[i + 3] = 0;
                }
            var png = Png.Encode(bgra, width, height);
            Decode(png, bgra, width, height);
            Check(png.Length < width * height / 4, $"a flat image compresses ({png.Length} bytes)");
        });
        yield return Case("png.refuses", () =>
        {
            CheckThrows<ArgumentOutOfRangeException>(() => Png.Encode(new byte[4], 0, 1), "zero width");
            CheckThrows<ArgumentOutOfRangeException>(() => Png.Encode(new byte[4], 1, 0), "zero height");
            CheckThrows<ArgumentException>(() => Png.Encode(new byte[15], 2, 2), "a short buffer");
        });
    }

    private static void CheckThrows<T>(Action body, string what) where T : Exception
    {
        try { body(); }
        catch (T) { return; }
        throw new InvalidOperationException(what + ": expected " + typeof(T).Name + ".");
    }

    // Decodes png (8-bit RGB, non-interlaced), checks every chunk and pixel against bgra, and returns the filter type of each row.
    private static List<int> Decode(byte[] png, byte[] bgra, int width, int height)
    {
        byte[] signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        Check(png.AsSpan(0, 8).SequenceEqual(signature), "the PNG signature");
        var offset = 8;
        var chunks = new List<string>();
        using var idat = new MemoryStream();
        while (offset < png.Length)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(offset));
            var type = Encoding.ASCII.GetString(png, offset + 4, 4);
            var data = png.AsSpan(offset + 8, length);
            var crc = BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(offset + 8 + length));
            Equal(BitwiseCrc(png.AsSpan(offset + 4, 4 + length)), crc, type + " CRC");
            chunks.Add(type);
            if (type == "IHDR")
            {
                Equal(13, length, "IHDR length");
                Equal(width, BinaryPrimitives.ReadInt32BigEndian(data), "width");
                Equal(height, BinaryPrimitives.ReadInt32BigEndian(data[4..]), "height");
                Equal(8, (int)data[8], "bit depth"); Equal(2, (int)data[9], "colour type RGB");
                Equal(0, data[10] | data[11] | data[12], "compression, filter and interlace methods");
            }
            else if (type == "IDAT") idat.Write(data);
            offset += 12 + length;
        }
        Equal(png.Length, offset, "the chunks end at the end of the file");
        Sequence(["IHDR", "IDAT", "IEND"], chunks, "chunk order");
        idat.Position = 0;
        using var raw = new MemoryStream();
        using (var zlib = new ZLibStream(idat, CompressionMode.Decompress)) zlib.CopyTo(raw);
        var stride = width * 3;
        var bytes = raw.ToArray();
        Equal(height * (stride + 1), bytes.Length, "inflated size");
        var previous = new byte[stride];
        var current = new byte[stride];
        var filters = new List<int>();
        for (var y = 0; y < height; y++)
        {
            var filter = bytes[y * (stride + 1)];
            filters.Add(filter);
            Check(filter is 0 or 1, $"row {y} uses filter {filter}; the encoder writes None or Sub only");
            for (var i = 0; i < stride; i++)
            {
                int a = i >= 3 ? current[i - 3] : 0, b = previous[i], c = i >= 3 ? previous[i - 3] : 0;
                var value = bytes[y * (stride + 1) + 1 + i];
                current[i] = filter switch
                {
                    0 => value,
                    1 => (byte)(value + a),
                    2 => (byte)(value + b),
                    3 => (byte)(value + (a + b) / 2),
                    4 => (byte)(value + Paeth(a, b, c)),
                    _ => throw new InvalidOperationException($"row {y}: unknown filter {filter}"),
                };
            }
            for (var x = 0; x < width; x++)
            {
                var source = (y * width + x) * 4;
                if (current[x * 3] != bgra[source + 2] || current[x * 3 + 1] != bgra[source + 1] || current[x * 3 + 2] != bgra[source])
                    throw new InvalidOperationException($"pixel ({x}, {y}) decodes to {current[x * 3]},{current[x * 3 + 1]},{current[x * 3 + 2]}; expected " +
                        $"{bgra[source + 2]},{bgra[source + 1]},{bgra[source]}");
            }
            (previous, current) = (current, previous);
        }
        return filters;
    }

    private static int Paeth(int a, int b, int c)
    {
        var p = a + b - c;
        int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }

    private static uint BitwiseCrc(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var k = 0; k < 8; k++) crc = (crc >> 1) ^ (0xEDB88320u & (uint)-(int)(crc & 1));
        }
        return ~crc;
    }
}
