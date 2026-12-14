using System;
using System.Collections.Generic;
using AdbMonitor.Core;
using AdbMonitor.Core.Models;

namespace AdbMonitor.Services;

/// <summary>单台设备的健康状态快照。</summary>
public sealed class DeviceHealthStatus
{
    public StatusLevel Overall { get; init; } = StatusLevel.Unknown;
    public StatusLevel Cpu { get; init; } = StatusLevel.Unknown;
    public StatusLevel Memory { get; init; } = StatusLevel.Unknown;
    public StatusLevel CpuTemp { get; init; } = StatusLevel.Unknown;
    public StatusLevel GpuTemp { get; init; } = StatusLevel.Unknown;
    /// <summary>电量档位；只用于着色，不参与 Overall（供电常开的开发板没有电池）。</summary>
    public StatusLevel Battery { get; init; } = StatusLevel.Unknown;

    public static DeviceHealthStatus Offline() => new() { Overall = StatusLevel.Offline };
    public static DeviceHealthStatus Unknown() => new() { Overall = StatusLevel.Unknown };
}

/// <summary>
/// 单指标状态机：进入阈值与退出阈值分离，避免阈值附近闪烁（对应 alert_status._MetricHysteresis）。
/// 规则（以 CPU 为例）：CRITICAL 进入 ≥85，退出 &lt;80；WARNING 进入 ≥70，退出 &lt;65。
/// value=null 表示无有效数据 → UNKNOWN，不允许用 0 伪装正常。
/// </summary>
public sealed class MetricHysteresis
{
    private readonly int _warnEnter, _warnExit, _critEnter, _critExit;

    public MetricHysteresis(int warnEnter, int warnExit, int critEnter, int critExit)
    {
        _warnEnter = warnEnter;
        _warnExit = warnExit;
        _critEnter = critEnter;
        _critExit = critExit;
    }

    public StatusLevel Level { get; private set; } = StatusLevel.Unknown;

    public void Reset() => Level = StatusLevel.Unknown;

    public StatusLevel Update(double? value)
    {
        if (value == null)
        {
            Level = StatusLevel.Unknown;
            return Level;
        }

        var level = Level;
        if (level == StatusLevel.Critical)
        {
            level = value < _critExit
                ? (value >= _warnEnter ? StatusLevel.Warning : StatusLevel.Normal)
                : StatusLevel.Critical;
        }
        else if (level == StatusLevel.Warning)
        {
            if (value >= _critEnter) level = StatusLevel.Critical;
            else if (value < _warnExit) level = StatusLevel.Normal;
        }
        else
        {
            // NORMAL / UNKNOWN 首次拿到有效值都按进入阈值判定
            if (value >= _critEnter) level = StatusLevel.Critical;
            else if (value >= _warnEnter) level = StatusLevel.Warning;
            else level = StatusLevel.Normal;
        }
        Level = level;
        return level;
    }
}

/// <summary>
/// 每台设备一个：四个指标各自滞后，再聚合整体状态（对应 alert_status.DeviceHealthEvaluator）。
/// 阈值运行时可通过 UpdateThresholds 替换；滞后退出边沿用原口径自动派生：
/// 百分比指标 警告-5 / 告警-5，温度指标 警告-3 / 告警-5。
/// </summary>
public sealed class DeviceHealthEvaluator
{
    private Dictionary<string, int> _thresholds;
    private MetricHysteresis _cpu = null!;
    private MetricHysteresis _memory = null!;
    private MetricHysteresis _cpuTemp = null!;
    private MetricHysteresis _gpuTemp = null!;
    private MetricHysteresis _battery = null!;
    public DeviceMetrics? LastMetrics { get; private set; }

    public DeviceHealthEvaluator(Dictionary<string, int>? thresholds = null)
    {
        _thresholds = thresholds ?? DefaultThresholds();
        UpdateThresholds(_thresholds);
    }

