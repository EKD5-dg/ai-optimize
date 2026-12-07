using System.Diagnostics.Eventing.Reader;
using System.IO;
using AiOptimize.Models;

namespace AiOptimize.Services;

/// <summary>蓝屏记录读取结果；Succeeded=false 表示“没查成”，不能当成“没有蓝屏”。</summary>
public sealed record BlueScreenScanResult(
    bool Succeeded,
    string? Error,
    IReadOnlyList<BlueScreenEvent> Events,
    bool Truncated);

/// <summary>读取系统事件日志中的蓝屏记录（BugCheck 1001）并生成解读。</summary>
public sealed class BlueScreenAnalyzer
{
    internal const int MaxEvents = 50;
    private const string Query =
        "*[System[Provider[@Name='Microsoft-Windows-WER-SystemErrorReporting'] and (EventID=1001)]]";

    public Task<BlueScreenScanResult> ScanAsync() => Task.Run<BlueScreenScanResult>(() =>
    {
        var events = new List<BlueScreenEvent>();
        bool truncated = false;
        try
        {
            var query = new EventLogQuery("System", PathType.LogName, Query)
            {
                ReverseDirection = true, // 最新的在前
            };
            using var reader = new EventLogReader(query);
            for (EventRecord? record = reader.ReadEvent(); record is not null; record = reader.ReadEvent())
            {
                using (record)
                {
                    try
                    {
                        string message = record.FormatDescription() ?? "";
                        if (!BlueScreenMessageParser.TryParse(message, out uint code, out var parameters, out string? dumpPath)) continue;
                        var info = StopCodeKnowledge.Lookup(code);
                        bool dumpExists = dumpPath is not null && File.Exists(dumpPath);
                        events.Add(new BlueScreenEvent(
                            record.TimeCreated ?? DateTime.MinValue,
                            code,
                            $"0x{code:X8}",
                            info.Name,
                            info.Cause,
                            info.Advice,
                            dumpPath,
                            dumpExists,
                            parameters,
                            info.Actions));
                    }
                    catch { /* 单条解析失败跳过 */ }

                    if (events.Count >= MaxEvents)
                    {
                        // 继续读一条判断是否真的还有更多，用于标注“仅统计最近 N 条”。
                        truncated = reader.ReadEvent() is not null;
                        break;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            return new BlueScreenScanResult(false, ex.Message, Array.Empty<BlueScreenEvent>(), false);
        }
        return new BlueScreenScanResult(true, null, events, truncated);
    });

    /// <summary>兼容旧调用：只取事件列表；读取失败返回空列表。</summary>
    public async Task<IReadOnlyList<BlueScreenEvent>> GetEventsAsync() => (await ScanAsync()).Events;
}
