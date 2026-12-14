using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Threading;
using AdbMonitor.Core.Adb;
using AdbMonitor.Core.Models;
using AdbMonitor.Services;

namespace AdbMonitor.App.ViewModels;

/// <summary>历史趋势弹窗。</summary>
public sealed class HistoryViewModel : ObservableObject, IDisposable
{
    private readonly ServicesHost _host;
    private readonly Dispatcher _ui;
    private int _reloadVersion;
    private bool _disposed;

    public string Serial { get; }
    public string SerialDisplay => DeviceKeys.IsHdc(Serial) ? DeviceKeys.ToNativeId(Serial) : Serial;

    private int _range; // 0=1h 1=30m 2=10m 3=全部
    public int Range
    {
        get => _range;
        set
        {
            if (!Set(ref _range, value)) return;
            for (int i = 0; i < 4; i++) OnPropertyChanged(nameof(Range0) + i);
            ReloadAsync();
        }
    }
    public bool Range0 => _range == 0;
    public bool Range1 => _range == 1;
    public bool Range2 => _range == 2;
    public bool Range3 => _range == 3;

    public RelayCommand ShowRange0 { get; }
    public RelayCommand ShowRange1 { get; }
    public RelayCommand ShowRange2 { get; }
    public RelayCommand ShowRange3 { get; }
    public RelayCommand Refresh { get; }
    public RelayCommand Close { get; }

    public ObservableCollection<HistoryRowVm> Rows { get; } = new();
    public ObservableCollection<ChartSeriesVm> PercentSeries { get; } = new();
    public ObservableCollection<ChartSeriesVm> TempSeries { get; } = new();

    // ---------- 图表阈值线：CPU / 内存 / GPU 各按自己的告警线取设置值 ----------

    private ThresholdLine AlertLine(string key, string label, string unit)
    {
        var v = _host.Settings.GetInt(key);
        return new ThresholdLine(v, $"{label} {v}{unit}", StatusLevel.Critical);
    }

    public IReadOnlyList<ThresholdLine> PercentLines => new[]
    {
        AlertLine("cpu_critical", "CPU 告警", "%"),
        AlertLine("memory_critical", "内存告警", "%"),
    };

    public IReadOnlyList<ThresholdLine> TempLines => new[]
    {
        AlertLine("cpu_temp_critical", "CPU 告警线", "°C"),
        AlertLine("gpu_temp_critical", "GPU 告警线", "°C"),
    };

    public string PercentThresholdText => string.Join(" · ", PercentLines.Select(l => l.Label));
    public string TempThresholdText => string.Join(" · ", TempLines.Select(l => l.Label));

    private HistoryThresholds Thresholds()
    {
        var s = _host.Settings;
        return new HistoryThresholds(
            s.GetInt("cpu_warning"), s.GetInt("cpu_critical"),
            s.GetInt("memory_warning"), s.GetInt("memory_critical"),
            s.GetInt("cpu_temp_warning"), s.GetInt("cpu_temp_critical"),
            s.GetInt("gpu_temp_warning"), s.GetInt("gpu_temp_critical"),
            s.GetInt("battery_warning"), s.GetInt("battery_critical"));
    }

    private string _kpiCpu = "--";
    private string _kpiMem = "--";
    private string _kpiTemp = "--";
    private string _kpiGpuMax = "--";
    private string _kpiSpan = "--";
    private string _kpiCount = "--";

    public string KpiCpu { get => _kpiCpu; private set => Set(ref _kpiCpu, value); }
    public string KpiMem { get => _kpiMem; private set => Set(ref _kpiMem, value); }
    public string KpiTemp { get => _kpiTemp; private set => Set(ref _kpiTemp, value); }
    public string KpiGpuMax { get => _kpiGpuMax; private set => Set(ref _kpiGpuMax, value); }
    public string KpiSpan { get => _kpiSpan; private set => Set(ref _kpiSpan, value); }
    public string KpiCount { get => _kpiCount; private set => Set(ref _kpiCount, value); }

