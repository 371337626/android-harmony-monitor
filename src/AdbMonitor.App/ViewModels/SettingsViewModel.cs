using System;
using System.Collections.Generic;
using System.Globalization;
using System.Diagnostics;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using AdbMonitor.Core;
using AdbMonitor.Core.Adb;
using AdbMonitor.Services;

namespace AdbMonitor.App.ViewModels;

/// <summary>设置中心（6 页导航 + 编辑副本 + 校验 + 保存/取消/恢复默认）。</summary>
public sealed class SettingsViewModel : ObservableObject, IDisposable
{
    private readonly ServicesHost _host;
    private readonly Dispatcher _ui;
    private readonly Func<string, CancellationToken, AdbPathResolution> _resolveAdb;
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _adbDetection;
    private int _adbDetectionVersion;
    private bool _closed;
    private bool _saved;

    public string[] ThemeLabels { get; } = { "跟随系统", "浅色", "深色" };
    public string[] ThemeValues { get; } = { "system", "light", "dark" };
    public int[] IntervalChoices { get; } = AppConfig.MonitorIntervalChoices;
    public int[] HistoryIntervalChoices { get; } = AppConfig.HistoryIntervalChoices;
    public int[] HistoryMaxChoices { get; } = AppConfig.HistoryMaxChoices;

    private int _tab;
    public int Tab
    {
        get => _tab;
        set
        {
            if (!Set(ref _tab, value)) return;
            for (int i = 0; i < 6; i++) OnPropertyChanged($"Tab{i}");
            OnPropertyChanged(nameof(PageTitle));
            OnPropertyChanged(nameof(PageDesc));
        }
    }

    private static readonly (string Title, string Desc)[] PageInfo =
    {
        ("外观", "调整应用主题和界面显示方式"),
        ("监控", "调整实时监控数据的刷新频率"),
        ("告警", "设置 CPU、内存和温度健康阈值"),
        ("历史", "历史采样、容量与清理"),
        ("系统", "系统级路径与单实例"),
        ("关于", "版本与运行信息"),
    };

    public string PageTitle => PageInfo[Tab].Title;
    public string PageDesc => PageInfo[Tab].Desc;
    public bool Tab0 => _tab == 0;
    public bool Tab1 => _tab == 1;
    public bool Tab2 => _tab == 2;
    public bool Tab3 => _tab == 3;
    public bool Tab4 => _tab == 4;
    public bool Tab5 => _tab == 5;

    public RelayCommand ShowTab0 { get; }
    public RelayCommand ShowTab1 { get; }
    public RelayCommand ShowTab2 { get; }
    public RelayCommand ShowTab3 { get; }
    public RelayCommand ShowTab4 { get; }
    public RelayCommand ShowTab5 { get; }
    public RelayCommand Save { get; }
    public RelayCommand Cancel { get; }
    public RelayCommand ResetDefaults { get; }
    public RelayCommand ClearHistory { get; }
    public RelayCommand ConnectHdc { get; }
    public RelayCommand BrowseAdb { get; }
    public RelayCommand DetectAdb { get; }
    public RelayCommand OpenAdbDownload { get; }

    // ---------- 编辑副本 ----------
    private int _themeIndex;
    public int ThemeIndex { get => _themeIndex; set { if (Set(ref _themeIndex, value)) { MarkDirty(); ApplyPreview(); } } }

    private int _intervalIndex = 1;
    public int IntervalIndex { get => _intervalIndex; set { if (Set(ref _intervalIndex, value)) MarkDirty(); } }

    private bool _historyEnabled;
    public bool HistoryEnabled { get => _historyEnabled; set { if (Set(ref _historyEnabled, value)) MarkDirty(); } }

    private int _historyIntervalIndex = 0;
    public int HistoryIntervalIndex { get => _historyIntervalIndex; set { if (Set(ref _historyIntervalIndex, value)) MarkDirty(); } }

