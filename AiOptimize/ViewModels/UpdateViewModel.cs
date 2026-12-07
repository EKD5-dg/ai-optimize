using System.Diagnostics;
using System.IO;
using AiOptimize.Services;

namespace AiOptimize.ViewModels;

/// <summary>
/// 更新弹窗 ViewModel：每次下载使用独立取消源，下载后与安装前均校验 SHA-256。
/// </summary>
public sealed class UpdateViewModel : ViewModelBase
{
    private string _newVersionText = "";
    public string NewVersionText { get => _newVersionText; set => SetProperty(ref _newVersionText, value); }

    private string _releaseNotes = "";
    public string ReleaseNotes { get => _releaseNotes; set => SetProperty(ref _releaseNotes, value); }

    private string _statusText = "";
    public string StatusText { get => _statusText; set => SetProperty(ref _statusText, value); }

    private bool _isAvailable = true;
    public bool IsAvailable { get => _isAvailable; set => SetProperty(ref _isAvailable, value); }

    private bool _isDownloading;
    public bool IsDownloading { get => _isDownloading; set => SetProperty(ref _isDownloading, value); }

    private bool _isDownloaded;
    public bool IsDownloaded { get => _isDownloaded; set => SetProperty(ref _isDownloaded, value); }

    private bool _isInstalling;
    public bool IsInstalling { get => _isInstalling; set => SetProperty(ref _isInstalling, value); }

    private int _progressPercent;
    public int ProgressPercent { get => _progressPercent; set => SetProperty(ref _progressPercent, value); }

    private readonly UpdateInfo _update;
    private readonly IUpdateClient _updateClient;
    private readonly Action<string> _installerLauncher;
    private readonly CancellationTokenSource _closeCts = new();
    private CancellationTokenSource? _downloadCts;
    private string? _downloadedPath;
    private bool _isClosed;

    public UpdateViewModel(UpdateInfo update)
        : this(update, UpdateService.Client, LaunchInstaller)
    {
    }

    internal UpdateViewModel(UpdateInfo update, IUpdateClient updateClient, Action<string> installerLauncher)
    {
        _update = update;
        _updateClient = updateClient;
        _installerLauncher = installerLauncher;
        NewVersionText = $"发现新版本 v{update.LatestVersion}";
        ReleaseNotes = string.IsNullOrWhiteSpace(update.ReleaseNotes)
            ? "本次更新说明请查看发布页面。"
            : update.ReleaseNotes;
    }

    public void CancelDownload()
    {
        try { _downloadCts?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    /// <summary>窗口关闭时取消下载和安装前校验，禁止关闭后再启动安装程序。</summary>
    public void CancelPendingOperations()
    {
        _isClosed = true;
        try { _closeCts.Cancel(); }
        catch (ObjectDisposedException) { }
        CancelDownload();
    }

    /// <summary>下载安装包；取消完成后可用全新的取消源重试。</summary>
    public async Task StartDownloadAsync()
    {
        if (_isClosed || IsDownloading || IsInstalling) return;

        IsAvailable = false;
        IsDownloaded = false;
        IsDownloading = true;
        ProgressPercent = 0;
        StatusText = "正在下载安装包…";

        using var downloadCts = new CancellationTokenSource();
        _downloadCts = downloadCts;
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
            downloadCts.Token, _closeCts.Token);
        var progress = new Progress<int>(p =>
        {
            if (_isClosed || !ReferenceEquals(_downloadCts, downloadCts)
                || downloadCts.IsCancellationRequested) return;
            ProgressPercent = p;
            StatusText = $"正在下载安装包… {p}%";
        });

        try
        {
            var path = await _updateClient.DownloadInstallerAsync(_update, progress, linkedCts.Token);
            if (_isClosed)
            {
                TryDeleteFile(path);
                return;
            }

            _downloadedPath = path;
            IsDownloaded = true;
            StatusText = "下载及 SHA-256 校验完成，点击「立即安装」开始升级。";
        }
        catch (OperationCanceledException)
        {
            if (!_isClosed)
            {
                IsAvailable = true;
                StatusText = "已取消下载，可以点「下载更新」重试。";
            }
        }
        catch (Exception ex)
        {
            if (!_isClosed)
            {
                IsAvailable = true;
                StatusText = $"下载或校验失败：{ex.Message}，可以点「下载更新」重试。";
            }
        }
        finally
        {
            if (ReferenceEquals(_downloadCts, downloadCts))
                _downloadCts = null;
            if (!_isClosed) IsDownloading = false;
        }
    }

    /// <summary>
    /// 启动安装前重新读取并校验文件，防止下载完成后被本地替换。
    /// 只有校验通过且安装程序成功启动才返回 true。
    /// </summary>
    public async Task<bool> InstallNowAsync()
    {
        var path = _downloadedPath;
        if (_isClosed || IsInstalling || !IsDownloaded || path is null) return false;

        IsInstalling = true;
        IsDownloaded = false;
        StatusText = "正在重新校验安装包…";
        try
        {
            try
            {
                await _updateClient.VerifyInstallerAsync(_update, path, _closeCts.Token);
            }
            catch (OperationCanceledException) when (_closeCts.IsCancellationRequested)
            {
                return false;
            }
            catch (Exception ex)
            {
                // 校验失败或文件丢失都按不可信处理，删除文件并回到下载入口。
                TryDeleteFile(path);
                _downloadedPath = null;
                if (!_isClosed)
                {
                    IsAvailable = true;
                    StatusText = $"安装前校验失败：{ex.Message} 已删除安装包，请重新下载。";
                }
                return false;
            }

            if (_isClosed) return false;
            try
            {
                _installerLauncher(path);
                StatusText = "安装包校验通过，正在启动安装程序…";
                return true;
            }
            catch (Exception ex)
            {
                if (!_isClosed)
                {
                    IsDownloaded = true; // 文件仍有效，可重试启动，不必重新下载
                    StatusText = $"安装程序启动失败：{ex.Message}";
                }
                return false;
            }
        }
        finally
        {
            if (!_isClosed) IsInstalling = false;
        }
    }

    private static void LaunchInstaller(string path)
    {
        // 只允许启动暂存目录内的 .exe（路径由 UpdateClient 内部生成，不接受外部输入）
        if (!path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("安装包路径无效，已拒绝启动。");
        Process.Start(new ProcessStartInfo(path)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(path) ?? Environment.CurrentDirectory,
        });
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // 删除失败也绝不启动未通过校验的文件。
        }
    }
}
