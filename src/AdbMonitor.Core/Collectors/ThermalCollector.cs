using System;
using System.Collections.Generic;
using System.Linq;
using AdbMonitor.Core.Models;

namespace AdbMonitor.Core.Collectors;

/// <summary>温度采集（对应 collectors/thermal.py）。</summary>
public class ThermalCollector
{
    // 一次 shell 调用导出全部 zone，格式：序号|type|temp
    public const string ShellCommand =
        "for d in /sys/class/thermal/thermal_zone[0-9]*; " +
        "do n=${d##*thermal_zone}; " +
        "echo \"$n|$(cat $d/type)|$(cat $d/temp)\"; done";

    // 卡片标准槽位的匹配规则（大小写不敏感子串，按 zone 序号先到先得）
    private static readonly (string Field, string[] Tokens)[] TemperatureRules =
    {
        ("cpu_l", new[]
        {
            "cpul", "cpu_l", "cpu-l", "cpu-thermal-0",
            "cpuss", "cpu-1-0", "cpu-1-1", "cpu-1-2", "cpu-1-3",
            "soc-thermal", "soc_thermal", "soc thermal",
        }),
        ("cpu_m", new[] { "cpum", "cpu_m", "cpu-m", "cpu-thermal-1" }),
        ("gpu", new[] { "gpu" }),
        ("ddr", new[] { "ddr" }),
        ("battery", new[] { "battery" }),
        // case_therm（实测 30°C）是外壳温度传感器，与 skin_zone 同义，归到机身槽位，不另开一行
        ("skin", new[] { "skin", "case_therm", "case-therm" }),
    };

    /// <summary>
    /// 后加的部件槽位。取**最热**的一颗而不是先到先得：一个部件在本平台常有多颗传感器
    /// （部分设备同时有 rf-pa1-therm-usr 101.3°C 与 pa-therm0-usr 32.2°C，摄像头有 camera-therm-usr 82.0°C
    /// 与三颗 camera-low*/usr 34.8°C），先到先得会把最烫的那颗读成常温，健康判断就废了。
    /// 排在主规则之后，不能抢走 cpu_l/cpu_m/gpu/ddr/battery/skin 已经认领的 zone。
    /// </summary>
    private static readonly (string Field, string[] Tokens)[] PartSlotRules =
    {
        ("cpu_b", new[] { "cpub", "cpu_b", "cpu-thermal-2" }),
        ("pa", new[] { "pa-therm", "pa_therm", "rf-pa", "hepta" }),
        ("camera", new[] { "camera" }),
        ("emmc", new[] { "emmc", "ufs-therm" }),
        ("wlan", new[] { "wlan" }),
    };

    // 超出该物理范围的读数视为无效（常见无效值 -1/-127000），不参与槽位映射
    private const double ValidRangeMin = -40.0;
    private const double ValidRangeMax = 200.0;

    /// <summary>52000 -&gt; 52.0；设备已按摄氏度返回时（52）保持 52.0；浮点文本（52.5）保留原值。</summary>
    public static double? ScaleTemperature(string raw)
    {
        raw = raw.Trim();
        if (raw.Length == 0) return null;
        double dvalue;
        if (int.TryParse(raw, out var value))
        {
            dvalue = value;
        }
        else
        {
            // 部分设备返回 "52.5" 等浮点文本，保留小数位
            if (!double.TryParse(raw, out dvalue)) return null;
        }
        if (Math.Abs(dvalue) > 1000) dvalue = dvalue / 1000.0;
        if (dvalue < ValidRangeMin || dvalue > ValidRangeMax) return null;
        return Math.Round(dvalue, 1);
    }

    /// <summary>纯数字文本（用于三行兼容格式的定界校验）。</summary>
    private static bool IsNumeric(string value)
        => double.TryParse(value, out _);

    public static List<ThermalZone> ParseZones(string text)
    {
        var rows = new List<(int Index, string Type, string Raw)>();
        // 兼容两种采集输出：
        //  主格式（Android 与鸿蒙共用）：每行 "index|type|temp"
        //  兼容格式（其他 hdc 版本把引号吃掉时的退化形态）：每 zone 三行 "index"/"type"/"temp"
        var lines = text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        if (lines.Any(l => l.Contains('|')))
        {
            foreach (var line in lines)
            {
                if (!line.Contains('|')) continue;
                var parts = line.Split('|', 3);
                if (parts.Length != 3) continue;
                if (!int.TryParse(parts[0], out var index)) continue;
                rows.Add((index, parts[1].Trim(), parts[2]));
            }
        }
        else
        {
            for (var i = 0; i + 2 < lines.Count; i += 3)
            {
                // 三行格式没有行内定界符：一旦某组首行不是序号，说明上面有 zone 的
                // type 或 temp 为空被过滤掉，其后所有组都会整体错位，此时停止而不是继续错配。
                if (!int.TryParse(lines[i], out var index)) break;
                if (IsNumeric(lines[i + 1]) || !IsNumeric(lines[i + 2])) break;
                rows.Add((index, lines[i + 1], lines[i + 2]));
            }
        }
        var msm8953Layout = rows.Any(row => row.Type.Equals("pm8953_tz", StringComparison.OrdinalIgnoreCase))
            && rows.Any(row => row.Type.Equals("tsens_tz_sensor15", StringComparison.OrdinalIgnoreCase));
        var zones = rows.Select(row => new ThermalZone(
            row.Index,
            row.Type,
            ScaleZoneTemperature(row.Type, row.Raw, msm8953Layout))).ToList();
        zones.Sort((a, b) => a.Zone.CompareTo(b.Zone));
        return zones;
    }