    // 空状态与"只读留存"提示；正常有数据且在记录时为空字符串
    private string _noticeText = "";
    public string NoticeText => _noticeText;
    public bool HasNotice => _noticeText.Length > 0;

    // KPI 数值按设置阈值判色（回溯统计量不做滞回）
    public StatusLevel KpiCpuLevel { get; private set; } = StatusLevel.Unknown;
    public StatusLevel KpiMemLevel { get; private set; } = StatusLevel.Unknown;
    public StatusLevel KpiTempLevel { get; private set; } = StatusLevel.Unknown;
    public StatusLevel KpiGpuMaxLevel { get; private set; } = StatusLevel.Unknown;

    /// <summary>顶部状态线：与设备卡片同一规则（离线优先，其次健康聚合等级）。</summary>
    public StatusLevel OverallLevel { get; private set; } = StatusLevel.Unknown;

    private void RefreshOverallLevel()
    {
        if (_disposed) return;
        OverallLevel = _host.Manager.Get(Serial)?.AdbState == AdbState.Connected
            ? _host.Monitor.GetHealth(Serial)?.Overall ?? StatusLevel.Unknown
            : StatusLevel.Offline;
        OnPropertyChanged(nameof(OverallLevel));
    }

    private void OnHealthChanged(string serial, DeviceHealthStatus? _)
    {
        if (serial != Serial) return;
        _ui.BeginInvoke(RefreshOverallLevel);
    }

    private void OnSettingsChanged(Dictionary<string, object> _)
    {
        // 阈值一改，KPI、明细行和阈值线都要按新阈值重新判色
        _ui.BeginInvoke(ReloadAsync);
    }

    public HistoryViewModel(ServicesHost host, string serial)
    {
        _host = host;
        _ui = Application.Current.Dispatcher;
        Serial = serial;

        ShowRange0 = new RelayCommand(() => Range = 0);
        ShowRange1 = new RelayCommand(() => Range = 1);
        ShowRange2 = new RelayCommand(() => Range = 2);
        ShowRange3 = new RelayCommand(() => Range = 3);
        Refresh = new RelayCommand(ReloadAsync);
        Close = new RelayCommand(() => CloseRequested?.Invoke());

        _host.Monitor.HealthChanged += OnHealthChanged;
        _host.Settings.Changed += OnSettingsChanged;
        RefreshOverallLevel();
        ReloadAsync();
    }

    public event Action? CloseRequested;

    private async void ReloadAsync()
    {
        var version = Interlocked.Increment(ref _reloadVersion);
        double? since = _range switch
        {
            0 => UnixNow() - 3600,
            1 => UnixNow() - 1800,
            2 => UnixNow() - 600,
            _ => null,
        };
        var store = _host.Monitor.History;
        List<HistoryRow>? points = null;
        if (store != null)
        {
            try
            {
                points = await Task.Run(() => store.ListPointsTyped(Serial, since)
                    .OrderBy(p => p.Timestamp).ToList());
            }
            catch
            {
                points = new List<HistoryRow>();
            }
        }

        if (_disposed || version != _reloadVersion) return;
        SetNotice(store == null ? "本机还没有历史库：开启「记录历史」后才会开始积累数据。"
            : points is { Count: 0 } ? "该设备暂无记录。"
            : !_host.Monitor.HistoryEnabled ? "当前未开启「记录历史」，以下为既有留存数据，不会再新增。"
            : "");
        ApplyPoints(points);
    }

    private void SetNotice(string text)
    {
        if (Set(ref _noticeText, text)) OnPropertyChanged(nameof(HasNotice));
    }

    public void Dispose()
    {
        _disposed = true;
        _host.Monitor.HealthChanged -= OnHealthChanged;
        _host.Settings.Changed -= OnSettingsChanged;
        Interlocked.Increment(ref _reloadVersion);
    }

