using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace AdbMonitor.Core.Adb;

/// <summary>
/// 鸿蒙静态信息的查询命令与取值判定，设备发现（HdcClient）与固定信息采集
/// （HarmonyProfile）共用同一份，避免两条路径各定一套"什么算取到了"的标准。
/// 背景：param get 对不存在的键会把 "Get parameter \"x\" fail! errNum is:106!"
/// 打到 stdout 并各占一行，按行位置映射会把这段报错当成厂商/型号/系统版本。
/// </summary>
public static class HarmonyStaticQuery
{
    public const string MarkManufacturer = "__H_MFR__";
    public const string MarkModel = "__H_MODEL__";
    public const string MarkOs = "__H_OS__";
    public const string MarkApi = "__H_API__";
    public const string MarkAbi = "__H_ABI__";
    public const string MarkChip = "__H_CHIP__";
    public const string MarkProduct = "__H_PRODUCT__";
    public const string MarkKernel = "__H_KERNEL__";
    public const string MarkUptime = "__H_UPTIME__";
    public const string MarkDate = "__H_DATE__";
    public const string MarkUdid = "__H_UDID__";
    // 实测：这些键在 OpenHarmony 板子上都有真值，早先没查导致
    // 时区只能从 date 缩写取到歧义的"CST"，而 Android 侧一直是 Asia/Shanghai
    public const string MarkTimezoneId = "__H_TZID__";
    public const string MarkLocale = "__H_LOCALE__";
    public const string MarkSecurityPatch = "__H_SECPATCH__";
    public const string MarkReleaseType = "__H_RELTYPE__";
    // 固件信息：Android 系统页有这些行，鸿蒙只查有对应 param 键的部分，
    // 本板实测 build.user/host/date/bootloader.version 全是构建期占位（见下），滤掉后不显示
    public const string MarkApiMinor = "__H_APIMNR__";
    public const string MarkBootloader = "__H_BOOTLDR__";
    // 版本号：与 Android 的 android.os.Build.DISPLAY 对齐。鸿蒙侧 @ohos.deviceInfo
    // 的 displayVersion 就是读这个 param 键，两台测试设备均返回 "OpenHarmony 6.1.0.31"
    public const string MarkDisplayVersion = "__H_DISPVER__";
    public const string MarkBuildDate = "__H_BDATE__";
    public const string MarkBuildUser = "__H_BUSER__";
    public const string MarkBuildHost = "__H_BHOST__";
    // 版本三行（用户点单要补的）：Ark 运行时版本、API 补丁版本、首个 API 版本。
    // 前两项鸿蒙独有概念，Android 无对等属性 → 那两行在 Android 上整行不显示；
    // FirstApi 与 Android 的 ro.product.first_api_level 同义，两端都有。
    public const string MarkArkVersion = "__H_ARKVER__";
    public const string MarkApiPatch = "__H_APVPATCH__";
    public const string MarkFirstApi = "__H_FIRSTAPI__";

    /// <summary>每个字段的候选 param 键，按顺序取首个有效值；不同大版本键命名不同。</summary>
    private static readonly (string Mark, string[] Keys)[] KeyCandidates =
    {
        (MarkManufacturer, new[] { "ro.product.manufacturer", "const.product.manufacturer" }),
        (MarkModel, new[] { "ro.product.model", "const.product.model" }),
        // 零售 HarmonyOS NEXT 用 ohos.os.full.version；OpenHarmony 板子只有
        // const.ohos.fullname / const.product.software.version，缺一档就只能显示 API 号
        (MarkOs, new[]
        {
            "ohos.os.full.version", "const.ohos.fullname", "const.product.software.version",
            "ro.build.version.release", "ro.build.version",
        }),
        (MarkApi, new[] { "const.ohos.apiversion", "hw_sc.build.os.apiversion" }),
        (MarkAbi, new[] { "const.product.cpuabilistring", "ro.product.cpu.abi", "const.product.cpu.abilist" }),
        // 零售机是 ohos.boot.chiptype（如 Kirin），OpenHarmony 板子只有 ohos.boot.hardware
        (MarkChip, new[] { "ohos.boot.chiptype", "ohos.boot.hardware", "ro.board.platform", "ro.hardware" }),
        (MarkProduct, new[] { "ro.product.name", "const.product.name" }),
        // 时区优先取 IANA 名：只有 date 输出时只能拿到歧义缩写（CST 既是中国标准时间也是美国中部）
        (MarkTimezoneId, new[] { "persist.time.timezone", "persist.sys.timezone" }),
        (MarkLocale, new[] { "const.global.locale", "persist.global.locale", "const.product.locale" }),
        (MarkSecurityPatch, new[] { "const.ohos.version.security_patch" }),
        (MarkReleaseType, new[] { "const.ohos.releasetype", "const.product.build.type" }),
        // 固件信息：Android 侧靠 ro.build.*，鸿蒙只有 const.* 这一套；实测本板 build.user/host/date
        // 恒为 default、bootloader.version 回显字面量 "bootloader"，全部按占位滤掉后不显示
        (MarkApiMinor, new[] { "const.ohos.apiminorversion" }),
        (MarkBuildDate, new[] { "const.product.build.date" }),
        (MarkBuildUser, new[] { "const.product.build.user" }),
        (MarkBuildHost, new[] { "const.product.build.host" }),
        (MarkBootloader, new[] { "const.product.bootloader.version" }),
        (MarkArkVersion, new[] { "const.ark.version" }),
        (MarkApiPatch, new[] { "const.ohos.apipatchversion" }),
        (MarkFirstApi, new[] { "const.product.firstapiversion" }),
        // 版本号 = 关于手机里那一行。OpenHarmony 与零售 HarmonyOS 都用 const.product.software.version，
        // 个别 Hybrid 机型仍按 Android 属性名提供，留一档 ro.build.display.id 兜底
        (MarkDisplayVersion, new[] { "const.product.software.version", "ro.build.display.id" }),
    };

