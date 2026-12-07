namespace AiOptimize.Models;

/// <summary>CPU 明细项：同名实例合并展示，但保留每个实例的完整身份供结束操作复核。</summary>
public sealed record CpuProcessItem(
    string Name,
    double Usage,
    IReadOnlyList<CpuProcessSample> Instances)
{
    /// <summary>兼容现有界面的 PID 列表。执行结束操作请传 Instances，不要只传 PID。</summary>
    public IReadOnlyList<int> Pids => Instances.Select(instance => instance.Pid).ToArray();
}
