using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using AdbMonitor.Core.Models;

namespace AdbMonitor.Core.Collectors;

public class MemorySampleError : Exception
{
    public MemorySampleError(string message) : base(message) { }
}

/// <summary>内存采集（对应 collectors/memory.py）。</summary>
public class MemoryCollector
{
    private static readonly Regex KbPattern = new(@"(\d+)", RegexOptions.Compiled);

    public MemoryInfo Collect(string text)
    {
        var values = new Dictionary<string, string>();
        foreach (var line in text.Split('\n'))
        {
            var idx = line.IndexOf(':');
            if (idx < 0) continue;
            values[line.Substring(0, idx).Trim()] = line.Substring(idx + 1).Trim();
        }

        long KiloBytes(string name)
        {
            values.TryGetValue(name, out var raw);
            var match = KbPattern.Match(raw ?? "");
            if (!match.Success)
                throw new MemorySampleError($"/proc/meminfo 缺少 {name}");
            return long.Parse(match.Groups[1].Value);
        }

        var totalKb = KiloBytes("MemTotal");
        var freeKb = KiloBytes("MemFree");
        var availableKb = KiloBytes("MemAvailable");
        if (totalKb <= 0)
            throw new MemorySampleError("MemTotal 非法");

        var totalMb = totalKb / 1024.0;
        var freeMb = freeKb / 1024.0;
        var availableMb = availableKb / 1024.0;
        var usagePercent = (totalKb - availableKb) * 100.0 / totalKb;

        return new MemoryInfo(
            Math.Round(totalMb, 1),
            Math.Round(availableMb, 1),
            Math.Round(freeMb, 1),
            Math.Round(Math.Clamp(usagePercent, 0.0, 100.0), 1));
    }
}
