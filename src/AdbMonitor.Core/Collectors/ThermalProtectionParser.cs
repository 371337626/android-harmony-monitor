using System;
using AdbMonitor.Core.Models;

namespace AdbMonitor.Core.Collectors;

/// <summary>
/// 过热保护温度采集（对应 collectors/thermal_protection.py）。
/// 只接受 Android thermal zone trip point 中明确标注为热保护/关机/严重的阈值，
/// 取其中最高温度。无法可靠获取返回 null。
/// </summary>
public static class ThermalProtectionParser
{
    // trip point 类型中属于"硬件过热保护/热关机"的关键字（小写子串匹配）
    private static readonly string[] ProtectionTokens =
        { "shutdown", "hot", "critical", "overheat", "thermal_shutdown" };

    // 一次 shell 导出全部 trip point：zone|idx|type|temp
    // 序号必须从文件名 trip_point_<idx>_type 剥前后缀得到；曾用 ${t##*_} 贪婪剥到最后一个
    // 下划线，恒得 "type"，于是去 cat 不存在的 trip_point_type_temp，温度列永远为空，
    // 解析端整批丢弃（Android 与鸿蒙同时取不到保护阈值）。glob 未命中时 $t 是字面量，须 -e 守卫。
    public const string ShellCommand =
        "for z in /sys/class/thermal/thermal_zone[0-9]*; do " +
        "zn=${z##*/}; " +
        "for t in $z/trip_point_*_type; do " +
        "if [ -e $t ]; then " +
        "n=${t##*/}; n=${n#trip_point_}; n=${n%_type}; " +
        "echo \"$zn|$n|$(cat $t)|$(cat $z/trip_point_${n}_temp)\"; " +
        "fi; " +
        "done; done";

    /// <summary>解析 trip point 输出；每行格式：zone|trip_index|type|temp_milli。</summary>
    public static ThermalProtection? ParseTripPoints(string text)
    {
        double? best = null;
        var bestSource = "";
        foreach (var line in text.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0) continue;
            var parts = trimmed.Split('|');
            if (parts.Length != 4) continue;
            var zone = parts[0];
            var ptype = parts[2].Trim();
            var ptypeL = ptype.ToLowerInvariant();
            if (!ContainsAny(ptypeL, ProtectionTokens)) continue;
            if (!int.TryParse(parts[3].Trim(), out var raw)) continue;
            double value = raw;
            if (Math.Abs(raw) > 1000) value = raw / 1000.0;
            if (value < 30.0 || value > 150.0) continue;
            if (best == null || value > best)
            {
                best = value;
                bestSource = $"{zone}:{ptype}";
            }
        }
        return best == null ? null : new ThermalProtection(best, bestSource);
    }

    private static bool ContainsAny(string text, string[] tokens)
    {
        foreach (var t in tokens)
            if (text.Contains(t)) return true;
        return false;
    }
}
