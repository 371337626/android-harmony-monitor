using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AdbMonitor.Core;
using AdbMonitor.Core.Adb;
using AdbMonitor.Core.Collectors;
using AdbMonitor.Core.Models;

namespace AdbMonitor.Services;

/// <summary>
/// 实时监控服务：每台设备一个异步采集循环；健康评估（滞回）、历史采样节流、
/// 设置热更新（对应 services/monitor_service.py）。
/// </summary>
public sealed class MonitorService : IDisposable
{
    public event Action<DeviceMetrics>? MetricsReceived;
    public event Action<string, CollectorState, string>? CollectorStateChanged;
    /// <summary>serial, DeviceHealthStatus | null（null=不再监控，UI 清除健康标记）。</summary>
    public event Action<string, DeviceHealthStatus?>? HealthChanged;

    private readonly AdbClient _client;
    private readonly DeviceManager _manager;
    private readonly SettingsService? _settings;
    private readonly double _sampleGap;
    private double _interval;
    private double _historyInterval;
    private int _historyMax;
    private volatile bool _historyEnabled;
    private Dictionary<string, int> _thresholds;

    private readonly ConcurrentDictionary<string, DeviceWorker> _workers = new();
    private readonly List<DeviceWorker> _allWorkers = new();
    private readonly object _allLock = new();
    private bool _shuttingDown;

    private readonly Dictionary<string, DeviceHealthEvaluator> _healthEval = new();
    private readonly Dictionary<string, DeviceHealthStatus> _healthStatus = new();
    private readonly Dictionary<string, DeviceMetrics> _lastMetrics = new();
    private readonly object _lock = new();

    private HistoryStore? _historyStore;
    private HistoryWriter? _historyWriter;
    private readonly Dictionary<string, double> _historyLastTs = new();
    private readonly object _historyLock = new();

    public MonitorService(AdbClient client, DeviceManager manager,
        double? interval = null, double sampleGap = AppConfig.CpuSampleGapSeconds,
        SettingsService? settings = null)
    {
        _client = client;
        _manager = manager;
        _settings = settings;
        _interval = interval ?? (settings != null ? settings.GetInt("monitor_interval") : AppConfig.MonitorIntervalSeconds);
        _sampleGap = sampleGap;
        _historyInterval = settings != null ? settings.GetInt("history_interval") : AppConfig.HistoryIntervalSeconds;
        _historyMax = settings != null ? settings.GetInt("history_max_records") : AppConfig.MaxHistoryPoints;
        _historyEnabled = settings != null
            ? settings.GetBool("history_enabled")
            : Convert.ToBoolean(AppConfig.LoadAppSettings().GetValueOrDefault("history_enabled", false));
        _thresholds = CurrentThresholds();
        if (_historyEnabled) EnsureHistory();
        if (_settings != null) _settings.Changed += OnSettingsChanged;
        _manager.DeviceStateChanged += OnDeviceUpdated;
    }

    // ---------- 阈值 ----------

    private Dictionary<string, int> CurrentThresholds()
    {
        var keys = new[]
        {
            "cpu_warning", "cpu_critical", "memory_warning", "memory_critical",
            "cpu_temp_warning", "cpu_temp_critical", "gpu_temp_warning", "gpu_temp_critical",
            "battery_warning", "battery_critical",
        };
        if (_settings != null)
        {
            var result = new Dictionary<string, int>();
            foreach (var key in keys) result[key] = _settings.GetInt(key);
            return result;
        }
        return DeviceHealthEvaluator.DefaultThresholds();
    }

