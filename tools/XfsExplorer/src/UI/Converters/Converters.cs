using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;
using Atm360.XfsExplorer.Core;

namespace Atm360.XfsExplorer.UI.Converters;

/// <summary>Green healthy, Amber warning, Red error, Gray unknown.</summary>
public sealed class HealthBrushConverter : IValueConverter
{
    public static readonly Brush Green = Frozen("#2E7D32");
    public static readonly Brush Amber = Frozen("#B26A00");
    public static readonly Brush Red = Frozen("#C62828");
    public static readonly Brush Gray = Frozen("#78909C");

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        HealthColor.Green => Green,
        HealthColor.Amber => Amber,
        HealthColor.Red => Red,
        ConnectionState s => StateColors.For(s) switch { HealthColor.Green => Green, HealthColor.Amber => Amber, HealthColor.Red => Red, _ => Gray },
        Severity.Error => Red,
        Severity.Warning => Amber,
        _ => Gray,
    };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();

    private static Brush Frozen(string hex)
    {
        var b = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        b.Freeze();
        return b;
    }
}

public sealed class LocalTimeConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is DateTimeOffset t ? t.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture) : string.Empty;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
