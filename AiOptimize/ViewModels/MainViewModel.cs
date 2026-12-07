using System.IO;
using System.Reflection;
using System.Windows;
using AiOptimize.Models;
using AiOptimize.Services;
using AiOptimize.Utils;

namespace AiOptimize.ViewModels;

public sealed class MainViewModel : ViewModelBase
{
    /// <summary>当前版本号（与 csproj 的 &lt;Version&gt; 保持一致），显示在主窗口标题旁。</summary>
    public string VersionText =>
        "v" + (Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0");

    private readonly SystemMonitorService _monitor = new();
    private readonly TempFileCleaner _tempCleaner = new();
    private readonly DeepCleaner _deepCleaner = new();
    private readonly MemoryOptimizer _memoryOptimizer = new();
    private readonly CpuUsageScanner _cpuScanner = new();
    private readonly StartupManager _startupManager = new();
    private readonly BlueScreenAnalyzer _blueScreenAnalyzer = new();

    private double _cpuUsage;
    public double CpuUsage { get => _cpuUsage; set => SetProperty(ref _cpuUsage, value); }

    private double _memoryUsage;
    public double MemoryUsage { get => _memoryUsage; set => SetProperty(ref _memoryUsage, value); }

    private string _memoryText = "";
    public string MemoryText { get => _memoryText; set => SetProperty(ref _memoryText, value); }

    private IReadOnlyList<DiskUsageInfo> _disks = Array.Empty<DiskUsageInfo>();
    public IReadOnlyList<DiskUsageInfo> Disks
    {
        get => _disks;
        set
        {
            // 内容相同则不通知：磁盘列表每秒刷新，引用比较必然不等，
            // 逐元素值比较避免 ItemsControl 每秒全量重建可视化树
            if (_disks.Count == value.Count && _disks.SequenceEqual(value)) return;
            SetProperty(ref _disks, value);
        }
    }

    private bool _isTempSelected = true;
    public bool IsTempSelected
    {
        get => _isTempSelected;
        set { if (SetProperty(ref _isTempSelected, value)) OptimizeCommand?.RaiseCanExecuteChanged(); }
    }

    private bool _isDeepSelected = true;
    public bool IsDeepSelected
    {
        get => _isDeepSelected;
        set { if (SetProperty(ref _isDeepSelected, value)) OptimizeCommand?.RaiseCanExecuteChanged(); }
    }

    private bool _isMemorySelected = true;
    public bool IsMemorySelected
    {
        get => _isMemorySelected;
        set { if (SetProperty(ref _isMemorySelected, value)) OptimizeCommand?.RaiseCanExecuteChanged(); }
    }

    /// <summary>CPU 降温默认不勾选：会结束/降速其他程序，应由用户主动选择。</summary>
    private bool _isCpuCoolSelected;
    public bool IsCpuCoolSelected
    {
        get => _isCpuCoolSelected;
        set { if (SetProperty(ref _isCpuCoolSelected, value)) OptimizeCommand?.RaiseCanExecuteChanged(); }
    }

    private string _tempScanText = "扫描中…";
    public string TempScanText { get => _tempScanText; set => SetProperty(ref _tempScanText, value); }

    private string _deepScanText = "扫描中…";
    public string DeepScanText { get => _deepScanText; set => SetProperty(ref _deepScanText, value); }

    private IReadOnlyList<ScanItem> _tempDetails = Array.Empty<ScanItem>();
    public IReadOnlyList<ScanItem> TempDetails { get => _tempDetails; set => SetProperty(ref _tempDetails, value); }

    private IReadOnlyList<ScanItem> _deepDetails = Array.Empty<ScanItem>();
    public IReadOnlyList<ScanItem> DeepDetails { get => _deepDetails; set => SetProperty(ref _deepDetails, value); }

    private IReadOnlyList<ScanItem> _memoryDetails = Array.Empty<ScanItem>();
    public IReadOnlyList<ScanItem> MemoryDetails { get => _memoryDetails; set => SetProperty(ref _memoryDetails, value); }

    private string _memoryInfoText = "";
    public string MemoryInfoText { get => _memoryInfoText; set => SetProperty(ref _memoryInfoText, value); }

    private IReadOnlyList<CpuProcessItem> _cpuDetails = Array.Empty<CpuProcessItem>();
    public IReadOnlyList<CpuProcessItem> CpuDetails { get => _cpuDetails; set => SetProperty(ref _cpuDetails, value); }

    private string _startupCountText = "扫描中…";
    public string StartupCountText { get => _startupCountText; set => SetProperty(ref _startupCountText, value); }

    private string _blueScreenText = "扫描中…";
    public string BlueScreenText { get => _blueScreenText; set => SetProperty(ref _blueScreenText, value); }

    private string _cDriveSummaryText = "";
    public string CDriveSummaryText { get => _cDriveSummaryText; set => SetProperty(ref _cDriveSummaryText, value); }

    private bool _isOptimizing;
    public bool IsOptimizing
    {
        get => _isOptimizing;
        set
        {
            if (SetProperty(ref _isOptimizing, value))
            {
                OnPropertyChanged(nameof(IsNotOptimizing));
                OptimizeCommand.RaiseCanExecuteChanged();
            }
        }
    }

    /// <summary>供复选框 IsEnabled 反向绑定：优化进行中禁止改动选择。</summary>
    public bool IsNotOptimizing => !IsOptimizing;

    private double _progressValue;
    public double ProgressValue { get => _progressValue; set => SetProperty(ref _progressValue, value); }

    private string _progressText = "";
    public string ProgressText { get => _progressText; set => SetProperty(ref _progressText, value); }

    private string _resultText = "";
    public string ResultText { get => _resultText; set => SetProperty(ref _resultText, value); }

    private int _memoryRefreshRunning;
    private int _cpuRefreshRunning;
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private int _scanGeneration;
    private int _shutdown;
    private readonly object _shutdownLock = new();
    private Task? _shutdownTask;

    public AsyncRelayCommand OptimizeCommand { get; }

    public MainViewModel()
    {
        OptimizeCommand = new AsyncRelayCommand(
            async _ => await OptimizeAsync(),
            _ => !IsOptimizing && (IsTempSelected || IsDeepSelected || IsMemorySelected || IsCpuCoolSelected),
            ex => ResultText = $"优化过程中出现问题：{ex.Message}");

        _monitor.SnapshotUpdated += OnSnapshot;
        _monitor.Start();
        _ = RefreshScanAsync();
    }

    /// <summary>关闭监控并令在途扫描失效；优先使用监控服务将来可能提供的异步释放接口。</summary>
    public Task ShutdownAsync()
    {
        lock (_shutdownLock) return _shutdownTask ??= ShutdownCoreAsync();
    }

    /// <summary>保留同步入口以兼容现有调用方。</summary>
    public void Shutdown() => ShutdownAsync().GetAwaiter().GetResult();

    private async Task ShutdownCoreAsync()
    {
        Interlocked.Exchange(ref _shutdown, 1);
        Interlocked.Increment(ref _scanGeneration);
        _monitor.SnapshotUpdated -= OnSnapshot;

        // SystemMonitorService 实现了 IAsyncDisposable：取消后异步等待采集循环退出再释放资源
        await _monitor.DisposeAsync();
    }

    /// <summary>窗口最小化时暂停每秒采集，恢复窗口后继续。</summary>
    public void PauseMonitoring()
    {
        if (Volatile.Read(ref _shutdown) == 0) _monitor.Pause();
    }

    public void ResumeMonitoring()
    {
        if (Volatile.Read(ref _shutdown) == 0) _monitor.Resume();
    }

    public void RefreshStartupCount() => StartupCountText = ReadStartupCountText();

    private string ReadStartupCountText()
    {
        try { return $"{_startupManager.GetItems().Count} 个自启动项"; }
        catch { return "读取失败"; }
    }

    /// <summary>重扫最占内存的程序明细。明细面板展开瞬间调用一次，展开期间由定时器每分钟续刷。</summary>
    public async Task RefreshMemoryDetailsAsync()
    {
        if (IsOptimizing || Volatile.Read(ref _shutdown) == 1) return;
        if (Interlocked.Exchange(ref _memoryRefreshRunning, 1) == 1) return;
        try
        {
            await _operationGate.WaitAsync();
            try
            {
                if (IsOptimizing || Volatile.Read(ref _shutdown) == 1) return;
                var details = await _memoryOptimizer.ScanDetailsAsync();
                if (!IsOptimizing && Volatile.Read(ref _shutdown) == 0) MemoryDetails = details;
            }
            finally { _operationGate.Release(); }
        }
        catch { /* 扫描失败时保留旧列表 */ }
        finally { Interlocked.Exchange(ref _memoryRefreshRunning, 0); }
    }

    /// <summary>重扫最占 CPU 的程序明细。明细面板展开瞬间调用一次，展开期间由定时器续刷（CPU 波动快，刷新比内存密）。</summary>
    public async Task RefreshCpuDetailsAsync()
    {
        if (IsOptimizing || Volatile.Read(ref _shutdown) == 1) return;
        if (Interlocked.Exchange(ref _cpuRefreshRunning, 1) == 1) return; // 上一次采样未结束时跳过，避免叠加扫描
        try
        {
            await _operationGate.WaitAsync();
            try
            {
                if (IsOptimizing || Volatile.Read(ref _shutdown) == 1) return;
                var details = await _cpuScanner.ScanDetailsAsync();
                if (!IsOptimizing && Volatile.Read(ref _shutdown) == 0) CpuDetails = details;
            }
            finally { _operationGate.Release(); }
        }
        catch { /* 扫描失败时保留旧列表 */ }
        finally { Interlocked.Exchange(ref _cpuRefreshRunning, 0); }
    }

    /// <summary>按完整实例身份结束明细行内全部进程；返回逐个实例的真实结果。</summary>
    public Task<IReadOnlyList<CpuProcessEndResult>> EndCpuProcessesAsync(CpuProcessItem item) =>
        CpuUsageScanner.EndProcessesAsync(item.Instances);

    private void OnSnapshot(SystemSnapshot snapshot)
    {
        if (Volatile.Read(ref _shutdown) == 1) return;
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            if (Volatile.Read(ref _shutdown) == 1) return;
            CpuUsage = snapshot.CpuUsage;
            MemoryUsage = snapshot.MemoryUsage;
            MemoryText = $"{ByteFormatter.Format((double)snapshot.MemoryUsedBytes)} / {ByteFormatter.Format((double)snapshot.MemoryTotalBytes)}";
            MemoryInfoText = $"当前使用率 {snapshot.MemoryUsage:0.#}%";
            Disks = snapshot.Disks;
            UpdateCDriveSummary(snapshot.Disks);
        });
    }

    /// <summary>C盘清理入口卡片的状态文本：显示系统盘剩余空间，随每秒快照自动刷新。</summary>
    private void UpdateCDriveSummary(IReadOnlyList<DiskUsageInfo> disks)
    {
        string root = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows))?.TrimEnd('\\') ?? "C:";
        var disk = disks.FirstOrDefault(d => string.Equals(d.Name, root, StringComparison.OrdinalIgnoreCase));
        CDriveSummaryText = disk is null ? "" : $"C 盘剩余 {ByteFormatter.Format(disk.FreeBytes)}";
    }

    private async Task RefreshScanAsync()
    {
        int generation = Interlocked.Increment(ref _scanGeneration);
        if (IsOptimizing || Volatile.Read(ref _shutdown) == 1) return;

        await _operationGate.WaitAsync();
        try
        {
            if (!IsCurrentScan(generation) || IsOptimizing) return;
            TempScanText = "扫描中…";
            DeepScanText = "扫描中…";

            // 每个子扫描独立容错；每次回写前核对代次，过期扫描不得覆盖新一轮结果。
            try
            {
                var tempDetails = await _tempCleaner.ScanDetailsAsync();
                if (!IsCurrentScan(generation)) return;
                TempDetails = tempDetails;
                TempScanText = $"可清理 {ByteFormatter.Format(tempDetails.Sum(d => d.Bytes))}";
            }
            catch { if (IsCurrentScan(generation)) TempScanText = "读取失败"; }

            if (!IsCurrentScan(generation) || IsOptimizing) return;
            try
            {
                var deepDetails = await _deepCleaner.ScanDetailsAsync();
                if (!IsCurrentScan(generation)) return;
                DeepDetails = deepDetails;
                DeepScanText = $"可清理 {ByteFormatter.Format(deepDetails.Sum(d => d.Bytes))}";
            }
            catch { if (IsCurrentScan(generation)) DeepScanText = "读取失败"; }

            if (!IsCurrentScan(generation) || IsOptimizing) return;
            try
            {
                var memoryDetails = await _memoryOptimizer.ScanDetailsAsync();
                if (!IsCurrentScan(generation)) return;
                MemoryDetails = memoryDetails;
            }
            catch { /* 内存明细读取失败时保留旧值 */ }

            if (!IsCurrentScan(generation) || IsOptimizing) return;
            try
            {
                var blueScreens = await _blueScreenAnalyzer.ScanAsync();
                if (!IsCurrentScan(generation)) return;
                // 读取失败必须显示失败，不能显示“未发现蓝屏记录”这种伪健康结论
                BlueScreenText = !blueScreens.Succeeded
                    ? "蓝屏记录读取失败"
                    : blueScreens.Events.Count > 0
                        ? $"发现 {blueScreens.Events.Count} 次蓝屏{(blueScreens.Truncated ? "（仅统计最近 50 条）" : "")}"
                        : "未发现蓝屏记录";
            }
            catch { if (IsCurrentScan(generation)) BlueScreenText = "读取失败"; }

            if (!IsCurrentScan(generation) || IsOptimizing) return;
            try
            {
                string startupCountText = await Task.Run(ReadStartupCountText);
                if (!IsCurrentScan(generation)) return;
                StartupCountText = startupCountText;
            }
            catch { if (IsCurrentScan(generation)) StartupCountText = "读取失败"; }
        }
        finally { _operationGate.Release(); }
    }

    private bool IsCurrentScan(int generation) =>
        generation == Volatile.Read(ref _scanGeneration) && Volatile.Read(ref _shutdown) == 0;

    private async Task OptimizeAsync()
    {
        IsOptimizing = true;
        ResultText = "";
        ProgressValue = 0;
        var summary = new List<string>();
        var total = new CleanResult();
        // 快照选择状态：优化过程中复选框已禁用，但防御性快照避免中途变化导致进度计算错误
        bool doTemp = IsTempSelected, doDeep = IsDeepSelected, doMemory = IsMemorySelected, doCpuCool = IsCpuCoolSelected;
        int steps = (doTemp ? 1 : 0) + (doDeep ? 1 : 0) + (doMemory ? 1 : 0) + (doCpuCool ? 1 : 0);
        if (steps == 0) { IsOptimizing = false; return; }
        int done = 0;

        // 优化开始后，仍在途的旧扫描结果一律作废；清理则等待当前扫描退出同一操作闸门。
        Interlocked.Increment(ref _scanGeneration);
        try
        {
            ProgressText = "正在等待扫描完成…";
            await _operationGate.WaitAsync();
            try
            {
                if (Volatile.Read(ref _shutdown) == 1) return;
                if (doTemp)
                {
                    ProgressText = "正在清理临时文件…";
                    total.Merge(await _tempCleaner.CleanAsync());
                    ProgressValue = ++done * 100.0 / steps;
                }

                if (doDeep)
                {
                    ProgressText = "正在深度清理垃圾文件…";
                    total.Merge(await _deepCleaner.CleanAsync());
                    ProgressValue = ++done * 100.0 / steps;
                }

                if (total.BytesFreed > 0)
                    summary.Add($"释放磁盘空间 {ByteFormatter.Format(total.BytesFreed)}");

                if (doMemory)
                {
                    ProgressText = "正在释放内存…";
                    var mem = await _memoryOptimizer.OptimizeAsync();
                    ProgressValue = ++done * 100.0 / steps;
                    // 读取失败时显示明确失败，不能渲染成“0% → 0%”的伪结果
                    if (mem.BeforeUsage is double before && mem.AfterUsage is double after)
                        summary.Add($"内存使用率 {before:0.#}% → {after:0.#}%");
                    else
                        summary.Add("内存状态读取失败，未统计使用率变化");
                    if (mem.StandbyListStatus != StandbyListPurgeStatus.Succeeded)
                        summary.Add(mem.StandbyListStatus switch
                        {
                            StandbyListPurgeStatus.PrivilegeUnavailable
                                => "系统权限不足，未清空待机内存列表",
                            StandbyListPurgeStatus.Failed
                                => $"待机内存列表清理失败：{mem.ErrorMessage ?? "未知原因"}",
                            _ => "待机内存列表清理未执行",
                        });
                }

                if (doCpuCool)
                {
                    ProgressText = "正在为 CPU 降温…";
                    var cool = await _cpuScanner.CoolAsync();
                    ProgressValue = ++done * 100.0 / steps;
                    // 区分“没有候选”与“有候选但全部处理失败”，不把失败显示成“没有需要处理”
                    if (cool.Candidates == 0)
                    {
                        summary.Add("CPU 降温：没有发现需要处理的高占用程序");
                    }
                    else
                    {
                        var parts = new List<string>();
                        if (cool.Killed > 0) parts.Add($"结束 {cool.Killed} 个高占用后台进程");
                        if (cool.Demoted > 0) parts.Add($"{cool.Demoted} 个程序已降速");
                        if (cool.AlreadyExited > 0) parts.Add($"{cool.AlreadyExited} 个已自行退出");
                        if (cool.Failed > 0) parts.Add($"{cool.Failed} 个处理失败（可能无权限）");
                        summary.Add("CPU 降温：" + string.Join("，", parts));
                    }
                }

                if (total.FilesSkipped > 0)
                    summary.Add($"跳过 {total.FilesSkipped} 个被占用文件");
                foreach (var note in total.Notes.Distinct())
                    summary.Add(note);

                ProgressText = "优化完成";
                ResultText = summary.Count > 0
                    ? "✔ " + string.Join("，", summary)
                    : "✔ 已完成，没有发现需要清理的内容";
            }
            finally { _operationGate.Release(); }
        }
        catch (Exception ex)
        {
            ProgressText = "";
            ResultText = $"优化过程中出现问题：{ex.Message}";
        }
        finally
        {
            IsOptimizing = false;
            if (Volatile.Read(ref _shutdown) == 0) _ = RefreshScanAsync();
        }
    }
}
