using AdbMonitor.Core.Adb;
using AdbMonitor.Core.Models;

namespace AdbMonitor.Core.Collectors;

/// <summary>
/// 实时指标采集命令集（按平台）。
/// HarmonyOS NEXT 基于 Linux 内核，/proc/stat、/proc/meminfo、/sys/class/thermal
/// 通常可用，因此 CPU/内存/温度命令与 Android 相同，计算器直接复用；
/// dumpsys 为 Android 专属，鸿蒙不提供，ExtrasCommand 置 null（电池/屏幕显示不可获取）。
/// </summary>
public sealed record CollectProfile(
    string StatCommand,
    string MemoryCommand,
    string ThermalCommand,
    string? ExtrasCommand,
    string? CpuFreqCommand,
    string? SysfsCommand,
    string? CpuInfoCommand,
    string? MemoryTopCommand)
{
    /// <summary>是否支持电池/亮屏等 dumpsys 附加指标。</summary>
    public bool SupportsExtras => !string.IsNullOrEmpty(ExtrasCommand);
}

public static class CollectProfiles
{
    public static readonly CollectProfile Android = new(
        "cat /proc/stat",
        "cat /proc/meminfo",
        ThermalCollector.ShellCommand,
        ExtrasParser.ExtrasCommand,
        DetailParser.CpuFreqCommand,
        null,
        // Android 架构从 cpufreq 采集带的 cpu_part 取，不需要单独跑 cpuinfo
        null,
        // Android 应用内存排行沿用 dumpsys meminfo，不走 /proc/smaps_rollup
        null);

    // 温度采集与 Android 同一条命令：hdc 以单个 argv 把命令交给设备 shell，
    // 双引号与命令替换都不会失败（实测 12 个 zone 正常返回 index|type|temp）。
    // 早先"Toybox 遇引号必须改三行输出"的结论来自用 PowerShell 拼参数吃掉了引号，不成立。
    public static readonly CollectProfile Harmony = new(
        "cat /proc/stat",
        "cat /proc/meminfo",
        ThermalCollector.ShellCommand,
        // HarmonyOS NEXT 无 dumpsys：电池/显示/GPU 走一条 sysfs 合并命令
        null,
        // /sys cpufreq 节点因设备而异（部分设备无 /sys/.../cpufreq/policy*），不承诺
        null,
        HarmonySysfsParser.SysfsCommand,
        // 频率与簇归属：DT opp 表 + of_node phandle + 时钟树当前值（详见 HarmonyCpuParser）
        HarmonyCpuParser.BundleCommand,
        // 应用内存排行：/proc/<pid>/smaps_rollup 的 PSS，与 Android dumpsys 同口径
        HarmonySysfsParser.MemoryTopCommand);

    public static CollectProfile For(DeviceTransportKind kind)
        => kind == DeviceTransportKind.Hdc ? Harmony : Android;

    public static CollectProfile For(Device device) => For(device.Transport);
}

/// <summary>鸿蒙静态信息（param/uname/udid）解析结果。</summary>
public sealed record HarmonyStaticInfo(
    StaticInfo StaticInfo,
    SystemDetail SystemDetail,
    string Udid);

/// <summary>
/// HarmonyOS NEXT 静态信息映射：把 <see cref="HarmonyStaticQuery"/> 的取值结果落成
/// StaticInfo / SystemDetail。查询命令与"什么算有效值"都在那一处，发现链路与本采集
/// 不会给出互相矛盾的设备信息；取不到的字段留空，由 UI 显示"不可获取"，不伪造。
/// </summary>
public static class HarmonyProfile
{
    /// <summary>静态信息采集命令（与设备发现链路同源）。</summary>
    public static string StaticCommand => HarmonyStaticQuery.Command;

    /// <summary>
    /// 散热档位（cooling_device）。实测有 2 个节点（axp2202-battery|2|2、
    /// devfreq-1800000.gpu|0|4），早先鸿蒙分支直接传空列表，限频状态恒"未知"是代码挡的，不是设备没有。
    /// 段标记与 Android 的 @COOL@ 一致，直接复用 DetailParser.ParseCooling。
    /// </summary>
    public const string CoolingCommand =
        "echo @COOL@; for d in /sys/class/thermal/cooling_device[0-9]*; do " +
        "echo \"$(cat $d/type 2>/dev/null)|$(cat $d/cur_state 2>/dev/null)|" +
        "$(cat $d/max_state 2>/dev/null)\"; done; true";

    public static HarmonyStaticInfo? ParseStatic(string output)
    {
        var values = HarmonyStaticQuery.Parse(output);
        if (values == null) return null;

        var osVersion = values.OsVersion;

        var info = new StaticInfo
        {
            Manufacturer = values.Manufacturer,
            Model = values.Model,
            ProductName = values.ProductName,
            AndroidVersion = osVersion, // 复用“系统版本”字段承载 HarmonyOS/OpenHarmony 版本
            SdkVersion = values.Api,
            Abi = values.CpuArch,   // param 无有意义值时回退 uname 架构（aarch64 等）
            AbiList = values.Abi,
            Hardware = values.Chip,
            BoardPlatform = values.Chip,
            SocModel = values.Chip,
            Timezone = values.Timezone,
            Language = values.Language,
            SecurityPatch = values.SecurityPatch,
            BuildType = values.ReleaseType,
            // 固件信息与 Android 同一批字段：本板实测只有 apiminorversion 是真值（0），
            // build.date/user/host/bootloader 全是占位，FirstUsable 已滤空 → 界面不显示
            ApiMinorVersion = values.ApiMinor,
            BuildDate = values.BuildDate,
            BuildUser = values.BuildUser,
            BuildHost = values.BuildHost,
            Bootloader = values.Bootloader,
            DisplayVersion = values.DisplayVersion,
            // 设备返回示例： Ark=13.0.1.0、API 补丁=0、首个 API=1，都是真值
            ArkVersion = values.ArkVersion,
            ApiPatchVersion = values.ApiPatch,
            FirstApiVersion = values.FirstApi,
        };

        var detail = new SystemDetail
        {
            AndroidVersion = osVersion,
            SdkVersion = values.Api,
            DisplayVersion = values.DisplayVersion,
            Kernel = values.Kernel,
            UptimeText = DetailParser.FormatUptime(values.UptimeSeconds),
            Timezone = values.Timezone,
            DeviceTime = values.DeviceTime,
            Language = values.Language,
            SecurityPatch = values.SecurityPatch,
            BuildType = values.ReleaseType,
        };

        return new HarmonyStaticInfo(info, detail, values.Udid);
    }
}
