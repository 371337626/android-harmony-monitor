using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AdbMonitor.Core;
using AdbMonitor.Core.Adb;
using AdbMonitor.Core.Diagnostics;
using AdbMonitor.Core.Models;

namespace AdbMonitor.Services;

/// <summary>
/// 设备管理：后台轮询 adb devices -l、状态同步、TCP 连接（对应 services/device_manager.py）。
/// </summary>
public sealed class DeviceManager : IDisposable
{
    private static readonly Regex AddressPattern = new(@"^[A-Za-z0-9_.\-]+:\d+$", RegexOptions.Compiled);

    private readonly AdbClient _client;
    private HdcClient? _hdc;
    private readonly Dictionary<string, Device> _devices = new();
    private readonly Dictionary<string, int> _missingPollCounts = new();
    private readonly Dictionary<string, int> _hdcMissingPollCounts = new();
    private readonly object _lock = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _adbOperationGate = new(1, 1);
    private int _adbConfigurationVersion;
    private bool _refreshing;
    private bool _available = true;
    // HDC 状态（与 ADB 独立；未启用/未配置/不可用均为 false）
    private bool _hdcAvailable;
    private bool _hdcEnabled;
    private bool _hdcRefreshing;
    private int _hdcFailCount;
    private double _lastHdcAttemptUtc;
    private DateTime _lastHdcResetUtc = DateTime.MinValue;
    private DeviceCommandRouter? _router;
    private DateTime _lastAdbResetUtc = DateTime.MinValue;
    private const double AdbResetMinGapSeconds = 30;
    private const double HdcResetMinGapSeconds = 30;
    private const int MissingPollsBeforeOffline = 2;
    // 基础字段补齐的并发上限：一台挂死的设备最多占一条，不会把其余设备的字段一起拖住。
    private const int InfoFillConcurrency = 4;
    private readonly HashSet<string> _infoFillInFlight = new();
    // HDC 偶发漏报阈值放宽：app 每 2s 并发跑 hdc -t shell 采集会扰动 daemon 的目标登记，
    // 若沿用 2 轮(~10s)判定会在采集仍正常时误标离线、闪“等待重连”。
    // 6 轮(约 30s @5s轮询)留出自动 tconn 拉回的窗口，仅真断线才显示离线。不影响 Android。
    private const int HdcMissingPollsBeforeOffline = 6;
    // HDC 网络 target 自动重连：tconn 连接不持久，掉出 list targets 后由本服务自动拉回
    private readonly HashSet<string> _hdcKnownTargets = new();
    private string _publishedHdcTargets = "";
    private readonly Dictionary<string, double> _hdcLastReconnectUtc = new();
    private const double HdcReconnectMinGapSeconds = 15;
    private const int HdcReconnectBatchPerPoll = 2;
    // `hdc kill -r` 是整个 server 的动作，同一批连续断开只重启一次
    private const double HdcRestartCoalesceSeconds = 5;
    private DateTime _lastHdcRestartUtc = DateTime.MinValue;
    /// <summary>HDC 同步诊断日志（%TEMP% 下，由 RotatingLog 有界自清理）。</summary>
    public const string HdcSyncLogName = "adbmon_hdc_sync.log";

    public event Action? DevicesChanged;
    public event Action<string>? DeviceUpdated;
    /// <summary>仅 adb_state 或 monitor_enabled 变化，供 MonitorService 联动。</summary>
    public event Action<string>? DeviceStateChanged;
    /// <summary>ADB 可用性变化（保持原语义，供既有 UI/测试使用）。</summary>
    public event Action<bool>? AvailabilityChanged;
    /// <summary>HDC 可用性变化（HarmonyOS 传输独立状态）。</summary>
    public event Action<bool>? HdcAvailabilityChanged;
    public event Action<string>? RefreshFailed;
    public event Action<bool>? RefreshingChanged;
    public event Action<bool, string>? ConnectFinished;
    /// <summary>断开结果（Android 走 adb disconnect，鸿蒙走 hdc kill -r，见 DisconnectTcp/DisconnectHdc）。</summary>
    public event Action<bool, string>? DisconnectFinished;
    /// <summary>已知 HDC 网络目标列表变化（CSV）；宿主据此持久化，重启后自动 tconn 拉回。</summary>
    public event Action<string>? HdcTargetsChanged;

    public DeviceManager(AdbClient client, double pollInterval = AppConfig.DevicePollIntervalSeconds)
    {
        _client = client;
        _pollIntervalSeconds = pollInterval;
    }

    private readonly double _pollIntervalSeconds;

    // ---------- 多传输配置 ----------

    /// <summary>注入 HDC 客户端；为 null 时仅监控 Android（纯 ADB 模式）。</summary>
    public HdcClient? Hdc
    {
        get => _hdc;
        set { _hdc = value; _router = null; }
    }

    /// <summary>是否启用 HDC（HarmonyOS）扫描。</summary>
    public bool HdcEnabled
    {
        get => _hdcEnabled;
        set
        {
            if (_hdcEnabled == value) return;
            _hdcEnabled = value;
            _hdcFailCount = 0;
            _lastHdcAttemptUtc = 0;
            _router = null;
        }
    }

    /// <summary>统一命令路由（按设备协议分发 ADB/HDC）。</summary>
    public DeviceCommandRouter Router
    {
        get
        {
            if (_router == null)
                _router = new DeviceCommandRouter(_client, _hdcEnabled ? _hdc : null);
            return _router;
        }
    }

    /// <summary>ADB 是否可用。</summary>
    public bool AdbAvailable => _available;

