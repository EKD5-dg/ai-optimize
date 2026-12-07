using System.Windows;
using AiOptimize.Services;

namespace AiOptimize.ViewModels;

public sealed class DiskCheckViewModel : ViewModelBase
{
    private string _statusText = $"正在检查系统盘（{DiskCheckRunner.SystemDrive}），大约需要 1-3 分钟，请稍候…";
    public string StatusText { get => _statusText; set => SetProperty(ref _statusText, value); }

    private bool _isRunning = true;
    public bool IsRunning { get => _isRunning; set => SetProperty(ref _isRunning, value); }

    private string _resultText = "";
    public string ResultText { get => _resultText; set => SetProperty(ref _resultText, value); }

    private bool _isHealthy;
    public bool IsHealthy { get => _isHealthy; set => SetProperty(ref _isHealthy, value); }

    // 已排程修复：磁盘仍不健康，但不需要再显示修复按钮，结果文字用中性色
    private bool _repairScheduled;
    public bool RepairScheduled { get => _repairScheduled; set => SetProperty(ref _repairScheduled, value); }

    private bool _showRepairButton;
    public bool ShowRepairButton { get => _showRepairButton; set => SetProperty(ref _showRepairButton, value); }

    public RelayCommand ScheduleRepairCommand { get; }

    private readonly CancellationTokenSource _cts = new();

    public DiskCheckViewModel()
    {
        ScheduleRepairCommand = new RelayCommand(async _ => await ScheduleRepairAsync());
        _ = RunAsync();
    }

    /// <summary>窗口关闭时取消正在进行的检查（先终止并等待 chkdsk，再释放句柄）。</summary>
    public void Cancel() => _cts.Cancel();

    private async Task RunAsync()
    {
        try
        {
            var result = await DiskCheckRunner.RunScanAsync(_cts.Token);
            IsHealthy = result.Status == SystemCheckStatus.Healthy;
            // 只有“明确发现文件系统错误”才引导排程修复；执行失败/取消不得显示修复按钮，
            // 避免把“没查完”误当成“查出了问题”。
            ShowRepairButton = result.Status == SystemCheckStatus.ErrorsFound;
            ResultText = result.Status switch
            {
                SystemCheckStatus.Healthy => "✔ " + result.Message,
                SystemCheckStatus.ErrorsFound => "⚠ " + result.Message,
                SystemCheckStatus.Canceled => "⏸ " + result.Message,
                _ => "✖ " + result.Message,
            };
        }
        catch (Exception ex)
        {
            ResultText = $"磁盘检查未能完成：{ex.Message}";
        }
        finally
        {
            IsRunning = false;
            StatusText = "";
        }
    }

    private async Task ScheduleRepairAsync()
    {
        if (IsRunning) return;
        IsRunning = true;
        StatusText = "正在安排修复…";
        try
        {
            var result = await DiskCheckRunner.ScheduleRepairAsync();
            if (result.Succeeded)
            {
                ShowRepairButton = false;
                RepairScheduled = true;
                ResultText = "✔ " + result.Message;
            }
            else
            {
                MessageBox.Show(result.Message, "磁盘检查", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        finally
        {
            IsRunning = false;
            StatusText = "";
        }
    }
}
