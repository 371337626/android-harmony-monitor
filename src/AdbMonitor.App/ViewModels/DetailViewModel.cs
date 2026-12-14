using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using AdbMonitor.Core.Adb;
using AdbMonitor.Core.Collectors;
using AdbMonitor.Core.Models;
using AdbMonitor.Services;

namespace AdbMonitor.App.ViewModels;

/// <summary>详情弹窗（12 分类导航）。</summary>
public sealed class DetailViewModel : ObservableObject, IDisposable
{
    private readonly ServicesHost _host;
    private readonly Dispatcher _ui;
    private bool _disposed;
    private DetailSnapshot? _lastSnapshot;
    private PeripheralDetail? _lastPeripherals;
    private DetailChannelState _lastPeripheralsState;
    private long _pendingRefreshId;

    public string Serial { get; }
    /// <summary>标题区展示用原生设备标识（去 hdc: 前缀）。</summary>
    public string SerialDisplay => DeviceKeys.IsHdc(Serial) ? DeviceKeys.ToNativeId(Serial) : Serial;
    public bool IsHarmony => DeviceKeys.IsHdc(Serial);
    public string PlatformLabel => IsHarmony ? "HarmonyOS" : "Android";
    /// <summary>系统页导航项与页标题：跟随设备平台，鸿蒙不得显示"Android 系统"。</summary>
    public string SystemTabLabel => PlatformLabel + " 系统";
    public string Title { get; }

    private int _tab;
    public int Tab
    {
        get => _tab;
        set
        {
            if (!Set(ref _tab, value)) return;
            for (int i = 0; i < 12; i++) OnPropertyChanged($"Tab{i}");
        }
    }
    public bool Tab0 => _tab == 0;
    public bool Tab1 => _tab == 1;
    public bool Tab2 => _tab == 2;
    public bool Tab3 => _tab == 3;
    public bool Tab4 => _tab == 4;
    public bool Tab5 => _tab == 5;
    public bool Tab6 => _tab == 6;
    public bool Tab7 => _tab == 7;
    public bool Tab8 => _tab == 8;
    public bool Tab9 => _tab == 9;
    public bool Tab10 => _tab == 10;
    public bool Tab11 => _tab == 11;

    public RelayCommand ShowTab0 { get; }
    public RelayCommand ShowTab1 { get; }
    public RelayCommand ShowTab2 { get; }
    public RelayCommand ShowTab3 { get; }
    public RelayCommand ShowTab4 { get; }
    public RelayCommand ShowTab5 { get; }
    public RelayCommand ShowTab6 { get; }
    public RelayCommand ShowTab7 { get; }
    public RelayCommand ShowTab8 { get; }
    public RelayCommand ShowTab9 { get; }
    public RelayCommand ShowTab10 { get; }
    public RelayCommand ShowTab11 { get; }
    public RelayCommand RefreshNow { get; }
    public RelayCommand Close { get; }
    public RelayCommand CopyAllCommand { get; }
    /// <summary>音量页默认只给常用 6 路，其余按"展开全部"取。</summary>
    public RelayCommand ToggleVolumeScope { get; }

    public LabelValueCollection OverviewItems { get; } = new();
    public LabelValueCollection CpuItems { get; } = new();
    public LabelValueCollection MemoryItems { get; } = new();
    public LabelValueCollection TemperatureItems { get; } = new();
    public LabelValueCollection DisplayGpuItems { get; } = new();
    public LabelValueCollection BatteryStorageItems { get; } = new();
    public LabelValueCollection NetworkItems { get; } = new();
    public LabelValueCollection SystemItems { get; } = new();
    public LabelValueCollection HardwareItems { get; } = new();
    public LabelValueCollection CameraItems { get; } = new();
    public LabelValueCollection MicrophoneItems { get; } = new();
    public ObservableCollection<VolumeRow> VolumeItems { get; } = new();

    private bool _allVolumes;
    public bool ShowAllVolumes
    {
        get => _allVolumes;
        private set
        {
            if (!Set(ref _allVolumes, value)) return;
            OnPropertyChanged(nameof(VolumeScopeText));
            RenderVolumes(_lastPeripherals, _lastPeripheralsState);
        }
    }
    public string VolumeScopeText => _allVolumes ? "收起，只看常用 6 路" : "展开全部";

    /// <summary>存储页默认只列用户可见挂载点，其余按"展开全部"取（与音量页同一套交互）。</summary>
    public RelayCommand TogglePartitionScope { get; } = null!;

    private bool _allPartitions;
    public bool ShowAllPartitions
    {
        get => _allPartitions;
        private set
        {
            if (!Set(ref _allPartitions, value)) return;
            OnPropertyChanged(nameof(PartitionScopeText));
            if (_lastSnapshot != null) Render(_lastSnapshot);
        }
    }
    public string PartitionScopeText => _allPartitions ? "收起，只看关键分区" : "展开全部";

    /// <summary>
    /// 有没有可展开/可收起的东西。鸿蒙那两块板 df 里没有 apex 镜像行，
    /// 若默认口径与展开口径一模一样，按钮点了当然"下面数据没变化"——那就别摆一个按了没反应的按钮。
    /// </summary>
    public bool PartitionScopeVisible
    {
        get => _partitionScopeVisible;
        private set => Set(ref _partitionScopeVisible, value);
    }
    private bool _partitionScopeVisible;

    public DetailViewModel(ServicesHost host, string serial)
    {
        _host = host;
        _ui = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        Serial = serial;
        Title = SerialDisplay;
        var device = host.Manager.Get(serial);
        if (device != null)
        {
            var st = device.GetStaticInfo();
            if (!string.IsNullOrEmpty(device.Model)) Title = $"{device.Model} · {SerialDisplay}";
            else if (st.Static != null && !string.IsNullOrEmpty(st.Static.Model)) Title = $"{st.Static.Model} · {SerialDisplay}";
        }

        ShowTab0 = new RelayCommand(() => Tab = 0);
        ShowTab1 = new RelayCommand(() => Tab = 1);
        ShowTab2 = new RelayCommand(() => Tab = 2);
        ShowTab3 = new RelayCommand(() => Tab = 3);
        ShowTab4 = new RelayCommand(() => Tab = 4);
        ShowTab5 = new RelayCommand(() => Tab = 5);
        ShowTab6 = new RelayCommand(() => Tab = 6);
        ShowTab7 = new RelayCommand(() => Tab = 7);
        ShowTab8 = new RelayCommand(() => Tab = 8);
        ShowTab9 = new RelayCommand(() => Tab = 9);
        ShowTab10 = new RelayCommand(() => Tab = 10);
        ShowTab11 = new RelayCommand(() => Tab = 11);
        ToggleVolumeScope = new RelayCommand(() => ShowAllVolumes = !ShowAllVolumes);
        TogglePartitionScope = new RelayCommand(() => ShowAllPartitions = !ShowAllPartitions);
        RefreshNow = new RelayCommand(() =>
        {
            // 信号唤醒采集线程立即跑一轮：不重启 worker、不清除旧数据，避免刷新空窗
            if (IsRefreshing) return;
            IsRefreshing = true;
            _pendingRefreshId = _host.Detail.RefreshNow(Serial);
        });
        Close = new RelayCommand(() => CloseRequested?.Invoke());
        CopyAllCommand = new RelayCommand(CopyAll);

        _host.Detail.SnapshotReady += OnSnapshot;
        _host.Detail.StaticReady += OnStatic;
    }

    public event Action? CloseRequested;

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
    public string RefreshButtonText => IsRefreshing ? "刷新中" : "立即刷新";

    // ---------- 概览 4 宫格 ----------
    private string _cpuUsage = "--";
    private string _cpuSub = "";
    private string _memUsage = "--";
    private string _memSub = "";
    private string _cpuTemp = "--";
    private string _cpuTempSub = "状态未知";
    private string _gpuTemp = "--";
    private string _gpuTempSub = "";

    public string CpuUsage { get => _cpuUsage; private set => Set(ref _cpuUsage, value); }
    public string CpuSub { get => _cpuSub; private set => Set(ref _cpuSub, value); }
    public string MemUsage { get => _memUsage; private set => Set(ref _memUsage, value); }
    public string MemSub { get => _memSub; private set => Set(ref _memSub, value); }
    public string CpuTemp { get => _cpuTemp; private set => Set(ref _cpuTemp, value); }
    public string CpuTempSub { get => _cpuTempSub; private set => Set(ref _cpuTempSub, value); }
    public string GpuTemp { get => _gpuTemp; private set => Set(ref _gpuTemp, value); }
    public string GpuTempSub { get => _gpuTempSub; private set => Set(ref _gpuTempSub, value); }

    // ---------- 概览总结卡（第 2 行） ----------
    private string _cpuModel = "--";
    private string _cpuModelSub = "平台型号";
    private string _memCapacity = "--";
    private string _memCapacitySub = "--";
    private string _memRemain = "--";
    private string _battery = "--";
    private string _batterySub = "电量";

    public string CpuModel { get => _cpuModel; private set => Set(ref _cpuModel, value); }
    public string CpuModelSub { get => _cpuModelSub; private set => Set(ref _cpuModelSub, value); }
    public string MemCapacity { get => _memCapacity; private set => Set(ref _memCapacity, value); }
    public string MemCapacitySub { get => _memCapacitySub; private set => Set(ref _memCapacitySub, value); }
    public string MemRemain { get => _memRemain; private set => Set(ref _memRemain, value); }
    public string Battery { get => _battery; private set => Set(ref _battery, value); }
    public string BatterySub { get => _batterySub; private set => Set(ref _batterySub, value); }

    // ---------- 温度刻度 ----------
    public double CurrentTempC { get; private set; } = double.NaN;
    private double _tempScaleWidth;
    public Thickness TempPointerMargin { get; private set; } = new(0);
    public double TempFillWidth { get; private set; }
    public string TempPointerText => double.IsNaN(CurrentTempC) ? "--"
        : CurrentTempC.ToString("0.0", CultureInfo.InvariantCulture) + "°C · "
          + Math.Round(Math.Clamp(CurrentTempC / 120.0, 0.0, 1.0) * 100) + "%";

