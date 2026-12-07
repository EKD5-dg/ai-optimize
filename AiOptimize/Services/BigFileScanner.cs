using System.IO;
using AiOptimize.Models;

namespace AiOptimize.Services;

/// <summary>大文件扫描结果；FailedRoots 非空表示结果不完整，不能当成“没有大文件”。</summary>
public sealed record BigFileScanResult(
    IReadOnlyList<BigFile> Files,
    IReadOnlyList<string> FailedRoots,
    bool Canceled);

/// <summary>大文件扫描：个人常用目录 + 非系统数据盘，找出最占空间的文件。</summary>
public static class BigFileScanner
{
    public const long DefaultMinBytes = 100L * 1024 * 1024; // 100 MB
    public const int DefaultTop = 50;

    /// <summary>扫描根目录：桌面/文档/下载/视频/图片/音乐 + C 盘以外的固定数据盘。互相包含的根只保留最上层，避免同一目录被重复扫描。</summary>
    public static IReadOnlyList<string> GetScanRoots()
    {
        var roots = new List<string>();

        void AddNormalized(string? path)
        {
            if (string.IsNullOrEmpty(path) || !Directory.Exists(path)) return;
            string normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            // 新根被已有根覆盖 → 跳过；新根覆盖已有根 → 用新根替换旧根，保证每个目录只扫一次。
            if (roots.Any(r => FileCleanupHelper.IsSameOrDescendant(r, normalized))) return;
            roots.RemoveAll(r => FileCleanupHelper.IsSameOrDescendant(normalized, r));
            roots.Add(normalized);
        }

        AddNormalized(Environment.GetFolderPath(Environment.SpecialFolder.Desktop));
        AddNormalized(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
        AddNormalized(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"));
        AddNormalized(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos));
        AddNormalized(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures));
        AddNormalized(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic));

        string systemRoot = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows)) ?? "C:\\";
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType == DriveType.Fixed && drive.IsReady &&
                    !string.Equals(drive.Name, systemRoot, StringComparison.OrdinalIgnoreCase))
                {
                    // 数据盘整盘会覆盖盘内的个人目录（如重定向到 D:\Docs 的文档）
                    AddNormalized(drive.RootDirectory.FullName);
                }
            }
            catch { }
        }
        return roots;
    }

    public static Task<BigFileScanResult> ScanAsync(long minBytes = DefaultMinBytes, int top = DefaultTop,
        CancellationToken cancellationToken = default) => Task.Run<BigFileScanResult>(() =>
    {
        var found = new List<BigFile>();
        var failedRoots = new List<string>();
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System,
        };

        foreach (var root in GetScanRoots())
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                foreach (var file in Directory.EnumerateFiles(root, "*", options))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        if (file.Contains("$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase)) continue;
                        long length = new FileInfo(file).Length;
                        if (length >= minBytes) found.Add(new BigFile(file, length));
                    }
                    catch (OperationCanceledException) { throw; }
                    catch { /* 单个文件不可读不影响其余文件 */ }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                // 整个根枚举失败必须记录：否则“全部失败”也会显示成“没有找到大文件”。
                failedRoots.Add(root);
            }
        }

        return new BigFileScanResult(SelectTop(found, minBytes, top), failedRoots, false);
    }, cancellationToken);

    /// <summary>过滤低于阈值的文件，按大小降序取前 top 个。</summary>
    public static List<BigFile> SelectTop(IEnumerable<BigFile> files, long minBytes, int top)
        => files.Where(f => f.Bytes >= minBytes)
            .OrderByDescending(f => f.Bytes)
            .Take(top)
            .ToList();
}
