using System.Diagnostics;
using System.Runtime.InteropServices;
using AiOptimize.Models;

namespace AiOptimize.Services;

/// <summary>降温候选总数及各类真实执行结果。AlreadyExited 表示执行前或执行中目标已自行退出。</summary>
public sealed record CpuCoolResult(
    int Killed,
    int Demoted,
    int Candidates,
    int Failed,
    int AlreadyExited);

public enum CpuProcessEndStatus
{
    Ended,
    AlreadyExited,
    Protected,
    InvalidIdentity,
    IdentityMismatch,
    TimedOut,
    Failed,
}

/// <summary>单个实例的结束结果；只有确认进程已退出才返回 Ended。</summary>
public sealed record CpuProcessEndResult(
    CpuProcessSample Target,
    CpuProcessEndStatus Status,
    string? Error = null)
{
    /// <summary>目标当前已结束（包括操作前已经自行退出）。</summary>
    public bool Succeeded => Status is CpuProcessEndStatus.Ended or CpuProcessEndStatus.AlreadyExited;
}

/// <summary>单次进程采样。Timestamp 使用 Stopwatch.GetTimestamp，并按每个进程各自的时间差计算 CPU。</summary>
internal sealed record CpuProcessReading(
    int Pid,
    string Name,
    DateTime StartTime,
    long ProcessorTicks,
    long Timestamp);

internal interface IControlledProcess : IDisposable
{
    string Name { get; }
    DateTime StartTime { get; }
    bool HasExited { get; }
    bool HasMainWindow { get; }
    void Refresh();
    bool RequestClose();
    bool WaitForExit(TimeSpan timeout);
    void Kill();
    void SetBelowNormalPriority();
}

internal interface ICpuProcessPlatform
{
    int SelfPid { get; }
    int ProcessorCount { get; }
    IReadOnlyList<CpuProcessReading> ReadProcesses();
    bool TryGetWindowPids(out HashSet<int> pids);
    IControlledProcess OpenProcess(int pid);
}

/// <summary>扫描当前 CPU 占用最高的进程，并提供带进程身份复核的手动结束与「一键降温」。</summary>
public sealed class CpuUsageScanner
{
    /// <summary>采样窗口。太短测不准短促任务，太长展开后要等。</summary>
    private static readonly TimeSpan SampleWindow = TimeSpan.FromMilliseconds(800);

    /// <summary>「一键降温」的处理阈值：占总处理器能力低于此值的后台进程不动。</summary>
    public const double CoolMinUsage = 50;

