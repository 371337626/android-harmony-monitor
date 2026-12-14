using System.Collections.Generic;
using System.Linq;
using AdbMonitor.Core.Adb;
using AdbMonitor.Core.Models;

namespace AdbMonitor.Services;

/// <summary>
/// 统一设备命令路由：采集服务只拿 <see cref="Device"/> 与命令字符串，
/// 由路由按设备传输协议分发到 AdbClient / HdcClient，
/// 服务层不直接判断平台、不直接调用具体可执行文件。
/// </summary>
public sealed class DeviceCommandRouter
{
    private readonly Dictionary<DeviceTransportKind, IDeviceTransport> _transports;

    public DeviceCommandRouter(IEnumerable<IDeviceTransport> transports)
    {
        _transports = new Dictionary<DeviceTransportKind, IDeviceTransport>();
        foreach (var t in transports)
            _transports[t.Kind] = t;
    }

    public DeviceCommandRouter(AdbClient adb, HdcClient? hdc = null)
        : this(hdc == null
            ? new IDeviceTransport[] { adb }
            : new IDeviceTransport[] { adb, hdc })
    {
    }

    /// <summary>是否注册了指定协议的传输实现。</summary>
    public bool Supports(DeviceTransportKind kind) => _transports.ContainsKey(kind);

    public IDeviceTransport? GetTransport(DeviceTransportKind kind)
        => _transports.GetValueOrDefault(kind);

    public IDeviceTransport GetTransport(Device device)
    {
        if (_transports.TryGetValue(device.Transport, out var t)) return t;
        throw new AdbError(
            device.Transport == DeviceTransportKind.Hdc
                ? "HDC 传输未配置，无法与 HarmonyOS 设备通信"
                : "ADB 传输未配置，无法与 Android 设备通信");
    }

    /// <summary>
    /// 在指定设备上执行 shell；按设备协议选择 ADB/HDC，使用其原生设备 ID。
    /// <paramref name="ct"/> 目前只对 HDC 生效（HDC 有排队槽位可取消）；ADB 侧没有并发闸门，
    /// 取消只能等到子进程超时为止。
    /// </summary>
    public string Shell(Device device, string command, int? timeout = null,
        HdcCommandRunner.CommandPriority priority = HdcCommandRunner.CommandPriority.Detail,
        bool dropIfBusy = false, System.Threading.CancellationToken ct = default)
    {
        if (device.Transport == DeviceTransportKind.Hdc && GetTransport(device) is HdcClient hdc)
            return hdc.Shell(device.ShellTarget, command, timeout, priority, dropIfBusy, ct);
        return GetTransport(device).Shell(device.ShellTarget, command, timeout);
    }

    /// <summary>
    /// 查询设备连接状态。两类协议的状态均由周期 `devices`/`list targets` 同步到
    /// Device.AdbState，这里直接返回，避免为单次状态判断额外拉起进程。
    /// </summary>
    public AdbState GetState(Device device) => device.AdbState;

    /// <summary>指定协议是否可用（可执行文件存在且版本命令可运行）。</summary>
    public bool IsAvailable(DeviceTransportKind kind)
        => _transports.TryGetValue(kind, out var t) && t.CheckAvailable();

    /// <summary>关闭时终止全部传输在途子进程，解除 Worker 阻塞。</summary>
    public void KillAll()
    {
        foreach (var t in _transports.Values)
        {
            switch (t)
            {
                case AdbClient adb: adb.Runner.KillAll(); break;
                case HdcClient hdc: hdc.Runner.KillAll(); break;
            }
        }
    }
}