    private bool _adbToolAvailable = true;
    public bool AdbToolAvailable
    {
        get => Volatile.Read(ref _adbToolAvailable);
        set
        {
            Volatile.Write(ref _adbToolAvailable, value);
            if (!value) MarkUnavailable();
        }
    }

    /// <summary>HDC 是否可用（未启用/未配置时为 false）。</summary>
    public bool HdcAvailableNow => _hdcEnabled && _hdcAvailable;

    /// <summary>关闭时终止 ADB/HDC 全部在途子进程。</summary>
    public void KillAllTransports()
    {
        try { _client.Runner.KillAll(); } catch { }
        try { _hdc?.Runner.KillAll(); } catch { }
    }

    // ---------- 查询 ----------

    public List<Device> AllDevices()
    {
        lock (_lock)
            return _devices.Values.OrderBy(d => d.Serial).ToList();
    }

    public Device? Get(string serial)
    {
        lock (_lock) return _devices.TryGetValue(serial, out var d) ? d : null;
    }

    /// <summary>ADB 或 HDC 任一可用即视为整体可用（任一协议设备页都能工作）。</summary>
    public bool IsAvailable() => _available || (_hdcEnabled && _hdcAvailable);

    // ---------- 轮询 ----------

    private Task? _pollTask;
    private Task? _hdcPollTask;

    public void StartPolling()
    {
        if (_pollTask != null) return;
        // ADB 与 HDC 各自一条轮询线。曾经是一条循环里 await Task.WhenAll(adb, hdc)：
        // hdc 一路不返回时，Android 的掉线/上线判定一起冻结，采集会继续往死设备上打。
        _pollTask = PollLoop(adbOnly: true);
        _hdcPollTask = PollLoop(adbOnly: false);
    }

