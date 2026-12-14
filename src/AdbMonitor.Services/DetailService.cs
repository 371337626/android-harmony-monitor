using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AdbMonitor.Core;
using AdbMonitor.Core.Adb;
using AdbMonitor.Core.Collectors;
using AdbMonitor.Core.Models;

namespace AdbMonitor.Services;

/// <summary>
/// 设备详情采集服务（对应 services/detail_service.py）。
/// 静态信息由 StaticInfoService 预取一次，本服务只负责动态指标；
/// 高频 1.5s / 低频 5s，进程 CPU 每 10s 按需采样；离线不发起 ADB。
/// </summary>
public sealed class DetailService
{
    public const double HighIntervalSeconds = 1.5;
    public const double LowIntervalSeconds = 5.0;
    public const double TopCpuIntervalSeconds = 10.0;
    public const string TopCpuCommand = "top -b -n 1 -d 1 -m 30 2>/dev/null || top -n 1 -d 1 -m 30";
    // 高负载 A537 的 dumpsys meminfo 会接近或超过全局 8 秒超时。
    public const int TopAppsAdbTimeoutSeconds = 20;
    public const int TopCpuAdbTimeoutSeconds = 8;
    // 鸿蒙 hidumper 一次要串 BluetoothHost/UsbService/CameraService/AudioPolicyService，
    // Android 侧 dumpsys media.camera 单条就上百 KB，两边都按 20 秒给余量。
    public const int PeripheralAdbTimeoutSeconds = 20;

    public event Action<string, DetailSnapshot>? SnapshotReady;
    public event Action<string, StaticInfo?, SystemDetail?>? StaticReady;

    private readonly AdbClient _client;
    private readonly DeviceManager _manager;
    private readonly MonitorService? _monitor;
    private readonly ConcurrentDictionary<string, DetailWorkerEntry> _workers = new();
    private readonly ConcurrentDictionary<string, DetailSnapshot> _latestSnapshots = new();
    private long _nextRefreshId;
    private bool _shuttingDown;
    public StaticInfoService StaticService { get; }

    public DetailService(AdbClient client, DeviceManager manager, MonitorService? monitor = null)
    {
        _client = client;
        _manager = manager;
        _monitor = monitor;
        StaticService = new StaticInfoService(client, manager);
        _manager.DeviceStateChanged += OnDeviceStateChanged;
        StaticService.StaticInfoReady += OnStaticInfoReady;
    }

    private void OnDeviceStateChanged(string serial)
    {
        // 设备状态变化时为已连接且尚未采集固定信息的设备触发一次预取
        var device = _manager.Get(serial);
        if (device == null || device.AdbState != AdbState.Connected) return;
        StaticService.Load(device);
    }

    private void OnStaticInfoReady(string serial)
    {
        // 预取完成：把缓存里的固定信息转发给已打开的详情窗口
        var device = _manager.Get(serial);
        if (device == null) return;
        var cache = device.GetStaticInfo();
        if (cache.Fetched)
            StaticReady?.Invoke(serial, cache.Static, cache.System);
    }

    public void Start(string serial)
    {
        if (_shuttingDown) return;
        if (_latestSnapshots.TryGetValue(serial, out var snapshot))
            SnapshotReady?.Invoke(serial, snapshot);
        var device = _manager.Get(serial);
        if (device == null) return;
        var cache = device.GetStaticInfo();
        if (cache.Fetched)
            StaticReady?.Invoke(serial, cache.Static, cache.System);
        if (_workers.TryGetValue(serial, out var existing) && !existing.Task.IsCompleted)
            return;
        var cts = new CancellationTokenSource();
        var entry = new DetailWorkerEntry(serial, cts);
        entry.Task = Task.Run(() => WorkerLoop(entry, cts.Token));
        _workers[serial] = entry;
    }

    /// <summary>立即触发一轮采集：唤醒 worker 跳过等待间隔，并强制重采低频项，不清除旧数据、不重启采集。</summary>
    public long RefreshNow(string serial)
    {
        var refreshId = Interlocked.Increment(ref _nextRefreshId);
        if (_workers.TryGetValue(serial, out var entry))
        {
            entry.RequestRefresh(refreshId);
            entry.RefreshSignal.Set();
        }
        return refreshId;
    }

    public void Stop(string serial)
    {
        if (_workers.TryRemove(serial, out var entry))
        {
            entry.Cts.Cancel();
            entry.RefreshSignal.Set();
            try { entry.Task.Wait(TimeSpan.FromSeconds(2)); } catch (Exception) { }
            entry.Dispose();
        }
    }

    public List<string> ActiveSerials()
        => _workers.Values.Where(w => !w.Task.IsCompleted).Select(w => w.Serial).OrderBy(s => s).ToList();

    // ---------- 采集循环 ----------

