// Security review 2026-12-17 (L8): the blocked-app list holds for what the agent sees and types, not only for clicks.
//   - A screenshot of one window of a blocked app is refused.
//   - Every other screenshot (a display, a window, the one after an action) is blacked out wherever a window of a blocked app lies, in the
//     window list read before and after the capture, so one that moved or opened meanwhile is covered too. The whole window is blacked out,
//     also where another window covers it: z-order can change between the list and the capture, and a little too much black is the safe side.
//   - Typing goes in chunks. Before each chunk after the first, the window in front must still be the one the guards let through, and the
//     person must not have touched the mouse or keyboard since typing began; otherwise typing stops and the agent is told how far it got.
// The decisions are pure functions here; ComputerTools applies them, and the tests drive them through FakeComputerTarget.
using System.Buffers.Binary;
using System.IO.Compression;
using PiSharp.Desktop.Computer;

namespace PiSharp.Desktop.Host;

internal static class ComputerGuards
{
    /// <summary>Characters typed between two focus checks.</summary>
    public const int TypeChunk = 32;

    /// <summary>Whether <paramref name="app"/> is on the blocked list.</summary>
    public static bool IsBlocked(ComputerSettings settings, string app) => settings.BlockedApps.Contains(app, StringComparer.Ordinal);

    /// <summary>The parts of <paramref name="area"/> that windows of blocked apps cover (minimized windows aside).</summary>
    public static IReadOnlyList<ScreenRect> BlockedRegions(IEnumerable<WindowInfo> windows, ComputerSettings settings, ScreenRect area)
    {
        var regions = new List<ScreenRect>();
        foreach (var window in windows)
        {
            if (window.Minimized || !IsBlocked(settings, window.App)) continue;
            if (Intersect(window.Bounds, area) is { } part && !regions.Contains(part)) regions.Add(part);
        }
        return regions;
    }

    /// <summary>The apps whose windows <see cref="BlockedRegions"/> covers.</summary>
    public static IReadOnlyList<string> BlockedApps(IEnumerable<WindowInfo> windows, ComputerSettings settings, ScreenRect area) =>
        [.. windows.Where(window => !window.Minimized && IsBlocked(settings, window.App) && Intersect(window.Bounds, area) is not null)
            .Select(window => window.App).Distinct(StringComparer.Ordinal)];

    /// <summary>The overlap of two rectangles, or null.</summary>
    public static ScreenRect? Intersect(ScreenRect a, ScreenRect b)
    {
        var left = Math.Max(a.X, b.X);
        var top = Math.Max(a.Y, b.Y);
        var right = Math.Min(a.Right, b.Right);
        var bottom = Math.Min(a.Bottom, b.Bottom);
        return right > left && bottom > top ? new ScreenRect(left, top, right - left, bottom - top) : null;
    }

    /// <summary>The pixel rectangle (x, y, width, height) of screen region <paramref name="region"/> in an image of
    /// <paramref name="width"/> by <paramref name="height"/> pixels taken of <paramref name="area"/>, rounded outwards.</summary>
    public static (int X, int Y, int Width, int Height) ToImage(ScreenRect region, ScreenRect area, int width, int height)
    {
        var sx = (double)width / area.Width;
        var sy = (double)height / area.Height;
        var left = Math.Clamp((int)Math.Floor((region.X - area.X) * sx), 0, width);
        var top = Math.Clamp((int)Math.Floor((region.Y - area.Y) * sy), 0, height);
        var right = Math.Clamp((int)Math.Ceiling((region.Right - area.X) * sx), 0, width);
        var bottom = Math.Clamp((int)Math.Ceiling((region.Bottom - area.Y) * sy), 0, height);
        return (left, top, right - left, bottom - top);
    }

    /// <summary>The screenshot with <paramref name="regions"/> (screen coordinates) black.</summary>
    public static ScreenImage Blank(ScreenImage image, IReadOnlyList<ScreenRect> regions)
    {
        if (regions.Count == 0) return image;
        var (bgra, width, height) = DecodePng(image.Png);
        if (width != image.Width || height != image.Height) throw new InvalidDataException("The screenshot's size does not match its PNG.");
        foreach (var region in regions)
        {
            var (x, y, w, h) = ToImage(region, image.Area, width, height);
            for (var row = y; row < y + h; row++)
            {
                var line = bgra.AsSpan((row * width + x) * 4, w * 4);
                line.Clear();
                for (var i = 3; i < line.Length; i += 4) line[i] = 0xFF;
            }
        }
        return image with { Png = Png.Encode(bgra, width, height) };
    }

