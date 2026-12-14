using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using AdbMonitor.Core.Models;

namespace AdbMonitor.Core.Collectors;

/// <summary>
/// 鸿蒙（部分厂商 SoC）CPU 频率与簇归属解析。
/// 这类设备没有 /sys/devices/system/cpu/cpufreq/policy*，但真机上仍可取到：
///   · 每簇 DVFS 频率表：/proc/device-tree/clusterN-opp-table/opp@&lt;hz&gt;（目录名即频率）
///   · 逻辑核 ↔ 簇：cpuN 的 of_node 给出 DT 节点，节点里 operating-points-v2 的 phandle
///     与 clusterN-opp-table/phandle 相等即同簇（实测 08/0b/0e 三组）
///   · 当前频率：/sys/kernel/debug/clk/clk_summary 的 cpu* 时钟 rate（需 debugfs 可读）
/// 取不到的项一律留 null，不用别的簇的值代填。
/// </summary>
public static class HarmonyCpuParser
{
    /// <summary>
    /// 一次 shell 取回 cpuinfo（架构 part）+ 核↔DT 节点↔opp phandle + 各簇 opp 表 + 当前时钟频率。
    /// 末尾 true 保证个别命令失败（如无 debugfs）时整体退出码仍为 0。
    /// </summary>
    public const string BundleCommand =
        "echo @CPUINFO@; cat /proc/cpuinfo; " +
        "echo @NODE@; for c in /sys/devices/system/cpu/cpu[0-9]*; do " +
        "n=$(readlink $c/of_node); n=${n##*/}; " +
        "echo ${c##*/} $n $(od -An -tx1 /proc/device-tree/cpus/$n/operating-points-v2) " +
        "cap=$(cat $c/cpu_capacity); done; " +
        "echo @OPP@; for d in /proc/device-tree/cluster*-opp-table; do " +
        "echo ${d##*/}=$(od -An -tx1 $d/phandle); ls $d; done; " +
        "echo @CLK@; grep -E \"^ *cpu[0-9]+ \" /sys/kernel/debug/clk/clk_summary " +
        "| sed -e \"s/  */ /g\" | cut -d\" \" -f2,6; true";

    private static readonly Regex OppEntry = new(@"^opp@(\d+)$", RegexOptions.Compiled);
    private static readonly Regex OppHeader = new(@"^(\S*opp-table)\s*=\s*(.*)$", RegexOptions.Compiled);
    private static readonly Regex HexBytes = new(@"\b[0-9a-fA-F]{2}\b", RegexOptions.Compiled);

    /// <summary>一簇：成员逻辑核、硬件最高频率、当前频率（未知为 null）。</summary>
    public sealed record Cluster(int? HardwareMaxMhz, int? CurrentMhz, List<int> Cores);

    public static List<CpuFreqInfo> Parse(string bundle)
    {
        if (string.IsNullOrWhiteSpace(bundle)) return new List<CpuFreqInfo>();
        var sections = SplitSections(bundle);

        // 1) 逻辑核 → CPU part（架构）
        var parts = new Dictionary<int, string>();
        foreach (var info in DetailParser.ParseCpuInfoParts(Join(sections, "@CPUINFO@")))
            parts[info.Core] = info.CpuPart;

        // 2) opp 表名 → phandle 数值；以及该表的频率档
        var tableByPhandle = new Dictionary<string, string>();
        var oppHzByTable = new Dictionary<string, List<long>>();
        string? currentTable = null;
        foreach (var line in sections.GetValueOrDefault("@OPP@", new List<string>()))
        {
            var header = OppHeader.Match(line);
            if (header.Success)
            {
                currentTable = header.Groups[1].Value;
                var handle = ParsePhandle(header.Groups[2].Value);
                if (handle != null) tableByPhandle[handle] = currentTable;
                oppHzByTable[currentTable] = new List<long>();
                continue;
            }
            if (currentTable == null) continue;
            var opp = OppEntry.Match(line);
            if (opp.Success && long.TryParse(opp.Groups[1].Value, out var hz))
                oppHzByTable[currentTable].Add(hz);
        }

        // 3) 逻辑核 → 所属 opp 表（经 DT 节点 phandle）
        var tableByCore = new Dictionary<int, string>();
        var coresByTable = new Dictionary<string, List<int>>();
        foreach (var line in sections.GetValueOrDefault("@NODE@", new List<string>()))
        {
            var tokens = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length < 2) continue;
            if (!tokens[0].StartsWith("cpu", StringComparison.Ordinal)
                || !int.TryParse(tokens[0].AsSpan(3), out var core)) continue;
            // 去掉节点名与 cap= 之后的部分即 phandle 字节串
            var hexPart = string.Join(" ", tokens.Skip(2)
                .TakeWhile(t => !t.StartsWith("cap=", StringComparison.Ordinal)));
            var handle = ParsePhandle(hexPart);
            if (handle == null || !tableByPhandle.TryGetValue(handle, out var table)) continue;
            tableByCore[core] = table;
            if (!coresByTable.TryGetValue(table, out var list))
                coresByTable[table] = list = new List<int>();
            list.Add(core);
        }