    private int _historyMaxIndex = 1;
    public int HistoryMaxIndex { get => _historyMaxIndex; set { if (Set(ref _historyMaxIndex, value)) MarkDirty(); } }

    private int _cpuWarn = AppConfig.CpuWarning;
    public int CpuWarn { get => _cpuWarn; set { if (Set(ref _cpuWarn, value)) MarkDirty(); } }
    private int _cpuCrit = AppConfig.CpuCritical;
    public int CpuCrit { get => _cpuCrit; set { if (Set(ref _cpuCrit, value)) MarkDirty(); } }
    private int _memWarn = AppConfig.MemoryWarning;
    public int MemWarn { get => _memWarn; set { if (Set(ref _memWarn, value)) MarkDirty(); } }
    private int _memCrit = AppConfig.MemoryCritical;
    public int MemCrit { get => _memCrit; set { if (Set(ref _memCrit, value)) MarkDirty(); } }
    private int _tempWarn = AppConfig.CpuTempWarning;
    public int TempWarn { get => _tempWarn; set { if (Set(ref _tempWarn, value)) MarkDirty(); } }
    private int _tempCrit = AppConfig.CpuTempCritical;
    public int TempCrit { get => _tempCrit; set { if (Set(ref _tempCrit, value)) MarkDirty(); } }
    private int _gpuWarn = AppConfig.GpuTempWarning;
    public int GpuWarn { get => _gpuWarn; set { if (Set(ref _gpuWarn, value)) MarkDirty(); } }
    private int _gpuCrit = AppConfig.GpuTempCritical;
    public int GpuCrit { get => _gpuCrit; set { if (Set(ref _gpuCrit, value)) MarkDirty(); } }
    // 电池越低越坏：警告阈值高于告警阈值
    private int _batteryWarn = AppConfig.BatteryWarning;
    public int BatteryWarn { get => _batteryWarn; set { if (Set(ref _batteryWarn, value)) MarkDirty(); } }
    private int _batteryCrit = AppConfig.BatteryCritical;
    public int BatteryCrit { get => _batteryCrit; set { if (Set(ref _batteryCrit, value)) MarkDirty(); } }

    private string _adbPath = "";
    public string AdbPath
    {
        get => _adbPath;
        set
        {
            if (!Set(ref _adbPath, value)) return;
            MarkDirty();
            _adbDetection?.Cancel();
            _adbDetectionVersion++;
            AdbStatusText = "路径已修改，请重新检测；保存时会再次校验";
            DetectedAdbText = "";
            AdbDetecting = false;
        }
    }

    private string _adbStatusText = "尚未检测 ADB";
    public string AdbStatusText { get => _adbStatusText; private set => Set(ref _adbStatusText, value); }
    private string _detectedAdbText = "";
    public string DetectedAdbText { get => _detectedAdbText; private set => Set(ref _detectedAdbText, value); }
    private bool _adbDetecting;
    public bool AdbDetecting
    {
        get => _adbDetecting;
        private set
        {
            if (Set(ref _adbDetecting, value)) DetectAdb?.RaiseCanExecuteChanged();
        }
    }
    private bool _isSaving;
    public bool IsSaving
    {
        get => _isSaving;
        private set
        {
            if (!Set(ref _isSaving, value)) return;
            OnPropertyChanged(nameof(CanEditSettings));
            Save.RaiseCanExecuteChanged();
            BrowseAdb.RaiseCanExecuteChanged();
            DetectAdb.RaiseCanExecuteChanged();
            ResetDefaults.RaiseCanExecuteChanged();
        }
    }
    public bool CanEditSettings => !IsSaving && !_closed;
    private bool _isCommitting;
    public bool IsCommitting
    {
        get => _isCommitting;
        private set
        {
            if (Set(ref _isCommitting, value)) Cancel.RaiseCanExecuteChanged();
        }
    }

    // ---------- HarmonyOS / HDC ----------
    private bool _hdcEnabled = true;
    public bool HdcEnabled { get => _hdcEnabled; set { if (Set(ref _hdcEnabled, value)) MarkDirty(); } }

