using System.Collections.Concurrent;
using System.Threading;
using AiOptimize.Models;
using AiOptimize.Services;

namespace AiOptimize.Tests;

public class SystemMonitorServiceTests
{
    [Fact]
    public void CpuSampler_UsesGetSystemTimesDeltaAndFirstSampleIsUnavailable()
    {
        var platform = new FakeMonitorPlatform();
        platform.Times.Enqueue(new SystemCpuTimes(100, 1000, 500));
        platform.Times.Enqueue(new SystemCpuTimes(200, 1300, 800));
        var sampler = new SystemCpuSampler(platform);

        Assert.False(sampler.TrySample(out _));
        Assert.True(sampler.TrySample(out double usage));
        Assert.Equal((600.0 - 100.0) * 100.0 / 600.0, usage, 3);
    }

    [Fact]
    public void CpuSampler_ReadFailureIsUnavailableNotZeroPercent()
    {
        var platform = new FakeMonitorPlatform { SystemTimesAvailable = false };
        var sampler = new SystemCpuSampler(platform);

        Assert.False(sampler.TrySample(out _));
    }

    [Fact]
    public void CpuSampler_RejectsRegressedOrInconsistentCounters()
    {
        var previous = new SystemCpuTimes(100, 1000, 500);

        Assert.False(SystemCpuSampler.TryCalculateUsage(previous, new SystemCpuTimes(99, 1100, 600), out _));
        Assert.False(SystemCpuSampler.TryCalculateUsage(previous, new SystemCpuTimes(2000, 1100, 600), out _));
        Assert.False(SystemCpuSampler.TryCalculateUsage(previous, previous, out _));
    }

    [Fact]
    public void Reset_EstablishesFreshBaselineAfterResume()
    {
        var platform = new FakeMonitorPlatform();
        platform.Times.Enqueue(new SystemCpuTimes(0, 0, 0));
        platform.Times.Enqueue(new SystemCpuTimes(50, 100, 0));
        platform.Times.Enqueue(new SystemCpuTimes(1000, 2000, 0));
        platform.Times.Enqueue(new SystemCpuTimes(1050, 2100, 0));
        var sampler = new SystemCpuSampler(platform);
        Assert.False(sampler.TrySample(out _));
        Assert.True(sampler.TrySample(out _));

        sampler.Reset();

        Assert.True(sampler.TrySample(out double usage));
        Assert.Equal(50.0, usage, 3);
    }

    [Fact]
    public void TryCapture_MemoryFailureReturnsNoSnapshotInsteadOfZeroValues()
    {
        var platform = new FakeMonitorPlatform { MemoryAvailable = false };
        platform.Times.Enqueue(new SystemCpuTimes(0, 0, 0));
        platform.Times.Enqueue(new SystemCpuTimes(50, 100, 0));
        var service = new SystemMonitorService(platform);

        Assert.False(service.TryCapture(out var first));
        Assert.Null(first);
        Assert.False(service.TryCapture(out var second));
        Assert.Null(second);
        Assert.Throws<InvalidOperationException>(() => service.Capture());
    }

    [Fact]
    public async Task Start_DoesNotCaptureSynchronizationContext_AndDisposeAsyncWaitsForExit()
    {
        var platform = new FakeMonitorPlatform { AutoAdvanceTimes = true };
        var service = new SystemMonitorService(platform);
        var snapshotReceived = new TaskCompletionSource<SystemSnapshot>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        service.SnapshotUpdated += snapshot => snapshotReceived.TrySetResult(snapshot);

        // 用“专属线程的 SynchronizationContext”模拟 WPF Dispatcher：若监控循环误捕获调用方上下文，
        // 续体就会被 Post 到该线程并在那里采集（PostCount>0 / 采集线程=专属线程），回归立即暴露。
        using var dispatcher = new SingleThreadSyncContext();
        var starter = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(dispatcher.Context);
            service.Start();
        })
        { IsBackground = true };
        starter.Start();
        Assert.True(starter.Join(TimeSpan.FromSeconds(2)));

        var snapshot = await snapshotReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await service.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(50.0, snapshot.CpuUsage, 3);
        Assert.Equal(1000UL, snapshot.MemoryTotalBytes);
        Assert.Equal(250UL, snapshot.MemoryUsedBytes);
        Assert.Null(platform.CaptureContext);
        Assert.Equal(0, dispatcher.PostCount);
        Assert.NotEqual(dispatcher.ThreadId, platform.CaptureThreadId);
        Assert.Throws<ObjectDisposedException>(() => service.Start());
        await service.DisposeAsync();
    }

    /// <summary>单线程 SynchronizationContext：记录 Post 次数与其执行线程。</summary>
    private sealed class SingleThreadSyncContext : SynchronizationContext, IDisposable
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = new();
        private readonly Thread _thread;

        public SingleThreadSyncContext()
        {
            _thread = new Thread(Loop) { IsBackground = true };
            _thread.Start();
        }

        public SynchronizationContext Context => this;
        public int PostCount { get; private set; }
        public int ThreadId => _thread.ManagedThreadId;

        public override void Post(SendOrPostCallback d, object? state)
        {
            PostCount++;
            _queue.Add((d, state));
        }

        public override void Send(SendOrPostCallback d, object? state) => d(state);

        private void Loop()
        {
            foreach (var (callback, state) in _queue.GetConsumingEnumerable())
                callback(state);
        }

        public void Dispose()
        {
            _queue.CompleteAdding();
            try { _thread.Join(TimeSpan.FromSeconds(2)); } catch { }
            _queue.Dispose();
        }
    }

    private sealed class FakeMonitorPlatform : ISystemMonitorPlatform
    {
        private long _tick;
        public Queue<SystemCpuTimes> Times { get; } = new();
        public bool SystemTimesAvailable { get; set; } = true;
        public bool MemoryAvailable { get; set; } = true;
        public bool AutoAdvanceTimes { get; set; }
        public SynchronizationContext? CaptureContext { get; private set; }
        public int CaptureThreadId { get; private set; }

        public bool TryGetSystemTimes(out SystemCpuTimes times)
        {
            if (!SystemTimesAvailable)
            {
                times = default;
                return false;
            }
            if (AutoAdvanceTimes)
            {
                long tick = Interlocked.Increment(ref _tick);
                times = new SystemCpuTimes((ulong)(tick * 50), (ulong)(tick * 100), 0);
                return true;
            }
            if (Times.Count > 0)
            {
                times = Times.Dequeue();
                return true;
            }
            times = default;
            return false;
        }

        public bool TryGetPhysicalMemory(out ulong totalBytes, out ulong usedBytes)
        {
            CaptureContext = SynchronizationContext.Current;
            CaptureThreadId = Environment.CurrentManagedThreadId;
            totalBytes = 1000;
            usedBytes = 250;
            return MemoryAvailable;
        }

        public IReadOnlyList<DiskUsageInfo> GetDisks() => Array.Empty<DiskUsageInfo>();
    }
}