    /// <summary>按刻度条实际宽度把指针定位到 0-120°C 的对应位置（中心对齐）。</summary>
    public void UpdateTempPointer(double width)
    {
        _tempScaleWidth = width;
        var pct = double.IsNaN(CurrentTempC) ? 0.0 : Math.Clamp(CurrentTempC / 120.0, 0.0, 1.0);
        const double pointerWidth = 100;
        var left = Math.Clamp(width * pct - pointerWidth / 2, 0, Math.Max(0, width - pointerWidth));
        TempPointerMargin = new Thickness(left, -26, 0, 0);
        TempFillWidth = Math.Clamp(width * pct, 0, width);
        OnPropertyChanged(nameof(TempPointerMargin));
        OnPropertyChanged(nameof(TempFillWidth));
        OnPropertyChanged(nameof(TempPointerText));
    }
    public string TempWarningText => $"警告 ≥{_host.Settings.GetInt("cpu_temp_warning")}°C";
    public string TempCriticalText => $"告警 ≥{_host.Settings.GetInt("cpu_temp_critical")}°C";
    public string ProtectionText { get; private set; } = "未读取到设备保护阈值";
    public string TempBadgeText { get; private set; } = "未知";
    /// <summary>顶部状态线：与设备卡片同一规则（离线优先，其次健康聚合等级）。</summary>
    public StatusLevel OverallLevel { get; private set; } = StatusLevel.Unknown;
    public StatusLevel TempBadgeLevel { get; private set; } = StatusLevel.Unknown;
    public StatusLevel GpuBadgeLevel { get; private set; } = StatusLevel.Unknown;
    public StatusLevel CpuUsageLevel { get; private set; } = StatusLevel.Unknown;
    public StatusLevel MemUsageLevel { get; private set; } = StatusLevel.Unknown;
    public StatusLevel BatteryLevel { get; private set; } = StatusLevel.Unknown;
    public StatusLevel MemRemainLevel => MemUsageLevel;
    public string LastRefreshText { get; private set; } = "--";

    public void RaiseTempProperties()
    {
        OnPropertyChanged(nameof(CurrentTempC));
        OnPropertyChanged(nameof(TempWarningText));
        OnPropertyChanged(nameof(TempCriticalText));
        OnPropertyChanged(nameof(ProtectionText));
        OnPropertyChanged(nameof(TempBadgeText));
        OnPropertyChanged(nameof(TempBadgeLevel));
        OnPropertyChanged(nameof(GpuBadgeLevel));
        OnPropertyChanged(nameof(LastRefreshText));
        OnPropertyChanged(nameof(TempPointerText));
    }

    // ---------- 数据刷新 ----------

    private void OnSnapshot(string serial, DetailSnapshot snap)
    {
        if (_disposed || serial != Serial) return;
        _ui.BeginInvoke(() =>
        {
            if (_disposed) return;
            Render(snap);
            if (!snap.Online || snap.CompletedRefreshId >= _pendingRefreshId)
                IsRefreshing = false;
        });
    }