    public static Dictionary<string, int> DefaultThresholds() => new()
    {
        ["cpu_warning"] = AppConfig.CpuWarning,
        ["cpu_critical"] = AppConfig.CpuCritical,
        ["memory_warning"] = AppConfig.MemoryWarning,
        ["memory_critical"] = AppConfig.MemoryCritical,
        ["cpu_temp_warning"] = AppConfig.CpuTempWarning,
        ["cpu_temp_critical"] = AppConfig.CpuTempCritical,
        ["gpu_temp_warning"] = AppConfig.GpuTempWarning,
        ["gpu_temp_critical"] = AppConfig.GpuTempCritical,
        ["battery_warning"] = AppConfig.BatteryWarning,
        ["battery_critical"] = AppConfig.BatteryCritical,
    };

    public void UpdateThresholds(Dictionary<string, int> thresholds)
    {
        _thresholds = thresholds;
        // 缺键时回到文档化默认值，而不是 0（0 会让"什么都不判"变成"全部告警"）
        var fallback = DefaultThresholds();
        int T(string key) => thresholds.TryGetValue(key, out var v) ? v : fallback[key];
        _cpu = new MetricHysteresis(T("cpu_warning"), T("cpu_warning") - 5,
            T("cpu_critical"), T("cpu_critical") - 5);
        _memory = new MetricHysteresis(T("memory_warning"), T("memory_warning") - 5,
            T("memory_critical"), T("memory_critical") - 5);
        _cpuTemp = new MetricHysteresis(T("cpu_temp_warning"), T("cpu_temp_warning") - 3,
            T("cpu_temp_critical"), T("cpu_temp_critical") - 5);
        _gpuTemp = new MetricHysteresis(T("gpu_temp_warning"), T("gpu_temp_warning") - 3,
            T("gpu_temp_critical"), T("gpu_temp_critical") - 5);
        // 电池越低越坏：换算成"缺电量 100-level"后复用同一套"越高越坏"状态机
        var batteryWarn = 100 - T("battery_warning");
        var batteryCrit = 100 - T("battery_critical");
        _battery = new MetricHysteresis(batteryWarn, batteryWarn - 5, batteryCrit, batteryCrit - 5);
    }

    /// <summary>电量→坏度；无有效电量（开发板常供电）返回 null，由状态机判 Unknown。</summary>
    private static double? BatteryBadness(int? level)
        => level == null ? null : Math.Clamp(100 - level.Value, 0, 100);

    public DeviceHealthStatus Evaluate(DeviceMetrics metrics)
    {
        LastMetrics = metrics;
        var cpu = _cpu.Update(metrics.CpuUsage);
        var mem = _memory.Update(metrics.Memory?.UsagePercent);
        var cpuTemp = _cpuTemp.Update(metrics.Temperature.CpuL);
        var gpuTemp = _gpuTemp.Update(metrics.Temperature.Gpu);
        var battery = _battery.Update(BatteryBadness(metrics.Battery?.Level));

        var overall = OverallLevel(cpu, mem, cpuTemp, gpuTemp);
        return new DeviceHealthStatus
        {
            Overall = overall,
            Cpu = cpu,
            Memory = mem,
            CpuTemp = cpuTemp,
            GpuTemp = gpuTemp,
            Battery = battery,
        };
    }

    /// <summary>离线时复位滞后状态，避免重连后沿用上一台/上次的告警档。</summary>
    public void Reset()
    {
        _cpu.Reset();
        _memory.Reset();
        _cpuTemp.Reset();
        _gpuTemp.Reset();
        _battery.Reset();
        LastMetrics = null;
    }

    /// <summary>
    /// 聚合整体：CRITICAL 优先，其次 WARNING，再次 NORMAL；
    /// 一个有效指标都没有时返回 UNKNOWN —— 不允许用"没采到数据"冒充"正常"。
    /// </summary>
    private static StatusLevel OverallLevel(params StatusLevel[] levels)
    {
        if (Array.Exists(levels, l => l == StatusLevel.Critical)) return StatusLevel.Critical;
        if (Array.Exists(levels, l => l == StatusLevel.Warning)) return StatusLevel.Warning;
        return Array.Exists(levels, l => l == StatusLevel.Normal)
            ? StatusLevel.Normal
            : StatusLevel.Unknown;
    }
}
