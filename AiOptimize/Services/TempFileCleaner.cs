using System.IO;
using System.Runtime.InteropServices;
using AiOptimize.Models;
using AiOptimize.Native;

namespace AiOptimize.Services;

/// <summary>临时文件清理：用户临时目录、Windows\Temp、回收站。</summary>
public sealed class TempFileCleaner
{
    private static readonly string UserTempDir = Path.GetTempPath();
    private static readonly string WindowsTempDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp");

    private static readonly string[] TargetDirectories = { UserTempDir, WindowsTempDir };

    private readonly IReadOnlyList<string> _targetDirectories;
    private readonly Func<string, bool> _isSafeTemporaryDirectory;
    private readonly Func<long> _getRecycleBinSize;
    private readonly Func<int> _emptyRecycleBin;

    public TempFileCleaner() : this(TargetDirectories) { }

    internal TempFileCleaner(IEnumerable<string> targetDirectories,
        Func<string, bool>? isSafeTemporaryDirectory = null,
        Func<long>? getRecycleBinSize = null,
        Func<int>? emptyRecycleBin = null)
    {
        _targetDirectories = targetDirectories.ToArray();
        _isSafeTemporaryDirectory = isSafeTemporaryDirectory ?? (directory => IsSafeTemporaryDirectory(directory));
        _getRecycleBinSize = getRecycleBinSize ?? GetRecycleBinSize;
        _emptyRecycleBin = emptyRecycleBin ?? (() => NativeMethods.SHEmptyRecycleBin(IntPtr.Zero, null,
            NativeMethods.SHERB_NOCONFIRMATION | NativeMethods.SHERB_NOPROGRESSUI | NativeMethods.SHERB_NOSOUND));
    }

    /// <summary>清理目标目录（供守卫测试校验，防止清理范围被误改）。</summary>
    internal static IReadOnlyList<string> GetCleanupTargets() => TargetDirectories;

    public Task<IReadOnlyList<ScanItem>> ScanDetailsAsync(CancellationToken cancellationToken = default)
        => Task.Run<IReadOnlyList<ScanItem>>(() =>
        {
            var items = new List<ScanItem>();
            for (int i = 0; i < _targetDirectories.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string directory = _targetDirectories[i];
                string name = i switch
                {
                    0 => "用户临时文件",
                    1 => "系统临时文件",
                    _ => $"临时目录 {i + 1}",
                };
                long size = _isSafeTemporaryDirectory(directory)
                    ? FileCleanupHelper.GetDirectorySize(directory, cancellationToken)
                    : 0;
                items.Add(new(name, size));
            }

            cancellationToken.ThrowIfCancellationRequested();
            items.Add(new("回收站", _getRecycleBinSize()));
            return items;
        }, cancellationToken);

    public Task<CleanResult> CleanAsync(CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        var result = new CleanResult();
        foreach (var dir in _targetDirectories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_isSafeTemporaryDirectory(dir))
            {
                result.Notes.Add($"临时目录指向受保护位置或包含重解析点，已跳过：{dir}");
                continue;
            }
            FileCleanupHelper.DeleteDirectoryContents(dir, result, cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();
        long recycleSize = _getRecycleBinSize();
        int hr = _emptyRecycleBin();
        if (hr == 0 && recycleSize > 0)
        {
            result.BytesFreed += recycleSize;
            result.Notes.Add("回收站已清空");
        }
        else if (hr != 0 && recycleSize > 0)
        {
            result.Notes.Add("回收站清空失败，可手动清空");
        }
        return result;
    }, cancellationToken);

    /// <summary>
    /// TEMP/TMP 可被环境变量重定向。默认临时目录及其子目录、Windows\Temp 明确允许；
    /// 其他自定义目录只要与用户/系统目录存在包含关系就拒绝，避免把桌面、文档或系统目录当缓存清空。
    /// </summary>
    internal static bool IsSafeTemporaryDirectory(string? path,
        IEnumerable<string>? safeAnchors = null, IEnumerable<string>? protectedDirectories = null)
    {
        if (!FileCleanupHelper.IsSafeCleanupRoot(path)) return false;
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path!));

        foreach (string anchor in safeAnchors ?? GetDefaultSafeAnchors())
        {
            if (!string.IsNullOrWhiteSpace(anchor) && FileCleanupHelper.IsSameOrDescendant(anchor, full))
                return true;
        }

        foreach (string protectedDirectory in protectedDirectories ?? GetDefaultProtectedDirectories())
        {
            if (string.IsNullOrWhiteSpace(protectedDirectory)) continue;
            string protectedFull;
            try { protectedFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(protectedDirectory)); }
            catch { continue; }

            // 落在受保护目录内部，或把受保护目录的父目录当作 TEMP，都不安全。
            if (FileCleanupHelper.IsSameOrDescendant(protectedFull, full)
                || FileCleanupHelper.IsSameOrDescendant(full, protectedFull))
                return false;
        }
        return true;
    }

    public static long GetRecycleBinSize()
    {
        var info = new NativeMethods.SHQUERYRBINFO
        {
            cbSize = Marshal.SizeOf<NativeMethods.SHQUERYRBINFO>(),
        };
        return NativeMethods.SHQueryRecycleBin(null, ref info) == 0 ? info.i64Size : 0;
    }

    private static IEnumerable<string> GetDefaultSafeAnchors()
    {
        yield return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Temp");
        yield return WindowsTempDir;
    }

    private static IEnumerable<string> GetDefaultProtectedDirectories()
    {
        var folders = new[]
        {
            Environment.SpecialFolder.UserProfile,
            Environment.SpecialFolder.Desktop,
            Environment.SpecialFolder.MyDocuments,
            Environment.SpecialFolder.MyPictures,
            Environment.SpecialFolder.MyVideos,
            Environment.SpecialFolder.MyMusic,
            Environment.SpecialFolder.ApplicationData,
            Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolder.CommonApplicationData,
            Environment.SpecialFolder.Windows,
            Environment.SpecialFolder.System,
            Environment.SpecialFolder.ProgramFiles,
            Environment.SpecialFolder.ProgramFilesX86,
        };
        foreach (var folder in folders)
            yield return Environment.GetFolderPath(folder);
        yield return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }
}
