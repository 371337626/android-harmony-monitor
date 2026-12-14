using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using AdbMonitor.Core.Adb;
using AdbMonitor.Core.Models;

namespace AdbMonitor.Core.Collectors;

/// <summary>
/// 设备详情解析：getprop/静态信息、电池、显示、存储、CPU 频率/降频、
/// devfreq、GPU、网络（对应 collectors/detail_parser.py）。
/// </summary>
public static class DetailParser
{
    // ---------- ADB 命令（单次调用尽量合并，避免高频多命令） ----------
    public const string StaticPropCommand = "getprop";
    public const string StaticMetaCommand =
        "uname -r; echo @UP@; cat /proc/uptime; echo @DATE@; " +
        "date '+%Y-%m-%d %H:%M:%S'; echo @ENF@; getenforce";

    public const string CpuFreqCommand =
        "echo @CPUINFO@; cat /proc/cpuinfo; echo @CPUFREQ@; " +
        "for d in /sys/devices/system/cpu/cpu[0-9]*/cpufreq; do " +
        "n=${d%/cpufreq}; n=${n##*/}; n=${n#cpu}; " +
        "echo \"$n|$(cat $d/scaling_cur_freq 2>/dev/null)|" +
        "$(cat $d/scaling_min_freq 2>/dev/null)|" +
        "$(cat $d/scaling_max_freq 2>/dev/null)|" +
        "$(cat $d/cpuinfo_max_freq 2>/dev/null)|" +
        "$(cat $d/scaling_governor 2>/dev/null)|\"; done; true";

    public const string LowFreqCommand =
        "echo @COOL@; " +
        "for d in /sys/class/thermal/cooling_device[0-9]*; do " +
        "echo \"$(cat $d/type 2>/dev/null)|$(cat $d/cur_state 2>/dev/null)|" +
        "$(cat $d/max_state 2>/dev/null)\"; done; " +
        "echo @DEVFREQ@; " +
        "for d in /sys/class/devfreq/*; do " +
        "echo \"${d##*/}|$(cat $d/governor 2>/dev/null)|" +
        "$(cat $d/cur_freq 2>/dev/null)|$(cat $d/max_freq 2>/dev/null)|" +
        "$(cat $d/load 2>/dev/null)\"; done; " +
        // 末节点 cat 可能因权限失败，统一保证整条 shell 退出码为 0
        "true";

    // 必须匹配 "GLES:" 行，避免命中 "------------RE GLES------------" 表头
    public const string GlesCommand = "dumpsys SurfaceFlinger | grep -m1 'GLES:'; true";
    public const string StorageCommand = "df -k";

    /// <summary>逐块设备读 /sys/block/&lt;name&gt;/size（512 字节扇区）；读不到时输出 0，不报错。</summary>
    public const string DiskSizeCommand =
        "for d in /sys/block/*; do n=$(basename $d); s=$(cat $d/size 2>/dev/null); echo \"$n ${s:-0}\"; done";
    // 网卡名不再写死 wlan0：以太网板上 `ip ... show wlan0` 直接报
    // "Device \"wlan0\" does not exist."，整半页网络数据凭空消失。改由默认路由的出接口决定，
    // 取不到再退回 wlan0/eth0。不用 awk —— Android 7.1.2 实测 "awk: not found"。
    public const string NetworkCommand =
        "echo @IFACE@; IF=$(ip route get 1.1.1.1 2>/dev/null | head -n1 " +
        "| sed -e 's/.* dev \\([^ ]*\\).*/\\1/'); " +
        "if [ ! -d /sys/class/net/$IF ]; then " +
        "if [ -d /sys/class/net/wlan0 ]; then IF=wlan0; " +
        "elif [ -d /sys/class/net/eth0 ]; then IF=eth0; fi; fi; echo \"$IF\"; " +
        "echo @WIFI@; settings get global wifi_on; " +
        "echo @IP@; ip -f inet addr show $IF 2>/dev/null; " +
        // 部分设备 main 路由表没有 default 行，用 route get 兜底取网关
        "echo @ROUTE@; ip route; ip route get 1.1.1.1 2>/dev/null; " +
        // net.dns1/dns2 在 Android 10+ 已废弃（实测为空），以太网走 dumpsys ethernet 补
        "echo @DNS@; getprop net.dns1; getprop net.dns2; " +
        "echo @DNSE@; dumpsys ethernet 2>/dev/null | grep -m1 DnsAddresses; " +
        // MAC 节点在部分设备无读取权限（实测 Permission denied），失败不得丢弃整段网络数据
        "echo @MAC@; cat /sys/class/net/$IF/address 2>/dev/null; true";
    // SSID 单独探测，失败/超时不得影响其余网络字段；同一趟 dumpsys wifi 顺带取
    // mWifiInfo 的 BSSID/RSSI/信道/速率/MAC 与 mLinkProperties 的 DnsAddresses（三台实测可用）
    public const string WifiSsidCommand =
        "dumpsys wifi | grep -E 'mWifiInfo |DnsAddresses' | head -n 3; true";
    // 仅在设备详情打开或点击立即刷新时读取；dumpsys camera/audio 不进入实时监控循环。
    public const string PeripheralCommand =
        "echo @CAMERA@; dumpsys media.camera; " +
        "echo @AUDIO@; dumpsys audio; " +
        "echo @AUDIO_FLINGER@; dumpsys media.audio_flinger; " +
        "echo @AUDIO_POLICY@; dumpsys media.audio_policy; " +
        "echo @BT@; settings get global bluetooth_on; " +
        "echo @USB@; getprop sys.usb.state; " +
        "echo @ROTATION@; dumpsys input | grep -m1 SurfaceOrientation; true";

    private static readonly Dictionary<string, string> BatteryStatus = new()
    {
        ["1"] = "未知", ["2"] = "充电中", ["3"] = "放电中",
        ["4"] = "未充电", ["5"] = "已充满",
    };

    private static readonly Dictionary<string, string> BatteryHealth = new()
    {
        ["1"] = "未知", ["2"] = "Good", ["3"] = "过热", ["4"] = "损坏",
        ["5"] = "过压", ["6"] = "未知故障", ["7"] = "过冷",
    };

    private static readonly Regex PropPattern =
        new(@"^\[([^\]]*)\]:\s*\[([^\]]*)\]\s*$", RegexOptions.Compiled);
    private static readonly Regex DfRow = new(
        @"^(\S+)\s+(\d+)\s+(\d+)\s+(\d+)\s+(\d+)%\s+(.+)$", RegexOptions.Compiled);
    private static readonly Regex MacPattern =
        new(@"(?:[0-9a-fA-F]{2}:){5}[0-9a-fA-F]{2}", RegexOptions.Compiled);
    private static readonly Regex SsidPattern =
        new(@"SSID:\s*(.+?)(?:,|$)", RegexOptions.Compiled);

    // ---------- 工具 ----------

    private static Dictionary<string, string> Sections(string text, IEnumerable<string> markers)
    {
        var result = markers.ToDictionary(m => m, _ => new List<string>());
        string? current = null;
        foreach (var line in text.Split('\n'))
        {
            var stripped = line.Trim();
            if (result.ContainsKey(stripped)) current = stripped;
            else if (current != null) result[current].Add(line);
        }
        return result.ToDictionary(kv => kv.Key, kv => string.Join("\n", kv.Value));
    }

    private static int? ToInt(string? value)
    {
        value = (value ?? "").Trim();
        if (value.Length == 0 || !int.TryParse(value, out var n)) return null;
        return n;
    }

    private static int? KhzToMhz(string value)
    {
        var n = ToInt(value);
        // 0 kHz 表示该 policy 不在线/未上报，不是"频率为 0"
        if (n == null || n.Value <= 0) return null;
        return (int)Math.Round(n.Value / 1000.0);
    }

    private static int? HzToMhz(string value)
    {
        // devfreq 的 cur_freq/max_freq 单位为 Hz（cpufreq 节点才是 kHz）。
        // 低于 1 MHz 的不是时钟：gpubw/cpubw 这类带宽节点填的是带宽计数（实测
        // cur=0、max=7104），换算成 MHz 恒为 0，会冒充"GPU 频率 0 MHz"。
        var n = ToInt(value);
        if (n == null || n.Value < 1_000_000) return null;
        var mhz = (int)Math.Round(n.Value / 1_000_000.0);
        return mhz > 0 ? mhz : null;
    }

    // ---------- getprop / 静态信息 ----------

    public static Dictionary<string, string> ParseGetprop(string text)
    {
        var props = new Dictionary<string, string>();
        foreach (var line in text.Split('\n'))
        {
            var match = PropPattern.Match(line.Trim());
            if (match.Success) props[match.Groups[1].Value] = match.Groups[2].Value;
        }
        return props;
    }

    public static StaticInfo BuildStaticInfo(Dictionary<string, string> props)
    {
        string Get(params string[] keys)
        {
            foreach (var key in keys)
            {
                props.TryGetValue(key, out var value);
                if (!string.IsNullOrWhiteSpace(value)) return value.Trim();
            }
            return "";
        }

        // 与鸿蒙 param 同一套"什么算占位"判定：ro.bootloader 实测就是字面 unknown，
        // 当成 bootloader 版本显示等于把构建没填的槽位说成设备信息
        string Real(params string[] keys)
        {
            foreach (var key in keys)
            {
                var value = (props.GetValueOrDefault(key) ?? "").Trim();
                if (value.Length > 0 && !HarmonyStaticQuery.IsPlaceholder(value)) return value;
            }
            return "";
        }

        return new StaticInfo
        {
            Manufacturer = Get("ro.product.manufacturer", "ro.product.vendor.manufacturer"),
            Model = Get("ro.product.model", "ro.product.vendor.model"),
            ProductName = Get("ro.product.name"),
            Device = Get("ro.product.device"),
            Brand = Get("ro.product.brand"),
            Board = Get("ro.product.board"),
            Hardware = Get("ro.hardware"),
            BoardPlatform = Get("ro.board.platform"),
            SocModel = Get("ro.soc.model", "ro.board.platform"),
            AndroidVersion = Get("ro.build.version.release"),
            SdkVersion = Get("ro.build.version.sdk"),
            BuildId = Get("ro.build.id"),
            // android.os.Build.DISPLAY 的取值来源就是 ro.build.display.id，
            // 它是"关于手机"里给用户看的那一行，与上面的 BuildId（ro.build.id）不同值
            DisplayVersion = Real("ro.build.display.id", "ro.product.vendor.display.id"),
            Fingerprint = Get("ro.build.fingerprint"),
            Incremental = Get("ro.build.version.incremental"),
            // 固件信息：全在 getprop 一次性输出里，零新增命令
            BuildDate = Real("ro.build.date"),
            BuildUser = Real("ro.build.user"),
            BuildHost = Real("ro.build.host"),
            Bootloader = Real("ro.bootloader"),
            VerifiedBootState = Real("ro.boot.verifiedbootstate"),
            Debuggable = Real("ro.debuggable"),
            AdbSecure = Real("ro.adb.secure"),
            // 首个出厂 API 级别两端同义；Ark 运行时版本与 API 补丁版本是鸿蒙独有概念，
            // Android 没有对等属性 → 那两行在 Android 上整行不显示，不拿别的值凑
            FirstApiVersion = Real("ro.product.first_api_level"),
            Abi = Get("ro.product.cpu.abi"),
            AbiList = Get("ro.product.cpu.abilist"),
            // 概览页的"设备标识(UDID)"此前只有鸿蒙有（bm get --udid），
            // Android 侧 ro.serialno 一直在 getprop 全量输出里却没被取用
            Serial = Get("ro.serialno", "ro.boot.serialno"),
            // 安全补丁与鸿蒙同一套判定：Real 挡占位串（个别设备实测回 "xxxx-xx-xx"，
            // 那是 AOSP 模板残留不是日期），DateOrNothing 再挡一切非 yyyy-MM-dd 的文本
            SecurityPatch = HarmonyStaticQuery.DateOrNothing(Real("ro.build.version.security_patch")),
            BuildType = Get("ro.build.type"),
            Timezone = Get("persist.sys.timezone"),
            Language = Get("persist.sys.locale", "ro.product.locale"),
        };
    }

