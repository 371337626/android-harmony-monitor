using System;
using System.Globalization;
using System.Windows;
using AdbMonitor.Core.Adb;
using AdbMonitor.Core.Models;
using AdbMonitor.Services;

namespace AdbMonitor.App.ViewModels;

/// <summary>实时监控页单张设备卡片。</summary>
public sealed class DeviceCardViewModel : ObservableObject
{
    private readonly ServicesHost _host;

    public DeviceCardViewModel(ServicesHost host, Device device)
    {
        _host = host;
        Serial = device.Serial;
        _isHarmony = device.Transport == DeviceTransportKind.Hdc;
        _nativeId = string.IsNullOrEmpty(device.NativeDeviceId)
            ? DeviceKeys.ToNativeId(device.Serial)
            : device.NativeDeviceId;

        ToggleMonitor = new RelayCommand(() =>
        {
            SetBusy(true);
            if (IsMonitoring) _host.Monitor.StopMonitor(Serial);
            else _host.Monitor.StartMonitor(Serial);
            SetBusy(false);
        });
        OpenDetail = new RelayCommand(() => DetailRequested?.Invoke(Serial));
        OpenHistory = new RelayCommand(() => HistoryRequested?.Invoke(Serial));
        ConnectNow = new RelayCommand(() =>
        {
            var d = _host.Manager.Get(Serial);
            if (d is { IsHarmony: true })
                _host.Manager.ConnectHdc(d.NativeDeviceId);
            else
                _host.Manager.ConnectTcp(Serial);
        }, () => !_busy && IsTcp);
    }

    public event Action<string>? DetailRequested;
    public event Action<string>? HistoryRequested;

    public string Serial { get; }
    public bool IsTcp => Serial.Contains(':');

    // ---------- 平台 ----------
    private readonly bool _isHarmony;
    private readonly string _nativeId;
    public bool IsHarmony => _isHarmony;
    public string PlatformLabel => _isHarmony ? "HarmonyOS" : "Android";
    /// <summary>界面展示用原生设备标识（去掉 hdc: 命名空间前缀）。</summary>
    public string SerialDisplay => _isHarmony ? _nativeId : Serial;

    // ---------- 命令 ----------
    public RelayCommand ToggleMonitor { get; }
    public RelayCommand OpenDetail { get; }
    public RelayCommand OpenHistory { get; }
    public RelayCommand ConnectNow { get; }

    // ---------- 状态 ----------
    private bool _busy;
    public bool Busy { get => _busy; private set { if (Set(ref _busy, value)) { ConnectNow.RaiseCanExecuteChanged(); } } }

    private AdbState _adbState = AdbState.Unknown;
    private bool _monitorEnabled;
    private CollectorState _collector = CollectorState.Stopped;
    private DeviceHealthStatus? _health;
    private DeviceMetrics? _metrics;
    private string _model = "";
    private string _android = "";
    private string _lastSeenText = "--";
    private string _lastError = "";

    public AdbState AdbState => _adbState;
    public CollectorState Collector => _collector;

    public string Model { get => _model; private set => Set(ref _model, value); }
    public string Android { get => _android; private set => Set(ref _android, value); }
    public string LastSeenText { get => _lastSeenText; private set => Set(ref _lastSeenText, value); }
    public string LastError { get => _lastError; private set => Set(ref _lastError, value); }

    public bool IsMonitoring => _monitorEnabled;

    // ---------- 聚合显示 ----------
    public StatusLevel OverallLevel
    {
        get
        {
            if (_adbState != AdbState.Connected) return StatusLevel.Offline;
            return _health?.Overall ?? StatusLevel.Unknown;
        }
    }

    public string StatusBadgeText => OverallLevel switch
    {
        StatusLevel.Critical => "告警",
        StatusLevel.Warning => "警告",
        StatusLevel.Normal => "正常",
        StatusLevel.Unknown => "未知",
        StatusLevel.Offline => "离线",
        _ => "未知",
    };

    public string MonitorButtonText => IsMonitoring ? "停止监控" : "开始监控";