    private Task PollLoop(bool adbOnly)
    {
        return Task.Run(async () =>
        {
            var ct = _cts.Token;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(_pollIntervalSeconds), ct).ConfigureAwait(false);
                    if (adbOnly) await RefreshAdbAsync(forceRecovery: false).ConfigureAwait(false);
                    else await RefreshHdcAsync(forceRecovery: false).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { break; }
            }
        });
    }

    public void StopPolling() => _cts.Cancel();

    /// <summary>启动流程使用：后台首次发现。失败不阻塞：安排后台延迟恢复。</summary>
    public void InitialDiscover()
    {
        _adbOperationGate.Wait(_cts.Token);
        try
        {
            var records = _client.ListDevices();
            var (changed, stateChanged, needInfo) = SyncState(records);
            Notify(changed, stateChanged);
            ScheduleDeviceInfo(needInfo, DeviceTransportKind.Adb);
        }
        catch (AdbUnavailable)
        {
            _available = false;
            ScheduleRecover();
        }
        catch (AdbError exc)
        {
            ScheduleRecover(exc.Message);
        }
        finally { _adbOperationGate.Release(); }

        // HarmonyOS / HDC 独立发现，任何结果都不影响上面的 Android 链路
        InitialDiscoverHdc();

        // 即使没有设备或任一传输不可用，也要结束首页的初始加载状态。
        DevicesChanged?.Invoke();
    }

    /// <summary>首次失败后后台延迟恢复：给 daemon 启动留出时间，避免打断正在启动的 server。</summary>
    private void ScheduleRecover(string? failedMessage = null)
    {
        if (!AdbToolAvailable) return;
        var configurationVersion = Volatile.Read(ref _adbConfigurationVersion);
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2), _cts.Token).ConfigureAwait(false);
                await _adbOperationGate.WaitAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }
            try
            {
                // 延迟恢复只适用于安排它时的工具，不能在配置切换后重启另一份 server。
                if (configurationVersion != _adbConfigurationVersion) return;
                RefreshingChanged?.Invoke(true);
                try
                {
                    if (TryRecoverAndRefresh(out var error)) return;
                    MarkUnavailable();
                    RefreshFailed?.Invoke(failedMessage ?? error ?? "adb 不可用");
                }
                finally { RefreshingChanged?.Invoke(false); }
            }
            finally { _adbOperationGate.Release(); }
        }, _cts.Token);
    }

    /// <summary>
    /// adb 连接失败时的自动恢复（后台线程调用）：
    /// ① 先 start-server（幂等，不打断正在启动的 daemon）→ 等待 2s → 重试；
    /// ② 仍失败才 kill-server → start-server（清理僵尸 daemon / 端口残留）→ 等待 → 重试。
    /// 自动恢复节流：30s 内最多一次；手动重试可强制执行。返回是否恢复成功。
    /// </summary>
    private bool TryRecoverAndRefresh(out string? error, bool force = false)
    {
        error = null;
        if (!AdbToolAvailable) return false;
        if (!force && (DateTime.UtcNow - _lastAdbResetUtc).TotalSeconds < AdbResetMinGapSeconds) return false;
        _lastAdbResetUtc = DateTime.UtcNow;

        // ① 幂等 start-server + 等待（daemon 首次启动需要时间，此阶段不能 kill）
        try { _client.Runner.Run(new[] { "start-server" }, timeout: 15); }
        catch (AdbError) { }
        Thread.Sleep(2000);
        if (TryRefreshCore(out error)) return true;

        // ② 仍失败：清理僵尸 daemon 后重启再试一次
        try { _client.RestartServer(); }
        catch { }
        Thread.Sleep(2000);
        return TryRefreshCore(out error);
    }

    /// <summary>执行一次设备发现与状态同步；成功返回 true。可在任意线程调用（事件回调自管线程）。</summary>
    private bool TryRefreshCore(out string? error)
    {
        try
        {
            var records = _client.ListDevices();
            if (!_available)
            {
                _available = true;
                AvailabilityChanged?.Invoke(true);
            }
            var (changed, stateChanged, needInfo) = SyncState(records);
            Notify(changed, stateChanged);
            ScheduleDeviceInfo(needInfo, DeviceTransportKind.Adb);
            error = null;
            return true;
        }
        catch (AdbUnavailable)
        {
            MarkUnavailable();
            error = "adb 不可用";
            return false;
        }
        catch (AdbError exc)
        {
            error = exc.Message;
            return false;
        }
    }

    /// <summary>同时刷新 ADB 与 HDC；两条链路独立容错，互不影响。</summary>
    public async Task RefreshAsync(bool forceRecovery = false)
    {
        var adb = RefreshAdbAsync(forceRecovery);
        var hdc = RefreshHdcAsync(forceRecovery);
        await Task.WhenAll(adb, hdc).ConfigureAwait(false);
    }

    public Task RefreshAdbWithoutRecoveryAsync()
        => RefreshAdbAsync(forceRecovery: false, allowRecovery: false);

    public async Task ApplyAdbConfigurationAsync(Action<CancellationToken> apply,
        CancellationToken cancellationToken, bool refresh = false)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token);
        var token = lifetime.Token;
        await _adbOperationGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                apply(token);
                Interlocked.Increment(ref _adbConfigurationVersion);
                if (!refresh) return;
                if (AdbToolAvailable && !TryRefreshCore(out var error))
                {
                    MarkUnavailable();
                    RefreshFailed?.Invoke(error ?? "adb 不可用");
                }
                DevicesChanged?.Invoke();
            }, token).ConfigureAwait(false);
        }
        finally { _adbOperationGate.Release(); }
    }

    private async Task RefreshAdbAsync(bool forceRecovery, bool allowRecovery = true)
    {
        lock (_lock)
        {
            if (_refreshing) return;
            _refreshing = true;
        }
        RefreshingChanged?.Invoke(true);
        var entered = false;
        try
        {
            await _adbOperationGate.WaitAsync(_cts.Token).ConfigureAwait(false);
            entered = true;
            if (!AdbToolAvailable)
            {
                MarkUnavailable();
                DevicesChanged?.Invoke();
                return;
            }
            try
            {
                var records = await Task.Run(_client.ListDevices).ConfigureAwait(false);
                if (!_available)
                {
                    _available = true;
                    AvailabilityChanged?.Invoke(true);
                }
                var (changed, stateChanged, needInfo) = SyncState(records);
                Notify(changed, stateChanged);
                ScheduleDeviceInfo(needInfo, DeviceTransportKind.Adb);
            }
            catch (AdbUnavailable)
            {
                MarkUnavailable();
                if (!allowRecovery)
                    RefreshFailed?.Invoke("adb 不可用");
                else if (!TryRecoverAndRefresh(out var error, forceRecovery))
                    RefreshFailed?.Invoke(error ?? "adb 不可用");
            }
            catch (AdbError exc)
            {
                if (!allowRecovery || !TryRecoverAndRefresh(out _, forceRecovery))
                {
                    MarkUnavailable();
                    RefreshFailed?.Invoke(exc.Message);
                }
            }
        }
        finally
        {
            try
            {
                lock (_lock) _refreshing = false;
                RefreshingChanged?.Invoke(false);
                if (!allowRecovery) DevicesChanged?.Invoke();
            }
            finally { if (entered) _adbOperationGate.Release(); }
        }
    }

    private void Notify(HashSet<string> changed, HashSet<string> stateChanged)
    {
        foreach (var serial in changed) DeviceUpdated?.Invoke(serial);
        foreach (var serial in stateChanged) DeviceStateChanged?.Invoke(serial);
        if (changed.Count > 0) DevicesChanged?.Invoke();
    }

    private void MarkUnavailable()
    {
        if (_available)
        {
            _available = false;
            AvailabilityChanged?.Invoke(false);
        }
    }

    /// <summary>同步 adb 状态；保留 monitor_enabled。返回 (任意变更, adb状态变更, 需拉取静态信息)。</summary>
    private (HashSet<string> Changed, HashSet<string> StateChanged, List<string> NeedInfo) SyncState(
        List<AdbDeviceRecord> records)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var changed = new HashSet<string>();
        var stateChanged = new HashSet<string>();
        var needInfo = new List<string>();
        lock (_lock)
        {
            var present = new HashSet<string>();
            foreach (var record in records)
            {
                present.Add(record.Serial);
                _missingPollCounts.Remove(record.Serial);
                if (!_devices.TryGetValue(record.Serial, out var device))
                {
                    device = new Device
                    {
                        Serial = record.Serial,
                        Model = record.Model,
                        AdbState = record.State,
                        LastSeen = now,
                    };
                    _devices[record.Serial] = device;
                    changed.Add(record.Serial);
                    stateChanged.Add(record.Serial);
                    if (record.State == AdbState.Connected) needInfo.Add(record.Serial);
                    continue;
                }

                var wasConnected = device.AdbState == AdbState.Connected;
                if (device.AdbState != record.State)
                {
                    device.AdbState = record.State;
                    changed.Add(record.Serial);
                    stateChanged.Add(record.Serial);
                }
                device.LastSeen = now;
                if (!string.IsNullOrEmpty(record.Model) && string.IsNullOrEmpty(device.Model))
                {
                    device.Model = record.Model;
                    changed.Add(record.Serial);
                }
                if (record.State == AdbState.Connected && !wasConnected)
                {
                    // 首次发现或掉线后重新上线：重新读取静态信息
                    needInfo.Add(record.Serial);
                }
            }

            foreach (var (serial, device) in _devices.ToList())
            {
                // HDC 设备的缺失判定由独立扫描负责，不能使用 ADB 列表确认离线。
                if (device.Transport != DeviceTransportKind.Adb) continue;
                if (present.Contains(serial) || device.AdbState == AdbState.Offline) continue;
                var missingPolls = _missingPollCounts.GetValueOrDefault(serial) + 1;
                _missingPollCounts[serial] = missingPolls;
                // adb devices 偶尔会单次返回空列表，连续漏报后才确认离线。
                if (missingPolls < MissingPollsBeforeOffline) continue;
                device.AdbState = AdbState.Offline;
                changed.Add(serial);
                stateChanged.Add(serial);
            }
        }
        return (changed, stateChanged, needInfo);
    }

    /// <summary>
    /// 补齐卡片基础字段：从发现线程上摘下来单独跑。
    /// 曾与 Notify 串在一起——一台半死设备的 getprop 要挂满 8~12 秒，逐台串行时整批状态变更
    /// 都被挡在后面：掉线信号发不出去，Monitor 不会停 worker，Detail 也不知道设备已经没了。
    /// 同一 serial 未补完前不重入，补完后再单独通知一次界面。
    /// </summary>
    private void ScheduleDeviceInfo(List<string> serials, DeviceTransportKind transport)
    {
        if (serials.Count == 0) return;
        List<string> toFill;
        lock (_lock) toFill = serials.Where(s => _infoFillInFlight.Add(s)).ToList();
        if (toFill.Count == 0) return;
        _ = Task.Run(() =>
        {
            try
            {
                Parallel.ForEach(toFill,
                    new ParallelOptions { MaxDegreeOfParallelism = InfoFillConcurrency },
                    serial =>
                    {
                        if (transport == DeviceTransportKind.Hdc) FillHdcDeviceInfo(new List<string> { serial });
                        else FillDeviceInfo(new List<string> { serial });
                    });
                foreach (var serial in toFill) RaiseDeviceUpdated(serial);
            }
            catch (Exception) { /* 补字段失败不影响发现与状态同步 */ }
            finally { lock (_lock) foreach (var s in toFill) _infoFillInFlight.Remove(s); }
        }, _cts.Token);
    }

    private void FillDeviceInfo(List<string> serials)
    {
        foreach (var serial in serials)
        {
            try
            {
                var info = _client.GetDeviceInfo(serial);
                lock (_lock)
                {
                    if (!_devices.TryGetValue(serial, out var device)) continue;
                    if (!string.IsNullOrEmpty(info["manufacturer"])) device.Manufacturer = info["manufacturer"];
                    if (!string.IsNullOrEmpty(info["model"])) device.Model = info["model"];
                    if (!string.IsNullOrEmpty(info["android_version"])) device.AndroidVersion = info["android_version"];
                    if (!string.IsNullOrEmpty(info["sdk_version"])) device.SdkVersion = info["sdk_version"];
                    if (!string.IsNullOrEmpty(info["cpu_abi"])) device.CpuAbi = info["cpu_abi"];
                    if (!string.IsNullOrEmpty(info["hardware"])) device.Hardware = info["hardware"];
                    if (!string.IsNullOrEmpty(info["board_platform"])) device.BoardPlatform = info["board_platform"];
                }
            }
            catch (AdbError) { }
        }
    }

    // ---------- HDC（HarmonyOS）发现 / 同步 / 恢复 ----------

    private void InitialDiscoverHdc()
    {
        if (!_hdcEnabled || _hdc == null) return;
        try
        {
            var records = ListHdcDevices();
            if (!_hdcAvailable)
            {
                _hdcAvailable = true;
                HdcAvailabilityChanged?.Invoke(true);
            }
            var (changed, stateChanged, needInfo) = SyncHdcState(records);
            Notify(changed, stateChanged);
            ScheduleDeviceInfo(needInfo, DeviceTransportKind.Hdc);
        }
        catch (HdcUnavailable)
        {
            MarkHdcUnavailable();
            ScheduleHdcRecover();
        }
        catch (HdcBusy)
        {
            // 首轮撞上 hdc 忙：等下一个节拍，不计入失败、不重启 hdc。
        }
        catch (HdcError)
        {
            ScheduleHdcRecover();
        }
    }

    /// <summary>首次失败后后台延迟恢复（与 ADB 独立，不触发 ADB 错误横幅）。</summary>
    private void ScheduleHdcRecover()
    {
        _ = Task.Run(async () =>
        {
            try { await Task.Delay(TimeSpan.FromSeconds(2), _cts.Token).ConfigureAwait(false); }
            catch { return; }
            if (!TryRecoverHdc(out _)) MarkHdcUnavailable();
        }, _cts.Token);
    }

    private void MarkHdcUnavailable()
    {
        if (_hdcAvailable)
        {
            _hdcAvailable = false;
            HdcAvailabilityChanged?.Invoke(false);
        }
    }

    private void RegisterHdcFailure()
    {
        _hdcFailCount++;
        _lastHdcAttemptUtc = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    }

    /// <summary>HDC 自动恢复：kill/start 服务后重试；30s 节流，手动可强制。</summary>
    private bool TryRecoverHdc(out string? error, bool force = false)
    {
        error = null;
        if (_hdc == null) return false;
        if (!force && (DateTime.UtcNow - _lastHdcResetUtc).TotalSeconds < HdcResetMinGapSeconds)
            return false;
        _lastHdcResetUtc = DateTime.UtcNow;

        try { _hdc.RestartServer(); }
        catch { }
        Thread.Sleep(1500);

        try
        {
            var records = ListHdcDevices();
            _hdcFailCount = 0;
            if (!_hdcAvailable)
            {
                _hdcAvailable = true;
                HdcAvailabilityChanged?.Invoke(true);
            }
            var (changed, stateChanged, needInfo) = SyncHdcState(records);
            Notify(changed, stateChanged);
            ScheduleDeviceInfo(needInfo, DeviceTransportKind.Hdc);
            return true;
        }
        catch (HdcUnavailable)
        {
            MarkHdcUnavailable();
            RegisterHdcFailure();
            error = "hdc 不可用";
            return false;
        }
        catch (HdcBusy)
        {
            // 排队超预算不能触发 hdc kill：那会打断还活着的鸿蒙设备。
            error = "hdc 繁忙，本轮跳过";
            return false;
        }
        catch (HdcError exc)
        {
            RegisterHdcFailure();
            error = exc.Message;
            return false;
        }
    }

    public async System.Threading.Tasks.Task RefreshHdcAsync(bool forceRecovery)
    {
        if (!_hdcEnabled || _hdc == null) return;
        lock (_lock)
        {
            if (_hdcRefreshing) return;
            // 连续失败后退避，避免在没有 hdc/设备时反复拉起卡住的 hdc 子进程
            if (!forceRecovery && _hdcFailCount > 0)
            {
                var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var backoff = System.Math.Min(60, 10 * _hdcFailCount);
                if (now - _lastHdcAttemptUtc < backoff) return;
            }
            _hdcRefreshing = true;
        }

        try
        {
            IReadOnlyList<TransportDeviceRecord> records;
            try
            {
                records = await Task.Run(ListHdcDevices).ConfigureAwait(false);
            }
            catch (HdcUnavailable)
            {
                MarkHdcUnavailable();
                RegisterHdcFailure();
                if (forceRecovery) TryRecoverHdc(out _, true);
                return;
            }
            catch (HdcBusy)
            {
                // 排队没排上不等于 hdc 坏了：既不计入失败退避，更不能因此走 hdc kill 重启，
                // 那会把还活着的鸿蒙设备一起打断。下一节拍再来。
                return;
            }
            catch (HdcError)
            {
                RegisterHdcFailure();
                if (!TryRecoverHdc(out _, forceRecovery)) MarkHdcUnavailable();
                return;
            }

            _hdcFailCount = 0;
            if (!_hdcAvailable)
            {
                _hdcAvailable = true;
                HdcAvailabilityChanged?.Invoke(true);
            }
            var (changed, stateChanged, needInfo) = SyncHdcState(records);
            Notify(changed, stateChanged);
            ScheduleDeviceInfo(needInfo, DeviceTransportKind.Hdc);
            LogHdcSync(records, changed, stateChanged);
            // 把掉出 list targets 的已知网络 target 自动 tconn 拉回，避免设备持续“等待重连”
            TryReconnectHdcTargets(records);
            PublishHdcTargets();
        }
        finally
        {
            lock (_lock) _hdcRefreshing = false;
        }
    }

    private IReadOnlyList<TransportDeviceRecord> ListHdcDevices()
    {
        if (_hdc == null) throw new HdcUnavailable("HDC 未配置");
        var result = _hdc.ListDevicesWithResult();
        if (result.Error != null) throw result.Error;
        if (result.Kind == HdcDiscoveryResultKind.InvalidOutput)
            throw new HdcError("hdc list targets 输出无法解析");
        return result.Records;
    }

    /// <summary>
    /// HDC 同步轻量日志（诊断用）：记录每轮 hdc list targets 结果与状态变化，
    /// 用于定位鸿蒙设备间歇性“等待重连”。写入 %TEMP%\adbmon_hdc_sync.log，
    /// 由 <see cref="RotatingLog"/> 有界自清理，不再无条件追加。
    /// </summary>
    private static void LogHdcSync(
        IReadOnlyList<TransportDeviceRecord> records,
        HashSet<string> changed,
        HashSet<string> stateChanged)
    {
        var rec = string.Join(";", records.Select(r => $"{r.NativeId}:{r.State}"));
        var line = $"{DateTime.Now:HH:mm:ss.fff} records=[{rec}] changed=[{string.Join(",", changed)}] state=[{string.Join(",", stateChanged)}]";
        RotatingLog.AppendLine(HdcSyncLogName, line);
    }

    /// <summary>
    /// HDC 网络 target 自动重连（节流）：仅对已见过/手动连接过的 ip:port 目标，
    /// 在其从当前轮 list targets 结果缺失时后台重发 hdc tconn。不修改 Android 路径。
    /// </summary>
    private void TryReconnectHdcTargets(IReadOnlyList<TransportDeviceRecord> records)
    {
        if (_hdc == null) return;
        foreach (var t in SelectHdcReconnectTargets(records, DateTimeOffset.UtcNow.ToUnixTimeSeconds()))
        {
            var target = t;
            _ = Task.Run(() =>
            {
                try { _hdc!.Connect(target, timeout: 8); }
                catch (HdcError) { /* 设备暂不可达，下个周期按节流再试 */ }
            }, _cts.Token);
        }
    }

    /// <summary>
    /// 用持久化列表预置已知网络目标。tconn 不持久，进程重启后若不回填，
    /// 之前手动连过的鸿蒙设备就再也不会被自动拉回（只能重新手连）。
    /// </summary>
    public void RestoreHdcKnownTargets(string csv)
    {
        if (string.IsNullOrWhiteSpace(csv)) return;
        lock (_lock)
        {
            foreach (var token in csv.Split(new[] { ',', ';', ' ', '\t' },
                         StringSplitOptions.RemoveEmptyEntries))
            {
                if (!AddressPattern.IsMatch(token)) continue;
                _hdcKnownTargets.Add(token);
            }
            // 恢复是回读：把基准同步成当前列表，避免下一轮把同样的内容再写一遍
            _publishedHdcTargets = string.Join(",", _hdcKnownTargets.OrderBy(t => t, StringComparer.Ordinal));
        }
    }

    /// <summary>当前已知网络目标（CSV，按序）。</summary>
    public string SnapshotHdcTargets()
    {
        lock (_lock)
            return string.Join(",", _hdcKnownTargets.OrderBy(t => t, StringComparer.Ordinal));
    }

    /// <summary>目标列表变化时通知宿主持久化；无变化不触发，避免每轮刷新写文件。</summary>
    private void PublishHdcTargets()
    {
        var snapshot = SnapshotHdcTargets();
        string? toPublish = null;
        lock (_lock)
        {
            if (snapshot == _publishedHdcTargets) return;
            _publishedHdcTargets = snapshot;
            toPublish = snapshot;
        }
        HdcTargetsChanged?.Invoke(toPublish);
    }

    /// <summary>选出本轮需要自动 tconn 的已知网络 target（纯计算，便于单测）。</summary>
    private List<string> SelectHdcReconnectTargets(IReadOnlyList<TransportDeviceRecord> records, long now)
    {
        var present = new HashSet<string>();
        foreach (var r in records) present.Add(r.NativeId);
        List<string> toReconnect;
        lock (_lock)
        {
            toReconnect = _hdcKnownTargets
                .Where(t => !present.Contains(t)
                            && AddressPattern.IsMatch(t)
                            && now - _hdcLastReconnectUtc.GetValueOrDefault(t) >= HdcReconnectMinGapSeconds)
                .OrderBy(t => _hdcLastReconnectUtc.GetValueOrDefault(t))
                .Take(HdcReconnectBatchPerPoll)
                .ToList();
            foreach (var t in toReconnect) _hdcLastReconnectUtc[t] = now;
        }
        return toReconnect;
    }

    /// <summary>同步 HDC 设备状态；只处理 HDC 设备，绝不影响 ADB 设备。</summary>
    private (HashSet<string> Changed, HashSet<string> StateChanged, List<string> NeedInfo) SyncHdcState(
        IReadOnlyList<TransportDeviceRecord> records)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var changed = new HashSet<string>();
        var stateChanged = new HashSet<string>();
        var needInfo = new List<string>();
        lock (_lock)
        {
            var present = new HashSet<string>();
            foreach (var record in records)
            {
                var key = DeviceKeys.ForHdc(record.NativeId);
                present.Add(key);
                if (AddressPattern.IsMatch(record.NativeId)) _hdcKnownTargets.Add(record.NativeId);
                _hdcMissingPollCounts.Remove(key);
                if (!_devices.TryGetValue(key, out var device))
                {
                    device = new Device
                    {
                        Serial = key,
                        Transport = DeviceTransportKind.Hdc,
                        NativeDeviceId = record.NativeId,
                        PlatformName = "HarmonyOS",
                        Model = record.Model,
                        AdbState = record.State,
                        LastSeen = now,
                    };
                    _devices[key] = device;
                    changed.Add(key);
                    stateChanged.Add(key);
                    if (record.State == AdbState.Connected) needInfo.Add(key);
                    continue;
                }

                var wasConnected = device.AdbState == AdbState.Connected;
                if (device.AdbState != record.State)
                {
                    device.AdbState = record.State;
                    changed.Add(key);
                    stateChanged.Add(key);
                }
                device.LastSeen = now;
                if (!string.IsNullOrEmpty(record.Model) && string.IsNullOrEmpty(device.Model))
                {
                    device.Model = record.Model;
                    changed.Add(key);
                }
                if (record.State == AdbState.Connected && !wasConnected)
                    needInfo.Add(key);
            }

            foreach (var (key, device) in _devices.ToList())
            {
                if (device.Transport != DeviceTransportKind.Hdc) continue;
                if (present.Contains(key) || device.AdbState == AdbState.Offline) continue;
                var missingPolls = _hdcMissingPollCounts.GetValueOrDefault(key) + 1;
                _hdcMissingPollCounts[key] = missingPolls;
                // 与 Android 一致：连续漏报才确认离线；HDC 阈值放宽以容忍采集并发导致的偶发漏报
                var hdcThreshold = device.Transport == DeviceTransportKind.Hdc
                    ? HdcMissingPollsBeforeOffline
                    : MissingPollsBeforeOffline;
                if (missingPolls < hdcThreshold) continue;
                device.AdbState = AdbState.Offline;
                changed.Add(key);
                stateChanged.Add(key);
            }
        }
        return (changed, stateChanged, needInfo);
    }

    private void FillHdcDeviceInfo(List<string> keys)
    {
        if (_hdc == null) return;
        foreach (var key in keys)
        {
            try
            {
                var native = DeviceKeys.ToNativeId(key);
                var info = _hdc.GetDeviceInfo(native);
                lock (_lock)
                {
                    if (!_devices.TryGetValue(key, out var d)) continue;
                    // GetDeviceInfo 已过滤 param get 的失败回显：这里的值要么是真实取值要么为空串，
                    // 空串保持不覆盖，避免把报错文案写进卡片/表格字段。
                    if (!string.IsNullOrWhiteSpace(info["manufacturer"])) d.Manufacturer = info["manufacturer"];
                    if (!string.IsNullOrWhiteSpace(info["model"])) d.Model = info["model"];
                    if (!string.IsNullOrWhiteSpace(info["os_version"])) d.OsVersion = info["os_version"];
                    if (!string.IsNullOrWhiteSpace(info["api_version"])) d.SdkVersion = info["api_version"];
                    if (!string.IsNullOrWhiteSpace(info["abi"])) d.CpuAbi = info["abi"];
                    if (!string.IsNullOrWhiteSpace(info["chiptype"])) d.Hardware = info["chiptype"];
                    // 拿到版本串才区分 HarmonyOS / OpenHarmony，避免把 OpenHarmony 板子标成鸿蒙
                    if (!string.IsNullOrWhiteSpace(info["platform"])) d.PlatformName = info["platform"];
                }
            }
            catch (HdcError) { }
        }
    }

    /// <summary>
    /// 该设备键是否指向网络目标（ip:port）。鸿蒙的全局键自带 `hdc:` 前缀，
    /// 里面也有冒号，界面若直接用 "含冒号" 判会把 USB 鸿蒙设备误当成可断开的网络设备。
    /// </summary>
    public static bool IsNetworkTarget(string keyOrSerial)
        => AddressPattern.IsMatch(DeviceKeys.ToNativeId(keyOrSerial));

    // ---------- 手动连接 ----------

    public void ConnectTcp(string address)
    {
        address = address.Trim();
        if (!AddressPattern.IsMatch(address))
        {
            ConnectFinished?.Invoke(false, "地址格式不正确，示例：192.0.2.10:5555");
            return;
        }
        _ = Task.Run(async () =>
        {
            string message;
            try
            {
                message = await Task.Run(() => _client.Connect(address)).ConfigureAwait(false);
            }
            catch (AdbError exc)
            {
                ConnectFinished?.Invoke(false, exc.Message);
                return;
            }
            await RefreshAsync().ConfigureAwait(false);
            ConnectFinished?.Invoke(true, message);
        });
    }

    /// <summary>通过 hdc tconn 连接 HarmonyOS 网络设备（ip:port，端口以设备无线调试页为准，实测常见 5555）。</summary>
    public void ConnectHdc(string address)
    {
        address = address.Trim();
        if (!AddressPattern.IsMatch(address))
        {
            ConnectFinished?.Invoke(false, "地址格式不正确，示例：192.0.2.11:5555");
            return;
        }
        if (_hdc == null || !_hdcEnabled)
        {
            ConnectFinished?.Invoke(false, "HDC 未配置或未启用，请在设置中开启 HarmonyOS(HDC) 扫描");
            return;
        }
        _ = Task.Run(async () =>
        {
            string message;
            try
            {
                message = await Task.Run(() => _hdc.Connect(address)).ConfigureAwait(false);
                lock (_lock) _hdcKnownTargets.Add(address);
            }
            catch (HdcError exc)
            {
                ConnectFinished?.Invoke(false, exc.Message);
                return;
            }
            // 重置退避并立即发现 HDC 设备
            _hdcFailCount = 0;
            await RefreshHdcAsync(forceRecovery: true).ConfigureAwait(false);
            ConnectFinished?.Invoke(true, message);
        });
    }

    // ---------- 手动断开 ----------

    /// <summary>
    /// 断开一台 Android(TCP) 设备。HarmonyOS 没有单目标断开命令（实测 hdc Ver 3.1.0e 内无 tdisconnect），
    /// 鸿蒙网络设备改走 <see cref="DisconnectHdc"/> 的整服重启，USB 鸿蒙设备仍由界面层拦下。
    /// 成败按"复查 adb 设备列表后该地址是否还在"判定，不依赖回显措辞（各版本/各情形文案不同）。
    /// </summary>
    public void DisconnectTcp(string address)
    {
        address = address.Trim();
        if (!AddressPattern.IsMatch(address))
        {
            DisconnectFinished?.Invoke(false, "地址格式不正确，示例：192.0.2.10:5555");
            return;
        }
        _ = Task.Run(async () =>
        {
            string echo;
            try
            {
                echo = await Task.Run(() => _client.Disconnect(address)).ConfigureAwait(false);
            }
            catch (AdbError exc)
            {
                DisconnectFinished?.Invoke(false,
                    string.IsNullOrWhiteSpace(exc.Message) ? $"断开 {address} 失败" : exc.Message);
                return;
            }

            // null = 列表没取到，无法核实；不猜成败
            bool? stillListed;
            try
            {
                var records = await Task.Run(() => _client.ListDevices()).ConfigureAwait(false);
                // 只要还被列出来（含 offline 态）就不算断开成功，不能拿"状态不好看"充当"已断开"
                stillListed = records.Any(r => r.Serial == address);
            }
            catch (AdbError)
            {
                stillListed = null;
            }

            await RefreshAsync().ConfigureAwait(false);

            if (stillListed == true)
            {
                DisconnectFinished?.Invoke(false, $"{address} 仍在 adb 设备列表中，未确认断开"
                    + (string.IsNullOrWhiteSpace(echo) ? "" : $"（回显：{echo}）"));
                return;
            }

            // 只有"复查确认已不在列表"才强制置离线；列表没取到时不动状态，交给轮询判定
            if (stillListed == false) MarkDisconnected(address);

            // 成功文案只说核实过的事实，不转抄 adb 回显：它对"本来就未连接"也吐 error: 开头的话，
            // 原样显示会让状态栏出现"成功"配"error:"的自相矛盾读数
            DisconnectFinished?.Invoke(stillListed == false,
                stillListed == null
                    ? $"{address} 已下发断开，但未能复查设备列表，无法确认是否断开"
                    : $"已断开 {address}");
        });
    }

    /// <summary>
    /// 断开一台 HarmonyOS 网络设备。hdc 没有单目标断开命令（Ver 3.1.0e 实测无 tdisconnect），
    /// 改用 `hdc kill -r` 重启整个 server：tconn 本来就不持久，重启后该地址不再出现即视为断开。
    /// 代价必须说清——这会打断所有鸿蒙设备的在途采集，其余鸿蒙网络设备随后由自动 tconn 拉回；
    /// 因此同一批多台只重启一次，且成败仍按"复查 list targets 后该地址还在不在"判定，不看回显措辞。
    /// </summary>
    public void DisconnectHdc(string target)
    {
        var nativeId = DeviceKeys.ToNativeId(target.Trim());
        if (_hdc == null || !_hdcEnabled)
        {
            DisconnectFinished?.Invoke(false, "HDC 未配置或未启用，无法断开鸿蒙设备");
            return;
        }
        if (!AddressPattern.IsMatch(nativeId))
        {
            DisconnectFinished?.Invoke(false,
                $"{nativeId} 不是网络设备地址（ip:port）；USB 鸿蒙设备要断开只能整机重启 hdc 服务，请先拔线");
            return;
        }
        _ = Task.Run(async () =>
        {
            string echo;
            try
            {
                echo = await Task.Run(() => RestartHdcServerOnce()).ConfigureAwait(false);
            }
            catch (HdcError exc)
            {
                DisconnectFinished?.Invoke(false, string.IsNullOrWhiteSpace(exc.Message)
                    ? $"重启 hdc 服务以断开 {nativeId} 失败" : exc.Message);
                return;
            }

            // 摘掉已知目标，否则下一个节拍自动 tconn 会把它连回来，"断开"就成了假动作
            ForgetHdcTarget(nativeId);

            // null = 列表没取到，无法核实；不猜成败
            bool? stillListed;
            try
            {
                var records = await Task.Run(ListHdcDevices).ConfigureAwait(false);
                stillListed = records.Any(r => r.NativeId == nativeId);
            }
            catch (HdcError)
            {
                stillListed = null;
            }

            await RefreshHdcAsync(forceRecovery: false).ConfigureAwait(false);

            if (stillListed == true)
            {
                DisconnectFinished?.Invoke(false, $"{nativeId} 仍在 hdc 设备列表中，未确认断开"
                    + (string.IsNullOrWhiteSpace(echo) ? "" : $"（回显：{echo}）"));
                return;
            }

            // 只有"复查确认已不在列表"才强制置离线；列表没取到时不动状态，交给轮询判定
            if (stillListed == false) MarkDisconnected(DeviceKeys.ForHdc(nativeId));

            DisconnectFinished?.Invoke(stillListed == false, stillListed == null
                ? $"{nativeId} 已下发 hdc kill -r，但未能复查设备列表，无法确认是否断开"
                : $"已断开 {nativeId}");
        });
    }

    /// <summary>
    /// 同一批连续断开只重启一次：`kill -r` 是全服动作，逐台重启会把鸿蒙链路反复打断。
    /// 复用刚才那次时如实写明，不假装又跑了一遍命令。
    /// </summary>
    private string RestartHdcServerOnce()
    {
        var now = DateTime.UtcNow;
        lock (_lock)
        {
            if ((now - _lastHdcRestartUtc).TotalSeconds < HdcRestartCoalesceSeconds)
                return "复用刚才的 hdc kill -r（整批只重启一次）";
            _lastHdcRestartUtc = now;
        }
        var echo = _hdc!.KillAndRestart();
        Thread.Sleep(1200); // server 刚起来时 list targets 还不可读，给它一点时间再复查
        return echo;
    }

    private void ForgetHdcTarget(string nativeId)
    {
        lock (_lock) _hdcKnownTargets.Remove(nativeId);
        PublishHdcTargets();
    }

    // ---------- 状态写入（供 MonitorService 调用） ----------

    /// <summary>
    /// 用户主动断开后立即判离线，不等 MissingPollsBeforeOffline 的数轮缺失确认。
    /// 依据是调用方已确认该地址不在本次 adb devices 结果里，不是拿回显当结论。
    /// </summary>
    public void MarkDisconnected(string serial)
    {
        bool changed = false;
        lock (_lock)
        {
            _missingPollCounts.Remove(serial);
            if (_devices.TryGetValue(serial, out var device) && device.AdbState != AdbState.Offline)
            {
                device.AdbState = AdbState.Offline;
                changed = true;
            }
        }
        if (!changed) return;
        DeviceUpdated?.Invoke(serial);
        DeviceStateChanged?.Invoke(serial);
        DevicesChanged?.Invoke();
    }

    public void SetMonitorEnabled(string serial, bool enabled)
    {
        lock (_lock)
        {
            if (!_devices.TryGetValue(serial, out var device) || device.MonitorEnabled == enabled)
                return;
            device.MonitorEnabled = enabled;
        }
        DeviceUpdated?.Invoke(serial);
        DeviceStateChanged?.Invoke(serial);
        DevicesChanged?.Invoke();
    }

    public void SetCollectorState(string serial, CollectorState state, string error = "")
    {
        lock (_lock)
        {
            if (!_devices.TryGetValue(serial, out var device)) return;
            device.CollectorState = state;
            device.LastError = error;
        }
        DeviceUpdated?.Invoke(serial);
    }

    /// <summary>供外部服务（如 StaticInfoService）在固定信息写入后通知 UI 刷新。</summary>
    public void RaiseDeviceUpdated(string serial) => DeviceUpdated?.Invoke(serial);

    public void Dispose()
    {
        StopPolling();
        _cts.Cancel();
        KillAllTransports();
    }
}
