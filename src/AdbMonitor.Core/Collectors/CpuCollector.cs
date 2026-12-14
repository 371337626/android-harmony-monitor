using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using AdbMonitor.Core.Models;

namespace AdbMonitor.Core.Collectors;

public class CpuSampleError : Exception
{
    public CpuSampleError(string message) : base(message) { }
}

/// <summary>CPU 采集：两次采样差值法，采样等待可被取消（对应 collectors/cpu.py）。</summary>
public class CpuCollector
{
    private readonly TimeSpan _gap;
    private Dictionary<string, long[]>? _previous;

    public CpuCollector(double? sampleGap = null)
    {
        _gap = TimeSpan.FromSeconds(sampleGap ?? AppConfig.CpuSampleGapSeconds);
    }

    public static Dictionary<string, long[]> ParseStat(string text)
    {
        var stats = new Dictionary<string, long[]>();
        foreach (var line in text.Split('\n'))
        {
            var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length == 0) continue;
            var name = fields[0];
            if (name != "cpu" && !Regex.IsMatch(name, @"^cpu\d+$")) continue;
            if (fields.Length < 6)  // name + 至少 5 个计数字段
                throw new CpuSampleError($"/proc/stat 行字段不足: {line}");
            var values = new long[fields.Length - 1];
            for (var i = 1; i < fields.Length; i++)
            {
                if (!long.TryParse(fields[i], out var v))
                    throw new CpuSampleError($"/proc/stat 计数字段非数字: {line}");
                values[i - 1] = v;
            }
            stats[name] = values;
        }
        if (!stats.ContainsKey("cpu"))
            throw new CpuSampleError("/proc/stat 缺少 cpu 汇总行");
        return stats;
    }

    public static double UsageBetween(long[] previous, long[] current)
    {
        // 字段顺序: user nice system idle iowait irq softirq steal ...
        var count = Math.Min(previous.Length, current.Length);
        long totalDelta = 0, idleDelta = 0;
        for (var i = 0; i < count; i++)
        {
            totalDelta += current[i] - previous[i];
            if (i == 3 || i == 4) idleDelta += current[i] - previous[i];
        }
        if (totalDelta <= 0) return 0.0;
        var value = (totalDelta - idleDelta) * 100.0 / totalDelta;
        return Math.Clamp(value, 0.0, 100.0);
    }

    /// <summary>返回 (总使用率, 各核心)；首轮返回 null 表示采样被取消。</summary>
    public (double Total, List<CpuCore> Cores)? Collect(Func<string> readStat, CancellationToken cancel = default)
    {
        var first = ParseStat(readStat());

        Dictionary<string, long[]> earlier;
        Dictionary<string, long[]> later;
        if (_previous == null)
        {
            if (cancel.WaitHandle.WaitOne(_gap))
                return null;
            later = ParseStat(readStat());
            earlier = first;
        }
        else
        {
            earlier = _previous;
            later = first;
        }

        var total = Math.Round(UsageBetween(earlier["cpu"], later["cpu"]), 1);
        var cores = new List<CpuCore>();
        foreach (var name in later.Keys.Where(k => k != "cpu").OrderBy(k => k))
        {
            if (earlier.TryGetValue(name, out var prev))
            {
                var coreIndex = int.Parse(name.Substring(3));
                cores.Add(new CpuCore(coreIndex, Math.Round(UsageBetween(prev, later[name]), 1)));
            }
        }

        // 保存最新一次快照，下一个周期与它做差（间隔即监控周期）
        _previous = later;
        return (total, cores);
    }
}