    public string MonitorStateText
    {
        get
        {
            if (!_monitorEnabled) return "未监控";
            if (_adbState != AdbState.Connected) return "等待重连";
            return _collector switch
            {
                CollectorState.Running => "监控中",
                CollectorState.Error => "错误",
                _ => "启动中",
            };
        }
    }

    // ---------- 指标 ----------
    public string CpuUsageText => Format(_metrics?.CpuUsage, "0", "%");
    public double CpuUsageValue => _metrics?.CpuUsage ?? 0;
    public StatusLevel CpuLevel => _health?.Cpu ?? StatusLevel.Unknown;

    public string CpuCoresText => _metrics == null ? "--" : (_metrics.CpuCores.Count > 0 ? $"{_metrics.CpuCores.Count} 核" : $"{CoreCountFromStatic} 核");

    public string MemUsageText => Format(_metrics?.Memory?.UsagePercent, "0", "%");
    public double MemUsageValue => _metrics?.Memory?.UsagePercent ?? 0;
    public StatusLevel MemLevel => _health?.Memory ?? StatusLevel.Unknown;

    public string MemDetailText
    {
        get
        {
            var mem = _metrics?.Memory;
            var total = StaticTotalMb ?? mem?.TotalMb;
            var used = mem == null ? null : total - mem.AvailableMb;
            if (total == null || used == null) return "--";
            return $"{used.Value:0} / {total.Value:0} M";
        }
    }

    public string CpuTempText => Format(_metrics?.Temperature.CpuL, "0", "°C");
    public StatusLevel CpuTempLevel => _health?.CpuTemp ?? StatusLevel.Unknown;

    public string GpuTempText => Format(_metrics?.Temperature.Gpu, "0", "°C");
    public StatusLevel GpuTempLevel => _health?.GpuTemp ?? StatusLevel.Unknown;

    public string BatteryText => _metrics?.Battery?.Level is int b ? $"{b}%" : "--";
    public StatusLevel BatteryLevel => _health?.Battery ?? StatusLevel.Unknown;
    public string ScreenText => _metrics?.Screen?.Awake switch
    {
        true => "亮屏",
        false => "灭屏",
        _ => "--",
    };

    // 用于网格自动排布的宽度（设计稿固定 300px 起步）
    public double CardWidth { get; set; } = 300;

    // ---------- 静态缓存 ----------
    public double? StaticTotalMb => _host.Manager.Get(Serial)?.GetStaticInfo().TotalMemoryMb;
    private int CoreCountFromStatic => _host.Manager.Get(Serial)?.GetStaticInfo().CpuCoreCount ?? 0;

    // ---------- 同步 ----------
    public void Sync(Device device)
    {
        var changed = _adbState != device.AdbState ||
                      _monitorEnabled != device.MonitorEnabled ||
                      _collector != device.CollectorState;
        _adbState = device.AdbState;
        _monitorEnabled = device.MonitorEnabled;
        _collector = device.CollectorState;
        _lastError = device.LastError;

        var staticInfo = device.GetStaticInfo();
        Model = !string.IsNullOrEmpty(device.Model)
            ? device.Model
            : (staticInfo.Static?.Model ?? "--");
        var sysVer = device.IsHarmony ? device.OsVersion : device.AndroidVersion;
        Android = !string.IsNullOrEmpty(sysVer)
            ? sysVer
            : (staticInfo.Static?.AndroidVersion ?? "--");

        LastSeenText = FormatTime(device.LastSeen);
        if (changed || _collector == CollectorState.Stopped)
        {
            OnPropertyChanged(nameof(OverallLevel));
            OnPropertyChanged(nameof(StatusBadgeText));
            OnPropertyChanged(nameof(IsMonitoring));
            OnPropertyChanged(nameof(MonitorButtonText));
            OnPropertyChanged(nameof(MonitorStateText));
            OnPropertyChanged(nameof(CpuLevel));
            OnPropertyChanged(nameof(MemLevel));
            OnPropertyChanged(nameof(CpuTempLevel));
            OnPropertyChanged(nameof(GpuTempLevel));
            OnPropertyChanged(nameof(LastError));
            OnPropertyChanged(nameof(ConnectNow));
        }
        OnPropertyChanged(nameof(StaticTotalMb));
        OnPropertyChanged(nameof(CpuCoresText));
        OnPropertyChanged(nameof(MemDetailText));
        OnPropertyChanged(nameof(Busy));
    }

