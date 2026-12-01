using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using SpaceGuard.Core.Models;
using SpaceGuard.Core.Safety;

namespace SpaceGuard.UI.Converters;

public class BoolToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        bool b = value is bool flag && flag;
        if (Invert) b = !b;
        return b ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return Binding.DoNothing;
    }
}

public class ConfidenceToColorConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is ConfidenceLevel conf)
        {
            return conf switch
            {
                ConfidenceLevel.High => new SolidColorBrush(Color.FromRgb(46, 160, 67)),  // Green
                ConfidenceLevel.Medium => new SolidColorBrush(Color.FromRgb(210, 153, 34)), // Orange/Yellow
                ConfidenceLevel.Low => new SolidColorBrush(Color.FromRgb(139, 148, 158)), // Gray
                _ => new SolidColorBrush(Colors.Gray)
            };
        }
        return new SolidColorBrush(Colors.Gray);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return Binding.DoNothing;
    }
}

public class ComponentStatusToColorConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is ComponentStatus status)
        {
            return status switch
            {
                ComponentStatus.Removed or ComponentStatus.Stopped or ComponentStatus.Disabled => new SolidColorBrush(Color.FromRgb(46, 160, 67)),
                ComponentStatus.Failed => new SolidColorBrush(Color.FromRgb(248, 81, 73)),
                ComponentStatus.Skipped or ComponentStatus.NotVerified => new SolidColorBrush(Color.FromRgb(139, 148, 158)),
                _ => new SolidColorBrush(Color.FromRgb(88, 166, 255))
            };
        }
        return new SolidColorBrush(Colors.Gray);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return Binding.DoNothing;
    }
}

public class SafetyTierToBackgroundConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is SafetyTier tier)
        {
            return tier switch
            {
                SafetyTier.Safe => new SolidColorBrush(Color.FromRgb(27, 71, 33)),
                SafetyTier.Caution => new SolidColorBrush(Color.FromRgb(74, 52, 16)),
                SafetyTier.Protected => new SolidColorBrush(Color.FromRgb(45, 51, 59)),
                _ => new SolidColorBrush(Color.FromRgb(45, 51, 59))
            };
        }
        return new SolidColorBrush(Color.FromRgb(45, 51, 59));
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

public class SafetyTierToForegroundConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is SafetyTier tier)
        {
            return tier switch
            {
                SafetyTier.Safe => new SolidColorBrush(Color.FromRgb(63, 185, 80)),
                SafetyTier.Caution => new SolidColorBrush(Color.FromRgb(227, 179, 65)),
                SafetyTier.Protected => new SolidColorBrush(Color.FromRgb(139, 148, 158)),
                _ => new SolidColorBrush(Color.FromRgb(139, 148, 158))
            };
        }
        return new SolidColorBrush(Color.FromRgb(139, 148, 158));
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

public class StringNotEmptyToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value is string text && !string.IsNullOrWhiteSpace(text)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

public class PercentToGridLengthConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        double pct = value is double d ? d : 0;
        return new GridLength(Math.Max(0.5, pct), GridUnitType.Star);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}