    private void WorkerLoop(DetailWorkerEntry entry, CancellationToken ct)
    {
        var serial = entry.Serial;
        var cpuCollector = new CpuCollector();
        var thermalCollector = new ThermalCollector();
        var device = _manager.Get(serial);
        var cache = device?.GetStaticInfo();
        var static_ = cache is { Fetched: true } ? cache.Static : null;
        var system = cache is { Fetched: true } ? cache.System : null;
        var lastLow = 0.0;

        // 低频项缓存：未重采的轮次沿用上次值，避免刷新/间隔期显示空白
        var lastFreqs = new List<CpuFreqInfo>();
        var lastCooling = new List<CoolingState>();
        MemoryInfo? lastMemory = null;
        TemperatureInfo? lastTemperature = null;
        var lastZones = new List<ThermalZone>();
        GpuDetail? lastGpu = null;
        StorageDetail? lastStorage = null;
        NetworkDetail? lastNetwork = null;
        BatteryDetail? lastBattery = null;
        DisplayDetail? lastDisplay = null;
        // 低频 bundle 覆盖的通道；本轮任一命令没回来就整条算 Failed
        // CPU 频率不再挂在低频链里：低频链包含 dumpsys wifi 等慢命令，串行等待会把
        // 核心架构/频率的首次显示拖到整链结束（实测约 4 秒以上）。
        var lowChannels = new[]
        {
            DetailChannel.Cooling, DetailChannel.Gpu, DetailChannel.Storage,
            DetailChannel.Network, DetailChannel.Battery, DetailChannel.Display,
        };
        var channels = new ChannelTracker();
        PeripheralDetail? lastPeripherals = null;
        Task<CollectionResult<PeripheralDetail>>? peripheralsTask = null;
        var peripheralsTaskRefreshId = 0L;
        var peripheralsCompletedRefreshId = 0L;
        Task<CollectionResult<LowDetailResult>>? lowTask = null;
        var lowTaskRefreshId = 0L;
        Task<List<CpuFreqInfo>>? freqTask = null;
        var lastTopApps = new List<AppMemInfo>();
        var lastTopAppsAt = DateTimeOffset.MinValue;
        Task<CollectionResult<List<AppMemInfo>>>? topAppsTask = null;
        var topAppsTaskRefreshId = 0L;
        var topAppsCompletedRefreshId = 0L;
        var lastTopCpuAt = DateTimeOffset.MinValue;
        var lastTopCpuProcesses = new List<AppCpuInfo>();
        var lastTopCpuPercentBasis = CpuProcessPercentBasis.Unknown;
        Task<CollectionResult<TopCpuSample>>? topCpuTask = null;
        var topCpuTaskRefreshId = 0L;
        var topCpuCompletedRefreshId = 0L;
        var highCompletedRefreshId = 0L;
        var lowCompletedRefreshId = 0L;
        var completedRefreshId = 0L;
        // 通道可用性一律按"这条命令能不能拿到数据"判定，不再按平台一刀切：
        // 曾认定"鸿蒙没有 PSS/外设通道"，实测 OpenHarmony 6.1 有 smaps_rollup 与 hidumper，
        // 守卫留在代码里就等于永远不采集（PSS 通道已经踩过这一次）。
        var isHarmonyDevice = _manager.Get(serial) is { IsHarmony: true };
        var supportsMemoryTop = SupportsMemoryTop(_manager.Get(serial));
        var topAppsState = supportsMemoryTop
            ? DetailChannelState.Unchanged : DetailChannelState.NotSupported;
        var topCpuState = DetailChannelState.Unchanged;
        var peripheralsState = DetailChannelState.Unchanged;

        while (!ct.IsCancellationRequested)
        {
            var topAppsUpdated = false;
            var topCpuUpdated = false;
            var peripheralsUpdated = false;
            if (topAppsTask is { IsCompleted: true })
            {
                try
                {
                    var result = topAppsTask.GetAwaiter().GetResult();
                    if (result.IsSuccess && result.Value != null)
                    {
                        lastTopApps = result.Value;
                        topAppsUpdated = true;
                        topAppsState = DetailChannelState.Success;
                    }
                    else topAppsState = result.NotSupported
                        ? DetailChannelState.NotSupported : DetailChannelState.Failed;
                }
                catch { topAppsState = DetailChannelState.Failed; }
                topAppsCompletedRefreshId = Math.Max(topAppsCompletedRefreshId, topAppsTaskRefreshId);
                MirrorChannel(channels, topAppsState, DetailChannel.TopApps, DateTime.Now.ToString("HH:mm:ss"));
                topAppsTask = null;
            }
            if (topCpuTask is { IsCompleted: true })
            {
                try
                {
                    var result = topCpuTask.GetAwaiter().GetResult();
                    if (result.IsSuccess && result.Value != null)
                    {
                        lastTopCpuProcesses = result.Value.Processes;
                        lastTopCpuPercentBasis = result.Value.PercentBasis;
                        topCpuUpdated = true;
                        topCpuState = DetailChannelState.Success;
                    }
                    else topCpuState = result.NotSupported
                        ? DetailChannelState.NotSupported : DetailChannelState.Failed;
                }
                catch { topCpuState = DetailChannelState.Failed; }
                topCpuCompletedRefreshId = Math.Max(topCpuCompletedRefreshId, topCpuTaskRefreshId);
                MirrorChannel(channels, topCpuState, DetailChannel.TopCpu, DateTime.Now.ToString("HH:mm:ss"));
                topCpuTask = null;
            }
            if (peripheralsTask is { IsCompleted: true })
            {
                try
                {
                    var result = peripheralsTask.GetAwaiter().GetResult();
                    if (result.IsSuccess && result.Value != null)
                    {
                        lastPeripherals = result.Value;
                        peripheralsUpdated = true;
                        peripheralsState = DetailChannelState.Success;
                    }
                    else peripheralsState = result.NotSupported
                        ? DetailChannelState.NotSupported : DetailChannelState.Failed;
                }
                catch { peripheralsState = DetailChannelState.Failed; }
                peripheralsCompletedRefreshId = Math.Max(peripheralsCompletedRefreshId, peripheralsTaskRefreshId);
                MirrorChannel(channels, peripheralsState, DetailChannel.Peripherals, DateTime.Now.ToString("HH:mm:ss"));
                peripheralsTask = null;
            }
            if (lowTask is { IsCompleted: true })
            {
                try
                {
                    var result = lowTask.GetAwaiter().GetResult();
                    if (result.IsSuccess && result.Value != null)
                    {
                        var low = result.Value;
                        if (low.Freqs.Count > 0) lastFreqs = low.Freqs;
                        if (low.Cooling.Count > 0) lastCooling = low.Cooling;
                        lastGpu = MergeGpu(lastGpu, low.Gpu);
                        if (low.Storage is { Rows.Count: > 0 }) lastStorage = low.Storage;
                        // 网络/电池是"会真的变成没有"的状态：整份替换。
                        // 若按字段合并，断网后旧 SSID、拔电池后旧电量会一直挂在页面上，那是谎报。
                        if (low.Network != null) lastNetwork = low.Network;
                        if (low.Battery != null) lastBattery = low.Battery;
                        lastDisplay = MergeDisplay(lastDisplay, low.Display);
                        // 本轮每条低频命令的成败都记账：界面用它说"以下为上次有效数据（上次成功 …）"，
                        // 出现 adb 抖动的轮次才能和"设备真的没这项"区分开。
                        // 时刻用当前时钟，快照的 snapshotTimestamp 要到本轮后面才定下来
                        var lowDoneAt = DateTime.Now.ToString("HH:mm:ss");
                        foreach (var channel in lowChannels)
                        {
                            if (low.FailedChannels?.Contains(channel) == true) channels.Failed(channel);
                            else channels.Succeeded(channel, lowDoneAt);
                        }
                    }
                }
                catch
                {
                    // 整条低频任务抛异常：所有低频通道按本轮失败记账，不再像早先 catch {} 那样静默吞掉
                    foreach (var channel in lowChannels) channels.Failed(channel);
                }
                lowCompletedRefreshId = Math.Max(lowCompletedRefreshId, lowTaskRefreshId);
                lowTask = null;
            }
            if (freqTask is { IsCompleted: true })
            {
                try
                {
                    var freqs = freqTask.GetAwaiter().GetResult();
                    if (freqs.Count > 0)
                    {
                        lastFreqs = freqs;
                        channels.Succeeded(DetailChannel.CpuFreq, DateTime.Now.ToString("HH:mm:ss"));
                    }
                    else channels.Failed(DetailChannel.CpuFreq);
                }
                catch { channels.Failed(DetailChannel.CpuFreq); }
                freqTask = null;
            }

            var current = _manager.Get(serial);
            var online = current is { AdbState: AdbState.Connected };
            if (!online)
            {
                ReportSnapshot(entry, new DetailSnapshot
                {
                    Serial = serial,
                    Timestamp = DateTime.Now.ToString("HH:mm:ss"),
                    Online = false,
                    CompletedRefreshId = entry.RequestedRefreshId,
                });
                try { Task.Delay(TimeSpan.FromSeconds(1.0), ct).GetAwaiter().GetResult(); }
                catch (OperationCanceledException) { break; }
                continue;
            }

            // 静态信息只读已由 StaticInfoService 写好的缓存，这里不再发起固定信息查询
            var freshCache = current!.GetStaticInfo();
            var thermalProtection = freshCache.Fetched ? freshCache.ThermalProtection : null;

            double? cpuUsage;
            List<CpuCore> cpuCores;
            var memory = lastMemory;
            var temperature = lastTemperature;
            var zones = lastZones;
            List<AppMemInfo> topApps = lastTopApps;
            var snapshotTimestamp = DateTime.Now.ToString("HH:mm:ss");
            var sharedMetrics = _monitor?.GetLatestMetrics(serial);
            if (sharedMetrics != null)
            {
                // CPU 刻意保持"整轮同进同出"：总使用率与每核列表必须来自同一次 /proc/stat 采样，
                // 跨轮沿用会拼出一条对不上的排行
                cpuUsage = sharedMetrics.CpuUsage;
                cpuCores = sharedMetrics.CpuCores;
                if (sharedMetrics.Memory != null)
                {
                    memory = sharedMetrics.Memory;
                    lastMemory = memory;
                }
                // 温度与内存同一口径：这一轮没读到就沿用上一轮，别把整页温度塌成 --
                if (sharedMetrics.Temperature != null)
                {
                    temperature = sharedMetrics.Temperature;
                    lastTemperature = temperature;
                }
                if (sharedMetrics.ThermalRaw.Count > 0)
                {
                    zones = sharedMetrics.ThermalRaw;
                    lastZones = zones;
                }
                if (sharedMetrics.Battery != null)
                {
                    lastBattery ??= new BatteryDetail();
                    ApplySharedBattery(lastBattery, sharedMetrics.Battery);
                }
                if (sharedMetrics.Screen != null)
                {
                    lastDisplay ??= new DisplayDetail();
                    ApplySharedScreen(lastDisplay, sharedMetrics.Screen);
                }
                if (sharedMetrics.Timestamp.Length >= 8)
                    snapshotTimestamp = sharedMetrics.Timestamp[^8..];
                // 高频侧同样记账：主监控这一轮没给 CPU/内存或温度，页面要能说明用的是旧值
                channels.SucceededIf(sharedMetrics.CpuUsage != null && sharedMetrics.Memory != null,
                    DetailChannel.Monitor, snapshotTimestamp);
                channels.SucceededIf(sharedMetrics.Temperature != null,
                    DetailChannel.Temperature, snapshotTimestamp);
                highCompletedRefreshId = Math.Max(highCompletedRefreshId, entry.RequestedRefreshId);
            }
            else
            {
                // 未开启主监控时，详情保留独立采集能力。
                var standalone = _manager.Get(serial);
                if (standalone == null) break;
                var standaloneProfile = CollectProfiles.For(standalone);
                var cpuTask = Task.Run(
                    () => cpuCollector.Collect(() => _manager.Router.Shell(standalone, standaloneProfile.StatCommand,
                        priority: HdcCommandRunner.CommandPriority.Realtime, ct: ct), ct), ct);
                var memTask = Task.Run(() => Safe(standalone, standaloneProfile.MemoryCommand,
                    priority: HdcCommandRunner.CommandPriority.Realtime, ct: ct), ct);
                var thermalTask = Task.Run(() => Safe(standalone, standaloneProfile.ThermalCommand,
                    priority: HdcCommandRunner.CommandPriority.Realtime, ct: ct), ct);
                var standaloneFreqTask = standaloneProfile.CpuFreqCommand != null
                    ? Task.Run(() => Safe(standalone, standaloneProfile.CpuFreqCommand,
                        priority: HdcCommandRunner.CommandPriority.Realtime, ct: ct), ct)
                    : Task.FromResult<string?>(null);
                try
                {
                    Task.WaitAll(new Task[] { cpuTask, memTask, thermalTask, standaloneFreqTask });
                    var cpuResult = cpuTask.Result;
                    if (cpuResult == null) break;
                    (cpuUsage, cpuCores) = (cpuResult.Value.Total, cpuResult.Value.Cores);

                    var memText = memTask.Result;
                    if (memText != null)
                    {
                        try
                        {
                            memory = new MemoryCollector().Collect(memText);
                            lastMemory = memory;
                        }
                        catch (Exception) { }
                    }

                    var thermalText = thermalTask.Result;
                    if (thermalText != null)
                    {
                        (temperature, zones) = thermalCollector.Collect(thermalText);
                        lastTemperature = temperature;
                        lastZones = zones;
                    }
                    channels.SucceededIf(thermalText != null, DetailChannel.Temperature, snapshotTimestamp);

                    var freqText = standaloneFreqTask.Result;
                    if (freqText != null)
                    {
                        var freqs = DetailParser.ParseCpuFreqs(freqText);
                        if (freqs.Count > 0) lastFreqs = freqs;
                    }
                    channels.SucceededIf(freqText != null, DetailChannel.CpuFreq, snapshotTimestamp);
                    channels.SucceededIf(memory != null, DetailChannel.Monitor, snapshotTimestamp);
                    highCompletedRefreshId = Math.Max(highCompletedRefreshId, entry.RequestedRefreshId);
                }
                catch (AggregateException ae)
                {
                    // 取消或任一高频命令失败：退出本轮采集
                    channels.Failed(DetailChannel.Monitor);
                    channels.Failed(DetailChannel.Temperature);
                    channels.Failed(DetailChannel.CpuFreq);
                    if (ae.InnerExceptions.Any(e => e is OperationCanceledException)) break;
                    try { Task.Delay(TimeSpan.FromMilliseconds(500), ct).GetAwaiter().GetResult(); }
                    catch (OperationCanceledException) { break; }
                    continue;
                }
            }

            // 先以高频数据 + 低频缓存拼出快照立即上报：首屏 1s 内先有 CPU/内存/温度
            var cpuDetail = DetailParser.BuildCpuDetail(
                cpuCores.Count, cpuUsage, cpuCores, lastFreqs, lastCooling);

            HardwareDetail? hardware = null;
            if (static_ != null)
            {
                var storageTotal = lastStorage?.Data?.TotalKb;
                hardware = DetailParser.BuildHardwareDetail(static_,
                    ramMb: memory?.TotalMb, storageTotalKb: storageTotal);
                if (lastGpu is { Renderer.Length: > 0 }) hardware.Gpu = lastGpu.Renderer;
            }

            // 静态信息（系统页与硬件页的数据源）由 StaticInfoService 采一次，这里只记"拿到没有"，
            // 让页面能说清"整页空白"是没采到而不是设备没有
            channels.SucceededIf(freshCache.Fetched, DetailChannel.StaticInfo, snapshotTimestamp);

            DetailSnapshot Build() => new()
            {
                Serial = serial,
                Timestamp = snapshotTimestamp,
                Online = true,
                Static = static_,
                Cpu = cpuDetail,
                Memory = memory,
                Temperature = temperature,
                Zones = zones,
                Display = lastDisplay,
                Gpu = lastGpu,
                Battery = lastBattery,
                Storage = lastStorage,
                Network = lastNetwork,
                System = system,
                Hardware = hardware,
                ThermalProtection = thermalProtection,
                Peripherals = lastPeripherals,
                PeripheralsUpdated = peripheralsUpdated,
                PeripheralsState = peripheralsState,
                TopApps = topApps,
                TopAppsUpdated = topAppsUpdated,
                TopAppsState = topAppsState,
                TopAppsLoading = topAppsTask != null,
                TopCpuProcesses = lastTopCpuProcesses,
                TopCpuPercentBasis = lastTopCpuPercentBasis,
                TopCpuProcessesUpdated = topCpuUpdated,
                TopCpuProcessesState = topCpuState,
                TopCpuProcessesLoading = topCpuTask != null,
                CompletedRefreshId = completedRefreshId,
                Channels = channels.Snapshot(),
            };

            completedRefreshId = CompletedRefreshId();
            ReportSnapshot(entry, Build());

            // 低频项：间隔到或"立即刷新"时重采；采完再补报一次完整快照
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var requestedRefreshId = entry.RequestedRefreshId;
            var refreshCorePending = requestedRefreshId > lowCompletedRefreshId;
            if (now - lastLow >= LowIntervalSeconds || lastLow == 0.0 || requestedRefreshId > lowCompletedRefreshId)
            {
                if (!refreshCorePending && supportsMemoryTop && topAppsTask == null
                    && DateTimeOffset.UtcNow - lastTopAppsAt >= TimeSpan.FromSeconds(30))
                {
                    lastTopAppsAt = DateTimeOffset.UtcNow;
                    // Top Apps 按自己的 30 秒节奏后台采集，不把一次手动刷新变成昂贵的强制 meminfo。
                    topAppsTaskRefreshId = 0;
                    topAppsState = DetailChannelState.Loading;
                    topAppsTask = Task.Run(() => CollectTopApps(serial, ct), ct);
                }
                if (freqTask == null)
                {
                    // 频率命令独立执行，跟随低频节奏但不等低频链；手动刷新同样触发
                    freqTask = Task.Run(() =>
                    {
                        var text = SafeLow(serial, DetailParser.CpuFreqCommand, ct: ct);
                        return text == null ? new List<CpuFreqInfo>() : DetailParser.ParseCpuFreqs(text);
                    }, ct);
                }
                if (lowTask == null)
                {
                    lastLow = now;
                    lowTaskRefreshId = requestedRefreshId > lowCompletedRefreshId ? requestedRefreshId : 0;
                    var zonesSnapshot = zones.ToList();
                    lowTask = Task.Run(() => CollectLow(zonesSnapshot, serial, ct), ct);
                }
            }

            if (!refreshCorePending && topCpuTask == null
                && DateTimeOffset.UtcNow - lastTopCpuAt >= TimeSpan.FromSeconds(TopCpuIntervalSeconds))
            {
                lastTopCpuAt = DateTimeOffset.UtcNow;
                // top -d 1 本身会等待采样窗口；手动刷新不应同步等待它。
                topCpuTaskRefreshId = 0;
                topCpuState = DetailChannelState.Loading;
                topCpuTask = Task.Run(() => CollectTopCpu(serial, cpuCores.Count, ct), ct);
            }

            if (!refreshCorePending && peripheralsTask == null
                && (lastPeripherals == null || requestedRefreshId > peripheralsCompletedRefreshId))
            {
                peripheralsTaskRefreshId = requestedRefreshId > peripheralsCompletedRefreshId ? requestedRefreshId : 0;
                peripheralsState = DetailChannelState.Loading;
                peripheralsTask = Task.Run(() => CollectPeripherals(serial, ct), ct);
            }

            try
            {
                // 等待下一轮；"立即刷新"通过 RefreshSignal 唤醒，跳过等待
                var idx = WaitHandle.WaitAny(
                    new[] { ct.WaitHandle, entry.RefreshSignal },
                    TimeSpan.FromSeconds(HighIntervalSeconds));
                if (idx == 0) break;  // 已取消
            }
            catch (OperationCanceledException) { break; }

            long CompletedRefreshId()
            {
                var requested = entry.RequestedRefreshId;
                if (requested <= completedRefreshId) return completedRefreshId;
                // 低频通道在后台继续补报快照；刷新按钮只等待高频基础数据，
                // 避免 storage/network/battery 等慢命令把详情页卡住。
                if (highCompletedRefreshId < requested)
                    return completedRefreshId;
                return requested;
            }
        }
        lock (_workers) _workers.TryRemove(serial, out _);
        entry.Dispose();
    }

