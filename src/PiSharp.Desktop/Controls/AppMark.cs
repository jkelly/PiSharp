// Decision 0019 (PiSharp Desktop): the PiSharp mark (the mockups' assets/img/mark.svg: a violet pi and a sky-blue sharp) as WPF geometry,
// for the title bar, the welcome screen, the window icon and the tray icon.
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Path = System.Windows.Shapes.Path;

namespace PiSharp.Desktop.Controls;

/// <summary>The PiSharp mark, scaled to its size.</summary>
public sealed class AppMark : Viewbox
{
    private const string Pi = "M4 10c0-4 3-6 7-6h19v6h-5.5l-1 17c0 2 1 3 2.5 3 1 0 1.8-.4 2.5-1.2l2 2.4C29 34 27 35 24.5 35c-4.5 0-7-3-6.8-7.5l1-17.5h-6l-2 14c-.6 4.5-2.7 7.5-5.7 9.6l-3.4-3.4c2.4-1.7 3.6-3.8 4-6.8L7.2 10H6.8C5.6 10 5 10.8 5 12H4z";
    private const string Sharp = "M37 2l-2 13M44 2l-2 13M33.5 6.2h12M32.5 11h12";

    public AppMark()
    {
        Stretch = Stretch.Uniform;
        Child = Canvas();
    }

    private static Canvas Canvas()
    {
        var canvas = new Canvas { Width = 48, Height = 40 };
        canvas.Children.Add(new Path { Data = Geometry.Parse(Pi), Fill = new SolidColorBrush(Color.FromRgb(0x7C, 0x4D, 0xFF)) });
        canvas.Children.Add(new Path
        {
            Data = Geometry.Parse(Sharp),
            Stroke = new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8)),
            StrokeThickness = 2.6,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
        });
        return canvas;
    }

    /// <summary>The mark drawn on a square transparent bitmap of <paramref name="size"/> pixels.</summary>
    public static BitmapSource Render(int size)
    {
        var mark = new AppMark { Width = size, Height = size };
        mark.Measure(new Size(size, size));
        mark.Arrange(new Rect(0, 0, size, size));
        var bitmap = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(mark);
        bitmap.Freeze();
        return bitmap;
    }
}
