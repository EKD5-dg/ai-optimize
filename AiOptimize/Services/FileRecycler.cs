using System.IO;
using AiOptimize.Native;

namespace AiOptimize.Services;

/// <summary>
/// 把文件移入回收站（可恢复）。FOF_ALLOWUNDO 并不保证一定进回收站：
/// 卷不支持回收站、文件超过回收站配额等情况会静默永久删除，因此这里先做前置校验，
/// 无法保证可恢复时直接失败，让调用方另行征求“永久删除”确认，而不是静默删掉。
/// </summary>
public static class FileRecycler
{
    /// <summary>默认回收站容量约为卷的 5%；文件超过该规模时不承诺可恢复。</summary>
    private const double RecycleBinQuotaRatio = 0.05;

    public static void MoveToRecycleBin(string path)
    {
        EnsureRecycleCapable(path);

        var op = new NativeMethods.SHFILEOPSTRUCT
        {
            wFunc = NativeMethods.FO_DELETE,
            pFrom = path + "\0", // 需要双空字符结尾（封送时自动补一个）
            fFlags = (ushort)(NativeMethods.FOF_ALLOWUNDO | NativeMethods.FOF_NOCONFIRMATION | NativeMethods.FOF_SILENT),
        };
        int result = NativeMethods.SHFileOperation(ref op);
        if (result != 0 || op.fAnyOperationsAborted)
            throw new InvalidOperationException($"文件未能移入回收站（代码 {result}）");

        // 事后复核：文件仍在（部分删除失败）也按失败处理，避免界面虚报“已删除”。
        if (File.Exists(path))
            throw new InvalidOperationException("文件未被移除，可能正被其他程序占用");
    }

    internal static void EnsureRecycleCapable(string path)
    {
        string? root = Path.GetPathRoot(Path.GetFullPath(path));
        if (string.IsNullOrEmpty(root))
            throw new InvalidOperationException("无法确定文件所在磁盘，未执行回收");

        DriveInfo drive;
        try { drive = new DriveInfo(root); }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"无法访问磁盘 {root}，未执行回收：{ex.Message}");
        }

        // 网络盘、U 盘等通常没有回收站，FOF_ALLOWUNDO 会被忽略并直接永久删除。
        if (drive.DriveType != DriveType.Fixed)
            throw new InvalidOperationException($"{root} 属于 {DescribeDriveType(drive.DriveType)}，不支持回收站；如需删除请手动操作并做好备份");

        long fileBytes;
        try { fileBytes = new FileInfo(path).Length; }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"无法读取文件大小，未执行回收：{ex.Message}");
        }

        long quotaEstimate = (long)(drive.TotalSize * RecycleBinQuotaRatio);
        if (quotaEstimate > 0 && fileBytes > quotaEstimate)
            throw new InvalidOperationException(
                $"文件（{Utils.ByteFormatter.Format(fileBytes)}）超过 {root} 回收站的常见容量上限，移入回收站可能被系统直接永久删除；请先自行备份或分批清理");
    }

    private static string DescribeDriveType(DriveType type) => type switch
    {
        DriveType.Removable => "可移动磁盘",
        DriveType.Network => "网络位置",
        DriveType.CDRom => "光驱",
        DriveType.Ram => "内存盘",
        _ => "非固定磁盘",
    };
}
