using System.Diagnostics;
using AiOptimize.Models;
using AiOptimize.Services;

namespace AiOptimize.Tests;

public class CpuProcessSafetyTests
{
    private static readonly DateTime StartTime = new(2026, 12, 7, 8, 0, 0, DateTimeKind.Local);

    [Theory]
    [InlineData(0, "app", 999)]
    [InlineData(2, "app", 2)]
    [InlineData(4, "csrss", 999)]
    [InlineData(5, "LSASS.exe", 999)]
    public void EndProcess_RejectsPidZeroSelfAndCriticalBeforeOpening(int pid, string name, int selfPid)
    {
        var platform = new FakeCpuPlatform { SelfPid = selfPid };
        var target = Sample(pid, name);

        var result = CpuUsageScanner.EndProcess(target, platform, selfPid);

        Assert.Equal(CpuProcessEndStatus.Protected, result.Status);
        Assert.Equal(0, platform.OpenCount);
    }

    [Fact]
    public void EndProcess_RejectsMissingStartTimeBeforeOpening()
    {
        var platform = new FakeCpuPlatform();
        var result = CpuUsageScanner.EndProcess(
            new CpuProcessSample(10, "app", 80, false), platform, platform.SelfPid);

        Assert.Equal(CpuProcessEndStatus.InvalidIdentity, result.Status);
        Assert.Equal(0, platform.OpenCount);
    }

    [Fact]
    public void EndProcess_RejectsCriticalActualNameEvenIfSampleWasSpoofed()
    {
        var process = new FakeControlledProcess { Name = "csrss", StartTime = StartTime };
        var platform = new FakeCpuPlatform();
        platform.Processes.Add(4, process);

        var result = CpuUsageScanner.EndProcess(Sample(4, "app"), platform, platform.SelfPid);

        Assert.Equal(CpuProcessEndStatus.Protected, result.Status);
        Assert.Equal(0, process.KillCount);
        Assert.Equal(0, process.CloseCount);
    }

    [Fact]
    public void EndProcess_RejectsPidReusedBeforeExecution()
    {
        var process = new FakeControlledProcess { Name = "app", StartTime = StartTime.AddSeconds(1) };
        var platform = new FakeCpuPlatform();
        platform.Processes.Add(10, process);

        var result = CpuUsageScanner.EndProcess(Sample(10, "app"), platform, platform.SelfPid);

        Assert.Equal(CpuProcessEndStatus.IdentityMismatch, result.Status);
        Assert.Equal(0, process.KillCount);
        Assert.Equal(0, process.CloseCount);
    }

    [Fact]
    public void EndProcess_RechecksIdentityAfterGracefulWaitAndDoesNotKillReplacement()
    {
        var process = new FakeControlledProcess
        {
            Name = "app",
            StartTime = StartTime,
            HasMainWindow = true,
            ReplacementStartTime = StartTime.AddSeconds(5),
            ReplaceIdentityOnRefresh = 2,
        };
        process.WaitResults.Enqueue(false);
        var platform = new FakeCpuPlatform();
        platform.Processes.Add(10, process);

        var result = CpuUsageScanner.EndProcess(Sample(10, "app"), platform, platform.SelfPid);

        Assert.Equal(CpuProcessEndStatus.IdentityMismatch, result.Status);
        Assert.Equal(1, process.CloseCount);
        Assert.Equal(0, process.KillCount);
    }

    [Fact]
    public void EndProcess_ReturnsEndedOnlyAfterKillWaitConfirmsExit()
    {
        var process = new FakeControlledProcess { Name = "app", StartTime = StartTime };
        process.WaitResults.Enqueue(true);
        var platform = new FakeCpuPlatform();
        platform.Processes.Add(10, process);

        var result = CpuUsageScanner.EndProcess(Sample(10, "app"), platform, platform.SelfPid);

        Assert.Equal(CpuProcessEndStatus.Ended, result.Status);
        Assert.True(result.Succeeded);
        Assert.Equal(1, process.KillCount);
    }

    [Fact]
    public void EndProcess_KillWaitTimeoutIsNotReportedAsSuccess()
    {
        var process = new FakeControlledProcess { Name = "app", StartTime = StartTime };
        process.WaitResults.Enqueue(false);
        var platform = new FakeCpuPlatform();
        platform.Processes.Add(10, process);

        var result = CpuUsageScanner.EndProcess(Sample(10, "app"), platform, platform.SelfPid);

        Assert.Equal(CpuProcessEndStatus.TimedOut, result.Status);
        Assert.False(result.Succeeded);
        Assert.Equal(1, process.KillCount);
    }

    [Fact]
    public void ScanSamples_WindowEnumerationFailureConservativelyMarksEveryProcessWindowed()
    {
        var platform = CreateScanPlatform();
        platform.WindowProbeSucceeds = false;
        platform.WindowPids.Clear();
        var scanner = new CpuUsageScanner(platform, _ => { });

        var samples = scanner.ScanSamples();
        var (toKill, toDemote) = CpuUsageScanner.SelectCoolTargets(samples, platform.SelfPid);

        Assert.Single(samples);
        Assert.True(samples[0].HasWindow);
        Assert.Empty(toKill);
        Assert.Single(toDemote);
    }

