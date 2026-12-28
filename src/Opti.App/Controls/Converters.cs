using System.Collections;
using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace Opti.App.Controls;

public sealed class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is true ? Visibility.Collapsed : Visibility.Visible;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => value is Visibility.Collapsed;
}

/// <summary>Пустая строка или null — скрыть.</summary>
public sealed class StringToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is string s && !string.IsNullOrWhiteSpace(s) ? Visibility.Visible : Visibility.Collapsed;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>Пустая коллекция или null — скрыть.</summary>
public sealed class CountToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        bool any = value switch
        {
            int n => n > 0,
            ICollection c => c.Count > 0,
            IEnumerable e => e.Cast<object>().Any(),
            _ => false,
        };
        // ConverterParameter=invert — показать, когда пусто (пустые состояния)
        if (parameter as string == "invert") any = !any;
        return any ? Visibility.Visible : Visibility.Collapsed;
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>
/// Смысловой тон из ViewModel. Приложение хранит пары кистей и изменяет их цвет при
/// смене темы, поэтому уже связанные статусы не остаются в старой палитре.
/// </summary>
public sealed class ToneToBrushConverter : IValueConverter
{
    internal static object Resolve(object value, bool soft)
    {
        var key = (value as string) switch
        {
            "good" => "OptiToneGood",
            "bad" => "OptiToneBad",
            "warn" => "OptiToneWarn",
            "accent" => "OptiToneAccent",
            _ => "OptiToneNeutral",
        };
        key += soft ? "SoftBrush" : "Brush";
        if (Application.Current?.TryFindResource(key) is System.Windows.Media.Brush brush)
            return brush;
        // No app dictionary (e.g. designer): keep a native paired fallback, not an arbitrary tint.
        return soft ? SystemColors.WindowBrush : SystemColors.WindowTextBrush;
    }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => Resolve(value, false);
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>Спокойная подложка из той же актуальной семантической пары, без снимка с прозрачностью.</summary>
public sealed class ToneToSoftBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => ToneToBrushConverter.Resolve(value, true);
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}
