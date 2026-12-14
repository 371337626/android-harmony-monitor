using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;

namespace AdbMonitor.Core.Adb;

public sealed record AdbPathResolution(string Path, string Source, string Version, string Error)
{
    public bool IsAvailable => !string.IsNullOrEmpty(Path) && string.IsNullOrEmpty(Error);
}

public static class AdbPathResolver
{
    public static AdbPathResolution Resolve(string? preferredPath = null)
        => Resolve(preferredPath, CancellationToken.None);

    public static AdbPathResolution Resolve(string? preferredPath, CancellationToken cancellationToken)
        => Resolve(preferredPath, Environment.GetEnvironmentVariable,
            AppContext.BaseDirectory,
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            path =>
            {
                using var runner = new AdbCommandRunner(path);
                return runner.Run(new[] { "version" }, timeout: 5);
            }, cancellationToken);

    public static AdbPathResolution Resolve(string? preferredPath,
        Func<string, string?> getEnvironmentVariable, string appDirectory,
        string localAppData, Func<string, string> readVersion,
        CancellationToken cancellationToken = default)
    {
        var manual = !string.IsNullOrWhiteSpace(preferredPath);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AdbPathResolution? failure = null;
        foreach (var (rawPath, source) in Candidates(preferredPath,
                     getEnvironmentVariable, appDirectory, localAppData))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (rawPath.Length == 0) continue;
            string path;
            try
            {
                path = System.IO.Path.GetFullPath(rawPath.Trim().Trim('"').Trim());
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
            {
                if (manual) return new("", source, "", $"ADB 路径无效：{error.Message}");
                continue;
            }
            if (!seen.Add(path)) continue;
            if (!File.Exists(path))
            {
                if (manual) return new(path, source, "", "指定的 adb.exe 不存在");
                continue;
            }

            try
            {
                var output = readVersion(path);
                cancellationToken.ThrowIfCancellationRequested();
                var version = Regex.Match(output.TrimStart('\uFEFF'),
                    @"^Android Debug Bridge version ([0-9]+(?:\.[0-9]+)+)\s*$",
                    RegexOptions.Multiline | RegexOptions.CultureInvariant);
                if (version.Success)
                    return new(path, source, version.Groups[1].Value, "");
                failure ??= new(path, source, "", "无法识别 ADB 版本输出");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception error) when (error is AdbError or IOException or UnauthorizedAccessException)
            {
                failure ??= new(path, source, "", error is AdbTimeout
                    ? "ADB 版本检测超时" : $"ADB 无法执行：{error.Message}");
            }
            if (manual) return failure!;
        }
        return failure ?? new("", "", "", "未找到 adb.exe，请选择路径或获取 Android SDK Platform-Tools");
    }

    private static IEnumerable<(string Path, string Source)> Candidates(string? preferredPath,
        Func<string, string?> getEnvironmentVariable, string appDirectory, string localAppData)
    {
        if (!string.IsNullOrWhiteSpace(preferredPath))
        {
            yield return (preferredPath, "用户设置");
            yield break;
        }

        var explicitPath = getEnvironmentVariable("ADB_PATH");
        if (!string.IsNullOrWhiteSpace(explicitPath))
            yield return (explicitPath, "ADB_PATH");

        foreach (var directory in (getEnvironmentVariable("PATH") ?? "").Split(
                     System.IO.Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = directory.Trim().Trim('"').Trim();
            if (trimmed.Length > 0)
                yield return (InDirectory(trimmed, "adb.exe"), "PATH");
        }

        foreach (var variable in new[] { "ANDROID_HOME", "ANDROID_SDK_ROOT" })
        {
            var sdk = getEnvironmentVariable(variable)?.Trim().Trim('"').Trim();
            if (!string.IsNullOrEmpty(sdk))
                yield return (InDirectory(sdk, System.IO.Path.Combine("platform-tools", "adb.exe")), variable);
        }

        if (!string.IsNullOrWhiteSpace(localAppData))
            yield return (InDirectory(localAppData, System.IO.Path.Combine("Android", "Sdk", "platform-tools", "adb.exe")), "默认 Android SDK");
        if (!string.IsNullOrWhiteSpace(appDirectory))
        {
            yield return (InDirectory(appDirectory, "adb.exe"), "应用目录");
            yield return (InDirectory(appDirectory, System.IO.Path.Combine("platform-tools", "adb.exe")), "应用目录");
            yield return (InDirectory(appDirectory, System.IO.Path.Combine("tools", "platform-tools", "adb.exe")), "应用目录");
        }
    }

    private static string InDirectory(string directory, string relativePath)
    {
        try { return System.IO.Path.Combine(directory, relativePath); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return "";
        }
    }
}
