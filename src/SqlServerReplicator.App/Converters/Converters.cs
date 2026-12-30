using System.Collections;
using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace SqlServerReplicator.App.Converters;

/// <summary>true → Collapsed, false → Visible.</summary>
public sealed class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is Visibility.Collapsed;
}

public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is not true;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => value is not true;
}

/// <summary>null, empty strings and empty collections → Collapsed. Pass "invert" to reverse.</summary>
public sealed class EmptyToCollapsedConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var empty = value switch
        {
            null => true,
            string s => string.IsNullOrWhiteSpace(s),
            int i => i == 0,
            ICollection c => c.Count == 0,
            IEnumerable e => !e.Cast<object>().Any(),
            _ => false,
        };

        if (parameter is "invert")
        {
            empty = !empty;
        }

        return empty ? Visibility.Collapsed : Visibility.Visible;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>Binds radio buttons to an enum: IsChecked="{Binding Mode, Converter={StaticResource EnumEquals}, ConverterParameter=Push}".</summary>
public sealed class EnumEqualsConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is not null && parameter is not null && string.Equals(value.ToString(), parameter.ToString(), StringComparison.Ordinal);

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is true && parameter is not null)
        {
            var enumType = Nullable.GetUnderlyingType(targetType) ?? targetType;
            return Enum.Parse(enumType, parameter.ToString()!);
        }

        return Binding.DoNothing;
    }
}

/// <summary>Formats a UTC or local DateTime/DateTimeOffset as a friendly relative time ("2 min ago").</summary>
public sealed class RelativeTimeConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        DateTime? local = value switch
        {
            DateTimeOffset dto when dto != DateTimeOffset.MinValue => dto.LocalDateTime,
            DateTime dt => dt.Kind == DateTimeKind.Utc ? dt.ToLocalTime() : dt,
            _ => null,
        };

        if (local is null)
        {
            return parameter as string ?? "never";
        }

        var span = DateTime.Now - local.Value;
        return span.TotalSeconds switch
        {
            < -60 => local.Value.ToString("g", culture), // Up to a minute ahead is only a server's clock that isn't quite in step.
            < 45 => "just now",
            < 90 => "1 min ago",
            < 3600 => $"{(int)span.TotalMinutes} min ago",
            < 7200 => "1 hour ago",
            < 86400 => $"{(int)span.TotalHours} hours ago",
            _ => local.Value.ToString("g", culture),
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>A health level as a pill with its usual word, so both kinds of pill share one template.</summary>
public sealed class HealthBadgeConverter : IValueConverter
{
    public object? Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is HealthLevel level ? new HealthBadge(level, level.Describe()) : null;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class LatencyConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        MonitorText.FormatLatency(value as int?);

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}