    private void OnStatic(string serial, StaticInfo? st, SystemDetail? sys)
    {
        if (_disposed || serial != Serial) return;
        _ui.BeginInvoke(() =>
        {
            if (!_disposed) RenderStatic(st, sys);
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _host.Detail.SnapshotReady -= OnSnapshot;
        _host.Detail.StaticReady -= OnStatic;
    }

    private void RenderStatic(StaticInfo? st, SystemDetail? sys)
    {
        if (st == null)
        {
            // 早先这里直接 return：静态信息没采到时，系统页与硬件页整页空白且不给任何说明，
            // 用户分不清"这台设备没这些信息"和"这次没读到"
            HardwareItems.Clear();
            SystemItems.Clear();
            CpuModel = "--";
            var note = MissingText(DetailChannel.StaticInfo);
            HardwareItems.Add(new LabelValue("数据状态", note));
            SystemItems.Add(new LabelValue("数据状态", note));
            return;
        }
        HardwareItems.Clear();
        CpuModel = string.IsNullOrEmpty(st.SocModel)
            ? (string.IsNullOrEmpty(st.Model) ? "--" : st.Model)
            : st.SocModel;
        // 硬件页与系统页同一个出口：空串在界面上是一片空白，用户分不清"这台机器没这项"和"这次没读到"
        HardwareItems.Add(new LabelValue("制造商", ValueOrDash(st.Manufacturer)));
        HardwareItems.Add(new LabelValue("型号", ValueOrDash(st.Model)));
        HardwareItems.Add(new LabelValue("产品名", ValueOrDash(st.ProductName)));
        HardwareItems.Add(new LabelValue("设备名", ValueOrDash(st.Device)));
        HardwareItems.Add(new LabelValue("主板", ValueOrDash(st.Board)));
        HardwareItems.Add(new LabelValue("硬件平台", ValueOrDash(st.Hardware)));
        HardwareItems.Add(new LabelValue("SoC", ValueOrDash(st.SocModel)));
        HardwareItems.Add(new LabelValue("ABI", ValueOrDash(st.AbiList)));
        HardwareItems.Add(new LabelValue("CPU 架构", ValueOrDash(st.Abi)));
        HardwareItems.EndUpdate();
        RenderPeripherals(_lastPeripherals, _lastPeripheralsState);
        if (sys != null)
        {
            SystemItems.Clear();
            // 取不到统一显示 "--"：这些字段原先传的是裸字符串，空值在界面上是一片空白，
            // 用户分不清"这台机器没这项"和"这次没读到"
            SystemItems.Add(new LabelValue(IsHarmony ? "系统版本" : "Android 版本", ValueOrDash(sys.AndroidVersion)));
            SystemItems.Add(new LabelValue(IsHarmony ? "API 版本" : "SDK", ValueOrDash(sys.SdkVersion)));
            // 版本号 = Android 的 android.os.Build.DISPLAY / 鸿蒙的 const.product.software.version，
            // 也就是"关于手机"给用户看的那一行；它和下一行 Build(ro.build.id) 是两个不同的值
            SystemItems.Add(new LabelValue("版本号", ValueOrDash(sys.DisplayVersion)));
            SystemItems.Add(new LabelValue("Build", ValueOrDash(sys.BuildId)));
            SystemItems.Add(new LabelValue("安全补丁", ValueOrDash(sys.SecurityPatch)));
            SystemItems.Add(new LabelValue("构建类型", ValueOrDash(sys.BuildType)));
            SystemItems.Add(new LabelValue("内核", ValueOrDash(sys.Kernel)));
            SystemItems.Add(new LabelValue("SELinux", ValueOrDash(sys.Selinux)));
            SystemItems.Add(new LabelValue("开机时长", ValueOrDash(sys.UptimeText)));
            SystemItems.Add(new LabelValue("时区", ValueOrDash(sys.Timezone)));
            SystemItems.Add(new LabelValue("语言", ValueOrDash(sys.Language)));
            SystemItems.Add(new LabelValue("设备时间", ValueOrDash(sys.DeviceTime)));
            // 固件信息按决策放系统页。取不到的整行不显示，不是显示成 "--"：
            // ro.bootloader 实测就是字面 unknown、const.product.build.date 实测是 default，
            // 这类构建期没填的槽位上屏等于把占位串说成设备信息。
            AddWhenKnown("指纹", st.Fingerprint);
            AddWhenKnown("增量版本", st.Incremental);
            AddWhenKnown("构建时间", st.BuildDate);
            AddWhenKnown("构建用户", st.BuildUser);
            AddWhenKnown("构建主机", st.BuildHost);
            AddWhenKnown("Bootloader", st.Bootloader);
            AddWhenKnown("验证启动状态", st.VerifiedBootState);
            AddWhenKnown("可调试", FormatFlag(st.Debuggable, "是（userdebug/eng 构建）", "否"));
            AddWhenKnown("ADB 授权", FormatFlag(st.AdbSecure, "需设备授权", "不需要授权"));
            AddWhenKnown("API 次要版本", st.ApiMinorVersion);
            AddWhenKnown("API 补丁版本", st.ApiPatchVersion);
            AddWhenKnown("Ark 运行时版本", st.ArkVersion);
            AddWhenKnown("首个 API 版本", st.FirstApiVersion);
            SystemItems.EndUpdate();
        }

        void AddWhenKnown(string label, string value)
        {
            if (!string.IsNullOrWhiteSpace(value)) SystemItems.Add(new LabelValue(label, value));
        }
    }

    /// <summary>"1"/"0" 这类开关属性转成可读值；原值不是 0/1 时照原样显示，不猜含义。</summary>
    private static string FormatFlag(string raw, string whenOne, string whenZero) => raw.Trim() switch
    {
        "1" => whenOne,
        "0" => whenZero,
        _ => raw.Trim(),
    };

    private static string F(double? v, string fmt = "0.#") => v == null ? "--" : v.Value.ToString(fmt, CultureInfo.InvariantCulture);

    /// <summary>
    /// 带单位的取值。无数据只写 "--"，不拼出 "--%"、"--°C"、"-- mV" 这种
    /// "有单位却没数"的串——按字面读标签的人会把 --% 当成一个可疑的百分比。
    /// </summary>
    private static string U(double? v, string unit, string fmt = "0.#")
        => v == null ? "--" : v.Value.ToString(fmt, CultureInfo.InvariantCulture) + unit;

    /// <summary>GPU 频率"当前 / 上限"：两个都没有就不带 MHz 单位。</summary>
    private static string GpuFreqText(GpuDetail gpu)
        => gpu.CurMhz == null && gpu.MaxMhz == null
            ? "--"
            : $"{F(gpu.CurMhz, "0")} / {F(gpu.MaxMhz, "0")} MHz";

    /// <summary>汇总行末尾补上设备节点：/data 从分区列表移到了汇总行，df 独有的 /dev/block/* 不能丢。</summary>
    private static string DeviceSuffix(StorageRow r)
        => r.Filesystem.StartsWith("/dev/", StringComparison.OrdinalIgnoreCase) ? $" · {r.Filesystem}" : "";

    /// <summary>
    /// Filesystem 列是路径而非 /dev/ 设备时，这一行是别的挂载点的同一份容量（hmdfs、bind mount），
    /// 数字与父挂载完全相同，默认再列一遍会被当成额外空间甚至被相加，所以收起；
    /// 展开时以"与 X 同一文件系统"的形式给出出处。找不到父挂载就留着，不能假装它是重复的。
    /// </summary>
    private static string? RepeatedMountOf(StorageRow r, IReadOnlyList<StorageRow> rows)
    {
        var fs = r.Filesystem;
        if (fs.Length == 0 || fs.StartsWith("/dev/", StringComparison.OrdinalIgnoreCase)) return null;
        // 文件系统列写的是另一个挂载点下的路径 = 同一份容量的 bind mount（例如 /mnt/hmdfs/*）
        return rows.FirstOrDefault(x => x.Mount is not ("/" or "") && x.Mount != r.Mount
            && fs.StartsWith(x.Mount + "/", StringComparison.OrdinalIgnoreCase))?.Mount;
    }

    private static bool SharesShownPool(StorageRow r, IReadOnlyList<StorageRow> rows)
        => RepeatedMountOf(r, rows) != null;

    /// <summary>
    /// apex/bootstrap-apex 挂载点：Android 15 上一台设备 <c>df -k</c> 过滤 tmpfs 后仍有 51 行，
    /// 其中 40 行是这些 loop/dm 承载的**只读系统镜像**，使用率普遍 96–100%。
    /// 整页铺出来会被读成"磁盘快满了"，而它们既不是用户数据也不会被用户填满。
    /// 只按挂载点前缀滤，不动 /vendor、/metadata 这类真实分区——没资格替设备断定哪些分区不重要。
    /// </summary>
    private static bool IsReadOnlyApexImage(StorageRow row) =>
        row.Mount.StartsWith("/apex/", StringComparison.Ordinal)
        || row.Mount.StartsWith("/bootstrap-apex/", StringComparison.Ordinal);

    /// <summary>
    /// 分区列表口径。默认收起两类：apex 只读镜像、以及同一文件系统的重复挂载点；
    /// "展开全部"两类都给（重复挂载点带"与 X 同一文件系统"标注，免得有人把它们相加当总容量）。
    /// 返回的 Shown 每项带一个可选的"重复自哪个挂载点"。
    /// </summary>
    public static (List<(StorageRow Row, string? RepeatedFrom)> Shown, int PooledHidden, int SystemHidden)
        PartitionScope(IReadOnlyList<StorageRow> rows, bool showAll)
    {
        var annotated = rows.Select(r => (Row: r, RepeatedFrom: RepeatedMountOf(r, rows))).ToList();
        var pooledHidden = annotated.Count(x => x.RepeatedFrom != null);
        if (showAll) return (annotated, 0, 0);   // 展开 = df 原样全给，两类隐藏都归零
        var visible = annotated.Where(x => x.RepeatedFrom == null && !IsReadOnlyApexImage(x.Row)).ToList();
        if (visible.Count == 0) return (annotated, 0, 0);   // 不能为了整洁把整页清空
        var apexHidden = annotated.Count - visible.Count - pooledHidden;
        return (visible, pooledHidden, apexHidden);
    }

    /// <summary>
    /// screen_brightness 是 0–255 的原始索引，不是百分比：实测值 130，
    /// 早先直接拼 "%" 会显示成"130%"。设备没上报上限时按默认 255 折算并写明，
    /// 不把 255 冒充成设备返回值。
    /// </summary>
    private static string FormatBrightness(DisplayDetail display)
    {
        if (display.Brightness == null) return "--";
        var raw = display.Brightness.Value;
        var max = display.BrightnessMax;
        var used = max ?? 255;
        if (used <= 0) used = 255;
        var percent = (int)Math.Round(raw * 100.0 / used);
        return max == null
            ? $"{raw}/{used}（{percent}%，上限未上报，按默认 255）"
            : $"{raw}/{used}（{percent}%）";
    }

    private static string FormatFrequencyBand(int mhz)
    {
        var band = mhz switch
        {
            >= 2400 and < 2500 => "2.4 GHz",
            >= 5150 and <= 5850 => "5 GHz",
            >= 5925 and <= 7125 => "6 GHz",
            _ => "其他频段",
        };
        return $"{mhz} MHz（{band}）";
    }

    private void CopyAll()
    {
        var items = Tab switch
        {
            0 => OverviewItems,
            1 => CpuItems,
            2 => MemoryItems,
            3 => TemperatureItems,
            4 => DisplayGpuItems,
            5 => BatteryStorageItems,
            6 => NetworkItems,
            7 => SystemItems,
            8 => HardwareItems,
            9 => CameraItems,
            10 => MicrophoneItems,
            _ => OverviewItems
        };
        var sb = new System.Text.StringBuilder();
        if (Tab == 11)
        {
            // 音量页是比例条列表，不是 LabelValue，单独成行："媒体: 9 / 15 · 扬声器（speaker）· 未静音"
            foreach (var v in VolumeItems) sb.AppendLine(v.CopyText);
            System.Windows.Clipboard.SetText(sb.ToString());
            return;
        }
        foreach (var it in items)
            sb.AppendLine($"{it.Label}: {it.Value}");
        System.Windows.Clipboard.SetText(sb.ToString());
    }

    private void Render(DetailSnapshot snap)
    {
        snap = MergeSnapshot(_lastSnapshot, snap);
        _lastSnapshot = snap;
        LastRefreshText = "更新于 " + (string.IsNullOrEmpty(snap.Timestamp) ? "--" : snap.Timestamp);

        // 概览：等级一律取 MonitorService 的权威健康状态（带阈值滞回）
        var health = _host.Monitor.GetHealth(Serial);
        var cpu = snap.Cpu;
        CpuUsage = U(cpu?.TotalUsage, "%", "0");
        CpuUsageLevel = ResolveLevel(health?.Cpu, cpu?.TotalUsage, "cpu_warning", "cpu_critical");
        CpuSub = cpu != null ? $"{cpu.CoreCount} 核" : "--";
        var mem = snap.Memory;
        MemUsage = U(mem?.UsagePercent, "%", "0");
        MemUsageLevel = ResolveLevel(health?.Memory, mem?.UsagePercent, "memory_warning", "memory_critical");
        MemSub = mem == null ? "--" : $"{((mem.TotalMb - mem.AvailableMb) / 1024.0):0.0#} / {mem.TotalMb / 1024.0:0.0#} G";
        MemRemain = mem == null ? "--" : $"{mem.AvailableMb / 1024.0:0.0#} G";
        MemCapacity = mem == null ? "--" : $"{mem.TotalMb / 1024.0:0.0#} G";
        MemCapacitySub = mem == null ? "--" : "类型/颗粒型号：当前接口未提供";
        Battery = IsBatteryAbsent(snap.Battery) ? "未接电池" : U(snap.Battery?.Level, "%", "0");
        BatteryLevel = ResolveLevel(health?.Battery, snap.Battery?.Level, "battery_warning", "battery_critical", lowerIsWorse: true);
        var temp = snap.Temperature;
        CpuTemp = U(temp?.CpuL, "°C", "0.0");
        GpuTemp = U(temp?.Gpu, "°C", "0.0");
        var gpu = snap.Gpu;
        GpuTempSub = gpu?.Renderer ?? "--";
        TempBadgeLevel = ResolveLevel(health?.CpuTemp, temp?.CpuL, "cpu_temp_warning", "cpu_temp_critical");
        CpuTempSub = TempLevelText(TempBadgeLevel);
        GpuBadgeLevel = ResolveLevel(health?.GpuTemp, temp?.Gpu, "gpu_temp_warning", "gpu_temp_critical");
        TempBadgeText = TempLevelText(TempBadgeLevel);
        OverallLevel = snap.Online ? (health?.Overall ?? StatusLevel.Unknown) : StatusLevel.Offline;
        OnPropertyChanged(nameof(CpuUsageLevel));
        OnPropertyChanged(nameof(MemUsageLevel));
        OnPropertyChanged(nameof(BatteryLevel));
        OnPropertyChanged(nameof(MemRemainLevel));
        OnPropertyChanged(nameof(OverallLevel));
        OnPropertyChanged(nameof(TempBadgeLevel));
        OnPropertyChanged(nameof(GpuBadgeLevel));
        OnPropertyChanged(nameof(TempZoneNormal));
        OnPropertyChanged(nameof(TempZoneWarning));
        OnPropertyChanged(nameof(TempZoneCritical));

        CurrentTempC = temp?.CpuL ?? double.NaN;
        if (_tempScaleWidth > 0) UpdateTempPointer(_tempScaleWidth);
        var tp = snap.ThermalProtection;
        if (tp?.TemperatureC != null)
        {
            var warn = _host.Settings.GetInt("cpu_temp_warning");
            var dist = warn - tp.TemperatureC.Value;
            // 已采未显：这条保护温度来自哪个 trip 点（实测 thermal_zone2:critical）以前不报，
            // 用户无法判断它是机身、电池还是 CPU 的保护区
            var source = string.IsNullOrWhiteSpace(tp.Source) ? "" : $" · 来源 {tp.Source}";
            ProtectionText = dist > 0
                ? $"过热保护温度 {tp.TemperatureC:0.#}°C{source} · 距告警线 {dist:0.#}°C"
                : $"过热保护温度 {tp.TemperatureC:0.#}°C{source} · 已接近保护阈值";
        }
        else
        {
            ProtectionText = "未读取到设备保护阈值，暂不计算距离。";
        }
        RaiseTempProperties();

        // 概览列表
        OverviewItems.Clear();
        OverviewItems.Add(new LabelValue("序列号", SerialDisplay));
        // UDID 换 IP 也不变：设备农场里排查"同一台机器两条历史"时只有它能确认是同一台
        var udid = _host.Manager.Get(Serial)?.GetStaticInfo().Udid ?? "";
        if (!string.IsNullOrEmpty(udid))
            OverviewItems.Add(new LabelValue("设备标识(UDID)", udid));
        OverviewItems.Add(new LabelValue("连接状态", snap.Online ? "已连接" : "离线"));
        OverviewItems.Add(new LabelValue("CPU 使用率", CpuUsage, CpuUsageLevel));
        OverviewItems.Add(new LabelValue("内存使用率", MemUsage, MemUsageLevel));
        OverviewItems.Add(new LabelValue("电池",
            IsBatteryAbsent(snap.Battery) ? "未接电池" : U(snap.Battery?.Level, "%", "0"), BatteryLevel));
        OverviewItems.Add(new LabelValue("屏幕", snap.Display?.Awake == true ? "亮屏" : snap.Display?.Awake == false ? "灭屏" : "--"));
        AddChannelNote(OverviewItems, DetailChannel.Monitor, DetailChannel.Temperature, DetailChannel.Battery);
        OverviewItems.EndUpdate();

        // CPU
        CpuItems.Clear();
        CpuItems.Add(new LabelValue("核心数", cpu != null ? cpu.CoreCount.ToString() : "--"));
        CpuItems.Add(new LabelValue("总使用率", CpuUsage, CpuUsageLevel));
        if (cpu != null && cpu.Freqs.Count > 0)
        {
            var architectureRows = cpu.Freqs
                .Select(f => DetailParser.DescribeCpuPart(f.CpuPart))
                .ToList();
            CpuItems.Add(new LabelValue("核心架构", string.Join("；", architectureRows
                .GroupBy(info => info.Name)
                .Select(group => $"{group.Key} ×{group.Count()}"))));
            CpuItems.Add(new LabelValue("架构代际", string.Join("；", architectureRows
                .Select(info => info.Generation).Distinct())));
            CpuItems.Add(new LabelValue("架构公开时间", string.Join("；", architectureRows
                .Select(info => info.ReleaseYear).Distinct())));
            CpuItems.Add(new LabelValue("架构分类参考", string.Join("；", architectureRows
                .Select(info => info.PerformancePosition).Distinct())));
        }
        else
        {
            CpuItems.Add(new LabelValue("核心架构", "--"));
            CpuItems.Add(new LabelValue("架构代际", "--"));
            CpuItems.Add(new LabelValue("架构公开时间", "--"));
            CpuItems.Add(new LabelValue("架构分类参考", "未知"));
        }
        int? maxFreq = null;
        if (cpu != null)
        {
            foreach (var f in cpu.Freqs)
            {
                var hardwareMax = f.CpuInfoMaxMhz ?? f.MaxMhz;
                if (hardwareMax != null && (maxFreq == null || hardwareMax.Value > maxFreq.Value))
                    maxFreq = hardwareMax.Value;
            }
        }
        CpuItems.Add(new LabelValue("最高支持频率", maxFreq == null ? "--" : $"{maxFreq:0} MHz"));
        // 调速器：鸿蒙无 cpufreq 时解析器给的是空串（不是 null），?? "--" 兜不住，界面上会是一片空白
        CpuItems.Add(new LabelValue("调速器", ValueOrDash(cpu?.Freqs.FirstOrDefault()?.Governor ?? "")));
        CpuItems.Add(new LabelValue("采样说明", "进程排行 1 秒采样、约 10 秒刷新。频率/限频约 5 秒更新。"));
        CpuItems.Add(new LabelValue("限频状态", cpu?.ThrottleState ?? "--"));
        CpuItems.Add(new LabelValue("限频原因", cpu?.ThrottleReason ?? "--"));
        if (cpu != null)
        {
            // 某些固件会重复回报同一核的频率行；详情页按核展示，重复项取第一条，避免 ToDictionary 让 CPU 页崩溃。
            var freqsByCore = cpu.Freqs
                .GroupBy(frequency => frequency.Core)
                .ToDictionary(group => group.Key, group => group.First());
            var usageByCore = cpu.PerCore
                .GroupBy(core => core.Core)
                .ToDictionary(group => group.Key, group => group.First());
            foreach (var core in freqsByCore.Keys.Union(usageByCore.Keys).OrderBy(core => core))
            {
                freqsByCore.TryGetValue(core, out var frequency);
                usageByCore.TryGetValue(core, out var usage);
                // 每段都只在真有值时才带单位：早先固定拼 "MHz" 会输出"当前上限 -- MHz"
                var beforeLimit = new List<string>
                {
                    usage == null ? "--" : usage.Usage.ToString("0.#", CultureInfo.InvariantCulture) + "%",
                };
                if (frequency?.CurMhz != null) beforeLimit.Add($"{frequency.CurMhz.Value} MHz");
                // scaling_min_freq 仍采在 CpuFreqInfo.MinMhz 里，但按用户决定不上屏：
                // 8 个核的下限几乎都一样，占宽不占信息；贴底运行时"当前"那一档就等于下限，看得见
                var limitText = frequency?.MaxMhz is int max ? $"上限 {max} MHz" : "";
                var afterLimit = new List<string>();
                if (frequency?.CpuInfoMaxMhz is int hardwareMax) afterLimit.Add($"硬件上限 {hardwareMax} MHz");
                afterLimit.Add(DetailParser.DescribeCpuPart(frequency?.CpuPart).Name);
                var inconsistentSample = frequency?.CurMhz > frequency?.MaxMhz;
                var structuredPrefix = string.Join(" · ", beforeLimit) + (limitText.Length > 0 ? " · " : "");
                var structuredSuffix = afterLimit.Count > 0 ? " · " + string.Join(" · ", afterLimit) : "";
                var fullValue = structuredPrefix + limitText + structuredSuffix;
                CpuItems.Add(new LabelValue($"核 {core}", fullValue,
                    inconsistentSample ? StatusLevel.Critical : null,
                    structuredPrefix: structuredPrefix,
                    structuredLimit: limitText,
                    structuredSuffix: structuredSuffix,
                    structuredLimitLevel: inconsistentSample ? StatusLevel.Critical : null));
            }
        }
        CpuItems.Add(new LabelValue("进程 CPU 口径", CpuProcessPercentBasisText(
            snap.TopCpuPercentBasis, cpu?.CoreCount ?? 0)));
        if (snap.TopCpuProcessesState is DetailChannelState.Loading || snap.TopCpuProcessesLoading)
        {
            CpuItems.Add(new LabelValue("进程 CPU Top 10", snap.TopCpuProcesses.Count > 0
                ? WithLastGood(DetailChannel.TopCpu, "后台刷新中，以下为上次有效数据")
                : "正在后台采样"));
        }
        else if (snap.TopCpuProcessesState == DetailChannelState.Failed)
        {
            CpuItems.Add(new LabelValue("进程 CPU Top 10", snap.TopCpuProcesses.Count > 0
                ? WithLastGood(DetailChannel.TopCpu, "本次读取失败，以下为上次有效数据")
                : "读取失败，暂无有效数据"));
        }
        else if (snap.TopCpuProcessesState == DetailChannelState.NotSupported)
        {
            CpuItems.Add(new LabelValue("进程 CPU Top 10", DisplayText.NoReadableSource));
        }
        else if (snap.TopCpuProcessesState == DetailChannelState.Success && snap.TopCpuProcesses.Count == 0)
        {
            CpuItems.Add(new LabelValue("进程 CPU Top 10", "当前无可用进程 CPU 数据"));
        }
        if (snap.TopCpuProcesses.Count > 0)
        {
            CpuItems.Add(new LabelValue("--- 进程 CPU Top 10 ---", ""));
            for (var i = 0; i < snap.TopCpuProcesses.Count; i++)
            {
                var process = snap.TopCpuProcesses[i];
                CpuItems.Add(new LabelValue(
                    $"{i + 1}. {process.CpuPercent.ToString("0.#", CultureInfo.InvariantCulture)}%",
                    process.ProcessId > 0 ? $"{process.Name} (PID {process.ProcessId})" : process.Name));
            }
        }
        AddChannelNote(CpuItems, DetailChannel.Monitor, DetailChannel.CpuFreq, DetailChannel.Cooling);
        CpuItems.EndUpdate();

        // 内存
        MemoryItems.Clear();
        // meminfo 的 kB 是 KiB，换算值是二进制，界面按 G/M 简写；MemTotal 已扣内核保留，不等于颗粒标称容量。
        MemoryItems.Add(new LabelValue("总内存(内核 MemTotal)", mem != null ? $"{mem.TotalMb / 1024.0:0.0#} G" : "--"));
        MemoryItems.Add(new LabelValue("内存类型/颗粒型号", "当前设备接口未提供"));
        MemoryItems.Add(new LabelValue("可用", mem != null ? $"{mem.AvailableMb / 1024.0:0.0#} G" : "--"));
        MemoryItems.Add(new LabelValue("已用", mem != null ? $"{(mem.TotalMb - mem.AvailableMb) / 1024.0:0.0#} G" : "--"));
        MemoryItems.Add(new LabelValue("使用率", U(mem?.UsagePercent, "%", "0"), MemUsageLevel));
        MemoryItems.Add(new LabelValue("MemFree", mem != null ? $"{mem.FreeMb:0} M" : "--"));

        // Top 10 在后台采集，不能阻塞基础内存指标与详情刷新。
        if (snap.TopAppsState == DetailChannelState.Loading || snap.TopAppsLoading)
        {
            MemoryItems.Add(new LabelValue("", ""));
            MemoryItems.Add(new LabelValue("应用内存 Top 10", snap.TopApps.Count > 0
                ? WithLastGood(DetailChannel.TopApps, "正在后台获取，以下为上次有效数据")
                : "正在后台获取，不影响实时内存刷新"));
        }
        else if (snap.TopAppsState == DetailChannelState.Failed)
        {
            MemoryItems.Add(new LabelValue("", ""));
            MemoryItems.Add(new LabelValue("应用内存 Top 10", snap.TopApps.Count > 0
                ? WithLastGood(DetailChannel.TopApps, "本次读取失败，以下为上次有效数据")
                : "本次读取失败，暂无有效数据"));
        }
        else if (snap.TopAppsState == DetailChannelState.Success && snap.TopApps.Count == 0)
        {
            MemoryItems.Add(new LabelValue("", ""));
            MemoryItems.Add(new LabelValue("应用内存 Top 10", "当前未发现应用内存数据"));
        }
        if (snap.TopApps?.Count > 0)
        {
            MemoryItems.Add(new LabelValue("", ""));
            MemoryItems.Add(new LabelValue("--- 内存占用 Top 10 ---", ""));
            foreach (var app in snap.TopApps)
                MemoryItems.Add(new LabelValue(app.Name, $"{app.PssMb:0.0} M"));
        }
        AddChannelNote(MemoryItems, DetailChannel.Monitor);
        MemoryItems.EndUpdate();

        // 温度
        TemperatureItems.Clear();
        TemperatureItems.Add(new LabelValue("CPU-L", U(temp?.CpuL, "°C", "0.0"), TempBadgeLevel));
        TemperatureItems.Add(new LabelValue("CPU-M", U(temp?.CpuM, "°C", "0.0")));
        // 新部件槽位只在本机真的有这颗传感器时才占一行：没有 PA 的板子列一行 "--" 等于凭空造标签
        if (temp?.CpuB != null) TemperatureItems.Add(new LabelValue("CPU-B", U(temp?.CpuB, "°C", "0.0")));
        TemperatureItems.Add(new LabelValue("GPU", U(temp?.Gpu, "°C", "0.0"), GpuBadgeLevel));
        TemperatureItems.Add(new LabelValue("DDR", U(temp?.Ddr, "°C", "0.0")));
        if (snap.Battery?.Present != false)
            TemperatureItems.Add(new LabelValue("电池", U(temp?.Battery, "°C", "0.0")));
        TemperatureItems.Add(new LabelValue("机身", U(temp?.Skin, "°C", "0.0")));
        if (temp?.Pa != null) TemperatureItems.Add(new LabelValue("功放(PA)", U(temp?.Pa, "°C", "0.0")));
        if (temp?.Camera != null) TemperatureItems.Add(new LabelValue("摄像头", U(temp?.Camera, "°C", "0.0")));
        if (temp?.Emmc != null) TemperatureItems.Add(new LabelValue("存储芯片(eMMC/UFS)", U(temp?.Emmc, "°C", "0.0")));
        if (temp?.Wlan != null) TemperatureItems.Add(new LabelValue("Wi-Fi", U(temp?.Wlan, "°C", "0.0")));
        foreach (var z in snap.Zones)
            TemperatureItems.Add(new LabelValue($"Zone{z.Zone} ({z.Type})", z.TempC == null ? "--" : z.TempC.Value.ToString("0.0", CultureInfo.InvariantCulture) + "°C"));
        TemperatureItems.Add(new LabelValue("GPU 温度状态", TempLevelText(GpuBadgeLevel), GpuBadgeLevel));
        TemperatureItems.Add(new LabelValue("警告温度线", _host.Settings.GetInt("cpu_temp_warning") + "°C"));
        TemperatureItems.Add(new LabelValue("告警温度线", _host.Settings.GetInt("cpu_temp_critical") + "°C"));
        AddChannelNote(TemperatureItems, DetailChannel.Temperature);
        TemperatureItems.EndUpdate();

        // 显示与 GPU
        DisplayGpuItems.Clear();
        if (snap.Display != null)
        {
            DisplayGpuItems.Add(new LabelValue("分辨率", $"{F(snap.Display.Width, "0")} × {F(snap.Display.Height, "0")}"));
            DisplayGpuItems.Add(new LabelValue("DPI", F(snap.Display.DensityDpi, "0")));
            DisplayGpuItems.Add(new LabelValue("刷新率", U(snap.Display.RefreshRate, " Hz", "0.#")));
            DisplayGpuItems.Add(new LabelValue("亮度", FormatBrightness(snap.Display)));
            DisplayGpuItems.Add(new LabelValue("状态", snap.Display.Awake == true ? "亮屏" : snap.Display.Awake == false ? "灭屏" : "--"));
            DisplayGpuItems.Add(new LabelValue("锁屏", snap.Display.Locked == true ? "已锁屏" : snap.Display.Locked == false ? "未锁屏" : "--"));
        }
        else
        {
            DisplayGpuItems.Add(new LabelValue("屏幕", MissingText(DetailChannel.Display)));
        }
        if (gpu != null)
        {
            DisplayGpuItems.Add(new LabelValue("GPU 厂商", ValueOrDash(gpu.Vendor)));
            DisplayGpuItems.Add(new LabelValue("渲染器", ValueOrDash(gpu.Renderer)));
            DisplayGpuItems.Add(new LabelValue("GL 版本", ValueOrDash(gpu.Version)));
            DisplayGpuItems.Add(new LabelValue("频率", GpuFreqText(gpu)));
            DisplayGpuItems.Add(new LabelValue("负载", ValueOrDash(gpu.Load)));
            DisplayGpuItems.Add(new LabelValue("Governor", ValueOrDash(gpu.Governor)));
            DisplayGpuItems.Add(new LabelValue("频率节点", ValueOrDash(gpu.Node)));
            // 已采未显：GPU 温度一直在 zones 里被扫出来放进 GpuDetail.TempC，从没上过屏
            DisplayGpuItems.Add(new LabelValue("GPU 温度（传感器）", U(gpu.TempC, "°C", "0.0"), GpuBadgeLevel));
        }
        else
        {
            DisplayGpuItems.Add(new LabelValue("GPU", MissingText(DetailChannel.Gpu)));
        }
        AddChannelNote(DisplayGpuItems, DetailChannel.Display, DetailChannel.Gpu);
        DisplayGpuItems.EndUpdate();

        // 电池与存储
        BatteryStorageItems.Clear();
        if (IsBatteryAbsent(snap.Battery))
        {
            // 已定决策落地方（以前只在温度页落实了一处）：没接电池的板子不该有
            // 电量/电压/电池温度这些行——axp2202-battery 的 30.0°C 是电源 IC 的 NTC，
            // 它的真值仍原样出现在温度页 ZoneN (axp2202-battery) 清单里，但不配叫"电池"。
            BatteryStorageItems.Add(new LabelValue("电池", BatteryAbsentText));
        }
        else if (snap.Battery != null)
        {
            BatteryStorageItems.Add(new LabelValue("电量", U(snap.Battery.Level, "%", "0")));
            BatteryStorageItems.Add(new LabelValue("状态", ValueOrDash(snap.Battery.Status)));
            BatteryStorageItems.Add(new LabelValue("充电方式", ValueOrDash(snap.Battery.Plugged)));
            BatteryStorageItems.Add(new LabelValue("健康", ValueOrDash(snap.Battery.Health)));
            BatteryStorageItems.Add(new LabelValue("电压", U(snap.Battery.VoltageMv, " mV", "0")));
            BatteryStorageItems.Add(new LabelValue("温度", U(snap.Battery.TemperatureC, "°C", "0.0")));
            BatteryStorageItems.Add(new LabelValue("电池类型", ValueOrDash(snap.Battery.Technology)));
        }
        else
        {
            BatteryStorageItems.Add(new LabelValue("电池", MissingText(DetailChannel.Battery)));
        }
        if (snap.Storage != null)
        {
            var data = snap.Storage.Data;
            var sdcard = snap.Storage.Sdcard;
            // df 的 1K-blocks 是 KiB，换算值是二进制，界面按 G/M 简写
            static string Cap(StorageRow r) =>
                $"{r.UsedKb / 1024.0 / 1024.0:0.0} / {r.TotalKb / 1024.0 / 1024.0:0.0} G"
                + $" · 可用 {r.AvailableKb / 1024.0 / 1024.0:0.0} G ({r.UsagePercent:0.#}%)";

            // 整块盘的物理容量与 /data 分区容量是两回事：前者是硬件事实，后者是可用空间
            var diskGb = _host.Manager.Get(Serial)?.GetStaticInfo().DiskCapacityGb;
            // 不写"/sys/block 不可读"：解析器返回 null 也可能是没有任何整盘节点匹配白名单，
            // 界面没有资格替设备断言具体原因（Enforcing 模式下 拒读只是其中一种）
            BatteryStorageItems.Add(new LabelValue("存储(物理容量)", diskGb == null
                ? "--（未读到整块存储容量）"
                : $"{diskGb:0.#} GB（{diskGb * 1_000_000_000.0 / 1073741824.0:0.#} GiB）"));
            BatteryStorageItems.Add(new LabelValue("存储(数据分区 /data)", data == null ? "--"
                : $"已用 {Cap(data)}{DeviceSuffix(data)}"));
            BatteryStorageItems.Add(new LabelValue("存储(SD)", sdcard == null ? "--"
                : $"已用 {Cap(sdcard)}{DeviceSuffix(sdcard)}"));

            var (shown, pooledHidden, systemHidden) = PartitionScope(snap.Storage.Rows, ShowAllPartitions);
            // 展开状态也必须保留按钮，否则按钮消失后无法再切回收起状态。
            PartitionScopeVisible = ShowAllPartitions || pooledHidden + systemHidden > 0;
            foreach (var (row, repeatedFrom) in shown)
            {
                // 已采未显：df 的"可用"列与文件系统类型以前都丢了
                if (ReferenceEquals(row, data) || ReferenceEquals(row, sdcard)) continue;
                var text = $"{Cap(row)} · {row.Filesystem}";
                if (repeatedFrom != null) text += $" · 与 {repeatedFrom} 同一文件系统";
                BatteryStorageItems.Add(new LabelValue($"分区 {row.Mount}", text));
            }
            var hiddenParts = new List<string>();
            if (systemHidden > 0)
                hiddenParts.Add($"{systemHidden} 个 apex 只读系统镜像挂载点未列出（使用率天生 96–100%，不是数据盘），可点\"展开全部\"查看");
            if (pooledHidden > 0)
                hiddenParts.Add($"{pooledHidden} 个重复挂载点已合并（同一文件系统，容量算两遍会虚高）");
            if (hiddenParts.Count > 0)
                BatteryStorageItems.Add(new LabelValue("分区说明", "另有 " + string.Join("；", hiddenParts)));
        }
        else
        {
            PartitionScopeVisible = false;
            BatteryStorageItems.Add(new LabelValue("存储", MissingText(DetailChannel.Storage)));
        }
        AddChannelNote(BatteryStorageItems, IsBatteryAbsent(snap.Battery)
            // 电芯不在位是硬件事实，不是这轮没读到；此时只让存储通道出说明行
            ? new[] { DetailChannel.Storage }
            : new[] { DetailChannel.Battery, DetailChannel.Storage });
        BatteryStorageItems.EndUpdate();

        // 网络
        NetworkItems.Clear();
        if (snap.Network != null)
        {
            var net = snap.Network;
            NetworkItems.Add(new LabelValue(IsHarmony ? "连接地址" : "ADB 地址", ValueOrDash(net.AdbAddress)));
            // 以太网板上 Wi-Fi 关并不代表没网，先给出真正承载流量的连接类型
            if (!string.IsNullOrWhiteSpace(net.ConnectionType))
                NetworkItems.Add(new LabelValue("连接类型", net.ConnectionType));
            NetworkItems.Add(new LabelValue("Wi-Fi", net.WifiOn == true ? "开" : net.WifiOn == false ? "关" : "--"));
            NetworkItems.Add(new LabelValue("网卡", ValueOrDash(net.Interface)));
            NetworkItems.Add(new LabelValue("SSID", ValueOrDash(net.Ssid)));
            NetworkItems.Add(new LabelValue("IP", ValueOrDash(net.Ip)));
            NetworkItems.Add(new LabelValue("网关", ValueOrDash(net.Gateway)));
            NetworkItems.Add(new LabelValue("DNS", ValueOrDash(net.Dns)));
            NetworkItems.Add(new LabelValue("MAC", ValueOrDash(net.Mac)));
            if (!string.IsNullOrWhiteSpace(net.Bssid))
                NetworkItems.Add(new LabelValue("BSSID", net.Bssid));
            if (net.Rssi != null)
                NetworkItems.Add(new LabelValue("信号强度", net.Rssi + " dBm"));
            if (net.FrequencyMHz != null)
                NetworkItems.Add(new LabelValue("工作频率", FormatFrequencyBand(net.FrequencyMHz.Value)));
            if (net.LinkSpeedMbps != null)
                NetworkItems.Add(new LabelValue("链路速率", net.LinkSpeedMbps + " Mbps"));
        }
        else
        {
            // 原先整块被 if 跳过，页面一片空白，用户分不清"这台机器没这条通道"和"这次没读到"
            NetworkItems.Add(new LabelValue("数据状态", MissingText(DetailChannel.Network)));
        }
        AddChannelNote(NetworkItems, DetailChannel.Network);
        NetworkItems.EndUpdate();

        // 硬件（StaticReady 已填；此处补 RAM/存储总量与 HardwareDetail 独有的两项）
        var device = _host.Manager.Get(Serial);
        var cache = device?.GetStaticInfo();
        // RAM 与 /data 总量各有静态(启动采集)和实时(本轮采样)两路同源数据。以前实时值会覆盖静态值，
        // 而卡片侧是静态优先，两处可能显示不同的总量。统一静态优先、静态缺失才用实时兜底。
        var ramMbValue = cache?.TotalMemoryMb ?? snap.Hardware?.RamMb;
        if (ramMbValue is double ramMb)
            Upsert(HardwareItems, "RAM(内核 MemTotal)", $"{ramMb / 1024.0:0.0#} G");
        var dataTotalGbValue = cache?.TotalStorageGb ?? snap.Hardware?.StorageTotalGb;
        if (dataTotalGbValue is double dataTotalGb)
            Upsert(HardwareItems, "存储(/data 总量)", $"{dataTotalGb:0.0#} G");
        if (cache?.DiskCapacityGb is double rawDisk)
            Upsert(HardwareItems, "存储(物理容量)", $"{rawDisk:0.#} GB");
        // 已采未显：BuildHardwareDetail 造的 Arch/Gpu 以前没人读
        var hw = snap.Hardware;
        if (hw != null)
        {
            Upsert(HardwareItems, "指令集架构", ValueOrDash(hw.Arch));
            Upsert(HardwareItems, "GPU", ValueOrDash(hw.Gpu));
        }

        RenderPeripherals(snap.Peripherals, snap.PeripheralsState);
    }

    private static string CpuProcessPercentBasisText(CpuProcessPercentBasis basis, int coreCount)
        => basis switch
        {
            CpuProcessPercentBasis.WholeDevice => "整机归一化：范围 0-100%，100% 表示全部逻辑核满载",
            CpuProcessPercentBasis.PerCore when coreCount > 0 =>
                $"约 100% = 1 核满载，上限约 {coreCount * 100}%",
            CpuProcessPercentBasis.PerCore => "按逻辑核累计：约 100% = 1 核满载；核心数未知，无法计算整机上限",
            _ => "等待进程采样或设备 top 表头未识别；未确认口径前不推算上限",
        };

    private static DetailSnapshot MergeSnapshot(DetailSnapshot? previous, DetailSnapshot current)
    {
        if (previous == null) return current;
        var temperature = current.Temperature == null && previous.Temperature == null
            ? null
            : new TemperatureInfo
            {
                CpuL = current.Temperature?.CpuL ?? previous.Temperature?.CpuL,
                CpuM = current.Temperature?.CpuM ?? previous.Temperature?.CpuM,
                Gpu = current.Temperature?.Gpu ?? previous.Temperature?.Gpu,
                Ddr = current.Temperature?.Ddr ?? previous.Temperature?.Ddr,
                Battery = current.Temperature?.Battery ?? previous.Temperature?.Battery,
                Skin = current.Temperature?.Skin ?? previous.Temperature?.Skin,
                CpuB = current.Temperature?.CpuB ?? previous.Temperature?.CpuB,
                Pa = current.Temperature?.Pa ?? previous.Temperature?.Pa,
                Camera = current.Temperature?.Camera ?? previous.Temperature?.Camera,
                Emmc = current.Temperature?.Emmc ?? previous.Temperature?.Emmc,
                Wlan = current.Temperature?.Wlan ?? previous.Temperature?.Wlan,
            };
        return new DetailSnapshot
        {
            Serial = current.Serial,
            Timestamp = current.Timestamp,
            Online = current.Online,
            Static = current.Static ?? previous.Static,
            Cpu = current.Cpu ?? previous.Cpu,
            Memory = current.Memory ?? previous.Memory,
            Temperature = temperature,
            Zones = current.Zones.Count > 0 ? current.Zones : previous.Zones,
            Display = current.Display ?? previous.Display,
            Gpu = current.Gpu ?? previous.Gpu,
            Battery = current.Battery ?? previous.Battery,
            Storage = current.Storage ?? previous.Storage,
            Network = current.Network ?? previous.Network,
            System = current.System ?? previous.System,
            Hardware = current.Hardware ?? previous.Hardware,
            ThermalProtection = current.ThermalProtection ?? previous.ThermalProtection,
            // 通道健康度：离线快照不带（Channels 为 null），别把上一轮的"本次未取到"续到离线页面上
            Channels = current.Channels ?? previous.Channels,
            Peripherals = current.PeripheralsUpdated
                ? current.Peripherals
                : current.Peripherals ?? previous.Peripherals,
            PeripheralsUpdated = current.PeripheralsUpdated,
            PeripheralsState = current.PeripheralsState == DetailChannelState.Unchanged
                ? previous.PeripheralsState
                : current.PeripheralsState,
            TopApps = current.TopAppsUpdated
                ? current.TopApps
                : current.TopApps.Count > 0 ? current.TopApps : previous.TopApps,
            TopAppsUpdated = current.TopAppsUpdated,
            TopAppsState = current.TopAppsState == DetailChannelState.Unchanged
                ? previous.TopAppsState
                : current.TopAppsState,
            TopAppsLoading = current.TopAppsLoading,
            TopCpuProcesses = current.TopCpuProcessesUpdated
                ? current.TopCpuProcesses
                : current.TopCpuProcesses.Count > 0 ? current.TopCpuProcesses : previous.TopCpuProcesses,
            TopCpuPercentBasis = current.TopCpuPercentBasis != CpuProcessPercentBasis.Unknown
                ? current.TopCpuPercentBasis
                : previous.TopCpuPercentBasis,
            TopCpuProcessesUpdated = current.TopCpuProcessesUpdated,
            TopCpuProcessesState = current.TopCpuProcessesState == DetailChannelState.Unchanged
                ? previous.TopCpuProcessesState
                : current.TopCpuProcessesState,
            TopCpuProcessesLoading = current.TopCpuProcessesLoading,
            CompletedRefreshId = current.CompletedRefreshId,
        };
    }

    private void RenderPeripherals(PeripheralDetail? peripherals, DetailChannelState state)
    {
        if (peripherals != null) _lastPeripherals = peripherals;
        if (state != DetailChannelState.Unchanged) _lastPeripheralsState = state;
        CameraItems.Clear();
        MicrophoneItems.Clear();
        if (peripherals == null)
        {
            var message = state == DetailChannelState.NotSupported
                ? DisplayText.NoReadableSource + "（依赖 dumpsys 外设查询）"
                : state == DetailChannelState.Failed
                    ? "本次读取失败，暂无有效数据"
                    : "正在后台读取，点击立即刷新可重试";
            CameraItems.Add(new LabelValue("摄像头", WithLastGood(DetailChannel.Peripherals, message)));
            MicrophoneItems.Add(new LabelValue("麦克风与音频", WithLastGood(DetailChannel.Peripherals, message)));
            CameraItems.EndUpdate();
            MicrophoneItems.EndUpdate();
            RenderVolumes(peripherals, state);
            return;
        }
        if (state is DetailChannelState.Loading or DetailChannelState.Failed)
        {
            var message = WithLastGood(DetailChannel.Peripherals, state == DetailChannelState.Loading
                ? "正在后台刷新，以下为上次有效数据"
                : "本次读取失败，以下为上次有效数据");
            CameraItems.Add(new LabelValue("数据状态", message));
            MicrophoneItems.Add(new LabelValue("数据状态", message));
        }
        CameraItems.Add(new LabelValue("摄像头数量", peripherals.CameraCount?.ToString() ?? "--"));
        CameraItems.Add(new LabelValue("摄像头占用", ValueOrDash(peripherals.CameraOwner)));
        foreach (var camera in peripherals.Cameras)
        {
            CameraItems.Add(new LabelValue($"--- 摄像头 {camera.Id} ---", ""));
            CameraItems.Add(new LabelValue("方向", ValueOrDash(camera.Facing)));
            CameraItems.Add(new LabelValue("传感器方向", ValueOrDash(camera.Orientation)));
            CameraItems.Add(new LabelValue("最大拍照分辨率", ValueOrDash(camera.MaxResolution)));
            CameraItems.Add(new LabelValue("预览分辨率", ValueOrDash(camera.PreviewSizes)));
            CameraItems.Add(new LabelValue("视频分辨率", ValueOrDash(camera.VideoSizes)));
            CameraItems.Add(new LabelValue("帧率范围", ValueOrDash(camera.FpsRanges)));
            CameraItems.Add(new LabelValue("最高帧率", ValueOrDash(camera.MaxFps)));
            CameraItems.Add(new LabelValue("当前分辨率", ValueOrDash(camera.CurrentResolution)));
            CameraItems.Add(new LabelValue("当前帧率", ValueOrDash(camera.CurrentFps)));
            CameraItems.Add(new LabelValue("当前编码码率", ValueOrDash(camera.CurrentKbps)));
        }

        MicrophoneItems.Add(new LabelValue("麦克风静音", ValueOrDash(peripherals.MicrophoneMuted)));
        MicrophoneItems.Add(new LabelValue("录音客户端", ValueOrDash(peripherals.RecordingClients)));
        MicrophoneItems.Add(new LabelValue("音频模式", FormatAudioMode(peripherals.AudioMode)));
        MicrophoneItems.Add(new LabelValue("--- 音频输入 ---", ""));
        MicrophoneItems.Add(new LabelValue("当前输入设备",
            FormatAudioDeviceTypes(peripherals.AudioInputDevice, peripherals.AudioInputDevices)));
        MicrophoneItems.Add(new LabelValue("可用输入设备",
            FormatAudioDeviceTypes(peripherals.AvailableAudioInputs, peripherals.AudioInputDevices)));
        MicrophoneItems.Add(new LabelValue("当前输入采样率", ValueOrDash(peripherals.AudioInputSampleRate)));
        MicrophoneItems.Add(new LabelValue("活动输入轨采样率", ValueOrDash(peripherals.AudioInputActiveTrackSampleRate)));
        MicrophoneItems.Add(new LabelValue("活动输入轨客户端", ValueOrDash(peripherals.AudioInputActiveTrackClient)));
        MicrophoneItems.Add(new LabelValue("支持输入采样率", ValueOrDash(peripherals.AudioInputSupportedSampleRates)));
        MicrophoneItems.Add(new LabelValue("输入格式", FormatAudioFormats(peripherals.AudioInputFormat)));
        MicrophoneItems.Add(new LabelValue("输入声道", FormatAudioChannels(peripherals.AudioInputChannels)));
        AddAudioDeviceDetails("输入", peripherals.AudioInputDevices);
        MicrophoneItems.Add(new LabelValue("--- 音频输出 ---", ""));
        MicrophoneItems.Add(new LabelValue("当前输出设备",
            FormatAudioDeviceTypes(peripherals.AudioOutputDevice, peripherals.AudioOutputDevices)));
        MicrophoneItems.Add(new LabelValue("可用输出设备",
            FormatAudioDeviceTypes(peripherals.AvailableAudioOutputs, peripherals.AudioOutputDevices)));
        MicrophoneItems.Add(new LabelValue("当前输出采样率", ValueOrDash(peripherals.AudioOutputSampleRate)));
        MicrophoneItems.Add(new LabelValue("支持输出采样率", ValueOrDash(peripherals.AudioOutputSupportedSampleRates)));
        MicrophoneItems.Add(new LabelValue("输出格式", FormatAudioFormats(peripherals.AudioOutputFormat)));
        MicrophoneItems.Add(new LabelValue("输出声道", FormatAudioChannels(peripherals.AudioOutputChannels)));
        AddAudioDeviceDetails("输出", peripherals.AudioOutputDevices);
        CameraItems.EndUpdate();
        MicrophoneItems.EndUpdate();

        Upsert(HardwareItems, "蓝牙", ValueOrDash(peripherals.BluetoothState));
        Upsert(HardwareItems, "USB 状态", ValueOrDash(peripherals.UsbState));
        Upsert(HardwareItems, "屏幕旋转", ValueOrDash(peripherals.DisplayRotation));
        RenderVolumes(peripherals, state);
    }

    /// <summary>
    /// 音量页。Android 与麦克风页同一条 dumpsys audio，鸿蒙走 hidumper AudioPolicyService 的三张表，
    /// 都没有新增命令。部分鸿蒙设备可读取音量（实测 13 路），所以"取不到（未找到可读通道）"
    /// 只在那三张表真的没回来时才出现，不是平台判定；措辞保持"取不到"，不写"该平台不支持"。
    /// </summary>
    private void RenderVolumes(PeripheralDetail? peripherals, DetailChannelState state)
    {
        VolumeItems.Clear();
        if (peripherals == null)
        {
            VolumeItems.Add(new VolumeRow("音量", state switch
            {
                DetailChannelState.Failed => "取不到（本次读取失败）",
                DetailChannelState.NotSupported => "取不到（本平台未找到可读通道）",
                _ => "取不到（尚未读到外设数据）",
            }));
            return;
        }
        if (peripherals.Volumes.Count == 0)
        {
            VolumeItems.Add(new VolumeRow("音量", "取不到（未找到可读通道）"));
            return;
        }
        if (state is DetailChannelState.Loading or DetailChannelState.Failed)
            VolumeItems.Add(new VolumeRow("数据状态", WithLastGood(DetailChannel.Peripherals,
                state == DetailChannelState.Loading ? "正在后台刷新，以下为上次有效数据" : "本次读取失败，以下为上次有效数据")));

        var ordered = peripherals.Volumes.OrderBy(VolumeDisplayOrder).ToList();
        foreach (var volume in ShowAllVolumes
            ? ordered
            : ordered.Where(v => DetailParser.DefaultVolumeStreams.Contains(v.Stream)))
            VolumeItems.Add(new VolumeRow(volume));
    }

    /// <summary>常用 6 路按 DefaultVolumeStreams 的顺序在前，其余保持设备回显顺序在后。</summary>
    private static int VolumeDisplayOrder(VolumeInfo v)
    {
        var index = Array.IndexOf(DetailParser.DefaultVolumeStreams, v.Stream);
        return index >= 0 ? index : DetailParser.DefaultVolumeStreams.Length;
    }

    private void AddAudioDeviceDetails(string direction, IEnumerable<AudioDeviceDetail> devices)
    {
        foreach (var device in devices)
        {
            MicrophoneItems.Add(new LabelValue($"--- {direction}设备 {ValueOrDash(device.Id)} ---", ""));
            MicrophoneItems.Add(new LabelValue("ID", ValueOrDash(device.Id)));
            MicrophoneItems.Add(new LabelValue("名称", ValueOrDash(device.Name)));
            MicrophoneItems.Add(new LabelValue("类型", $"{ValueOrDash(device.TypeName)}（{ValueOrDash(device.Type)}）"));
            MicrophoneItems.Add(new LabelValue("地址", ValueOrDash(device.Address)));
            MicrophoneItems.Add(new LabelValue("支持采样率", ValueOrDash(device.SampleRates)));
            MicrophoneItems.Add(new LabelValue("格式", FormatAudioFormats(device.Formats)));
            MicrophoneItems.Add(new LabelValue("声道", FormatAudioChannels(device.Channels)));
        }
    }

    private static string FormatAudioDeviceTypes(string value, IEnumerable<AudioDeviceDetail> devices)
    {
        if (string.IsNullOrWhiteSpace(value) || value == "--") return "--";
        var details = devices.ToList();
        return string.Join("、", value.Split(new[] { ',', '|' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(raw => raw.Trim())
            .Select(type =>
            {
                var device = details.FirstOrDefault(item =>
                    string.Equals(item.Type, type, StringComparison.OrdinalIgnoreCase));
                var typeName = device?.TypeName ?? AudioDeviceTypeName(type);
                return typeName == null ? type : $"{typeName}（{type}）";
            }));
    }

    private static string? AudioDeviceTypeName(string type) => type.ToUpperInvariant() switch
    {
        "AUDIO_DEVICE_NONE" => "无活动音频设备",
        "AUDIO_DEVICE_IN_BUILTIN_MIC" => "内置麦克风",
        "AUDIO_DEVICE_IN_BACK_MIC" => "后置麦克风",
        "AUDIO_DEVICE_IN_WIRED_HEADSET" => "有线耳机麦克风",
        "AUDIO_DEVICE_IN_BLUETOOTH_SCO_HEADSET" => "蓝牙 SCO 麦克风",
        "AUDIO_DEVICE_IN_BLE_HEADSET" => "BLE 蓝牙麦克风",
        "AUDIO_DEVICE_IN_USB_DEVICE" => "USB 音频输入设备",
        "AUDIO_DEVICE_IN_USB_HEADSET" => "USB 耳机麦克风",
        "AUDIO_DEVICE_IN_AUX_DIGITAL" => "辅助数字音频输入",
        "AUDIO_DEVICE_IN_HDMI" => "HDMI 音频输入",
        "AUDIO_DEVICE_IN_REMOTE_SUBMIX" => "远程混音输入",
        "AUDIO_DEVICE_OUT_EARPIECE" => "听筒",
        "AUDIO_DEVICE_OUT_SPEAKER" => "扬声器",
        "AUDIO_DEVICE_OUT_WIRED_HEADSET" => "有线耳机",
        "AUDIO_DEVICE_OUT_WIRED_HEADPHONE" => "有线耳机输出",
        "AUDIO_DEVICE_OUT_BLUETOOTH_SCO" => "蓝牙 SCO 输出",
        "AUDIO_DEVICE_OUT_BLUETOOTH_A2DP" => "蓝牙 A2DP 输出",
        "AUDIO_DEVICE_OUT_BLE_HEADSET" => "BLE 蓝牙耳机",
        "AUDIO_DEVICE_OUT_USB_DEVICE" => "USB 音频输出设备",
        "AUDIO_DEVICE_OUT_USB_HEADSET" => "USB 耳机输出",
        "AUDIO_DEVICE_OUT_AUX_DIGITAL" => "辅助数字音频输出",
        "AUDIO_DEVICE_OUT_HDMI" => "HDMI 音频输出",
        _ => null,
    };

    private static string FormatAudioMode(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value == "--") return "--";
        var modeName = value.ToUpperInvariant() switch
        {
            "NORMAL" or "MODE_NORMAL" => "正常模式",
            "RINGTONE" or "MODE_RINGTONE" => "铃声模式",
            "IN_CALL" or "MODE_IN_CALL" => "通话模式",
            "IN_COMMUNICATION" or "MODE_IN_COMMUNICATION" => "通信模式",
            "CALL_SCREENING" or "MODE_CALL_SCREENING" => "来电筛选模式",
            _ => null,
        };
        return modeName == null ? value : $"{modeName}（{value}）";
    }

    private static string FormatAudioFormats(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value == "--") return "--";
        return string.Join("、", value.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(raw => raw.Trim())
            .Select(format => format switch
            {
                "AUDIO_FORMAT_PCM_8_BIT" => $"8 位 PCM（{format}）",
                "AUDIO_FORMAT_PCM_16_BIT" => $"16 位 PCM（{format}）",
                "AUDIO_FORMAT_PCM_24_BIT_PACKED" => $"24 位 PCM（{format}）",
                "AUDIO_FORMAT_PCM_32_BIT" => $"32 位 PCM（{format}）",
                "AUDIO_FORMAT_PCM_FLOAT" => $"浮点 PCM（{format}）",
                _ => format,
            }));
    }

    private static string FormatAudioChannels(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value == "--") return "--";
        var channels = value.Trim();
        var suffix = channels.EndsWith(" (支持)", StringComparison.Ordinal) ? "（支持）" : "";
        if (suffix.Length > 0) channels = channels[..^5].TrimEnd();
        if (channels.Contains(',')
            && !channels.Equals("front-left, front-right", StringComparison.OrdinalIgnoreCase))
        {
            return string.Join("、", channels.Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(channel => FormatSingleAudioChannel(channel.Trim()))) + suffix;
        }
        return FormatSingleAudioChannel(channels) + suffix;
    }

    private static string FormatSingleAudioChannel(string channels)
    {
        if (channels.Equals("front", StringComparison.OrdinalIgnoreCase)
            || channels.Equals("0x0010", StringComparison.OrdinalIgnoreCase)
            || channels.Equals("AUDIO_CHANNEL_IN_MONO", StringComparison.OrdinalIgnoreCase))
            return $"单声道（{channels}）";
        if (channels.Equals("front-left, front-right", StringComparison.OrdinalIgnoreCase)
            || channels.Equals("0x000c", StringComparison.OrdinalIgnoreCase)
            || channels.Equals("0x0003", StringComparison.OrdinalIgnoreCase)
            || channels.Equals("AUDIO_CHANNEL_IN_STEREO", StringComparison.OrdinalIgnoreCase)
            || channels.Equals("AUDIO_CHANNEL_OUT_STEREO", StringComparison.OrdinalIgnoreCase))
            return $"立体声（{channels}）";
        return channels;
    }

    private static string ValueOrDash(string value) => string.IsNullOrWhiteSpace(value) ? "--" : value;

    /// <summary>通道中文名：界面说明行与采集侧共用 <see cref="DetailChannel"/> 常量，名字只在这里维护一次。</summary>
    private static readonly Dictionary<string, string> ChannelNames = new()
    {
        [DetailChannel.Monitor] = "主监控采样",
        [DetailChannel.Temperature] = "温度",
        [DetailChannel.CpuFreq] = "CPU 频率",
        [DetailChannel.Cooling] = "限频状态",
        [DetailChannel.Gpu] = "GPU",
        [DetailChannel.Storage] = "存储分区",
        [DetailChannel.Network] = "网络",
        [DetailChannel.Battery] = "电池",
        [DetailChannel.Display] = "屏幕",
        [DetailChannel.StaticInfo] = "设备静态信息",
        [DetailChannel.TopApps] = "应用内存 Top 10",
        [DetailChannel.TopCpu] = "进程 CPU Top 10",
        [DetailChannel.Peripherals] = "外设（摄像头/麦克风/音量）",
    };

    /// <summary>
    /// 非成功态的说明后面补"上次成功 HH:mm:ss"，让人能分清这是新值还是上一轮的旧值。
    /// 本轮就成功、或从来没成功过，都不补——补一个不存在的时间就是编。
    /// </summary>
    private string WithLastGood(string channel, string message)
    {
        if (_lastSnapshot?.Channels is not { } map) return message;
        if (!map.TryGetValue(channel, out var status)) return message;
        if (status.State == DetailChannelState.Success || status.LastSuccessTime is null) return message;
        return $"{message}（上次成功 {status.LastSuccessTime}）";
    }

    /// <summary>
    /// 生成一页的"数据状态"说明：本轮有失败通道就如实说明，并给出最后一次成功采集的时刻；
    /// 从来没成功过时不能说"以下为上次有效数据"。全成功返回 null（不加行）。
    /// </summary>
    public static string? ChannelNote(
        IReadOnlyDictionary<string, ChannelStatus>? channels,
        IEnumerable<string> pageChannels)
    {
        if (channels == null) return null;
        var failed = pageChannels
            .Select(channel => (
                Name: ChannelNames.TryGetValue(channel, out var name) ? name : channel,
                Status: channels.TryGetValue(channel, out var status) ? status : null))
            .Where(x => x.Status?.State == DetailChannelState.Failed)
            .ToList();
        if (failed.Count == 0) return null;

        var head = DisplayText.NotThisRound + "：" + string.Join("、", failed.Select(x => x.Name));
        var withOld = failed.Where(x => x.Status!.LastSuccessTime != null).ToList();
        if (withOld.Count == 0) return head + "（该通道还没有成功采到过）";

        var latest = withOld.Select(x => x.Status!.LastSuccessTime!).Max(StringComparer.Ordinal)!;
        var staleClause = withOld.Count == failed.Count
            ? $"以下为上次有效数据，最近成功 {latest}"
            : $"其中 {string.Join("、", withOld.Select(x => x.Name))} 为上次有效数据（最近成功 {latest}），其余尚无旧数据";
        return head + "（" + staleClause + "）";
    }

    private static string ChannelName(string channel) =>
        ChannelNames.TryGetValue(channel, out var name) ? name : channel;

    /// <summary>电芯不在位的判定，一处真相：设备自报 present=0（Android dumpsys battery / 鸿蒙 power_supply）。</summary>
    public static bool IsBatteryAbsent(BatteryDetail? battery) => battery?.Present == false;

    /// <summary>
    /// 没接电池时的说法。刻意不说"本次未取到"——那不是"这次没读到"，是这块板根本没有电芯；
    /// 也不说"该平台不支持电池"。
    /// </summary>
    public const string BatteryAbsentText = "本机未接电池（设备自报 present=0，故不报电量/电压/电池温度）";

    /// <summary>
    /// "整块数据没了"那一行的文字。走与页尾说明行同一个 <see cref="ChannelNote"/>，
    /// 这样同一页上不可能出现两种口径（早先页内写"本次未取到屏幕信息（…）"、页尾写"以下为上次有效数据"，
    /// 两句互相矛盾）。通道本轮成功却仍给出空对象时，退回中性说法，不替平台下"不支持"的结论。
    /// </summary>
    private string MissingText(string channel)
        => ChannelNote(_lastSnapshot?.Channels, new[] { channel })
           ?? $"{DisplayText.NotThisRound}：{ChannelName(channel)}（通道本轮没有返回数据，不代表该平台不支持）";

    /// <summary>页面里已经用"本次未取到"说过哪些通道（用于避免页尾重复一条）。</summary>
    public static string[] PendingChannels(IEnumerable<LabelValue> items, IEnumerable<string> pageChannels)
    {
        var announced = items
            .Where(i => i.Value.StartsWith(DisplayText.NotThisRound, StringComparison.Ordinal))
            .Select(i => i.Value)
            .ToList();
        return pageChannels
            .Where(channel => !announced.Any(text => text.Contains(ChannelName(channel))))
            .ToArray();
    }

    /// <summary>把 <see cref="ChannelNote"/> 落到某一页的末尾；设备离线时不补，避免和离线态说明重复。</summary>
    private void AddChannelNote(ObservableCollection<LabelValue> items, params string[] pageChannels)
    {
        if (_lastSnapshot is not { Online: true } snap) return;
        var note = ChannelNote(snap.Channels, PendingChannels(items, pageChannels));
        if (note != null) items.Add(new LabelValue("数据状态", note));
    }

    private static void Upsert(ObservableCollection<LabelValue> items, string label, string value)
    {
        var existing = items.FirstOrDefault(i => i.Label == label);
        if (existing != null) existing.Value = value;
        else items.Add(new LabelValue(label, value));
    }

    /// <summary>
    /// 等级优先用 MonitorService 的权威状态（含阈值滞回）；
    /// 设备未加入监控时没有评估器状态，退化为按同一套设置阈值即时判断（无滞回），不写死数字。
    /// </summary>
    private StatusLevel ResolveLevel(StatusLevel? authoritative, double? value,
        string warnKey, string critKey, bool lowerIsWorse = false)
    {
        if (authoritative is StatusLevel known && known != StatusLevel.Unknown) return known;
        if (value == null) return StatusLevel.Unknown;
        var warn = _host.Settings.GetInt(warnKey);
        var crit = _host.Settings.GetInt(critKey);
        return lowerIsWorse
            ? value <= crit ? StatusLevel.Critical : value <= warn ? StatusLevel.Warning : StatusLevel.Normal
            : value >= crit ? StatusLevel.Critical : value >= warn ? StatusLevel.Warning : StatusLevel.Normal;
    }

    // ---------- 温度刻度分区：随 cpu_temp_warning / cpu_temp_critical 变化，量程固定 0~120°C ----------

    public GridLength TempZoneNormal => new(Math.Max(0, _host.Settings.GetInt("cpu_temp_warning")), GridUnitType.Star);
    public GridLength TempZoneWarning => new(
        Math.Max(0, _host.Settings.GetInt("cpu_temp_critical") - _host.Settings.GetInt("cpu_temp_warning")), GridUnitType.Star);
    public GridLength TempZoneCritical => new(
        Math.Max(0, 120 - _host.Settings.GetInt("cpu_temp_critical")), GridUnitType.Star);

    private static string TempLevelText(StatusLevel? level) => level switch
    {
        StatusLevel.Critical => "状态告警",
        StatusLevel.Warning => "状态警告",
        StatusLevel.Normal => "状态正常",
        _ => "状态未知",
    };
}

/// <summary>
/// 音量页的一行：名称 + "当前 / 上限" + 比例条（条宽 = 当前/上限）。
/// 上限缺失时不拼 "-- / 15" 这种半截复合值，但**当前档采到了就必须上屏**——
/// 鸿蒙 13 路里有 6 路只在 Volume config 段缺席（拿不到量程），早先整行显示 "--" 把真实读数丢了；
/// 现在显示 "0（上限未上报）" 并隐藏比例条，与亮度行"上限未上报，按默认 255"同一套措辞。
/// 只有当前档也没采到才是 "--"。
/// </summary>
public sealed class VolumeRow
{
    private static readonly Dictionary<string, string> DeviceNames = new()
    {
        ["speaker"] = "扬声器",
        ["earpiece"] = "听筒",
        ["headset"] = "有线耳机",
        ["headphone"] = "头戴耳机",
        ["bt_a2dp"] = "蓝牙 A2DP",
        ["bt_a2dp_hp"] = "蓝牙 A2DP（高功耗）",
        ["bt_sco"] = "蓝牙 SCO",
        ["usb_headset"] = "USB 耳机",
        ["ble_headset"] = "BLE 耳机",
        ["ble_broadcast"] = "BLE 广播",
        ["default"] = "默认设备",
    };

