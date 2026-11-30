// Decision 0019 (PiSharp Desktop): small XAML helpers: attached properties the styles read (corner radius, an icon glyph) and the
// converters the views use.
using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace PiSharp.Desktop.Controls;

/// <summary>Attached properties read by the styles in Themes/Styles.xaml.</summary>
public static class Ui
{
    public static readonly DependencyProperty CornerRadiusProperty = DependencyProperty.RegisterAttached(
        "CornerRadius", typeof(CornerRadius), typeof(Ui), new FrameworkPropertyMetadata(new CornerRadius(8)));

    public static CornerRadius GetCornerRadius(DependencyObject element) => (CornerRadius)element.GetValue(CornerRadiusProperty);
    public static void SetCornerRadius(DependencyObject element, CornerRadius value) => element.SetValue(CornerRadiusProperty, value);

    /// <summary>A Segoe Fluent Icons glyph shown before a button's content.</summary>
    public static readonly DependencyProperty GlyphProperty = DependencyProperty.RegisterAttached(
        "Glyph", typeof(string), typeof(Ui), new FrameworkPropertyMetadata(""));

    public static string GetGlyph(DependencyObject element) => (string)element.GetValue(GlyphProperty);
    public static void SetGlyph(DependencyObject element, string value) => element.SetValue(GlyphProperty, value);

    /// <summary>A placeholder shown in an empty text box.</summary>
    public static readonly DependencyProperty PlaceholderProperty = DependencyProperty.RegisterAttached(
        "Placeholder", typeof(string), typeof(Ui), new FrameworkPropertyMetadata(""));

    public static string GetPlaceholder(DependencyObject element) => (string)element.GetValue(PlaceholderProperty);
    public static void SetPlaceholder(DependencyObject element, string value) => element.SetValue(PlaceholderProperty, value);
}

/// <summary>Visible when the value is true (or, with parameter <c>not</c>, false).</summary>
public sealed class BoolVisibility : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var on = value is true;
        if (parameter as string == "not") on = !on;
        return on ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>A transcript image (a tool result's screenshot) as a frozen bitmap, decoded once per image and at most 960 pixels wide (a
/// decoded 1568-pixel screenshot is about 6 MB; a computer-use thread can hold dozens); null when the data isn't an image WPF can read.</summary>
public sealed class TranscriptImageConverter : IValueConverter
{
    private const int MaxWidth = 960;
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<PiSharp.Durable.Client.TranscriptImage, System.Windows.Media.ImageSource> Cache = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is PiSharp.Durable.Client.TranscriptImage image ? Decode(image) : null;

    /// <summary>The bitmap of <paramref name="image"/>, or null.</summary>
    public static System.Windows.Media.ImageSource? Decode(PiSharp.Durable.Client.TranscriptImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (Cache.TryGetValue(image, out var cached)) return cached;
        try
        {
            var bytes = System.Convert.FromBase64String(image.Data);
            // Read the width first so a small image isn't scaled up.
            var frame = System.Windows.Media.Imaging.BitmapFrame.Create(new System.IO.MemoryStream(bytes, writable: false),
                System.Windows.Media.Imaging.BitmapCreateOptions.DelayCreation, System.Windows.Media.Imaging.BitmapCacheOption.None);
            var bitmap = new System.Windows.Media.Imaging.BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
            if (frame.PixelWidth > MaxWidth) bitmap.DecodePixelWidth = MaxWidth;
            bitmap.StreamSource = new System.IO.MemoryStream(bytes, writable: false);
            bitmap.EndInit();
            bitmap.Freeze();
            Cache.AddOrUpdate(image, bitmap);
            return bitmap;
        }
        catch (Exception error) when (error is FormatException or NotSupportedException or System.IO.IOException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>Visible when the value is not null, not an empty string and not zero (or the reverse with <c>not</c>).</summary>
public sealed class PresentVisibility : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var present = value switch
        {
            null => false,
            string text => text.Length > 0,
            int number => number != 0,
            System.Collections.ICollection list => list.Count > 0,
            _ => true,
        };
        if (parameter as string == "not") present = !present;
        return present ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>True when the value's text equals the parameter.</summary>
public sealed class EqualsConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var equal = string.Equals(value?.ToString(), parameter?.ToString(), StringComparison.Ordinal);
        return targetType == typeof(Visibility) ? equal ? Visibility.Visible : Visibility.Collapsed : equal;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not true || parameter is null) return Binding.DoNothing;
        if (targetType == typeof(bool) || targetType == typeof(bool?)) return bool.Parse(parameter.ToString()!);
        return parameter;
    }
}

/// <summary><c>active</c> when the value's text equals the parameter, else null: the <c>NavLink</c> style's Tag.</summary>
public sealed class ActiveConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        string.Equals(value?.ToString(), parameter?.ToString(), StringComparison.Ordinal) ? "active" : null;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>Negates a bool.</summary>
public sealed class Not : IValueConverter
{
    public static Not Instance { get; } = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is not true;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => value is not true;
}

/// <summary>Visible when every value is true.</summary>
public sealed class AllTrueVisibility : IMultiValueConverter
{
    public static AllTrueVisibility Instance { get; } = new();

    public object Convert(object?[] values, Type targetType, object? parameter, CultureInfo culture) =>
        values.All(value => value is true) ? Visibility.Visible : Visibility.Collapsed;

    public object[] ConvertBack(object? value, Type[] targetTypes, object? parameter, CultureInfo culture) => [];
}

/// <summary>True when every value has the same text (a list item against the selected one).</summary>
public sealed class SameText : IMultiValueConverter
{
    public static SameText Instance { get; } = new();

    public object Convert(object?[] values, Type targetType, object? parameter, CultureInfo culture) =>
        values.Length > 1 && values.All(value => string.Equals(value?.ToString(), values[0]?.ToString(), StringComparison.Ordinal));

    public object[] ConvertBack(object? value, Type[] targetTypes, object? parameter, CultureInfo culture) => [];
}

/// <summary>A model's "$5 / $25" price.</summary>
public sealed class PriceConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is Services.DeskModel model ? ViewModels.ModelPicker.Price(model) : "";

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>A provider id or logo key to its logo geometry (see <see cref="ProviderLogo"/>).</summary>
public sealed class LogoConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => ProviderLogo.Get(value as string);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}
