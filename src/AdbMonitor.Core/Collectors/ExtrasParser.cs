using System;
using System.Collections.Generic;
using AdbMonitor.Core.Models;

namespace AdbMonitor.Core.Collectors;

/// <summary>电池/屏幕摘要采集（对应 collectors/extras.py）。</summary>
public static class ExtrasParser
{
    // 一次 adb shell 合并电池与屏幕读取，避免监控周期内的命令数膨胀
    public const string ExtrasCommand =
        "echo __BATT__; dumpsys battery; " +
        "echo __SCREEN__; " +
        "dumpsys power | grep -m1 'mWakefulness='; " +
        "dumpsys window | grep -m1 -E 'mShowingLockscreen|mDreamingLockscreen'; " +
        // 兼容两种格式：Android 15 "fps=60.0"，老版本 "60.0 fps"
        "dumpsys display | grep -m1 -oE 'fps=[0-9.]+|[0-9]+(\\.[0-9]+)? fps'; " +
        "wm size; wm density; " +
        // 亮度必须分段：screen_brightness 是 0–255 索引不是百分比，且部分机型该 setting 返回
        // null 或用 0–4095 值域，早先"反扫全文找 1–3 位纯数字行"会撞上上面的裸数字。
        // 上限取不到时由界面按默认 255 折算并标注（实测 screen_brightness_max 常为 null）。
        "echo @BRIT@; settings get system screen_brightness; " +
        "echo @BMAX@; settings get system screen_brightness_max; true";

    private static Dictionary<string, string> SplitSections(string text)
    {
        var sections = new Dictionary<string, string>();
        string? current = null;
        var buffer = new List<string>();
        foreach (var line in text.Split('\n'))
        {
            var stripped = line.Trim();
            if (stripped is "__BATT__" or "__SCREEN__")
            {
                if (current != null)
                    sections[current] = string.Join("\n", buffer);
                current = stripped;
                buffer.Clear();
            }
            else if (current != null)
            {
                buffer.Add(line);
            }
        }
        if (current != null)
            sections[current] = string.Join("\n", buffer);
        return sections;
    }

    /// <summary>返回 (BatteryInfo?, ScreenInfo?)；任何一段缺失都不影响另一段。</summary>
    public static (BatteryInfo? Battery, ScreenInfo? Screen) ParseExtras(string text)
    {
        var sections = SplitSections(text);
        BatteryInfo? battery = null;
        ScreenInfo? screen = null;

        var batteryText = sections.GetValueOrDefault("__BATT__", "");
        if (!string.IsNullOrWhiteSpace(batteryText))
        {
            var detail = DetailParser.ParseBattery(batteryText);
            if (detail.Level != null)
                battery = new BatteryInfo(detail.Level, detail.TemperatureC);
        }

        var screenText = sections.GetValueOrDefault("__SCREEN__", "");
        if (!string.IsNullOrWhiteSpace(screenText))
        {
            var detail = DetailParser.ParseDisplay(screenText);
            screen = new ScreenInfo(detail.Width, detail.Height, detail.RefreshRate, detail.Awake);
        }
        return (battery, screen);
    }
}