    /// <summary>
    /// 一次 shell 取回全部静态信息；末尾 true 保证个别命令失败时整体退出码仍为 0。
    /// </summary>
    public static readonly string Command = BuildCommand();

    private static string BuildCommand()
    {
        var parts = new List<string>();
        foreach (var (mark, keys) in KeyCandidates)
        {
            parts.Add($"echo {mark}");
            foreach (var key in keys)
                parts.Add($"param get {key}");
        }
        parts.Add($"echo {MarkKernel}");
        parts.Add("uname -a");
        parts.Add($"echo {MarkUptime}");
        parts.Add("cat /proc/uptime");
        parts.Add($"echo {MarkDate}");
        parts.Add("date");
        parts.Add($"echo {MarkUdid}");
        parts.Add("bm get --udid");
        parts.Add("true");
        return string.Join("; ", parts);
    }

    /// <summary>分段取到的原始值；空串表示该字段在本机型上取不到，不伪造。</summary>
    public sealed record Values(
        string Manufacturer,
        string Model,
        string Os,
        string Api,
        string Abi,
        string Chip,
        string ProductName,
        string Kernel,
        string UptimeRaw,
        string DateRaw,
        string Udid,
        string TimezoneId = "",
        string Locale = "",
        string SecurityPatch = "",
        string ReleaseType = "",
        string ApiMinor = "",
        string BuildDate = "",
        string BuildUser = "",
        string BuildHost = "",
        string Bootloader = "",
        string DisplayVersion = "",
        string ArkVersion = "",
        string ApiPatch = "",
        string FirstApi = "")
    {
        /// <summary>CPU 架构：从 uname 输出取，取不到为空。</summary>
        public string Arch => ExtractArch(Kernel);

        /// <summary>详情"CPU 架构"：param 拿不到有意义值时回退 uname 架构。</summary>
        public string CpuArch => !string.IsNullOrWhiteSpace(Abi) ? Abi : Arch;

        /// <summary>
        /// 平台名：只有拿到版本串才敢区分 HarmonyOS 与 OpenHarmony；
        /// 一律写 HarmonyOS 会把 OpenHarmony 设备标错。
        /// </summary>
        public string PlatformName
        {
            get
            {
                if (ContainsIgnoreCase(Os, "openharmony") || ContainsIgnoreCase(ProductName, "openharmony"))
                    return "OpenHarmony";
                return !string.IsNullOrWhiteSpace(Os) ? "HarmonyOS" : "";
            }
        }

        /// <summary>
        /// 系统版本显示值：优先真实版本串（OpenHarmony-6.1.0.31 归一为 OpenHarmony 6.1.0.31）；
        /// 取不到版本串时只标 API 号，不编造平台名。
        /// </summary>
        public string OsVersion
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(Os)) return NormalizeVersion(Os);
                return !string.IsNullOrWhiteSpace(Api) ? $"API {Api}" : "";
            }
        }

        /// <summary>开机秒数；取不到或非正为 null。</summary>
        public double? UptimeSeconds =>
            double.TryParse(UptimeRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
            && seconds > 0 ? seconds : null;

        /// <summary>设备时间（本地日期时间）；date 输出格式不认识时为空。</summary>
        public string DeviceTime => ParseDate(DateRaw).DeviceTime;

        /// <summary>时区（date 输出的缩写或偏移）；解析失败为空。</summary>
        public string TimezoneAbbrev => ParseDate(DateRaw).Timezone;

        /// <summary>
        /// 对外展示的时区：优先 IANA 名（与 Android 的 persist.sys.timezone 同格式），
        /// 该键取不到才退回 date 缩写，宁可写歧义的 CST 也不留空。
        /// </summary>
        public string Timezone => !string.IsNullOrWhiteSpace(TimezoneId)
            ? TimezoneId.Trim()
            : TimezoneAbbrev;

        /// <summary>语言/地区（const.global.locale，实测 zh-Hans-CN）；取不到为空。</summary>
        public string Language => Locale.Trim();
    }

    private static readonly Regex SectionMarker = new(@"__(H_[A-Z]+)__", RegexOptions.Compiled);

    private static readonly string[] MonthNames =
        { "jan", "feb", "mar", "apr", "may", "jun", "jul", "aug", "sep", "oct", "nov", "dec" };

    private static readonly Regex DateLine = new(
        @"^(?:[A-Za-z]+\s+)?([A-Za-z]{3})\s+(\d{1,2})\s+(\d{2}):(\d{2}):(\d{2})\s+(\S+)\s+(\d{4})$",
        RegexOptions.Compiled);

    public static Values? Parse(string output)
    {
        if (string.IsNullOrWhiteSpace(output)) return null;
        var sections = SplitSections(output);
        return new Values(
            FirstUsable(sections, MarkManufacturer),
            FirstUsable(sections, MarkModel),
            FirstUsable(sections, MarkOs),
            FirstUsable(sections, MarkApi),
            FirstUsable(sections, MarkAbi),
            FirstUsable(sections, MarkChip),
            FirstUsable(sections, MarkProduct),
            FirstUsable(sections, MarkKernel),
            FirstUsable(sections, MarkUptime),
            FirstUsable(sections, MarkDate),
            FirstUsable(sections, MarkUdid),
            FirstUsable(sections, MarkTimezoneId),
            FirstUsable(sections, MarkLocale),
            DateOrNothing(FirstUsable(sections, MarkSecurityPatch)),
            FirstUsable(sections, MarkReleaseType),
            FirstUsable(sections, MarkApiMinor),
            FirstUsable(sections, MarkBuildDate),
            FirstUsable(sections, MarkBuildUser),
            FirstUsable(sections, MarkBuildHost),
            FirstUsable(sections, MarkBootloader),
            FirstUsable(sections, MarkDisplayVersion),
            FirstUsable(sections, MarkArkVersion),
            FirstUsable(sections, MarkApiPatch),
            FirstUsable(sections, MarkFirstApi));
    }

    private static Dictionary<string, List<string>> SplitSections(string output)
    {
        var result = new Dictionary<string, List<string>>();
        var current = "__NONE__";
        result[current] = new List<string>();
        foreach (var rawLine in output.Split('\n'))
        {
            var line = rawLine.Trim();
            var m = SectionMarker.Match(line);
            if (m.Success)
            {
                current = "__" + m.Groups[1].Value + "__";
                result[current] = new List<string>();
                // 标记后同一行若还带内容
                var rest = line.Substring(m.Index + m.Length).Trim();
                if (rest.Length > 0) result[current].Add(rest);
                continue;
            }
            if (line.Length > 0) result[current].Add(line);
        }
        return result;
    }

    /// <summary>取某分段内第一个有效取值（跳过空行、失败回显与构建期占位值）。</summary>
    public static string FirstUsable(Dictionary<string, List<string>> sections, string mark)
    {
        if (!sections.TryGetValue(mark, out var lines)) return "";
        foreach (var line in lines)
        {
            var value = line.Trim();
            if (value.Length == 0 || IsFailureEcho(value) || IsPlaceholder(value)) continue;
            // /proc/uptime 一行两个数（秒 空闲秒），只取第一个
            if (mark == MarkUptime) return value.Split(' ')[0];
            return value;
        }
        return "";
    }

    /// <summary>param get / bm get 的失败与提示回显判定（大小写不敏感）。</summary>
    public static bool IsFailureEcho(string value)
    {
        var lowered = value.ToLowerInvariant();
        if (lowered.StartsWith("[fail]") || lowered.StartsWith("error") || lowered.StartsWith("invalid"))
            return true;
        // param get 对不存在的键：Get parameter "x" fail! errNum is:106!
        if (lowered.StartsWith("get parameter") || lowered.Contains("fail!") || lowered.Contains("errnum"))
            return true;
        // bm get --udid 失败时可能回显用法帮助
        if (lowered.Contains("usage:") || lowered.Contains("param get")) return true;
        // bm get --udid 首行是说明头，真实 UDID 在其后
        if (lowered.Contains("udid of current device")) return true;
        return false;
    }

    /// <summary>
    /// 构建期未填充的占位值：OpenHarmony 板子上大量 const.product.* 就是 default，
    /// 把占位值当真实信息展示比留空更糟。
    /// "bootloader" 单独列进来：实测 const.product.bootloader.version 把键名本身回显成值。
    /// 模板串（整个值只由 x/X/-/_/./? 组成）也归这里：AOSP 残留的 ro.build.version.security_patch
    /// 在某些设备上实测就是字面 "xxxx-xx-xx"，与 default 同属"构建时没填"。
    /// </summary>
    public static bool IsPlaceholder(string value)
    {
        var lowered = value.Trim().ToLowerInvariant();
        return lowered is "default" or "unknown" or "null" or "none" or "undefined"
            or "n/a" or "-" or "falsevalue" or "bootloader"
            || TemplateShape.IsMatch(lowered);
    }

    private static readonly System.Text.RegularExpressions.Regex TemplateShape =
        new(@"^[x\-_?.\s]{3,}$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase
            | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// 日期型字段（安全补丁等）只接受四位年-两位月-两位日。这一层与 <see cref="IsPlaceholder"/> 叠加使用：
    /// 占位串挡掉模板残留（如 xxxx-xx-xx），形状挡掉设备返回的其它非日期文本，两者都算取不到。
    /// 分隔符连字符与斜杠都认：Android 回 2025-05-05，实测 const.ohos.version.security_patch
    /// 回的是 2026/02/01 —— 只认连字符会把这块板的真值挡掉。
    /// </summary>
    public static bool IsIsoDate(string? value)
    {
        var trimmed = (value ?? "").Trim();
        return System.Text.RegularExpressions.Regex.IsMatch(trimmed, @"^\d{4}[/-]\d{2}[/-]\d{2}$");
    }

    /// <summary>
    /// 日期型字段：形状不合一律返回空串（界面据此整行不显示）；斜杠分隔归一为连字符，
    /// 让同一页上 Android 与鸿蒙的"安全补丁"长得一样，不然后者看着像另一种编号。
    /// </summary>
    public static string DateOrNothing(string? value)
    {
        if (!IsIsoDate(value)) return "";
        return value!.Trim().Replace('/', '-');
    }

    /// <summary>版本串里的下划线是构建分隔符，展示时归一为空格；OpenHarmony-x 归一为 OpenHarmony x。</summary>
    private static string NormalizeVersion(string os)
    {
        var normalized = os.Replace('_', ' ').Trim();
        if (normalized.StartsWith("OpenHarmony-", StringComparison.OrdinalIgnoreCase))
            normalized = "OpenHarmony " + normalized["OpenHarmony-".Length..];
        return normalized.Trim();
    }

    private static string ExtractArch(string kernel)
    {
        if (string.IsNullOrWhiteSpace(kernel)) return "";
        foreach (var token in kernel.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var lowered = token.ToLowerInvariant();
            if (lowered is "aarch64" or "arm64" or "armv7l" or "arm" or "x86_64" or "amd64" or "riscv")
                return lowered;
        }
        return "";
    }

    private static (string DeviceTime, string Timezone) ParseDate(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return ("", "");
        var match = DateLine.Match(raw.Trim());
        if (!match.Success) return ("", "");
        var month = Array.IndexOf(MonthNames, match.Groups[1].Value.ToLowerInvariant());
        if (month < 0) return ("", "");
        var deviceTime = string.Format(CultureInfo.InvariantCulture,
            "{0}-{1:00}-{2:00} {3}:{4}:{5}",
            match.Groups[7].Value, month + 1, int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture),
            match.Groups[3].Value, match.Groups[4].Value, match.Groups[5].Value);
        return (deviceTime, match.Groups[6].Value);
    }

    private static bool ContainsIgnoreCase(string source, string needle)
        => source.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0;
}
