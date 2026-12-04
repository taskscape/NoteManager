using System.Globalization;
using Avalonia.Data.Converters;

namespace NoteManager.Desktop;

public sealed class InverseBooleanConverter : IValueConverter
{
    public object Convert(
        object? value,
        Type targetType,
        object? parameter,
        CultureInfo culture)
        => value is not true;

    public object ConvertBack(
        object? value,
        Type targetType,
        object? parameter,
        CultureInfo culture)
        => value is not true;
}

/// <summary>Shows a navigation count such as "(1,204)" as a bare badge number.</summary>
public sealed class CountBadgeConverter : IValueConverter
{
    public object? Convert(
        object? value,
        Type targetType,
        object? parameter,
        CultureInfo culture)
        => value is string text ? text.Trim().TrimStart('(').TrimEnd(')') : value;

    public object? ConvertBack(
        object? value,
        Type targetType,
        object? parameter,
        CultureInfo culture)
        => throw new NotSupportedException();
}
