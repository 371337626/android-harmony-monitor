using System;
using System.Collections.Generic;
using System.Linq;

namespace AdbMonitor.Core.Adb;

/// <summary>adbd 设备连接状态。</summary>
public enum AdbState
{
    Connected,
    Offline,
    Unauthorized,
    Unknown,
}

/// <summary>adb devices -l 的一行记录。</summary>
public sealed record AdbDeviceRecord(
    string Serial,
    AdbState State,
    string Model = "",
    string Product = "",
    string TransportId = "");

/// <summary>解析 `adb devices -l` 输出（对应 adb/device.py）。</summary>
public static class AdbDeviceParser
{
    private static readonly Dictionary<string, AdbState> StateMap = new()
    {
        ["device"] = AdbState.Connected,
        ["offline"] = AdbState.Offline,
        ["unauthorized"] = AdbState.Unauthorized,
    };

    public static List<AdbDeviceRecord> ParseDevices(string output)
    {
        var records = new List<AdbDeviceRecord>();
        foreach (var rawLine in output.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith("List of devices") || line.StartsWith("*"))
                continue;

            var parts = line.Split((char[]?)null, System.StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;

            var serial = parts[0];
            var state = StateMap.TryGetValue(parts[1], out var s) ? s : AdbState.Unknown;
            var model = ""; var product = ""; var transport = "";
            for (var i = 2; i < parts.Length; i++)
            {
                var idx = parts[i].IndexOf(':');
                if (idx <= 0) continue;
                var key = parts[i].Substring(0, idx);
                var value = parts[i].Substring(idx + 1);
                switch (key)
                {
                    case "model": model = value; break;
                    case "product": product = value; break;
                    case "transport_id": transport = value; break;
                }
            }
            records.Add(new AdbDeviceRecord(serial, state, model, product, transport));
        }
        return records;
    }

    public static bool IsExplicitEmpty(string output)
        => !string.IsNullOrWhiteSpace(output)
           && output.Split('\n').Any(line => line.Trim().StartsWith("List of devices", StringComparison.Ordinal));
}
