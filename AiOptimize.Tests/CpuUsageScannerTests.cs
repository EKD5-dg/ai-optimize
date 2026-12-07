using System.Diagnostics;
using AiOptimize.Models;
using AiOptimize.Services;

namespace AiOptimize.Tests;

public class CpuUsageScannerTests
{
    private static readonly DateTime StartTime = new(2026, 12, 7, 8, 0, 0, DateTimeKind.Local);

    [Fact]
    public void Summarize_GroupsByNameSumsUsageAndPreservesEveryInstanceIdentity()
    {
        var first = new CpuProcessSample(10, "chrome", 12.5, false, StartTime);
        var second = new CpuProcessSample(20, "chrome", 7.5, false, StartTime.AddMinutes(1));
        var input = new[] { first, second, new CpuProcessSample(30, "code", 3.0, true, StartTime) };

        var result = CpuUsageScanner.SummarizeProcesses(input, top: 8);

        Assert.Equal(2, result.Count);
        Assert.Equal("chrome ×2", result[0].Name);
        Assert.Equal(20.0, result[0].Usage, 3);
        Assert.Equal(new[] { 10, 20 }, result[0].Pids);
        Assert.Equal(new[] { first, second }, result[0].Instances);
        Assert.Equal(StartTime, result[0].Instances[0].StartTime);
        Assert.Equal(StartTime.AddMinutes(1), result[0].Instances[1].StartTime);
        Assert.Equal("code", result[1].Name);
        Assert.Equal(new[] { 30 }, result[1].Pids);
    }

    [Fact]
    public void Summarize_OrdersByUsageDescendingAndTakesTop()
    {
        var input = new[]
        {
            new CpuProcessSample(1, "a", 1.0, false),
            new CpuProcessSample(2, "b", 55.0, false),
            new CpuProcessSample(3, "c", 30.0, false),
            new CpuProcessSample(4, "d", 10.0, false),
        };

        var result = CpuUsageScanner.SummarizeProcesses(input, top: 2);

        Assert.Equal(new[] { "b", "c" }, result.Select(r => r.Name));
    }

    [Fact]
    public void Summarize_EmptyInput_ReturnsEmpty()
        => Assert.Empty(CpuUsageScanner.SummarizeProcesses(Array.Empty<CpuProcessSample>(), top: 8));

    [Fact]
    public void CoolTargets_WindowlessHighUsage_GoesToKill_Windowed_GoesToDemote()
    {
        var input = new[]
        {
            new CpuProcessSample(1, "stuckupdater", 60.0, false, StartTime),
            new CpuProcessSample(2, "chrome", 55.0, true, StartTime),
        };

        var (toKill, toDemote) = CpuUsageScanner.SelectCoolTargets(input, selfPid: 999);

        Assert.Single(toKill);
        Assert.Equal("stuckupdater", toKill[0].Name);
        Assert.Single(toDemote);
        Assert.Equal("chrome", toDemote[0].Name);
    }

    [Fact]
    public void CoolTargets_SkipsLowUsageSelfPidZeroCriticalAndInvalidIdentity()
    {
        var input = new[]
        {
            new CpuProcessSample(1, "notepad", 49.0, false, StartTime),
            new CpuProcessSample(2, "self", 80.0, false, StartTime),
            new CpuProcessSample(0, "idle", 100.0, false, StartTime),
            new CpuProcessSample(4, "csrss", 70.0, false, StartTime),
            new CpuProcessSample(5, "lsass.exe", 70.0, false, StartTime),
            new CpuProcessSample(6, "unknown", 90.0, false),
        };

        var (toKill, toDemote) = CpuUsageScanner.SelectCoolTargets(input, selfPid: 2);

        Assert.Empty(toKill);
        Assert.Empty(toDemote);
    }

    [Fact]
    public void CoolTargets_CaseInsensitiveCriticalCheck()
    {
        var input = new[] { new CpuProcessSample(1, "CSRSs", 90.0, false, StartTime) };

        var (toKill, toDemote) = CpuUsageScanner.SelectCoolTargets(input, selfPid: 999);

        Assert.Empty(toKill);
        Assert.Empty(toDemote);
    }

    [Fact]
    public void CpuUsage_UsesEachProcessOwnTimestamps()
    {
        long frequency = Stopwatch.Frequency;
        var startA = new CpuProcessReading(1, "a", StartTime, 0, 100);
        var endA = startA with
        {
            ProcessorTicks = TimeSpan.TicksPerSecond,
            Timestamp = 100 + frequency * 2,
        };
        var startB = new CpuProcessReading(2, "b", StartTime, 0, 900);
        var endB = startB with
        {
            ProcessorTicks = TimeSpan.TicksPerSecond / 4,
            Timestamp = 900 + frequency / 2,
        };

        Assert.True(CpuUsageScanner.TryCalculateUsage(startA, endA, 1, out double usageA));
        Assert.True(CpuUsageScanner.TryCalculateUsage(startB, endB, 1, out double usageB));
        Assert.Equal(50.0, usageA, 3);
        Assert.Equal(50.0, usageB, 3);
    }

    [Fact]
    public void CpuUsage_RejectsPidReuseEvenWhenNameIsSame()
    {
        var start = new CpuProcessReading(10, "app", StartTime, 0, 100);
        var end = start with
        {
            StartTime = StartTime.AddSeconds(1),
            ProcessorTicks = TimeSpan.TicksPerSecond,
            Timestamp = 100 + Stopwatch.Frequency,
        };

        Assert.False(CpuUsageScanner.TryCalculateUsage(start, end, 1, out _));
    }
}