        // 4) 当前频率：只有各簇时钟读数完全一致时才可赋值——
        //    此时无论 clk 名与簇的对应顺序如何，每簇当前频率都是同一个值。
        var clkRates = new List<long>();
        foreach (var line in sections.GetValueOrDefault("@CLK@", new List<string>()))
        {
            var tokens = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length < 2 || !long.TryParse(tokens[1], out var hz) || hz <= 0) continue;
            clkRates.Add(hz);
        }
        long? uniformHz = clkRates.Count > 0 && clkRates.All(r => r == clkRates[0])
            ? clkRates[0] : null;

        // 5) 组装：每个逻辑核一条，硬件上限来自所属簇的 opp 表
        var allCores = parts.Keys
            .Concat(tableByCore.Keys)
            .Distinct()
            .OrderBy(c => c)
            .ToList();
        var result = new List<CpuFreqInfo>();
        foreach (var core in allCores)
        {
            int? hardwareMax = null;
            if (tableByCore.TryGetValue(core, out var table)
                && oppHzByTable.TryGetValue(table, out var hzList) && hzList.Count > 0)
                hardwareMax = (int)(hzList.Max() / 1_000_000);

            result.Add(new CpuFreqInfo(
                core,
                uniformHz == null ? null : (int)(uniformHz.Value / 1_000_000), // 当前频率
                null,                       // 最低频率：未取，不猜
                null,                       // 当前上限：无 cpufreq/热限依据，留空
                hardwareMax,                // 硬件上限：该簇 opp 表最大值
                "",                         // 调速器：无 cpufreq，不存在
                parts.TryGetValue(core, out var part) ? part : ""));
        }
        return result;
    }

    /// <summary>把 "00 00 00 08" 这样的字节串解析成十六进制 phandle 键。</summary>
    private static string? ParsePhandle(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var bytes = HexBytes.Matches(raw).Select(m => m.Value.ToLowerInvariant()).ToList();
        if (bytes.Count == 0) return null;
        var value = 0L;
        foreach (var b in bytes)
            value = (value << 8) | long.Parse(b, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return value <= 0 ? null : value.ToString(CultureInfo.InvariantCulture);
    }

    private static readonly Regex SectionMarker = new(@"^@(CPUINFO|NODE|OPP|CLK)@$", RegexOptions.Compiled);

    private static Dictionary<string, List<string>> SplitSections(string text)
    {
        var result = new Dictionary<string, List<string>>();
        var current = "@NONE@";
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            var marker = SectionMarker.Match(line);
            if (marker.Success)
            {
                current = marker.Groups[1].Value;
                if (!result.ContainsKey("@" + current + "@")) result["@" + current + "@"] = new List<string>();
                continue;
            }
            if (!result.TryGetValue("@" + current + "@", out var bucket))
                result["@" + current + "@"] = bucket = new List<string>();
            bucket.Add(line);
        }
        return result;
    }

    private static string Join(Dictionary<string, List<string>> sections, string mark)
        => string.Join("\n", sections.GetValueOrDefault(mark, new List<string>()));
}