    public static (string Kernel, double? UptimeSeconds, string DeviceTime, string Selinux)
        ParseStaticMeta(string text)
    {
        var parts = Sections(text, new[] { "@UP@", "@DATE@", "@ENF@" });
        var lines = text.Split('\n');
        var kernel = lines.Length > 0 && !lines[0].StartsWith("echo") ? lines[0].Trim() : "";

        double? uptimeSeconds = null;
        foreach (var line in parts["@UP@"].Split('\n'))
        {
            var stripped = line.Trim();
            if (stripped.Length == 0) continue;
            if (double.TryParse(stripped.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[0],
                    out var up))
                uptimeSeconds = up;
            break;
        }

        var deviceTime = "";
        foreach (var line in parts["@DATE@"].Split('\n'))
        {
            var stripped = line.Trim();
            if (Regex.IsMatch(stripped, @"^\d{4}-\d{2}-\d{2}"))
            {
                deviceTime = stripped;
                break;
            }
        }

        var selinux = "";
        var enf = parts["@ENF@"].Trim();
        if (enf.Length > 0)
            selinux = enf.Split('\n')[0].Trim();

        return (kernel, uptimeSeconds, deviceTime, selinux);
    }

    public static string FormatUptime(double? seconds)
    {
        if (seconds == null) return DisplayText.Unknown;
        var total = (int)seconds.Value;
        var days = total / 86400; var rem = total % 86400;
        var hours = rem / 3600; var minutes = rem % 3600 / 60;
        if (days > 0) return $"{days} 天 {hours} 小时 {minutes} 分钟";
        if (hours > 0) return $"{hours} 小时 {minutes} 分钟";
        return $"{minutes} 分钟";
    }

    public static SystemDetail BuildSystemDetail(StaticInfo static_, (string, double?, string, string) meta)
        => new()
        {
            AndroidVersion = static_.AndroidVersion,
            SdkVersion = static_.SdkVersion,
            BuildId = static_.BuildId,
            DisplayVersion = static_.DisplayVersion,
            Fingerprint = static_.Fingerprint,
            Kernel = meta.Item1,
            Selinux = meta.Item4,
            UptimeText = FormatUptime(meta.Item2),
            Timezone = static_.Timezone,
            Language = static_.Language,
            DeviceTime = meta.Item3,
            SecurityPatch = static_.SecurityPatch,
            BuildType = static_.BuildType,
        };

    public static HardwareDetail BuildHardwareDetail(StaticInfo static_, double? ramMb = null,
        long? storageTotalKb = null)
    {
        var storageGb = storageTotalKb == null
            ? (double?)null
            : Math.Round(storageTotalKb.Value / 1024.0 / 1024.0, 1);
        return new HardwareDetail
        {
            Manufacturer = static_.Manufacturer,
            Model = static_.Model,
            Product = static_.ProductName,
            Device = static_.Device,
            Board = string.IsNullOrEmpty(static_.Board) ? static_.BoardPlatform : static_.Board,
            Hardware = static_.Hardware,
            Soc = static_.SocModel,
            Arch = ArchFromAbi(static_.Abi),
            Abi = string.IsNullOrEmpty(static_.AbiList) ? static_.Abi : static_.AbiList,
            RamMb = ramMb,
            StorageTotalGb = storageGb,
        };
    }

    private static string ArchFromAbi(string abi)
    {
        if (abi.Contains("arm64")) return "arm64";
        if (abi.Contains("armeabi")) return "arm";
        if (abi.Contains("x86_64")) return "x86_64";
        if (abi.Contains("x86")) return "x86";
        return "";
    }

    // ---------- 电池 ----------

