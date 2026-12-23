using System.Globalization;
using Avalonia.Controls;
using Avalonia.Data.Converters;

namespace MyNote.Views.Converters;

public sealed class BoolGridLengthConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        bool collapsed = value is bool b && b;
        double expandedWidth = parameter switch
        {
            double d => d,
            string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) => parsed,
            _ => 292
        };
        return collapsed ? new GridLength(0) : new GridLength(expandedWidth);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