    private void OnSettingsChanged(Dictionary<string, object> changed)
    {
        var keys = changed.Keys.ToHashSet();
        if (keys.Contains("monitor_interval"))
        {
            _interval = Convert.ToDouble(changed["monitor_interval"]);
            // 只更新 Worker 参数，不重建任务、不断开 ADB
            foreach (var worker in _workers.Values)
                worker.SetInterval(_interval);
        }
        if (keys.Contains("history_interval"))
            lock (_historyLock) _historyInterval = Convert.ToDouble(changed["history_interval"]);
        if (keys.Contains("history_max_records"))
        {
            _historyMax = Convert.ToInt32(changed["history_max_records"]);
            if (_historyStore != null)
            {
                _historyStore.MaxPoints = _historyMax;
                // 只裁超出部分，保留最新 N 条，不动其他设备
                _historyStore.TrimAllToMax(_historyMax);
            }
        }
        if (keys.Contains("history_enabled"))
        {
            _historyEnabled = Convert.ToBoolean(changed["history_enabled"]);
            if (_historyEnabled) EnsureHistory();
            else lock (_historyLock) _historyLastTs.Clear();
        }

        var thresholdKeys = new HashSet<string>
        {
            "cpu_warning", "cpu_critical", "memory_warning", "memory_critical",
            "cpu_temp_warning", "cpu_temp_critical", "gpu_temp_warning", "gpu_temp_critical",
            "battery_warning", "battery_critical",
        };
        if (keys.Overlaps(thresholdKeys))
        {
            _thresholds = CurrentThresholds();
            ReevaluateAll();
        }
    }

    private void ReevaluateAll()
    {
        List<KeyValuePair<string, DeviceHealthEvaluator>> evaluators;
        lock (_lock) evaluators = _healthEval.ToList();
        foreach (var (serial, evaluator) in evaluators)
        {
            evaluator.UpdateThresholds(_thresholds);
            var status = evaluator.LastMetrics != null ? evaluator.Evaluate(evaluator.LastMetrics) : null;
            if (status == null) continue;
            lock (_lock) _healthStatus[serial] = status;
            HealthChanged?.Invoke(serial, status);
        }
    }

    // ---------- 对外操作（UI 只调用这些方法） ----------

    public void StartMonitor(string serial)
    {
        var device = _manager.Get(serial);
        if (device == null) return;
        _manager.SetMonitorEnabled(serial, true);
        if (device.AdbState == AdbState.Connected) StartWorker(serial);
    }

    public void StopMonitor(string serial)
    {
        _manager.SetMonitorEnabled(serial, false);
        StopWorker(serial);
        ClearHealth(serial);
    }

    public void StartAll()
    {
        foreach (var device in _manager.AllDevices())
            StartMonitor(device.Serial);
    }

    public void StopAll()
    {
        foreach (var device in _manager.AllDevices())
            StopMonitor(device.Serial);
    }

    public List<string> ActiveSerials()
        => _workers.Values.Where(w => !w.Task.IsCompleted).Select(w => w.Serial).OrderBy(s => s).ToList();

    // ---------- 健康状态查询 ----------

    public DeviceHealthStatus? GetHealth(string serial)
    {
        lock (_lock) return _healthStatus.GetValueOrDefault(serial);
    }

    public DeviceMetrics? GetLatestMetrics(string serial)
    {
        if (!_workers.TryGetValue(serial, out var worker) || worker.Task.IsCompleted)
            return null;
        lock (_lock) return _lastMetrics.GetValueOrDefault(serial);
    }

    /// <summary>返回 (normal, warning, critical)；UNKNOWN/OFFLINE 不参与统计。</summary>
    public (int Normal, int Warning, int Critical) HealthSummary()
    {
        lock (_lock)
        {
            var statuses = _healthStatus.Values.ToList();
            return (
                statuses.Count(s => s.Overall == StatusLevel.Normal),
                statuses.Count(s => s.Overall == StatusLevel.Warning),
                statuses.Count(s => s.Overall == StatusLevel.Critical));
        }
    }

    private void PublishHealth(string serial, DeviceHealthStatus? status)
    {
        lock (_lock)
        {
            if (status == null) _healthStatus.Remove(serial);
            else _healthStatus[serial] = status;
        }
        HealthChanged?.Invoke(serial, status);
    }

