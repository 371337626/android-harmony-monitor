using System.Collections.Generic;

namespace AdbMonitor.Core.Adb;

/// <summary>
/// HDC 客户端：HarmonyOS NEXT 设备发现、tconn 网络连接、shell 与静态信息。
/// 与 <see cref="AdbClient"/> 平行，独立实现 <see cref="IDeviceTransport"/>，
/// 不把 HDC 当作 ADB 的别名。
/// </summary>
public sealed class HdcClient : IDeviceTransport
{
    // 首次发现时读取的基础字段名（与 FillHdcDeviceInfo 约定一致）
    private static readonly string[] InfoKeys =
    {
        "manufacturer", "model", "os_version", "api_version",
        "abi", "chiptype", "kernel", "platform",
    };

    public HdcCommandRunner Runner { get; }

    public HdcClient(HdcCommandRunner? runner = null, string? hdcPath = null)
    {
        Runner = runner ?? new HdcCommandRunner(hdcPath);
    }

    public DeviceTransportKind Kind => DeviceTransportKind.Hdc;

    /// <summary>实际使用的 hdc 路径（设置页/诊断用）。</summary>
    public string ExecutablePath => Runner.ExecutablePath;

    public bool CheckAvailable()
    {
        try { Runner.Run(new[] { "-v" }, timeout: 6); return true; }
        // 排队超预算说明 hdc 忙着跑别的命令，不等于可执行文件不可用：
        // 这里返回 false 会让界面挂上"HDC 不可用"，把负载问题误报成配置问题。
        catch (HdcBusy) { return true; }
        catch (HdcError) { return false; }
    }

    public IReadOnlyList<TransportDeviceRecord> ListDevices()
    {
        var result = ListDevicesWithResult();
        if (result.Error != null) throw result.Error;
        if (result.Kind == HdcDiscoveryResultKind.InvalidOutput)
            throw new HdcError("hdc list targets 输出无法解析");
        return result.Records;
    }

    public HdcDiscoveryResult ListDevicesWithResult()
    {
        string output;
        try
        {
            output = Runner.Run(new[] { "list", "targets" }, timeout: 10);
        }
        catch (HdcTimeout error)
        {
            return new HdcDiscoveryResult(HdcDiscoveryResultKind.Timeout,
                Array.Empty<TransportDeviceRecord>(), error);
        }
        catch (HdcError error)
        {
            return new HdcDiscoveryResult(HdcDiscoveryResultKind.CommandFailed,
                Array.Empty<TransportDeviceRecord>(), error);
        }

        var records = HdcDeviceParser.ParseTargets(output);
        if (records.Count > 0)
            return new HdcDiscoveryResult(HdcDiscoveryResultKind.SuccessWithDevices, records);
        if (HdcDeviceParser.IsExplicitEmpty(output))
            return new HdcDiscoveryResult(HdcDiscoveryResultKind.SuccessEmpty, records);
        return new HdcDiscoveryResult(HdcDiscoveryResultKind.InvalidOutput, records);
    }

    public string Shell(string nativeId, string command, int? timeout = null,
        HdcCommandRunner.CommandPriority priority = HdcCommandRunner.CommandPriority.Detail,
        bool dropIfBusy = false, System.Threading.CancellationToken ct = default)
        => Runner.Run(new[] { "-t", nativeId, "shell", Probe.Mark(command) }, timeout, priority, dropIfBusy, ct);

    string IDeviceTransport.Shell(string nativeId, string command, int? timeout)
        => Shell(nativeId, command, timeout);

    /// <summary>网络连接：hdc tconn ip:port。</summary>
    public string Connect(string address, int timeout = 12)
    {
        var text = Runner.Run(new[] { "tconn", address }, timeout: timeout).Trim();
        var lowered = text.ToLowerInvariant();
        var failed = lowered.Contains("fail") || lowered.Contains("cannot")
                     || lowered.Contains("unable") || lowered.Contains("error");
        if (failed)
            throw new HdcError(string.IsNullOrWhiteSpace(text) ? $"无法连接 {address}" : text);
        return string.IsNullOrWhiteSpace(text) ? $"已连接 {address}" : text;
    }

    /// <summary>
    /// 重启 hdc server：`hdc kill -r`。本机 Ver 3.1.0e 的 help 写明 `kill [-r]` = Kill server, restart server，
    /// 一条进程就够，不再分 kill + start 两步。
    /// </summary>
    public string KillAndRestart(int timeout = 15)
        => Runner.Run(new[] { "kill", "-r" }, timeout).Trim();

    /// <summary>重启 hdc server：kill 后 start，任一环节失败不抛（供自动恢复容错）。</summary>
    public void RestartServer()
    {
        try { KillAndRestart(); }
        catch (HdcError) { }
    }

    /// <summary>首次发现时读取厂商/型号/系统版本等基础信息，与固定信息采集共用查询与判定。</summary>
    public Dictionary<string, string> GetDeviceInfo(string nativeId)
    {
        var output = Shell(nativeId, HarmonyStaticQuery.Command, timeout: 12);
        return ToDeviceInfoMap(HarmonyStaticQuery.Parse(output));
    }

    /// <summary>
    /// 静态信息解析结果映射为基础字段；取不到的字段留空串，由 UI 显示"不可获取"，
    /// 绝不把 param get 的失败回显当值写入。
    /// </summary>
    public static Dictionary<string, string> ToDeviceInfoMap(HarmonyStaticQuery.Values? values)
    {
        var result = new Dictionary<string, string>();
        foreach (var key in InfoKeys) result[key] = "";
        if (values == null) return result;
        result["manufacturer"] = values.Manufacturer;
        result["model"] = values.Model;
        result["os_version"] = values.OsVersion;
        result["api_version"] = values.Api;
        result["abi"] = values.CpuArch;
        result["chiptype"] = values.Chip;
        result["kernel"] = values.Kernel;
        result["platform"] = values.PlatformName;
        return result;
    }
}

public enum HdcDiscoveryResultKind
{
    SuccessWithDevices,
    SuccessEmpty,
    CommandFailed,
    Timeout,
    InvalidOutput,
}

public sealed record HdcDiscoveryResult(
    HdcDiscoveryResultKind Kind,
    IReadOnlyList<TransportDeviceRecord> Records,
    HdcError? Error = null);
