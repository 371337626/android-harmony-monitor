using System;
using System.Collections.Generic;
using System.Threading;
using AdbMonitor.Core.Adb;
using AdbMonitor.Services;

namespace AdbMonitor.App.ViewModels;

/// <summary>应用组合根：按依赖顺序创建服务并协调启停。</summary>
public sealed class ServicesHost : IDisposable
{
    public AdbClient Client { get; }
    public HdcClient? Hdc { get; private set; }
    public DeviceManager Manager { get; }
    public MonitorService Monitor { get; }
    public DetailService Detail { get; }
    public SettingsService Settings { get; }
    public AdbPathResolution AdbResolution { get; private set; } = new("", "", "", "尚未检测 ADB");
    private readonly CancellationTokenSource _adbDiscovery = new();
    private bool _started;
    private bool _disposed;

    public ServicesHost(SettingsService? settings = null)
    {
        Settings = settings ?? new SettingsService();
        Client = new AdbClient(new AdbCommandRunner(""));
        Manager = new DeviceManager(Client);
        Manager.AdbToolAvailable = false;
        ApplyHdcSettings();
        // 已知 HDC 目标自动回写设置：tconn 不持久，重启后靠它把之前连过的鸿蒙设备拉回
        Manager.HdcTargetsChanged += csv =>
            Settings.Update(new Dictionary<string, object> { ["hdc_targets"] = csv });
        Monitor = new MonitorService(Client, Manager, settings: Settings);
        Detail = new DetailService(Client, Manager, Monitor);
    }

    public async Task ApplyAdbSettingsAsync(AdbPathResolution resolution,
        Action commit, CancellationToken cancellationToken)
    {
        await Manager.ApplyAdbConfigurationAsync(token => Client.Runner.SetExecutablePath(
            resolution.IsAvailable ? resolution.Path : "", () =>
            {
                commit();
                _adbDiscovery.Cancel();
                AdbResolution = resolution;
                Manager.AdbToolAvailable = resolution.IsAvailable;
            }, token), cancellationToken, refresh: _started).ConfigureAwait(false);
    }

    /// <summary>
    /// 按当前设置（重新）创建 HDC 传输并应用到 DeviceManager。
    /// 启动时与“设置保存后”均可调用；找不到 hdc.exe 不抛错，由设备发现静默降级。
    /// </summary>
    public void ApplyHdcSettings()
    {
        var enabled = Settings.GetBool("hdc_enabled");
        var path = Settings.GetString("hdc_path");
        Hdc = enabled
            ? new HdcClient(hdcPath: string.IsNullOrWhiteSpace(path) ? null : path)
            : null;
        Manager.Hdc = Hdc;
        Manager.HdcEnabled = enabled;
        // 设置里手填的单地址（hdc_address）与自动记录的列表（hdc_targets）并入同一份已知目标，
        // 否则用户在设置里填了地址却没人消费，等于一个空壳设置项
        Manager.RestoreHdcKnownTargets(
            Settings.GetString("hdc_targets") + "," + Settings.GetString("hdc_address"));
    }

    public Task StartAsync()
    {
        // 应用设置 → 轮询周期/采集间隔/历史开关
        var interval = Settings.GetInt("monitor_interval");
        if (interval < 1) interval = 1;
        if (interval > 60) interval = 60;
        Monitor.SetInterval(interval);
        Monitor.SetHistoryEnabled(Settings.GetBool("history_enabled"));

        _started = true;
        Manager.StartPolling();
        var hdcDiscovery = Manager.RefreshHdcAsync(forceRecovery: false);
        var adbDiscovery = Task.Run(() =>
        {
            try
            {
                var resolution = AdbPathResolver.Resolve(Settings.GetString("adb_path"), _adbDiscovery.Token);
                Manager.ApplyAdbConfigurationAsync(token => Client.Runner.SetExecutablePath(
                    resolution.IsAvailable ? resolution.Path : "", () =>
                    {
                        AdbResolution = resolution;
                        Manager.AdbToolAvailable = resolution.IsAvailable;
                    }, token), _adbDiscovery.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException) { }
            if (_disposed) return;
            try { Manager.RefreshAdbWithoutRecoveryAsync().GetAwaiter().GetResult(); }
            catch { /* adb/hdc 不可用时由可用性事件与初始状态呈现 */ }

            // AllDevices 同时包含 Android 与 HarmonyOS 设备
            foreach (var device in Manager.AllDevices())
            {
                if (device.MonitorEnabled && device.AdbState == AdbState.Connected)
                    Monitor.StartMonitor(device.Serial);
            }
        });
        return Task.WhenAll(adbDiscovery, hdcDiscovery);
    }

    public void Dispose()
    {
        _disposed = true;
        _adbDiscovery.Cancel();
        try { Detail.Shutdown(); } catch { }
        try { Monitor.Shutdown(); } catch { }
        try { Manager.StopPolling(); } catch { }
        try { Manager.Dispose(); } catch { }
    }
}