    private void ClearHealth(string serial)
    {
        lock (_lock)
        {
            _healthEval.Remove(serial);
            _healthStatus.Remove(serial);
            _lastMetrics.Remove(serial);
        }
        HealthChanged?.Invoke(serial, null);
    }

    // ---------- 状态联动 ----------

    private void OnDeviceUpdated(string serial)
    {
        var device = _manager.Get(serial);
        if (device == null) return;
        if (device.AdbState == AdbState.Connected && device.MonitorEnabled)
        {
            // 上线且用户要求监控：自动（重新）启动采集
            StartWorker(serial);
        }
        else if (device.AdbState != AdbState.Connected)
        {
            // 掉线/未授权：停止采集，但 monitor_enabled 保持不变
            StopWorker(serial);
            // 滞后状态随离线复位，避免重连后沿用上一台/上次的告警档
            lock (_lock)
            {
                if (_healthEval.Remove(serial, out var evaluator))
                    evaluator.Reset();
            }
            PublishHealth(serial, DeviceHealthStatus.Offline());
        }
    }

    private void StartWorker(string serial)
    {
        if (_shuttingDown) return;
        if (_workers.TryGetValue(serial, out var existing) && !existing.Task.IsCompleted)
            return;
        var cts = new CancellationTokenSource();
        var worker = new DeviceWorker(serial, _interval, _sampleGap, cts);
        worker.Task = Task.Run(() => WorkerLoop(worker, cts.Token));
        _workers[serial] = worker;
        lock (_allLock) _allWorkers.Add(worker);
        _manager.SetCollectorState(serial, CollectorState.Running);
        // 首个样本到达前显示 UNKNOWN（--），不得伪装 0/NORMAL
        PublishHealth(serial, DeviceHealthStatus.Unknown());
    }

    private void StopWorker(string serial)
    {
        if (!_workers.TryRemove(serial, out var worker)) return;
        worker.Cts.Cancel();
        _manager.SetCollectorState(serial, CollectorState.Stopped);
        CollectorStateChanged?.Invoke(serial, CollectorState.Stopped, "");
    }

    // ---------- 单设备采集循环 ----------

