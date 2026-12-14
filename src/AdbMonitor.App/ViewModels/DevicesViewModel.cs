using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Threading;
using AdbMonitor.Core.Adb;
using AdbMonitor.Core.Models;
using AdbMonitor.Services;

namespace AdbMonitor.App.ViewModels;

/// <summary>设备管理页：筛选、批量操作、表格。</summary>
public sealed class DevicesViewModel : ObservableObject
{
    private readonly ServicesHost _host;
    private readonly Dispatcher _ui;
    private bool _reconcileQueued;

    public enum DeviceFilter { All, Monitoring, NotMonitoring, Abnormal, Offline }

    private DeviceFilter _filter = DeviceFilter.All;
    public DeviceFilter Filter
    {
        get => _filter;
        set
        {
            if (!Set(ref _filter, value)) return;
            OnPropertyChanged(nameof(IsAllFilter));
            OnPropertyChanged(nameof(IsMonitoringFilter));
            OnPropertyChanged(nameof(IsNotMonitoringFilter));
            OnPropertyChanged(nameof(IsAbnormalFilter));
            OnPropertyChanged(nameof(IsOfflineFilter));
            Reconcile();
        }
    }

    public bool IsAllFilter => _filter == DeviceFilter.All;
    public bool IsMonitoringFilter => _filter == DeviceFilter.Monitoring;
    public bool IsNotMonitoringFilter => _filter == DeviceFilter.NotMonitoring;
    public bool IsAbnormalFilter => _filter == DeviceFilter.Abnormal;
    public bool IsOfflineFilter => _filter == DeviceFilter.Offline;

    public RelayCommand SetFilterAll { get; }
    public RelayCommand SetFilterMonitoring { get; }
    public RelayCommand SetFilterNotMonitoring { get; }
    public RelayCommand SetFilterAbnormal { get; }
    public RelayCommand SetFilterOffline { get; }

    public event Action<string>? DetailRequested;

    public event Action? ConnectRequested;

    /// <summary>批量操作的结果播报（状态栏用）。</summary>
    public event Action<string>? StatusHint;

    public RelayCommand OpenConnect { get; }
    public RelayCommand DisconnectSelected { get; }
    public RelayCommand StartSelected { get; }
    public RelayCommand StopSelected { get; }
    public RelayCommand StartAll { get; }
    public RelayCommand StopAll { get; }
    public RelayCommand ToggleAll { get; }

    private readonly Dictionary<string, DeviceRowViewModel> _rows = new();
    public ObservableCollectionFast<DeviceRowViewModel> Rows { get; } = new();

    public DevicesViewModel(ServicesHost host)
    {
        _host = host;
        _ui = Application.Current.Dispatcher;

        SetFilterAll = new RelayCommand(() => Filter = DeviceFilter.All);
        SetFilterMonitoring = new RelayCommand(() => Filter = DeviceFilter.Monitoring);
        SetFilterNotMonitoring = new RelayCommand(() => Filter = DeviceFilter.NotMonitoring);
        SetFilterAbnormal = new RelayCommand(() => Filter = DeviceFilter.Abnormal);
        SetFilterOffline = new RelayCommand(() => Filter = DeviceFilter.Offline);

        OpenConnect = new RelayCommand(() => ConnectRequested?.Invoke());
        DisconnectSelected = new RelayCommand(OnDisconnectSelected);
        StartSelected = new RelayCommand(() => RunBulk(rows => rows.ForEach(r => _host.Monitor.StartMonitor(r.Serial))));
        StopSelected = new RelayCommand(() => RunBulk(rows => rows.ForEach(r => _host.Monitor.StopMonitor(r.Serial))));
        StartAll = new RelayCommand(() => _host.Monitor.StartAll());
        StopAll = new RelayCommand(() => _host.Monitor.StopAll());
        ToggleAll = new RelayCommand(OnToggleAll);

        _host.Manager.DevicesChanged += QueueReconcile;
        _host.Manager.DeviceUpdated += serial => _ui.BeginInvoke(() => ApplyDeviceUpdate(serial));
        _host.Manager.DeviceStateChanged += serial => _ui.BeginInvoke(() => ApplyDeviceUpdate(serial));
        _host.Manager.DisconnectFinished += (ok, msg) => _ui.BeginInvoke(() => OnDisconnectOneFinished(ok, msg));
        _host.Monitor.HealthChanged += (s, h) => _ui.BeginInvoke(() =>
        {
            if (_rows.TryGetValue(s, out var row)) row.ApplyHealth(h);
            if (Filter == DeviceFilter.Abnormal) ApplyFilter();
            RaiseSummaryChanged();
        });
    }

