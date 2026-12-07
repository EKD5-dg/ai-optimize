using System.Reflection;
using System.Windows;
using AiOptimize.Services;

namespace AiOptimize.Views;

public partial class HelpWindow : Window
{
    private CancellationTokenSource? _checkCts;
    private bool _isClosed;

    public HelpWindow()
    {
        InitializeComponent();
        var version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0";
        VersionTextBlock.Text = $"当前版本 v{version}";
        Closed += (_, _) =>
        {
            _isClosed = true;
            try { _checkCts?.Cancel(); }
            catch (ObjectDisposedException) { }
        };
    }

    /// <summary>手动检查更新：明确区分有更新、无更新、失败和用户取消。</summary>
    private async void OnCheckUpdateClick(object sender, RoutedEventArgs e)
    {
        if (_checkCts is not null || _isClosed) return;

        using var checkCts = new CancellationTokenSource();
        _checkCts = checkCts;
        CheckUpdateButton.IsEnabled = false;
        CheckUpdateButton.Content = "检查中…";
        CancelCheckUpdateButton.Visibility = Visibility.Visible;
        CancelCheckUpdateButton.IsEnabled = true;
        try
        {
            var currentVersion = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(1, 0, 0);
            var result = await UpdateService.CheckLatestDetailedAsync(currentVersion, checkCts.Token);

            // 关闭窗口会取消请求；无论 await 何时返回，都不能再弹出迟到 UI。
            if (_isClosed) return;
            switch (result.Status)
            {
                case UpdateCheckStatus.Available when result.Update is not null:
                    new UpdateWindow(result.Update) { Owner = this }.ShowDialog();
                    break;
                case UpdateCheckStatus.NoUpdate:
                    MessageBox.Show(this, $"当前已是最新版本（v{currentVersion.ToString(3)}）。", "软件更新",
                        MessageBoxButton.OK, MessageBoxImage.Information);
                    break;
                case UpdateCheckStatus.Canceled:
                    MessageBox.Show(this, "已取消检查更新。", "软件更新",
                        MessageBoxButton.OK, MessageBoxImage.Information);
                    break;
                default:
                    MessageBox.Show(this, $"检查更新失败：{result.ErrorMessage ?? "未知错误"}", "软件更新",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    break;
            }
        }
        catch (OperationCanceledException)
        {
            if (!_isClosed)
                MessageBox.Show(this, "已取消检查更新。", "软件更新",
                    MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            if (!_isClosed)
                MessageBox.Show(this, $"检查更新失败：{ex.Message}", "软件更新",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            if (ReferenceEquals(_checkCts, checkCts))
                _checkCts = null;
            if (!_isClosed)
            {
                CheckUpdateButton.IsEnabled = true;
                CheckUpdateButton.Content = "检查更新";
                CancelCheckUpdateButton.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void OnCancelCheckUpdateClick(object sender, RoutedEventArgs e)
    {
        CancelCheckUpdateButton.IsEnabled = false;
        try { _checkCts?.Cancel(); }
        catch (ObjectDisposedException) { }
    }
}
