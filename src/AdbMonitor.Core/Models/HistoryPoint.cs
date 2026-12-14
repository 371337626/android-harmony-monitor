namespace AdbMonitor.Core.Models;

/// <summary>轻量历史采样点，只存必要字段，null 代表未知。</summary>
public sealed record HistoryPoint(
    double Timestamp,   // Unix epoch 秒
    string Serial,
    double? CpuUsage = null,
    double? MemoryUsage = null,      // %
    double? CpuTemperature = null,   // °C
    double? GpuTemperature = null,   // °C
    double? BatteryPercent = null,
    bool? ScreenOn = null);          // true/false/null
