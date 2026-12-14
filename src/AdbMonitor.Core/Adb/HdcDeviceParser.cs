using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace AdbMonitor.Core.Adb;

/// <summary>
/// 解析 `hdc list targets` 输出。
/// 典型形态（hdc 3.x）：
///   无设备：        [Empty]
///   网络设备在线：  192.0.2.13:5555
///   USB 设备在线：  DEMO_USB_DEVICE_01
///   离线设备：      192.0.2.13:5555 [Offline]
///   带连接标签：    [Connect]   192.0.2.13:5555
/// 不同小版本输出略有差异，解析器对状态标签做容错，不依赖固定列。
/// </summary>
public static class HdcDeviceParser
{
    // ip:port 形式的网络 target
    private static readonly Regex NetworkTarget =
        new(@"^\d{1,3}(?:\.\d{1,3}){3}:\d{2,5}$", RegexOptions.Compiled);

    // USB target：字母数字及 - _ 组成，长度 >= 4（排除 No/OK 等短词）
    private static readonly Regex UsbTarget =
        new(@"^[A-Za-z0-9][A-Za-z0-9_\-]{3,}$", RegexOptions.Compiled);

    // 真实 USB 序列号几乎都含数字（多为十六进制串），用于排除 devices/Ready 等纯字母英文词
    private static bool ContainsDigit(string token)
    {
        foreach (var c in token) if (char.IsDigit(c)) return true;
        return false;
    }

    public static List<TransportDeviceRecord> ParseTargets(string output)
    {
        var records = new List<TransportDeviceRecord>();
        if (string.IsNullOrWhiteSpace(output)) return records;

        foreach (var rawLine in output.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0) continue;

            // 纯提示/错误行
            if (line.Equals("[Empty]", StringComparison.OrdinalIgnoreCase)) continue;
            if (line.StartsWith("*", StringComparison.Ordinal)) continue;
            if (line.StartsWith("hdc", StringComparison.OrdinalIgnoreCase)
                && line.IndexOf("targets", StringComparison.OrdinalIgnoreCase) >= 0)
                continue;

            var lowered = line.ToLowerInvariant();

            // 无设备 / 就绪等提示文本（不同版本措辞不同：No devices、No targets、[Info]Ready）
            if (lowered.Contains("no target") || lowered.Contains("no device")
                || lowered.Contains("ready") || lowered.StartsWith("[info]"))
                continue;

            var state = AdbState.Connected;
            if (lowered.Contains("unauthor")) state = AdbState.Unauthorized;
            else if (lowered.Contains("offline")) state = AdbState.Offline;

            var target = ExtractTarget(line);
            if (target == null) continue;
            records.Add(new TransportDeviceRecord(target, state));
        }
        return records;
    }

    public static bool IsExplicitEmpty(string output)
    {
        if (string.IsNullOrWhiteSpace(output)) return false;
        var lines = output.Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.Length > 0)
            .ToList();
        if (lines.Count == 0) return false;
        return lines.All(line => line.Equals("[Empty]", StringComparison.OrdinalIgnoreCase)
            || line.Contains("no target", StringComparison.OrdinalIgnoreCase)
            || line.Contains("no device", StringComparison.OrdinalIgnoreCase)
            || line.StartsWith("[info]", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>从一行中提取 target 标识；剥离 [Connect]/[Offline] 等方括号标签。</summary>
    private static string? ExtractTarget(string line)
    {
        // 去掉所有 [xxx] 标签后再按空白拆分
        var cleaned = Regex.Replace(line, @"\[[^\]]*\]", " ");
        var tokens = cleaned.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        foreach (var token in tokens)
        {
            if (LooksLikeTarget(token)) return token;
        }

        // 兜底：若整行没有方括号标签，尝试第一个 token
        if (!line.Contains('[', StringComparison.Ordinal))
        {
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length > 0 && LooksLikeTarget(parts[0])) return parts[0];
        }
        return null;
    }

    private static bool LooksLikeTarget(string token)
    {
        if (string.IsNullOrEmpty(token)) return false;
        if (NetworkTarget.IsMatch(token)) return true;
        // USB 序列号通常较长且含数字；排除明显的英文短句（如 devices、Ready）
        if (UsbTarget.IsMatch(token) && token.Length >= 6 && ContainsDigit(token)) return true;
        return false;
    }
}
