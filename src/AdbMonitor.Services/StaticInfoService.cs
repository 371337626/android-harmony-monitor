using System;
using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AdbMonitor.Core.Adb;
using AdbMonitor.Core.Collectors;
using AdbMonitor.Core.Models;

namespace AdbMonitor.Services;

/// <summary>
/// 固定信息一次性预采集服务（对应 services/static_info_service.py）。
/// 设备被加入监控后，在后台采集一次固定信息写入 Device.StaticCache；
/// 之后所有页面读同一缓存，禁止任何页面单独再查 ADB。
/// </summary>
public sealed class StaticInfoService
{
    // Static info uses several adb shell processes per device; keep a bounded
    // pool so many devices can initialize in parallel without flooding adb.
    private const int MaxConcurrentLoads = 8;
    private static readonly Regex MemtotalRegex = new(@"MemTotal:\s+(\d+)", RegexOptions.Compiled);
    private static readonly Regex CpuLineRegex = new(@"^cpu\d+", RegexOptions.Multiline | RegexOptions.Compiled);

    private readonly AdbClient _client;
    private readonly DeviceManager _manager;
    private readonly ConcurrentDictionary<string, WorkerEntry> _workers = new();
    private readonly SemaphoreSlim _loadSlots = new(MaxConcurrentLoads, MaxConcurrentLoads);
    private bool _shuttingDown;

    /// <summary>采集完成（成功或失败）后发出，UI 据此增量刷新固定信息区域。</summary>
    public event Action<string>? StaticInfoReady;

    public StaticInfoService(AdbClient client, DeviceManager manager)
    {
        _client = client;
        _manager = manager;
    }

    /// <summary>对一台设备发起/复用一次性固定信息采集。READY/LOADING 幂等。</summary>
    public void Load(Device? device)
    {
        if (device == null || _shuttingDown) return;
        lock (_workers)
        {
            var state = device.StaticInfoState;
            if (state is StaticInfoState.Ready or StaticInfoState.Loading) return;
            device.SetStaticInfo(state: StaticInfoState.Loading, error: "");
            var cts = new CancellationTokenSource();
            var entry = new WorkerEntry(device.Serial, cts);
            _workers[device.Serial] = entry;
            entry.Task = Task.Run(() => FetchAsync(entry, cts.Token));
        }
    }

    private string? SafeShell(Device? device, string command, CancellationToken ct = default)
    {
        if (device == null) return null;
        try { return _manager.Router.Shell(device, command, ct: ct); }
        catch (DeviceTransportException) { return null; }
    }

    private async Task FetchAsync(WorkerEntry entry, CancellationToken ct)
    {
        await _loadSlots.WaitAsync(ct);
        try
        {
            var serial = entry.Serial;
            var device = _manager.Get(serial);
            if (device == null) return;
            string? Shell(string command) => SafeShell(device, command, ct);

            // HarmonyOS NEXT：param/uname/bm 体系，独立解析；/proc、df 仍通用
            if (device.IsHarmony)
            {
                FetchHarmony(entry, device, ct);
                return;
            }

            var propsText = Shell(DetailParser.StaticPropCommand);
            var metaText = Shell(DetailParser.StaticMetaCommand);
            if (propsText == null && metaText == null)
            {
                ReportFailure(serial, entry, "getprop / uname 均失败");
                return;
            }

            StaticInfo? static_ = null;
            SystemDetail? system = null;
            if (propsText != null)
            {
                var props = DetailParser.ParseGetprop(propsText);
                static_ = DetailParser.BuildStaticInfo(props);
                if (metaText != null)
                    system = DetailParser.BuildSystemDetail(static_, DetailParser.ParseStaticMeta(metaText));
            }
            var cpuModel = static_ == null
                ? ""
                : (!string.IsNullOrEmpty(static_.SocModel) ? static_.SocModel : static_.Hardware);

            var tripText = Shell(ThermalProtectionParser.ShellCommand);
            var thermalProtection = !string.IsNullOrEmpty(tripText)
                ? ThermalProtectionParser.ParseTripPoints(tripText)
                : null;

            double? storageTotalGb = null, storageUsedGb = null;
            var dfText = Shell(DetailParser.StorageCommand);
            if (dfText != null)
            {
                var parsed = DetailParser.ParseDf(dfText);
                if (parsed.Data != null)
                {
                    storageTotalGb = parsed.Data.TotalKb / 1024.0 / 1024.0;
                    storageUsedGb = parsed.Data.UsedKb / 1024.0 / 1024.0;
                }
            }

            double? totalMemoryMb = null;
            var memText = Shell("cat /proc/meminfo");
            if (memText != null)
            {
                var match = MemtotalRegex.Match(memText);
                if (match.Success) totalMemoryMb = double.Parse(match.Groups[1].Value) / 1024.0;
            }

            var cpuCoreCount = 0;
            var statText = Shell("cat /proc/stat");
            if (statText != null) cpuCoreCount = CpuLineRegex.Matches(statText).Count;

            double? diskCapacityGb = null;
            var diskText = Shell(DetailParser.DiskSizeCommand);
            if (diskText != null) diskCapacityGb = DetailParser.ParseDiskCapacityGb(diskText);

            if (ct.IsCancellationRequested) return;
            // Android 侧设备标识：概览页的"设备标识(UDID)"行只有鸿蒙填过（bm get --udid），
            // ro.serialno 早在 getprop 全量输出里，只是没被取用，导致两端这一行一边有一边无。
            ReportSuccess(entry, static_, system, thermalProtection, cpuModel,
                cpuCoreCount, totalMemoryMb, storageTotalGb, storageUsedGb,
                udid: static_?.Serial ?? "", diskCapacityGb: diskCapacityGb);
            await Task.CompletedTask;
        }
        finally
        {
            _loadSlots.Release();
        }
    }

