using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Threading;
using AdbMonitor.Core.Models;
using AdbMonitor.Services;

namespace AdbMonitor.App.ViewModels;

/// <summary>实时监控页：设备卡片网格 + 告警横幅 + summary + 空/加载/错误态。</summary>
public sealed class MonitorViewModel : ObservableObject
{
    private readonly ServicesHost _host;
    private readonly Dispatcher _ui;
    private bool _reconcileQueued;

    public MonitorViewModel(ServicesHost host)
    {
        _host = host;
        _ui = Application.Current.Dispatcher;

        Refresh = new RelayCommand(OnRefresh);
        DismissAlert = new RelayCommand(p => DismissAlertCore(p as string ?? ""));
        LocateAlert = new RelayCommand(p => _host.Manager.RaiseDeviceUpdated(p as string ?? ""));
        ShowWarningAlerts = new RelayCommand(() => RestoreAlerts(StatusLevel.Warning));
        ShowCriticalAlerts = new RelayCommand(() => RestoreAlerts(StatusLevel.Critical));
        OpenSettings = new RelayCommand(() => SettingsRequested?.Invoke());

        _host.Manager.DevicesChanged += QueueReconcile;
        _host.Manager.DeviceUpdated += serial => _ui.BeginInvoke(() => ApplyDeviceUpdate(serial));
        _host.Monitor.MetricsReceived += m => _ui.BeginInvoke(() => ApplyMetrics(m));
        _host.Monitor.HealthChanged += (s, h) => _ui.BeginInvoke(() => ApplyHealth(s, h));
        _host.Monitor.CollectorStateChanged += (s, st, err) => _ui.BeginInvoke(() => ApplyCollector(s, st, err));
        _host.Manager.AvailabilityChanged += ok => _ui.BeginInvoke(() =>
        {
            if (ok)
                QueueReconcile();
            OnPropertyChanged(nameof(IsAvailable));
        });
        _host.Manager.HdcAvailabilityChanged += ok => _ui.BeginInvoke(() =>
        {
            if (ok)
                QueueReconcile();
            OnPropertyChanged(nameof(IsAvailable));
        });
        _host.Manager.RefreshingChanged += refreshing => _ui.BeginInvoke(() =>
        {
            IsRefreshing = refreshing;
            if (refreshing) return;

            if (_host.Manager.IsAvailable())
                QueueReconcile();
            else
                ShowAdbError();
        });
        _host.Manager.RefreshFailed += _ => _ui.BeginInvoke(ShowAdbError);
    }

    public event Action? SettingsRequested;
    public event Action<string>? DetailRequested;
    public event Action<string>? HistoryRequested;
    public event Action<string>? LocateRequested;

    // ---------- 命令 ----------
    public RelayCommand Refresh { get; }
    public RelayCommand DismissAlert { get; }
    public RelayCommand LocateAlert { get; }
    public RelayCommand ShowWarningAlerts { get; }
    public RelayCommand ShowCriticalAlerts { get; }
    public RelayCommand OpenSettings { get; }

    // ---------- 页面状态 ----------
    private MonitorUiState _monitorState = MonitorUiState.Loading;
    public MonitorUiState MonitorState { get => _monitorState; set => Set(ref _monitorState, value); }

    private string _errorText = "";
    public string ErrorText { get => _errorText; set => Set(ref _errorText, value); }

    private bool _isRefreshing;
    public bool IsRefreshing
    {
        get => _isRefreshing;
        private set
        {
            if (!Set(ref _isRefreshing, value)) return;
            OnPropertyChanged(nameof(RefreshButtonText));
        }
    }
    public string RefreshButtonText => IsRefreshing ? "刷新中" : "刷新";

    public bool IsAvailable => _host.Manager.IsAvailable();

    // ---------- 集合 ----------
    private readonly Dictionary<string, DeviceCardViewModel> _cards = new();
    public ObservableCollectionFast<DeviceCardViewModel> Devices { get; } = new();

    /// <summary>实时监控页只展示已开启监控的设备卡片；未开启的不显示。</summary>
    public ObservableCollectionFast<DeviceCardViewModel> VisibleDevices { get; } = new();

    public bool ShowNoMonitoringHint => IsAvailable && Devices.Count > 0 && VisibleDevices.Count == 0;
    public int DiscoveredCount => Devices.Count;
    public bool HasDevices => Devices.Count > 0;

    private readonly HashSet<string> _dismissed = new();
    private readonly Dictionary<string, DeviceHealthStatus> _health = new();
    public ObservableCollectionFast<AlertItemViewModel> Alerts { get; } = new();

    // ---------- Summary ----------
    private int _totalDevices, _normalCount, _warningCount, _criticalCount;
    private string _refreshIntervalText = "--";
    private string _adbText = "ADB 检查中…";

    public int TotalDevices { get => _totalDevices; private set => Set(ref _totalDevices, value); }
    public int NormalCount { get => _normalCount; private set => Set(ref _normalCount, value); }
    public int WarningCount { get => _warningCount; private set => Set(ref _warningCount, value); }
    public int CriticalCount { get => _criticalCount; private set => Set(ref _criticalCount, value); }
    public string RefreshIntervalText { get => _refreshIntervalText; private set => Set(ref _refreshIntervalText, value); }
    public string AdbText { get => _adbText; private set => Set(ref _adbText, value); }

    // ---------- 内部 ----------

    public void SetAdbText(string text) => AdbText = text;
    public void SetRefreshInterval(double seconds) => RefreshIntervalText = seconds.ToString("0.#", CultureInfo.InvariantCulture) + " 秒";

