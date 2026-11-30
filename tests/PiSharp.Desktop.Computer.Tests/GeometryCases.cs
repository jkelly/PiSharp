using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using PiSharp.Desktop.Computer;

// ScreenScale, capture sizes, absolute mouse coordinates, full-screen detection and the INPUT layout.
internal static partial class Program
{
    private static IEnumerable<(string, Func<Task>)> GeometryCases()
    {
        yield return Case("rect.contains", () =>
        {
            var rect = new ScreenRect(-10, -5, 20, 10);
            Check(rect.Contains(-10, -5), "top-left is inside");
            Check(rect.Contains(9, 4), "bottom-right pixel is inside");
            Check(!rect.Contains(10, 4) && !rect.Contains(9, 5), "right and bottom edges are outside");
            Equal(10, rect.Right, "right"); Equal(5, rect.Bottom, "bottom");
        });
        yield return Case("scale.identity", () =>
        {
            var scale = new ScreenScale(new ScreenRect(0, 0, 1920, 1080), 1920, 1080);
            Equal(1.0, scale.Factor, "factor");
            foreach (var (x, y) in new[] { (0, 0), (10, 20), (1919, 1079), (960, 540) })
            {
                Equal((x, y), scale.ToScreen(x, y), $"to screen ({x}, {y})");
                Equal<(int, int)?>((x, y), scale.FromScreen(x, y), $"from screen ({x}, {y})");
            }
        });
        yield return Case("scale.half", () =>
        {
            var scale = new ScreenScale(new ScreenRect(0, 0, 3840, 2160), 1920, 1080);
            Equal(2.0, scale.Factor, "factor");
            Equal((1, 1), scale.ToScreen(0, 0), "the first pixel lands mid-block");
            Equal((3839, 2159), scale.ToScreen(1919, 1079), "the last pixel");
            RoundTrips(scale);
        });
        yield return Case("scale.negative-origin", () =>
        {
            var area = new ScreenRect(-2560, -200, 2560, 1440);
            var scale = new ScreenScale(area, 1280, 720);
            Equal((-2559, -199), scale.ToScreen(0, 0), "top-left");
            Equal((-1, 1239), scale.ToScreen(1279, 719), "bottom-right");
            Equal<(int, int)?>((0, 0), scale.FromScreen(-2560, -200), "from the area's corner");
            Equal<(int, int)?>((1279, 719), scale.FromScreen(-1, 1239), "from the last pixel");
            Equal<(int, int)?>(null, scale.FromScreen(0, 0), "a point right of the area");
            Equal<(int, int)?>(null, scale.FromScreen(-2561, 0), "a point left of the area");
            RoundTrips(scale);
            // A monitor that is 1.5x larger than its screenshot (fractional factor).
            RoundTrips(new ScreenScale(new ScreenRect(-1920, -1080, 1920, 1080), 1280, 720));
        });
        yield return Case("scale.refuses-outside", () =>
        {
            var scale = new ScreenScale(new ScreenRect(-100, -100, 200, 100), 100, 50);
            Throws("invalid", () => scale.ToScreen(-1, 0), "negative x");
            Throws("invalid", () => scale.ToScreen(0, -0.5), "negative y");
            Throws("invalid", () => scale.ToScreen(100, 0), "x at the width");
            Throws("invalid", () => scale.ToScreen(0, 50), "y at the height");
            Throws("invalid", () => scale.ToScreen(double.NaN, 0), "NaN");
            Throws("invalid", () => scale.ToScreen(0, double.PositiveInfinity), "infinity");
            Equal((99, -1), scale.ToScreen(99.99, 49.99), "the far edge stays inside");
        });
        yield return Case("scale.rect", () =>
        {
            var scale = new ScreenScale(new ScreenRect(-1000, 0, 2000, 1000), 1000, 500);
            Equal<ScreenRect?>(new ScreenRect(0, 0, 1000, 500), scale.FromScreen(new ScreenRect(-5000, -5000, 10000, 10000)), "clipped to the area");
            Equal<ScreenRect?>(new ScreenRect(500, 0, 5, 5), scale.FromScreen(new ScreenRect(0, 0, 10, 10)), "a window at the origin");
            Equal<ScreenRect?>(new ScreenRect(0, 0, 1, 1), scale.FromScreen(new ScreenRect(-1000, 0, 1, 1)), "at least one pixel");
            Equal<ScreenRect?>(null, scale.FromScreen(new ScreenRect(1000, 0, 10, 10)), "beside the area");
        });
        yield return Case("scale.of-image", () =>
        {
            var scale = ScreenScale.Of(new ScreenImage([], new ScreenRect(5, 6, 300, 200), 150, 100));
            Equal(new ScreenScale(new ScreenRect(5, 6, 300, 200), 150, 100), scale, "scale");
            Equal(2.0, scale.Factor, "factor");
        });
        yield return Case("size.output", () =>
        {
            Equal((1568, 882), DesktopGeometry.OutputSize(1920, 1080, 1568), "landscape scaled down");
            Equal((882, 1568), DesktopGeometry.OutputSize(1080, 1920, 1568), "portrait scaled down");
            Equal((1000, 500), DesktopGeometry.OutputSize(1000, 500, 2000), "never scaled up");
            Equal((1568, 1568), DesktopGeometry.OutputSize(1568, 1568, 1568), "exactly at the limit");
            Equal((1280, 720), DesktopGeometry.OutputSize(3840, 2160, 1280), "4K to 1280");
            Equal((100, 1), DesktopGeometry.OutputSize(10000, 1, 100), "a sliver keeps one pixel");
            Equal((1, 100), DesktopGeometry.OutputSize(3, 10000, 100), "a tall sliver keeps one pixel");
            Equal((1, 1), DesktopGeometry.OutputSize(5000, 4000, 1), "a one-pixel limit");
            Throws("invalid", () => DesktopGeometry.OutputSize(0, 10, 100), "zero width");
            Throws("invalid", () => DesktopGeometry.OutputSize(10, -1, 100), "negative height");
            Throws("invalid", () => DesktopGeometry.OutputSize(10, 10, 0), "zero limit");
        });
        yield return Case("mouse.normalize-exact", () =>
        {
            ScreenRect[] desks =
            [
                new(0, 0, 1920, 1080), new(-1920, 0, 3840, 1080), new(-2560, -200, 5120, 1440), new(0, 0, 7680, 4320),
                new(-1280, -1024, 3200, 2104), new(0, 0, 1366, 768), new(0, 0, 2, 2),
            ];
            foreach (var desk in desks)
            {
                var previous = -1;
                for (var x = desk.X; x < desk.Right; x++)
                {
                    var (nx, _) = DesktopGeometry.NormalizeAbsolute(x, desk.Y, desk);
                    Check(nx is >= 0 and <= 65535, $"{desk}: {x} maps to {nx}, outside 0..65535");
                    Check(nx > previous, $"{desk}: {x} does not map past {x - 1}");
                    Equal(x, DesktopGeometry.Denormalize(nx, desk.X, desk.Width), $"{desk}: x {x} round trip");
                    previous = nx;
                }
                for (var y = desk.Y; y < desk.Bottom; y++)
                {
                    var (_, ny) = DesktopGeometry.NormalizeAbsolute(desk.X, y, desk);
                    Equal(y, DesktopGeometry.Denormalize(ny, desk.Y, desk.Height), $"{desk}: y {y} round trip");
                }
                // The corners: just inside 0 and 65535, by at most one pixel's span.
                var (left, top) = DesktopGeometry.NormalizeAbsolute(desk.X, desk.Y, desk);
                var (right, bottom) = DesktopGeometry.NormalizeAbsolute(desk.Right - 1, desk.Bottom - 1, desk);
                Check(left < 65536 / desk.Width && top < 65536 / desk.Height, $"{desk}: top-left maps to ({left}, {top})");
                Check(right > 65535 - 65536 / desk.Width && bottom > 65535 - 65536 / desk.Height, $"{desk}: bottom-right maps to ({right}, {bottom})");
                Equal((desk.X, desk.Y), (DesktopGeometry.Denormalize(left, desk.X, desk.Width), DesktopGeometry.Denormalize(top, desk.Y, desk.Height)), $"{desk}: top-left corner");
                Equal((desk.Right - 1, desk.Bottom - 1), (DesktopGeometry.Denormalize(right, desk.X, desk.Width), DesktopGeometry.Denormalize(bottom, desk.Y, desk.Height)), $"{desk}: bottom-right corner");
            }
            Equal((0, 0), DesktopGeometry.NormalizeAbsolute(0, 0, new ScreenRect(0, 0, 1, 1)), "a one-pixel desk");
            var main = new ScreenRect(0, 0, 1920, 1080);
            Equal(DesktopGeometry.NormalizeAbsolute(0, 0, main), DesktopGeometry.NormalizeAbsolute(-50, -50, main), "off the desk clamps to the corner");
        });
        yield return Case("window.full-screen", () =>
        {
            var monitor = new ScreenRect(0, 0, 1920, 1080);
            Check(DesktopGeometry.IsFullScreen(monitor, monitor, hasCaption: false), "borderless, exactly the monitor");
            Check(DesktopGeometry.IsFullScreen(monitor, monitor, hasCaption: true), "captioned but exactly the monitor");
            Check(DesktopGeometry.IsFullScreen(new ScreenRect(-1, -1, 1922, 1082), monitor, hasCaption: false), "borderless, overhanging");
            Check(!DesktopGeometry.IsFullScreen(new ScreenRect(-8, -8, 1936, 1096), monitor, hasCaption: true), "maximized with a caption");
            Check(!DesktopGeometry.IsFullScreen(new ScreenRect(0, 0, 1920, 1040), monitor, hasCaption: false), "the work area only");
            Check(!DesktopGeometry.IsFullScreen(new ScreenRect(100, 100, 800, 600), monitor, hasCaption: false), "a normal window");
            var left = new ScreenRect(-2560, -360, 2560, 1440);
            Check(DesktopGeometry.IsFullScreen(left, left, hasCaption: false), "on a monitor left of the primary");
            Check(!DesktopGeometry.IsFullScreen(left, monitor, hasCaption: false), "measured against another monitor");
            Check(!DesktopGeometry.IsFullScreen(monitor, default, hasCaption: false), "no monitor");
        });
        yield return Case("native.input-layout", () =>
        {
            if (!OperatingSystem.IsWindows()) return;
            var x64 = IntPtr.Size == 8;
            Equal(x64 ? 40 : 28, Unsafe.SizeOf<Native.INPUT>(), "sizeof(INPUT)");
            Equal(x64 ? 32 : 24, Unsafe.SizeOf<Native.MOUSEINPUT>(), "sizeof(MOUSEINPUT)");
            Equal(x64 ? 24 : 16, Unsafe.SizeOf<Native.KEYBDINPUT>(), "sizeof(KEYBDINPUT)");
            Equal(x64 ? 8 : 4, (int)Marshal.OffsetOf<Native.INPUT>("u"), "the union's offset");
            Equal(8, Unsafe.SizeOf<Native.LASTINPUTINFO>(), "sizeof(LASTINPUTINFO)");
            Equal(40, Unsafe.SizeOf<Native.MONITORINFO>(), "sizeof(MONITORINFO)");
            Equal(40, Unsafe.SizeOf<Native.BITMAPINFOHEADER>(), "sizeof(BITMAPINFOHEADER)");
        });
    }

    // Every screenshot pixel maps to a screen pixel inside the area and back to itself.
    private static void RoundTrips(ScreenScale scale)
    {
        for (var y = 0; y < scale.Height; y += 7)
            for (var x = 0; x < scale.Width; x += 3)
            {
                var (sx, sy) = scale.ToScreen(x, y);
                Check(scale.Area.Contains(sx, sy), $"({x}, {y}) maps to ({sx}, {sy}), outside {scale.Area}");
                Equal<(int, int)?>((x, y), scale.FromScreen(sx, sy), $"round trip of ({x}, {y})");
            }
        var last = scale.ToScreen(scale.Width - 1, scale.Height - 1);
        Equal<(int, int)?>((scale.Width - 1, scale.Height - 1), scale.FromScreen(last.X, last.Y), "round trip of the last pixel");
    }
}