    /// <summary>HarmonyOS NEXT 固定信息采集：param get / uname / bm，内存/核数/存储复用 /proc 与 df。</summary>
    private void FetchHarmony(WorkerEntry entry, Device device, CancellationToken ct)
    {
        var serial = entry.Serial;
        string? Shell(string command) => SafeShell(device, command, ct);
        var staticText = Shell(HarmonyProfile.StaticCommand);
        var harmony = string.IsNullOrEmpty(staticText) ? null : HarmonyProfile.ParseStatic(staticText);
        if (harmony == null)
        {
            ReportFailure(serial, entry, "param / uname 采集失败");
            return;
        }

        var static_ = harmony.StaticInfo;
        var system = harmony.SystemDetail;
        var cpuModel = !string.IsNullOrEmpty(static_.SocModel) ? static_.SocModel : static_.Hardware;

        var tripText = Shell(ThermalProtectionParser.ShellCommand);
        var thermalProtection = !string.IsNullOrEmpty(tripText)
            ? ThermalProtectionParser.ParseTripPoints(tripText)
            : null;

        double? storageTotalGb = null, storageUsedGb = null;
        var dfText = Shell(DetailParser.StorageCommand);
        if (dfText != null)
        {
            var parsed = DetailParser.ParseDf(dfText);
            if (parsed.Data != null)
            {
                storageTotalGb = parsed.Data.TotalKb / 1024.0 / 1024.0;
                storageUsedGb = parsed.Data.UsedKb / 1024.0 / 1024.0;
            }
        }

        double? totalMemoryMb = null;
        var memText = Shell("cat /proc/meminfo");
        if (memText != null)
        {
            var match = MemtotalRegex.Match(memText);
            if (match.Success) totalMemoryMb = double.Parse(match.Groups[1].Value) / 1024.0;
        }

        var cpuCoreCount = 0;
        var statText = Shell("cat /proc/stat");
        if (statText != null) cpuCoreCount = CpuLineRegex.Matches(statText).Count;

        if (ct.IsCancellationRequested) return;
        double? diskCapacityGb = null;
        var diskText = Shell(DetailParser.DiskSizeCommand);
        if (diskText != null) diskCapacityGb = DetailParser.ParseDiskCapacityGb(diskText);
        ReportSuccess(entry, static_, system, thermalProtection, cpuModel,
            cpuCoreCount, totalMemoryMb, storageTotalGb, storageUsedGb,
            udid: harmony.Udid, diskCapacityGb: diskCapacityGb);
    }

    // ---------- Worker 回调 ----------

    private void ReportSuccess(WorkerEntry worker, StaticInfo? static_, SystemDetail? system,
        ThermalProtection? thermalProtection, string cpuModel, int cpuCoreCount,
        double? totalMemoryMb, double? totalStorageGb, double? storageUsedGb, string udid = "",
        double? diskCapacityGb = null)
    {
        if (_shuttingDown || !IsCurrent(worker.Serial, worker)) return;
        var device = _manager.Get(worker.Serial);
        if (device == null) return;
        var cache = new DeviceStaticCache
        {
            Static = static_,
            System = system,
            ThermalProtection = thermalProtection,
            CpuModel = cpuModel,
            CpuCoreCount = cpuCoreCount,
            TotalMemoryMb = totalMemoryMb,
            TotalStorageGb = totalStorageGb,
            StorageUsedGb = storageUsedGb,
            DiskCapacityGb = diskCapacityGb,
            Udid = udid,
        };
        device.SetStaticInfo(state: StaticInfoState.Ready, updatedAt: DateTimeOffset.UtcNow.ToUnixTimeSeconds(), fields: cache);
        _manager.RaiseDeviceUpdated(worker.Serial);
        StaticInfoReady?.Invoke(worker.Serial);
    }

    private void ReportFailure(string serial, WorkerEntry worker, string error)
    {
        if (_shuttingDown || !IsCurrent(serial, worker)) return;
        var device = _manager.Get(serial);
        if (device == null) return;
        device.SetStaticInfo(state: StaticInfoState.Failed, error: error);
        _manager.RaiseDeviceUpdated(serial);
        StaticInfoReady?.Invoke(serial);
    }

    private bool IsCurrent(string serial, WorkerEntry worker)
        => _workers.TryGetValue(serial, out var entry) && ReferenceEquals(entry, worker);

    /// <summary>停止并等待单台设备的采集任务退出。</summary>
    public void Stop(string serial)
    {
        if (_workers.TryRemove(serial, out var entry))
        {
            entry.Cts.Cancel();
            try { entry.Task.Wait(TimeSpan.FromSeconds(2)); } catch (Exception) { }
        }
    }

    public void Shutdown()
    {
        if (_shuttingDown) return;
        _shuttingDown = true;
        List<WorkerEntry> entries;
        lock (_workers) entries = _workers.Values.ToList();
        _workers.Clear();
        foreach (var e in entries) e.Cts.Cancel();
        _manager.Router.KillAll();
        foreach (var e in entries)
        {
            try { e.Task.Wait(TimeSpan.FromSeconds(2)); } catch (Exception) { }
        }
    }
}

internal sealed class WorkerEntry
{
    public WorkerEntry(string serial, CancellationTokenSource cts)
    {
        Serial = serial;
        Cts = cts;
    }

    public string Serial { get; }
    public CancellationTokenSource Cts { get; }
    public Task Task { get; set; } = Task.CompletedTask;
}