    private string _hdcPath = "";
    public string HdcPath { get => _hdcPath; set { if (Set(ref _hdcPath, value)) MarkDirty(); } }

    private string _hdcAddress = "";
    public string HdcAddress { get => _hdcAddress; set { if (Set(ref _hdcAddress, value)) MarkDirty(); } }

    /// <summary>只读：当前解析到的 hdc.exe 路径（加载设置时计算一次）。</summary>
    public string DetectedHdcText { get; private set; } = "";
    private bool _hdcConnecting;

    // ---------- 状态 ----------
    private bool _dirty;
    public bool Dirty { get => _dirty; private set { if (Set(ref _dirty, value)) OnPropertyChanged(nameof(DirtyText)); } }
    public string DirtyText => _dirty ? "有未保存的修改" : "已保存";
    public string SaveStateText => _dirty ? "有未保存的修改" : "";

    private string _errorText = "";
    public string ErrorText { get => _errorText; private set { if (Set(ref _errorText, value)) OnPropertyChanged(nameof(HasError)); } }
    public bool HasError => !string.IsNullOrEmpty(_errorText);

    private string _historyCountText = "--";
    public string HistoryCountText { get => _historyCountText; private set => Set(ref _historyCountText, value); }
    private string _historyMbText = "--";
    public string HistoryMbText { get => _historyMbText; private set => Set(ref _historyMbText, value); }

    public string SettingsPath => AppConfig.HistorySettingsPath;
    public string DbPath => AppConfig.HistoryDbPath;
    public string VersionText => "V" + (typeof(SettingsViewModel).Assembly.GetName().Version?.ToString(3) ?? "?");
    public string RuntimeText => "Windows / .NET 8 / WPF";

    private readonly string _originalTheme;

    public SettingsViewModel(ServicesHost host,
        Func<string, CancellationToken, AdbPathResolution>? resolveAdb = null)
    {
        _host = host;
        _ui = Application.Current.Dispatcher;
        _resolveAdb = resolveAdb ?? ((path, token) => AdbPathResolver.Resolve(path, token));
        _originalTheme = host.Settings.GetString("theme");

        ShowTab0 = new RelayCommand(() => Tab = 0);
        ShowTab1 = new RelayCommand(() => Tab = 1);
        ShowTab2 = new RelayCommand(() => Tab = 2);
        ShowTab3 = new RelayCommand(() => Tab = 3);
        ShowTab4 = new RelayCommand(() => Tab = 4);
        ShowTab5 = new RelayCommand(() => Tab = 5);
        Save = new RelayCommand(async () => await SaveAsync(), () => CanEditSettings);
        Cancel = new RelayCommand(OnCancel, () => !IsCommitting);
        ResetDefaults = new RelayCommand(OnResetDefaults, () => CanEditSettings);
        ClearHistory = new RelayCommand(OnClearHistory);
        ConnectHdc = new RelayCommand(OnConnectHdc);
        BrowseAdb = new RelayCommand(OnBrowseAdb, () => CanEditSettings);
        DetectAdb = new RelayCommand(async () => await DetectAdbAsync(), () => CanEditSettings && !AdbDetecting);
        OpenAdbDownload = new RelayCommand(OnOpenAdbDownload);

        // HDC 网络连接结果提示（仅响应从设置页发起的连接，避免干扰卡片重连）
        _host.Manager.ConnectFinished += OnHdcConnectFinished;

        LoadValues();
        RefreshHistoryStats();
        _ = DetectAdbAsync();
    }

    public event Action? SaveRequested;
    public event Action? CancelRequested;

    // ---------- 加载 / 收集 ----------

