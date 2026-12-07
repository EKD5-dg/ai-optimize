namespace AiOptimize.Models;

/// <summary>
/// 单个进程的 CPU 采样结果。PID、进程名和 StartTime 共同标识一个实例，
/// 执行结束或降优先级时必须重新核对该身份，避免 PID 复用误伤新进程。
/// </summary>
/// <param name="Pid">进程 ID。</param>
/// <param name="Name">进程名。</param>
/// <param name="Usage">占总处理器能力的百分比。</param>
/// <param name="HasWindow">是否有任意可见顶层窗口；窗口枚举失败时保守设为 true。</param>
/// <param name="StartTime">进程启动时间；default 表示无有效身份，不允许执行进程操作。</param>
public sealed record CpuProcessSample(
    int Pid,
    string Name,
    double Usage,
    bool HasWindow,
    DateTime StartTime = default);
