using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using AdbMonitor.Core.Adb;
using AdbMonitor.Core.Models;

namespace AdbMonitor.Core.Collectors;

/// <summary>
/// 鸿蒙 sysfs 通道解析：电池（power_supply）、显示（drm）、GPU（devfreq）。
/// 这三项 Android 走 dumpsys，HarmonyOS NEXT 没有 dumpsys，但 sysfs 节点在真机上可用
/// （实测：card0-LVDS-1|connected|enabled|1920x1080、1800000.gpu|200000000|696000000|simple_ondemand、
/// axp2202-battery|temp=300）。
/// 取不到就是 null，由 UI 显示"不可获取"；节点存在但值无效时同样不报，见下方判定。
/// </summary>
public static class HarmonySysfsParser
{
    /// <summary>
    /// 电池 + 显示 + GPU 一次取回（分段标记）。合成一条命令是刻意的：
    /// 每周期多起 hdc 进程会扰动 daemon 的目标登记，此前已造成鸿蒙设备偶发"等待重连"。
    /// </summary>
    public const string SysfsCommand =
        "echo __S_BAT__; " + PowerCommand + "; " +
        "echo __S_DISP__; " + DisplayCommand + "; " +
        "echo __S_BL__; " + BrightnessCommand + "; " +
        "echo __S_GPU__; " + GpuCommand + "; true";

    /// <summary>三个通道的解析结果；任一通道取不到为 null。</summary>
    public sealed record Readings(BatteryReading? Battery, DisplayDetail? Display, GpuDetail? Gpu);

    public static Readings ParseBundle(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return new Readings(null, null, null);
        var sections = SplitSections(text);
        var display = ParseDisplay(Join(sections, MarkDisplay));
        ApplyBrightness(display ??= new DisplayDetail(), Join(sections, MarkBrightness));
        // 只有亮度也没有、整段什么都没有时不要凭空造一个空 DisplayDetail
        if (display.Width == null && display.Height == null && display.Brightness == null
            && display.BrightnessMax == null && display.Awake == null)
            display = null;
        return new Readings(
            ParseBattery(Join(sections, MarkBattery)),
            display,
            ParseGpu(Join(sections, MarkGpu)));
    }

    private const string MarkBattery = "__S_BAT__";
    private const string MarkDisplay = "__S_DISP__";
    private const string MarkBrightness = "__S_BL__";
    private const string MarkGpu = "__S_GPU__";

    private static readonly System.Text.RegularExpressions.Regex BundleMarker =
        new(@"__S_[A-Z]+__", System.Text.RegularExpressions.RegexOptions.Compiled);

