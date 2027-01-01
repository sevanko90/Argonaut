using System;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace Argonaut.Shell.Tabs;

/// <summary>Turns <see cref="DocumentTabViewModel.IconKey"/> into the icon it names.</summary>
public sealed class TabIconConverter : IValueConverter
{
    public static TabIconConverter Instance { get; } = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is string key && Application.Current is { } app && app.TryGetResource(key, null, out var icon) ? icon as Geometry : null;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
