using System.Diagnostics;
using System.IO;
using AiOptimize.Services;

namespace AiOptimize.Tests;

/// <summary>
/// DiskCheck/SFC/排程修复的进程生命周期回归：取消与超时都必须先终止并等待，
/// 且在句柄释放前完成，不允许把失败包装成“已取消/成功”。
/// </summary>
public class SystemCheckRunnerLifecycleTests
{
    [Fact]
    public async Task DiskScan_CancelTerminatesWaitsThenDisposes()
    {
        using var cts = new CancellationTokenSource();
        var process = new FakeProcessHandle { CancelFirstWait = true, CancelToken = cts };
        var starter = new FakeProcessStarter(process);

        var result = await DiskCheckRunner.RunScanAsync(starter, "C:", cts.Token);

        Assert.Equal(SystemCheckStatus.Canceled, result.Status);
        AssertTerminationBeforeDispose(process);
    }

    [Fact]
    public async Task DiskScan_CancelKillFailureReportsFailedNotCanceled()
    {
        using var cts = new CancellationTokenSource();
        var process = new FakeProcessHandle { CancelFirstWait = true, CancelToken = cts, FailKill = true };
        var starter = new FakeProcessStarter(process);

        var result = await DiskCheckRunner.RunScanAsync(starter, "C:", cts.Token);

        Assert.Equal(SystemCheckStatus.Failed, result.Status);
        Assert.Contains("仍在运行", result.Message);
    }

    [Fact]
    public async Task Sfc_CancelTerminatesBeforeReleasingHandle()
    {
        using var cts = new CancellationTokenSource();
        var process = new FakeProcessHandle { CancelFirstWait = true, CancelToken = cts };
        var starter = new FakeProcessStarter(process);

        var result = await SfcRunner.RunAsync(starter, cts.Token);

        Assert.Equal(SystemCheckStatus.Canceled, result.Status);
        AssertTerminationBeforeDispose(process);
    }

    [Fact]
    public async Task ScheduleRepair_Timeout_KillsAndReportsUnknownDirtyState()
    {
        var process = new FakeProcessHandle { TimeoutFirstWait = true };
        var starter = new FakeProcessStarter(process);

        var result = await DiskCheckRunner.ScheduleRepairAsync(starter, "D:");

        Assert.False(result.Succeeded);
        Assert.Contains("状态未知", result.Message);
        Assert.Equal(1, process.KillCount);
        AssertTerminationBeforeDispose(process);
    }

    [Fact]
    public async Task ScheduleRepair_UsesProvidedSystemDrive_NotHardcodedC()
    {
        var process = new FakeProcessHandle { ImmediateExit = true, ExitCode = 0 };
        var starter = new FakeProcessStarter(process);

        var result = await DiskCheckRunner.ScheduleRepairAsync(starter, "D:");

        Assert.True(result.Succeeded);
        Assert.Contains("D:", starter.LastStartInfo!.ArgumentList);
        Assert.DoesNotContain("C:", starter.LastStartInfo!.ArgumentList);
        // 参数必须逐项传入 ArgumentList，不允许字符串拼接
        Assert.DoesNotContain(" ", starter.LastStartInfo!.ArgumentList[2]);
        Assert.True(Path.IsPathRooted(starter.LastStartInfo!.FileName),
            "fsutil 必须使用绝对路径，不能裸文件名");
        Assert.Contains("D:", result.Message);
    }

    [Fact]
    public async Task DiskScan_UsesAbsoluteSystemToolPathAndTrustedWorkingDirectory()
    {
        var process = new FakeProcessHandle { ImmediateExit = true, ExitCode = 0 };
        var starter = new FakeProcessStarter(process);

        var result = await DiskCheckRunner.RunScanAsync(starter, "C:", CancellationToken.None);

        Assert.Equal(SystemCheckStatus.Healthy, result.Status);
        var psi = starter.LastStartInfo!;
        string system32 = Environment.GetFolderPath(Environment.SpecialFolder.System);
        Assert.True(Path.IsPathRooted(psi.FileName));
        Assert.Equal(system32, psi.WorkingDirectory);
        Assert.StartsWith(system32, psi.FileName, StringComparison.OrdinalIgnoreCase);
    }

    private static void AssertTerminationBeforeDispose(FakeProcessHandle process)
    {
        int kill = process.Events.IndexOf("Kill");
        int wait = process.Events.IndexOf("Wait");
        int dispose = process.Events.IndexOf("Dispose");
        Assert.True(kill >= 0, "取消/超时后必须调用 Kill 终止进程");
        Assert.True(wait > kill, "终止后必须等待进程真正退出");
        Assert.True(dispose > wait, "必须等进程退出之后再释放句柄");
    }

    private sealed class FakeProcessStarter : IProcessStarter
    {
        public FakeProcessStarter(FakeProcessHandle handle) => _handle = handle;

        private readonly FakeProcessHandle _handle;
        public ProcessStartInfo? LastStartInfo { get; private set; }

        public IProcessHandle Start(ProcessStartInfo startInfo)
        {
            LastStartInfo = startInfo;
            return _handle;
        }
    }

    private sealed class FakeProcessHandle : IProcessHandle
    {
        public List<string> Events { get; } = new();
        public int KillCount { get; private set; }
        public int ExitCode { get; init; }
        public bool FailKill { get; init; }
        /// <summary>首次等待挂起，等外部取消测试的 CTS。</summary>
        public bool CancelFirstWait { get; init; }
        /// <summary>首次等待立即抛超时取消。</summary>
        public bool TimeoutFirstWait { get; init; }
        /// <summary>首次等待立即正常结束。</summary>
        public bool ImmediateExit { get; init; }
        public CancellationTokenSource? CancelToken { get; init; }

        private int _waitCount;
        public bool HasExited => KillCount > 0 || _exited;
        private bool _exited;

        public async Task WaitForExitAsync(CancellationToken cancellationToken)
        {
            _waitCount++;
            if (_waitCount == 1)
            {
                if (ImmediateExit) { Complete(); return; }
                if (TimeoutFirstWait)
                {
                    if (cancellationToken.CanBeCanceled)
                        throw new OperationCanceledException();
                    Complete();
                    return;
                }
                if (CancelFirstWait && cancellationToken.CanBeCanceled)
                {
                    CancelToken!.Cancel();
                    try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); }
                    catch (OperationCanceledException)
                    {
                        Events.Add("WaitPending");
                        throw;
                    }
                    return;
                }
            }
            Complete();
        }

        public void Kill(bool entireProcessTree)
        {
            if (FailKill) throw new InvalidOperationException("拒绝访问");
            KillCount++;
            Events.Add("Kill");
        }

        public void Dispose() => Events.Add("Dispose");

        private void Complete()
        {
            _exited = true;
            Events.Add("Wait");
        }
    }
}
