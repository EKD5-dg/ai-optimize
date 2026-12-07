using System.Diagnostics;
using System.IO;
using AiOptimize.Services;

namespace AiOptimize.Tests;

/// <summary>
/// 清理安全回归测试：全部在临时目录内运行，绝不触碰真实缓存或用户文件。
/// 覆盖 P0 越界删除防线、取消语义、Windows.old/DISM 计数与回收站前置校验。
/// </summary>
public class CleanupSafetyTests : IDisposable
{
    private readonly string _base = Path.Combine(Path.GetTempPath(),
        "AiOptimizeSafety_" + Guid.NewGuid().ToString("N"));

    public CleanupSafetyTests() => Directory.CreateDirectory(_base);

    public void Dispose()
    {
        try { Directory.Delete(_base, true); } catch { }
    }

    private string MakeDir(string name)
    {
        string dir = Path.Combine(_base, name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string MakeFile(string dir, string name, int bytes)
    {
        string path = Path.Combine(dir, name);
        File.WriteAllBytes(path, new byte[bytes]);
        return path;
    }

    // ---------- P0：清理根防线 ----------

    [Fact]
    public void IsSafeCleanupRoot_RejectsJunctionRoot()
    {
        string target = MakeDir("junction_target");
        string link = Path.Combine(_base, "junction_root");
        if (!TryCreateJunction(link, target)) return; // 无权限创建 junction 的环境跳过

        Assert.True(Directory.Exists(link));
        Assert.False(FileCleanupHelper.IsSafeCleanupRoot(link));
    }

    [Fact]
    public void DeleteDirectoryContents_DoesNotFollowChildJunction()
    {
        string outside = MakeDir("outside");
        MakeFile(outside, "keep.bin", 10);
        string root = MakeDir("root");
        string link = Path.Combine(root, "link");
        if (!TryCreateJunction(link, outside)) return;
        MakeFile(root, "cache.bin", 20);

        var result = new AiOptimize.Models.CleanResult();
        FileCleanupHelper.DeleteDirectoryContents(root, result);

        Assert.True(File.Exists(Path.Combine(outside, "keep.bin")));
        Assert.False(File.Exists(Path.Combine(root, "cache.bin")));
    }

    [Fact]
    public void DeleteDirectoryContents_RejectsDriveRootAndRelative()
    {
        var result = new AiOptimize.Models.CleanResult();
        FileCleanupHelper.DeleteDirectoryContents(@"C:\", result);
        Assert.Equal(0, result.FilesDeleted);
        Assert.Contains(result.Notes, n => n.Contains("已跳过"));
    }

    // ---------- 取消语义 ----------

    [Fact]
    public void DeleteDirectoryContents_PreCanceledToken_KeepsFilesAndThrows()
    {
        string root = MakeDir("cancel_root");
        MakeFile(root, "a.bin", 10);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var result = new AiOptimize.Models.CleanResult();

        Assert.ThrowsAny<OperationCanceledException>(() =>
            FileCleanupHelper.DeleteDirectoryContents(root, result, cts.Token));
        Assert.Equal(0, result.FilesDeleted);
        Assert.True(File.Exists(Path.Combine(root, "a.bin")));
    }

    [Fact]
    public void GetDirectorySize_PreCanceledToken_ThrowsInsteadOfPartialScan()
    {
        string root = MakeDir("scan_cancel");
        MakeFile(root, "a.bin", 10);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(() =>
            FileCleanupHelper.GetDirectorySize(root, cts.Token));
    }

    // ---------- 部分完成语义 ----------

    [Fact]
    public void DeleteEnumeratedFiles_MidEnumerationFailure_KeepsProgressAndNotesPartial()
    {
        string root = MakeDir("partial");
        string first = MakeFile(root, "first.bin", 5);
        string second = MakeFile(root, "second.bin", 7);

        var result = new AiOptimize.Models.CleanResult();
        FileCleanupHelper.DeleteEnumeratedFiles(root, ThrowingEnumerator(first, second), result);

        Assert.Equal(2, result.FilesDeleted);
        Assert.Equal(12, result.BytesFreed);
        Assert.Contains(result.Notes, n => n.Contains("不完整"));
        Assert.False(File.Exists(first));
        Assert.False(File.Exists(second));
    }

    private static IEnumerable<string> ThrowingEnumerator(string first, string second)
    {
        yield return first;
        yield return second;
        throw new IOException("模拟枚举中途失败");
    }

    // ---------- TEMP 重定向防线 ----------

    [Fact]
    public void IsSafeTemporaryDirectory_RejectsProtectedAndParentOfProtected()
    {
        string anchor = MakeDir("anchorTemp");
        string docs = MakeDir("SimulatedDocuments");
        var protectedDirs = new[] { docs };

        MakeFile(docs, "resume.docx", 10);
        // TEMP 指向“文档目录内部的伪 temp”→ 拒绝
        string docsTemp = Path.Combine(docs, "temp");
        Directory.CreateDirectory(docsTemp);
        Assert.False(TempFileCleaner.IsSafeTemporaryDirectory(docsTemp, new[] { anchor }, protectedDirs));
        // TEMP 指向受保护目录本身的父级 → 拒绝（删除会掏空整个受保护目录）
        Assert.False(TempFileCleaner.IsSafeTemporaryDirectory(_base, new[] { anchor }, protectedDirs));
        // 明确的安全锚点之下 → 允许
        Assert.True(TempFileCleaner.IsSafeTemporaryDirectory(anchor, new[] { anchor }, protectedDirs));
    }

    // ---------- Windows.old 计数 ----------

    [Fact]
    public async Task WindowsOld_FullDelete_CountsBytesOnceAndReportsDeleted()
    {
        string oldDir = MakeDir("Windows.old");
        MakeFile(oldDir, "a.dll", 100);
        string sub = Path.Combine(oldDir, "sub");
        Directory.CreateDirectory(sub);
        MakeFile(sub, "b.dll", 50);

        var result = await RunCategoryAsync(oldDir, "windows_old");

        Assert.Equal(150, result.BytesFreed);
        Assert.Equal(2, result.FilesDeleted);
        Assert.DoesNotContain(result.Notes, n => n.Contains("未完全删除"));
        Assert.Contains(result.Notes, n => n.Contains("已删除"));
    }

    [Fact]
    public async Task WindowsOld_LockedFile_ReportsPartialNotDeleted()
    {
        string oldDir = MakeDir("Windows.old_locked");
        MakeFile(oldDir, "free.dll", 100);
        string lockedPath = MakeFile(oldDir, "locked.dll", 50);
        using var lockStream = new FileStream(lockedPath, FileMode.Open, FileAccess.Read, FileShare.None);

        var result = await RunCategoryAsync(oldDir, "windows_old");

        // 被占用的 50 字节不能计入释放量，也不能宣称整个 Windows.old 已删除
        Assert.Equal(100, result.BytesFreed);
        Assert.Contains(result.Notes, n => n.Contains("未完全删除"));
        Assert.DoesNotContain(result.Notes, n => n.Contains("已删除，释放"));
    }

    [Fact]
    public async Task Dism_Success_AttributesNoDiskDelta()
    {
        string oldDir = MakeDir("Windows.old_dism");
        var result = await new CDriveCleaner((_, _, _) => Task.FromResult((true, 0)), oldDir)
            .CleanCategoryAsync("dism_components");

        Assert.Equal(0, result.BytesFreed);
        Assert.Contains(result.Notes, n => n.Contains("以磁盘可用空间为准"));
    }

    [Fact]
    public async Task Dism_Failure_ReportsFailureWithoutFreedBytes()
    {
        string oldDir = MakeDir("Windows.old_dism_fail");
        var result = await new CDriveCleaner((_, _, _) => Task.FromResult((false, 87)), oldDir)
            .CleanCategoryAsync("dism_components");

        Assert.Equal(0, result.BytesFreed);
        Assert.Contains(result.Notes, n => n.Contains("未正常完成") && n.Contains("87"));
    }

    [Fact]
    public async Task Hibernation_CommandFailure_ReportsFailureAndFreesNothing()
    {
        string oldDir = MakeDir("Windows.old_hib");
        var result = await new CDriveCleaner((_, _, _) => Task.FromResult((false, -1)), oldDir)
            .CleanCategoryAsync("hibernation");

        Assert.Equal(0, result.BytesFreed);
        Assert.Contains(result.Notes, n => n.Contains("关闭休眠失败"));
    }

    private static async Task<AiOptimize.Models.CleanResult> RunCategoryAsync(
        string windowsOldDir, string categoryId)
    {
        var cleaner = new CDriveCleaner((_, _, _) => Task.FromResult((true, 0)), windowsOldDir);
        return await cleaner.CleanCategoryAsync(categoryId);
    }

    // ---------- BigFile 根去重 ----------

    [Fact]
    public void GetScanRoots_NoRootContainsAnother()
    {
        var roots = BigFileScanner.GetScanRoots();
        foreach (var outer in roots)
        {
            foreach (var inner in roots)
            {
                if (string.Equals(outer, inner, StringComparison.OrdinalIgnoreCase)) continue;
                Assert.False(FileCleanupHelper.IsSameOrDescendant(outer, inner),
                    $"扫描根 {outer} 不应覆盖另一个扫描根 {inner}（会造成重复扫描）");
            }
        }
    }

    // ---------- 回收站前置校验 ----------

    [Fact]
    public void RecycleBin_NetworkPath_RefusesBeforeTouchingFile()
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            FileRecycler.MoveToRecycleBin(@"\\nonexistent-host\share\file.bin"));
        Assert.Contains("回收", ex.Message);
    }

    [Fact]
    public void RecycleBin_MissingFile_FailsInsteadOfFalselySucceeding()
    {
        string missing = Path.Combine(_base, "does-not-exist.bin");
        Assert.ThrowsAny<Exception>(() => FileRecycler.MoveToRecycleBin(missing));
    }

    // ---------- 辅助 ----------

    private static bool TryCreateJunction(string link, string target)
    {
        try
        {
            string cmd = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
            var startInfo = new ProcessStartInfo
            {
                FileName = cmd,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            // 固定命令 + ArgumentList 传参，路径不经过字符串拼接解析
            foreach (string argument in new[] { "/c", "mklink", "/J", link, target })
                startInfo.ArgumentList.Add(argument);
            using var process = Process.Start(startInfo);
            if (process is null) return false;
            return process.WaitForExit(10_000) && process.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }
}
