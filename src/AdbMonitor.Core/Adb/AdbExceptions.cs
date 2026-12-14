using System;

namespace AdbMonitor.Core.Adb;

/// <summary>ADB 命令执行失败（非超时）。</summary>
public class AdbError : DeviceTransportException
{
    public AdbError(string message) : base(message) { }
    public AdbError(string message, Exception inner) : base(message, inner) { }
}

/// <summary>ADB 命令超时。</summary>
public class AdbTimeout : AdbError
{
    public AdbTimeout(string message) : base(message) { }
}

/// <summary>adb 可执行文件不存在或无法启动。</summary>
public class AdbUnavailable : AdbError
{
    public AdbUnavailable(string message) : base(message) { }
    public AdbUnavailable(string message, Exception inner) : base(message, inner) { }
}
