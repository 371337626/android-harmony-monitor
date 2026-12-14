using System;

namespace AdbMonitor.Core.Adb;

/// <summary>HDC 命令执行失败（非超时）。</summary>
public class HdcError : DeviceTransportException
{
    public HdcError(string message) : base(message) { }
    public HdcError(string message, Exception inner) : base(message, inner) { }
}

/// <summary>HDC 命令超时。</summary>
public class HdcTimeout : HdcError
{
    public HdcTimeout(string message) : base(message) { }
}

/// <summary>hdc 可执行文件不存在或无法启动。</summary>
public class HdcUnavailable : HdcError
{
    public HdcUnavailable(string message) : base(message) { }
    public HdcUnavailable(string message, Exception inner) : base(message, inner) { }
}

public sealed class HdcBusy : HdcError
{
    public HdcBusy(string message) : base(message) { }
}
