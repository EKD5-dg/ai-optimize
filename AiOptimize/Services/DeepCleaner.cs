using System.Diagnostics;
using System.IO;
using AiOptimize.Models;

namespace AiOptimize.Services;

public enum BrowserCleanAction
{
    /// <summary>未运行，直接清理</summary>
    Clean,
    /// <summary>仅后台驻留（无窗口），先结束进程再清理</summary>
    CloseBackgroundThenClean,
    /// <summary>有窗口正在使用，跳过</summary>
    Skip,
}

/// <summary>深度垃圾清理：浏览器缓存、更新缓存、缩略图、错误报告、预读文件。</summary>
public sealed class DeepCleaner
{
    private static string LocalAppData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    private static string WindowsDir => Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    private static string ProgramData => Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);

    private sealed record BrowserTarget(string DisplayName, string ProcessName, string UserDataDir);

    private static readonly BrowserTarget[] Browsers =
    {
        new("Chrome", "chrome", Path.Combine(LocalAppData, "Google", "Chrome", "User Data")),
        new("Edge", "msedge", Path.Combine(LocalAppData, "Microsoft", "Edge", "User Data")),
    };

    public Task<IReadOnlyList<ScanItem>> ScanDetailsAsync(CancellationToken cancellationToken = default)
        => Task.Run<IReadOnlyList<ScanItem>>(() =>
        {
            var items = new List<ScanItem>();
            foreach (var browser in Browsers)
            {
                cancellationToken.ThrowIfCancellationRequested();
                long size = 0;
                foreach (string directory in GetBrowserCacheDirs(browser))
                    size += FileCleanupHelper.GetDirectorySize(directory, cancellationToken);
                items.Add(new($"{browser.DisplayName} 浏览器缓存", size));
            }

            cancellationToken.ThrowIfCancellationRequested();
            items.Add(new("Windows 更新缓存",
                FileCleanupHelper.GetDirectorySize(Path.Combine(WindowsDir, "SoftwareDistribution", "Download"),
                    cancellationToken)));
            items.Add(new("缩略图缓存",
                FileCleanupHelper.GetFilesSize(Path.Combine(LocalAppData, @"Microsoft\Windows\Explorer"),
                    "thumbcache_*.db", cancellationToken)));
            items.Add(new("系统错误报告",
                FileCleanupHelper.GetDirectorySize(Path.Combine(ProgramData, @"Microsoft\Windows\WER\ReportQueue"),
                    cancellationToken)
                + FileCleanupHelper.GetDirectorySize(Path.Combine(ProgramData, @"Microsoft\Windows\WER\ReportArchive"),
                    cancellationToken)));
            items.Add(new("预读文件",
                FileCleanupHelper.GetFilesSize(Path.Combine(WindowsDir, "Prefetch"), "*.pf", cancellationToken)));
            return items;
        }, cancellationToken);

    public Task<CleanResult> CleanAsync(CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        var result = new CleanResult();
        foreach (var browser in Browsers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var processes = Process.GetProcessesByName(browser.ProcessName);
            try
            {
                bool anyWindow = processes.Any(p =>
                {
                    try { return p.MainWindowHandle != IntPtr.Zero; } catch { return false; }
                });
                var action = DecideBrowserAction(processes.Length > 0, anyWindow);

                switch (action)
                {
                    case BrowserCleanAction.Skip:
                        result.Notes.Add($"{browser.DisplayName} 正在使用中，已跳过其缓存（关闭浏览器后可清理）");
                        break;
                    case BrowserCleanAction.CloseBackgroundThenClean:
                        bool exited = CloseProcesses(processes, cancellationToken);
                        bool stillRunning = HasRunningProcesses(browser.ProcessName);
                        if (!exited || stillRunning)
                        {
                            result.Notes.Add($"未能确认 {browser.DisplayName} 已完全退出，已跳过其缓存");
                            break;
                        }

                        CleanBrowserCache(browser, result, cancellationToken);
                        result.Notes.Add($"已确认 {browser.DisplayName} 后台进程退出并清理其缓存");
                        break;
                    default:
                        CleanBrowserCache(browser, result, cancellationToken);
                        break;
                }
            }
            finally
            {
                foreach (var p in processes) p.Dispose();
            }
        }

        foreach (var dir in GetSystemCleanupDirs())
        {
            cancellationToken.ThrowIfCancellationRequested();
            FileCleanupHelper.DeleteDirectoryContents(dir, result, cancellationToken);
        }
        FileCleanupHelper.DeleteFiles(Path.Combine(LocalAppData, @"Microsoft\Windows\Explorer"),
            "thumbcache_*.db", result, cancellationToken);
        FileCleanupHelper.DeleteFiles(Path.Combine(WindowsDir, "Prefetch"), "*.pf", result, cancellationToken);
        return result;
    }, cancellationToken);

    /// <summary>深度清理的系统目录（供守卫测试校验，防止清理范围被误改）。</summary>
    internal static IReadOnlyList<string> GetSystemCleanupDirs() => new[]
    {
        Path.Combine(WindowsDir, "SoftwareDistribution", "Download"),
        Path.Combine(ProgramData, @"Microsoft\Windows\WER\ReportQueue"),
        Path.Combine(ProgramData, @"Microsoft\Windows\WER\ReportArchive"),
    };

    /// <summary>浏览器缓存清理策略：有窗口=跳过；仅后台驻留=先结束再清；未运行=直接清。</summary>
    public static BrowserCleanAction DecideBrowserAction(bool anyProcess, bool anyWindow)
    {
        if (!anyProcess) return BrowserCleanAction.Clean;
        return anyWindow ? BrowserCleanAction.Skip : BrowserCleanAction.CloseBackgroundThenClean;
    }

    private static void CleanBrowserCache(BrowserTarget browser, CleanResult result,
        CancellationToken cancellationToken)
    {
        foreach (var cacheDir in GetBrowserCacheDirs(browser))
        {
            cancellationToken.ThrowIfCancellationRequested();
            FileCleanupHelper.DeleteDirectoryContents(cacheDir, result, cancellationToken);
        }
    }

    private static bool CloseProcesses(Process[] processes, CancellationToken cancellationToken)
    {
        try
        {
            // 先优雅关闭（后台驻留进程通常无窗口，CloseMainWindow 会返回 false，但不影响后续 Kill）。
            foreach (var p in processes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try { p.CloseMainWindow(); } catch { }
            }
            foreach (var p in processes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try { p.WaitForExit(2000); } catch { }
            }

            // 未退出的再强杀，避免损坏浏览器 profile。
            foreach (var p in processes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try { if (!p.HasExited) p.Kill(); } catch { }
            }
            foreach (var p in processes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try { p.WaitForExit(3000); } catch { }
            }
        }
        catch (OperationCanceledException)
        {
            // 若取消发生在结束浏览器的途中，先停止尚未退出的目标进程，不让后台操作脱离取消语义。
            foreach (var p in processes)
            {
                try { if (!p.HasExited) p.Kill(); } catch { }
            }
            foreach (var p in processes)
            {
                try { p.WaitForExit(3000); } catch { }
            }
            throw;
        }

        // HasExited/WaitForExit 的任何异常都按“未确认退出”处理，绝不继续清缓存。
        try { return processes.All(p => p.HasExited); }
        catch { return false; }
    }

    private static bool HasRunningProcesses(string processName)
    {
        Process[] remaining;
        try { remaining = Process.GetProcessesByName(processName); }
        catch { return true; }

        try { return remaining.Length > 0; }
        finally
        {
            foreach (var process in remaining) process.Dispose();
        }
    }

    private static IEnumerable<string> GetBrowserCacheDirs(BrowserTarget browser)
    {
        if (!Directory.Exists(browser.UserDataDir)) yield break;
        List<string> profiles = new();
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(browser.UserDataDir))
            {
                var name = Path.GetFileName(dir);
                if (name == "Default" || name.StartsWith("Profile ", StringComparison.OrdinalIgnoreCase))
                    profiles.Add(dir);
            }
        }
        catch { yield break; }

        foreach (var profile in profiles)
        {
            yield return Path.Combine(profile, "Cache");
            yield return Path.Combine(profile, "Code Cache");
        }
    }
}
