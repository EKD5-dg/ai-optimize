using System.Diagnostics;
using System.IO;

namespace AiOptimize.Services;

public enum SystemCheckStatus
{
    Healthy,
    ErrorsFound,
    Failed,
    Canceled,
}

/// <summary>磁盘或系统文件检查的结构化结果。</summary>
public sealed record SystemCheckResult(SystemCheckStatus Status, string Message)
{
    public bool IsHealthy => Status == SystemCheckStatus.Healthy;
}

/// <summary>下次开机修复的排程结果；成功不代表当前磁盘已经健康。</summary>
public sealed record ScheduleRepairResult(bool Succeeded, string Message);

/// <summary>根据 chkdsk 返回码给出大白话结论。</summary>
public static class DiskCheckInterpreter
{
    public static SystemCheckResult Interpret(int exitCode) => Interpret(exitCode, SystemToolPaths.SystemDrive);

    internal static SystemCheckResult Interpret(int exitCode, string systemDrive) => exitCode switch
    {
        0 => new(SystemCheckStatus.Healthy, $"系统盘 {systemDrive} 检查完成，没有发现文件系统错误。"),
        1 => new(SystemCheckStatus.ErrorsFound,
            $"系统盘 {systemDrive} 发现文件系统错误，建议安排修复（下次开机时自动修复）。"),
        2 => new(SystemCheckStatus.Failed,
            $"系统盘 {systemDrive} 的 chkdsk 返回清理状态（代码 2），无法据此确认是否存在需要修复的错误；请重试或查看 chkdsk 原始输出。"),
        3 => new(SystemCheckStatus.Failed,
            $"系统盘 {systemDrive} 未能确认扫描结果（代码 3）：可能无法检查磁盘，或存在未能修复的错误；请以管理员身份重试或查看 chkdsk 原始输出。"),
        _ => new(SystemCheckStatus.Failed,
            $"系统盘 {systemDrive} 检查失败或返回未知状态（代码 {exitCode}），不能确认磁盘状态。"),
    };
}

/// <summary>执行 chkdsk 在线扫描并返回结构化结果。</summary>
public static class DiskCheckRunner
{
    /// <summary>系统盘盘符（如 "C:"），从 Windows 目录推导，不硬编码。</summary>
    internal static string SystemDrive => SystemToolPaths.SystemDrive;

    /// <summary>对系统盘执行在线只读扫描（chkdsk /scan），不修改磁盘。支持取消（杀进程）。</summary>
    public static Task<SystemCheckResult> RunScanAsync(CancellationToken cancellationToken = default) =>
        RunScanAsync(new SystemProcessStarter(), SystemDrive, cancellationToken);

    internal static async Task<SystemCheckResult> RunScanAsync(
        IProcessStarter processStarter, string systemDrive, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return new SystemCheckResult(SystemCheckStatus.Canceled, "磁盘检查已取消，未启动检查进程。");

        IProcessHandle? process = null;
        try
        {
            if (!SystemToolPaths.IsValidDrive(systemDrive))
                return new SystemCheckResult(SystemCheckStatus.Failed, $"无效的系统盘符：{systemDrive}");

            var psi = new ProcessStartInfo
            {
                FileName = SystemToolPaths.GetToolPath("chkdsk.exe"),
                WorkingDirectory = SystemToolPaths.System32Directory,
                UseShellExecute = false,
                CreateNoWindow = true,
                // 不重定向输出流：chkdsk 输出量大，重定向不读取会导致管道写满死锁
            };
            psi.ArgumentList.Add(systemDrive);
            psi.ArgumentList.Add("/scan");
            process = processStarter.Start(psi);
            await process.WaitForExitAsync(cancellationToken);
            return DiskCheckInterpreter.Interpret(process.ExitCode, systemDrive);
        }
        catch (OperationCanceledException)
        {
            if (process is null)
                return new SystemCheckResult(SystemCheckStatus.Canceled, "磁盘检查已取消，未启动检查进程。");

            string? stopError = await SystemProcessTermination.StopAsync(process);
            return stopError is null
                ? new SystemCheckResult(SystemCheckStatus.Canceled, "磁盘检查已取消，检查进程已终止。")
                : new SystemCheckResult(SystemCheckStatus.Failed,
                    $"磁盘检查取消失效，检查进程可能仍在运行：{stopError}");
        }
        catch (Exception ex)
        {
            return new SystemCheckResult(SystemCheckStatus.Failed, $"磁盘检查未能完成：{ex.Message}");
        }
        finally
        {
            // 取消分支必须先终止并等待进程，再释放 Process 句柄。
            process?.Dispose();
        }
    }

