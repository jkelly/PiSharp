// Decision 0021 (PiSharp Desktop computer use): the Windows side of IComputerOverlay. The banner is a small borderless window at the top
// centre of the primary screen: topmost, never activated, click-through (WS_EX_TRANSPARENT), out of Alt+Tab (WS_EX_TOOLWINDOW), and
// excluded from screen capture (WDA_EXCLUDEFROMCAPTURE), so agents never see it in their screenshots. The stop hotkey is a system-wide
// RegisterHotKey on a message-only window; WM_HOTKEY calls the stop action. The chord is parsed with the host's KeyChord.
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using PiSharp.Desktop.Computer;

namespace PiSharp.Desktop.Services;

/// <summary>The banner and the stop hotkey on Windows.</summary>
public sealed partial class ComputerOverlay : IComputerOverlay, IDisposable
{
    private const int HotkeyId = 0x5043; // "PC"
    private const int WmHotkey = 0x0312;
    private Window? banner;
    private TextBlock? bannerText;
    private HwndSource? messages;
    private Action? onStop;
    private bool registered;

    public void ShowBanner(string? text)
    {
        if (text is null)
        {
            banner?.Hide();
            return;
        }
        if (banner is null) Create();
        bannerText!.Text = text;
        if (!banner!.IsVisible) banner.Show();
        Place();
    }

    private void Create()
    {
        bannerText = new TextBlock { Foreground = Brushes.White, FontSize = 13, FontWeight = FontWeights.Medium, VerticalAlignment = VerticalAlignment.Center };
        var dot = new System.Windows.Shapes.Ellipse
        {
            Width = 9, Height = 9, Fill = new SolidColorBrush(Color.FromRgb(0xF0, 0x5A, 0x4F)), Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center,
        };
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(dot);
        row.Children.Add(bannerText);
        banner = new Window
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            Topmost = true,
            ShowInTaskbar = false,
            ShowActivated = false,
            Focusable = false,
            IsHitTestVisible = false,
            SizeToContent = SizeToContent.WidthAndHeight,
            ResizeMode = ResizeMode.NoResize,
            Title = "PiSharp computer use",
            Content = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(0xE6, 0x1F, 0x1F, 0x23)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x66, 0xF0, 0x5A, 0x4F)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(14, 7, 14, 7),
                Child = row,
            },
        };
        banner.SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(banner).Handle;
            var style = GetWindowLongPtr(handle, GwlExStyle);
            SetWindowLongPtr(handle, GwlExStyle, style | WsExTransparent | WsExToolWindow | WsExNoActivate | WsExLayered);
            _ = SetWindowDisplayAffinity(handle, WdaExcludeFromCapture);
        };
        banner.SizeChanged += (_, _) => Place();
    }

    private void Place()
    {
        if (banner is null) return;
        var area = SystemParameters.WorkArea;
        banner.Left = area.Left + (area.Width - banner.ActualWidth) / 2;
        banner.Top = area.Top + 10;
    }

    public string? SetStopHotkey(string? chord, Action onStop)
    {
        ArgumentNullException.ThrowIfNull(onStop);
        this.onStop = onStop;
        Unregister();
        if (string.IsNullOrWhiteSpace(chord)) return null;
        uint modifiers; uint key;
        try { (modifiers, key) = Hotkey(chord); }
        catch (ComputerException failure) { return failure.Message; }
        messages ??= Messages();
        if (RegisterHotKey(messages.Handle, HotkeyId, modifiers | ModNoRepeat, key) == 0)
            return $"{chord} is taken by another app; choose another stop hotkey in Settings › Tools & MCP › Computer use.";
        registered = true;
        return null;
    }

    /// <summary>RegisterHotKey's modifiers and key for <paramref name="chord"/>.</summary>
    /// <exception cref="ComputerException">Not a chord, or one without exactly one key.</exception>
    public static (uint Modifiers, uint Key) Hotkey(string chord)
    {
        var parsed = KeyChord.Parse(chord);
        if (parsed.Key is not { } key) throw new ComputerException("invalid", $"\"{chord}\" has no key besides the modifiers.");
        uint modifiers = 0;
        foreach (var modifier in parsed.Modifiers)
            modifiers |= modifier switch { KeyChord.Alt => 0x1u, KeyChord.Control => 0x2u, KeyChord.Shift => 0x4u, KeyChord.Windows => 0x8u, _ => 0u };
        if (modifiers == 0) throw new ComputerException("invalid", $"\"{chord}\" needs at least one of ctrl, alt, shift or win.");
        return (modifiers, key);
    }

    private HwndSource Messages()
    {
        var source = new HwndSource(new HwndSourceParameters("PiSharp computer-use hotkey") { ParentWindow = new IntPtr(-3), Width = 0, Height = 0, WindowStyle = 0 });
        source.AddHook((IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled) =>
        {
            if (message == WmHotkey && wParam.ToInt32() == HotkeyId)
            {
                handled = true;
                onStop?.Invoke();
            }
            return IntPtr.Zero;
        });
        return source;
    }

    private void Unregister()
    {
        if (registered && messages is not null) _ = UnregisterHotKey(messages.Handle, HotkeyId);
        registered = false;
    }

    public void Dispose()
    {
        Unregister();
        messages?.Dispose();
        banner?.Close();
    }

    private const int GwlExStyle = -20;
    private const nint WsExTransparent = 0x20, WsExToolWindow = 0x80, WsExLayered = 0x80000, WsExNoActivate = 0x08000000;
    private const uint WdaExcludeFromCapture = 0x11, ModNoRepeat = 0x4000;

    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static partial nint GetWindowLongPtr(nint hwnd, int index);
    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static partial nint SetWindowLongPtr(nint hwnd, int index, nint value);
    [LibraryImport("user32.dll")] private static partial int SetWindowDisplayAffinity(nint hwnd, uint affinity);
    [LibraryImport("user32.dll")] private static partial int RegisterHotKey(nint hwnd, int id, uint modifiers, uint key);
    [LibraryImport("user32.dll")] private static partial int UnregisterHotKey(nint hwnd, int id);
}