    private void LoadValues()
    {
        var s = _host.Settings;
        ThemeIndex = Array.IndexOf(ThemeValues, s.GetString("theme"));
        if (ThemeIndex < 0) ThemeIndex = 0;
        IntervalIndex = IndexOf(IntervalChoices, s.GetInt("monitor_interval"), 1);
        HistoryEnabled = s.GetBool("history_enabled");
        HistoryIntervalIndex = IndexOf(HistoryIntervalChoices, s.GetInt("history_interval"), 0);
        HistoryMaxIndex = IndexOf(HistoryMaxChoices, s.GetInt("history_max_records"), 1);
        CpuWarn = s.GetInt("cpu_warning");
        CpuCrit = s.GetInt("cpu_critical");
        MemWarn = s.GetInt("memory_warning");
        MemCrit = s.GetInt("memory_critical");
        TempWarn = s.GetInt("cpu_temp_warning");
        TempCrit = s.GetInt("cpu_temp_critical");
        GpuWarn = s.GetInt("gpu_temp_warning");
        GpuCrit = s.GetInt("gpu_temp_critical");
        BatteryWarn = s.GetInt("battery_warning");
        BatteryCrit = s.GetInt("battery_critical");
        AdbPath = s.GetString("adb_path");
        HdcEnabled = s.GetBool("hdc_enabled");
        HdcPath = s.GetString("hdc_path");
        HdcAddress = s.GetString("hdc_address");
        DetectedHdcText = HdcPathResolver.TryResolve(HdcPath, out var resolved)
            ? resolved
            : "未检测到 hdc.exe（可手动填写路径，或安装 DevEco Studio / command-line-tools）";
        OnPropertyChanged(nameof(DetectedHdcText));
        Dirty = false;
        ErrorText = "";
    }

    private static int IndexOf(int[] choices, int value, int fallback)
    {
        var i = Array.IndexOf(choices, value);
        return i < 0 ? fallback : i;
    }

    private Dictionary<string, object> Collect()
    {
        // 校验：温度 警告 < 告警
        if (TempWarn >= TempCrit || GpuWarn >= GpuCrit)
        {
            ErrorText = "告警温度必须高于警告温度（默认 90°C > 80°C）";
            return null!;
        }
        if (CpuWarn >= CpuCrit || MemWarn >= MemCrit)
        {
            ErrorText = "告警阈值必须大于警告阈值";
            return null!;
        }
        if (BatteryWarn <= BatteryCrit)
        {
            ErrorText = "电池电量越低越坏：告警阈值必须低于警告阈值（默认 10% < 30%）";
            return null!;
        }
        ErrorText = "";
        return new Dictionary<string, object>
        {
            ["theme"] = ThemeValues[ThemeIndex],
            ["monitor_interval"] = IntervalChoices[IntervalIndex],
            ["history_enabled"] = HistoryEnabled,
            ["history_interval"] = HistoryIntervalChoices[HistoryIntervalIndex],
            ["history_max_records"] = HistoryMaxChoices[HistoryMaxIndex],
            ["cpu_warning"] = CpuWarn,
            ["cpu_critical"] = CpuCrit,
            ["memory_warning"] = MemWarn,
            ["memory_critical"] = MemCrit,
            ["cpu_temp_warning"] = TempWarn,
            ["cpu_temp_critical"] = TempCrit,
            ["gpu_temp_warning"] = GpuWarn,
            ["gpu_temp_critical"] = GpuCrit,
            ["battery_warning"] = BatteryWarn,
            ["battery_critical"] = BatteryCrit,
            ["adb_path"] = (AdbPath ?? "").Trim(),
            ["hdc_enabled"] = HdcEnabled,
            ["hdc_path"] = (HdcPath ?? "").Trim(),
            ["hdc_address"] = (HdcAddress ?? "").Trim(),
        };
    }

    // ---------- 动作 ----------

    private void MarkDirty() => Dirty = true;

    private void ApplyPreview()
    {
        // 即时预览主题，保存时才持久化
        App.ApplyTheme(ThemeValues[ThemeIndex]);
    }