    /// <summary>系统关键进程：无论占用多高都绝不结束、不降优先级。</summary>
    private static readonly HashSet<string> CriticalNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "idle", "system idle process", "system", "registry", "memory compression", "secure system",
        "csrss", "smss", "wininit", "winlogon", "services", "lsass", "lsaiso",
        "svchost", "dwm", "fontdrvhost", "audiodg", "mshidcorpdump", "wudfhost",
        "msmpeng", // Windows Defender：杀了会立刻重启，且可能放过真正威胁
    };

    private readonly ICpuProcessPlatform _platform;
    private readonly Action<TimeSpan> _delay;

    public CpuUsageScanner() : this(new WindowsCpuProcessPlatform(), Thread.Sleep) { }

    internal CpuUsageScanner(ICpuProcessPlatform platform, Action<TimeSpan>? delay = null)
    {
        _platform = platform;
        _delay = delay ?? Thread.Sleep;
    }

    /// <summary>扫描每个进程的 CPU 占用（含 PID、StartTime 与是否有窗口）。</summary>
    public Task<IReadOnlyList<CpuProcessSample>> ScanSamplesAsync()
        => Task.Run<IReadOnlyList<CpuProcessSample>>(ScanSamples);

    /// <summary>合并成明细列表展示：按进程名合并，降序取前 top 项；每个实例身份完整保留。</summary>
    public async Task<IReadOnlyList<CpuProcessItem>> ScanDetailsAsync(int top = 8)
        => SummarizeProcesses(await ScanSamplesAsync().ConfigureAwait(false), top);

    /// <summary>按进程名合并 CPU 占用；同名实例不丢失名称和 StartTime 身份。</summary>
    public static List<CpuProcessItem> SummarizeProcesses(IEnumerable<CpuProcessSample> samples, int top)
        => samples
            .GroupBy(p => p.Name)
            .Select(g =>
            {
                var instances = g.OrderBy(p => p.Pid).ThenBy(p => p.StartTime).ToArray();
                return new CpuProcessItem(
                    instances.Length > 1 ? $"{g.Key} ×{instances.Length}" : g.Key,
                    instances.Sum(p => p.Usage),
                    instances);
            })
            .OrderByDescending(item => item.Usage)
            .Take(top)
            .ToList();

    /// <summary>无可见窗口且占用超阈值的后台进程 → 结束；有任意可见窗口的高占用程序 → 只降优先级。</summary>
    public static (List<CpuProcessSample> ToKill, List<CpuProcessSample> ToDemote) SelectCoolTargets(
        IEnumerable<CpuProcessSample> samples, int selfPid)
    {
        var toKill = new List<CpuProcessSample>();
        var toDemote = new List<CpuProcessSample>();
        foreach (var sample in samples)
        {
            if (sample.Usage < CoolMinUsage || sample.StartTime == default ||
                IsProtected(sample.Pid, sample.Name, selfPid)) continue;
            if (sample.HasWindow) toDemote.Add(sample);
            else toKill.Add(sample);
        }
        return (toKill, toDemote);
    }

    /// <summary>一键降温：返回候选、成功、失败及已自行退出的真实数量。</summary>
    public Task<CpuCoolResult> CoolAsync() => Task.Run(() =>
    {
        var (toKill, toDemote) = SelectCoolTargets(ScanSamples(), _platform.SelfPid);
        int killed = 0, demoted = 0, failed = 0, alreadyExited = 0;

        foreach (var target in toKill)
        {
            var result = EndProcess(target, _platform, _platform.SelfPid);
            if (result.Status == CpuProcessEndStatus.Ended) killed++;
            else if (result.Status == CpuProcessEndStatus.AlreadyExited) alreadyExited++;
            else failed++;
        }

        foreach (var target in toDemote)
        {
            var outcome = Demote(target, _platform);
            if (outcome == CoolActionOutcome.Succeeded) demoted++;
            else if (outcome == CoolActionOutcome.AlreadyExited) alreadyExited++;
            else failed++;
        }

        return new CpuCoolResult(
            killed, demoted, toKill.Count + toDemote.Count, failed, alreadyExited);
    });

    /// <summary>按采样身份结束一组进程，不会因同名合并而丢失任何实例的 StartTime。</summary>
    public static Task<IReadOnlyList<CpuProcessEndResult>> EndProcessesAsync(
        IEnumerable<CpuProcessSample> targets)
    {
        var snapshot = targets.ToArray();
        return Task.Run<IReadOnlyList<CpuProcessEndResult>>(() =>
        {
            var platform = new WindowsCpuProcessPlatform();
            return snapshot.Select(target => EndProcess(target, platform, platform.SelfPid)).ToArray();
        });
    }

    /// <summary>
    /// 结束指定实例：先请求正常退出，1 秒未退再复核身份并强制结束；
    /// 强制结束后必须等待并确认退出，超时返回 TimedOut，不再伪报成功。
    /// </summary>
    public static CpuProcessEndResult EndProcess(CpuProcessSample target)
    {
        var platform = new WindowsCpuProcessPlatform();
        return EndProcess(target, platform, platform.SelfPid);
    }

    /// <summary>
    /// 兼容旧调用。此入口只能以执行当下读到的身份操作，无法校验调用方持有的旧 PID 是否已复用；
    /// 新代码应传 CpuProcessSample/CpuProcessItem.Instances。
    /// </summary>
    [Obsolete("请传入 CpuProcessSample，以名称和 StartTime 复核采样身份，防止 PID 复用。")]
    public static bool EndProcess(int pid)
    {
        var platform = new WindowsCpuProcessPlatform();
        if (pid <= 0 || pid == platform.SelfPid) return false;
        try
        {
            using var process = platform.OpenProcess(pid);
            process.Refresh();
            if (process.HasExited) return true;
            var target = new CpuProcessSample(pid, process.Name, 0, process.HasMainWindow, process.StartTime);
            return EndProcess(target, platform, platform.SelfPid).Succeeded;
        }
        catch
        {
            return false;
        }
    }

    internal static CpuProcessEndResult EndProcess(
        CpuProcessSample target, ICpuProcessPlatform platform, int selfPid)
    {
        if (target.StartTime == default)
            return new CpuProcessEndResult(target, CpuProcessEndStatus.InvalidIdentity, "缺少有效的进程启动时间");
        if (IsProtected(target.Pid, target.Name, selfPid))
            return new CpuProcessEndResult(target, CpuProcessEndStatus.Protected, "自身、PID 0 和关键进程不允许结束");

        try
        {
            using var process = platform.OpenProcess(target.Pid);
            process.Refresh();
            if (process.HasExited)
                return new CpuProcessEndResult(target, CpuProcessEndStatus.AlreadyExited);
            if (IsProtected(target.Pid, process.Name, selfPid))
                return new CpuProcessEndResult(target, CpuProcessEndStatus.Protected, "实际进程属于关键进程");
            if (!IdentityMatches(process, target))
                return new CpuProcessEndResult(target, CpuProcessEndStatus.IdentityMismatch, "PID 已被其他进程复用");

            if (process.HasMainWindow)
            {
                process.RequestClose();
                if (process.WaitForExit(TimeSpan.FromSeconds(1)))
                    return new CpuProcessEndResult(target, CpuProcessEndStatus.Ended);
            }

            // 等待正常退出期间原进程可能退出且 PID 被复用，强制结束前必须再次核对。
            process.Refresh();
            if (process.HasExited)
                return new CpuProcessEndResult(target, CpuProcessEndStatus.AlreadyExited);
            if (IsProtected(target.Pid, process.Name, selfPid))
                return new CpuProcessEndResult(target, CpuProcessEndStatus.Protected, "实际进程属于关键进程");
            if (!IdentityMatches(process, target))
                return new CpuProcessEndResult(target, CpuProcessEndStatus.IdentityMismatch, "等待退出期间 PID 已被复用");

            process.Kill();
            return process.WaitForExit(TimeSpan.FromSeconds(3)) && process.HasExited
                ? new CpuProcessEndResult(target, CpuProcessEndStatus.Ended)
                : new CpuProcessEndResult(target, CpuProcessEndStatus.TimedOut, "已请求强制结束，但等待退出超时");
        }
        catch (ArgumentException)
        {
            return new CpuProcessEndResult(target, CpuProcessEndStatus.AlreadyExited);
        }
        catch (Exception ex)
        {
            return new CpuProcessEndResult(target, CpuProcessEndStatus.Failed, ex.Message);
        }
    }

    /// <summary>用每个进程自己的两次时间戳求差分，避免整轮枚举耗时不均造成 CPU 偏差。</summary>
    internal static bool TryCalculateUsage(
        CpuProcessReading start,
        CpuProcessReading end,
        int processorCount,
        out double usage)
    {
        usage = 0;
        if (processorCount <= 0 || start.Pid != end.Pid ||
            !string.Equals(start.Name, end.Name, StringComparison.OrdinalIgnoreCase) ||
            start.StartTime != end.StartTime) return false;

        long processorDelta = end.ProcessorTicks - start.ProcessorTicks;
        long timestampDelta = end.Timestamp - start.Timestamp;
        if (processorDelta < 0 || timestampDelta <= 0) return false;

        usage = processorDelta * (double)Stopwatch.Frequency * 100.0 /
            TimeSpan.TicksPerSecond / timestampDelta / processorCount;
        return double.IsFinite(usage);
    }

    internal IReadOnlyList<CpuProcessSample> ScanSamples()
    {
        var first = _platform.ReadProcesses().ToDictionary(p => p.Pid);
        _delay(SampleWindow);
        var second = _platform.ReadProcesses();

        var windowsKnown = _platform.TryGetWindowPids(out var windowPids);
        var samples = new List<CpuProcessSample>(second.Count);
        foreach (var end in second)
        {
            if (!first.TryGetValue(end.Pid, out var start) ||
                !TryCalculateUsage(start, end, _platform.ProcessorCount, out double usage) || usage <= 0) continue;

            // EnumWindows 失败时无法证明进程无窗口，一律按有窗口处理，自动降温最多降速、绝不结束。
            bool hasWindow = !windowsKnown || windowPids.Contains(end.Pid);
            samples.Add(new CpuProcessSample(end.Pid, end.Name, usage, hasWindow, end.StartTime));
        }
        return samples;
    }

    private static CoolActionOutcome Demote(CpuProcessSample target, ICpuProcessPlatform platform)
    {
        try
        {
            using var process = platform.OpenProcess(target.Pid);
            process.Refresh();
            if (process.HasExited) return CoolActionOutcome.AlreadyExited;
            if (!IdentityMatches(process, target) ||
                IsProtected(target.Pid, process.Name, platform.SelfPid)) return CoolActionOutcome.Failed;
            process.SetBelowNormalPriority();
            return CoolActionOutcome.Succeeded;
        }
        catch (ArgumentException)
        {
            return CoolActionOutcome.AlreadyExited;
        }
        catch
        {
            return CoolActionOutcome.Failed;
        }
    }

    private static bool IdentityMatches(IControlledProcess process, CpuProcessSample target)
        => string.Equals(process.Name, target.Name, StringComparison.OrdinalIgnoreCase) &&
           process.StartTime == target.StartTime;

    private static bool IsProtected(int pid, string? name, int selfPid)
        => pid <= 0 || pid == selfPid || IsCriticalName(name);

    private static bool IsCriticalName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return true;
        var normalized = name.Trim();
        if (normalized.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            normalized = normalized[..^4];
        return CriticalNames.Contains(normalized);
    }

    private enum CoolActionOutcome { Succeeded, AlreadyExited, Failed }

    private sealed class WindowsCpuProcessPlatform : ICpuProcessPlatform
    {
        public int SelfPid => Environment.ProcessId;
        public int ProcessorCount => Environment.ProcessorCount;

        public IReadOnlyList<CpuProcessReading> ReadProcesses()
        {
            var readings = new List<CpuProcessReading>(512);
            foreach (var process in Process.GetProcesses())
            {
                try
                {
                    string name = process.ProcessName;
                    DateTime startTime = process.StartTime;
                    long ticks = process.TotalProcessorTime.Ticks;
                    readings.Add(new CpuProcessReading(
                        process.Id, name, startTime, ticks, Stopwatch.GetTimestamp()));
                }
                catch { /* 已退出、无权限或不暴露 StartTime 的系统进程跳过 */ }
                finally { process.Dispose(); }
            }
            return readings;
        }

        public bool TryGetWindowPids(out HashSet<int> pids) => WindowProbe.TryGetWindowPids(out pids);

        public IControlledProcess OpenProcess(int pid) => new ControlledProcess(Process.GetProcessById(pid));
    }

    private sealed class ControlledProcess : IControlledProcess
    {
        private readonly Process _process;
        public ControlledProcess(Process process) => _process = process;
        public string Name => _process.ProcessName;
        public DateTime StartTime => _process.StartTime;
        public bool HasExited => _process.HasExited;
        public bool HasMainWindow => _process.MainWindowHandle != IntPtr.Zero;
        public void Refresh() => _process.Refresh();
        public bool RequestClose() => _process.CloseMainWindow();
        public bool WaitForExit(TimeSpan timeout) => _process.WaitForExit((int)timeout.TotalMilliseconds);
        public void Kill() => _process.Kill();
        public void SetBelowNormalPriority() => _process.PriorityClass = ProcessPriorityClass.BelowNormal;
        public void Dispose() => _process.Dispose();
    }

    /// <summary>一次 EnumWindows 收集所有可见顶层窗口所属 PID；任何可见窗口均算有窗口。</summary>
    private static class WindowProbe
    {
        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        public static bool TryGetWindowPids(out HashSet<int> pids)
        {
            var found = new HashSet<int>();
            bool succeeded = EnumWindows((hWnd, _) =>
            {
                try
                {
                    if (!IsWindowVisible(hWnd)) return true;
                    if (GetWindowThreadProcessId(hWnd, out uint pid) != 0 && pid != 0)
                        found.Add((int)pid);
                }
                catch { /* 单个窗口失效不影响其余窗口枚举 */ }
                return true;
            }, IntPtr.Zero);

            pids = succeeded ? found : new HashSet<int>();
            return succeeded;
        }
    }
}
