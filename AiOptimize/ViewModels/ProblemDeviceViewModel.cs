using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using AiOptimize.Models;
using AiOptimize.Services;

namespace AiOptimize.ViewModels;

public sealed class ProblemDeviceViewModel : ViewModelBase
{
    public ObservableCollection<ProblemDeviceItemViewModel> Items { get; } = new();

    private string _statusText = "正在扫描设备…";
    public string StatusText { get => _statusText; set => SetProperty(ref _statusText, value); }

    private bool _isScanning = true;
    public bool IsScanning { get => _isScanning; set => SetProperty(ref _isScanning, value); }

    public ProblemDeviceViewModel()
    {
        _ = LoadAsync();
    }

    private async Task LoadAsync()
    {
        try
        {
            // Scan() 失败会抛异常：必须显示“扫描失败”，不能把读取失败当成“所有硬件正常”。
            var devices = await Task.Run(() => ProblemDeviceScanner.Scan());
            foreach (var d in devices) Items.Add(new ProblemDeviceItemViewModel(d));
            StatusText = Items.Count == 0
                ? "✅ 未发现异常设备"
                : $"发现 {Items.Count} 个设备可能需要关注";
        }
        catch (Exception ex)
        {
            StatusText = $"扫描失败：{ex.Message}（未能确认设备状态，不代表硬件正常）";
        }
        finally
        {
            IsScanning = false;
        }
    }
}

public sealed class ProblemDeviceItemViewModel : ViewModelBase
{
    private readonly ProblemDevice _device;

    public ProblemDeviceItemViewModel(ProblemDevice device)
    {
        _device = device;
        OpenDeviceManagerCommand = new RelayCommand(_ => OpenInDeviceManager());
        UpdateDriverCommand = new RelayCommand(_ => RescanDevices(), _ => !IsRescanning);
    }

    public string Name => _device.Name;
    public string ProblemDescription => _device.ProblemDescription;
    public string Status => _device.Status;
    public RelayCommand OpenDeviceManagerCommand { get; }
    public RelayCommand UpdateDriverCommand { get; }

    private bool _isRescanning;
    public bool IsRescanning
    {
        get => _isRescanning;
        private set
        {
            if (SetProperty(ref _isRescanning, value)) UpdateDriverCommand.RaiseCanExecuteChanged();
        }
    }

    private void OpenInDeviceManager()
    {
        try
        {
            // 打开设备管理器：.msc 需经 mmc.exe，全部走 System32 绝对路径 + ArgumentList
            var startInfo = new ProcessStartInfo(SystemToolPaths.GetToolPath("mmc.exe"))
            {
                WorkingDirectory = SystemToolPaths.System32Directory,
                UseShellExecute = false,
            };
            startInfo.ArgumentList.Add(SystemToolPaths.GetToolPath("devmgmt.msc"));
            Process.Start(startInfo)?.Dispose();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"打开设备管理器失败：{ex.Message}", "错误",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void RescanDevices()
    {
        if (IsRescanning) return;
        IsRescanning = true;
        try
        {
            var result = await ProblemDeviceScanner.RescanDevicesAsync();
            MessageBox.Show(result.Message, "硬件改动扫描",
                MessageBoxButton.OK, result.Succeeded ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        finally
        {
            IsRescanning = false;
        }
    }
}
