using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using AiOptimize.Models;

namespace AiOptimize.Services;

internal readonly record struct SystemCpuTimes(ulong IdleTicks, ulong KernelTicks, ulong UserTicks);

internal interface ISystemMonitorPlatform
{
    bool TryGetSystemTimes(out SystemCpuTimes times);
    bool TryGetPhysicalMemory(out ulong totalBytes, out ulong usedBytes);
    IReadOnlyList<DiskUsageInfo> GetDisks();
}

/// <summary>基于 GetSystemTimes 的 CPU 差分采样，不依赖本地化的性能计数器名称。</summary>
internal sealed class SystemCpuSampler
{
    private readonly ISystemMonitorPlatform _platform;
    private readonly object _gate = new();
    private SystemCpuTimes? _baseline;

    public SystemCpuSampler(ISystemMonitorPlatform platform) => _platform = platform;

    /// <summary>启动和恢复时重新取基线；失败则保持不可用，绝不把失败当成 0%。</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _baseline = _platform.TryGetSystemTimes(out var times) ? times : null;
        }
    }

    public bool TrySample(out double usage)
    {
        lock (_gate)
        {
            usage = 0;
            if (!_platform.TryGetSystemTimes(out var current))
            {
                _baseline = null;
                return false;
            }

            var previous = _baseline;
            _baseline = current;
            return previous.HasValue && TryCalculateUsage(previous.Value, current, out usage);
        }
    }

    internal static bool TryCalculateUsage(SystemCpuTimes previous, SystemCpuTimes current, out double usage)
    {
        usage = 0;
        if (current.IdleTicks < previous.IdleTicks ||
            current.KernelTicks < previous.KernelTicks ||
            current.UserTicks < previous.UserTicks) return false;

        ulong idleDelta = current.IdleTicks - previous.IdleTicks;
        UInt128 totalDelta = (UInt128)(current.KernelTicks - previous.KernelTicks) +
            (current.UserTicks - previous.UserTicks);
        if (totalDelta == 0 || idleDelta > totalDelta) return false;

        usage = (double)(totalDelta - idleDelta) * 100.0 / (double)totalDelta;
        return double.IsFinite(usage);
    }
}

/// <summary>每秒采集 CPU/内存/磁盘指标并通过事件推送；不可用指标不会作为 0 发布。</summary>
public sealed class SystemMonitorService : IDisposable, IAsyncDisposable
{
    private readonly ISystemMonitorPlatform _platform;
    private readonly SystemCpuSampler _cpuSampler;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private Task? _runTask;
    private Task? _disposeTask;
    private volatile bool _paused;
    private bool _disposed;

    public SystemMonitorService() : this(new WindowsSystemMonitorPlatform()) { }

    internal SystemMonitorService(ISystemMonitorPlatform platform)
    {
        _platform = platform;
        _cpuSampler = new SystemCpuSampler(platform);
    }

    public event Action<SystemSnapshot>? SnapshotUpdated;

    /// <summary>启动后台循环。Task.Run + ConfigureAwait(false) 确保不捕获 WPF Dispatcher 上下文。</summary>
    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_runTask is not null) return;
            _paused = false;
            _cpuSampler.Reset();
            _runTask = Task.Run(() => RunAsync(_cts.Token));
        }
    }

    /// <summary>暂停采集：窗口最小化时不再每秒刷新 UI。</summary>
    public void Pause()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _paused = true;
        }
    }

    /// <summary>恢复时丢弃暂停前基线，避免把整段暂停时间算进下一次 CPU 差分。</summary>
    public void Resume()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _cpuSampler.Reset();
            _paused = false;
        }
    }

    private async Task RunAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                if (_paused) continue;

                SystemSnapshot? snapshot;
                try
                {
                    // 首个差分、GetSystemTimes 或 GlobalMemoryStatusEx 失败时跳过本次发布。
                    if (!TryCapture(out snapshot)) continue;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[SystemMonitor] 采集失败：{ex.Message}");
                    continue; // 单次采集失败不终止监控循环
                }

                try { SnapshotUpdated?.Invoke(snapshot); }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[SystemMonitor] 事件订阅方异常：{ex.Message}");
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>尝试采集完整快照。CPU 尚无有效差分或内存读取失败时返回 false，snapshot 为 null。</summary>
    public bool TryCapture([NotNullWhen(true)] out SystemSnapshot? snapshot)
    {
        snapshot = null;
        if (!_cpuSampler.TrySample(out double cpu) ||
            !_platform.TryGetPhysicalMemory(out ulong total, out ulong used)) return false;

        snapshot = new SystemSnapshot(cpu, used, total, _platform.GetDisks());
        return true;
    }

    /// <summary>兼容同步采集入口；指标暂不可用时明确抛错，而不是返回 CPU/内存 0。</summary>
    public SystemSnapshot Capture()
        => TryCapture(out var snapshot)
            ? snapshot
            : throw new InvalidOperationException("CPU 差分或物理内存状态暂不可用");

    /// <summary>取消采集并异步等待循环完全退出后再释放本服务拥有的资源。</summary>
    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposeTask is null)
            {
                _disposed = true;
                _disposeTask = DisposeCoreAsync();
            }
            return new ValueTask(_disposeTask);
        }
    }

    private async Task DisposeCoreAsync()
    {
        _cts.Cancel();
        try
        {
            if (_runTask is not null) await _runTask.ConfigureAwait(false);
        }
        finally
        {
            _cts.Dispose();
        }
    }

    /// <summary>兼容现有 Shutdown 同步入口；后台循环不依赖 Dispatcher，因此可安全等待退出。</summary>
    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    private sealed class WindowsSystemMonitorPlatform : ISystemMonitorPlatform
    {
        public bool TryGetSystemTimes(out SystemCpuTimes times)
        {
            if (GetSystemTimes(out var idle, out var kernel, out var user))
            {
                times = new SystemCpuTimes(ToUInt64(idle), ToUInt64(kernel), ToUInt64(user));
                return true;
            }
            times = default;
            return false;
        }

        public bool TryGetPhysicalMemory(out ulong totalBytes, out ulong usedBytes)
        {
            totalBytes = usedBytes = 0;
            var mem = Native.NativeMethods.MEMORYSTATUSEX.Create();
            if (!Native.NativeMethods.GlobalMemoryStatusEx(ref mem) ||
                mem.ullTotalPhys == 0 || mem.ullAvailPhys > mem.ullTotalPhys) return false;

            totalBytes = mem.ullTotalPhys;
            usedBytes = mem.ullTotalPhys - mem.ullAvailPhys;
            return true;
        }

        public IReadOnlyList<DiskUsageInfo> GetDisks()
        {
            var disks = new List<DiskUsageInfo>();
            foreach (var drive in DriveInfo.GetDrives())
            {
                try
                {
                    if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
                    disks.Add(new DiskUsageInfo(
                        drive.Name.TrimEnd('\\'),
                        drive.TotalSize - drive.TotalFreeSpace,
                        drive.TotalSize));
                }
                catch { /* 单个磁盘不可读不影响其他指标 */ }
            }
            return disks;
        }

        private static ulong ToUInt64(FILETIME value)
            => ((ulong)(uint)value.dwHighDateTime << 32) | (uint)value.dwLowDateTime;

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetSystemTimes(
            out FILETIME idleTime,
            out FILETIME kernelTime,
            out FILETIME userTime);
    }
}