    /// <summary>Splits <paramref name="text"/> into chunks of about <paramref name="size"/> characters, never inside a surrogate pair.</summary>
    public static IReadOnlyList<string> Chunks(string text, int size = TypeChunk)
    {
        var chunks = new List<string>();
        for (var start = 0; start < text.Length;)
        {
            var length = Math.Min(size, text.Length - start);
            if (start + length < text.Length && char.IsHighSurrogate(text[start + length - 1])) length++;
            chunks.Add(text.Substring(start, length));
            start += length;
        }
        return chunks;
    }

    /// <summary>Why typing must stop before the next chunk, or null to go on: the window in front is no longer <paramref name="typingInto"/>,
    /// or the person used the mouse or keyboard after <paramref name="typingSince"/>.</summary>
    public static string? StopTyping(WindowInfo? typingInto, WindowInfo? front, DateTimeOffset typingSince, DateTimeOffset lastPersonInput)
    {
        if (typingInto is not null && (front is null || front.Handle != typingInto.Handle))
            return $"{ComputerTools.Describe(front?.App ?? "")} came to the front";
        if (typingInto is null && front is not null)
            return $"{ComputerTools.Describe(front.App)} came to the front";
        if (lastPersonInput > typingSince) return "the person used the mouse or keyboard";
        return null;
    }

    // A PNG of 8-bit RGB or RGBA (what the capture writes), not interlaced, as top-down BGRA.
    internal static (byte[] Bgra, int Width, int Height) DecodePng(ReadOnlySpan<byte> png)
    {
        if (png.Length < 8 || !png[..8].SequenceEqual((ReadOnlySpan<byte>)[0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]))
            throw new InvalidDataException("Not a PNG.");
        int width = 0, height = 0, channels = 0;
        using var idat = new MemoryStream();
        for (var offset = 8; offset + 12 <= png.Length;)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(png[offset..]);
            if (length < 0 || offset + 12 + length > png.Length) throw new InvalidDataException("A PNG chunk runs past the end.");
            var type = png.Slice(offset + 4, 4);
            var data = png.Slice(offset + 8, length);
            if (type.SequenceEqual("IHDR"u8))
            {
                width = BinaryPrimitives.ReadInt32BigEndian(data);
                height = BinaryPrimitives.ReadInt32BigEndian(data[4..]);
                if (data[8] != 8 || data[12] != 0 || width <= 0 || height <= 0 || (long)width * height > 100_000_000)
                    throw new InvalidDataException("Only 8-bit, non-interlaced PNGs are read.");
                channels = data[9] switch { 2 => 3, 6 => 4, _ => throw new InvalidDataException("Only RGB and RGBA PNGs are read.") };
            }
            else if (type.SequenceEqual("IDAT"u8)) idat.Write(data);
            else if (type.SequenceEqual("IEND"u8)) break;
            offset += 12 + length;
        }
        if (channels == 0) throw new InvalidDataException("The PNG has no header.");
        var stride = width * channels;
        var raw = new byte[(stride + 1) * height];
        idat.Position = 0;
        using (var zlib = new ZLibStream(idat, CompressionMode.Decompress))
            zlib.ReadExactly(raw);
        var bgra = new byte[width * height * 4];
        var previous = new byte[stride];
        var current = new byte[stride];
        for (var y = 0; y < height; y++)
        {
            var filter = raw[y * (stride + 1)];
            raw.AsSpan(y * (stride + 1) + 1, stride).CopyTo(current);
            for (var i = 0; i < stride; i++)
            {
                int left = i >= channels ? current[i - channels] : 0, up = previous[i], upLeft = i >= channels ? previous[i - channels] : 0;
                current[i] = filter switch
                {
                    0 => current[i],
                    1 => (byte)(current[i] + left),
                    2 => (byte)(current[i] + up),
                    3 => (byte)(current[i] + ((left + up) >> 1)),
                    4 => (byte)(current[i] + Paeth(left, up, upLeft)),
                    _ => throw new InvalidDataException("Unknown PNG filter."),
                };
            }
            for (int x = 0, i = 0, o = y * width * 4; x < width; x++, i += channels, o += 4)
            {
                bgra[o] = current[i + 2]; bgra[o + 1] = current[i + 1]; bgra[o + 2] = current[i]; bgra[o + 3] = channels == 4 ? current[i + 3] : (byte)0xFF;
            }
            (previous, current) = (current, previous);
        }
        return (bgra, width, height);
    }

    private static int Paeth(int a, int b, int c)
    {
        var p = a + b - c;
        int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }
}
