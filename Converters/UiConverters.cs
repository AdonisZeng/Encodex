using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using Encodex.Models;

namespace Encodex.Converters;

public sealed class InverseBooleanConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is bool b && !b;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => value is bool b && !b;
}

public sealed class InverseBooleanToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => value is Visibility visibility && visibility != Visibility.Visible;
}

/// <summary>Shows the element when an integer source (e.g. SelectedTabIndex) equals
/// ConverterParameter.</summary>
public sealed class IntToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is int index && int.TryParse(parameter?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var expected))
            return index == expected ? Visibility.Visible : Visibility.Collapsed;
        return Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>Theme-aware semantic badge colors for statuses and report categories.
/// Takes (statusOrKind, IsLightTheme) and returns a cached frozen brush; ConverterParameter
/// selects "Bg" or "Fg". Purely static palettes keep text contrast high on tinted fills.</summary>
public sealed class SemanticBrushConverter : IMultiValueConverter
{
    public static readonly SemanticBrushConverter Instance = new();

    private sealed record Palette(string Background, string Foreground);

    private static readonly Dictionary<string, Palette> LightPalettes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Pending"] = new("#EEF0F2", "#4B5563"),
        ["Success"] = new("#E3F3E8", "#137333"),
        ["Skipped"] = new("#EFEFF1", "#5F6368"),
        ["Failed"] = new("#FCE8E6", "#C42B1C"),
        ["Copied"] = new("#E5F1FB", "#0067C0"),
        ["Cancelled"] = new("#FFF4CE", "#8A5A00"),
        ["Info"] = new("#E5F1FB", "#0067C0"),
        ["Warning"] = new("#FFF4CE", "#8A5A00"),
        ["Neutral"] = new("#EEF0F2", "#4B5563")
    };

    private static readonly Dictionary<string, Palette> DarkPalettes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Pending"] = new("#2D2D2D", "#C8C8C8"),
        ["Success"] = new("#173829", "#6CCB5F"),
        ["Skipped"] = new("#2A2A2A", "#A6A6A6"),
        ["Failed"] = new("#452326", "#FF99A4"),
        ["Copied"] = new("#16324D", "#73C2FF"),
        ["Cancelled"] = new("#423316", "#F8D266"),
        ["Info"] = new("#16324D", "#73C2FF"),
        ["Warning"] = new("#423316", "#F8D266"),
        ["Neutral"] = new("#2D2D2D", "#C8C8C8")
    };

    private static readonly Dictionary<string, Brush> Cache = new(StringComparer.OrdinalIgnoreCase);

    static SemanticBrushConverter()
    {
        foreach (var pair in LightPalettes)
        {
            Cache["light:" + pair.Key + ":bg"] = Freeze(pair.Value.Background);
            Cache["light:" + pair.Key + ":fg"] = Freeze(pair.Value.Foreground);
        }
        foreach (var pair in DarkPalettes)
        {
            Cache["dark:" + pair.Key + ":bg"] = Freeze(pair.Value.Background);
            Cache["dark:" + pair.Key + ":fg"] = Freeze(pair.Value.Foreground);
        }
    }

    private static Brush Freeze(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)!);
        brush.Freeze();
        return brush;
    }

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        string key = "Neutral";
        if (values.Length > 0)
        {
            if (values[0] is ConversionStatus status)
                key = status.ToString();
            else if (values[0] is string s && !string.IsNullOrWhiteSpace(s))
                key = s;
        }

        bool isLight = values.Length > 1 && values[1] is true;
        bool background = string.Equals(parameter?.ToString(), "Bg", StringComparison.OrdinalIgnoreCase);
        string cacheKey = $"{(isLight ? "light" : "dark")}:{key}:{(background ? "bg" : "fg")}";
        return Cache.TryGetValue(cacheKey, out var brush) ? brush : Cache["dark:Neutral:fg"];
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