    [Fact]
    public async Task CoolAsync_ReportsCandidatesFailuresAndSuccessfulDemotion()
    {
        var platform = CreateScanPlatform();
        var killTarget = new FakeControlledProcess { Name = "background", StartTime = StartTime };
        killTarget.WaitResults.Enqueue(false); // 强制结束请求后仍不退出
        var demoteTarget = new FakeControlledProcess { Name = "windowed", StartTime = StartTime };
        platform.Processes.Add(1, killTarget);
        platform.Processes.Add(2, demoteTarget);
        platform.ReadBatches = new Queue<IReadOnlyList<CpuProcessReading>>(new[]
        {
            (IReadOnlyList<CpuProcessReading>)new[]
            {
                Reading(1, "background", 0, 100),
                Reading(2, "windowed", 0, 100),
            },
            new[]
            {
                Reading(1, "background", TimeSpan.TicksPerSecond * 3 / 5, 100 + Stopwatch.Frequency),
                Reading(2, "windowed", TimeSpan.TicksPerSecond * 3 / 5, 100 + Stopwatch.Frequency),
            },
        });
        platform.WindowPids.Add(2);
        var scanner = new CpuUsageScanner(platform, _ => { });

        var result = await scanner.CoolAsync();

        Assert.Equal(2, result.Candidates);
        Assert.Equal(0, result.Killed);
        Assert.Equal(1, result.Demoted);
        Assert.Equal(1, result.Failed);
        Assert.Equal(0, result.AlreadyExited);
        Assert.Equal(1, killTarget.KillCount);
        Assert.Equal(1, demoteTarget.DemoteCount);
    }

    private static FakeCpuPlatform CreateScanPlatform()
    {
        var platform = new FakeCpuPlatform { SelfPid = 999, ProcessorCount = 1 };
        platform.ReadBatches = new Queue<IReadOnlyList<CpuProcessReading>>(new[]
        {
            (IReadOnlyList<CpuProcessReading>)new[] { Reading(1, "background", 0, 100) },
            new[]
            {
                Reading(1, "background", TimeSpan.TicksPerSecond * 3 / 5, 100 + Stopwatch.Frequency),
            },
        });
        return platform;
    }

    private static CpuProcessReading Reading(int pid, string name, long ticks, long timestamp)
        => new(pid, name, StartTime, ticks, timestamp);

    private static CpuProcessSample Sample(int pid, string name)
        => new(pid, name, 80, false, StartTime);

    private sealed class FakeCpuPlatform : ICpuProcessPlatform
    {
        public int SelfPid { get; set; } = 999;
        public int ProcessorCount { get; set; } = 1;
        public int OpenCount { get; private set; }
        public bool WindowProbeSucceeds { get; set; } = true;
        public HashSet<int> WindowPids { get; } = new();
        public Dictionary<int, FakeControlledProcess> Processes { get; } = new();
        public Queue<IReadOnlyList<CpuProcessReading>> ReadBatches { get; set; } = new();

        public IReadOnlyList<CpuProcessReading> ReadProcesses()
            => ReadBatches.Count > 0 ? ReadBatches.Dequeue() : Array.Empty<CpuProcessReading>();

        public bool TryGetWindowPids(out HashSet<int> pids)
        {
            pids = new HashSet<int>(WindowPids);
            return WindowProbeSucceeds;
        }

        public IControlledProcess OpenProcess(int pid)
        {
            OpenCount++;
            return Processes[pid];
        }
    }

    private sealed class FakeControlledProcess : IControlledProcess
    {
        private int _refreshCount;
        public string Name { get; set; } = "app";
        public DateTime StartTime { get; set; } = CpuProcessSafetyTests.StartTime;
        public bool HasExited { get; set; }
        public bool HasMainWindow { get; set; }
        public int KillCount { get; private set; }
        public int CloseCount { get; private set; }
        public int DemoteCount { get; private set; }
        public DateTime? ReplacementStartTime { get; set; }
        public int ReplaceIdentityOnRefresh { get; set; } = -1;
        public Queue<bool> WaitResults { get; } = new();

        public void Refresh()
        {
            _refreshCount++;
            if (_refreshCount == ReplaceIdentityOnRefresh && ReplacementStartTime.HasValue)
                StartTime = ReplacementStartTime.Value;
        }

        public bool RequestClose()
        {
            CloseCount++;
            return true;
        }

        public bool WaitForExit(TimeSpan timeout)
        {
            bool exited = WaitResults.Count > 0 && WaitResults.Dequeue();
            if (exited) HasExited = true;
            return exited;
        }

        public void Kill() => KillCount++;
        public void SetBelowNormalPriority() => DemoteCount++;
        public void Dispose() { }
    }
}