    private void ApplyPoints(List<HistoryRow>? points)
    {
        if (_disposed) return;
        if (points == null || points.Count == 0)
        {
            KpiCpu = KpiMem = KpiTemp = KpiGpuMax = KpiSpan = "--";
            KpiCount = "0 条";
            KpiCpuLevel = KpiMemLevel = KpiTempLevel = KpiGpuMaxLevel = StatusLevel.Unknown;
            Rows.Clear();
            PercentSeries.Clear();
            TempSeries.Clear();
            RaiseDerived();
            return;
        }

        double? Avg(IEnumerable<double?> vs) { var a = vs.Where(v => v != null).Select(v => v!.Value).ToList(); return a.Count == 0 ? null : a.Average(); }
        string Show(double? v, string unit) => v == null ? "--" : v.Value.ToString("0.0", CultureInfo.InvariantCulture) + unit;
        var gpuTemps = points.Select(p => p.GpuTemperature).Where(v => v != null).Select(v => v!.Value).ToList();
        var avgCpu = Avg(points.Select(p => p.CpuUsage));
        var avgMem = Avg(points.Select(p => p.MemoryUsage));
        var avgCpuTemp = Avg(points.Select(p => p.CpuTemperature));
        double? maxGpuTemp = gpuTemps.Count == 0 ? null : gpuTemps.Max();
        KpiCount = points.Count + " 条";
        KpiCpu = Show(avgCpu, "%");
        KpiMem = Show(avgMem, "%");
        KpiTemp = Show(avgCpuTemp, "°C");
        KpiGpuMax = Show(maxGpuTemp, "°C");
        KpiSpan = FormatSpan(points.Last().Timestamp - points.First().Timestamp);
        var th = Thresholds();
        KpiCpuLevel = HistoryLevels.Percent(avgCpu, th.CpuWarn, th.CpuCrit);
        KpiMemLevel = HistoryLevels.Percent(avgMem, th.MemWarn, th.MemCrit);
        KpiTempLevel = HistoryLevels.Percent(avgCpuTemp, th.CpuTempWarn, th.CpuTempCrit);
        KpiGpuMaxLevel = HistoryLevels.Percent(maxGpuTemp, th.GpuTempWarn, th.GpuTempCrit);

        // 图表：百分比图（CPU 蓝 + 内存青）、温度图（CPU 温度琥珀 + GPU 温度紫），一律实线，靠颜色区分
        PercentSeries.Clear();
        PercentSeries.Add(new ChartSeriesVm("CPU", "cpu",
            points.Where(p => p.CpuUsage != null).Select(p => new ChartPoint(p.Timestamp, p.CpuUsage!.Value)).ToList()));
        PercentSeries.Add(new ChartSeriesVm("内存", "memory",
            points.Where(p => p.MemoryUsage != null).Select(p => new ChartPoint(p.Timestamp, p.MemoryUsage!.Value)).ToList()));
        TempSeries.Clear();
        TempSeries.Add(new ChartSeriesVm("CPU 温度", "temperature",
            points.Where(p => p.CpuTemperature != null).Select(p => new ChartPoint(p.Timestamp, p.CpuTemperature!.Value)).ToList()));
        TempSeries.Add(new ChartSeriesVm("GPU 温度", "gpu_temperature",
            points.Where(p => p.GpuTemperature != null).Select(p => new ChartPoint(p.Timestamp, p.GpuTemperature!.Value)).ToList()));

        // 明细表（新→旧）
        Rows.Clear();
        foreach (var p in points.OrderByDescending(p => p.Timestamp))
        {
            Rows.Add(new HistoryRowVm(p, th));
        }
        RaiseDerived();
    }

    private void RaiseDerived()
    {
        OnPropertyChanged(nameof(KpiCpuLevel));
        OnPropertyChanged(nameof(KpiMemLevel));
        OnPropertyChanged(nameof(KpiTempLevel));
        OnPropertyChanged(nameof(KpiGpuMaxLevel));
        OnPropertyChanged(nameof(PercentLines));
        OnPropertyChanged(nameof(TempLines));
        OnPropertyChanged(nameof(PercentThresholdText));
        OnPropertyChanged(nameof(TempThresholdText));
    }