    private void OnRefresh()
    {
        if (MonitorState == MonitorUiState.Error)
            MonitorState = MonitorUiState.Loading;
        _ = _host.Manager.RefreshAsync(forceRecovery: true);
    }

    private void RequestLocate(string serial)
    {
        if (!string.IsNullOrWhiteSpace(serial))
            LocateRequested?.Invoke(serial);
    }

    private void ShowAdbError()
    {
        ErrorText = "无法连接 ADB 服务。请确认 adb 已安装并在 PATH 中，然后重试。";
        RefreshState();
    }

    private void ReconcileDevices()
    {
        var devices = _host.Manager.AllDevices();
        foreach (var d in devices)
        {
            if (!_cards.TryGetValue(d.Serial, out var card))
            {
                card = new DeviceCardViewModel(_host, d);
                card.DetailRequested += serial => DetailRequested?.Invoke(serial);
                card.HistoryRequested += serial => HistoryRequested?.Invoke(serial);
                _cards[d.Serial] = card;
                Devices.Add(card);
            }
            card.Sync(d);
        }
        foreach (var gone in _cards.Keys.Except(devices.Select(d => d.Serial)).ToList())
        {
            Devices.Remove(_cards[gone]);
            _cards.Remove(gone);
        }
        TotalDevices = Devices.Count;
        RefreshVisibleDevices();
        RefreshState();
    }

    private void QueueReconcile()
    {
        if (_reconcileQueued) return;
        _reconcileQueued = true;
        _ui.BeginInvoke(() =>
        {
            _reconcileQueued = false;
            ReconcileDevices();
        });
    }

    private void ApplyDeviceUpdate(string serial)
    {
        var device = _host.Manager.Get(serial);
        if (device == null || !_cards.TryGetValue(serial, out var card))
        {
            QueueReconcile();
            return;
        }

        var wasMonitoring = card.IsMonitoring;
        card.Sync(device);
        if (wasMonitoring != card.IsMonitoring)
            RefreshVisibleDevices();
        RefreshState();
    }

    /// <summary>重建可见卡片列表：只保留已开启监控的设备。</summary>
    private void RefreshVisibleDevices()
    {
        var visible = Devices.Where(c => c.IsMonitoring).ToList();
        VisibleDevices.Sync(visible);
        TotalDevices = visible.Count;
        RecomputeSummary();
        OnPropertyChanged(nameof(ShowNoMonitoringHint));
        OnPropertyChanged(nameof(HasDevices));
        OnPropertyChanged(nameof(DiscoveredCount));
    }

    private void RefreshState()
    {
        if (VisibleDevices.Count > 0) { MonitorState = MonitorUiState.Normal; return; }
        if (!IsAvailable) { MonitorState = MonitorUiState.Error; return; }
        if (Devices.Count == 0) { MonitorState = MonitorUiState.Empty; return; }
        MonitorState = MonitorUiState.Normal;
    }

    private void ApplyMetrics(DeviceMetrics metrics)
    {
        if (_cards.TryGetValue(metrics.Serial, out var card)) card.ApplyMetrics(metrics);
    }

    private void ApplyHealth(string serial, DeviceHealthStatus? health)
    {
        if (health == null)
        {
            _health.Remove(serial);
            _dismissed.Remove(serial);
            if (_cards.TryGetValue(serial, out var cardClear)) cardClear.ApplyHealth(null);
            RecomputeAlerts();
            RecomputeSummary();
            return;
        }
        var levelChanged = !_health.TryGetValue(serial, out var previous) || previous.Overall != health.Overall;
        if (levelChanged)
            _dismissed.Remove(serial);
        _health[serial] = health;
        if (_cards.TryGetValue(serial, out var cardUpd)) cardUpd.ApplyHealth(health);
        if (levelChanged) RecomputeAlerts();
        RecomputeSummary();
    }

    private void ApplyCollector(string serial, CollectorState state, string error)
    {
        if (!_cards.TryGetValue(serial, out var card)) return;
        var wasMonitoring = card.IsMonitoring;
        card.ApplyCollector(state, error);
        if (wasMonitoring != card.IsMonitoring)
            RefreshVisibleDevices();
    }

    private void RecomputeSummary()
    {
        int normal = 0, warn = 0, crit = 0;
        foreach (var kv in _health)
        {
            if (!_cards.TryGetValue(kv.Key, out var card) || !card.IsMonitoring) continue;
            switch (kv.Value.Overall)
            {
                case StatusLevel.Normal: normal++; break;
                case StatusLevel.Warning: warn++; break;
                case StatusLevel.Critical: crit++; break;
            }
        }
        NormalCount = normal;
        WarningCount = warn;
        CriticalCount = crit;
    }

    private void RecomputeAlerts()
    {
        // 复算：CRITICAL 在前，WARNING 在后；已确认（dismissed）的序列不再显示
        var entries = new List<(string serial, StatusLevel level)>();
        foreach (var (serial, h) in _health)
        {
            if (h.Overall is StatusLevel.Critical or StatusLevel.Warning && !_dismissed.Contains(serial))
                entries.Add((serial, h.Overall));
        }
        entries.Sort((a, b) => b.level.CompareTo(a.level)); // Critical 在前，Warning 在后
        Alerts.Sync(entries.Select(e => new AlertItemViewModel(
            _host, e.serial, e.level, DismissAlertCore, RequestLocate)));
    }

    private void DismissAlertCore(string serial)
    {
        _dismissed.Add(serial);
        RecomputeAlerts();
    }

    private void RestoreAlerts(StatusLevel level)
    {
        _dismissed.ExceptWith(_health
            .Where(entry => entry.Value.Overall == level)
            .Select(entry => entry.Key));
        RecomputeAlerts();
    }
}