    /// <summary>
    /// 只取到 __SCREEN__ 之前：调用方传进来的常常是电池+屏幕合并包，
    /// 屏幕段同样是"键: 值"行，不截段会让后段覆盖前段的同名键。
    /// </summary>
    private static string CutBeforeMarker(string text, params string[] markers)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        var cut = text.Length;
        foreach (var marker in markers)
        {
            var idx = text.IndexOf(marker, StringComparison.Ordinal);
            if (idx >= 0 && idx < cut) cut = idx;
        }
        return text[..cut];
    }

    /// <summary>哨兵值不是读数：0 / -1 / 超量程一律当作没有数据，不换算成 0% 或 0 mV。</summary>
    private static int? PositiveOrNone(int? value) => value is null or <= 0 ? null : value;

    public static BatteryDetail ParseBattery(string text)
    {
        var values = new Dictionary<string, string>();
        foreach (var line in CutBeforeMarker(text, "__SCREEN__").Split('\n'))
        {
            var idx = line.IndexOf(':');
            if (idx < 0) continue;
            values[line.Substring(0, idx).Trim()] = line.Substring(idx + 1).Trim();
        }

        // 两台设备实测：未接电池时 dumpsys 仍回 present: false / level: 0 /
        // voltage: 0 / status: 3（残留的"放电中"）。原样上报会让常供电的开发板
        // 显示"电量 0%、0 mV、放电中"的假数据，并与鸿蒙 power_supply 口径不一致。
        bool? present = null;
        if (values.TryGetValue("present", out var presentRaw))
        {
            presentRaw = presentRaw.Trim().ToLowerInvariant();
            if (presentRaw is "true" or "1") present = true;
            else if (presentRaw is "false" or "0") present = false;
        }

        var levelValue = ToInt(values.GetValueOrDefault("level"));
        var level = present == false ? null
            : levelValue is >= 1 and <= 100 ? levelValue : null;
        // present=false 时电压同样无意义：实测同一块板子先后回过 voltage 0 和 2022，
        // 2022 mV 是 PMIC 对空电池位的浮空读数，报出来比 0 更像"真值"，危害更大。
        var voltage = present == false ? null
            : PositiveOrNone(ToInt(values.GetValueOrDefault("voltage")));
        double? temperature = null;
        var temperatureRaw = ToInt(values.GetValueOrDefault("temperature"));
        // present=false 时连温度都不报：那个 30.0°C 是 AXP2202 电源IC 的 NTC，
        // 挂在"电池温度"标签下就是说谎，真实读数仍留在温度页的 ZoneN (axp2202-battery) 原始行里
        if (present != false && temperatureRaw != null && temperatureRaw.Value != 0)
        {
            var celsius = Math.Round(temperatureRaw.Value / 10.0, 1);
            if (celsius is >= -20 and <= 120) temperature = celsius;
        }

        var statusCode = values.GetValueOrDefault("status", "");
        var healthCode = values.GetValueOrDefault("health", "");

        var plugged = "";
        if (values.TryGetValue("plugged", out var pluggedCode))
            plugged = pluggedCode.Trim() switch
            {
                "0" => "未充电", "1" => "AC", "2" => "USB", "4" => "无线", _ => "",
            };
        if (plugged.Length == 0)
        {
            foreach (var (key, label) in new[] { ("AC powered", "AC"), ("USB powered", "USB"), ("Wireless powered", "无线") })
            {
                if (values.GetValueOrDefault(key, "").ToLowerInvariant() == "true")
                {
                    plugged = label;
                    break;
                }
            }
        }

        return new BatteryDetail
        {
            Present = present,
            Level = level,
            Status = present == false ? "未接电池（present=0）"
                : BatteryStatus.GetValueOrDefault(statusCode, ""),
            Plugged = plugged,
            Health = BatteryHealth.GetValueOrDefault(healthCode, ""),
            VoltageMv = voltage,
            TemperatureC = temperature,
            Technology = values.GetValueOrDefault("technology", ""),
        };
    }

    // ---------- 屏幕 ----------

    public static DisplayDetail ParseDisplay(string text)
    {
        var display = new DisplayDetail();

        var sizeMatch = Regex.Match(text, @"Physical size:\s*(\d+)\s*[xX]\s*(\d+)");
        if (sizeMatch.Success)
        {
            display.Width = int.Parse(sizeMatch.Groups[1].Value);
            display.Height = int.Parse(sizeMatch.Groups[2].Value);
        }
        var densityMatch = Regex.Match(text, @"Physical density:\s*(\d+)");
        if (densityMatch.Success)
            display.DensityDpi = int.Parse(densityMatch.Groups[1].Value);

        // 不同版本两种格式：老版本 "60.0 fps"，Android 15 为 "fps=60.0"
        var fpsMatch = Regex.Match(text, @"fps=(\d+(?:\.\d+)?)");
        if (!fpsMatch.Success)
            fpsMatch = Regex.Match(text, @"(\d+(?:\.\d+)?)\s*fps");
        if (fpsMatch.Success)
            display.RefreshRate = Math.Round(double.Parse(fpsMatch.Groups[1].Value), 1);

        var wake = Regex.Match(text, @"mWakefulness\s*=\s*(\w+)");
        if (wake.Success)
            display.Awake = wake.Groups[1].Value.ToLowerInvariant() is "awake" or "dreaming";

        var lockMatch = Regex.Match(text, @"m(?:Showing|Dreaming)Lockscreen\s*=\s*(true|false)");
        if (lockMatch.Success)
            display.Locked = lockMatch.Groups[1].Value == "true";

        // 亮度是 screen_brightness 的 0–255 索引，不是百分比。
        // 有 @BRIT@ 标记时只在该段取值：旧写法反扫全文找"1–3 位纯数字行"，
        // 一旦该 setting 返回 null 或设备用 0–4095 值域，就会撞上上面别的裸数字行拿到假亮度。
        if (text.Contains("@BRIT@"))
        {
            var brightText = Sections(text, new[] { "@BRIT@", "@BMAX@" })["@BRIT@"].Trim();
            var firstLine = brightText.Split('\n')
                .Select(l => l.Trim()).Where(l => l.Length > 0).FirstOrDefault() ?? "";
            var brightness = ToInt(firstLine);
            if (brightness != null && brightness >= 0) display.Brightness = brightness;

            var maxText = Sections(text, new[] { "@BRIT@", "@BMAX@" })["@BMAX@"].Trim();
            var maxLine = maxText.Split('\n')
                .Select(l => l.Trim()).Where(l => l.Length > 0).FirstOrDefault() ?? "";
            var max = ToInt(maxLine);
            if (max != null && max is > 0 and <= 65535) display.BrightnessMax = max;
        }
        else
        {
            foreach (var line in text.Split('\n').Reverse())
            {
                var stripped = line.Trim();
                if (Regex.IsMatch(stripped, @"^\d{1,3}$"))
                {
                    var brightness = int.Parse(stripped);
                    if (brightness >= 0 && brightness <= 255)
                    {
                        display.Brightness = brightness;
                        break;
                    }
                }
            }
        }
        return display;
    }

    // ---------- 存储 ----------

    /// <summary>
    /// 内存盘/联合挂载这类伪文件系统：容量是 RAM 派生的，不是设备存储，
    /// 混在"分区"列表里会让用户以为多出十几 GB。只按设备名黑名单过滤，
    /// 不用"是否像真实分区"这类判断，避免把 /dev/dm-* 等非常见命名误删。
    /// </summary>
    private static readonly HashSet<string> PseudoFilesystems = new(StringComparer.OrdinalIgnoreCase)
    {
        "tmpfs", "devtmpfs", "overlay", "overlayfs", "none", "rootfs", "ramfs", "aufs",
    };

    public static StorageDetail ParseDf(string text)
    {
        var detail = new StorageDetail();
        foreach (var line in text.Split('\n'))
        {
            var match = DfRow.Match(line.Trim());
            if (!match.Success) continue;
            var filesystem = match.Groups[1].Value;
            if (PseudoFilesystems.Contains(filesystem)) continue;
            var totalKb = long.Parse(match.Groups[2].Value);
            var usedKb = long.Parse(match.Groups[3].Value);
            var availableKb = long.Parse(match.Groups[4].Value);
            var usage = totalKb > 0 ? usedKb * 100.0 / totalKb : 0.0;
            var row = new StorageRow(
                filesystem, totalKb, usedKb, availableKb,
                Math.Min(Math.Round(usage, 1), 100.0), match.Groups[6].Value.Trim());
            detail.Rows.Add(row);
            var mount = row.Mount;
            if (detail.Data == null && mount == "/data")
                detail.Data = row;
            else if (detail.Sdcard == null && (mount == "/sdcard"
                || mount.StartsWith("/storage/emulated") || mount.StartsWith("/media/runtime")))
                detail.Sdcard = row;
        }
        return detail;
    }

    // ---------- 物理盘容量 ----------

    // 只认整盘设备名。dm-* 是映射设备（大小只到分区）、loop/ram/zram 是伪设备，
    // mmcblk0rpmb 这类带后缀的是 eMMC 内部区域，都不算整盘。
    private static readonly Regex PhysicalDiskRegex = new(
        @"^(?:mmcblk\d+|sd[a-z]+|hd[a-z]+|vd[a-z]+|nvme\d+n\d+|ubi\d+)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// 从 <see cref="DiskSizeCommand"/> 的输出取内置存储的物理容量（GB，10^9 字节）。
    /// 取最大的一块物理盘；全部读不到（例如 Enforcing 拒绝访问 /sys/block）返回 null，
    /// 由调用方显示 "--"，不得当成 0 或拿分区容量顶替。
    /// </summary>
    public static double? ParseDiskCapacityGb(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        long bestSectors = 0;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            var split = line.IndexOf(' ');
            if (split <= 0) continue;
            if (!PhysicalDiskRegex.IsMatch(line[..split])) continue;
            if (!long.TryParse(line[(split + 1)..].Trim(), NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out var sectors)) continue;
            if (sectors > bestSectors) bestSectors = sectors;
        }
        return bestSectors > 0 ? bestSectors * 512.0 / 1_000_000_000.0 : null;
    }

    // ---------- CPU 频率 / 降频 / devfreq ----------

    /// <summary>
    /// 从 /proc/cpuinfo 提取每个逻辑核的实现与 part 号。
    /// 用途：鸿蒙没有 /sys cpufreq 节点，但 cpuinfo 里的 CPU part 是可信的，
    /// 因此 CPU 页的"核心架构"能给，而频率相关字段保持不报（不是猜）。
    /// </summary>
    public static List<CpuFreqInfo> ParseCpuInfoParts(string text)
    {
        var result = new List<CpuFreqInfo>();
        int? core = null;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var key = line.Substring(0, colon).Trim().ToLowerInvariant();
            var value = line.Substring(colon + 1).Trim();
            if (key == "processor")
            {
                core = int.TryParse(value, out var id) ? id : null;
                if (core != null)
                    result.Add(new CpuFreqInfo(core.Value, null, null, null, null, "", ""));
            }
            else if (key == "cpu part" && core != null)
            {
                for (var i = 0; i < result.Count; i++)
                    if (result[i].Core == core.Value)
                        result[i] = result[i] with { CpuPart = value };
            }
        }
        result.Sort((a, b) => a.Core.CompareTo(b.Core));
        return result;
    }

    public static List<CpuFreqInfo> ParseCpuFreqs(string text)
    {
        var sections = Sections(text, new[] { "@CPUINFO@", "@CPUFREQ@" });
        var cpuParts = ParseCpuInfoParts(sections["@CPUINFO@"])
            .GroupBy(info => info.Core)
            .ToDictionary(group => group.Key, group => group.First().CpuPart);
        var section = sections["@CPUFREQ@"];
        var freqs = new List<CpuFreqInfo>();
        foreach (var line in section.Split('\n'))
        {
            var parts = line.Trim().Split('|');
            if (parts.Length < 6 || !int.TryParse(parts[0], out var core)) continue;
            var cpuPart = parts.Length > 6 ? parts[6].Trim() : "";
            if (cpuPart.Length == 0) cpuParts.TryGetValue(core, out cpuPart);
            freqs.Add(new CpuFreqInfo(
                core,
                KhzToMhz(parts[1]),
                KhzToMhz(parts[2]),
                KhzToMhz(string.IsNullOrEmpty(parts[3]) ? parts[4] : parts[3]),
                KhzToMhz(parts[4]),
                parts[5].Trim(),
                cpuPart ?? ""));
        }
        freqs.Sort((a, b) => a.Core.CompareTo(b.Core));
        return freqs;
    }

    public static CpuArchitectureInfo DescribeCpuPart(string? cpuPart)
    {
        var part = (cpuPart ?? "").Trim().ToLowerInvariant();
        if (part.StartsWith("0x", StringComparison.Ordinal)) part = part[2..];
        return part switch
        {
            "d03" => new CpuArchitectureInfo(
                "Cortex-A53", "ARMv8-A 早期 64 位核心", "2012",
                "能效型"),
            "d08" => new CpuArchitectureInfo(
                "Cortex-A72", "ARMv8-A 高性能核心", "2015",
                "高性能型"),
            "d09" => new CpuArchitectureInfo(
                "Cortex-A73", "ARMv8-A 新一代高性能核心", "2016",
                "高性能型"),
            "d05" => new CpuArchitectureInfo(
                "Cortex-A55", "ARMv8.2-A 新一代效率核心", "2017",
                "能效型"),
            "800" or "801" => new CpuArchitectureInfo(
                $"Qualcomm 定制核心 (part 0x{part})", "厂商定制代际", "需厂商资料",
                "未知"),
            _ => new CpuArchitectureInfo(
                string.IsNullOrEmpty(cpuPart) ? "未知核心" : $"未知核心 (part {cpuPart})",
                "未知代际", "未知", "未知"),
        };
    }

    // ---------- 摄像头 / 麦克风 / 外设（详情页按需读取） ----------

    public static PeripheralDetail ParsePeripherals(string text)
    {
        // ADB shell output may use CRLF on some devices; normalize it before section regexes.
        text = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var sections = Sections(text, new[]
        {
            "@CAMERA@", "@AUDIO@", "@AUDIO_FLINGER@", "@AUDIO_POLICY@", "@BT@", "@USB@", "@ROTATION@",
        });
        var cameraText = sections["@CAMERA@"];
        var audioText = sections["@AUDIO@"];
        var audioFlingerText = sections["@AUDIO_FLINGER@"];
        var audioPolicyText = sections["@AUDIO_POLICY@"];
        var detail = new PeripheralDetail
        {
            BluetoothState = ParseToggle(sections["@BT@"], "开", "关"),
            UsbState = FirstNonEmpty(sections["@USB@"]),
            DisplayRotation = ParseRotation(sections["@ROTATION@"]),
        };

        var count = Regex.Match(cameraText, @"Number of camera devices:\s*(\d+)");
        if (count.Success) detail.CameraCount = int.Parse(count.Groups[1].Value);

        var ids = Regex.Matches(cameraText, @"Device\s+\d+\s+maps to\s+""([^""]+)""")
            .Select(m => m.Groups[1].Value).Distinct().ToList();
        if (ids.Count == 0)
        {
            ids.AddRange(Regex.Matches(cameraText,
                    @"== Camera HAL device [^\r\n]*/([^/\s]+)\s+(?:\(|static|dumpState)")
                .Select(match => match.Groups[1].Value)
                .Distinct());
        }
        foreach (var id in ids)
        {
            var escapedId = Regex.Escape(id);
            var dynamicMatch = Regex.Match(cameraText,
                $@"== Camera device {escapedId} dynamic info: ==(?<body>.*?)(?=\n== Camera (?:device|Provider|HAL)|\z)",
                RegexOptions.IgnoreCase | RegexOptions.Singleline);
            var staticMatch = Regex.Match(cameraText,
                $@"== Camera HAL device [^\r\n]*/{escapedId}[^\r\n]*static information:[^\r\n]*\n(?<body>.*?)(?=\n== Camera (?:device|Provider|HAL)|\z)",
                RegexOptions.IgnoreCase | RegexOptions.Singleline);
            var dumpStateMatch = Regex.Match(cameraText,
                $@"== Camera HAL device [^\r\n]*/{escapedId}[^\r\n]*dumpState:\s*==(?<body>.*?)(?=\n== Camera (?:device|Provider|HAL)|\z)",
                RegexOptions.IgnoreCase | RegexOptions.Singleline);
            var dynamicBody = dynamicMatch.Groups["body"].Value;
            var block = dynamicBody + "\n" + staticMatch.Groups["body"].Value;
            var currentBody = dynamicBody + "\n" + dumpStateMatch.Groups["body"].Value;
            var facing = Regex.Match(block, @"Facing:\s*(\w+)").Groups[1].Value;
            var orientation = Regex.Match(block, @"Orientation:\s*(\d+)").Groups[1].Value;
            var camera2Sizes = ParseCamera2Sizes(block);
            var previewSizes = ParseCameraSizes(block, "preview-size-values");
            var videoSizes = ParseCameraSizes(block, "video-size-values");
            var maxResolution = ParseMaxCameraSize(block);
            var fpsRanges = ParseCameraFpsRanges(block);
            var maxFps = ParseMaxCameraFps(block);
            if (previewSizes == "--") previewSizes = FormatCameraSizes(camera2Sizes);
            if (videoSizes == "--") videoSizes = FormatCameraSizes(camera2Sizes);
            if (maxResolution == "--") maxResolution = FormatMaxCameraSize(camera2Sizes);
            var camera2Fps = ParseCamera2FpsRanges(block);
            if (fpsRanges == "--") fpsRanges = FormatFpsRanges(camera2Fps);
            if (maxFps == "--" && camera2Fps.Count > 0) maxFps = $"{camera2Fps.Max(range => range.Max):0.#} fps";
            detail.Cameras.Add(new CameraInfo(id, string.IsNullOrEmpty(facing) ? "--" : facing,
                maxResolution, maxFps)
            {
                Orientation = string.IsNullOrEmpty(orientation) ? "--" : orientation + "°",
                PreviewSizes = previewSizes,
                VideoSizes = videoSizes,
                FpsRanges = fpsRanges,
                CurrentResolution = ParseCurrentCameraResolution(currentBody),
                CurrentFps = ParseCurrentCameraFps(currentBody),
            });
            var camera = detail.Cameras[^1];
            if (camera.CurrentResolution == "--")
                camera = camera with { CurrentResolution = ParseActiveCameraStreamResolution(currentBody) };
            if (camera.CurrentFps == "--")
                camera = camera with { CurrentFps = ParseLatestCameraFrameRate(currentBody) };
            detail.Cameras[^1] = camera;
        }

        detail.CameraOwner = ParseCameraOwner(cameraText);
        detail.MicrophoneMuted = ParseMicrophoneMuted(audioText);
        detail.RecordingClients = ParseRecordingClients(audioText);
        detail.AudioMode = ParseAudioMode(audioText);
        // 音量早先就在同一条 dumpsys audio 里，只是没解析——不新增任何 adb 调用
        detail.Volumes = ParseAudioVolumes(audioText);
        var output = ParseAudioThread(audioFlingerText, "Output");
        detail.AudioOutputDevice = output.Device;
        detail.AudioOutputSampleRate = output.SampleRate;
        detail.AudioOutputFormat = output.Format;
        detail.AudioOutputChannels = output.Channels;
        var supportedOutput = ParseAudioCapabilities(audioPolicyText, "output");
        detail.AudioOutputSupportedSampleRates = supportedOutput.SampleRates;
        if (detail.AudioOutputFormat == "--") detail.AudioOutputFormat = supportedOutput.Formats;
        if (detail.AudioOutputChannels == "--") detail.AudioOutputChannels = supportedOutput.Channels;
        var input = ParseAudioThread(audioFlingerText, "Input");
        detail.AudioInputDevice = input.Device;
        detail.AudioInputSampleRate = input.SampleRate;
        detail.AudioInputActiveTrackSampleRate = input.ActiveTrackSampleRate;
        detail.AudioInputActiveTrackClient = input.ActiveTrackClient;
        detail.AudioInputFormat = input.Format;
        detail.AudioInputChannels = input.Channels;
        var supportedInput = ParseAudioCapabilities(audioPolicyText, "input");
        detail.AudioInputSupportedSampleRates = supportedInput.SampleRates;
        if (detail.AudioInputFormat == "--") detail.AudioInputFormat = supportedInput.Formats;
        if (detail.AudioInputChannels == "--") detail.AudioInputChannels = supportedInput.Channels;
        detail.AvailableAudioInputs = ParseAudioDevices(audioPolicyText, "input", "IN");
        detail.AvailableAudioOutputs = ParseAudioDevices(audioPolicyText, "output", "OUT");
        detail.AudioInputDevices = ParseAudioDeviceDetails(audioPolicyText, "input");
        detail.AudioOutputDevices = ParseAudioDeviceDetails(audioPolicyText, "output");
        return detail;
    }

    private static string ParseCameraSizes(string text, string key)
    {
        var line = Regex.Match(text, $@"{Regex.Escape(key)}:\s*([^\r\n]+)", RegexOptions.IgnoreCase);
        if (!line.Success) return "--";
        var sizes = Regex.Matches(line.Groups[1].Value, @"(\d{2,5})x(\d{2,5})")
            .Select(match => $"{match.Groups[1].Value} × {match.Groups[2].Value}")
            .Distinct();
        var value = string.Join(", ", sizes);
        return value.Length == 0 ? "--" : value;
    }

    private static string ParseMaxCameraSize(string text)
    {
        var line = Regex.Match(text, @"picture-size-values:\s*([^\r\n]+)", RegexOptions.IgnoreCase);
        if (!line.Success) return "--";
        var size = Regex.Matches(line.Groups[1].Value, @"(\d{2,5})x(\d{2,5})")
            .Select(match => (Width: int.Parse(match.Groups[1].Value), Height: int.Parse(match.Groups[2].Value)))
            .OrderByDescending(item => item.Width * item.Height)
            .FirstOrDefault();
        return size == default ? "--" : $"{size.Width} × {size.Height}";
    }

    private static string ParseMaxCameraFps(string text)
    {
        var line = Regex.Match(text, @"preview-fps-range-values:\s*([^\r\n]+)", RegexOptions.IgnoreCase);
        if (!line.Success) return "--";
        var values = Regex.Matches(line.Groups[1].Value, @"\(\d+\s*,\s*(\d+)\)")
            .Select(match => int.Parse(match.Groups[1].Value) / 1000.0)
            .ToList();
        return values.Count == 0 ? "--" : $"{values.Max():0.#} fps";
    }

    private static string ParseCurrentCameraResolution(string dynamicText)
    {
        if (string.IsNullOrWhiteSpace(dynamicText)) return "--";
        var match = Regex.Match(dynamicText,
            @"(?:current|active|configured|stream)[^\r\n]*?(\d{3,5})\s*[x×]\s*(\d{3,5})",
            RegexOptions.IgnoreCase);
        return match.Success ? $"{match.Groups[1].Value} × {match.Groups[2].Value}" : "--";
    }

    private static string ParseCurrentCameraFps(string dynamicText)
    {
        if (string.IsNullOrWhiteSpace(dynamicText)) return "--";
        var match = Regex.Match(dynamicText,
            @"(?:current|active|configured|stream)[^\r\n]*?(?:(?:fps|frame\s*rate|frameRate)\s*[:=]?\s*(?<after>\d+(?:\.\d+)?)|@\s*(?<before>\d+(?:\.\d+)?)\s*fps\b)",
            RegexOptions.IgnoreCase);
        if (!match.Success) return "--";
        var value = match.Groups["after"].Success
            ? match.Groups["after"].Value
            : match.Groups["before"].Value;
        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var fps)
            ? $"{fps:0.#} fps"
            : $"{value} fps";
    }

    private static string ParseActiveCameraStreamResolution(string text)
    {
        if (string.IsNullOrWhiteSpace(text)
            || !Regex.IsMatch(text, @"Device status:\s*ACTIVE", RegexOptions.IgnoreCase))
            return "--";
        foreach (Match stream in Regex.Matches(text,
                     @"Stream\[\d+\]:\s*Output(?<body>.*?)(?=\n\s*Stream\[|\z)",
                     RegexOptions.IgnoreCase | RegexOptions.Singleline))
        {
            if (!Regex.IsMatch(stream.Groups["body"].Value, @"State:\s*[1-9]\d*")) continue;
            var dims = Regex.Match(stream.Groups["body"].Value, @"Dims:\s*(\d{3,5})\s*x\s*(\d{3,5})",
                RegexOptions.IgnoreCase);
            if (dims.Success) return $"{dims.Groups[1].Value} × {dims.Groups[2].Value}";
        }
        return "--";
    }

    private static string ParseLatestCameraFrameRate(string text)
    {
        var latestFrame = Regex.Match(text,
            @"Latest received frame:.*?android\.sensor\.frameDuration[^\r\n]*\n\s*\[(\d+)\s*\]",
            RegexOptions.IgnoreCase | RegexOptions.Singleline);
        if (!latestFrame.Success
            || !long.TryParse(latestFrame.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var durationNs)
            || durationNs <= 0)
            return "--";

        // This is an estimate from the latest sensor frame metadata, not the requested AE FPS range.
        var fps = 1_000_000_000.0 / durationNs;
        return fps > 0 && fps <= 240 ? $"{fps:0.#} fps" : "--";
    }

    // A metadata array body ends at the next key line. That key is not necessarily an
    // "android.*" one: vendor tags (com.aw.availableIsoValue, org.codeaurora.*, com.mediatek.*)
    // use the same "<dotted.name> (id): int32[N]" layout, so stopping only at android.* lets the
    // following vendor array be read as part of this one.
    private const string NextCamera2Key = @"(?=\n\s*[A-Za-z][A-Za-z0-9_]*(?:\.[A-Za-z0-9_]+)+\s|\z)";

    private static List<(int Width, int Height)> ParseCamera2Sizes(string text)
    {
        var section = Regex.Match(text,
            @"android\.scaler\.availableStreamConfigurations[^\r\n]*\n(?<body>.*?)" + NextCamera2Key,
            RegexOptions.IgnoreCase | RegexOptions.Singleline);
        if (!section.Success) return new List<(int Width, int Height)>();
        return Regex.Matches(section.Groups["body"].Value,
                @"\[\s*-?\d+\s+(\d+)\s+(\d+)\s+OUTPUT\s*\]", RegexOptions.IgnoreCase)
            .Select(match => (int.Parse(match.Groups[1].Value), int.Parse(match.Groups[2].Value)))
            .Distinct()
            .ToList();
    }

    private static List<(double Min, double Max)> ParseCamera2FpsRanges(string text)
    {
        var section = Regex.Match(text,
            @"android\.control\.aeAvailableTargetFpsRanges\b(?<header>[^\r\n]*)\n(?<body>.*?)" + NextCamera2Key,
            RegexOptions.IgnoreCase | RegexOptions.Singleline);
        var result = new List<(double Min, double Max)>();
        if (!section.Success) return result;
        var numbers = Regex.Matches(section.Groups["body"].Value, @"\d+")
            .Select(match => double.Parse(match.Value, CultureInfo.InvariantCulture))
            .ToList();
        // The header declares the element count ("int32[4]"), which is the only bound that cannot
        // be polluted by whatever key follows; the values are a flat pair sequence that merely
        // gets line-wrapped, so pair them across rows rather than restarting per row.
        var declared = Regex.Match(section.Groups["header"].Value, @"\bint\d+\[(\d+)\]");
        if (declared.Success)
            numbers = numbers.Take(int.Parse(declared.Groups[1].Value)).ToList();
        for (var i = 0; i + 1 < numbers.Count; i += 2)
            result.Add((numbers[i], numbers[i + 1]));
        return result.Distinct().ToList();
    }

    private static string FormatCameraSizes(List<(int Width, int Height)> sizes)
        => sizes.Count == 0 ? "--" : string.Join(", ", sizes.Select(size => $"{size.Width} × {size.Height}"));

    private static string FormatMaxCameraSize(List<(int Width, int Height)> sizes)
    {
        var size = sizes.OrderByDescending(item => item.Width * item.Height).FirstOrDefault();
        return size == default ? "--" : $"{size.Width} × {size.Height}";
    }

    private static string FormatFpsRanges(List<(double Min, double Max)> ranges)
        => ranges.Count == 0 ? "--" : string.Join(", ", ranges.Select(range =>
            Math.Abs(range.Min - range.Max) < 0.01
                ? $"{range.Max:0.#} fps"
                : $"{range.Min:0.#}-{range.Max:0.#} fps"));

    private static string ParseCameraFpsRanges(string text)
    {
        var line = Regex.Match(text, @"preview-fps-range-values:\s*([^\r\n]+)", RegexOptions.IgnoreCase);
        if (!line.Success) return "--";
        var ranges = Regex.Matches(line.Groups[1].Value, @"\((\d+)\s*,\s*(\d+)\)")
            .Select(match =>
            {
                var min = int.Parse(match.Groups[1].Value) / 1000.0;
                var max = int.Parse(match.Groups[2].Value) / 1000.0;
                return Math.Abs(min - max) < 0.01 ? $"{max:0.#} fps" : $"{min:0.#}-{max:0.#} fps";
            })
            .Distinct();
        var value = string.Join(", ", ranges);
        return value.Length == 0 ? "--" : value;
    }

    private static string FirstNonEmpty(string text)
        => text.Split('\n').Select(line => line.Trim()).FirstOrDefault(line => line.Length > 0) ?? "";

    private static string ParseToggle(string text, string enabled, string disabled)
        => FirstNonEmpty(text) switch { "1" or "true" => enabled, "0" or "false" => disabled, _ => "--" };

    private static string ParseRotation(string text)
    {
        var match = Regex.Match(text, @"SurfaceOrientation:\s*(\d+)");
        return match.Success ? match.Groups[1].Value switch
        {
            "0" => "0°", "1" => "90°", "2" => "180°", "3" => "270°", _ => "--",
        } : "--";
    }

    /// <summary>离线探针专用：拿现场 dumpsys 原文直接跑这几个解析，验证形状是否接住（不参与运行时路径）。</summary>
    public static void ParsePeripheralsForProbe(PeripheralDetail target, string audioText, string cameraText)
    {
        target.CameraOwner = ParseCameraOwner(cameraText);
        target.MicrophoneMuted = ParseMicrophoneMuted(audioText);
        target.RecordingClients = ParseRecordingClients(audioText);
        target.AudioMode = ParseAudioMode(audioText);
    }

    private static string ParseCameraOwner(string text)
    {
        var match = Regex.Match(text, @"Active Camera Clients:\s*\n(?<clients>.*?)(?:\n\s*Allowed user IDs:|\n\s*==)", RegexOptions.Singleline);
        if (match.Success)
        {
            var clients = match.Groups["clients"].Value.Trim();
            if (clients is "[]" or "") return "未占用";
            var packages = Regex.Matches(clients,
                    @"\b(?:package(?:\s*Name)?\s*[=:]\s*(?<package>[\w.]+)|package\s+(?!Name\b)(?<package>[\w.]+))",
                    RegexOptions.IgnoreCase)
                .Select(m => m.Groups["package"].Value).Distinct().ToList();
            if (packages.Count > 0) return string.Join(", ", packages);
        }
        // Android 7.1.2 这一段不以 Allowed user IDs/== 收尾，后面紧跟的是
        // "Prior client events"，上面的整段匹配会直接失败 → 逐行扫元组，
        // 顺带把 Camera ID 一起报出来（占用的是哪颗镜头，界面上原先看不到）
        var lines = text.Split('\n');
        var start = Array.FindIndex(lines, l => l.Trim()
            .StartsWith("Active Camera Clients", StringComparison.OrdinalIgnoreCase));
        if (start < 0) return "--";
        var owners = new List<string>();
        var cameraIds = new List<string>();
        for (var i = start + 1; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length > 0 && !line.StartsWith("(", StringComparison.Ordinal)
                && line.EndsWith(":", StringComparison.Ordinal)) break;   // 下一段开始
            var pkg = Regex.Match(line, @"(?:Client\s+)?Package\s*Name\s*[=:]\s*(?<p>[\w.]+)", RegexOptions.IgnoreCase);
            if (pkg.Success) owners.Add(pkg.Groups["p"].Value);
            var id = Regex.Match(line, @"Camera ID:\s*(?<id>\d+)", RegexOptions.IgnoreCase);
            if (id.Success) cameraIds.Add(id.Groups["id"].Value);
        }
        if (owners.Count == 0 && cameraIds.Count == 0) return "未占用";
        var who = owners.Count > 0 ? string.Join(", ", owners) : "已占用（未识别应用）";
        return cameraIds.Count > 0 ? $"{who}（占用摄像头 {string.Join("、", cameraIds)}）" : who;
    }

    private static string ParseMicrophoneMuted(string text)
    {
        var match = Regex.Match(text, @"(?:microphone[^\n]*(?:mute|muted)|(?:mute|muted)[^\n]*microphone)\s*[:=]\s*(true|false)", RegexOptions.IgnoreCase);
        if (match.Success)
            return match.Groups[1].Value.Equals("true", StringComparison.OrdinalIgnoreCase) ? "已静音" : "未静音";
        // Android 15 打的是四个来源各自一个布尔：
        //   mic mute FromSwitch=false FromRestrictions=false FromApi=false from system=false
        // 任一为 true 才是静音；整行都没有才算取不到（Android 7.1.2 就没有这一行）
        var line = Regex.Match(text, @"^[ \t]*mic\s+mute\b(?<rest>[^\n]*)$",
            RegexOptions.IgnoreCase | RegexOptions.Multiline);
        if (!line.Success) return "--";
        var flags = Regex.Matches(line.Groups["rest"].Value, @"(?<name>\w+)\s*=\s*(?<val>true|false)", RegexOptions.IgnoreCase);
        if (flags.Count == 0) return "--";
        var on = flags.Cast<System.Text.RegularExpressions.Match>()
            .Any(m => m.Groups["val"].Value.Equals("true", StringComparison.OrdinalIgnoreCase));
        var from = flags.Cast<System.Text.RegularExpressions.Match>()
            .Where(m => m.Groups["val"].Value.Equals("true", StringComparison.OrdinalIgnoreCase))
            .Select(m => m.Groups["name"].Value);
        return on ? $"已静音（{string.Join("、", from)}）" : "未静音";
    }

    private static string ParseRecordingClients(string text)
    {
        var match = Regex.Match(text, @"(?:Audio )?Recording clients:\s*\n(?<clients>.*?)(?:\n\s*\n|\n\S[^\n]*:)", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        if (!match.Success) return "--";
        var clients = match.Groups["clients"].Value;
        var packages = Regex.Matches(clients, @"\b(?:[a-zA-Z_]\w*\.)+[a-zA-Z_]\w*\b")
            .Select(m => m.Value).Distinct().ToList();
        return packages.Count > 0 ? string.Join(", ", packages) : "未发现录音客户端";
    }

    private static string ParseAudioMode(string text)
    {
        var match = Regex.Match(text, @"Actual mode\s*=\s*([^\s]+)", RegexOptions.IgnoreCase);
        if (!match.Success)
            match = Regex.Match(text, @"mode \(internal\)\s*=\s*([^\s]+)", RegexOptions.IgnoreCase);
        return match.Success ? match.Groups[1].Value.Trim() : "--";
    }

    // ---------- 音量（dumpsys audio 的 Stream volumes 段） ----------

    private static readonly Regex StreamHeader = new(@"^-\s*(STREAM_[A-Z0-9_]+)", RegexOptions.Compiled);
    private static readonly Regex CurrentPair = new(
        @"([0-9A-Fa-f]+)\s*\(([^)]+)\)\s*:\s*(-?\d+)", RegexOptions.Compiled);

    /// <summary>音量流显示名：名称取自 STREAM_* 语义，认不出的直接回显原 token，不猜中文名。</summary>
    private static readonly Dictionary<string, string> VolumeStreamNames = new()
    {
        ["STREAM_VOICE_CALL"] = "通话",
        ["STREAM_SYSTEM"] = "系统",
        ["STREAM_RING"] = "铃声",
        ["STREAM_MUSIC"] = "媒体",
        ["STREAM_ALARM"] = "闹钟",
        ["STREAM_NOTIFICATION"] = "通知",
        ["STREAM_BLUETOOTH_SCO"] = "蓝牙 SCO",
        ["STREAM_SYSTEM_ENFORCED"] = "强制提示音",
        ["STREAM_DTMF"] = "拨号按键音",
        ["STREAM_TTS"] = "语音播报",
        ["STREAM_ACCESSIBILITY"] = "无障碍",
        ["STREAM_ASSISTANT"] = "语音助手",
        // 鸿蒙 AudioPolicyService 独有的几路（Android 的 dumpsys audio 里没有同名流）
        ["STREAM_VOICE_COMMUNICATION"] = "网络语音通话",
        ["STREAM_CAMCORDER"] = "摄像收音",
        ["STREAM_WAKEUP"] = "语音唤醒",
        ["STREAM_ULTRASONIC"] = "超声波",
        ["STREAM_VOICE_ASSISTANT"] = "语音助手",
    };

    /// <summary>音量页默认展示的路数（其余点"展开全部"才给）。</summary>
    public static readonly string[] DefaultVolumeStreams =
    {
        "STREAM_MUSIC", "STREAM_VOICE_CALL", "STREAM_RING",
        "STREAM_NOTIFICATION", "STREAM_ALARM", "STREAM_SYSTEM",
    };

    public static string VolumeStreamDisplayName(string stream)
        => VolumeStreamNames.GetValueOrDefault(stream, stream);

    /// <summary>
    /// 解析 "Stream volumes (device: index)" 段。当前档按 Devices 那行的实际输出设备取，
    /// 不用 (default) 档代填：实测通话 (default): 4 而 speaker: 1，代填会把设备
    /// 没用过的档位显示成当前音量。段后的 "Volume Groups" 是卷组，档位归属不同，不能混进来。
    /// </summary>
    public static List<VolumeInfo> ParseAudioVolumes(string text)
    {
        var rows = new List<VolumeInfo>();
        if (string.IsNullOrEmpty(text)) return rows;

        var stream = "";
        var lines = new List<string>();
        var inSection = false;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (!inSection)
            {
                if (line.StartsWith("Stream volumes (device: index", StringComparison.Ordinal))
                    inSection = true;
                continue;
            }
            if (line.StartsWith("Volume Groups", StringComparison.Ordinal)
                || line.StartsWith("- mute affected streams", StringComparison.Ordinal)
                || line.StartsWith("- user mutable streams", StringComparison.Ordinal))
                break;
            var head = StreamHeader.Match(line);
            if (head.Success)
            {
                AddVolumeRow(rows, stream, lines);
                stream = head.Groups[1].Value;
                lines = new List<string>();
                continue;
            }
            if (stream.Length > 0) lines.Add(line);
        }
        AddVolumeRow(rows, stream, lines);
        return rows;
    }

    private static void AddVolumeRow(List<VolumeInfo> rows, string stream, List<string> lines)
    {
        if (stream.Length == 0) return;

        bool? muted = null;
        int? min = null, max = null, reported = null;
        var currentRaw = "";
        var deviceRaw = "";
        foreach (var line in lines)
        {
            // 只认行首的 Muted:：紧跟着的 "Muted Internally:" 是系统内部静音，不是用户可见的静音态
            if (muted == null && Regex.IsMatch(line, @"^Muted:\s*(true|false)$", RegexOptions.IgnoreCase))
                muted = line.EndsWith("true", StringComparison.OrdinalIgnoreCase);
            else if (min == null && line.StartsWith("Min:", StringComparison.Ordinal))
                min = ToInt(line["Min:".Length..]);
            else if (max == null && line.StartsWith("Max:", StringComparison.Ordinal))
                max = ToInt(line["Max:".Length..]);
            else if (reported == null && line.StartsWith("streamVolume:", StringComparison.Ordinal))
                reported = ToInt(line["streamVolume:".Length..]);
            else if (currentRaw.Length == 0 && line.StartsWith("Current:", StringComparison.Ordinal))
                currentRaw = line["Current:".Length..].Trim();
            else if (deviceRaw.Length == 0 && line.StartsWith("Devices:", StringComparison.Ordinal))
                deviceRaw = line["Devices:".Length..].Trim();
        }

        var device = Regex.Replace(deviceRaw.Split(',')[0].Trim(), @"\s*\([0-9A-Fa-f]+\)\s*$", "");
        int? current = null;
        if (device.Length > 0)
        {
            foreach (Match pair in CurrentPair.Matches(currentRaw))
            {
                if (!pair.Groups[2].Value.Trim().Equals(device, StringComparison.OrdinalIgnoreCase)) continue;
                current = ToInt(pair.Groups[3].Value);
                break;
            }
        }
        current ??= reported;
        // 负档位在 Android 里表示"该档不存在"，不是音量值
        if (current is < 0) current = null;
        if (max is <= 0) max = null;

        rows.Add(new VolumeInfo(stream, VolumeStreamDisplayName(stream), current,
            min is >= 0 ? min : null, max, muted, device));
    }

    private static (string SampleRate, string Format, string Channels, string Device,
        string ActiveTrackSampleRate, string ActiveTrackClient) ParseAudioThread(
        string text, string direction)
    {
        var matches = Regex.Matches(text,
            $@"(?:^|\n)\s*{direction} thread\b(?<body>.*?)(?=\n\s*(?:Output|Input|Duplicating) thread\b|\z)",
            RegexOptions.IgnoreCase | RegexOptions.Singleline);
        foreach (Match match in matches)
        {
            var body = match.Groups["body"].Value;
            if (string.Equals(direction, "Input", StringComparison.OrdinalIgnoreCase)
                && Regex.IsMatch(body, @"(?:^|\n)\s*Standby:\s*(?:yes|true)\b", RegexOptions.IgnoreCase))
                continue;
            var sampleRate = Regex.Match(body, @"Sample rate:\s*(\d+\s*Hz)", RegexOptions.IgnoreCase);
            var format = Regex.Match(body, @"HAL format:.*?\((AUDIO_FORMAT_[^)]+)\)", RegexOptions.IgnoreCase);
            var channels = Regex.Match(body, @"Channel mask:.*?\(([^)]+)\)", RegexOptions.IgnoreCase);
            // 方向必须锁死：AudioFlinger 每个线程块里 Output device 与 Input device 两行同时存在，
            // 早先写成 (?:Output|Input) devices? 会让"查输入设备"先撞上排在前面的 Output device，
            // 于是通话中"当前输入设备"被显示成 扬声器（AUDIO_DEVICE_OUT_SPEAKER）
            var deviceKey = string.Equals(direction, "Input", StringComparison.OrdinalIgnoreCase) ? "Input" : "Output";
            var device = Regex.Match(body, $@"{deviceKey} devices?:\s*[^(\r\n]*\((AUDIO_DEVICE_[^)]+)\)", RegexOptions.IgnoreCase);
            if (!device.Success)
            {
                // 设备明确回 0 (NONE) / 0 (AUDIO_DEVICE_NONE) = 当前这一侧没有设备，
                // 与"没读到"（--）是两件事，不能混成一个符号
                var none = Regex.Match(body, $@"{deviceKey} devices?:\s*0\s*\((?:AUDIO_)?DEVICE?_?NONE\)", RegexOptions.IgnoreCase);
                if (none.Success) return (
                    sampleRate.Success ? sampleRate.Groups[1].Value : "--",
                    format.Success ? format.Groups[1].Value : "--",
                    channels.Success ? channels.Groups[1].Value : "--",
                    "无（NONE）", "--", "--");
            }
            if (!sampleRate.Success && !format.Success && !channels.Success && !device.Success) continue;
            var activeTrackSampleRate = "--";
            var activeTrackClient = "--";
            if (string.Equals(direction, "Input", StringComparison.OrdinalIgnoreCase))
            {
                var trackHeader = Regex.Match(body,
                    @"(?m)^\s*Active\s+Id\s+Client\s+Session\s+Port\s+Id\s+S\s+Flags\s+Format\s+Chn\s+mask\s+SRate\s+Source\b");
                if (trackHeader.Success)
                {
                    var trackBody = body[(trackHeader.Index + trackHeader.Length)..];
                    var activeTrack = Regex.Match(trackBody,
                        @"(?m)^\s*yes\s+\S+\s+(\d+)\s+\S+\s+\S+\s+\S+\s+\S+\s+\S+\s+\S+\s+(\d+)\s+\S+\b");
                    if (activeTrack.Success)
                    {
                        activeTrackClient = $"PID {activeTrack.Groups[1].Value}";
                        activeTrackSampleRate = $"{activeTrack.Groups[2].Value} Hz";
                    }
                }
            }
            return (
                sampleRate.Success ? sampleRate.Groups[1].Value : "--",
                format.Success ? format.Groups[1].Value : "--",
                channels.Success ? channels.Groups[1].Value : "--",
                device.Success ? device.Groups[1].Value : "--",
                activeTrackSampleRate,
                activeTrackClient);
        }
        return ("--", "--", "--", "--", "--", "--");
    }

    private static string ParseAudioDevices(string text, string direction, string tokenDirection)
    {
        var section = ParseAudioDeviceSection(text, direction);
        var devices = Regex.Matches(section, $@"AUDIO_DEVICE_{tokenDirection}_[A-Z0-9_|]+")
            .SelectMany(match => match.Value.Split('|'))
            .Distinct();
        var value = string.Join(", ", devices);
        return value.Length == 0 ? "--" : value;
    }

    private static List<AudioDeviceDetail> ParseAudioDeviceDetails(string text, string direction)
    {
        var section = ParseAudioDeviceSection(text, direction);
        if (section.Length == 0) return new List<AudioDeviceDetail>();

        var blocks = new List<string>();
        var current = new List<string>();
        foreach (var rawLine in section.Split('\n'))
        {
            var line = rawLine.Trim();
            var startsDevice = Regex.IsMatch(line, @"^Device\s+\d+:$", RegexOptions.IgnoreCase)
                || Regex.IsMatch(line, @"^\d+\.\s+(?:Port ID:|"")", RegexOptions.IgnoreCase);
            if (startsDevice && current.Count > 0)
            {
                blocks.Add(string.Join("\n", current));
                current.Clear();
            }
            current.Add(line);
        }
        if (current.Count > 0) blocks.Add(string.Join("\n", current));

        var devices = new List<AudioDeviceDetail>();
        foreach (var block in blocks)
        {
            var typeMatch = Regex.Match(block, @"AUDIO_DEVICE_(?:IN|OUT)_[A-Z0-9_]+", RegexOptions.IgnoreCase);
            if (!typeMatch.Success) continue;
            var type = typeMatch.Value.ToUpperInvariant();
            var id = FirstGroup(block, @"(?:^|\n)-\s*id:\s*(\d+)", @"Port ID:\s*(\d+)");
            var name = FirstGroup(block, @"(?:^|\n)-\s*name:\s*([^\r\n]+)",
                @"(?:^|\n)-\s*tag name:\s*([^\r\n]+)", @"""([^""]+)""");
            var address = FirstGroup(block, @"(?:^|\n)-\s*address:\s*([^\r\n]+)", @"@:\s*([^}\r\n]*)");
            var rates = Regex.Matches(block, @"sampling rates:\s*([0-9,\s]+)", RegexOptions.IgnoreCase)
                .SelectMany(match => Regex.Matches(match.Groups[1].Value, @"\d+").Select(value => int.Parse(value.Value)))
                .Distinct().OrderBy(value => value).ToList();
            var formats = Regex.Matches(block, @"AUDIO_FORMAT_[A-Z0-9_]+", RegexOptions.IgnoreCase)
                .Select(match => match.Value.ToUpperInvariant())
                .Where(value => value != "AUDIO_FORMAT_DEFAULT")
                .Distinct().ToList();
            var channels = Regex.Matches(block, @"channel masks:\s*([^\r\n]+)", RegexOptions.IgnoreCase)
                .SelectMany(match => Regex.Matches(match.Groups[1].Value, @"0x[0-9a-fA-F]+").Select(value => value.Value))
                .Distinct().ToList();
            devices.Add(new AudioDeviceDetail
            {
                Id = ValueOrDash(id),
                Name = ValueOrDash(name),
                Type = type,
                TypeName = AudioDeviceTypeName(type),
                Address = ValueOrDash(address.Trim().TrimEnd(';')),
                SampleRates = rates.Count == 0 ? "--" : string.Join(", ", rates) + " Hz",
                Formats = formats.Count == 0 ? "--" : string.Join(", ", formats),
                Channels = channels.Count == 0 ? "--" : string.Join(", ", channels),
            });
        }
        return devices;
    }

    private static string FirstGroup(string text, params string[] patterns)
    {
        foreach (var pattern in patterns)
        {
            var match = Regex.Match(text, pattern, RegexOptions.IgnoreCase);
            if (match.Success) return match.Groups[1].Value.Trim();
        }
        return "";
    }

    private static string AudioDeviceTypeName(string type) => type switch
    {
        "AUDIO_DEVICE_IN_BUILTIN_MIC" => "内置麦克风",
        "AUDIO_DEVICE_IN_BACK_MIC" => "后置麦克风",
        "AUDIO_DEVICE_IN_WIRED_HEADSET" => "有线耳机麦克风",
        "AUDIO_DEVICE_IN_BLUETOOTH_SCO_HEADSET" => "蓝牙 SCO 麦克风",
        "AUDIO_DEVICE_IN_BLE_HEADSET" => "BLE 蓝牙麦克风",
        "AUDIO_DEVICE_IN_USB_DEVICE" => "USB 音频输入设备",
        "AUDIO_DEVICE_IN_USB_HEADSET" => "USB 耳机麦克风",
        "AUDIO_DEVICE_IN_AUX_DIGITAL" => "辅助数字音频输入",
        "AUDIO_DEVICE_IN_REMOTE_SUBMIX" => "远程混音输入",
        "AUDIO_DEVICE_IN_HDMI" => "HDMI 音频输入",
        "AUDIO_DEVICE_OUT_SPEAKER" => "扬声器",
        "AUDIO_DEVICE_OUT_WIRED_HEADSET" => "有线耳机",
        "AUDIO_DEVICE_OUT_WIRED_HEADPHONE" => "有线耳机输出",
        "AUDIO_DEVICE_OUT_BLUETOOTH_SCO" => "蓝牙 SCO 输出",
        "AUDIO_DEVICE_OUT_BLUETOOTH_A2DP" => "蓝牙 A2DP 输出",
        "AUDIO_DEVICE_OUT_BLE_HEADSET" => "BLE 蓝牙耳机",
        "AUDIO_DEVICE_OUT_USB_DEVICE" => "USB 音频输出设备",
        "AUDIO_DEVICE_OUT_USB_HEADSET" => "USB 耳机输出",
        "AUDIO_DEVICE_OUT_HDMI" => "HDMI 音频输出",
        "AUDIO_DEVICE_NONE" => "无活动音频设备",
        _ => type.StartsWith("AUDIO_DEVICE_IN_", StringComparison.Ordinal) ? "其他音频输入设备" : "其他音频输出设备",
    };

    private static string ValueOrDash(string value) => string.IsNullOrWhiteSpace(value) ? "--" : value;

    private static (string SampleRates, string Formats, string Channels) ParseAudioCapabilities(
        string text, string direction)
    {
        var section = ParseAudioDeviceSection(text, direction);
        if (section.Length == 0) return ("--", "--", "--");

        var rates = Regex.Matches(section, @"sampling rates:\s*([0-9,\s]+)", RegexOptions.IgnoreCase)
            .SelectMany(match => Regex.Matches(match.Groups[1].Value, @"\d+").Select(value => int.Parse(value.Value)))
            .Distinct()
            .OrderBy(value => value)
            .ToList();
        var formats = Regex.Matches(section, @"AUDIO_FORMAT_[A-Z0-9_]+")
            .Select(match => match.Value)
            .Where(value => value != "AUDIO_FORMAT_DEFAULT")
            .Distinct()
            .ToList();
        var channels = Regex.Matches(section, @"channel masks:\s*([^\r\n]+)", RegexOptions.IgnoreCase)
            .SelectMany(match => Regex.Matches(match.Groups[1].Value, @"0x[0-9a-fA-F]+").Select(value => value.Value))
            .Distinct()
            .ToList();
        return (
            rates.Count == 0 ? "--" : string.Join(", ", rates) + " Hz (支持)",
            formats.Count == 0 ? "--" : string.Join(", ", formats) + " (支持)",
            channels.Count == 0 ? "--" : string.Join(", ", channels) + " (支持)");
    }

    private static string ParseAudioDeviceSection(string text, string direction)
    {
        var lines = text.Split('\n');
        var start = Array.FindIndex(lines,
            line => line.Contains($"Available {direction} devices", StringComparison.OrdinalIgnoreCase));
        if (start < 0) return "";
        var section = new List<string>();
        for (var i = start + 1; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Contains("Available input devices", StringComparison.OrdinalIgnoreCase)
                || line.Contains("Available output devices", StringComparison.OrdinalIgnoreCase)
                || line.StartsWith("HW Modules", StringComparison.OrdinalIgnoreCase)
                || line.StartsWith("Hardware modules", StringComparison.OrdinalIgnoreCase)
                || line.StartsWith("Audio Patches", StringComparison.OrdinalIgnoreCase))
                break;
            section.Add(line);
        }
        return string.Join("\n", section);
    }

    public static List<AppMemInfo> ParseTopApps(string text)
    {
        var apps = new List<AppMemInfo>();
        var inPssByProcess = false;
        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.Trim();
            if (!inPssByProcess)
            {
                if (line.Equals("Total PSS by process:", StringComparison.OrdinalIgnoreCase))
                    inPssByProcess = true;
                continue;
            }
            if (line.Length == 0 || line.StartsWith("Total PSS by ", StringComparison.OrdinalIgnoreCase)) break;
            var match = Regex.Match(line, @"^([\d,.]+)\s*K:\s+(.+?)\s+\(pid\s+\d+");
            if (!match.Success) continue;
            if (!double.TryParse(match.Groups[1].Value.Replace(",", ""), NumberStyles.Float,
                    CultureInfo.InvariantCulture, out var pssKb)) continue;
            apps.Add(new AppMemInfo(match.Groups[2].Value.Trim(), Math.Round(pssKb / 1024.0, 1)));
        }
        return apps.OrderByDescending(app => app.PssMb).Take(10).ToList();
    }

    public static List<AppCpuInfo> ParseTopCpu(string text)
    {
        var cleanText = Regex.Replace(text, @"\x1B\[[0-?]*[ -/]*[@-~]", "");
        var header = FindTopCpuHeader(cleanText);
        if (header == null) return new List<AppCpuInfo>();
        var processes = new List<AppCpuInfo>();
        foreach (var rawLine in cleanText.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0) continue;
            var parts = Regex.Split(line, @"\s+");
            if (parts.Length <= Math.Max(header.PidIndex, Math.Max(header.CpuIndex, header.NameIndex))
                || !int.TryParse(parts[header.PidIndex], NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out var processId)) continue;

            var cpuText = parts[header.CpuIndex].TrimEnd('%');
            if (!double.TryParse(cpuText, NumberStyles.Float, CultureInfo.InvariantCulture, out var cpu)) continue;

            var name = string.Join(" ", parts.Skip(header.NameIndex)).Trim();
            // 采集器自身下发的探针（含 grep/cat 这类子进程）一律不计入排行
            if (name.Contains(Probe.Marker, StringComparison.Ordinal)) continue;
            var isCollectorShellCommand = name.StartsWith("sh -c ", StringComparison.OrdinalIgnoreCase)
                && (name.Contains("/sys/class/thermal/thermal_zone", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("__BATT__", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("@CPUFREQ@", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("@COOL@", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("@DEVFREQ@", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("@CAMERA@", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("@AUDIO@", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("@AUDIO_FLINGER@", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("@AUDIO_POLICY@", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("@BT@", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("@USB@", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("@ROTATION@", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("@UP@", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("@DATE@", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("@ENF@", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("/proc/stat", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("/proc/meminfo", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("/proc/uptime", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("dumpsys meminfo", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("dumpsys SurfaceFlinger", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("dumpsys media.camera", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("dumpsys audio", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("dumpsys input", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("dumpsys wifi", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("dumpsys battery", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("dumpsys power", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("dumpsys window", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("dumpsys display", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("df -k", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("getprop", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("uname -r", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("@WIFI@", StringComparison.OrdinalIgnoreCase));
            if (name.Length == 0 || name.Equals("top", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("top ", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("sh -c top", StringComparison.OrdinalIgnoreCase)
                || isCollectorShellCommand
                || name.StartsWith("head ", StringComparison.OrdinalIgnoreCase)) continue;
            processes.Add(new AppCpuInfo(name, Math.Round(cpu, 1)) { ProcessId = processId });
        }
        return processes
            .GroupBy(process => process.ProcessId)
            .Select(group => group.OrderByDescending(process => process.CpuPercent).First())
            .OrderByDescending(process => process.CpuPercent)
            .Take(10)
            .ToList();
    }

    public static CpuProcessPercentBasis ParseTopCpuPercentBasis(string text)
    {
        var cleanText = Regex.Replace(text, @"\x1B\[[0-?]*[ -/]*[@-~]", "");
        return FindTopCpuHeader(cleanText)?.PercentBasis ?? CpuProcessPercentBasis.Unknown;
    }

    public static TopCpuSample ParseTopCpuSample(string text, int logicalCoreCount = 0)
    {
        var processes = ParseTopCpu(text);
        var basis = ParseTopCpuPercentBasis(text);
        if (basis == CpuProcessPercentBasis.WholeDevice && logicalCoreCount > 0)
        {
            processes = processes
                .Select(process => process with
                {
                    CpuPercent = Math.Round(process.CpuPercent * logicalCoreCount, 1),
                })
                .ToList();
            basis = CpuProcessPercentBasis.PerCore;
        }
        return new TopCpuSample(processes, basis);
    }

    public static TopCpuSample RestoreTruncatedTopCpuProcessNames(TopCpuSample sample, string text)
    {
        var namesByPid = new Dictionary<int, string>();
        foreach (var line in text.Split('\n'))
        {
            var separator = line.IndexOf('|');
            if (separator <= 0
                || !int.TryParse(line[..separator].Trim(), NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out var processId)) continue;
            var name = line[(separator + 1)..].Trim();
            if (name.Length > 0) namesByPid[processId] = name;
        }

        var processes = sample.Processes.Select(process =>
            process.Name.EndsWith('+') && namesByPid.TryGetValue(process.ProcessId, out var name)
                ? process with { Name = name }
                : process).ToList();
        return sample with { Processes = processes };
    }

    private static TopCpuHeader? FindTopCpuHeader(string text)
    {
        foreach (var line in text.Split('\n'))
        {
            var columns = Regex.Split(line.Trim(), @"\s+");
            var pidIndex = Array.FindIndex(columns,
                column => column.Equals("PID", StringComparison.OrdinalIgnoreCase));
            var cpuIndex = Array.FindIndex(columns, column =>
                column.Contains("CPU%", StringComparison.OrdinalIgnoreCase)
                || column.Contains("%CPU", StringComparison.OrdinalIgnoreCase));
            if (pidIndex < 0 || cpuIndex < 0) continue;

            var nameIndex = Array.FindIndex(columns, column =>
                column.Equals("ARGS", StringComparison.OrdinalIgnoreCase)
                || column.Equals("COMMAND", StringComparison.OrdinalIgnoreCase)
                || column.Equals("CMD", StringComparison.OrdinalIgnoreCase)
                || column.Equals("CMDLINE", StringComparison.OrdinalIgnoreCase)
                || column.Equals("NAME", StringComparison.OrdinalIgnoreCase)
                || column.Equals("COMM", StringComparison.OrdinalIgnoreCase));
            if (nameIndex < 0) continue;

            var cpuLabel = columns[cpuIndex];
            var cpuMarkerIndex = cpuLabel.IndexOf("%CPU", StringComparison.OrdinalIgnoreCase);
            if (cpuMarkerIndex < 0)
                cpuMarkerIndex = cpuLabel.IndexOf("CPU%", StringComparison.OrdinalIgnoreCase);
            var mergedStateAndCpuColumn = cpuMarkerIndex > 0
                && cpuLabel[..cpuMarkerIndex].Any(char.IsLetter);
            var rowOffset = mergedStateAndCpuColumn ? 1 : 0;
            var basis = cpuLabel.Contains("CPU%", StringComparison.OrdinalIgnoreCase)
                ? CpuProcessPercentBasis.WholeDevice
                : CpuProcessPercentBasis.PerCore;
            return new TopCpuHeader(
                pidIndex,
                cpuIndex + rowOffset,
                nameIndex + (nameIndex > cpuIndex ? rowOffset : 0),
                basis);
        }
        return null;
    }

    private sealed record TopCpuHeader(
        int PidIndex, int CpuIndex, int NameIndex, CpuProcessPercentBasis PercentBasis);

    public static List<CoolingState> ParseCooling(string text)
    {
        var section = Sections(text, new[] { "@COOL@" })["@COOL@"];
        var result = new List<CoolingState>();
        foreach (var line in section.Split('\n'))
        {
            var parts = line.Trim().Split('|');
            if (parts.Length != 3 || parts[0].Trim().Length == 0) continue;
            result.Add(new CoolingState(parts[0].Trim(), ToInt(parts[1]), ToInt(parts[2])));
        }
        return result;
    }

    public static List<DevfreqRow> ParseDevfreq(string text)
    {
        var section = Sections(text, new[] { "@DEVFREQ@" })["@DEVFREQ@"];
        var rows = new List<DevfreqRow>();
        foreach (var line in section.Split('\n'))
        {
            var parts = line.Trim().Split('|');
            if (parts.Length != 5 || parts[0].Trim().Length == 0) continue;
            var node = parts[0].Trim();
            // 无权限/目录为空时 shell glob 不展开，会原样吐出 "*"
            if (node == "*" || node.Contains('*')) continue;
            rows.Add(new DevfreqRow(node, parts[1].Trim(), HzToMhz(parts[2]), HzToMhz(parts[3]), parts[4].Trim()));
        }
        return rows;
    }

    public static (string State, string Reason) JudgeThrottle(List<CoolingState> cooling)
    {
        var cpuDevices = cooling.Where(c => c.Type.ToLowerInvariant().Contains("cpu")).ToList();
        if (cpuDevices.Count == 0)
            return (DisplayText.Unknown, "未发现 cpufreq cooling_device 节点，无法据此判断限频");
        var active = cpuDevices
            .Where(c => c.Max != null && c.Max > 0 && c.Cur != null && c.Cur > 0)
            .ToList();
        if (active.Count > 0)
        {
            var detail = string.Join(", ", active.Select(c => $"{c.Type} {c.Cur}/{c.Max}"));
            return ("可能存在限频",
                $"CPU cooling_device 处于非零降频档：{detail}（表明热框架已介入，不等同于频率被锁定）");
        }
        return ("未发现限频", "全部 CPU cooling_device cur_state=0");
    }

    public static CpuDetail BuildCpuDetail(int coreCount, double? totalUsage,
        List<CpuCore> cores, List<CpuFreqInfo> freqs, List<CoolingState> cooling)
    {
        var (state, reason) = JudgeThrottle(cooling);
        return new CpuDetail
        {
            CoreCount = coreCount,
            TotalUsage = totalUsage,
            PerCore = cores,
            Freqs = freqs,
            ThrottleState = state,
            ThrottleReason = reason,
        };
    }

    // ---------- GPU ----------

    public static (string Vendor, string Renderer, string Version) ParseGles(string text)
    {
        var line = "";
        foreach (var raw in text.Split('\n'))
        {
            if (raw.Contains("GLES:"))
            {
                line = raw.Trim();
                break;
            }
        }
        if (line.Length == 0) return ("", "", "");
        var payload = line.Split("GLES:", 2)[1].Trim();
        var parts = payload.Split(',').Select(p => p.Trim()).ToList();
        return (
            parts.Count > 0 ? parts[0] : "",
            parts.Count > 1 ? parts[1] : "",
            parts.Count > 2 ? parts[2] : "");
    }

    // 3D GPU 频率节点的常见命名。kgsl 是高通（节点名里没有 "gpu"，早先因此匹配不到）
    private static readonly string[] GpuNodeTokens =
        { "kgsl", "gpu", "mali", "adreno", "panfrost", "v3d", "bifrost" };

    // 名字里带 gpu/kgsl 但不是 GPU 时钟的节点：带宽与总线监控设备
    private static readonly string[] GpuNodeExcludedTokens =
        { "bw", "busmon", "vidc", "mmc", "spdm", "bus_ddr" };

    private static bool LooksLikeGpuNode(string node)
    {
        var lowered = node.ToLowerInvariant();
        if (GpuNodeExcludedTokens.Any(t => lowered.Contains(t))) return false;
        return GpuNodeTokens.Any(t => lowered.Contains(t));
    }

    private static bool HasFrequency(DevfreqRow row) => row.CurMhz != null || row.MaxMhz != null;

    public static GpuDetail SelectGpu(List<DevfreqRow> devfreqRows)
    {
        // 排序：像 GPU 且有频率 > 像 GPU 但没频率 > 其余有频率的节点。
        // 早先按 glob 顺序取第一个名字含 "gpu" 的行，在部分设备上命中带宽节点
        // soc:qcom,gpubw（cur=0、max=7104），换算成 MHz 恒 0，界面显示"0 / 0 MHz"，
        // 而真 GPU 1c00000.qcom,kgsl-3d0（320/650 MHz）就在第一行。
        var named = devfreqRows.Where(r => LooksLikeGpuNode(r.Node)).ToList();
        var chosen = named.FirstOrDefault(r => HasFrequency(r))
            ?? named.FirstOrDefault()
            ?? devfreqRows
                .Where(r => !GpuNodeExcludedTokens.Any(t => r.Node.ToLowerInvariant().Contains(t)))
                .FirstOrDefault(r => HasFrequency(r));
        if (chosen == null) return new GpuDetail();
        return new GpuDetail
        {
            Node = chosen.Node,
            Governor = chosen.Governor,
            CurMhz = chosen.CurMhz,
            MaxMhz = chosen.MaxMhz,
            Load = chosen.Load,
        };
    }

    // ---------- 网络 ----------

    /// <summary>DnsAddresses 在 Android 7 是 [192.0.2.1,...]，8+ 是 [/192.0.2.1,...]。</summary>
    private static readonly Regex DnsBracketPattern =
        new(@"DnsAddresses:\s*\[([^\]]*)\]", RegexOptions.Compiled);
    private static readonly Regex Ipv4Pattern =
        new(@"\b(\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3})\b", RegexOptions.Compiled);

    private static IEnumerable<string> ExtractIps(string text)
        => Ipv4Pattern.Matches(text).Select(m => m.Groups[1].Value);

    private static string CleanSsid(string raw)
    {
        var ssid = raw.Trim().Trim('"');
        return ssid.Length == 0 || ssid is "<unknown ssid>" or "<none>" ? "" : ssid;
    }

    /// <summary>
    /// 从 dumpsys wifi 的 mWifiInfo 行取 SSID/BSSID/RSSI/信道/速率/MAC。
    /// 实测 /sys/class/net/wlan0/address 无读权限，但同一行里就带着真实 MAC。
    /// </summary>
    private static void ApplyWifiInfoLine(NetworkDetail detail, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (!line.Contains("mWifiInfo")) continue;

            var ssid = SsidPattern.Match(line);
            if (ssid.Success && detail.Ssid.Length == 0)
                detail.Ssid = CleanSsid(ssid.Groups[1].Value);
            var bssid = Regex.Match(line, @"BSSID:\s*((?:[0-9a-fA-F]{2}:){5}[0-9a-fA-F]{2})");
            if (bssid.Success) detail.Bssid = bssid.Groups[1].Value.ToLowerInvariant();
            var rssi = Regex.Match(line, @"RSSI:\s*(-?\d+)");
            if (rssi.Success) detail.Rssi = int.Parse(rssi.Groups[1].Value, CultureInfo.InvariantCulture);
            var freq = Regex.Match(line, @"Frequency:\s*(\d+)");
            if (freq.Success) detail.FrequencyMHz = int.Parse(freq.Groups[1].Value, CultureInfo.InvariantCulture);
            var speed = Regex.Match(line, @"(?:^|,\s*)Link speed:\s*(\d+)");
            if (speed.Success)
                detail.LinkSpeedMbps = int.Parse(speed.Groups[1].Value, CultureInfo.InvariantCulture);
            var mac = Regex.Match(line, @"MAC:\s*((?:[0-9a-fA-F]{2}:){5}[0-9a-fA-F]{2})");
            if (mac.Success && detail.Mac.Length == 0)
                detail.Mac = mac.Groups[1].Value.ToLowerInvariant();
            break;
        }
    }

    private static string ConnectionTypeOf(string iface) => iface.ToLowerInvariant() switch
    {
        var s when s.StartsWith("wlan") => "Wi-Fi",
        var s when s.StartsWith("eth") || s.StartsWith("gbr") => "以太网",
        var s when s.StartsWith("usb") || s.StartsWith("rndis") => "USB 共享网络",
        _ => "",
    };

    public static NetworkDetail ParseNetwork(string text, string adbAddress = "", string ssidText = "")
    {
        var sections = Sections(text, new[]
        {
            "@IFACE@", "@WIFI@", "@IP@", "@ROUTE@", "@DNS@", "@DNSE@", "@MAC@",
        });
        var detail = new NetworkDetail { AdbAddress = adbAddress };

        // 出接口：sed 没命中时会原样吐出整行路由，用"是否像接口名"挡住
        var ifaceLine = sections["@IFACE@"].Split('\n')
            .Select(l => l.Trim()).Where(l => l.Length > 0).FirstOrDefault() ?? "";
        if (ifaceLine.Length is > 0 and <= 16
            && !ifaceLine.Contains(' ') && !ifaceLine.Contains('.') && !ifaceLine.Contains('/'))
            detail.Interface = ifaceLine;

        var wifiLines = sections["@WIFI@"].Split('\n')
            .Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        if (wifiLines.Count > 0 && wifiLines[0] is "0" or "1") detail.WifiOn = wifiLines[0] == "1";
        foreach (var line in wifiLines)
        {
            var match = SsidPattern.Match(line);
            if (!match.Success) continue;
            var ssid = CleanSsid(match.Groups[1].Value);
            if (ssid.Length == 0) continue;
            detail.Ssid = ssid;
            break;
        }

        // dumpsys wifi 里既有 mWifiInfo（SSID/BSSID/RSSI/速率/MAC）也有 mLinkProperties（DnsAddresses）
        ApplyWifiInfoLine(detail, ssidText);
        if (detail.Ssid.Length == 0)
        {
            var match = SsidPattern.Match(ssidText);
            if (match.Success) detail.Ssid = CleanSsid(match.Groups[1].Value);
        }

        var ipMatch = Regex.Match(sections["@IP@"], @"inet\s+(\d+\.\d+\.\d+\.\d+)");
        if (ipMatch.Success) detail.Ip = ipMatch.Groups[1].Value;

        var routeText = sections["@ROUTE@"];
        var routeMatch = Regex.Match(routeText, @"default via\s+(\d+\.\d+\.\d+\.\d+)");
        if (!routeMatch.Success)
            // 兜底：`ip route get 1.1.1.1` 输出 "1.1.1.1 via 192.0.2.1 dev ..."
            routeMatch = Regex.Match(routeText, @"\bvia\s+(\d+\.\d+\.\d+\.\d+)");
        if (routeMatch.Success) detail.Gateway = routeMatch.Groups[1].Value;

        // DNS 三个来源按序合并：getprop（Android 8 以下有效）→ 以太网 dumpsys → wifi dumpsys。
        // net.dns1/dns2 在 Android 10+ 已废弃（实测为空），只靠它会整页没有 DNS。
        var dnsValues = new List<string>();
        void AddDns(IEnumerable<string> values)
        {
            foreach (var value in values)
                if (!string.IsNullOrWhiteSpace(value) && !dnsValues.Contains(value)) dnsValues.Add(value);
        }
        AddDns(ExtractIps(sections["@DNS@"]));
        AddDns(DnsBracketPattern.Matches(sections["@DNSE@"] + "\n" + ssidText)
            .SelectMany(m => ExtractIps(m.Groups[1].Value)));
        detail.Dns = string.Join(", ", dnsValues);

        // 网卡节点优先；节点无读权限时保留 ApplyWifiInfoLine 从 mWifiInfo 兜到的 MAC
        var macMatch = MacPattern.Match(sections["@MAC@"]);
        if (macMatch.Success) detail.Mac = macMatch.Groups[0].Value.ToLowerInvariant();
        detail.ConnectionType = ConnectionTypeOf(detail.Interface);
        return detail;
    }
}

/// <summary>devfreq 行（GPU 选择数据源）。</summary>
public sealed record DevfreqRow(string Node, string Governor, int? CurMhz, int? MaxMhz, string Load);
