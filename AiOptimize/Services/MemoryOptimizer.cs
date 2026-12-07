using System.Diagnostics;
using AiOptimize.Models;
using AiOptimize.Native;

namespace AiOptimize.Services;

public enum StandbyListPurgeStatus
{
    NotAttempted,
    Succeeded,
    PrivilegeUnavailable,
    Failed,
}

/// <summary>
/// 内存优化真实结果。无法读取的用量和释放量为 null；待机列表清理失败时 Succeeded 为 false，
/// 但仍保留已经完成的工作集压缩数量和可取得的内存统计。
/// </summary>
public sealed record MemoryOptimizeResult(
    double? BeforeUsage,
    double? AfterUsage,
    long? FreedBytes,
    int ProcessesTrimmed,
    int ProcessesFailed,
    StandbyListPurgeStatus StandbyListStatus,
    string? ErrorMessage = null)
{
    public bool Succeeded => BeforeUsage.HasValue && AfterUsage.HasValue && FreedBytes.HasValue &&
        StandbyListStatus == StandbyListPurgeStatus.Succeeded && ErrorMessage is null;
}

internal readonly record struct PhysicalMemoryStatus(ulong TotalBytes, ulong AvailableBytes)
{
    public ulong UsedBytes => TotalBytes - AvailableBytes;
    public double Usage => UsedBytes * 100.0 / TotalBytes;
}

internal readonly record struct WorkingSetTrimResult(int ProcessesTrimmed, int ProcessesFailed);

internal readonly record struct StandbyListPurgeResult(
    StandbyListPurgeStatus Status,
    string? ErrorMessage = null);

internal interface IMemoryOptimizationPlatform
{
    bool TryReadMemory(out PhysicalMemoryStatus status);
    WorkingSetTrimResult TrimWorkingSets(int selfPid);
    StandbyListPurgeResult PurgeStandbyList();
}

/// <summary>内存释放：压缩各进程工作集 + 清空系统待机内存列表。</summary>
public sealed class MemoryOptimizer
{
    private readonly IMemoryOptimizationPlatform _platform;
    private readonly TimeSpan _settleDelay;

    public MemoryOptimizer()
        : this(new WindowsMemoryOptimizationPlatform(), TimeSpan.FromMilliseconds(500))
    {
    }

    internal MemoryOptimizer(IMemoryOptimizationPlatform platform, TimeSpan settleDelay = default)
    {
        _platform = platform;
        _settleDelay = settleDelay;
    }

    /// <summary>扫描当前最占内存的进程（同名合并）。</summary>
    public Task<IReadOnlyList<ScanItem>> ScanDetailsAsync(int top = 8) => Task.Run<IReadOnlyList<ScanItem>>(() =>
    {
        var entries = new List<(string Name, long Bytes)>();
        foreach (var process in Process.GetProcesses())
        {
            try { entries.Add((process.ProcessName, process.WorkingSet64)); }
            catch { }
            finally { process.Dispose(); }
        }
        return SummarizeProcesses(entries, top);
    });

    /// <summary>按进程名合并内存占用，降序取前 top 项；多进程时名称标注 ×N。</summary>
    public static List<ScanItem> SummarizeProcesses(IEnumerable<(string Name, long Bytes)> processes, int top)
        => processes
            .GroupBy(p => p.Name)
            .Select(g => new ScanItem(g.Count() > 1 ? $"{g.Key} ×{g.Count()}" : g.Key, g.Sum(p => p.Bytes)))
            .OrderByDescending(item => item.Bytes)
            .Take(top)
            .ToList();

    public Task<MemoryOptimizeResult> OptimizeAsync() => Task.Run(Optimize);

    internal MemoryOptimizeResult Optimize()
    {
        if (!TryReadMemory(out var before))
            return Failure("GlobalMemoryStatusEx 读取初始内存状态失败");

        WorkingSetTrimResult trim;
        try { trim = _platform.TrimWorkingSets(Environment.ProcessId); }
        catch (Exception ex)
        {
            return new MemoryOptimizeResult(
                before.Usage, null, null, 0, 0,
                StandbyListPurgeStatus.NotAttempted, $"压缩工作集失败：{ex.Message}");
        }

        StandbyListPurgeResult purge;
        try { purge = _platform.PurgeStandbyList(); }
        catch (Exception ex)
        {
            purge = new StandbyListPurgeResult(
                StandbyListPurgeStatus.Failed, $"待机列表清理异常：{ex.Message}");
        }

        if (_settleDelay > TimeSpan.Zero) Thread.Sleep(_settleDelay); // 等系统内存统计刷新
        if (!TryReadMemory(out var after))
        {
            return new MemoryOptimizeResult(
                before.Usage, null, null, trim.ProcessesTrimmed, trim.ProcessesFailed,
                purge.Status, CombineErrors("GlobalMemoryStatusEx 读取优化后内存状态失败", purge.ErrorMessage));
        }

        // 只有两次读取均有效才计算差值；内存用量上升时释放量按 0 展示，但不倒扣。
        ulong freed = before.UsedBytes > after.UsedBytes ? before.UsedBytes - after.UsedBytes : 0;
        string? error = purge.Status == StandbyListPurgeStatus.Succeeded
            ? null
            : purge.ErrorMessage ?? "待机列表未清理成功";
        return new MemoryOptimizeResult(
            before.Usage,
            after.Usage,
            (long)Math.Min(freed, long.MaxValue),
            trim.ProcessesTrimmed,
            trim.ProcessesFailed,
            purge.Status,
            error);
    }

