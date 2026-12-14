using System;
using AdbMonitor.Core.Models;
using AdbMonitor.Services;

namespace AdbMonitor.App.ViewModels;

/// <summary>告警横幅条目。</summary>
public sealed class AlertItemViewModel
{
    private readonly ServicesHost _host;

    public AlertItemViewModel(
        ServicesHost host,
        string serial,
        StatusLevel level,
        Action<string>? dismiss = null,
        Action<string>? locate = null)
    {
        _host = host;
        Serial = serial;
        Level = level;
        Dismiss = new RelayCommand(() => dismiss?.Invoke(Serial));
        Locate = new RelayCommand(() => locate?.Invoke(Serial));
    }

    public string Serial { get; }
    public StatusLevel Level { get; }
    public bool IsCritical => Level == StatusLevel.Critical;
    public string LevelText => IsCritical ? "告警" : "警告";

    public string Detail
    {
        get
        {
            var health = _host.Monitor.GetHealth(Serial);
            var parts = new System.Collections.Generic.List<string>();
            void Add(string name, StatusLevel current, string warningKey, string criticalKey, string unit)
            {
                if (current is not (StatusLevel.Critical or StatusLevel.Warning)) return;
                var key = current == StatusLevel.Critical ? criticalKey : warningKey;
                parts.Add($"{name} {(current == StatusLevel.Critical ? "告警" : "警告")} ≥{_host.Settings.GetInt(key)}{unit}");
            }
            Add("CPU", health?.Cpu ?? StatusLevel.Unknown, "cpu_warning", "cpu_critical", "%");
            Add("内存", health?.Memory ?? StatusLevel.Unknown, "memory_warning", "memory_critical", "%");
            Add("CPU 温度", health?.CpuTemp ?? StatusLevel.Unknown, "cpu_temp_warning", "cpu_temp_critical", "°C");
            Add("GPU 温度", health?.GpuTemp ?? StatusLevel.Unknown, "gpu_temp_warning", "gpu_temp_critical", "°C");
            return parts.Count > 0 ? string.Join(" · ", parts) : "健康状态异常";
        }
    }

    public RelayCommand Dismiss { get; }
    public RelayCommand Locate { get; }
}
