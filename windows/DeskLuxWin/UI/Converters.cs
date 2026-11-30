using System.Globalization;
using System.Windows;
using System.Windows.Data;
using MediaBrush = System.Windows.Media.Brush;
using MediaBrushes = System.Windows.Media.Brushes;

namespace DeskLuxWin.UI;

public static class CornerProps
{
    public static readonly DependencyProperty RadiusProperty = DependencyProperty.RegisterAttached(
        "Radius", typeof(CornerRadius), typeof(CornerProps), new PropertyMetadata(new CornerRadius(8)));

    public static CornerRadius GetRadius(DependencyObject obj) => (CornerRadius)obj.GetValue(RadiusProperty);
    public static void SetRadius(DependencyObject obj, CornerRadius value) => obj.SetValue(RadiusProperty, value);
}

public sealed class BoolToBrushConverter : IValueConverter
{
    public MediaBrush TrueBrush { get; set; } = MediaBrushes.Gold;
    public MediaBrush FalseBrush { get; set; } = MediaBrushes.Transparent;

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? TrueBrush : FalseBrush;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        System.Windows.Data.Binding.DoNothing;
}

public sealed class TriStateToBrushConverter : IValueConverter
{
    public MediaBrush ZeroBrush { get; set; } = MediaBrushes.Gray;
    public MediaBrush OneBrush { get; set; } = MediaBrushes.LimeGreen;
    public MediaBrush TwoBrush { get; set; } = MediaBrushes.IndianRed;

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is int v ? (v == 1 ? OneBrush : v == 2 ? TwoBrush : ZeroBrush) : ZeroBrush;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        System.Windows.Data.Binding.DoNothing;
}

public sealed class IntEqualsToVisConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is int v && parameter != null && int.TryParse(parameter.ToString(), out int target))
            return v == target ? Visibility.Visible : Visibility.Collapsed;
        return Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        System.Windows.Data.Binding.DoNothing;
}

public sealed class IntEqualsToBrushConverter : IValueConverter
{
    public MediaBrush MatchBrush { get; set; } = MediaBrushes.DodgerBlue;
    public MediaBrush NormalBrush { get; set; } = MediaBrushes.Transparent;

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is int v && parameter != null && int.TryParse(parameter.ToString(), out int target))
            return v == target ? MatchBrush : NormalBrush;
        return NormalBrush;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        System.Windows.Data.Binding.DoNothing;
}