    public VolumeRow(VolumeInfo volume)
    {
        Name = volume.Name;
        var hasBoth = volume.Current != null && volume.Max != null && volume.Max > 0;
        ValueText = hasBoth
            ? $"{volume.Current!.Value} / {volume.Max!.Value}"
            : volume.Current != null
                ? $"{volume.Current.Value}（上限未上报）"
                : "--";
        var ratio = hasBoth ? Math.Clamp(volume.Current!.Value / (double)volume.Max!.Value, 0, 1) : 0.0;
        var percent = ratio * 100.0;
        FillZone = new GridLength(percent, GridUnitType.Star);
        RestZone = new GridLength(100.0 - percent, GridUnitType.Star);
        ShowBar = hasBoth;
        DetailText = string.Join(" · ", new[]
        {
            volume.Muted == null ? "" : volume.Muted.Value ? "已静音" : "未静音",
            string.IsNullOrEmpty(volume.OutputDevice)
                ? "输出设备未上报"
                : VolumeDeviceName(volume.OutputDevice),
            hasBoth ? "" : VolumeBoundsText(volume),
        }.Where(part => part.Length > 0));
        CopyText = DetailText.Length > 0 ? $"{Name}: {ValueText} · {DetailText}" : $"{Name}: {ValueText}";
    }