    public async Task SaveAsync()
    {
        if (!CanEditSettings) return;
        var data = Collect();
        if (data == null) return;
        _adbDetection?.Cancel();
        _adbDetectionVersion++;
        AdbDetecting = false;
        IsSaving = true;
        var token = _lifetime.Token;
        var path = (string)data["adb_path"];
        AdbStatusText = "正在校验 ADB 配置…";
        try
        {
            var resolution = await Task.Run(() => _resolveAdb(path, token), token);
            if (_closed || token.IsCancellationRequested) return;
            ShowAdbResolution(resolution);
            if (!resolution.IsAvailable && !string.IsNullOrWhiteSpace(path))
            {
                ErrorText = resolution.Error;
                return;
            }
            AdbStatusText = resolution.IsAvailable ? "正在等待在途命令完成并应用 ADB 配置…" : resolution.Error;
            await _host.ApplyAdbSettingsAsync(resolution, () => _ui.Invoke(() =>
            {
                token.ThrowIfCancellationRequested();
                if (_closed) throw new OperationCanceledException(token);
                IsCommitting = true;
                _host.Settings.Update(data);
                _saved = true;
                Dirty = false;
            }), token);
            if (_closed) return;
            ShowAdbResolution(resolution);
            RefreshHistoryStats();
            SaveRequested?.Invoke();
        }
        catch (OperationCanceledException) { }
        catch (Exception exc)
        {
            if (!_closed) ErrorText = exc.Message;
        }
        finally
        {
            if (!_closed)
            {
                IsCommitting = false;
                IsSaving = false;
            }
        }
    }

    private void OnCancel()
    {
        if (IsCommitting) return;
        DiscardChanges();
        CancelRequested?.Invoke();
    }

    public void DiscardChanges()
    {
        Dispose();
        if (!_saved) App.ApplyTheme(_originalTheme);
    }

    public async Task DetectAdbAsync()
    {
        if (!CanEditSettings) return;
        _adbDetection?.Cancel();
        _adbDetection = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var token = _adbDetection.Token;
        var request = ++_adbDetectionVersion;
        var path = AdbPath;
        AdbDetecting = true;
        AdbStatusText = "正在检测 ADB…";
        DetectedAdbText = "";
        try
        {
            var resolution = await Task.Run(() => _resolveAdb(path, token), token);
            if (_closed || request != _adbDetectionVersion || token.IsCancellationRequested) return;
            ShowAdbResolution(resolution);
        }
        catch (OperationCanceledException) { }
        catch (Exception exc)
        {
            if (!_closed && request == _adbDetectionVersion) AdbStatusText = $"ADB 检测失败：{exc.Message}";
        }
        finally
        {
            if (!_closed && request == _adbDetectionVersion) AdbDetecting = false;
        }
    }

    private void ShowAdbResolution(AdbPathResolution resolution)
    {
        AdbStatusText = resolution.IsAvailable ? $"ADB 可用 · 版本 {resolution.Version}" : resolution.Error;
        DetectedAdbText = string.IsNullOrEmpty(resolution.Path)
            ? "" : $"来源：{resolution.Source}\n{resolution.Path}";
    }

    private void OnBrowseAdb()
    {
        var picker = new OpenFileDialog
        {
            Title = "选择 adb.exe",
            Filter = "Android Debug Bridge (adb.exe)|adb.exe",
            CheckFileExists = true,
        };
        if (picker.ShowDialog() != true) return;
        AdbPath = picker.FileName;
        _ = DetectAdbAsync();
    }

