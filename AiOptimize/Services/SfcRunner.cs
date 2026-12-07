using System.Diagnostics;

namespace AiOptimize.Services;

/// <summary>系统文件检查（sfc /scannow）：后台执行并给出大白话结论。</summary>
public static class SfcInterpreter
{
    public static SystemCheckResult Interpret(int exitCode) => exitCode switch
    {
        0 => new(SystemCheckStatus.Healthy, "系统文件检查完成：文件完好，或已自动修复全部问题。"),
        _ => new(SystemCheckStatus.Failed,
            $"系统文件检查未完成或返回错误（代码 {exitCode}），无法确认系统文件状态。建议以管理员身份重试；若仍失败，请查看 CBS 日志。"),
    };
}

public static class SfcRunner
{
    public static Task<SystemCheckResult> RunAsync(CancellationToken cancellationToken = default) =>
        RunAsync(new SystemProcessStarter(), cancellationToken);

    internal static async Task<SystemCheckResult> RunAsync(
        IProcessStarter processStarter, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return new SystemCheckResult(SystemCheckStatus.Canceled, "系统文件检查已取消，未启动检查进程。");

        IProcessHandle? process = null;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = SystemToolPaths.GetToolPath("sfc.exe"),
                WorkingDirectory = SystemToolPaths.System32Directory,
                UseShellExecute = false,
                CreateNoWindow = true,
                // 不重定向输出流：sfc 持续输出进度（UTF-16），重定向不读取会导致管道写满死锁
            };
            psi.ArgumentList.Add("/scannow");
            process = processStarter.Start(psi);
            await process.WaitForExitAsync(cancellationToken);
            return SfcInterpreter.Interpret(process.ExitCode);
        }
        catch (OperationCanceledException)
        {
            if (process is null)
                return new SystemCheckResult(SystemCheckStatus.Canceled, "系统文件检查已取消，未启动检查进程。");

            string? stopError = await SystemProcessTermination.StopAsync(process);
            return stopError is null
                ? new SystemCheckResult(SystemCheckStatus.Canceled, "系统文件检查已取消，检查进程已终止。")
                : new SystemCheckResult(SystemCheckStatus.Failed,
                    $"系统文件检查取消失效，检查进程可能仍在运行：{stopError}");
        }
        catch (Exception ex)
        {
            return new SystemCheckResult(SystemCheckStatus.Failed, $"系统文件检查未能完成：{ex.Message}");
        }
        finally
        {
            // 与磁盘检查一致：取消时必须先终止并等待，再释放 Process 句柄。
            process?.Dispose();
        }
    }
}