    private string? Safe(string serial, string command, int? timeout = null,
        HdcCommandRunner.CommandPriority priority = HdcCommandRunner.CommandPriority.Detail,
        bool dropIfBusy = false, CancellationToken ct = default)
    {
        var dev = _manager.Get(serial);
        return dev == null ? null : Safe(dev, command, timeout, priority, dropIfBusy, ct);
    }

    private string? Safe(Device device, string command, int? timeout = null,
        HdcCommandRunner.CommandPriority priority = HdcCommandRunner.CommandPriority.Detail,
        bool dropIfBusy = false, CancellationToken ct = default)
    {
        try { return _manager.Router.Shell(device, command, timeout, priority, dropIfBusy, ct); }
        catch (DeviceTransportException) { return null; }
    }

    private string? SafeLow(string serial, string command, int? timeout = null,
        CancellationToken ct = default)
        // 低频与外设任务可能同时触发；同一 target 由 runner 串行等待，不能因繁忙直接丢掉刷新数据。
        => Safe(serial, command, timeout, HdcCommandRunner.CommandPriority.LowFrequency,
            dropIfBusy: false, ct: ct);

    private CollectionResult<LowDetailResult> CollectLow(List<ThermalZone> zones, string serial,
        CancellationToken ct)
    {
        // 低频链上的每条命令共用同一个取消令牌：worker 停止时排队中的命令立刻退出
        string? Low(string command, int? timeout = null) => SafeLow(serial, command, timeout, ct);

        // HarmonyOS：top/dumpsys/GPU devfreq/外设等 Android 专属通道首版不提供，
        // 仅保留通用存储(df)；其余区域由 UI 显示“不可获取”。
        if (_manager.Get(serial) is { IsHarmony: true } harmonyDevice)
        {
            StorageDetail? harmonyStorage = null;
            var harmonyFailed = new List<string>();
            var harmonyDf = Low(DetailParser.StorageCommand);
            if (harmonyDf != null) harmonyStorage = DetailParser.ParseDf(harmonyDf);
            else harmonyFailed.Add(DetailChannel.Storage);

            // 电池/显示/GPU 走一条合并 sysfs 命令（Android 侧对应 dumpsys + devfreq）
            GpuDetail? harmonyGpu = null;
            BatteryDetail? harmonyBattery = null;
            DisplayDetail? harmonyDisplay = null;
            var sysfsCommand = CollectProfiles.For(harmonyDevice).SysfsCommand;
            if (sysfsCommand != null)
            {
                var bundle = Low(sysfsCommand);
                if (bundle != null)
                {
                    var readings = HarmonySysfsParser.ParseBundle(bundle);
                    harmonyGpu = readings.Gpu;
                    harmonyBattery = readings.Battery.ToDetail();
                    harmonyDisplay = readings.Display;
                }
                else
                {
                    harmonyFailed.AddRange(new[]
                    {
                        DetailChannel.Battery, DetailChannel.Display, DetailChannel.Gpu,
                    });
                }
            }

            // 架构 + 每簇硬件上限 + 当前频率（DT opp / of_node phandle / 时钟树）
            var harmonyFreqs = new List<CpuFreqInfo>();
            var cpuInfoCommand = CollectProfiles.For(harmonyDevice).CpuInfoCommand;
            if (cpuInfoCommand != null)
            {
                var cpuInfoText = Low(cpuInfoCommand);
                if (cpuInfoText != null) harmonyFreqs = HarmonyCpuParser.Parse(cpuInfoText);
                else harmonyFailed.Add(DetailChannel.CpuFreq);
            }

            // top/dumpsys/GPU devfreq/外设等 Android 专属通道首版不提供，由 UI 显示"该平台不支持"
            // 网络/GPU 厂商/显示刷新率与亮屏态：一条 hidumper+ifconfig 合并命令
            NetworkDetail? harmonyNetwork = null;
            var harmonyCooling = new List<CoolingState>();
            var netBundle = Low(HarmonyHidumperParser.NetworkBundleCommand);
            if (netBundle != null)
            {
                var sections = HarmonyHidumperParser.Split(netBundle);
                harmonyNetwork = HarmonyHidumperParser.ParseNetwork(sections, serial);
                HarmonyHidumperParser.ApplyGles(harmonyGpu ??= new GpuDetail(), sections);
                if (harmonyDisplay == null) harmonyDisplay = new DisplayDetail();
                HarmonyHidumperParser.ApplyDisplayAndPower(harmonyDisplay, sections);
            }
            else harmonyFailed.AddRange(new[] { DetailChannel.Network, DetailChannel.Gpu, DetailChannel.Display });
            var coolText = Low(HarmonyProfile.CoolingCommand);
            if (coolText != null) harmonyCooling = DetailParser.ParseCooling(coolText);
            else harmonyFailed.Add(DetailChannel.Cooling);

            return CollectionResult<LowDetailResult>.Succeeded(new LowDetailResult(
                harmonyFreqs, harmonyCooling,
                harmonyGpu, harmonyStorage, harmonyNetwork, harmonyBattery, harmonyDisplay, harmonyFailed));
        }

        var freqs = new List<CpuFreqInfo>();
        var cooling = new List<CoolingState>();
        var lowFailed = new List<string>();
        // 频率已拆为独立任务；CollectLow 不再串行等待它
        var lowText = Low(DetailParser.LowFreqCommand);
        if (lowText == null)
        {
            // 限频/GPU/存储/网络/电池/屏幕这几条都挂在同一条 lowText 成功的分支里，
            // 它没回来就等于本轮这些通道全空
            lowFailed.AddRange(new[]
            {
                DetailChannel.Cooling, DetailChannel.Gpu, DetailChannel.Storage,
                DetailChannel.Network, DetailChannel.Battery, DetailChannel.Display,
            });
        }
        else
        {
            cooling = DetailParser.ParseCooling(lowText);
            var devfreqRows = DetailParser.ParseDevfreq(lowText);
            var gpu = DetailParser.SelectGpu(devfreqRows);
            var glesText = Low(DetailParser.GlesCommand);
            if (glesText != null)
            {
                var (vendor, renderer, version) = DetailParser.ParseGles(glesText);
                gpu.Vendor = vendor;
                gpu.Renderer = renderer;
                gpu.Version = version;
            }
            else lowFailed.Add(DetailChannel.Gpu);
            foreach (var zone in zones)
            {
                if (zone.TempC != null && zone.Type.ToLowerInvariant().Contains("gpu"))
                {
                    gpu.TempC = zone.TempC;
                    break;
                }
            }

            StorageDetail? storage = null;
            var dfText = Low(DetailParser.StorageCommand);
            if (dfText != null) storage = DetailParser.ParseDf(dfText);
            else lowFailed.Add(DetailChannel.Storage);

            NetworkDetail? network = null;
            var networkText = Low(DetailParser.NetworkCommand);
            if (networkText != null)
            {
                // SSID 独立探测：dumpsys wifi 在部分设备 Broken pipe/超时
                var ssidText = Low(DetailParser.WifiSsidCommand) ?? "";
                network = DetailParser.ParseNetwork(networkText, adbAddress: serial, ssidText: ssidText);
            }
            else lowFailed.Add(DetailChannel.Network);

            BatteryDetail? battery = null;
            DisplayDetail? display = null;
            var extrasText = Low(ExtrasParser.ExtrasCommand);
            if (extrasText != null)
            {
                battery = DetailParser.ParseBattery(extrasText);
                display = DetailParser.ParseDisplay(extrasText);
            }
            else
            {
                lowFailed.Add(DetailChannel.Battery);
                lowFailed.Add(DetailChannel.Display);
            }

        return CollectionResult<LowDetailResult>.Succeeded(new LowDetailResult(
            freqs, cooling, gpu, storage, network, battery, display, lowFailed));
        }
        return CollectionResult<LowDetailResult>.Succeeded(new LowDetailResult(
            freqs, cooling, null, null, null, null, null, lowFailed));
    }