    private static Dictionary<string, List<string>> SplitSections(string text)
    {
        var result = new Dictionary<string, List<string>>();
        var current = "";
        result[current] = new List<string>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            if (BundleMarker.IsMatch(line))
            {
                current = line.Trim();
                if (!result.ContainsKey(current)) result[current] = new List<string>();
                continue;
            }
            result[current].Add(line);
        }
        return result;
    }

    private static string Join(Dictionary<string, List<string>> sections, string mark)
        => sections.TryGetValue(mark, out var lines) ? string.Join("\n", lines) : "";

    /// <summary>
    /// 应用内存排行（PSS）：一次 grep 传所有路径，避免每进程 fork。
    /// 设备实测：本命令约 0.8 秒（Pss 0.53s + comm 0.30s）；
    /// 而"每进程一次 grep|sed"的写法要 13 秒，在内存回收繁忙的设备上完全不可用。
    /// 口径与 Android 的 dumpsys meminfo 相同（PSS），因此两端可共用同一显示。
    /// </summary>
    public const string MemoryTopCommand =
        "echo @PSS@; " +
        "grep -H -e \"^Pss:\" -e \"^" + Probe.Marker + "\" /proc/[0-9]*/smaps_rollup 2>/dev/null; " +
        "echo @COMM@; grep -H -e . -e \"^" + Probe.Marker + "\" /proc/[0-9]*/comm 2>/dev/null; true";

    private static readonly System.Text.RegularExpressions.Regex PssLine =
        new(@"^/proc/(\d+)/smaps_rollup:Pss:\s*(\d+)\s*kB$", System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex CommLine =
        new(@"^/proc/(\d+)/comm:(.*)$", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// 解析 PSS 排行。comm 受内核限制只有 15 字符（如 m.ohos.launcher），
    /// 这是设备侧的上限，不做猜测补全；无 PSS 的内核线程自然被排除。
    /// </summary>
    public static List<AppMemInfo> ParseMemoryTop(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return new List<AppMemInfo>();
        var pssByPid = new Dictionary<int, long>();
        var nameByPid = new Dictionary<int, string>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            var pss = PssLine.Match(line);
            if (pss.Success
                && int.TryParse(pss.Groups[1].Value, out var pid)
                && long.TryParse(pss.Groups[2].Value, out var kb))
            {
                pssByPid[pid] = kb;
                continue;
            }
            var comm = CommLine.Match(line);
            if (comm.Success && int.TryParse(comm.Groups[1].Value, out var cpid))
            {
                var name = comm.Groups[2].Value.Trim();
                if (name.Length > 0) nameByPid[cpid] = name;
            }
        }

        // 先按原始 kB 排序再换算 MB：若先四舍五入，小进程都会变 0.0 MB，
        // 名次就变成不确定的了（单测抓到过这个）。
        return pssByPid
            .OrderByDescending(kv => kv.Value)
            .Take(10)
            .Select(kv => new AppMemInfo(
                nameByPid.TryGetValue(kv.Key, out var n) ? n : $"pid {kv.Key}",
                System.Math.Round(kv.Value / 1024.0, 1)))
            .ToList();
    }

    /// <summary>每行形状：设备名|键=值（竖线在设备 shell 里必须转义，否则被当成管道）。</summary>
    public const string PowerCommand =
        "for d in /sys/class/power_supply/*battery*; do n=${d##*/}; " +
        "for f in present status capacity voltage_now temp technology; do " +
        "if [ -e $d/$f ]; then echo $n\\|$f=$(cat $d/$f); fi; done; done";

    /// <summary>每行形状：连接器|status|enabled|首个模式。</summary>
    public const string DisplayCommand =
        "for c in /sys/class/drm/card0-*; do " +
        "echo ${c##*/}\\|$(cat $c/status 2>/dev/null)\\|$(cat $c/enabled 2>/dev/null)" +
        "\\|$(head -n 1 $c/modes 2>/dev/null); done";

    /// <summary>每行形状：背光节点|当前亮度|最大亮度（实测 backlight0|255|255）。</summary>
    public const string BrightnessCommand =
        "for d in /sys/class/backlight/*; do " +
        "echo ${d##*/}\\|$(cat $d/brightness 2>/dev/null)\\|$(cat $d/max_brightness 2>/dev/null); done";

    /// <summary>
    /// 亮度：/sys/class/backlight 的当前值与上限。值域与 Android 的 screen_brightness 同为 0–255 索引
    /// （实测 max_brightness=255，param const.display.brightness.max 也是 255），
    /// 所以界面那套"130/255（51%）"两端通用，不需要为鸿蒙另算一套百分比。
    /// 0 是最暗档，不是哨兵值；上限取不到时留 null，由界面按默认 255 折算并写明。
    /// </summary>
    private static void ApplyBrightness(DisplayDetail display, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        foreach (var raw in text.Split('\n'))
        {
            var parts = raw.Trim().Split('|');
            if (parts.Length < 3) continue;
            if (!int.TryParse(parts[1].Trim(), out var current) || current < 0) continue;
            display.Brightness = current;
            display.BrightnessMax = int.TryParse(parts[2].Trim(), out var max) && max > 0 ? max : null;
            return;
        }
    }

    /// <summary>每行形状：节点|当前频率Hz|最大频率Hz|调速器。</summary>
    public const string GpuCommand =
        "for g in /sys/class/devfreq/*gpu*; do " +
        "echo ${g##*/}\\|$(cat $g/cur_freq 2>/dev/null)\\|$(cat $g/max_freq 2>/dev/null)" +
        "\\|$(cat $g/governor 2>/dev/null); done";

    /// <summary>电池读数。未接电池时 Present=false，电量/电压/状态一律不报，只有 NTC 温度可信。</summary>
    public sealed record BatteryReading(
        string Node,
        bool? Present,
        int? Level,
        double? TemperatureC,
        int? VoltageMv,
        string Status,
        string Technology);

    // ---------- 电池 ----------

    public static BatteryReading? ParseBattery(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        string? node = null;
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            var bar = line.IndexOf('|');
            var eq = line.IndexOf('=');
            if (bar <= 0 || eq <= bar) continue;
            node = line.Substring(0, bar).Trim();
            var key = line.Substring(bar + 1, eq - bar - 1).Trim();
            var value = line.Substring(eq + 1).Trim();
            values[key] = value;
        }
        if (node == null) return null;

        bool? present = values.TryGetValue("present", out var p)
            ? int.TryParse(p, out var pv) ? pv == 1 : (bool?)null
            : null;

        // 电量只在电池在位且数值合理时上报：部分设备未接电池时 capacity=0、voltage_now=0、
        // status 仍是残留的 Discharging，直接上报会变成"0% 低电告警"的假数据。
        int? level = null;
        if (present != false && values.TryGetValue("capacity", out var c)
            && int.TryParse(c, out var cv) && cv >= 1 && cv <= 100)
            level = cv;

        int? voltageMv = null;
        if (values.TryGetValue("voltage_now", out var v) && long.TryParse(v, out var uv) && uv > 0)
            voltageMv = (int)(uv / 1000); // µV -> mV

        var status = present == false ? "未接电池（present=0）"
            : present == true && values.TryGetValue("status", out var s) ? s : "";

        return new BatteryReading(
            node, present, level, ParseSensorTempC(values, "temp"),
            voltageMv, status,
            values.TryGetValue("technology", out var t) ? t : "");
    }

    public static BatteryInfo? ToCardInfo(this BatteryReading? reading)
        => reading == null ? null
            // 电芯不在位时温度也不算"电池温度"（那是 PMIC 的 NTC），别让详情页把它抄回来
            : new BatteryInfo(reading.Level, reading.Present == false ? null : reading.TemperatureC);

    public static BatteryDetail? ToDetail(this BatteryReading? reading)
    {
        if (reading == null) return null;
        // 与 Android 侧同口径：电芯不在位时电量/电压/温度都不报。
        // axp2202-battery/temp=300 是电源IC 的 NTC 读数，不是电池温度，
        // 它的真实值仍出现在温度页的 ZoneN (axp2202-battery) 原始清单里。
        var absent = reading.Present == false;
        return new BatteryDetail
        {
            Present = reading.Present,
            Level = reading.Level,
            Status = reading.Status,
            Plugged = "",                      // 该设备 acin/usb 节点不表示充电状态，不臆断
            Health = "",
            VoltageMv = absent ? null : reading.VoltageMv,
            TemperatureC = absent ? null : reading.TemperatureC,
            Technology = reading.Technology,
        };
    }

    // ---------- 显示 ----------

    public static DisplayDetail? ParseDisplay(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            var parts = line.Split('|');
            if (parts.Length < 4) continue;
            var status = parts[1].Trim().ToLowerInvariant();
            var modes = parts[3].Trim();
            if (status != "connected" || modes.Length == 0) continue;

            var size = parts[2].Trim().ToLowerInvariant();
            var wh = modes.Split('x');
            if (wh.Length != 2
                || !int.TryParse(wh[0], out var width) || !int.TryParse(wh[1], out var height))
                continue;

            return new DisplayDetail
            {
                Width = width,
                Height = height,
                // 刷新率走 hidumper（__S_DISP__ 这条 sysfs 路径没有），亮度走 __S_BL__ backlight 节点；
                // DPI 与锁屏在本板四个候选源都没找到可读通道，留 null 由界面显示 --
                Awake = size.Length == 0 ? null : size == "enabled",
            };
        }
        return null;
    }

    public static ScreenInfo? ToScreenInfo(this DisplayDetail? display)
        => display == null
            ? null
            : new ScreenInfo(display.Width, display.Height, display.RefreshRate, display.Awake);

    // ---------- GPU ----------

    public static GpuDetail? ParseGpu(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            var parts = line.Split('|');
            if (parts.Length < 4) continue;
            if (!TryHzToMhz(parts[1], out var cur)) continue;

            TryHzToMhz(parts[2], out var max);
            return new GpuDetail
            {
                Node = parts[0].Trim(),
                CurMhz = cur,
                MaxMhz = max,
                Governor = parts[3].Trim(),
                // Vendor/Renderer/Version 需要 GLES 通道，首版不提供
            };
        }
        return null;
    }

    // ---------- 工具 ----------

    /// <summary>devfreq 频率单位是 Hz；取不到或超出合理范围返回 null。</summary>
    private static bool TryHzToMhz(string raw, out int? mhz)
    {
        mhz = null;
        if (!long.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var hz) || hz <= 0)
            return false;
        mhz = (int)(hz / 1_000_000);
        return mhz > 0;
    }

    /// <summary>
    /// sysfs 温度单位在各驱动上不统一：µ°C（42000）或 0.1°C（300）。
    /// 按量级换算，换算后不在 -20..120 视为无效。
    /// </summary>
    private static double? ParseSensorTempC(Dictionary<string, string> values, string key)
    {
        if (!values.TryGetValue(key, out var raw)) return null;
        if (!int.TryParse(raw.Trim(), out var value)) return null;
        double celsius = Math.Abs(value) > 1000 ? value / 1000.0 : value / 10.0;
        if (celsius < -20 || celsius > 120) return null;
        return Math.Round(celsius, 1);
    }
}
