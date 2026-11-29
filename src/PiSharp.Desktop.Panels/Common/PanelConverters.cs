// Decision 0019 (P7): the value converters the panels' XAML uses.
using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace PiSharp.Desktop.Panels.Common;

/// <summary>The panels' converters.</summary>
public static class PanelConverters
{
    /// <summary>Null or empty text → Collapsed, anything else → Visible.</summary>
    public static IValueConverter NullToCollapsed { get; } = new Converter(value => value is null or "" ? Visibility.Collapsed : Visibility.Visible);

    /// <summary>0 → Visible, anything else → Collapsed (an empty-list note).</summary>
    public static IValueConverter ZeroToVisible { get; } = new Converter(value => value is 0 ? Visibility.Visible : Visibility.Collapsed);

    /// <summary>true → Visible, false → Collapsed.</summary>
    public static IValueConverter TrueToVisible { get; } = new Converter(value => value is true ? Visibility.Visible : Visibility.Collapsed);

    /// <summary>true → Collapsed, false → Visible.</summary>
    public static IValueConverter TrueToCollapsed { get; } = new Converter(value => value is true ? Visibility.Collapsed : Visibility.Visible);

    /// <summary>A time → "3 h ago", "2 d ago", or the date.</summary>
    public static IValueConverter Ago { get; } = new Converter(value => value is DateTimeOffset when ? AgoText(when, DateTimeOffset.Now) : "");

    /// <summary>How long ago <paramref name="when"/> was, relative to <paramref name="now"/>.</summary>
    public static string AgoText(DateTimeOffset when, DateTimeOffset now)
    {
        var span = now - when;
        if (span < TimeSpan.FromMinutes(1)) return "just now";
        if (span < TimeSpan.FromHours(1)) return $"{(int)span.TotalMinutes} min ago";
        if (span < TimeSpan.FromDays(1)) return $"{(int)span.TotalHours} h ago";
        if (span < TimeSpan.FromDays(30)) return $"{(int)span.TotalDays} d ago";
        return when.ToLocalTime().ToString("d MMM yyyy", CultureInfo.CurrentCulture);
    }

    private sealed class Converter(Func<object?, object> convert) : IValueConverter
    {
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => convert(value);

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
    }
}