    /// <summary>
    /// 把已有的通道状态镜像进 <see cref="ChannelTracker"/>，让 TopApps/TopCpu/外设这三档
    /// 也拿到"最后一次成功采集时刻"（它们本来就有失败/后台刷新横幅，只是没有出处）。
    /// Loading 与 Unchanged 不动记录——那不是本轮结论。
    /// </summary>
    public static void MirrorChannel(ChannelTracker channels, DetailChannelState state, string channel, string clock)
    {
        switch (state)
        {
            case DetailChannelState.Success: channels.Succeeded(channel, clock); break;
            case DetailChannelState.Failed: channels.Failed(channel); break;
            case DetailChannelState.NotSupported: channels.NotSupported(channel); break;
        }
    }

    /// <summary>
    /// 主监控的高频屏幕值合进详情缓存：**只覆盖这一轮真取到的项**。
    /// 鸿蒙的 Screen 由 sysfs 生成、RefreshRate 恒 null，早先无条件赋值会把低频 hidumper
    /// 采到的 60Hz 每 1.5 秒抹掉一次——界面上"刷新率 --"就是这么来的，不是设备没给。
    /// </summary>
    public static void ApplySharedScreen(DisplayDetail target, ScreenInfo screen)
    {
        if (screen.Width != null) target.Width = screen.Width;
        if (screen.Height != null) target.Height = screen.Height;
        if (screen.RefreshRate != null) target.RefreshRate = screen.RefreshRate;
        if (screen.Awake != null) target.Awake = screen.Awake;
    }