    private void WorkerLoop(DeviceWorker worker, CancellationToken ct)
    {
        var cpuCollector = new CpuCollector(_sampleGap);
        var memoryCollector = new MemoryCollector();
        var thermalCollector = new ThermalCollector();

        while (!ct.IsCancellationRequested)
        {
            var device = _manager.Get(worker.Serial);
            if (device == null) break;
            var profile = CollectProfiles.For(device);
            var roundStarted = DateTime.UtcNow;
            try
            {
                // 四条命令并发下发。串行时单轮实测 2.0s（stat 182 + meminfo 202 +
                // thermal 1045 + extras 603 ms），再叠加"轮次结束后等一个间隔"，节拍被拉到 4s。
                // CPU 首轮内部做双采样；之后与上一周期快照做差，等待可取消
                var cpuTask = Task.Run(() => cpuCollector.Collect(
                    () => _manager.Router.Shell(device, profile.StatCommand,
                        priority: HdcCommandRunner.CommandPriority.Realtime, ct: ct), ct), ct);
                var memTask = Task.Run(() => memoryCollector.Collect(
                    _manager.Router.Shell(device, profile.MemoryCommand,
                        priority: HdcCommandRunner.CommandPriority.Realtime, ct: ct)), ct);
                var thermalTask = Task.Run(() => thermalCollector.Collect(
                    _manager.Router.Shell(device, profile.ThermalCommand,
                        priority: HdcCommandRunner.CommandPriority.Realtime, ct: ct)), ct);

                // 电池/屏幕为卡片摘要字段：仅平台支持时采集，单段失败不得拖垮 CPU/内存/温度主链路
                var extrasTask = Task.Run<(BatteryInfo?, ScreenInfo?)>(() =>
                {
                    try
                    {
                        if (profile.SupportsExtras && profile.ExtrasCommand != null)
                            return ExtrasParser.ParseExtras(
                                _manager.Router.Shell(device, profile.ExtrasCommand,
                                    priority: HdcCommandRunner.CommandPriority.Realtime, ct: ct));
                        // 鸿蒙：一条合并 sysfs 命令取电池与亮屏（未接电池时电量为 null，不报 0%）
                        if (profile.SysfsCommand != null)
                        {
                            var readings = HarmonySysfsParser.ParseBundle(
                                _manager.Router.Shell(device, profile.SysfsCommand,
                                    priority: HdcCommandRunner.CommandPriority.Realtime, ct: ct));
                            return (readings.Battery.ToCardInfo(), readings.Display.ToScreenInfo());
                        }
                    }
                    catch (DeviceTransportException) { }
                    return (null, null);
                }, ct);

                // WhenAll 等全部结束后才抛出首个异常，保持与串行版一致的"单设备异常只标记自身"语义
                Task.WhenAll(cpuTask, memTask, thermalTask, extrasTask).GetAwaiter().GetResult();

                var cpuResult = cpuTask.Result;
                if (cpuResult == null) break;
                var memory = memTask.Result;
                var (temperature, thermalRaw) = thermalTask.Result;
                var (battery, screen) = extrasTask.Result;

                var metrics = new DeviceMetrics
                {
                    Timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                    Serial = worker.Serial,
                    CpuUsage = cpuResult.Value.Total,
                    CpuCores = cpuResult.Value.Cores,
                    Memory = memory,
                    Temperature = temperature,
                    ThermalRaw = thermalRaw,
                    Battery = battery,
                    Screen = screen,
                };
                ReportMetrics(worker, metrics);
            }
            catch (DeviceTransportException exc)
            {
                // 单设备失败只标记自身 ERROR，继续下个周期重试（ADB/HDC 命令异常统一在此捕获）
                ReportState(worker, CollectorState.Error, exc.Message);
            }
            catch (Exception)
            {
                // 采集解析异常同样只标记自身 ERROR
                ReportState(worker, CollectorState.Error, "采集解析失败");
            }

            if (Hold(worker, ct, roundStarted)) break;
        }

        ReportState(worker, CollectorState.Stopped, "");
        WorkerFinished(worker);
    }

