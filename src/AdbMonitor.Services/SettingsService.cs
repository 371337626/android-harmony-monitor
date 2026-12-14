using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using AdbMonitor.Core;

namespace AdbMonitor.Services;

/// <summary>
/// 运行时设置的唯一事实来源；Changed 事件携带 {key: 新值} 增量。
/// 规则：不存在文件→默认值；JSON 损坏→原文件另存 .corrupt-时间戳 供诊断，回退默认；
/// 缺字段→默认补齐；非法值→该字段回退默认（对应 services/settings_service.py）。
/// </summary>
public sealed class SettingsService
{
    public static readonly int[] MonitorIntervals = AppConfig.MonitorIntervalChoices;
    public static readonly int[] HistoryIntervals = AppConfig.HistoryIntervalChoices;
    public static readonly int[] HistoryMaxChoices = AppConfig.HistoryMaxChoices;
    public static readonly string[] Themes = AppConfig.ThemeChoices;

    private static readonly string[] ThresholdKeys =
    {
        "cpu_warning", "cpu_critical", "memory_warning", "memory_critical",
        "cpu_temp_warning", "cpu_temp_critical", "gpu_temp_warning", "gpu_temp_critical",
        "battery_warning", "battery_critical",
    };
    private static readonly string[] PercentKeys = { "cpu", "memory" };
    private static readonly string[] TempKeys = { "cpu_temp", "gpu_temp" };

    private readonly string? _path;
    private Dictionary<string, object> _values;
    private readonly object _lock = new();

    /// <summary>设置变更事件；参数为真正发生变化的 key→新值。</summary>
    public event Action<Dictionary<string, object>>? Changed;

    public SettingsService(string? path = null)
    {
        // path=null 表示内存模式（测试用），不落盘
        _path = path ?? AppConfig.HistorySettingsPath;
        _values = new Dictionary<string, object>(AppConfig.DefaultSettings);
        Load();
    }

    public object Get(string key) { lock (_lock) return _values[key]; }
    public int GetInt(string key) => Convert.ToInt32(Get(key), CultureInfo.InvariantCulture);
    public bool GetBool(string key) => Convert.ToBoolean(Get(key));
    public string GetString(string key) => Convert.ToString(Get(key), CultureInfo.InvariantCulture) ?? "";

    public Dictionary<string, object> All()
    {
        lock (_lock) return new Dictionary<string, object>(_values);
    }

    /// <summary>校验并合并；保存；返回真正发生变化的 key→新值。非法值抛 ArgumentException。</summary>
    public Dictionary<string, object> Update(Dictionary<string, object> patch)
    {
        Dictionary<string, object> validated, changed;
        lock (_lock)
        {
            var merged = new Dictionary<string, object>(_values);
            foreach (var (k, v) in patch) merged[k] = v;
            validated = Validate(merged);
            changed = new Dictionary<string, object>();
            foreach (var (k, v) in validated)
                if (!_values.TryGetValue(k, out var old) || !Equals(old, v))
                    changed[k] = v;
            if (changed.Count > 0)
            {
                foreach (var (k, v) in validated) _values[k] = v;
                Save();
            }
        }
        if (changed.Count > 0) Changed?.Invoke(changed);
        return changed;
    }

    public Dictionary<string, object> ResetToDefaults()
        => Update(new Dictionary<string, object>(AppConfig.DefaultSettings));

    public static Dictionary<string, object> Defaults()
        => new(AppConfig.DefaultSettings);

    private Dictionary<string, object> Validate(Dictionary<string, object> data)
    {
        var outDict = new Dictionary<string, object>();

        var theme = Convert.ToString(data.GetValueOrDefault("theme", "light"), CultureInfo.InvariantCulture) ?? "light";
        if (Array.IndexOf(Themes, theme) < 0)
            throw new ArgumentException($"未知主题：{theme}");
        outDict["theme"] = theme;

        outDict["monitor_interval"] = Choice("实时刷新间隔",
            Convert.ToInt32(data.GetValueOrDefault("monitor_interval"), CultureInfo.InvariantCulture), MonitorIntervals);
        outDict["history_interval"] = Choice("历史采样间隔",
            Convert.ToInt32(data.GetValueOrDefault("history_interval"), CultureInfo.InvariantCulture), HistoryIntervals);
        outDict["history_max_records"] = Choice("每设备最大记录",
            Convert.ToInt32(data.GetValueOrDefault("history_max_records"), CultureInfo.InvariantCulture), HistoryMaxChoices);
        outDict["history_enabled"] = Convert.ToBoolean(data.GetValueOrDefault("history_enabled", false));

        foreach (var metric in PercentKeys)
        {
            var warn = Threshold($"{metric}_warning", data, 0, 100);
            var crit = Threshold($"{metric}_critical", data, 0, 100);
            CheckOrder(metric, warn, crit, percent: true);
            outDict[$"{metric}_warning"] = warn;
            outDict[$"{metric}_critical"] = crit;
        }
        foreach (var metric in TempKeys)
        {
            var warn = Threshold($"{metric}_warning", data, 30, 120);
            var crit = Threshold($"{metric}_critical", data, 30, 120);
            // 温度 80=警告线 < 90=告警线
            CheckOrder(metric, warn, crit, percent: false);
            outDict[$"{metric}_warning"] = warn;
            outDict[$"{metric}_critical"] = crit;
        }

        // 电池方向相反：电量越低越坏，所以警告阈值必须高于告警阈值
        {
            var warn = Threshold("battery_warning", data, 0, 100);
            var crit = Threshold("battery_critical", data, 0, 100);
            if (warn <= crit)
                throw new ArgumentException("电池警告阈值必须高于告警阈值（默认 30% > 10%）");
            outDict["battery_warning"] = warn;
            outDict["battery_critical"] = crit;
        }

        outDict["adb_path"] = Convert.ToString(data.GetValueOrDefault("adb_path", ""), CultureInfo.InvariantCulture)?.Trim() ?? "";

        // HarmonyOS / HDC 配置
        outDict["hdc_enabled"] = Convert.ToBoolean(data.GetValueOrDefault("hdc_enabled", true));
        outDict["hdc_path"] = Convert.ToString(data.GetValueOrDefault("hdc_path", ""), CultureInfo.InvariantCulture)?.Trim() ?? "";
        outDict["hdc_address"] = Convert.ToString(data.GetValueOrDefault("hdc_address", ""), CultureInfo.InvariantCulture)?.Trim() ?? "";
        outDict["hdc_targets"] = NormalizeTargetList(
            Convert.ToString(data.GetValueOrDefault("hdc_targets", ""), CultureInfo.InvariantCulture));

        return outDict;
    }