    private static double UnixNow() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    private static string FormatSpan(double sec)
    {
        if (sec < 1) return "--";
        if (sec >= 86400) return $"{(int)(sec / 86400)} 天";
        if (sec >= 3600) return $"{(int)(sec / 3600)} 小时";
        if (sec >= 60) return $"{(int)(sec / 60)} 分钟";
        return $"{(int)sec} 秒";
    }
}

public sealed record ChartPoint(double Time, double Value);

public sealed class ChartSeriesVm
{
    public ChartSeriesVm(string name, string kind, IReadOnlyList<ChartPoint> points)
    {
        Name = name;
        Kind = kind;
        Points = points;
    }

    public string Name { get; }
    public string Kind { get; }      // 决定线色：cpu=蓝 / memory=青 / temperature=琥珀 / gpu_temperature=紫
    public IReadOnlyList<ChartPoint> Points { get; }
}

/// <summary>图表上的一条阈值虚线；等级决定线色。</summary>
public sealed record ThresholdLine(double Value, string Label, StatusLevel Level);

/// <summary>历史判色用的阈值快照。</summary>
public sealed record HistoryThresholds(
    int CpuWarn, int CpuCrit, int MemWarn, int MemCrit,
    int CpuTempWarn, int CpuTempCrit, int GpuTempWarn, int GpuTempCrit,
    int BatteryWarn, int BatteryCrit);

/// <summary>
/// 历史数据按设置阈值即时判色。滞回只属于实时状态，回溯统计量不做滞回。
/// </summary>
internal static class HistoryLevels
{
    public static StatusLevel Percent(double? value, int warn, int crit)
        => value == null ? StatusLevel.Unknown
            : value >= crit ? StatusLevel.Critical
            : value >= warn ? StatusLevel.Warning
            : StatusLevel.Normal;

    public static StatusLevel Battery(double? level, int warn, int crit)
        => level == null ? StatusLevel.Unknown
            : level <= crit ? StatusLevel.Critical
            : level <= warn ? StatusLevel.Warning
            : StatusLevel.Normal;
}

public sealed class HistoryRowVm
{
    public HistoryRowVm(HistoryRow row, HistoryThresholds th)
    {
        Time = TimeText(row.Timestamp);
        Cpu = Fmt(row.CpuUsage, "%");
        Memory = Fmt(row.MemoryUsage, "%");
        CpuTemp = Fmt(row.CpuTemperature, "°C");
        GpuTemp = Fmt(row.GpuTemperature, "°C");
        Battery = row.BatteryPercent == null ? "--" : row.BatteryPercent.Value.ToString("0", CultureInfo.InvariantCulture) + "%";
        Screen = row.ScreenOn switch { true => "亮屏", false => "灭屏", _ => "--" };
        CpuLevel = HistoryLevels.Percent(row.CpuUsage, th.CpuWarn, th.CpuCrit);
        MemoryLevel = HistoryLevels.Percent(row.MemoryUsage, th.MemWarn, th.MemCrit);
        CpuTempLevel = HistoryLevels.Percent(row.CpuTemperature, th.CpuTempWarn, th.CpuTempCrit);
        GpuTempLevel = HistoryLevels.Percent(row.GpuTemperature, th.GpuTempWarn, th.GpuTempCrit);
        BatteryLevel = HistoryLevels.Battery(row.BatteryPercent, th.BatteryWarn, th.BatteryCrit);
    }

    public string Time { get; }
    public string Cpu { get; }
    public string Memory { get; }
    public string CpuTemp { get; }
    public string GpuTemp { get; }
    public string Battery { get; }
    public string Screen { get; }

    public StatusLevel CpuLevel { get; }
    public StatusLevel MemoryLevel { get; }
    public StatusLevel CpuTempLevel { get; }
    public StatusLevel GpuTempLevel { get; }
    public StatusLevel BatteryLevel { get; }

    private static string Fmt(double? v, string suffix)
        => v == null ? "--" : v.Value.ToString("0.0", CultureInfo.InvariantCulture) + suffix;

    private static string TimeText(double ts)
    {
        try { return DateTimeOffset.FromUnixTimeSeconds((long)ts).ToLocalTime().ToString("HH:mm:ss"); }
        catch { return "--"; }
    }
}
