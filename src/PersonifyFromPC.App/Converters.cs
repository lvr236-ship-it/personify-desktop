using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace PersonifyFromPC.App;

/// <summary>true → false (et inversement).</summary>
public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is not true;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => value is not true;
}

/// <summary>
/// Barres de signal : renvoie l'opacité de la barre n° <c>parameter</c> selon le nombre de barres actives.
/// </summary>
public sealed class SignalBarConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var bars = value is int b ? b : 0;
        var index = int.TryParse(parameter as string, out var i) ? i : 1;
        return bars >= index ? 1.0 : 0.18;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        DependencyProperty.UnsetValue;
}
