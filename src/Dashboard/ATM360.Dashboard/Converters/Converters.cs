using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace Atm360.Dashboard.Converters;

/// <summary>Maps a state or severity name to a brush from the theme. Colour is never the only signal: the name is always shown next to it.</summary>
public sealed class StatusBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var key = (value as string) switch
        {
            "InService" or "Connected" or "Healthy" or "Ok" or "Online" or "Resolved" or "Closed" or "Info" => "OkBrush",
            "Degraded" or "Silent" or "Low" or "Warning" or "Minor" or "Acknowledged" or "Suppressed" or "Maintenance" => "WarnBrush",
            "OutOfService" or "Disconnected" or "Critical" or "Empty" or "Full" or "Inoperative" or "Major" or "Open" or "HardwareError" => "BadBrush",
            _ => "NeutralBrush",
        };
        return Application.Current.TryFindResource(key) as Brush ?? Brushes.Gray;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class NullToCollapsedConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is null || (value is string s && s.Length == 0) ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class NullToVisibleConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is null ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class LocalTimeConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        DateTimeOffset d => d.ToLocalTime().ToString("dd MMM HH:mm:ss", culture),
        _ => string.Empty,
    };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class NumberOrDashConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is null ? "n/a" : string.Format(culture, "{0}", value);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
