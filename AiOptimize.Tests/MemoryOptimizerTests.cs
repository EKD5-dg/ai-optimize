using AiOptimize.Services;

namespace AiOptimize.Tests;

public class MemoryOptimizerTests
{
    [Fact]
    public void Optimize_ValidReadsAndPurge_ReturnsRealUsageAndFreedBytes()
    {
        var platform = new FakeMemoryPlatform();
        platform.Reads.Enqueue((true, new PhysicalMemoryStatus(1000, 400)));
        platform.Reads.Enqueue((true, new PhysicalMemoryStatus(1000, 500)));
        platform.TrimResult = new WorkingSetTrimResult(3, 1);
        var optimizer = new MemoryOptimizer(platform);

        var result = optimizer.Optimize();

        Assert.True(result.Succeeded);
        Assert.Equal(60.0, result.BeforeUsage);
        Assert.Equal(50.0, result.AfterUsage);
        Assert.Equal(100, result.FreedBytes);
        Assert.Equal(3, result.ProcessesTrimmed);
        Assert.Equal(1, result.ProcessesFailed);
        Assert.Equal(StandbyListPurgeStatus.Succeeded, result.StandbyListStatus);
        Assert.Null(result.ErrorMessage);
    }

    [Fact]
    public void Optimize_InitialMemoryReadFailure_DoesNotTrimPurgeOrReturnZeroSuccess()
    {
        var platform = new FakeMemoryPlatform();
        platform.Reads.Enqueue((false, default));
        var optimizer = new MemoryOptimizer(platform);

        var result = optimizer.Optimize();

        Assert.False(result.Succeeded);
        Assert.Null(result.BeforeUsage);
        Assert.Null(result.AfterUsage);
        Assert.Null(result.FreedBytes);
        Assert.Equal(StandbyListPurgeStatus.NotAttempted, result.StandbyListStatus);
        Assert.Equal(0, platform.TrimCalls);
        Assert.Equal(0, platform.PurgeCalls);
        Assert.Contains("初始内存状态失败", result.ErrorMessage);
    }

    [Fact]
    public void Optimize_FinalMemoryReadFailure_KeepsActionsButDoesNotInventFreedBytes()
    {
        var platform = new FakeMemoryPlatform();
        platform.Reads.Enqueue((true, new PhysicalMemoryStatus(1000, 400)));
        platform.Reads.Enqueue((false, default));
        platform.TrimResult = new WorkingSetTrimResult(2, 1);
        var optimizer = new MemoryOptimizer(platform);

        var result = optimizer.Optimize();

        Assert.False(result.Succeeded);
        Assert.Equal(60.0, result.BeforeUsage);
        Assert.Null(result.AfterUsage);
        Assert.Null(result.FreedBytes);
        Assert.Equal(2, result.ProcessesTrimmed);
        Assert.Equal(1, result.ProcessesFailed);
        Assert.Equal(1, platform.TrimCalls);
        Assert.Equal(1, platform.PurgeCalls);
        Assert.Contains("优化后内存状态失败", result.ErrorMessage);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1000, 1001)]
    public void Optimize_InvalidMemoryStatus_IsFailureRatherThanZeroOrOverflow(ulong total, ulong available)
    {
        var platform = new FakeMemoryPlatform();
        platform.Reads.Enqueue((true, new PhysicalMemoryStatus(total, available)));
        var optimizer = new MemoryOptimizer(platform);

        var result = optimizer.Optimize();

        Assert.False(result.Succeeded);
        Assert.Null(result.BeforeUsage);
        Assert.Null(result.FreedBytes);
        Assert.Equal(0, platform.TrimCalls);
        Assert.Equal(0, platform.PurgeCalls);
    }

    [Fact]
    public void Optimize_StandbyPrivilegeFailureIsNotOverallSuccess()
    {
        var platform = new FakeMemoryPlatform();
        platform.Reads.Enqueue((true, new PhysicalMemoryStatus(1000, 400)));
        platform.Reads.Enqueue((true, new PhysicalMemoryStatus(1000, 500)));
        platform.PurgeResult = new StandbyListPurgeResult(
            StandbyListPurgeStatus.PrivilegeUnavailable, "特权不足");
        var optimizer = new MemoryOptimizer(platform);

        var result = optimizer.Optimize();

        Assert.False(result.Succeeded);
        Assert.Equal(100, result.FreedBytes);
        Assert.Equal(StandbyListPurgeStatus.PrivilegeUnavailable, result.StandbyListStatus);
        Assert.Equal("特权不足", result.ErrorMessage);
    }

    [Fact]
    public void Optimize_PurgeExceptionIsReportedAndDoesNotDiscardValidStatistics()
    {
        var platform = new FakeMemoryPlatform { ThrowOnPurge = true };
        platform.Reads.Enqueue((true, new PhysicalMemoryStatus(1000, 400)));
        platform.Reads.Enqueue((true, new PhysicalMemoryStatus(1000, 450)));
        var optimizer = new MemoryOptimizer(platform);

        var result = optimizer.Optimize();

        Assert.False(result.Succeeded);
        Assert.Equal(50, result.FreedBytes);
        Assert.Equal(StandbyListPurgeStatus.Failed, result.StandbyListStatus);
        Assert.Contains("模拟清理异常", result.ErrorMessage);
    }

    private sealed class FakeMemoryPlatform : IMemoryOptimizationPlatform
    {
        public Queue<(bool Succeeded, PhysicalMemoryStatus Status)> Reads { get; } = new();
        public WorkingSetTrimResult TrimResult { get; set; } = new(0, 0);
        public StandbyListPurgeResult PurgeResult { get; set; } =
            new(StandbyListPurgeStatus.Succeeded);
        public int TrimCalls { get; private set; }
        public int PurgeCalls { get; private set; }
        public bool ThrowOnPurge { get; set; }

        public bool TryReadMemory(out PhysicalMemoryStatus status)
        {
            if (Reads.Count == 0)
            {
                status = default;
                return false;
            }
            var read = Reads.Dequeue();
            status = read.Status;
            return read.Succeeded;
        }

        public WorkingSetTrimResult TrimWorkingSets(int selfPid)
        {
            TrimCalls++;
            return TrimResult;
        }

        public StandbyListPurgeResult PurgeStandbyList()
        {
            PurgeCalls++;
            if (ThrowOnPurge) throw new InvalidOperationException("模拟清理异常");
            return PurgeResult;
        }
    }
}