    /// <summary>电池同理：null 是"这一轮没读到"，不能当成"这块电池没电了"去覆盖详情通道的值。</summary>
    public static void ApplySharedBattery(BatteryDetail target, BatteryInfo battery)
    {
        if (battery.Level != null) target.Level = battery.Level;
        if (battery.TemperatureC != null) target.TemperatureC = battery.TemperatureC;
    }

    /// <summary>
    /// 低频详情合并：<paramref name="fresh"/> 是本轮结果，null 表示整通道失败（保留上一轮）。
    /// 屏幕的**硬件属性**（分辨率/DPI/刷新率/亮度及其上限）不会因为"这一轮没读到"而消失，所以本轮为 null
    /// 时沿用上一轮；<see cref="DisplayDetail.Awake"/> 与 <see cref="DisplayDetail.Locked"/> 是会真的翻面的状态，
    /// 按本轮原样覆盖（包括 null）。
    /// 早先这里是整对象替换：鸿蒙 sysfs 与 hidumper 两段拼一份 DisplayDetail（<c>:537</c> 还会补一个空的），
    /// 任一段失败就把另一段已经采到的亮度或刷新率抹成 null；Android 的 extras 一条命令里 brightness
    /// 取空也会把上一轮的真实亮度顶掉。
    /// </summary>
    public static DisplayDetail? MergeDisplay(DisplayDetail? previous, DisplayDetail? fresh)
    {
        if (fresh == null) return previous;
        if (previous == null) return fresh;
        fresh.Width ??= previous.Width;
        fresh.Height ??= previous.Height;
        fresh.DensityDpi ??= previous.DensityDpi;
        fresh.RefreshRate ??= previous.RefreshRate;
        fresh.Brightness ??= previous.Brightness;
        fresh.BrightnessMax ??= previous.BrightnessMax;
        return fresh;
    }