    /// <summary>
    /// 等满一个采集周期。周期从本轮**开始**时刻起算，采集耗时不再叠加到节拍上；
    /// 一轮超过周期就立即进下一轮。stop 或 set_interval 均可提前唤醒。返回 true 表示应退出。
    /// </summary>
    private bool Hold(DeviceWorker worker, CancellationToken ct, DateTime roundStarted)
    {
        var lastInterval = worker.GetInterval();
        var deadline = roundStarted.AddSeconds(lastInterval);
        while (!ct.IsCancellationRequested)
        {
            var newInterval = worker.GetInterval();
            if (newInterval != lastInterval)
            {
                // 运行时修改采集周期：仍按本轮开始时刻重算截止点，不重置已用掉的时间
                deadline = roundStarted.AddSeconds(newInterval);
                lastInterval = newInterval;
            }
            var remaining = (deadline - DateTime.UtcNow).TotalSeconds;
            if (remaining <= 0) return false;
            var wait = Math.Min(remaining, 0.2);
            try { Task.Delay(TimeSpan.FromSeconds(wait), ct).GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { return true; }
        }
        return true;
    }

    // ---------- Worker 回调 ----------

    private void ReportMetrics(DeviceWorker worker, DeviceMetrics metrics)
    {
        lock (_lock)
        {
            if (_shuttingDown || !_workers.TryGetValue(worker.Serial, out var current) || current != worker)
                return;
            var evaluator = _healthEval.GetValueOrDefault(worker.Serial);
            if (evaluator == null)
            {
                evaluator = new DeviceHealthEvaluator(_thresholds);
                _healthEval[worker.Serial] = evaluator;
            }
            var health = evaluator.Evaluate(metrics);
            _healthStatus[worker.Serial] = health;
            _lastMetrics[worker.Serial] = metrics;
        }
        _manager.SetCollectorState(worker.Serial, CollectorState.Running);
        MetricsReceived?.Invoke(metrics);
        lock (_lock)
        {
            if (_healthStatus.TryGetValue(worker.Serial, out var h))
                HealthChanged?.Invoke(worker.Serial, h);
        }

        // ---------- 历史采样节流（与实时刷新解耦） ----------
        if (_historyEnabled)
        {
            EnsureHistory();
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            lock (_historyLock)
            {
                var last = _historyLastTs.GetValueOrDefault(worker.Serial, 0.0);
                if (now - last >= _historyInterval)
                {
                    _historyLastTs[worker.Serial] = now;
                    EnqueueHistory(worker.Serial, metrics, now);
                }
            }
        }
    }

    private void EnqueueHistory(string serial, DeviceMetrics metrics, double epochTs)
    {
        var memPct = metrics.Memory?.UsagePercent;
        var cpuT = metrics.Temperature.CpuL;
        var gpuT = metrics.Temperature.Gpu;
        var bat = metrics.Battery?.Level;
        var screen = metrics.Screen?.Awake;
        var point = new HistoryPoint(epochTs, serial, metrics.CpuUsage, memPct,
            cpuT, gpuT, bat, screen);
        _historyWriter?.Submit(point);
    }

    private void ReportState(DeviceWorker worker, CollectorState state, string error)
    {
        DeviceHealthStatus? health = null;
        lock (_lock)
        {
            if (_shuttingDown || !_workers.TryGetValue(worker.Serial, out var current) || current != worker)
                return;
            if (state == CollectorState.Error)
            {
                // 短暂 shell 失败不代表设备断开；已有样本时保留最后有效状态。
                if (!_healthStatus.TryGetValue(worker.Serial, out health)
                    || !_lastMetrics.ContainsKey(worker.Serial))
                {
                    health = DeviceHealthStatus.Unknown();
                    _healthStatus[worker.Serial] = health;
                }
            }
        }
        if (state == CollectorState.Error)
            HealthChanged?.Invoke(worker.Serial, health);
        _manager.SetCollectorState(worker.Serial, state, error);
        CollectorStateChanged?.Invoke(worker.Serial, state, error);
    }

    private void WorkerFinished(DeviceWorker worker)
    {
        lock (_allLock) _allWorkers.Remove(worker);
    }

    // ---------- 历史管道 ----------

    private void EnsureHistory()
    {
        lock (_historyLock)
        {
            if (_historyStore == null)
            {
                try
                {
                    _historyStore = new HistoryStore { MaxPoints = _historyMax };
                }
                catch (Exception exc)
                {
                    // DB 初始化失败（路径权限等）不影响实时监控
                    Console.Error.WriteLine($"[history] init failed: {exc.Message}");
                    return;
                }
            }
            if (_historyWriter == null)
            {
                try { _historyWriter = new HistoryWriter(_historyStore); }
                catch (Exception) { }
            }
        }
    }

    private HistoryStore? EnsureStoreReadonly()
    {
        // 仅当 DB 文件已存在时创建 store（不启动 writer）
        lock (_historyLock)
        {
            if (_historyStore == null && System.IO.File.Exists(AppConfig.HistoryDbPath))
            {
                try { _historyStore = new HistoryStore(); }
                catch (Exception) { return null; }
            }
            return _historyStore;
        }
    }

    /// <summary>返回全部设备 (条数, MB)；不强制创建空 DB、不启动 writer。</summary>
    public (int Count, double Mb) HistoryStats()
    {
        var store = _historyStore ?? EnsureStoreReadonly();
        if (store == null) return (0, 0.0);
        return (store.CountTotal(), store.FileSizeMb());
    }

    public HistoryStore? HistoryStoreView
    {
        get
        {
            // 查看历史用：返回 store 但不启动写入线程
            var store = EnsureStoreReadonly();
            if (store == null)
            {
                lock (_historyLock)
                {
                    if (_historyStore == null)
                    {
                        try { _historyStore = new HistoryStore(); }
                        catch (Exception) { return null; }
                    }
                    store = _historyStore;
                }
            }
            return store;
        }
    }

    public void SetHistoryEnabled(bool enabled)
    {
        if (_settings != null)
        {
            _settings.Update(new Dictionary<string, object> { ["history_enabled"] = enabled });
            return;
        }
        lock (_historyLock)
        {
            _historyEnabled = enabled;
            var appSettings = AppConfig.LoadAppSettings();
            appSettings["history_enabled"] = enabled;
            AppConfig.SaveAppSettings(appSettings);
            if (enabled) EnsureHistory();
            else _historyLastTs.Clear();
        }
    }

    public bool HistoryEnabled => _historyEnabled;

    /// <summary>
    /// 只读访问历史库（供历史趋势弹窗查询）：未开启「记录历史」时，只要磁盘上已有库文件就照常可读；
    /// 不创建空库、不启动 writer。
    /// </summary>
    public HistoryStore? History => EnsureStoreReadonly();

    /// <summary>清除全部设备历史 + VACUUM；不停止采集循环，不影响实时监控。</summary>
    public (int Deleted, double MbAfter) ClearAllHistory()
    {
        lock (_historyLock)
        {
            var enabled = _historyEnabled;
            if (_historyWriter != null)
            {
                _historyWriter.StopAsync(drain: false).GetAwaiter().GetResult();
                _historyWriter = null;
            }
            var store = _historyStore;
            if (store == null)
            {
                store = new HistoryStore();
                _historyStore = store;
            }
            var deleted = store.DeleteAll();
            try { store.Vacuum(); } catch (Exception) { }
            if (enabled)
            {
                // 仍在记录：起一个全新空队列 Writer，Worker 无需重启
                EnsureHistory();
                // 节流基准设为"现在"，使下一条至少一个采样周期后才写入
                var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                foreach (var serial in _workers.Keys)
                    _historyLastTs[serial] = now;
            }
            return (deleted, store.FileSizeMb());
        }
    }

    // ---------- 关闭 ----------

    public void Shutdown()
    {
        if (_shuttingDown) return;
        _shuttingDown = true;
        List<DeviceWorker> entries;
        lock (_allLock)
        {
            entries = _allWorkers.ToList();
            _allWorkers.Clear();
        }
        foreach (var w in entries) w.Cts.Cancel();
        // 终止在途 adb/hdc 子进程，使阻塞的 Worker 立即退出
        _manager.Router.KillAll();
        foreach (var w in entries)
        {
            try { w.Task.Wait(TimeSpan.FromSeconds(AppConfig.WorkerJoinTimeoutSeconds)); }
            catch (Exception) { }
        }
        _workers.Clear();
        lock (_historyLock) _historyLastTs.Clear();
        // 历史 Writer 最后收尾（此时 Worker 已退出，队列不会再增长；drain 落盘再停）
        try { _historyWriter?.StopAsync(drain: true).GetAwaiter().GetResult(); } catch (Exception) { }
    }

    public void Dispose() => Shutdown();
    /// <summary>热更新实时采集间隔（不重建 Worker）。</summary>
    public void SetInterval(double seconds)
    {
        _interval = seconds;
        foreach (var worker in _workers.Values)
            worker.SetInterval(seconds);
    }
}

/// <summary>单台设备采集任务句柄。</summary>
internal sealed class DeviceWorker
{
    private double _interval;

    public DeviceWorker(string serial, double interval, double sampleGap, CancellationTokenSource cts)
    {
        Serial = serial;
        _interval = interval;
        SampleGap = sampleGap;
        Cts = cts;
    }

    public string Serial { get; }
    public double SampleGap { get; }
    public CancellationTokenSource Cts { get; }
    public Task Task { get; set; } = Task.CompletedTask;

    public void SetInterval(double seconds) => Interlocked.Exchange(ref _interval, seconds);
    public double GetInterval() => Volatile.Read(ref _interval);
}
