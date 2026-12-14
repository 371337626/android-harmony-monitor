using System;
using System.Collections.Generic;

namespace AdbMonitor.Core.Models;

/// <summary>单核 CPU 使用信息。</summary>
public sealed record CpuCore(int Core, double Usage, int? Frequency = null);

/// <summary>内存信息。</summary>
public sealed record MemoryInfo(double TotalMb, double AvailableMb, double FreeMb, double UsagePercent);

/// <summary>温度信息（卡片标准槽位）。</summary>
public sealed class TemperatureInfo
{
    public double? CpuL { get; set; }
    public double? CpuM { get; set; }
    /// <summary>大核簇（多台设备实测有 cpub_thermal_zone，早先没有槽位，只能埋在 Zone 长列表里）。</summary>
    public double? CpuB { get; set; }
    public double? Gpu { get; set; }
    public double? Ddr { get; set; }
    public double? Battery { get; set; }
    public double? Skin { get; set; }
    /// <summary>射频/音频功放。实测 rf-pa1-therm-usr 101.3°C，是这批板子里最烫的传感器。</summary>
    public double? Pa { get; set; }
    public double? Camera { get; set; }
    public double? Emmc { get; set; }
    public double? Wlan { get; set; }
}

/// <summary>thermal zone 原始记录。</summary>
public sealed record ThermalZone(int Zone, string Type, double? TempC, bool Mapped = false);

/// <summary>电池摘要信息。</summary>
public sealed record BatteryInfo(int? Level, double? TemperatureC);

/// <summary>屏幕摘要信息。</summary>
public sealed record ScreenInfo(int? Width, int? Height, double? RefreshRate, bool? Awake);

/// <summary>单台设备一次实时采样结果。</summary>
public sealed class DeviceMetrics
{
    public required string Timestamp { get; init; }
    public required string Serial { get; init; }
    public double? CpuUsage { get; init; }
    public List<CpuCore> CpuCores { get; init; } = new();
    public MemoryInfo? Memory { get; init; }
    public TemperatureInfo Temperature { get; init; } = new();
    // 保留全部 thermal zone（含未识别/重复类型），不丢弃
    public List<ThermalZone> ThermalRaw { get; init; } = new();
    public BatteryInfo? Battery { get; init; }
    public ScreenInfo? Screen { get; init; }
}
