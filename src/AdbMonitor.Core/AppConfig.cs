using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace AdbMonitor.Core;

/// <summary>全局配置常量（对应原 config.py）。</summary>
public static class AppConfig
{
    // 可通过环境变量 ADB_PATH 指定 adb 可执行文件，默认从 PATH 查找
    public static string AdbPath => Environment.GetEnvironmentVariable("ADB_PATH") ?? "adb";

    public const int AdbTimeoutSeconds = 8;
    public const double MonitorIntervalSeconds = 2.0;
    // 后台轮询 adb devices -l 的周期，用于感知掉线/上线
    public const double DevicePollIntervalSeconds = 5.0;
    // 首轮 CPU 双采样间隔
    public const double CpuSampleGapSeconds = 0.5;
    // 关闭时等待 Worker 退出的最长时间
    public const double WorkerJoinTimeoutSeconds = 5.0;

    public const int ExecutorMaxWorkers = 16;
    public const int CardMinWidth = 300;
    public const int CardReflowMaxColumns = 6;

    // ---------- 历史记录 ----------
    public const int HistoryIntervalSeconds = 5;   // 历史采样间隔
    public const int MaxHistoryPoints = 1000;      // 每设备最大历史条数
    public static string HistoryDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".adb_monitor");
    public static string HistoryDbPath => Path.Combine(HistoryDir, "history.db");
    public static string HistorySettingsPath => Path.Combine(HistoryDir, "settings.json");

    // ---------- 告警阈值（进入阈值） ----------
    public const int CpuWarning = 70;
    public const int CpuCritical = 85;
    public const int MemoryWarning = 70;
    public const int MemoryCritical = 85;
    // 温度：80°C=警告线，90°C=告警线
    public const int CpuTempWarning = 80;
    public const int CpuTempCritical = 90;
    public const int GpuTempWarning = 80;
    public const int GpuTempCritical = 90;
    // 电池方向相反：数值越低越坏，30%=警告线，10%=告警线
    public const int BatteryWarning = 30;
    public const int BatteryCritical = 10;

    // ---------- 设置中心默认值 ----------
    public static readonly Dictionary<string, object> DefaultSettings = new()
    {
        ["theme"] = "dark",
        ["monitor_interval"] = 2,
        ["history_enabled"] = false,
        ["history_interval"] = HistoryIntervalSeconds,
        ["history_max_records"] = MaxHistoryPoints,
        ["cpu_warning"] = CpuWarning,
        ["cpu_critical"] = CpuCritical,
        ["memory_warning"] = MemoryWarning,
        ["memory_critical"] = MemoryCritical,
        ["cpu_temp_warning"] = CpuTempWarning,
        ["cpu_temp_critical"] = CpuTempCritical,
        ["gpu_temp_warning"] = GpuTempWarning,
        ["gpu_temp_critical"] = GpuTempCritical,
        ["battery_warning"] = BatteryWarning,
        ["battery_critical"] = BatteryCritical,

        ["adb_path"] = "",

        // HarmonyOS / HDC 接入
        ["hdc_enabled"] = true,   // 默认启用 HDC 扫描；找不到 hdc.exe 时自动静默降级
        ["hdc_path"] = "",        // 空=自动发现（DevEco SDK / PATH）
        ["hdc_address"] = "",     // 可选：HarmonyOS 网络设备 ip:port，连接入口使用
        ["hdc_targets"] = "",     // 自动维护的已知网络目标（CSV），重启后据此自动 tconn
    };

    // 设置界面允许的离散取值
    public static readonly int[] MonitorIntervalChoices = { 1, 2, 3, 5, 10 };
    public static readonly int[] HistoryIntervalChoices = { 2, 5, 10, 30, 60 };
    public static readonly int[] HistoryMaxChoices = { 500, 1000, 2000, 5000, 10000 };
    public static readonly string[] ThemeChoices = { "system", "light", "dark" };

    public static Dictionary<string, object> LoadAppSettings()
    {
        try
        {
            var text = File.ReadAllText(HistorySettingsPath);
            var data = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(text);
            var merged = new Dictionary<string, object>(DefaultSettings);
            if (data != null)
            {
                foreach (var (key, value) in data)
                {
                    if (!merged.ContainsKey(key)) continue;
                    switch (value.ValueKind)
                    {
                        case JsonValueKind.String: merged[key] = value.GetString()!; break;
                        case JsonValueKind.Number: merged[key] = value.GetInt32(); break;
                        case JsonValueKind.True: merged[key] = true; break;
                        case JsonValueKind.False: merged[key] = false; break;
                    }
                }
            }
            return merged;
        }
        catch (Exception)
        {
            return new Dictionary<string, object>(DefaultSettings);
        }
    }

    public static void SaveAppSettings(Dictionary<string, object> data)
    {
        try
        {
            Directory.CreateDirectory(HistoryDir);
            var json = JsonSerializer.Serialize(data, new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            });
            File.WriteAllText(HistorySettingsPath, json);
        }
        catch (Exception)
        {
            // 配置写失败不影响主流程（磁盘只读等）
        }
    }
}
