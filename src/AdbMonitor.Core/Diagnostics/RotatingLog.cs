using System;
using System.IO;
using System.Text;

namespace AdbMonitor.Core.Diagnostics;

/// <summary>
/// 运行日志的唯一写盘出口：**有界、自清理**。
/// 早期实现是每轮 hdc 同步无条件 AppendAllText、永不清理，单文件实测长到 4.8MB（5.4 万行），
/// 除了占磁盘还让排查时根本翻不动。这里超过上限就原地只留尾部若干字节：
/// 既不产生 .1/.2 之类的堆积，也不会越写越大，同时最近一段的诊断信息仍然留着。
/// </summary>
public static class RotatingLog
{
    /// <summary>单个日志文件的软上限；超过即收缩到 <see cref="TailBytes"/>。</summary>
    public const long MaxBytes = 256 * 1024;
    public const long TailBytes = 96 * 1024;

    private static readonly object Gate = new();

    /// <summary>追加一行（自带换行）。日志失败绝不影响主流程。</summary>
    public static void AppendLine(string fileName, string line)
    {
        try
        {
            var path = Path.Combine(Path.GetTempPath(), fileName);
            lock (Gate)
            {
                ShrinkToTailIfNeeded(path);
                File.AppendAllText(path, line + Environment.NewLine, Encoding.UTF8);
            }
        }
        catch (Exception) { /* 写日志失败不影响功能 */ }
    }

    /// <summary>立即清空某个日志（界面/诊断入口可用）。</summary>
    public static void Clear(string fileName)
    {
        try { File.Delete(Path.Combine(Path.GetTempPath(), fileName)); } catch (Exception) { }
    }

    /// <summary>
    /// 只搬尾部：先按字节从末尾取一段，再丢掉可能被截断的首行——
    /// 半个汉字会解码成替换符，但那正好落在被丢掉的第一行里。
    /// </summary>
    private static void ShrinkToTailIfNeeded(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length <= MaxBytes) return;

        var keep = (long)Math.Min(TailBytes, info.Length);
        var buffer = new byte[keep];
        var read = 0;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read))
        {
            stream.Seek(stream.Length - keep, SeekOrigin.Begin);
            while (read < keep)
            {
                var got = stream.Read(buffer, read, (int)(keep - read));
                if (got <= 0) break;
                read += got;
            }
        }

        var text = Encoding.UTF8.GetString(buffer, 0, read);
        var firstNewLine = text.IndexOf('\n');
        if (firstNewLine >= 0 && firstNewLine < text.Length - 1)
            text = text[(firstNewLine + 1)..];

        var header = $"[adb-monitor] 日志超过 {MaxBytes / 1024}KB 上限，" +
                     $"已丢弃此前内容，仅保留尾部（清理于 {DateTime.Now:yyyy-MM-dd HH:mm:ss}）";
        // 收缩本身也要防失败：读出来的尾部为空时宁可留一条说明，不能把文件写成空壳还继续长
        File.WriteAllText(path, header + Environment.NewLine + text, Encoding.UTF8);
    }
}
