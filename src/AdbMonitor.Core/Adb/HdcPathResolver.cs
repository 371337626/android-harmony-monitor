using System;
using System.IO;
using System.Linq;

namespace AdbMonitor.Core.Adb;

/// <summary>
/// hdc.exe 自动发现。查找顺序：
/// 1) 显式指定/用户设置路径；2) 环境变量 HDC_PATH；3) 应用目录；
/// 4) DevEco Studio / HarmonyOS command-line-tools 的 toolchains；5) 系统 PATH。
/// </summary>
public static class HdcPathResolver
{
    private const string Exe = "hdc.exe";

    /// <summary>发现可用 hdc 路径；找不到时回退为 "hdc"（交由 PATH，启动失败再报不可用）。</summary>
    public static string Resolve(string? preferredPath = null)
        => TryResolve(preferredPath, out var path) ? path : "hdc";

    /// <summary>是否找到了真实存在的 hdc.exe（用于 UI 显示“未配置”而非误报不可用）。</summary>
    public static bool TryResolve(string? preferredPath, out string path)
    {
        foreach (var candidate in BuildCandidates(preferredPath))
        {
            try
            {
                if (File.Exists(candidate))
                {
                    path = candidate;
                    return true;
                }
            }
            catch { /* 路径非法则忽略 */ }
        }
        path = "";
        return false;
    }

    private static System.Collections.Generic.IEnumerable<string> BuildCandidates(string? preferredPath)
    {
        if (!string.IsNullOrWhiteSpace(preferredPath))
            yield return preferredPath!;

        var env = Environment.GetEnvironmentVariable("HDC_PATH");
        if (!string.IsNullOrWhiteSpace(env))
            yield return env!;

        // 应用所在目录
        var baseDir = AppContext.BaseDirectory;
        yield return Path.Combine(baseDir, Exe);
        yield return Path.Combine(baseDir, "toolchains", Exe);

        // DevEco Studio 内置 SDK（默认安装位置）
        string[] programRoots =
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        };
        foreach (var root in programRoots.Where(r => !string.IsNullOrEmpty(r)))
        {
            yield return Path.Combine(root, "Huawei", "DevEco Studio", "sdk", "default", "openharmony", "toolchains", Exe);
        }

        // 用户目录下的 HarmonyOS / OpenHarmony SDK 与命令行工具
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        yield return Path.Combine(local, "Huawei", "sdk", "default", "openharmony", "toolchains", Exe);
        var huaweiSdk = Path.Combine(local, "Huawei", "sdk");
        if (Directory.Exists(huaweiSdk))
        {
            foreach (var dir in Directory.GetDirectories(huaweiSdk))
                yield return Path.Combine(dir, "toolchains", Exe);
        }

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        yield return Path.Combine(userProfile, "command-line-tools", "sdk", "default", "openharmony", "toolchains", Exe);

        // 常见 SDK 环境变量
        foreach (var envVar in new[] { "DEVECO_SDK_HOME", "HOS_SDK_HOME", "HARMONY_SDK_HOME", "OHOS_SDK_HOME" })
        {
            var v = Environment.GetEnvironmentVariable(envVar);
            if (string.IsNullOrWhiteSpace(v)) continue;
            yield return Path.Combine(v, "default", "openharmony", "toolchains", Exe);
            yield return Path.Combine(v, "openharmony", "toolchains", Exe);
            yield return Path.Combine(v, "toolchains", Exe);
        }

        // PATH
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                string trimmed;
                try { trimmed = dir.Trim(); } catch { continue; }
                if (trimmed.Length == 0) continue;
                yield return Path.Combine(trimmed, Exe);
            }
        }
    }
}
