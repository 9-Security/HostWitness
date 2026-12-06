using System;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;
using WinDFIR.Core.Timeline;

namespace WinDFIR.UI.Views;

/// <summary>
/// Timeline colours. Series use the validated categorical palette in fixed slot order (blue, orange, aqua,
/// yellow, magenta, green, violet), assigned by group so a group keeps its colour whatever is filtered;
/// "Other" is neutral grey, not a slot. Detections and anomalies use the reserved status colours and are always
/// drawn with a marker shape and a label, never colour alone.
/// </summary>
public static class TimelinePalette
{
    private static readonly SolidColorBrush[] SeriesBrushes =
    {
        Freeze("#257de0"), // Execution
        Freeze("#f47230"), // Registry / persistence
        Freeze("#00b894"), // File
        Freeze("#f2a600"), // Network
        Freeze("#ee7fac"), // Browser
        Freeze("#008a17"), // Logon / security
        Freeze("#6a4ce2"), // System / app logs
        Freeze("#9e9e9e")  // Other
    };

    public static readonly SolidColorBrush Critical = Freeze("#dc3c3d");
    public static readonly SolidColorBrush Serious = Freeze("#f18a59");
    public static readonly SolidColorBrush Surface = Freeze("#ffffff");
    public static readonly SolidColorBrush InkPrimary = Freeze("#191919");
    public static readonly SolidColorBrush InkSecondary = Freeze("#666666");
    public static readonly SolidColorBrush Gridline = Freeze("#e7e7e7");
    public static readonly SolidColorBrush Baseline = Freeze("#c2c2c2");
    public static readonly SolidColorBrush Hover = Freeze("#f0f0f0");
    public static readonly SolidColorBrush OutsideSelection = Freeze("#b8ffffff");

    public static SolidColorBrush For(TimelineGroup group) => group switch
    {
        TimelineGroup.Detection => Critical,
        TimelineGroup.Anomaly => Serious,
        _ => SeriesBrushes[Math.Clamp((int)group, 0, SeriesBrushes.Length - 1)]
    };

    private static SolidColorBrush Freeze(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }
}

/// <summary>TimelineGroup → its brush (legend swatches, row spine dots, category chips).</summary>
public sealed class TimelineGroupBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is TimelineGroup group ? TimelinePalette.For(group) : TimelinePalette.For(TimelineGroup.Other);

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}
