using System;
using System.Collections.Generic;
using System.Linq;

namespace AdbMonitor.Core.Adb;

/// <summary>ADB 客户端：设备发现、TCP 连接、shell、静态信息（对应 adb/client.py）。</summary>
public class AdbClient : IDeviceTransport
{
    private static readonly string[] InfoProps =
    {
        "ro.product.manufacturer",
        "ro.product.model",
        "ro.build.version.release",
        "ro.build.version.sdk",
        "ro.product.cpu.abi",
        "ro.hardware",
        "ro.board.platform",
    };

    private static readonly string[] InfoKeys =
    {
        "manufacturer", "model", "android_version", "sdk_version",
        "cpu_abi", "hardware", "board_platform",
    };

    public AdbCommandRunner Runner { get; }

    /// <summary>传输协议类型（统一路由用）。</summary>
    public DeviceTransportKind Kind => DeviceTransportKind.Adb;

    public AdbClient(AdbCommandRunner? runner = null)
    {
        Runner = runner ?? new AdbCommandRunner();
    }

    public bool CheckAvailable()
    {
        try { Runner.Run(new[] { "version" }, timeout: 5); return true; }
        catch (AdbError) { return false; }
    }

    /// <summary>
    /// 重置 adb server：先 kill 再 start，清理僵尸 daemon / 端口残留。
    /// 任一环节失败不抛异常（供自动恢复流程容错调用）。
    /// </summary>
    public void RestartServer()
    {
        try { Runner.Run(new[] { "kill-server" }, timeout: 10); }
        catch (AdbError) { }
        try { Runner.Run(new[] { "start-server" }, timeout: 15); }
        catch (AdbError) { }
    }

    public List<AdbDeviceRecord> ListDevices()
    {
        var result = ListDevicesWithResult();
        if (result.Error != null) throw result.Error;
        if (result.Kind == AdbDiscoveryResultKind.InvalidOutput)
            throw new AdbError("adb devices -l 输出无法解析");
        return result.Records.ToList();
    }

    public AdbDiscoveryResult ListDevicesWithResult()
    {
        string output;
        try
        {
            output = Runner.Run(new[] { "devices", "-l" });
        }
        catch (AdbTimeout error)
        {
            return new AdbDiscoveryResult(AdbDiscoveryResultKind.Timeout,
                Array.Empty<AdbDeviceRecord>(), error);
        }
        catch (AdbError error)
        {
            return new AdbDiscoveryResult(AdbDiscoveryResultKind.CommandFailed,
                Array.Empty<AdbDeviceRecord>(), error);
        }

        var records = AdbDeviceParser.ParseDevices(output);
        if (records.Count > 0)
            return new AdbDiscoveryResult(AdbDiscoveryResultKind.SuccessWithDevices, records);
        if (AdbDeviceParser.IsExplicitEmpty(output))
            return new AdbDiscoveryResult(AdbDiscoveryResultKind.SuccessEmpty, records);
        return new AdbDiscoveryResult(AdbDiscoveryResultKind.InvalidOutput, records);
    }

    /// <summary>统一传输接口：映射为协议无关的设备记录。</summary>
    IReadOnlyList<TransportDeviceRecord> IDeviceTransport.ListDevices()
        => ListDevices()
            .Select(r => new TransportDeviceRecord(r.Serial, r.State, r.Model, r.Product, r.TransportId))
            .ToList();

    public string Connect(string address, int timeout = 10)
    {
        var text = Runner.Run(new[] { "connect", address }, timeout: timeout).Trim();
        var lowered = text.ToLowerInvariant();
        var ok = text.StartsWith("connected to") || text.StartsWith("already connected");
        if (!ok || lowered.Contains("failed") || lowered.Contains("cannot"))
            throw new AdbError(string.IsNullOrWhiteSpace(text) ? $"无法连接 {address}" : text);
        return text;
    }

    /// <summary>
    /// 断开一台 TCP 设备，返回 adb 原始回显。
    /// 不在此判定成败：adb 对"未连接地址"报 error、对各版本措辞也不同，是否真断开由调用方按设备列表状态核实。
    /// </summary>
    public string Disconnect(string address, int timeout = 10)
        => Runner.Run(new[] { "disconnect", address }, timeout: timeout).Trim();

    public string Shell(string serial, string command, int? timeout = null)
        => Runner.Run(new[] { "-s", serial, "shell", Probe.Mark(command) }, timeout);

    public Dictionary<string, string> GetDeviceInfo(string serial)
    {
        var command = string.Join(";", InfoProps.Select(p => $"getprop {p}"));
        var output = Shell(serial, command);
        var lines = output.Split('\n').Select(l => l.Trim()).ToList();
        var result = new Dictionary<string, string>();
        for (var i = 0; i < InfoKeys.Length; i++)
        {
            result[InfoKeys[i]] = i < lines.Count ? lines[i] : "";
        }
        return result;
    }
}

public enum AdbDiscoveryResultKind
{
    SuccessWithDevices,
    SuccessEmpty,
    CommandFailed,
    Timeout,
    InvalidOutput,
}

public sealed record AdbDiscoveryResult(
    AdbDiscoveryResultKind Kind,
    IReadOnlyList<AdbDeviceRecord> Records,
    AdbError? Error = null);