    /// <summary>
    /// GPU 合并，口径同上：厂商/渲染器/GL 版本/节点/调速器/硬件上限属硬件身份，本轮没读到就沿用；
    /// 当前频率、负载、温度是实时量，按本轮覆盖。
    /// </summary>
    public static GpuDetail? MergeGpu(GpuDetail? previous, GpuDetail? fresh)
    {
        if (fresh == null) return previous;
        if (previous == null) return fresh;
        if (string.IsNullOrWhiteSpace(fresh.Vendor)) fresh.Vendor = previous.Vendor;
        if (string.IsNullOrWhiteSpace(fresh.Renderer)) fresh.Renderer = previous.Renderer;
        if (string.IsNullOrWhiteSpace(fresh.Version)) fresh.Version = previous.Version;
        if (string.IsNullOrWhiteSpace(fresh.Node)) fresh.Node = previous.Node;
        if (string.IsNullOrWhiteSpace(fresh.Governor)) fresh.Governor = previous.Governor;
        fresh.MaxMhz ??= previous.MaxMhz;
        return fresh;
    }

    /// <summary>
    /// 该设备是否具备"应用内存 Top10"通道：Android 走 dumpsys meminfo（有 ExtrasCommand 即代表
    /// 整套 dumpsys 可用），鸿蒙走 /proc/&lt;pid&gt;/smaps_rollup 的 MemoryTopCommand。
    /// 设备已消失时按"可尝试"处理，交给采集本身去失败。
    /// </summary>
    public static bool SupportsMemoryTop(Device? device)
    {
        if (device == null) return true;
        var profile = CollectProfiles.For(device);
        return profile.MemoryTopCommand != null || profile.SupportsExtras;
    }

