using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

namespace AdbMonitor.Core.Adb;

/// <summary>
/// 所有进程调用的唯一入口，UI 层禁止直接使用 Process。
/// 对应原 adb/commands.py 的 AdbCommandRunner。
/// </summary>
public class AdbCommandRunner : IDisposable
{
    private string _adbPath;
    private readonly ReaderWriterLockSlim _pathLock = new();
    private readonly HashSet<Process> _processes = new();
    private readonly object _lock = new();

    public AdbCommandRunner(string? adbPath = null)
    {
        _adbPath = adbPath ?? AppConfig.AdbPath;
    }

    public string ExecutablePath
    {
        get
        {
            _pathLock.EnterReadLock();
            try { return _adbPath; }
            finally { _pathLock.ExitReadLock(); }
        }
    }

    public void SetExecutablePath(string path)
        => SetExecutablePath(path, () => { }, CancellationToken.None);

    public void SetExecutablePath(string path, Action commit, CancellationToken cancellationToken)
    {
        if (path.Length > 0 && !Path.IsPathFullyQualified(path))
            throw new ArgumentException("ADB 路径必须是绝对路径", nameof(path));
        // 等待在途调用完成，取消等待不会终止其它应用的 adb server。
        while (!_pathLock.TryEnterWriteLock(50))
            cancellationToken.ThrowIfCancellationRequested();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            commit();
            _adbPath = path;
        }
        finally { _pathLock.ExitWriteLock(); }
    }

    public string Run(string[] args, int? timeout = null)
    {
        _pathLock.EnterReadLock();
        try { return RunCore(args, timeout); }
        finally { _pathLock.ExitReadLock(); }
    }

    private string RunCore(string[] args, int? timeout)
    {
        var t = timeout ?? AppConfig.AdbTimeoutSeconds;
        Process? proc = null;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = _adbPath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var arg in args) psi.ArgumentList.Add(arg);

            proc = new Process { StartInfo = psi };
            proc.Start();
        }
        catch (System.ComponentModel.Win32Exception exc)
        {
            throw new AdbUnavailable($"adb 不可执行: {_adbPath}", exc);
        }
        catch (Exception exc)
        {
            throw new AdbUnavailable($"adb 启动失败: {exc.Message}", exc);
        }

        lock (_lock) _processes.Add(proc);
        try
        {
            // 读取输出；超时后 kill
            // Read both pipes concurrently. WaitForExit(timeout) only waits for the
            // process, not for BeginOutputReadLine callbacks to finish draining.
            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();

            if (!proc.WaitForExit(t * 1000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                proc.WaitForExit(2000);
                throw new AdbTimeout($"adb 命令超时({t}s): {string.Join(' ', args)}");
            }

            // The no-argument overload also waits for async pipe reads to complete.
            proc.WaitForExit();
            var outText = stdoutTask.GetAwaiter().GetResult();
            var errText = stderrTask.GetAwaiter().GetResult();
            if (proc.ExitCode != 0)
            {
                var msg = (string.IsNullOrWhiteSpace(errText) ? outText : errText).Trim();
                throw new AdbError(string.IsNullOrWhiteSpace(msg)
                    ? $"adb 返回码 {proc.ExitCode}"
                    : msg);
            }
            return outText;
        }
        finally
        {
            lock (_lock) _processes.Remove(proc);
            try { proc.Dispose(); } catch { }
        }
    }

    /// <summary>程序关闭时终止全部在途 adb 子进程，解除 Worker 阻塞。</summary>
    public void KillAll()
    {
        List<Process> procs;
        lock (_lock) procs = new List<Process>(_processes);
        foreach (var proc in procs)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
        }
    }

    public void Dispose() => KillAll();
}