    /// <summary>状态行（取不到/后台刷新中）：只有文字，没有比例条。</summary>
    public VolumeRow(string name, string message)
    {
        Name = name;
        ValueText = message;
        DetailText = "";
        CopyText = $"{name}: {message}";
        ShowBar = false;
        IsStatus = true;
        FillZone = new GridLength(0, GridUnitType.Star);
        RestZone = new GridLength(100, GridUnitType.Star);
    }

    public string Name { get; }
    public string ValueText { get; }
    public string DetailText { get; }
    public string CopyText { get; }
    public bool ShowBar { get; }
    public bool IsStatus { get; }
    public GridLength FillZone { get; }
    public GridLength RestZone { get; }

    private static string VolumeDeviceName(string device)
    {
        var key = device.Trim().ToLowerInvariant();
        return DeviceNames.TryGetValue(key, out var name) ? $"{name}（{device}）" : device;
    }

    private static string VolumeBoundsText(VolumeInfo volume)
    {
        var parts = new List<string>();
        if (volume.Min != null) parts.Add($"下限 {volume.Min.Value}");
        if (volume.Max != null) parts.Add($"上限 {volume.Max.Value}");
        if (volume.Current == null) parts.Add("当前档未上报");
        return string.Join(" ", parts);
    }
}

public sealed class LabelValue : ObservableObject
{
    private string _value;

