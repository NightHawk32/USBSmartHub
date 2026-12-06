using System;
using System.Globalization;
using Avalonia;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Media;
using UsbSmartHub.Core;

namespace UsbSmartHub.App.Converters;

/// <summary>Maps a channel state onto the colour that represents it.</summary>
public sealed class ChannelStateToBrushConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var state = value as ChannelState? ?? ChannelState.Off;

        var key = state switch
        {
            ChannelState.Fault => "FaultBrush",
            ChannelState.CurrentLimit => "WarnBrush",
            ChannelState.SensorMissing => "WarnBrush",
            ChannelState.On => "LiveBrush",
            _ => "TextMutedBrush",
        };

        return Application.Current?.TryGetResource(key, Application.Current.ActualThemeVariant, out var brush) == true
            ? brush as IBrush
            : Brushes.Gray;
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        BindingOperations.DoNothing;
}

/// <summary>
/// Picks how many channel cards fit across the available width, so the grid
/// reflows instead of squeezing the readouts on a narrow window.
/// </summary>
public sealed class WidthToColumnsConverter : IValueConverter
{
    /// <summary>Narrowest a card may become before a column is dropped.</summary>
    public double MinimumCardWidth { get; set; } = 250;

    public int MaximumColumns { get; set; } = 4;

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not double width || double.IsNaN(width) || width <= 0)
        {
            return 1;
        }

        // Leave room for the padding and the scrollbar so the last column never clips.
        var usable = width - 28;
        var columns = (int)Math.Floor(usable / MinimumCardWidth);

        return Math.Clamp(columns, 1, MaximumColumns);
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        BindingOperations.DoNothing;
}

/// <summary>
/// Turns a 0..1 fraction into a horizontal scale, for the current bar. Scaling
/// a full width bar avoids measuring the track it sits in.
/// </summary>
public sealed class FractionToScaleConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var fraction = value is double d && !double.IsNaN(d) ? Math.Clamp(d, 0.0, 1.0) : 0.0;
        return new ScaleTransform(fraction, 1.0);
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        BindingOperations.DoNothing;
}