    private bool TryReadMemory(out PhysicalMemoryStatus status)
    {
        if (_platform.TryReadMemory(out status) &&
            status.TotalBytes > 0 && status.AvailableBytes <= status.TotalBytes) return true;
        status = default;
        return false;
    }

    private static MemoryOptimizeResult Failure(string error)
        => new(null, null, null, 0, 0, StandbyListPurgeStatus.NotAttempted, error);

    private static string CombineErrors(string first, string? second)
        => string.IsNullOrWhiteSpace(second) ? first : $"{first}；{second}";

    private sealed class WindowsMemoryOptimizationPlatform : IMemoryOptimizationPlatform
    {
        public bool TryReadMemory(out PhysicalMemoryStatus status)
        {
            var mem = NativeMethods.MEMORYSTATUSEX.Create();
            if (NativeMethods.GlobalMemoryStatusEx(ref mem))
            {
                status = new PhysicalMemoryStatus(mem.ullTotalPhys, mem.ullAvailPhys);
                return true;
            }
            status = default;
            return false;
        }

        public WorkingSetTrimResult TrimWorkingSets(int selfPid)
        {
            int trimmed = 0, failed = 0;
            foreach (var process in Process.GetProcesses())
            {
                try
                {
                    if (process.Id == selfPid || process.Id == 0) continue;
                    if (NativeMethods.EmptyWorkingSet(process.Handle)) trimmed++;
                    else failed++;
                }
                catch { failed++; /* 无权限或已退出，计入失败而不是跳过伪装 */ }
                finally { process.Dispose(); }
            }
            return new WorkingSetTrimResult(trimmed, failed);
        }

        public StandbyListPurgeResult PurgeStandbyList()
        {
            try
            {
                if (!EnablePrivilege(NativeMethods.SE_PROFILE_SINGLE_PROCESS_NAME))
                {
                    const string message = "无法启用 SeProfileSingleProcessPrivilege，待机列表未清理";
                    Debug.WriteLine("[MemoryOptimizer] " + message);
                    return new StandbyListPurgeResult(StandbyListPurgeStatus.PrivilegeUnavailable, message);
                }

                int command = NativeMethods.MemoryPurgeStandbyList;
                int status = NativeMethods.NtSetSystemInformation(
                    NativeMethods.SystemMemoryListInformation, ref command, sizeof(int));
                if (status == 0) // NTSTATUS：0 = STATUS_SUCCESS
                    return new StandbyListPurgeResult(StandbyListPurgeStatus.Succeeded);

                string error = $"待机列表清理失败，NTSTATUS=0x{status:X8}";
                Debug.WriteLine("[MemoryOptimizer] " + error);
                return new StandbyListPurgeResult(StandbyListPurgeStatus.Failed, error);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[MemoryOptimizer] 待机列表清理异常：{ex.Message}");
                return new StandbyListPurgeResult(StandbyListPurgeStatus.Failed, ex.Message);
            }
        }

        /// <summary>AdjustTokenPrivileges 返回 true 不代表特权已生效，必须再查 GetLastError。</summary>
        private static bool EnablePrivilege(string privilege)
        {
            using var current = Process.GetCurrentProcess();
            if (!NativeMethods.OpenProcessToken(current.Handle,
                    NativeMethods.TOKEN_ADJUST_PRIVILEGES | NativeMethods.TOKEN_QUERY, out var token))
                return false;
            try
            {
                if (!NativeMethods.LookupPrivilegeValue(null, privilege, out var luid)) return false;
                var tp = new NativeMethods.TOKEN_PRIVILEGES
                {
                    PrivilegeCount = 1,
                    Luid = luid,
                    Attributes = NativeMethods.SE_PRIVILEGE_ENABLED,
                };
                if (!NativeMethods.AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero))
                    return false;
                // ERROR_NOT_ALL_ASSIGNED(1300) 表示特权未全部授予
                return System.Runtime.InteropServices.Marshal.GetLastWin32Error() == 0;
            }
            finally
            {
                NativeMethods.CloseHandle(token);
            }
        }
    }
}