    public LabelValue(string label, string value, StatusLevel? level = null,
        string? structuredPrefix = null, string? structuredLimit = null,
        string? structuredSuffix = null, StatusLevel? structuredLimitLevel = null)
    {
        Label = label;
        _value = value;
        Level = level;
        StructuredPrefix = structuredPrefix;
        StructuredLimit = structuredLimit;
        StructuredSuffix = structuredSuffix;
        StructuredLimitLevel = structuredLimitLevel;
    }

    public string Label { get; }
    public string Value { get => _value; set => Set(ref _value, value); }

    /// <summary>有等级时值按等级着色，null 时用主文本色。</summary>
    public StatusLevel? Level { get; }
    public string? StructuredPrefix { get; }
    public string? StructuredLimit { get; }
    public string? StructuredSuffix { get; }
    public StatusLevel? StructuredLimitLevel { get; }
    public bool IsStructured => StructuredPrefix != null;
}

public sealed class LabelValueCollection : ObservableCollection<LabelValue>
{
    private int? _replaceIndex;

    protected override void ClearItems() => _replaceIndex = 0;

    protected override void InsertItem(int index, LabelValue item)
    {
        if (_replaceIndex is not int target)
        {
            base.InsertItem(index, item);
            return;
        }
        if (target >= Count)
            base.InsertItem(Count, item);
        else if (this[target].Label == item.Label && DisplayFieldsEqual(this[target], item))
            this[target].Value = item.Value;
        else
            base.SetItem(target, item);
        _replaceIndex = target + 1;
    }

    /// <summary>
    /// Label 以外的显示字段都是只读的，就地改 Value 带不动它们重绘：结构化行绑的是
    /// Structured* 三段（压根不绑 Value），普通行的颜色绑的是 Level。只有这些全都相同，
    /// 复用实例才不会把首帧的文本与颜色冻在界面上（核行"未知核心"就是这么来的）。
    /// </summary>
    private static bool DisplayFieldsEqual(LabelValue existing, LabelValue incoming)
        => existing.Level == incoming.Level
           && existing.StructuredPrefix == incoming.StructuredPrefix
           && existing.StructuredLimit == incoming.StructuredLimit
           && existing.StructuredSuffix == incoming.StructuredSuffix
           && existing.StructuredLimitLevel == incoming.StructuredLimitLevel;

    public void EndUpdate()
    {
        if (_replaceIndex is not int count) return;
        while (Count > count) base.RemoveItem(Count - 1);
        _replaceIndex = null;
    }
}
