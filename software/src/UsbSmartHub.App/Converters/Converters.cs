using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using UsbSmartHub.App.ViewModels;

namespace UsbSmartHub.App.Converters;

/// <summary>Maps a channel state onto the colour that represents it.</summary>
public sealed class ChannelStateToBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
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

        return Application.Current.TryFindResource(key) as Brush ?? Brushes.Gray;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

/// <summary>true collapses, so a placeholder can sit behind real content.</summary>
public sealed class BoolToVisibilityConverter : IValueConverter
{
    /// <summary>Set to true to show on false instead.</summary>
    public bool Invert { get; set; }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var flag = value as bool? ?? false;
        if (Invert)
        {
            flag = !flag;
        }

        return flag ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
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

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not double width || double.IsNaN(width) || width <= 0)
        {
            return 1;
        }

        // Leave room for the scrollbar so the last column never clips.
        var usable = width - 20;
        var columns = (int)Math.Floor(usable / MinimumCardWidth);

        return Math.Clamp(columns, 1, MaximumColumns);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

/// <summary>
/// Turns a 0..1 fraction into a pixel width, given the track width passed as
/// the converter parameter or supplied by a multi binding.
/// </summary>
public sealed class FractionToWidthConverter : IMultiValueConverter
{
    public object Convert(object?[] values, Type targetType, object? parameter, CultureInfo culture)
    {
        if (values.Length < 2 ||
            values[0] is not double fraction ||
            values[1] is not double available ||
            double.IsNaN(available) || available <= 0)
        {
            return 0.0;
        }

        return Math.Clamp(fraction, 0.0, 1.0) * available;
    }

    public object[] ConvertBack(object? value, Type[] targetTypes, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
