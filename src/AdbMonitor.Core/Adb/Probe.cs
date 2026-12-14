using System;

namespace AdbMonitor.Core.Adb;

/// <summary>
/// 下发到设备的命令统一打探针标记。排行与统计据此识别"这是监控程序自己跑的进程"，
/// 不再靠猜命令文本。`:` 是 POSIX 空命令，参数只进 argv、不影响执行；
/// 实测 `: @ADBMON@; echo ok` 正常，且 top 的 NAME 列会完整打印命令行。
/// </summary>
public static class Probe
{
    public const string Marker = "@ADBMON@";

    private const string Prefix = ": " + Marker + "; ";

    /// <summary>给命令加标记；已带标记的原样返回（幂等）。</summary>
    public static string Mark(string command)
        => command.Contains(Marker, StringComparison.Ordinal) ? command : Prefix + command;
}
