using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using AiOptimize.Services;
using AiOptimize.ViewModels;
using AiOptimize.Views;

namespace AiOptimize;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel = new();

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _viewModel;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        FitToWorkArea();
        // 纯展示窗口：拦掉搜狗等 IME 注入的 64Hz UI 定时器，避免空转耗 CPU
        ImeTimerGuard.Install();
    }

    /// <summary>按当前显示器实际 WorkArea 调整初始尺寸，并将物理像素换算为当前 DPI 下的 WPF 单位。</summary>
    private void FitToWorkArea()
    {
        if (PresentationSource.FromVisual(this) is not HwndSource source || source.CompositionTarget is null) return;
        IntPtr monitor = MonitorFromWindow(source.Handle, MonitorDefaultToNearest);
        var info = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info)) return;

        var transform = source.CompositionTarget.TransformFromDevice;
        var topLeft = transform.Transform(new Point(info.WorkArea.Left, info.WorkArea.Top));
        var bottomRight = transform.Transform(new Point(info.WorkArea.Right, info.WorkArea.Bottom));
        var workArea = new Rect(topLeft, bottomRight);
        if (workArea.Width <= 0 || workArea.Height <= 0) return;

        MinWidth = Math.Min(840, workArea.Width);
        MinHeight = Math.Min(680, workArea.Height);
        Width = Math.Min(940, workArea.Width);
        Height = Math.Min(800, workArea.Height);
        Left = workArea.Left + Math.Max(0, (workArea.Width - Width) / 2);
        Top = workArea.Top + Math.Max(0, (workArea.Height - Height) / 2);
    }

    private const uint MonitorDefaultToNearest = 2;

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public uint Size;
        public NativeRect Monitor;
        public NativeRect WorkArea;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    protected override async void OnContentRendered(EventArgs e)
    {
        base.OnContentRendered(e);
        // 后台静默检查更新：失败不打扰，发现新版本才弹窗
        await CheckForUpdatesAsync();
    }

    /// <summary>延迟数秒后查询 GitHub Releases；有新版本才弹出更新窗口。</summary>
    private async Task CheckForUpdatesAsync()
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(2)); // 等主窗口先渲染完，避免启动卡顿
            if (!IsVisible) return;
            var currentVersion = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(1, 0, 0);
            var update = await UpdateService.CheckLatestAsync(currentVersion);
            if (update is null) return;
            Dispatcher.Invoke(() =>
            {
                if (IsVisible)
                    new UpdateWindow(update) { Owner = this }.ShowDialog();
            });
        }
        catch
        {
            // 更新检查失败不影响使用
        }
    }

    private void OnManageStartupClick(object sender, RoutedEventArgs e)
    {
        ImeTimerGuard.Suspend(); // 该窗口有搜索框，需要保留中文输入
        try
        {
            var window = new StartupManagerWindow { Owner = this };
            window.ShowDialog();
            _viewModel.RefreshStartupCount();
        }
        finally
        {
            ImeTimerGuard.Resume();
        }
    }

    private void OnBlueScreenClick(object sender, RoutedEventArgs e)
    {
        var window = new BlueScreenWindow { Owner = this };
        window.ShowDialog();
    }

    private DispatcherTimer? _memoryDetailTimer;
    private DispatcherTimer? _cpuDetailTimer;

    /// <summary>内存明细展开时立即刷新一次，并启动每分钟续刷；只在展开期间刷新，收起即停。</summary>
    private void OnMemoryDetailChecked(object sender, RoutedEventArgs e)
    {
        _ = _viewModel.RefreshMemoryDetailsAsync();
        _memoryDetailTimer ??= CreateRefreshTimer(TimeSpan.FromSeconds(60), _viewModel.RefreshMemoryDetailsAsync);
        if (WindowState != WindowState.Minimized) _memoryDetailTimer.Start();
    }

    private void OnMemoryDetailUnchecked(object sender, RoutedEventArgs e) => _memoryDetailTimer?.Stop();

    /// <summary>CPU 明细展开时立即刷新一次，展开期间每 5 秒续刷；收起即停。</summary>
    private void OnCpuDetailChecked(object sender, RoutedEventArgs e)
    {
        _ = _viewModel.RefreshCpuDetailsAsync();
        _cpuDetailTimer ??= CreateRefreshTimer(TimeSpan.FromSeconds(5), _viewModel.RefreshCpuDetailsAsync);
        if (WindowState != WindowState.Minimized) _cpuDetailTimer.Start();
    }

    private void OnCpuDetailUnchecked(object sender, RoutedEventArgs e) => _cpuDetailTimer?.Stop();

    /// <summary>定时刷新：窗口不可见或最小化时跳过，避免在后台白跑进程枚举。</summary>
    private DispatcherTimer CreateRefreshTimer(TimeSpan interval, Func<Task> refresh)
    {
        var timer = new DispatcherTimer { Interval = interval };
        timer.Tick += (_, _) =>
        {
            if (!IsVisible || WindowState == WindowState.Minimized) return;
            _ = refresh();
        };
        return timer;
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        if (WindowState == WindowState.Minimized) PauseLiveUpdates();
        else ResumeLiveUpdates();
    }

    /// <summary>最小化后暂停每秒监控与明细刷新，恢复窗口时立即补一次数据。</summary>
    private void PauseLiveUpdates()
    {
        _viewModel.PauseMonitoring();
        _cpuDetailTimer?.Stop();
        _memoryDetailTimer?.Stop();
    }

    private void ResumeLiveUpdates()
    {
        _viewModel.ResumeMonitoring();
        if (CpuDetailToggle.IsChecked == true)
        {
            _cpuDetailTimer?.Start();
            _ = _viewModel.RefreshCpuDetailsAsync();
        }
        if (MemoryDetailToggle.IsChecked == true)
        {
            _memoryDetailTimer?.Start();
            _ = _viewModel.RefreshMemoryDetailsAsync();
        }
    }

    /// <summary>明细列表「结束」：确认后按实例身份结束该行全部进程，完成即刷新列表。</summary>
    private async void OnEndCpuProcessClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not AiOptimize.Models.CpuProcessItem item) return;
        var confirm = MessageBox.Show(this,
            $"确定结束「{item.Name}」的 {item.Instances.Count} 个进程吗？\n未保存的数据可能会丢失。",
            "结束进程", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.OK) return;

        var results = await _viewModel.EndCpuProcessesAsync(item);
        int ended = results.Count(r => r.Succeeded);
        if (ended == results.Count)
        {
            _viewModel.ResultText = $"已结束 {item.Name}";
        }
        else
        {
            var reasons = results.Where(r => !r.Succeeded)
                .GroupBy(r => r.Status switch
                {
                    CpuProcessEndStatus.Protected => "关键进程受保护",
                    CpuProcessEndStatus.IdentityMismatch => "PID 已被复用，已放弃",
                    CpuProcessEndStatus.InvalidIdentity => "无法确认进程身份",
                    CpuProcessEndStatus.TimedOut => "等待退出超时",
                    CpuProcessEndStatus.Failed => "无权限或结束失败",
                    _ => "未知原因",
                }, StringComparer.OrdinalIgnoreCase)
                .Select(g => $"{g.Key}×{g.Count()}");
            _viewModel.ResultText = $"已结束 {ended}/{results.Count} 个进程（{string.Join("，", reasons)}）";
        }
        await _viewModel.RefreshCpuDetailsAsync();
    }

    private void OnHelpClick(object sender, RoutedEventArgs e)
    {
        var window = new HelpWindow { Owner = this };
        window.ShowDialog();
    }

    private void OnBigFilesClick(object sender, RoutedEventArgs e)
    {
        var window = new BigFilesWindow { Owner = this };
        window.ShowDialog();
    }

    private void OnCDriveCleanClick(object sender, RoutedEventArgs e)
    {
        var window = new CDriveCleanWindow { Owner = this };
        window.ShowDialog();
    }

    protected override async void OnClosed(EventArgs e)
    {
        _memoryDetailTimer?.Stop();
        _cpuDetailTimer?.Stop();
        try { await _viewModel.ShutdownAsync(); }
        finally { base.OnClosed(e); }
    }
}