    private CollectionResult<List<AppMemInfo>> CollectTopApps(string serial, CancellationToken ct)
    {
        string? Low(string command, int? timeout = null) => SafeLow(serial, command, timeout, ct);

        // 鸿蒙没有 dumpsys meminfo，但 /proc/<pid>/smaps_rollup 的 Pss 就是同一口径，
        // 因此走 profile 的 MemoryTopCommand；只有两边都拿不到时才谈"不支持"
        var topDevice = _manager.Get(serial);
        var topCommand = topDevice == null ? null : CollectProfiles.For(topDevice).MemoryTopCommand;
        if (topCommand != null)
        {
            var bundle = Low(topCommand, TopAppsAdbTimeoutSeconds);
            if (bundle == null) return CollectionResult<List<AppMemInfo>>.Failed();
            var apps = HarmonySysfsParser.ParseMemoryTop(bundle);
            return apps.Count > 0
                ? CollectionResult<List<AppMemInfo>>.Succeeded(apps)
                : CollectionResult<List<AppMemInfo>>.Failed();
        }
        var memText = Low("dumpsys meminfo", TopAppsAdbTimeoutSeconds);
        if (memText == null) return CollectionResult<List<AppMemInfo>>.Failed();
        try { return CollectionResult<List<AppMemInfo>>.Succeeded(DetailParser.ParseTopApps(memText)); }
        catch { return CollectionResult<List<AppMemInfo>>.Failed(); }
    }

    private CollectionResult<TopCpuSample> CollectTopCpu(string serial, int logicalCoreCount,
        CancellationToken ct)
    {
        string? Low(string command, int? timeout = null) => SafeLow(serial, command, timeout, ct);

        // 鸿蒙可用：实测 toybox top -bn1 输出与 Android 同形，现成解析器得到 PerCore 口径的排行
        var cpuText = Low(TopCpuCommand, TopCpuAdbTimeoutSeconds);
        if (cpuText == null) return CollectionResult<TopCpuSample>.Failed();
        try
        {
            var sample = DetailParser.ParseTopCpuSample(cpuText, logicalCoreCount);
            var truncatedPids = sample.Processes
                .Where(process => process.ProcessId > 0 && process.Name.EndsWith('+'))
                .Select(process => process.ProcessId)
                .Distinct()
                .ToList();
            if (truncatedPids.Count > 0)
            {
                var processNamesCommand = $"for p in {string.Join(" ", truncatedPids)}; do " +
                    "n=$(tr '\\000' '\\n' < /proc/$p/cmdline 2>/dev/null | head -n 1); " +
                    "if [ -n \"$n\" ]; then echo \"$p|$n\"; fi; done; true";
                var processNamesText = Low(processNamesCommand, TopCpuAdbTimeoutSeconds);
                if (processNamesText != null)
                    sample = DetailParser.RestoreTruncatedTopCpuProcessNames(sample, processNamesText);
            }
            return CollectionResult<TopCpuSample>.Succeeded(sample);
        }
        catch { return CollectionResult<TopCpuSample>.Failed(); }
    }