    private void OnOpenAdbDownload()
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://developer.android.com/tools/releases/platform-tools") { UseShellExecute = true });
        }
        catch (Exception exc) { ErrorText = $"无法打开官方页面：{exc.Message}"; }
    }

    private void OnHdcConnectFinished(bool ok, string msg) => _ui.BeginInvoke(() =>
    {
        if (_closed || !_hdcConnecting) return;
        _hdcConnecting = false;
        MessageBox.Show(
            ok ? $"HDC 连接成功：{msg}" : $"HDC 连接失败：{msg}",
            "HarmonyOS 设备连接", MessageBoxButton.OK,
            ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
    });

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        _lifetime.Cancel();
        _adbDetection?.Cancel();
        _host.Manager.ConnectFinished -= OnHdcConnectFinished;
    }

    private void OnResetDefaults()
    {
        var d = AppConfig.DefaultSettings;
        ThemeIndex = Array.IndexOf(ThemeValues, d["theme"] as string ?? "dark");
        IntervalIndex = IndexOf(IntervalChoices, Convert.ToInt32(d["monitor_interval"]), 1);
        HistoryEnabled = Convert.ToBoolean(d["history_enabled"]);
        HistoryIntervalIndex = IndexOf(HistoryIntervalChoices, Convert.ToInt32(d["history_interval"]), 0);
        HistoryMaxIndex = IndexOf(HistoryMaxChoices, Convert.ToInt32(d["history_max_records"]), 1);
        CpuWarn = Convert.ToInt32(d["cpu_warning"]);
        CpuCrit = Convert.ToInt32(d["cpu_critical"]);
        MemWarn = Convert.ToInt32(d["memory_warning"]);
        MemCrit = Convert.ToInt32(d["memory_critical"]);
        TempWarn = Convert.ToInt32(d["cpu_temp_warning"]);
        TempCrit = Convert.ToInt32(d["cpu_temp_critical"]);
        GpuWarn = Convert.ToInt32(d["gpu_temp_warning"]);
        GpuCrit = Convert.ToInt32(d["gpu_temp_critical"]);
        BatteryWarn = Convert.ToInt32(d["battery_warning"]);
        BatteryCrit = Convert.ToInt32(d["battery_critical"]);
        AdbPath = Convert.ToString(d["adb_path"]) ?? "";
        HdcEnabled = Convert.ToBoolean(d["hdc_enabled"]);
        HdcPath = Convert.ToString(d["hdc_path"]) ?? "";
        HdcAddress = Convert.ToString(d["hdc_address"]) ?? "";
        ErrorText = "";
        MarkDirty();
    }

    private void OnConnectHdc()
    {
        var addr = (HdcAddress ?? "").Trim();
        if (string.IsNullOrEmpty(addr))
        {
            ErrorText = "请填写 HarmonyOS 设备地址，例如 192.0.2.13:5555（端口以设备“无线调试”页为准）";
            return;
        }
        if (!HdcEnabled)
        {
            ErrorText = "请先勾选“启用 HarmonyOS(HDC) 扫描”并保存，再连接设备";
            return;
        }
        ErrorText = "";
        // 以当前已保存的 HDC 配置发起连接（若刚修改路径/开关，请先点“保存”）
        _host.ApplyHdcSettings();
        _hdcConnecting = true;
        _host.Manager.ConnectHdc(addr);
    }

    private void OnClearHistory()
    {
        var (count, _) = _host.Monitor.HistoryStats();
        if (count == 0)
        {
            MessageBox.Show("当前没有任何历史记录。", "清除历史记录",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var result = MessageBox.Show(
            $"此操作会删除所有设备的历史记录（当前共 {count:N0} 条），删除后无法恢复。确定清除吗？",
            "清除历史记录", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (result != MessageBoxResult.Yes) return;
        _host.Monitor.ClearAllHistory();
        RefreshHistoryStats();
    }

    private void RefreshHistoryStats()
    {
        _ = Task.Run(() => _host.Monitor.HistoryStats()).ContinueWith(task =>
        {
            if (task.IsFaulted || task.IsCanceled) return;
            _ui.BeginInvoke(() =>
            {
                var (count, mb) = task.Result;
                if (_closed) return;
                HistoryCountText = count.ToString("N0", CultureInfo.InvariantCulture) + " 条";
                HistoryMbText = mb.ToString("0.00", CultureInfo.InvariantCulture) + " MB";
            });
        });
    }
}