    private static double? ScaleZoneTemperature(string type, string raw, bool msm8953Layout)
    {
        if (msm8953Layout
            && type.StartsWith("tsens_tz_sensor", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(raw.Trim(), out var value)
            && Math.Abs(value) is > 200 and <= 2000)
        {
            return Math.Round(value / 10.0, 1);
        }
        return ScaleTemperature(raw);
    }

    public (TemperatureInfo Temperatures, List<ThermalZone> Zones) Collect(string text)
    {
        var zones = ParseZones(text);
        var temperatures = new TemperatureInfo();

        // 槽位按规则顺序填充；同一槽位有多个候选 zone 时按实名优先、再按 zone 序号。
        // 依据（实测）：battery_zone=57393 是与 cpul_thermal_zone 同值的治理用虚拟 zone，
        // axp2202-battery=30000 才是电池本体（/sys/class/power_supply/axp2202-battery/temp=300 交叉验证）。
        // 只按序号先到先得会把电池温度读成 CPU 温度。
        foreach (var (field, tokens) in TemperatureRules)
        {
            if (FieldValue(temperatures, field) != null) continue;
            var best = -1;
            var bestRank = int.MaxValue;
            for (var i = 0; i < zones.Count; i++)
            {
                var zone = zones[i];
                if (zone.Mapped || zone.TempC == null) continue;
                var lowered = zone.Type.ToLowerInvariant();
                if (!tokens.Any(t => lowered.Contains(t))) continue;
                var rank = SpecificityRank(zone.Type);
                if (rank >= bestRank) continue;
                bestRank = rank;
                best = i;
            }
            if (best < 0) continue;
            SetField(temperatures, field, zones[best].TempC!.Value);
            zones[best] = zones[best] with { Mapped = true };
        }
        // 部件槽位：同部件多颗传感器取最热，全部候选都标 Mapped，避免再被后面的槽位抢走
        foreach (var (field, tokens) in PartSlotRules)
        {
            if (FieldValue(temperatures, field) != null) continue;
            var candidates = new List<int>();
            for (var i = 0; i < zones.Count; i++)
            {
                if (zones[i].Mapped || zones[i].TempC == null) continue;
                var lowered = zones[i].Type.ToLowerInvariant();
                if (tokens.Any(t => lowered.Contains(t))) candidates.Add(i);
            }
            if (candidates.Count == 0) continue;
            SetField(temperatures, field, candidates.Max(index => zones[index].TempC!.Value));
            foreach (var index in candidates)
                zones[index] = zones[index] with { Mapped = true };
        }
        // MSM8953 使用通用 TSENS 名称，按该平台 DTS 的固定 sensor alias 聚合温度。
        if (zones.Any(zone => zone.Type.Equals("pm8953_tz", StringComparison.OrdinalIgnoreCase))
            && zones.Any(zone => zone.Type.Equals("tsens_tz_sensor15", StringComparison.OrdinalIgnoreCase)))
        {
            MapMsm8953Field(temperatures, zones, "cpu_l", 9, 10, 11, 12);
            MapMsm8953Field(temperatures, zones, "cpu_m", 4, 5, 6, 7);
            MapMsm8953Field(temperatures, zones, "gpu", 15);
        }
        return (temperatures, zones);
    }

    /// <summary>
    /// 候选优先级：不以 _zone 结尾的多为驱动实名（axp2202-battery、pmic-battery），
    /// 以 _zone 结尾的多为 thermal-framework 泛名/虚拟 zone（battery_zone、cpul_idle_zone）。
    /// </summary>
    private static int SpecificityRank(string type)
        => type.EndsWith("_zone", StringComparison.OrdinalIgnoreCase) ? 1 : 0;

    private static void MapMsm8953Field(
        TemperatureInfo temperatures,
        List<ThermalZone> zones,
        string field,
        params int[] sensorIds)
    {
        if (FieldValue(temperatures, field) != null) return;
        var candidates = new List<int>();
        for (var i = 0; i < zones.Count; i++)
        {
            const string prefix = "tsens_tz_sensor";
            var type = zones[i].Type;
            if (!type.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                || !int.TryParse(type[prefix.Length..], out var sensorId)
                || !sensorIds.Contains(sensorId)
                || zones[i].TempC == null)
                continue;
            candidates.Add(i);
        }
        if (candidates.Count == 0) return;
        SetField(temperatures, field, candidates.Max(index => zones[index].TempC!.Value));
        foreach (var index in candidates)
            zones[index] = zones[index] with { Mapped = true };
    }

    private static double? FieldValue(TemperatureInfo t, string field) => field switch
    {
        "cpu_l" => t.CpuL,
        "cpu_m" => t.CpuM,
        "cpu_b" => t.CpuB,
        "gpu" => t.Gpu,
        "ddr" => t.Ddr,
        "battery" => t.Battery,
        "skin" => t.Skin,
        "pa" => t.Pa,
        "camera" => t.Camera,
        "emmc" => t.Emmc,
        "wlan" => t.Wlan,
        _ => null,
    };

    private static void SetField(TemperatureInfo t, string field, double value)
    {
        switch (field)
        {
            case "cpu_l": t.CpuL = value; break;
            case "cpu_m": t.CpuM = value; break;
            case "cpu_b": t.CpuB = value; break;
            case "gpu": t.Gpu = value; break;
            case "ddr": t.Ddr = value; break;
            case "battery": t.Battery = value; break;
            case "skin": t.Skin = value; break;
            case "pa": t.Pa = value; break;
            case "camera": t.Camera = value; break;
            case "emmc": t.Emmc = value; break;
            case "wlan": t.Wlan = value; break;
        }
    }
}
