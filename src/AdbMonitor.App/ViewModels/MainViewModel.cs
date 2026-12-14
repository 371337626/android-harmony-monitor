using System;
using System.Windows;
using System.Windows.Threading;
using AdbMonitor.App.Views;

namespace AdbMonitor.App.ViewModels;

/// <summary>主窗口壳：顶部导航、主题、ADB 状态、汇总、状态栏。</summary>
public sealed class MainViewModel : ObservableObject
{
    private readonly ServicesHost _host;
    private readonly Dispatcher _ui;

    public MonitorViewModel Monitor { get; }
    public DevicesViewModel Devices { get; }

    private int _selectedTab; // 0=实时监控 1=设备管理
    public int SelectedTab
    {
        get => _selectedTab;
        set
        {
            if (!Set(ref _selectedTab, value)) return;
            OnPropertyChanged(nameof(IsMonitorTab));
            OnPropertyChanged(nameof(IsDevicesTab));
        }
    }

    public bool IsMonitorTab
    {
        get => _selectedTab == 0;
        set { if (value) SelectedTab = 0; }
    }
    public bool IsDevicesTab
    {
        get => _selectedTab == 1;
        set { if (value) SelectedTab = 1; }
    }
    public RelayCommand ShowMonitorTab { get; }
    public RelayCommand ShowDevicesTab { get; }
    public RelayCommand OpenSettings { get; }
    public RelayCommand SetLightTheme { get; }
    public RelayCommand SetDarkTheme { get; }

    public MainViewModel(ServicesHost host)
    {
        _host = host;
        _ui = Application.Current.Dispatcher;

        Monitor = new MonitorViewModel(host);
        Devices = new DevicesViewModel(host);

        ShowMonitorTab = new RelayCommand(() => SelectedTab = 0);
        ShowDevicesTab = new RelayCommand(() => SelectedTab = 1);
        OpenSettings = new RelayCommand(() => OpenSettingsCore());
        SetLightTheme = new RelayCommand(() => SetTheme("light"));
        SetDarkTheme = new RelayCommand(() => SetTheme("dark"));

        Monitor.SettingsRequested += () => _ui.BeginInvoke(OpenSettingsCore);
        Monitor.DetailRequested += serial => _ui.BeginInvoke(() => OpenDetailCore(serial));
        Monitor.HistoryRequested += serial => _ui.BeginInvoke(() => OpenHistoryCore(serial));
        Devices.DetailRequested += serial => _ui.BeginInvoke(() => OpenDetailCore(serial));
        Devices.ConnectRequested += () => _ui.BeginInvoke(OpenConnectCore);
        Devices.StatusHint += text => _ui.BeginInvoke(() => StatusText = text);

        _host.Manager.AvailabilityChanged += _ => _ui.BeginInvoke(UpdateTransportStatus);
        _host.Manager.HdcAvailabilityChanged += _ => _ui.BeginInvoke(UpdateTransportStatus);
        _host.Manager.RefreshFailed += msg => _ui.BeginInvoke(() =>
        {
            AdbStateText = "ADB 异常";
            AdbStateDot = "error";
            var hint = msg.Contains("could not read ok", StringComparison.OrdinalIgnoreCase)
                       || msg.Contains("cannot connect to daemon", StringComparison.OrdinalIgnoreCase)
                ? "ADB 异常：adb server 启动失败（可能被安全软件拦截）。请将 adb.exe 加入信任名单，或重启 adb 后重试"
                : "ADB 异常：请检查 adb 服务";
            Monitor.SetAdbText(hint);
            _ = msg;
        });
        _host.Settings.Changed += _ => _ui.BeginInvoke(OnSettingsChanged);

        _lastHdcEnabled = _host.Settings.GetBool("hdc_enabled");
        _lastHdcPath = _host.Settings.GetString("hdc_path");

        // 初始值
        UpdateTransportStatus();
        Monitor.SetRefreshInterval(_host.Settings.GetInt("monitor_interval"));
        HistoryEnabled = _host.Monitor.HistoryEnabled;
        Theme = _host.Settings.GetString("theme");
    }

    // ---------- 顶部状态 ----------
    private string _adbStateText = "设备服务检查中…";
    private string _adbStateDot = "unknown";
    private string _theme = "dark";
    private bool _lastHdcEnabled;
    private string _lastHdcPath = "";

