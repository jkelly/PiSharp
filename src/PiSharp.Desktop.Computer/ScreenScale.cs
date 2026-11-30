// Decision 0021: the model sees a screenshot that may be smaller than the screen area it shows; its coordinates are in that screenshot's
// pixels. ScreenScale maps them to physical screen pixels and back. A point outside the screenshot is refused rather than clamped, so a
// misread coordinate never lands somewhere the model did not look.
namespace PiSharp.Desktop.Computer;

/// <summary>The mapping between a screenshot (<paramref name="Width"/> by <paramref name="Height"/> pixels) and the screen
/// <paramref name="Area"/> it shows.</summary>
public sealed record ScreenScale(ScreenRect Area, int Width, int Height)
{
    /// <summary>The scale of <paramref name="image"/>.</summary>
    public static ScreenScale Of(ScreenImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        return new(image.Area, image.Width, image.Height);
    }

    /// <summary>Screen pixels per screenshot pixel (1 when the screenshot was not scaled down).</summary>
    public double Factor => Width <= 0 ? 1 : (double)Area.Width / Width;

    /// <summary>The screen point of screenshot point (<paramref name="x"/>, <paramref name="y"/>).</summary>
    /// <exception cref="ComputerException"><c>invalid</c>: the point is outside the screenshot.</exception>
    public (int X, int Y) ToScreen(double x, double y)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y) || x < 0 || y < 0 || x >= Width || y >= Height)
            throw new ComputerException("invalid", $"({Format(x)}, {Format(y)}) is outside the last screenshot, which is {Width} by {Height} pixels.");
        var screenX = Area.X + (int)Math.Floor((x + 0.5) * Area.Width / Width);
        var screenY = Area.Y + (int)Math.Floor((y + 0.5) * Area.Height / Height);
        return (Math.Min(screenX, Area.Right - 1), Math.Min(screenY, Area.Bottom - 1));
    }

    /// <summary>The screenshot point of screen point (<paramref name="x"/>, <paramref name="y"/>), or null when it is outside the area.</summary>
    public (int X, int Y)? FromScreen(int x, int y)
    {
        if (!Area.Contains(x, y)) return null;
        return ((int)((long)(x - Area.X) * Width / Area.Width), (int)((long)(y - Area.Y) * Height / Area.Height));
    }

    /// <summary>The screenshot rectangle of screen rectangle <paramref name="rect"/>, clipped to the area, or null when they don't meet.</summary>
    public ScreenRect? FromScreen(ScreenRect rect)
    {
        var left = Math.Max(rect.X, Area.X); var top = Math.Max(rect.Y, Area.Y);
        var right = Math.Min(rect.Right, Area.Right); var bottom = Math.Min(rect.Bottom, Area.Bottom);
        if (right <= left || bottom <= top) return null;
        var x = (int)((long)(left - Area.X) * Width / Area.Width); var y = (int)((long)(top - Area.Y) * Height / Area.Height);
        var r = (int)Math.Ceiling((double)(right - Area.X) * Width / Area.Width); var b = (int)Math.Ceiling((double)(bottom - Area.Y) * Height / Area.Height);
        return new ScreenRect(x, y, Math.Max(1, r - x), Math.Max(1, b - y));
    }

    private static string Format(double value) => value.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
}