    public void ApplyMetrics(DeviceMetrics metrics)
    {
        _metrics = MergeMetrics(_metrics, metrics);
        OnPropertyChanged(nameof(CpuUsageText));
        OnPropertyChanged(nameof(CpuUsageValue));
        OnPropertyChanged(nameof(CpuCoresText));
        OnPropertyChanged(nameof(MemUsageText));
        OnPropertyChanged(nameof(MemUsageValue));
        OnPropertyChanged(nameof(MemDetailText));
        OnPropertyChanged(nameof(CpuTempText));
        OnPropertyChanged(nameof(GpuTempText));
        OnPropertyChanged(nameof(BatteryText));
        OnPropertyChanged(nameof(ScreenText));
    }

    public void ApplyHealth(DeviceHealthStatus? health)
    {
        // 服务恢复重试期间保留最后有效状态，避免卡片短暂闪回“未知”。
        if (health?.Overall == StatusLevel.Unknown && _metrics != null && _health != null)
            return;
        _health = health;
        OnPropertyChanged(nameof(OverallLevel));
        OnPropertyChanged(nameof(StatusBadgeText));
        OnPropertyChanged(nameof(CpuLevel));
        OnPropertyChanged(nameof(MemLevel));
        OnPropertyChanged(nameof(CpuTempLevel));
        OnPropertyChanged(nameof(GpuTempLevel));
        OnPropertyChanged(nameof(BatteryLevel));
    }

    public void ApplyCollector(CollectorState state, string error)
    {
        _collector = state;
        _lastError = error;
        OnPropertyChanged(nameof(MonitorStateText));
        OnPropertyChanged(nameof(OverallLevel));
        OnPropertyChanged(nameof(StatusBadgeText));
        OnPropertyChanged(nameof(LastError));
    }

    public void SetBusy(bool busy) => Busy = busy;

    private static DeviceMetrics MergeMetrics(DeviceMetrics? previous, DeviceMetrics current)
    {
        if (previous == null) return current;
        return new DeviceMetrics
        {
            Timestamp = current.Timestamp,
            Serial = current.Serial,
            CpuUsage = current.CpuUsage ?? previous.CpuUsage,
            CpuCores = current.CpuCores.Count > 0 ? current.CpuCores : previous.CpuCores,
            Memory = current.Memory ?? previous.Memory,
            Temperature = new TemperatureInfo
            {
                CpuL = current.Temperature.CpuL ?? previous.Temperature.CpuL,
                CpuM = current.Temperature.CpuM ?? previous.Temperature.CpuM,
                Gpu = current.Temperature.Gpu ?? previous.Temperature.Gpu,
                Ddr = current.Temperature.Ddr ?? previous.Temperature.Ddr,
                Battery = current.Temperature.Battery ?? previous.Temperature.Battery,
                Skin = current.Temperature.Skin ?? previous.Temperature.Skin,
            },
            ThermalRaw = current.ThermalRaw.Count > 0 ? current.ThermalRaw : previous.ThermalRaw,
            Battery = current.Battery ?? previous.Battery,
            Screen = current.Screen ?? previous.Screen,
        };
    }

    private static string Format(double? value, string format, string suffix)
        => value == null ? "--" : value.Value.ToString(format, CultureInfo.InvariantCulture) + suffix;

    private static string FormatTime(double unixTs)
    {
        if (unixTs <= 0) return "--";
        try
        {
            var dt = DateTimeOffset.FromUnixTimeSeconds((long)unixTs).ToLocalTime();
            var diff = DateTimeOffset.Now - dt;
            if (diff.TotalSeconds < 60) return "刚刚";
            if (diff.TotalMinutes < 60) return $"{(int)diff.TotalMinutes} 分钟前";
            if (diff.TotalHours < 24) return $"{(int)diff.TotalHours} 小时前";
            return dt.ToString("MM-dd HH:mm");
        }
        catch { return "--"; }
    }
}