    public string AdbStateText { get => _adbStateText; private set => Set(ref _adbStateText, value); }
    public string AdbStateDot { get => _adbStateDot; private set => Set(ref _adbStateDot, value); }

    /// <summary>聚合 ADB / HDC 两条传输链路的可用性，生成顶部状态。</summary>
    private void UpdateTransportStatus()
    {
        var m = _host.Manager;
        var adb = m.AdbAvailable;
        var hdcConfigured = m.HdcEnabled && m.Hdc != null;
        var hdc = m.HdcAvailableNow;

        string text;
        if (adb && hdc) text = "ADB 已连接 · HDC 已连接";
        else if (adb && hdcConfigured) text = "ADB 已连接 · HDC 不可用";
        else if (adb) text = "ADB 已连接 · HDC 未启用";
        else if (hdc) text = "ADB 不可用 · HDC 已连接";
        else if (hdcConfigured) text = "ADB 不可用 · HDC 不可用";
        else text = "ADB 不可用";

        AdbStateText = text;
        AdbStateDot = m.IsAvailable() ? "ok" : "error";
        Monitor.SetAdbText(text);
    }

    // ---------- 记录历史（MonitorView 顶部开关，透传到 MonitorService） ----------
    private bool _historyEnabled;
    public bool HistoryEnabled
    {
        get => _historyEnabled;
        set
        {
            if (!Set(ref _historyEnabled, value)) return;
            _host.Monitor.SetHistoryEnabled(value);
        }
    }

    public string Theme
    {
        get => _theme;
        private set
        {
            if (!Set(ref _theme, value)) return;
            OnPropertyChanged(nameof(IsLightTheme));
            OnPropertyChanged(nameof(IsDarkTheme));
        }
    }

    public bool IsLightTheme => Theme is "light" or "system";
    public bool IsDarkTheme => Theme == "dark";

    // ---------- 状态栏 ----------
    private string _statusText = "";
    public string StatusText { get => _statusText; set => Set(ref _statusText, value); }
    public string VersionText => "V" + (typeof(MainViewModel).Assembly.GetName().Version?.ToString(3) ?? "?");

    // ---------- 内部 ----------

    private void SetTheme(string theme)
    {
        var snapshot = _host.Settings.All();
        snapshot["theme"] = theme;
        _host.Settings.Update(snapshot);
    }

    private void OnSettingsChanged()
    {
        Theme = _host.Settings.GetString("theme");
        App.ApplyTheme(Theme);
        Monitor.SetRefreshInterval(_host.Settings.GetInt("monitor_interval"));
        // 同步设置里改动的“记录历史”开关（MonitorService 已先于本 VM 收到变更并更新状态）
        HistoryEnabled = _host.Monitor.HistoryEnabled;

        // HDC 启用开关或路径变更：热重建传输并立即重新发现，无需重启应用
        var newEnabled = _host.Settings.GetBool("hdc_enabled");
        var newPath = _host.Settings.GetString("hdc_path");
        if (newEnabled != _lastHdcEnabled || newPath != _lastHdcPath)
        {
            _lastHdcEnabled = newEnabled;
            _lastHdcPath = newPath;
            _host.ApplyHdcSettings();
            _ = _host.Manager.RefreshHdcAsync(forceRecovery: true);
            UpdateTransportStatus();
        }

        StatusText = "设置已更新";
    }

    private void OpenSettingsCore()
    {
        var dialog = new SettingsDialog(_host)
        {
            Owner = Application.Current.MainWindow,
        };
        dialog.ShowDialog();
    }

    private void OpenConnectCore()
    {
        var dialog = new ConnectDialog(_host)
        {
            Owner = Application.Current.MainWindow,
        };
        dialog.ShowDialog();
    }

    private void OpenDetailCore(string serial)
    {
        var dialog = new DetailDialog(_host, serial)
        {
            Owner = Application.Current.MainWindow,
        };
        dialog.ShowDialog();
    }

    private void OpenHistoryCore(string serial)
    {
        var dialog = new HistoryDialog(_host, serial)
        {
            Owner = Application.Current.MainWindow,
        };
        dialog.ShowDialog();
    }
}
