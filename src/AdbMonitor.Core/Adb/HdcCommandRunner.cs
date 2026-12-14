using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Threading;

namespace AdbMonitor.Core.Adb;

/// <summary>
/// HDC 进程调用唯一入口，能力与 <see cref="AdbCommandRunner"/> 对齐：
/// UTF-8 输出、标准/错误输出分离、超时终止、退出时 KillAll。
/// 独立于 ADB runner，避免为复用而对既有 Android 链路做无关重构。
/// </summary>
public sealed class HdcCommandRunner : IDisposable
{
    public enum CommandPriority
    {
        Realtime,
        Detail,
        LowFrequency,
    }

    private readonly SemaphoreSlim _allSlots = new(5, 5);
    private readonly SemaphoreSlim _realtimeSlots = new(2, 2);
    private readonly SemaphoreSlim _detailSlots = new(2, 2);
    private readonly SemaphoreSlim _discoverySlot = new(1, 1);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _targetSlots = new(StringComparer.Ordinal);
    private readonly string _hdcPath;
    private readonly HashSet<Process> _processes = new();
    private readonly object _lock = new();
    private int _activeCommands;
    private int _peakConcurrency;

    public HdcCommandRunner(string? hdcPath = null, int? timeoutSeconds = null)
    {
        _hdcPath = string.IsNullOrWhiteSpace(hdcPath) ? HdcPathResolver.Resolve() : hdcPath!;
        TimeoutSeconds = timeoutSeconds ?? AppConfig.AdbTimeoutSeconds;
    }

    /// <summary>实际使用的 hdc 可执行文件路径（诊断/设置回显用）。</summary>
    public string ExecutablePath => _hdcPath;

    /// <summary>默认命令超时（秒）。</summary>
    public int TimeoutSeconds { get; set; }

    public const int MaxConcurrency = 5;

    /// <summary>
    /// 排队预算（毫秒）。命令超时只保护"子进程跑多久"，管不了"在信号量前排多久"：
    /// 一台断电/重启的设备可以把每条命令拖到 8~20 秒，无界排队会让采集线程抱着
    /// 全局槽位干等，`hdc list targets` 永远轮不到，整农场的掉线判定一起冻结。
    /// 拿不到槽就本轮放弃，界面按"本次未取到"如实显示，下一节拍再来。
    /// </summary>
    public const int RealtimeQueueMilliseconds = 5000;
    public const int DetailQueueMilliseconds = 5000;
    public const int LowFrequencyQueueMilliseconds = 15000;
    // 发现只跟"上一次发现"抢它那一个槽，预算可以短：错过一轮就等下一个 5 秒节拍。
    public const int DiscoveryQueueMilliseconds = 3000;
    // 同一 target 的自有积压正是串行的本意（低频链排队等 hidumper/meminfo 属正常），
    // 预算给得长，但仍有上限——它等的是自己设备的槽，不再占着全局槽。
    public const int TargetQueueMilliseconds = 20000;

    public int PeakConcurrency => Volatile.Read(ref _peakConcurrency);

    public string Run(string[] args, int? timeout = null,
        CommandPriority priority = CommandPriority.Detail, bool dropIfBusy = false,
        CancellationToken ct = default)
    {
        var t = timeout ?? TimeoutSeconds;
        var isDiscovery = args.Length >= 2
            && string.Equals(args[0], "list", StringComparison.OrdinalIgnoreCase)
            && string.Equals(args[1], "targets", StringComparison.OrdinalIgnoreCase);
        var target = FindTarget(args);
        var acquired = new List<SemaphoreSlim>();
        try
        {
            if (isDiscovery)
            {
                // 发现不参与采集槽位池：掉线判定是唯一的止血通道，
                // 不能被死设备的在途命令堵在门外。
                Acquire(_discoverySlot, "HDC 发现并发", dropIfBusy, DiscoveryQueueMilliseconds, ct, acquired);
            }
            else
            {
                var queueBudget = QueueBudget(priority);
                // 先排自己设备的队，再抢全局/优先级槽：一台设备的积压不会抱着全局槽等 target。
                if (target != null)
                    Acquire(_targetSlots.GetOrAdd(target, _ => new SemaphoreSlim(1, 1)),
                        $"HDC target {target} 并发", dropIfBusy, TargetQueueMilliseconds, ct, acquired);
                Acquire(_allSlots, "HDC 总并发", dropIfBusy, queueBudget, ct, acquired);
                // tconn/version/server 这类非设备命令与 Detail 档共用池，
                // 好让发现链路在正常 shell 负载下仍留有自己的槽。
                Acquire(target != null ? GetPrioritySlot(priority) : _detailSlots,
                    target != null ? "HDC 采集并发" : "HDC 非设备命令并发",
                    dropIfBusy, queueBudget, ct, acquired);
            }

            var active = Interlocked.Increment(ref _activeCommands);
            UpdatePeak(active);
            try { return RunProcess(args, t); }
            finally { Interlocked.Decrement(ref _activeCommands); }
        }
        finally
        {
            for (var i = acquired.Count - 1; i >= 0; i--) acquired[i].Release();
        }
    }

