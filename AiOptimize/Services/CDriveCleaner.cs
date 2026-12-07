using System.Diagnostics;
using System.IO;
using AiOptimize.Models;
using AiOptimize.Utils;

namespace AiOptimize.Services;

/// <summary>
/// C 盘专项清理：传递优化缓存、崩溃转储等纯缓存默认勾选；
/// 关闭休眠、删除 Windows.old、DISM 组件清理属于系统级大空间项，必须用户手动勾选。
/// 刻意不清理 Minidump/MEMORY.DMP，保留蓝屏分析所需的现场证据。
/// </summary>
public sealed class CDriveCleaner
{
    internal const string IdDeliveryCache = "delivery_cache";
    internal const string IdCrashDumps = "crash_dumps";
    internal const string IdKernelDumps = "kernel_dumps";
    internal const string IdHibernation = "hibernation";
    internal const string IdWindowsOld = "windows_old";
    internal const string IdDismComponents = "dism_components";

    internal delegate Task<(bool Ok, int ExitCode)> CommandRunner(
        string fileName, IReadOnlyList<string> arguments, CancellationToken cancellationToken);

    /// <summary>默认勾选的纯缓存分类（供测试校验默认值不会被误改成危险项）。</summary>
    internal static readonly IReadOnlyList<string> DefaultCheckedCategoryIds =
        new[] { IdDeliveryCache, IdCrashDumps, IdKernelDumps };

    /// <summary>有系统级影响的分类，绝不允许加入默认勾选。</summary>
    internal static readonly IReadOnlyList<string> SystemLevelCategoryIds =
        new[] { IdHibernation, IdWindowsOld, IdDismComponents };

    private static string WindowsDir => Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    private static string LocalAppData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    private static string SystemDriveRoot => Path.GetPathRoot(WindowsDir) ?? @"C:\";

    private static string DeliveryOptimizationCache =>
        Path.Combine(WindowsDir, @"ServiceProfiles\NetworkService\AppData\Local\Microsoft\Windows\DeliveryOptimization\Cache");
    private static string CrashDumpsDir => Path.Combine(LocalAppData, "CrashDumps");
    private static string LiveKernelReportsDir => Path.Combine(WindowsDir, "LiveKernelReports");
    private static string WindowsOldDir => Path.Combine(SystemDriveRoot, "Windows.old");
    private static string HiberfilFile => Path.Combine(SystemDriveRoot, "hiberfil.sys");

    private readonly string _windowsOldDir;
    private readonly CommandRunner _runCommandAsync;

    public CDriveCleaner() : this(RunCommandAsync, WindowsOldDir) { }

    internal CDriveCleaner(CommandRunner runCommandAsync, string windowsOldDir)
    {
        _runCommandAsync = runCommandAsync;
        _windowsOldDir = windowsOldDir;
    }

    /// <summary>目录型清理目标（供守卫测试校验，防止清理范围被误改）。</summary>
    internal static IReadOnlyList<string> GetCleanupTargets() => new[]
    {
        DeliveryOptimizationCache,
        CrashDumpsDir,
        LiveKernelReportsDir,
        WindowsOldDir,
    };

    public Task<IReadOnlyList<CleanupCategory>> ScanAsync(CancellationToken cancellationToken = default)
        => Task.Run<IReadOnlyList<CleanupCategory>>(() =>
        {
            var list = new List<CleanupCategory>
            {
                new(IdDeliveryCache, "传递优化缓存",
                    "Windows 更新分发时留下的缓存文件，删除后会自动重新生成",
                    FileCleanupHelper.GetDirectorySize(DeliveryOptimizationCache, cancellationToken), true),
                new(IdCrashDumps, "程序崩溃转储",
                    "程序出错时生成的调试报告，不影响正常使用",
                    FileCleanupHelper.GetDirectorySize(CrashDumpsDir, cancellationToken), true),
                new(IdKernelDumps, "内核实时转储",
                    "系统组件异常时留下的报告文件，可安全删除（不含蓝屏转储）",
                    FileCleanupHelper.GetDirectorySize(LiveKernelReportsDir, cancellationToken), true),
            };

            cancellationToken.ThrowIfCancellationRequested();
            long? hiberfil = TryGetFileSize(HiberfilFile);
            if (hiberfil is not null)
                list.Add(new CleanupCategory(IdHibernation, "关闭休眠功能（释放休眠文件）",
                    $"休眠文件约占用 {ByteFormatter.Format(hiberfil.Value)}；关闭后将无法使用休眠和快速启动，可随时用 powercfg /h on 恢复",
                    hiberfil.Value, false));

            if (Directory.Exists(_windowsOldDir))
            {
                // 同一次遍历同时用于描述与统计，避免大目录重复扫描及显示口径不一致。
                long windowsOldSize = FileCleanupHelper.GetDirectorySize(_windowsOldDir, cancellationToken);
                list.Add(new CleanupCategory(IdWindowsOld, "删除旧系统备份 Windows.old",
                    $"升级系统后保留的旧系统文件，共 {ByteFormatter.Format(windowsOldSize)}；删除后将无法回退到之前的系统版本",
                    windowsOldSize, false));
            }

            list.Add(new CleanupCategory(IdDismComponents, "DISM 组件存储深度清理（WinSxS）",
                "清理系统更新遗留的旧组件，通常能释放几个 GB；耗时较长（可能10分钟以上），期间请不要关机",
                -1, false));
            return list;
        }, cancellationToken);