    private CollectionResult<PeripheralDetail> CollectPeripherals(string serial, CancellationToken ct)
    {
        string? Low(string command, int? timeout = null) => SafeLow(serial, command, timeout, ct);

        // 鸿蒙走 hidumper（实测 BluetoothHost/UsbService/CameraService/AudioPolicyService 均有输出）。
        // 拿不到就是 Failed，不再写"该平台不支持"——那条结论已被真机推翻。
        var device = _manager.Get(serial);
        if (device is { IsHarmony: true })
        {
            var bundle = Low(HarmonyHidumperParser.PeripheralBundleCommand, PeripheralAdbTimeoutSeconds);
            if (bundle == null) return CollectionResult<PeripheralDetail>.Failed();
            try
            {
                var detail = HarmonyHidumperParser.ParsePeripherals(
                    HarmonyHidumperParser.Split(bundle));
                return HasPeripheralData(detail)
                    ? CollectionResult<PeripheralDetail>.Succeeded(detail)
                    : CollectionResult<PeripheralDetail>.Failed();
            }
            catch { return CollectionResult<PeripheralDetail>.Failed(); }
        }
        var text = Low(DetailParser.PeripheralCommand, PeripheralAdbTimeoutSeconds);
        if (text == null) return CollectionResult<PeripheralDetail>.Failed();
        try { return CollectionResult<PeripheralDetail>.Succeeded(DetailParser.ParsePeripherals(text)); }
        catch { return CollectionResult<PeripheralDetail>.Failed(); }
    }

    private static bool HasPeripheralData(PeripheralDetail d)
        => d.BluetoothState.Length > 0 || d.UsbState.Length > 0 || d.CameraCount != null
            || d.AudioOutputDevice.Length > 0 || d.AudioInputDevice.Length > 0;

    private void ReportSnapshot(DetailWorkerEntry worker, DetailSnapshot snapshot)
    {
        if (_shuttingDown || !IsCurrent(worker.Serial, worker)) return;
        _latestSnapshots[worker.Serial] = snapshot;
        SnapshotReady?.Invoke(worker.Serial, snapshot);
    }

    private bool IsCurrent(string serial, DetailWorkerEntry worker)
        => _workers.TryGetValue(serial, out var entry) && ReferenceEquals(entry, worker);

    public void Shutdown()
    {
        if (_shuttingDown) return;
        _shuttingDown = true;
        List<DetailWorkerEntry> entries;
        lock (_workers) entries = _workers.Values.ToList();
        _workers.Clear();
        _latestSnapshots.Clear();
        foreach (var e in entries) e.Cts.Cancel();
        _manager.Router.KillAll();
        foreach (var e in entries)
        {
            try { e.Task.Wait(TimeSpan.FromSeconds(AppConfig.WorkerJoinTimeoutSeconds)); } catch (Exception) { }
            e.Dispose();
        }
        StaticService.Shutdown();
    }
}

internal sealed class DetailWorkerEntry : IDisposable
{
    private int _disposed;
    public DetailWorkerEntry(string serial, CancellationTokenSource cts)
    {
        Serial = serial;
        Cts = cts;
        RefreshSignal = new AutoResetEvent(false);
    }

    public string Serial { get; }
    public CancellationTokenSource Cts { get; }
    public AutoResetEvent RefreshSignal { get; }
    private long _requestedRefreshId;
    public long RequestedRefreshId => Interlocked.Read(ref _requestedRefreshId);
    public Task Task { get; set; } = Task.CompletedTask;

    public void RequestRefresh(long refreshId) => Interlocked.Exchange(ref _requestedRefreshId, refreshId);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        RefreshSignal.Dispose();
        Cts.Dispose();
    }
}

internal sealed record CollectionResult<T>(bool IsSuccess, T? Value, bool NotSupported = false)
    where T : class
{
    public static CollectionResult<T> Succeeded(T value) => new(true, value);
    public static CollectionResult<T> Failed() => new(false, null);
    /// <summary>该平台不提供此通道，不参与重试退避，UI 显示"该平台不支持"。</summary>
    public static CollectionResult<T> Unsupported() => new(false, null, true);
}

internal sealed record LowDetailResult(
    List<CpuFreqInfo> Freqs,
    List<CoolingState> Cooling,
    GpuDetail? Gpu,
    StorageDetail? Storage,
    NetworkDetail? Network,
    BatteryDetail? Battery,
    DisplayDetail? Display,
    // 本轮哪些低频通道的命令没回来（DetailChannel 常量）
    List<string>? FailedChannels = null);

/// <summary>
/// 通道健康度累加器。失败时**保留**上一次成功时刻——界面要说"以下为上次有效数据（上次成功 08:12:03）"，
/// 不能把出处一起抹掉；也没成功过时才是"该通道还没采到过数据"。
/// </summary>
public sealed class ChannelTracker
{
    private readonly Dictionary<string, ChannelStatus> _map = new();

    public void Succeeded(string channel, string clock)
        => _map[channel] = new ChannelStatus(DetailChannelState.Success, clock);

    public void Failed(string channel) => Mark(channel, DetailChannelState.Failed);

    public void NotSupported(string channel) => Mark(channel, DetailChannelState.NotSupported);

    public void SucceededIf(bool condition, string channel, string clock)
    {
        if (condition) Succeeded(channel, clock);
        else Failed(channel);
    }

    private void Mark(string channel, DetailChannelState state)
    {
        _map.TryGetValue(channel, out var previous);
        _map[channel] = new ChannelStatus(state, previous?.LastSuccessTime);
    }

    public ChannelStatus Status(string channel)
        => _map.TryGetValue(channel, out var status)
            ? status
            : new ChannelStatus(DetailChannelState.Unchanged, null);

    public Dictionary<string, ChannelStatus> Snapshot() => new(_map);
}