    /// <summary>安排下次启动时自动修复：为实际系统盘置 dirty 位，重启后由系统自动执行 chkdsk。</summary>
    public static Task<ScheduleRepairResult> ScheduleRepairAsync() =>
        ScheduleRepairAsync(new SystemProcessStarter(), SystemDrive);

    internal static async Task<ScheduleRepairResult> ScheduleRepairAsync(
        IProcessStarter processStarter, string systemDrive)
    {
        IProcessHandle? process = null;
        try
        {
            if (!SystemToolPaths.IsValidDrive(systemDrive))
                return new ScheduleRepairResult(false, $"无效的系统盘符：{systemDrive}");

            // fsutil dirty set 是确定性排期方式，无需解析交互式提示
            var psi = new ProcessStartInfo
            {
                FileName = SystemToolPaths.GetToolPath("fsutil.exe"),
                WorkingDirectory = SystemToolPaths.System32Directory,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("dirty");
            psi.ArgumentList.Add("set");
            psi.ArgumentList.Add(systemDrive);
            process = processStarter.Start(psi);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await process.WaitForExitAsync(timeout.Token);
            if (process.ExitCode != 0)
                return new ScheduleRepairResult(false,
                    $"安排 {systemDrive} 修复失败（代码 {process.ExitCode}），请确认以管理员身份运行。");
            return new ScheduleRepairResult(true,
                $"已安排 {systemDrive} 修复。下次重启电脑时系统会自动检查并修复该系统盘，重启后耐心等待即可。");
        }
        catch (OperationCanceledException)
        {
            string? stopError = process is null ? "fsutil 进程未能启动" : await SystemProcessTermination.StopAsync(process);
            string terminationText = stopError is null
                ? "已终止超时的 fsutil 进程"
                : $"无法确认 fsutil 是否已终止：{stopError}";
            return new ScheduleRepairResult(false,
                $"安排 {systemDrive} 修复超时，{terminationText}。dirty 位状态未知，不能确认是否已排程；请检查后再重试。");
        }
        catch (Exception ex)
        {
            return new ScheduleRepairResult(false, $"安排 {systemDrive} 修复失败：{ex.Message}；dirty 位状态未知。");
        }
        finally
        {
            process?.Dispose();
        }
    }
}

internal interface IProcessHandle : IDisposable
{
    bool HasExited { get; }
    int ExitCode { get; }
    void Kill(bool entireProcessTree);
    Task WaitForExitAsync(CancellationToken cancellationToken);
}

internal interface IProcessStarter
{
    IProcessHandle Start(ProcessStartInfo startInfo);
}

internal sealed class SystemProcessStarter : IProcessStarter
{
    public IProcessHandle Start(ProcessStartInfo startInfo)
    {
        var process = Process.Start(startInfo) ?? throw new InvalidOperationException(
            $"无法启动 {Path.GetFileName(startInfo.FileName)}");
        return new SystemProcessHandle(process);
    }
}

internal sealed class SystemProcessHandle : IProcessHandle
{
    private readonly Process _process;

    public SystemProcessHandle(Process process) => _process = process;

    public bool HasExited => _process.HasExited;
    public int ExitCode => _process.ExitCode;
    public void Kill(bool entireProcessTree) => _process.Kill(entireProcessTree);
    public Task WaitForExitAsync(CancellationToken cancellationToken) => _process.WaitForExitAsync(cancellationToken);
    public void Dispose() => _process.Dispose();
}

internal static class SystemProcessTermination
{
    /// <summary>返回 null 表示进程已终止并完成等待；否则返回失败原因。</summary>
    public static async Task<string?> StopAsync(IProcessHandle process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }
}