    private string RunProcess(string[] args, int t)
    {
        Process? proc = null;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = _hdcPath,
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
            throw new HdcUnavailable($"hdc 不可执行: {_hdcPath}", exc);
        }
        catch (Exception exc)
        {
            throw new HdcUnavailable($"hdc 启动失败: {exc.Message}", exc);
        }

        lock (_lock) _processes.Add(proc);
        try
        {
            // WaitForExit(timeout) does not wait for line-event callbacks. Read both
            // redirected streams as tasks and join them after process termination.
            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();

            if (!proc.WaitForExit(t * 1000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                proc.WaitForExit(2000);
                throw new HdcTimeout($"hdc 命令超时({t}s): {string.Join(' ', args)}");
            }

            proc.WaitForExit();
            var outText = stdoutTask.GetAwaiter().GetResult();
            var errText = stderrTask.GetAwaiter().GetResult();
            if (proc.ExitCode != 0)
            {
                var msg = (string.IsNullOrWhiteSpace(errText) ? outText : errText).Trim();
                throw new HdcError(string.IsNullOrWhiteSpace(msg)
                    ? $"hdc 返回码 {proc.ExitCode}"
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

    private static string? FindTarget(string[] args)
    {
        for (var i = 0; i + 1 < args.Length; i++)
            if (string.Equals(args[i], "-t", StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        return null;
    }

    private void UpdatePeak(int active)
    {
        while (active > Volatile.Read(ref _peakConcurrency)
               && Interlocked.CompareExchange(ref _peakConcurrency, active,
                   Volatile.Read(ref _peakConcurrency)) != Volatile.Read(ref _peakConcurrency)) { }
    }

    private static int QueueBudget(CommandPriority priority) => priority switch
    {
        CommandPriority.Realtime => RealtimeQueueMilliseconds,
        CommandPriority.LowFrequency => LowFrequencyQueueMilliseconds,
        _ => DetailQueueMilliseconds,
    };

    private static void Acquire(SemaphoreSlim gate, string name, bool dropIfBusy, int queueBudgetMs,
        CancellationToken ct, List<SemaphoreSlim> acquired)
    {
        var budget = dropIfBusy ? 0 : queueBudgetMs;
        try
        {
            if (!gate.Wait(budget, ct))
                throw new HdcBusy(dropIfBusy
                    ? $"{name}繁忙，丢弃本轮低频采集"
                    : $"{name}排队超过 {queueBudgetMs}ms，本轮放弃");
        }
        catch (OperationCanceledException)
        {
            throw new HdcBusy($"{name}排队期间被取消，本轮放弃");
        }
        acquired.Add(gate);
    }

    private SemaphoreSlim GetPrioritySlot(CommandPriority priority)
        => priority switch
        {
            CommandPriority.Realtime => _realtimeSlots,
            _ => _detailSlots,
        };

    /// <summary>程序关闭时终止全部在途 hdc 子进程。</summary>
    public void KillAll()
    {
        List<Process> procs;
        lock (_lock) procs = new List<Process>(_processes);
        foreach (var proc in procs)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
        }
    }

    public void Dispose()
    {
        KillAll();
        _allSlots.Dispose();
        _realtimeSlots.Dispose();
        _detailSlots.Dispose();
        _discoverySlot.Dispose();
        foreach (var gate in _targetSlots.Values) gate.Dispose();
    }
}
