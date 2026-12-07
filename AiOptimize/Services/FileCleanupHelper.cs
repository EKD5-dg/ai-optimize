using System.IO;
using AiOptimize.Models;

namespace AiOptimize.Services;

/// <summary>文件扫描与逐文件容错删除的基础库，所有清理服务共用。</summary>
public static class FileCleanupHelper
{
    private const string EnumerationIncompleteNote = "目录未能完整枚举；已处理可访问的内容，结果可能不完整";

    public static long GetDirectorySize(string path, CancellationToken cancellationToken = default)
    {
        if (!IsSafeCleanupRoot(path)) return 0;
        long size = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(path, "*", RecursiveOptions()))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!IsSafePathWithinRoot(path, file)) continue;
                try { size += new FileInfo(file).Length; } catch { }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            // 保留已枚举部分的统计；目录遍历失败不能让整个扫描任务无结果。
        }
        return size;
    }

    public static long GetFilesSize(string directory, string pattern, CancellationToken cancellationToken = default)
    {
        if (!IsSafeCleanupRoot(directory)) return 0;
        long size = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(directory, pattern))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!IsSafePathWithinRoot(directory, file)) continue;
                try { size += new FileInfo(file).Length; } catch { }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { }
        return size;
    }

    /// <summary>删除目录下全部内容（保留目录本身），逐文件容错并响应取消。</summary>
    public static void DeleteDirectoryContents(string path, CleanResult result,
        CancellationToken cancellationToken = default)
    {
        if (!IsSafeCleanupRoot(path))
        {
            AddNoteOnce(result, "清理路径不存在、不是安全子目录或包含重解析点，已跳过");
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            DeleteEnumeratedFiles(path, Directory.EnumerateFiles(path, "*", RecursiveOptions()),
                result, cancellationToken);
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            AddEnumerationIncompleteNote(result);
        }

        DeleteEmptyDirectories(path, result, cancellationToken);
    }

    /// <summary>
    /// 清理根目录防线：拒绝空路径、相对路径、盘符根目录，以及根路径任一组件为重解析点的情况。
    /// 本工具以管理员权限递归删除，路径异常时宁可不删。
    /// </summary>
    internal static bool IsSafeCleanupRoot(string? path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return false;
            string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            string? root = Path.GetPathRoot(full);
            if (root == null) return false;

            // 拒绝盘符根目录（如 C:\）与 UNC 共享根。
            if (string.Equals(full, Path.TrimEndingDirectorySeparator(root),
                    StringComparison.OrdinalIgnoreCase))
                return false;
            return Directory.Exists(full) && !HasReparsePointInPath(full);
        }
        catch
        {
            return false;
        }
    }

    public static void DeleteFiles(string directory, string pattern, CleanResult result,
        CancellationToken cancellationToken = default)
    {
        if (!IsSafeCleanupRoot(directory))
        {
            AddNoteOnce(result, "清理路径不存在、不是安全子目录或包含重解析点，已跳过");
            return;
        }

        try
        {
            DeleteEnumeratedFiles(directory, Directory.EnumerateFiles(directory, pattern),
                result, cancellationToken);
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            AddEnumerationIncompleteNote(result);
        }
    }

    /// <summary>
    /// 消费可延迟枚举的文件序列。枚举中途失败时保留已完成的删除结果并明确标记部分完成，
    /// 不让“已删除若干文件后抛出遍历异常”被误报成全部未执行。
    /// </summary>
    internal static void DeleteEnumeratedFiles(string root, IEnumerable<string> files,
        CleanResult result, CancellationToken cancellationToken = default)
    {
        IEnumerator<string>? enumerator = null;
        try
        {
            enumerator = files.GetEnumerator();
        }
        catch
        {
            AddEnumerationIncompleteNote(result);
            return;
        }

        using (enumerator)
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string file;
                try
                {
                    if (!enumerator.MoveNext()) break;
                    file = enumerator.Current;
                }
                catch (OperationCanceledException) { throw; }
                catch
                {
                    AddEnumerationIncompleteNote(result);
                    break;
                }

                TryDeleteFile(root, file, result, cancellationToken);
            }
        }
    }

    internal static bool IsSameOrDescendant(string parent, string candidate)
    {
        try
        {
            string normalizedParent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent));
            string normalizedCandidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
            if (string.Equals(normalizedParent, normalizedCandidate, StringComparison.OrdinalIgnoreCase))
                return true;

            string prefix = Path.EndsInDirectorySeparator(normalizedParent)
                ? normalizedParent
                : normalizedParent + Path.DirectorySeparatorChar;
            return normalizedCandidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static void TryDeleteFile(string root, string file, CleanResult result,
        CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            // 每次实际删除前重新检查完整路径，防止清理根或中间目录已变成 junction/符号链接。
            if (!IsSafePathWithinRoot(root, file))
            {
                result.FilesSkipped++;
                AddNoteOnce(result, "检测到重解析点或越界路径，相关文件已跳过");
                return;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var info = new FileInfo(file);
            long length = info.Length;
            info.Attributes = FileAttributes.Normal;
            info.Delete();
            info.Refresh();
            if (info.Exists)
            {
                result.FilesSkipped++;
                return;
            }

            result.BytesFreed += length;
            result.FilesDeleted++;
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            result.FilesSkipped++;
        }
    }

    private static void DeleteEmptyDirectories(string root, CleanResult result,
        CancellationToken cancellationToken)
    {
        var directories = new List<string>();
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(root, "*", RecursiveOptions()))
            {
                cancellationToken.ThrowIfCancellationRequested();
                directories.Add(dir);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            AddEnumerationIncompleteNote(result);
        }

        foreach (var dir in directories.OrderByDescending(d => d.Length))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsSafePathWithinRoot(root, dir))
            {
                AddNoteOnce(result, "检测到重解析点或越界路径，相关目录已跳过");
                continue;
            }
            try { Directory.Delete(dir, false); } catch { }
        }
    }

    private static bool IsSafePathWithinRoot(string root, string path)
    {
        try
        {
            if (!IsSameOrDescendant(root, path)) return false;
            string fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            string? volumeRoot = Path.GetPathRoot(fullRoot);
            if (volumeRoot == null || string.Equals(fullRoot,
                    Path.TrimEndingDirectorySeparator(volumeRoot), StringComparison.OrdinalIgnoreCase))
                return false;
            return Directory.Exists(fullRoot) && !HasReparsePointInPath(Path.GetFullPath(path));
        }
        catch
        {
            return false;
        }
    }

    private static bool HasReparsePointInPath(string fullPath)
    {
        string? root = Path.GetPathRoot(fullPath);
        if (root == null || HasReparsePointAttribute(root)) return true;

        string current = root;
        string relative = fullPath.Substring(root.Length);
        foreach (string segment in relative.Split(
                     new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if (HasReparsePointAttribute(current)) return true;
        }
        return false;
    }

    private static bool HasReparsePointAttribute(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch { return true; }
    }

    private static EnumerationOptions RecursiveOptions() => new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = false,
        AttributesToSkip = FileAttributes.ReparsePoint,
    };

    private static void AddEnumerationIncompleteNote(CleanResult result)
        => AddNoteOnce(result, EnumerationIncompleteNote);

    private static void AddNoteOnce(CleanResult result, string note)
    {
        if (!result.Notes.Contains(note)) result.Notes.Add(note);
    }
}
