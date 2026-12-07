using System.Windows;
using AiOptimize.Services;
using AiOptimize.ViewModels;

namespace AiOptimize.Views;

public partial class UpdateWindow : Window
{
    private readonly UpdateViewModel _viewModel;

    public UpdateWindow(UpdateInfo update)
    {
        InitializeComponent();
        _viewModel = new UpdateViewModel(update);
        DataContext = _viewModel;
        Closed += (_, _) => _viewModel.CancelPendingOperations();
    }

    private void OnDownloadClick(object sender, RoutedEventArgs e) => _ = _viewModel.StartDownloadAsync();

    private async void OnInstallClick(object sender, RoutedEventArgs e)
    {
        // 只有安装前复核通过且进程确实启动后才退出，失败时保留窗口供重试。
        if (await _viewModel.InstallNowAsync())
            Application.Current.Shutdown();
    }

    private void OnLaterClick(object sender, RoutedEventArgs e) => Close();

    private void OnCancelClick(object sender, RoutedEventArgs e) => _viewModel.CancelDownload();
}