    /// <summary>执行单个分类的清理。逐分类调用便于界面显示当前进度。</summary>
    public async Task<CleanResult> CleanCategoryAsync(string categoryId,
        CancellationToken cancellationToken = default)
    {
        var result = new CleanResult();
        switch (categoryId)
        {
            case IdDeliveryCache:
                await Task.Run(() => FileCleanupHelper.DeleteDirectoryContents(
                    DeliveryOptimizationCache, result, cancellationToken), cancellationToken);
                break;
            case IdCrashDumps:
                await Task.Run(() => FileCleanupHelper.DeleteDirectoryContents(
                    CrashDumpsDir, result, cancellationToken), cancellationToken);
                break;
            case IdKernelDumps:
                await Task.Run(() => FileCleanupHelper.DeleteDirectoryContents(
                    LiveKernelReportsDir, result, cancellationToken), cancellationToken);
                break;
            case IdHibernation:
                await DisableHibernationAsync(result, cancellationToken);
                break;
            case IdWindowsOld:
                await DeleteWindowsOldAsync(result, cancellationToken);
                break;
            case IdDismComponents:
                await CleanComponentsAsync(result, cancellationToken);
                break;
        }
        return result;
    }

    private async Task DisableHibernationAsync(CleanResult result, CancellationToken cancellationToken)
    {
        // 先量出休眠文件大小再关闭，关闭成功后该大小即释放的空间。
        long before = TryGetFileSize(HiberfilFile) ?? 0;
        var (ok, exitCode) = await _runCommandAsync("powercfg.exe", new[] { "/h", "off" }, cancellationToken);
        if (!ok || exitCode != 0)
        {
            result.Notes.Add("关闭休眠失败，请确认软件以管理员身份运行");
            return;
        }
        result.BytesFreed += before;
        result.Notes.Add(before > 0
            ? $"已关闭休眠功能，释放 {ByteFormatter.Format(before)}"
            : "已关闭休眠功能");
    }

    private async Task DeleteWindowsOldAsync(CleanResult result, CancellationToken cancellationToken)
    {
        if (!FileCleanupHelper.IsSafeCleanupRoot(_windowsOldDir) || !Directory.Exists(_windowsOldDir)) return;

        // Windows.old 受 TrustedInstaller 保护：先取回所有权并授予管理员完全控制，再走通用容错删除。
        // 授权用 SID（*S-1-5-32-544 = Administrators），避免中文/英文系统的组名本地化差异。
        await _runCommandAsync("takeown.exe",
            new[] { "/f", _windowsOldDir, "/r", "/a" }, cancellationToken);
        await _runCommandAsync("icacls.exe",
            new[] { _windowsOldDir, "/grant", "*S-1-5-32-544:(OI)(CI)F", "/t", "/c", "/q" },
            cancellationToken);
        await Task.Run(() => FileCleanupHelper.DeleteDirectoryContents(
            _windowsOldDir, result, cancellationToken), cancellationToken);

        if (FileCleanupHelper.IsSafeCleanupRoot(_windowsOldDir))
        {
            try { Directory.Delete(_windowsOldDir, false); } catch { }
        }

        if (DirectoryDefinitelyMissing(_windowsOldDir))
        {
            // 通用删除器已经按实际成功删除的文件计数，不能再叠加“扫描前后差值”。
            result.Notes.Add($"Windows.old 已删除，释放 {ByteFormatter.Format(result.BytesFreed)}");
        }
        else
        {
            // 空目录、零字节文件或权限问题也可能留下根目录；不能仅凭剩余字节为 0 宣称成功。
            result.Notes.Add("Windows.old 未完全删除，仍有文件或目录残留；可重启电脑后重试");
        }
    }

    private async Task CleanComponentsAsync(CleanResult result, CancellationToken cancellationToken)
    {
        var (ok, exitCode) = await _runCommandAsync("Dism.exe",
            new[] { "/Online", "/Cleanup-Image", "/StartComponentCleanup" }, cancellationToken);

        if (!ok || exitCode != 0)
        {
            result.Notes.Add($"组件存储清理未正常完成（代码 {exitCode}），不影响其他清理项");
        }
        else
        {
            // 整盘可用空间还受其他进程、还原点及并行写入影响，不能将差值归因于 DISM。
            result.BytesFreed = 0;
            result.Notes.Add("组件存储清理完成；DISM 未提供可靠释放量，请以磁盘可用空间为准");
        }
    }

    private static async Task<(bool Ok, int ExitCode)> RunCommandAsync(
        string fileName, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        Process? process = null;
        try
        {
            string toolPath = Path.IsPathRooted(fileName) ? fileName : SystemToolPaths.GetToolPath(fileName);
            if (!File.Exists(toolPath)) return (false, -1);
            var startInfo = new ProcessStartInfo
            {
                FileName = toolPath,
                WorkingDirectory = SystemToolPaths.System32Directory,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (string argument in arguments) startInfo.ArgumentList.Add(argument);
            process = Process.Start(startInfo);
            if (process is null) return (false, -1);
            await process.WaitForExitAsync(cancellationToken);
            return (true, process.ExitCode);
        }
        catch (OperationCanceledException)
        {
            //  Kill 只表示发出终止请求；等待进程真正退出后才让取消任务完成。
            try { if (process is { HasExited: false }) process.Kill(entireProcessTree: true); } catch { }
            if (process is not null)
            {
                try { await process.WaitForExitAsync(CancellationToken.None); } catch { }
            }
            throw;
        }
        catch
        {
            return (false, -1);
        }
        finally
        {
            process?.Dispose();
        }
    }

    private static bool DirectoryDefinitelyMissing(string path)
    {
        try
        {
            _ = File.GetAttributes(path);
            return false;
        }
        catch (FileNotFoundException) { return true; }
        catch (DirectoryNotFoundException) { return true; }
        catch { return false; }
    }

    private static long? TryGetFileSize(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? info.Length : null;
        }
        catch { return null; }
    }
}