    /// <summary>
    /// 已知 HDC 网络目标列表归一：只保留 host:port 形状、去重、按序输出。
    /// 列表会被程序自动回写，脏值（手改 JSON、半截地址）不能让它下次启动去 tconn 乱串。
    /// </summary>
    private static string NormalizeTargetList(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var kept = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var token in raw.Split(new[] { ',', ';', ' ', '\t', '\r', '\n' },
                     StringSplitOptions.RemoveEmptyEntries))
        {
            if (IsHostPort(token)) kept.Add(token);
        }
        return string.Join(",", kept);
    }

    private static bool IsHostPort(string token)
    {
        var colon = token.LastIndexOf(':');
        if (colon <= 0 || colon == token.Length - 1) return false;
        var host = token.Substring(0, colon);
        var port = token.Substring(colon + 1);
        foreach (var c in host)
        {
            if (char.IsLetterOrDigit(c) || c == '.' || c == '-' || c == '_') continue;
            return false;
        }
        if (port.Length > 5) return false;
        foreach (var c in port)
            if (!char.IsDigit(c)) return false;
        return true;
    }

    private static int Choice(string label, int raw, int[] allowed)
    {
        if (Array.IndexOf(allowed, raw) < 0)
            throw new ArgumentException($"{label}只能取 [{string.Join(", ", allowed)}]，收到 {raw}");
        return raw;
    }

    private static int Threshold(string key, Dictionary<string, object> data, int lo, int hi)
    {
        var value = Convert.ToInt32(data.GetValueOrDefault(key), CultureInfo.InvariantCulture);
        if (value < lo || value > hi)
            throw new ArgumentException($"{key}必须在 {lo}~{hi} 之间");
        return value;
    }

    private static void CheckOrder(string metric, int warn, int crit, bool percent)
    {
        if (warn >= crit)
            throw new ArgumentException(percent
                ? "警告阈值必须低于告警阈值"
                : "告警温度必须低于警告温度");
    }

    private void Load()
    {
        if (string.IsNullOrEmpty(_path)) return;
        Dictionary<string, object> data;
        try
        {
            var json = File.ReadAllText(_path!);
            data = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json) is { } el
                ? ToObjectDict(el)
                : new Dictionary<string, object>();
        }
        catch (FileNotFoundException) { return; }
        catch (Exception exc)
        {
            PreserveCorrupt(exc);
            return;
        }
        if (data.Count == 0) return;

        // 只接收认识的 key；先整体校验；某字段非法时单独回退默认，不连累其他字段
        var merged = new Dictionary<string, object>(AppConfig.DefaultSettings);
        foreach (var key in AppConfig.DefaultSettings.Keys)
            if (data.ContainsKey(key)) merged[key] = data[key];
        try
        {
            _values = Validate(merged);
            return;
        }
        catch (ArgumentException) { }

        _values = new Dictionary<string, object>(AppConfig.DefaultSettings);
        foreach (var (key, raw) in data)
        {
            if (!_values.ContainsKey(key)) continue;
            var trial = new Dictionary<string, object>(_values) { [key] = raw };
            try
            {
                _values[key] = Validate(trial)[key];
            }
            catch (ArgumentException)
            {
                // 该字段非法，保持默认
            }
        }
    }

    private static Dictionary<string, object> ToObjectDict(Dictionary<string, JsonElement> el)
    {
        var result = new Dictionary<string, object>();
        foreach (var (k, v) in el)
        {
            switch (v.ValueKind)
            {
                case JsonValueKind.String: result[k] = v.GetString()!; break;
                case JsonValueKind.Number: result[k] = v.GetInt32(); break;
                case JsonValueKind.True: result[k] = true; break;
                case JsonValueKind.False: result[k] = false; break;
            }
        }
        return result;
    }

    private void PreserveCorrupt(Exception exc)
    {
        // 损坏文件另存，绝不静默删除
        try
        {
            var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            var backup = $"{_path}.corrupt-{stamp}";
            File.Copy(_path!, backup, overwrite: true);
            Console.Error.WriteLine($"[settings] 配置损坏已另存：{backup}（{exc.Message}），使用默认值");
        }
        catch (Exception)
        {
            Console.Error.WriteLine($"[settings] 配置损坏且无法备份（{exc.Message}），使用默认值");
        }
    }

    private void Save()
    {
        if (string.IsNullOrEmpty(_path)) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var json = JsonSerializer.Serialize(_values, new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            });
            File.WriteAllText(_path!, json);
        }
        catch (Exception exc)
        {
            Console.Error.WriteLine($"[settings] 保存失败：{exc.Message}");
        }
    }
}
