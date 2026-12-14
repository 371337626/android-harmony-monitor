using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using AdbMonitor.Core.Models;
using AdbMonitor.Core.Adb;

namespace AdbMonitor.App;

/// <summary>StatusLevel → 语义色。</summary>
public sealed class LevelToBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var level = value is StatusLevel l ? l : StatusLevel.Unknown;
        var app = Application.Current;
        return level switch
        {
            StatusLevel.Normal => app.FindResource("LevelNormalBrush"),
            StatusLevel.Warning => app.FindResource("LevelWarningBrush"),
            StatusLevel.Critical => app.FindResource("LevelCriticalBrush"),
            StatusLevel.Offline => app.FindResource("LevelOfflineBrush"),
            _ => app.FindResource("LevelUnknownBrush"),
        };
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>可空 StatusLevel → 文本色：没有等级概念的行用主文本色，有等级时按等级着色。</summary>
public sealed class NullableLevelToBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is StatusLevel l
            ? new LevelToBrushConverter().Convert(l, targetType, parameter, culture)
            : Application.Current.FindResource("TextPrimaryBrush");

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>StatusLevel → 浅色底/深色字的徽标背景（soft 色）。</summary>
public sealed class LevelToSoftBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var level = value is StatusLevel l ? l : StatusLevel.Unknown;
        var app = Application.Current;
        return level switch
        {
            StatusLevel.Normal => app.FindResource("GreenSoftBrush"),
            StatusLevel.Warning => app.FindResource("AmberSoftBrush"),
            StatusLevel.Critical => app.FindResource("RedSoftBrush"),
            _ => app.FindResource("Surface3Brush"),
        };
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>数值 → 温度刻度位置百分比（0~120°C 线性映射，输出 "0%~100%"）。</summary>
public sealed class TempPositionConverter : IValueConverter
{
    public const double TempMin = 0, TempMax = 120;

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not double v || double.IsNaN(v) || v <= TempMin) return "0%";
        if (v >= TempMax) return "100%";
        return ((v - TempMin) / (TempMax - TempMin) * 100.0).ToString("0.00", CultureInfo.InvariantCulture) + "%";
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>bool → Visibility。</summary>
public sealed class BoolToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var b = value is bool v && v;
        if (Invert) b = !b;
        return b ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is Visibility v && v == Visibility.Visible;
}

/// <summary>ADB 状态点颜色：ok=绿 error=红 unknown=灰。</summary>
public sealed class AdbDotBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var app = Application.Current;
        return (value as string) switch
        {
            "ok" => app.FindResource("GreenBrush"),
            "error" => app.FindResource("RedBrush"),
            _ => app.FindResource("MutedBrush"),
        };
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>监控页状态 → 可见性。参数：Empty/Loading/Error/Normal。</summary>
public sealed class MonitorStateToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var state = value is MonitorUiState s ? s : MonitorUiState.Normal;
        var target = (parameter as string) switch
        {
            "Empty" => MonitorUiState.Empty,
            "Loading" => MonitorUiState.Loading,
            "Error" => MonitorUiState.Error,
            _ => MonitorUiState.Normal,
        };
        return state == target ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>映射 MonitorUiState 枚举以便转换器使用。</summary>
public enum MonitorUiState { Normal, Empty, Loading, Error }
