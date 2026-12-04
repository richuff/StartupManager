using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace StartupManager.Gui;

/// <summary>Enabled -> "已启用" / "已禁用"</summary>
public class BoolTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is bool b && b ? "已启用" : "已禁用";
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>Enabled -> Fluent semantic foreground brush for status badge.</summary>
public class BoolBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush EnabledBrush = Freeze(Color.FromRgb(0x0F, 0x7B, 0x0F));
    private static readonly SolidColorBrush DisabledBrush = Freeze(Color.FromRgb(0x5D, 0x5D, 0x5D));

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var enabled = value is bool b && b;
        var key = enabled ? "SuccessFillBrush" : "TextSecondaryBrush";
        return Application.Current?.TryFindResource(key) as Brush ?? (enabled ? EnabledBrush : DisabledBrush);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();

    private static SolidColorBrush Freeze(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
}

/// <summary>Enabled -> Fluent semantic soft pill background brush for status badge.</summary>
public class BoolBgBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush EnabledBg = Freeze(Color.FromRgb(0xDF, 0xF6, 0xDD));
    private static readonly SolidColorBrush DisabledBg = Freeze(Color.FromRgb(0xF0, 0xF0, 0xF0));

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var enabled = value is bool b && b;
        var key = enabled ? "SuccessBgBrush" : "ControlFillTertiaryBrush";
        return Application.Current?.TryFindResource(key) as Brush ?? (enabled ? EnabledBg : DisabledBg);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();

    private static SolidColorBrush Freeze(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
}

/// <summary>Negates a bool (used to disable a button while a queue or refresh is running).</summary>
public class InverseBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is not bool b || !b;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => value is not bool b || !b;
}

/// <summary>bool -> Visible / Collapsed.</summary>
public class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is bool b && b ? Visibility.Visible : Visibility.Collapsed;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>bool -> Collapsed / Visible.</summary>
public class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is bool b && b ? Visibility.Collapsed : Visibility.Visible;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>Non-empty string -> Visible / Collapsed.</summary>
public class NonEmptyToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => string.IsNullOrWhiteSpace(value as string)
            ? Visibility.Collapsed
            : Visibility.Visible;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>Non-null object -> true, null -> false (for disabling buttons when no item is selected).</summary>
public class NullToBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is not null;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>Non-null object -> Visible, null -> Collapsed.</summary>
public class NullToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is not null ? Visibility.Visible : Visibility.Collapsed;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
