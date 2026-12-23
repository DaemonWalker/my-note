using System.Collections.Concurrent;
using System.Globalization;
using Avalonia;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace MyNote.Views.Converters;

public sealed class BoolBrushConverter : IValueConverter
{
    private static readonly ConcurrentDictionary<string, IBrush> Cache = new(StringComparer.OrdinalIgnoreCase);

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        bool flag = value is bool b && b;
        if (parameter is not string spec)
        {
            return new SolidColorBrush(Colors.Transparent);
        }

        string[] parts = spec.Split('|');
        if (parts.Length != 2)
        {
            return new SolidColorBrush(Colors.Transparent);
        }

        string token = (flag ? parts[1] : parts[0]).Trim();
        if (!token.StartsWith('#'))
        {
            if (Application.Current != null
                && Application.Current.TryGetResource(token, Application.Current.ActualThemeVariant, out object? resource)
                && resource is IBrush brush)
            {
                return brush;
            }

            return new SolidColorBrush(Colors.Transparent);
        }

        return Cache.GetOrAdd(token, h => new SolidColorBrush(Color.Parse(h)));
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
