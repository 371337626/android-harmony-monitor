using System;

namespace AdbMonitor.Core.Adb;

/// <summary>
/// 设备传输命令异常的共同基类（ADB / HDC 均继承）。
/// 采集服务只需捕获该基类即可同时覆盖两种协议的命令失败，
/// 需要区分协议时再捕获具体的 AdbError / HdcError。
/// </summary>
public abstract class DeviceTransportException : Exception
{
    protected DeviceTransportException(string message) : base(message) { }
    protected DeviceTransportException(string message, Exception inner) : base(message, inner) { }
}
