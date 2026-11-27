using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using ColdTurkeyRemovalUtility.Core.Models;

namespace ColdTurkeyRemovalUtility.UI.Converters;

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
        throw new NotImplementedException();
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
        throw new NotImplementedException();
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
        throw new NotImplementedException();
    }
}