    public int DeviceTotalCount => _host.Manager.AllDevices().Count;
    public int NormalCount => _host.Monitor.HealthSummary().Normal;
    public int WarningCount => _host.Monitor.HealthSummary().Warning;
    public int CriticalCount => _host.Monitor.HealthSummary().Critical;

    private void RaiseSummaryChanged()
    {
        OnPropertyChanged(nameof(DeviceTotalCount));
        OnPropertyChanged(nameof(NormalCount));
        OnPropertyChanged(nameof(WarningCount));
        OnPropertyChanged(nameof(CriticalCount));
    }

    public bool AnySelected => _rows.Values.Any(r => r.IsSelected);
    public bool AllSelected => _rows.Values.Count > 0 && _rows.Values.All(r => r.IsSelected);

    private void RunBulk(Action<List<DeviceRowViewModel>> action)
    {
        var selected = _rows.Values.Where(r => r.IsSelected).ToList();
        if (selected.Count == 0) return;
        action(selected);
        // 批量操作成功后清空勾选，避免对同一批设备反复操作
        foreach (var row in _rows.Values) row.IsSelected = false;
        Reconcile();
    }

    /// <summary>
    /// 断开勾选的网络设备：Android 走 adb disconnect，鸿蒙走 hdc kill -r（hdc 无单目标断开命令，
    /// 只能整服重启，代价在确认框里写明）。USB 设备只能拔线，在确认框里如实列出并跳过，
    /// 不做"看着断开了其实没断"的半截操作。
    /// </summary>
    private void OnDisconnectSelected()
    {
        var selected = _rows.Values.Where(r => r.IsSelected).ToList();
        if (selected.Count == 0)
        {
            MessageBox.Show("请先勾选要断开的设备。", "断开连接",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var targets = selected.Where(IsDisconnectable).ToList();
        var skipped = selected.Where(r => !IsDisconnectable(r)).ToList();

        if (targets.Count == 0)
        {
            MessageBox.Show(
                "选中的设备都无法通过软件断开：\n"
                + string.Join("\n", skipped.Select(r => "  · " + r.Serial + "：" + SkipReason(r)))
                + "\n\n只有网络设备（ip:port）具备断开入口，USB 设备请直接拔线。",
                "断开连接", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var lines = targets.Select(r => "  · " + r.Serial).ToList();
        lines.AddRange(skipped.Select(r => $"  - 跳过 {r.Serial}：{SkipReason(r)}"));

        var harmony = targets.Count(r => r.IsHarmony);
        var harmonyNote = harmony == 0
            ? ""
            : $"\n\n其中 {harmony} 台鸿蒙设备没有单目标断开命令，将改走 hdc kill -r 重启整个 hdc server："
              + "这会打断所有鸿蒙设备的在途采集，其余鸿蒙网络设备随后由自动 tconn 拉回，"
              + "被断开这台则从已知目标里摘掉、不再自动连回。\n";

        var confirm = MessageBox.Show(
            $"将断开以下 {targets.Count} 台网络设备：Android 先停止采集再下发 adb disconnect，"
            + "鸿蒙先 hdc kill -r 再复查该地址是否还在列表，逐条回报结果，确认后才把行置为离线：\n\n"
            + string.Join("\n", lines)
            + harmonyNote
            + "\n\n设备侧若仍在监听调试端口，之后可用「连接设备」连回。确定断开吗？",
            "断开连接", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        foreach (var row in targets)
        {
            // 先停采集再断链路：设备仍被判定为在线时 MonitorService 会把 Worker 拉回来
            _host.Monitor.StopMonitor(row.Serial);
        }
        _disconnectPending = targets.Count;
        _disconnectResults.Clear();
        foreach (var row in targets)
        {
            if (row.IsHarmony) _host.Manager.DisconnectHdc(row.Serial);
            else _host.Manager.DisconnectTcp(row.Serial);
        }
        foreach (var row in _rows.Values) row.IsSelected = false;
        Reconcile();
    }

    private int _disconnectPending;
    private readonly List<(bool Ok, string Message)> _disconnectResults = new();

    /// <summary>每台各回各的，攒齐一批再一次性播报，避免状态栏被逐条刷走。</summary>
    private void OnDisconnectOneFinished(bool ok, string message)
    {
        if (_disconnectPending == 0) return;
        _disconnectPending--;
        _disconnectResults.Add((ok, message));
        if (_disconnectPending > 0) return;
        var results = _disconnectResults.ToList();
        _disconnectResults.Clear();
        StatusHint?.Invoke(FormatBatchReport(results));
    }

    /// <summary>
    /// 只报"已确认断开"的台数：ok=true 在后端意味着复查过该地址确实不在 adb 列表里，
    /// 未成功的逐条附原文，不做"看起来都成功了"的合并。
    /// </summary>
    internal static string FormatBatchReport(IReadOnlyList<(bool Ok, string Message)> results)
    {
        var ok = results.Count(r => r.Ok);
        var failed = results.Where(r => !r.Ok).Select(r => r.Message).ToList();
        if (failed.Count == 0) return $"已断开 {ok} 台";
        if (ok == 0) return $"未断开任何设备：" + string.Join("；", failed);
        return $"已断开 {ok} 台；{failed.Count} 台未成功：" + string.Join("；", failed);
    }

    internal static bool IsDisconnectable(DeviceRowViewModel row) => DeviceManager.IsNetworkTarget(row.Serial);

    internal static string SkipReason(DeviceRowViewModel row)
        => row.IsHarmony
            ? "USB 鸿蒙设备：hdc 只有整服重启，请在设备侧关闭调试或拔线"
            : "USB 连接，请直接拔线";

    private void OnToggleAll()
    {
        var target = !AllSelected;
        foreach (var row in _rows.Values) row.IsSelected = target;
        OnPropertyChanged(nameof(AnySelected));
        OnPropertyChanged(nameof(AllSelected));
    }

    public void RowSelectionChanged(DeviceRowViewModel row)
    {
        OnPropertyChanged(nameof(AnySelected));
        OnPropertyChanged(nameof(AllSelected));
    }

    private void Reconcile()
    {
        var devices = _host.Manager.AllDevices();
        foreach (var d in devices)
        {
            if (!_rows.TryGetValue(d.Serial, out var row))
            {
                row = new DeviceRowViewModel(_host, d, RowSelectionChanged, serial => DetailRequested?.Invoke(serial));
                _rows[d.Serial] = row;
                row.IsSelected = false;
            }
            row.Sync(d);
        }
        foreach (var gone in _rows.Keys.Except(devices.Select(d => d.Serial)).ToList())
        {
            _rows.Remove(gone);
        }
        ApplyFilter();
        RaiseSummaryChanged();
    }

    private void QueueReconcile()
    {
        if (_reconcileQueued) return;
        _reconcileQueued = true;
        _ui.BeginInvoke(() =>
        {
            _reconcileQueued = false;
            Reconcile();
        });
    }

    private void ApplyDeviceUpdate(string serial)
    {
        var device = _host.Manager.Get(serial);
        if (device == null || !_rows.TryGetValue(serial, out var row))
        {
            QueueReconcile();
            return;
        }
        row.Sync(device);
        if (Filter is DeviceFilter.Monitoring or DeviceFilter.NotMonitoring or DeviceFilter.Offline)
            ApplyFilter();
        RaiseSummaryChanged();
    }

    private void ApplyFilter()
    {
        List<DeviceRowViewModel> visible;
        switch (_filter)
        {
            case DeviceFilter.Monitoring:
                visible = _rows.Values.Where(r => r.IsMonitoring).ToList();
                break;
            case DeviceFilter.NotMonitoring:
                visible = _rows.Values.Where(r => !r.IsMonitoring).ToList();
                break;
            case DeviceFilter.Abnormal:
                visible = _rows.Values.Where(r => r.Overall is StatusLevel.Warning or StatusLevel.Critical).ToList();
                break;
            case DeviceFilter.Offline:
                visible = _rows.Values.Where(r => r.Overall == StatusLevel.Offline).ToList();
                break;
            default:
                visible = _rows.Values.OrderBy(r => r.Serial).ToList();
                break;
        }
        Rows.Sync(visible.OrderBy(r => r.Serial).ToList());
        OnPropertyChanged(nameof(AnySelected));
        OnPropertyChanged(nameof(AllSelected));
    }
}

/// <summary>设备管理表格行。</summary>
public sealed class DeviceRowViewModel : ObservableObject
{
    private readonly ServicesHost _host;
    private readonly Action<DeviceRowViewModel> _selectionChanged;
    private readonly Action<string>? _detailRequested;

    public DeviceRowViewModel(ServicesHost host, Device device, Action<DeviceRowViewModel> selectionChanged, Action<string>? detailRequested = null)
    {
        _host = host;
        _selectionChanged = selectionChanged;
        _detailRequested = detailRequested;
        Serial = device.Serial;
        _isHarmony = device.Transport == DeviceTransportKind.Hdc;
        _nativeId = string.IsNullOrEmpty(device.NativeDeviceId)
            ? DeviceKeys.ToNativeId(device.Serial)
            : device.NativeDeviceId;
        DetailCommand = new RelayCommand(() => _detailRequested?.Invoke(Serial));
    }

    public string Serial { get; }
    public bool IsTcp => Serial.Contains(':');

    private readonly bool _isHarmony;
    private readonly string _nativeId;
    public bool IsHarmony => _isHarmony;
    public string PlatformLabel => _isHarmony ? "HarmonyOS" : "Android";
    public string SerialDisplay => _isHarmony ? _nativeId : Serial;

    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (!Set(ref _isSelected, value)) return;
            _selectionChanged(this);
        }
    }

    private string _model = "";
    private string _android = "";
    private AdbState _adbState = AdbState.Unknown;
    private CollectorState _collector = CollectorState.Stopped;
    private DeviceHealthStatus? _health;

    public string Model { get => _model; private set => Set(ref _model, value); }
    public string Android { get => _android; private set => Set(ref _android, value); }

    public bool IsMonitoring => _collector == CollectorState.Running || _collector == CollectorState.Error;
    public string MonitorText => IsMonitoring ? "监控中" : "未监控";

    public string ConnectionText => _adbState switch
    {
        AdbState.Connected => "已连接",
        AdbState.Offline => "离线",
        AdbState.Unauthorized => "未授权",
        _ => "未知",
    };

    public StatusLevel Overall
    {
        get
        {
            if (_adbState != AdbState.Connected) return StatusLevel.Offline;
            return _health?.Overall ?? StatusLevel.Unknown;
        }
    }

    public string HealthText => Overall switch
    {
        StatusLevel.Critical => "告警",
        StatusLevel.Warning => "警告",
        StatusLevel.Normal => "正常",
        StatusLevel.Unknown => "未知",
        _ => "离线",
    };

    public RelayCommand DetailCommand { get; } = null!;

    public void Sync(Device device)
    {
        _adbState = device.AdbState;
        _collector = device.CollectorState;
        var staticInfo = device.GetStaticInfo();
        Model = !string.IsNullOrEmpty(device.Model) ? device.Model : (staticInfo.Static?.Model ?? "--");
        var sysVer = device.IsHarmony ? device.OsVersion : device.AndroidVersion;
        Android = !string.IsNullOrEmpty(sysVer) ? sysVer : (staticInfo.Static?.AndroidVersion ?? "--");
        OnPropertyChanged(nameof(IsMonitoring));
        OnPropertyChanged(nameof(MonitorText));
        OnPropertyChanged(nameof(ConnectionText));
        OnPropertyChanged(nameof(Overall));
        OnPropertyChanged(nameof(HealthText));
    }

    public void ApplyHealth(DeviceHealthStatus? health)
    {
        _health = health;
        OnPropertyChanged(nameof(Overall));
        OnPropertyChanged(nameof(HealthText));
    }
}
