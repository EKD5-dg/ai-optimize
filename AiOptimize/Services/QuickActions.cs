using System.Diagnostics;
using System.IO;

namespace AiOptimize.Services;

internal static class SystemToolPaths
{
    public static string WindowsDirectory
    {
        get
        {
            string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (!string.IsNullOrWhiteSpace(windows)) return windows;
            return Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\Windows";
        }
    }

    public static string System32Directory
    {
        get
        {
            string system = Environment.GetFolderPath(Environment.SpecialFolder.System);
            return string.IsNullOrWhiteSpace(system)
                ? Path.Combine(WindowsDirectory, "System32")
                : system;
        }
    }

    /// <summary>单字母盘符校验；任何含分隔符/元字符的值都不能进入进程参数。</summary>
    public static bool IsValidDrive(string? value)
        => !string.IsNullOrEmpty(value) && value.Length == 2
           && char.IsAsciiLetter(value[0]) && value[1] == ':';

    public static string SystemDrive
    {
        get
        {
            foreach (string? candidate in new[]
                     {
                         Path.GetPathRoot(WindowsDirectory),
                         Path.GetPathRoot(System32Directory),
                     })
            {
                string? trimmed = candidate?.TrimEnd('\\');
                if (IsValidDrive(trimmed)) return trimmed!;
            }
            string fallback = Path.GetPathRoot(Environment.GetFolderPath(
                Environment.SpecialFolder.UserProfile))?.TrimEnd('\\') ?? "";
            return IsValidDrive(fallback) ? fallback : "C:";
        }
    }

    public static string GetToolPath(string fileName) => Path.Combine(System32Directory, fileName);

    /// <summary>供 cmd 内层命令使用，避免依赖 PATH 或当前目录解析系统工具。</summary>
    public static string QuoteToolPath(string fileName) => $"\"{GetToolPath(fileName)}\"";
}

public enum QuickActionType
{
    /// <summary>在线磁盘检查（无需重启）</summary>
    DiskCheck,
    /// <summary>Windows 内存诊断</summary>
    MemoryDiagnostic,
    /// <summary>系统文件检查修复</summary>
    SfcScan,
    /// <summary>打开设备管理器（更新驱动）</summary>
    DeviceManager,
    /// <summary>打开 Windows 更新设置</summary>
    WindowsUpdate,
}

public sealed record QuickActionSpec(string Label, string FileName, IReadOnlyList<string> Arguments, bool UseShellExecute);

/// <summary>蓝屏建议对应的一键操作：标签与启动方式。参数一律走 ArgumentList，不做字符串拼接。</summary>
public static class QuickActionCatalog
{
    private static Dictionary<QuickActionType, QuickActionSpec> BuildSpecs() => new()
    {
        [QuickActionType.DiskCheck] = new("一键磁盘检查", SystemToolPaths.GetToolPath("cmd.exe"),
            new[] { "/d", "/k", $"title 磁盘检查 && echo 正在在线检查系统盘（无需重启，请勿关闭窗口）... && {SystemToolPaths.QuoteToolPath("chkdsk.exe")} {SystemToolPaths.SystemDrive} /scan" },
            false),
        [QuickActionType.MemoryDiagnostic] = new("运行内存诊断", SystemToolPaths.GetToolPath("MdSched.exe"),
            Array.Empty<string>(), false),
        [QuickActionType.SfcScan] = new("修复系统文件", SystemToolPaths.GetToolPath("cmd.exe"),
            new[] { "/d", "/k", $"title 系统文件修复 && echo 正在扫描并修复系统文件（可能需要十几分钟，请勿关闭窗口）... && {SystemToolPaths.QuoteToolPath("sfc.exe")} /scannow" },
            false),
        // .msc 不能直接 CreateProcess，改经 mmc.exe + 完整路径参数
        [QuickActionType.DeviceManager] = new("检测问题驱动", SystemToolPaths.GetToolPath("mmc.exe"),
            new[] { SystemToolPaths.GetToolPath("devmgmt.msc") }, false),
        [QuickActionType.WindowsUpdate] = new("检查系统更新", "ms-settings:windowsupdate",
            Array.Empty<string>(), true),
    };

    private static readonly Dictionary<QuickActionType, QuickActionSpec> Specs = BuildSpecs();

    public static QuickActionSpec Get(QuickActionType type) =>
        Specs.TryGetValue(type, out var spec)
            ? spec
            : throw new ArgumentOutOfRangeException(nameof(type), type, "未知的快捷操作类型");

    public static void Launch(QuickActionType type)
    {
        var spec = Get(type);
        var startInfo = new ProcessStartInfo
        {
            FileName = spec.FileName,
            WorkingDirectory = SystemToolPaths.System32Directory,
            UseShellExecute = spec.UseShellExecute,
        };
        foreach (string argument in spec.Arguments) startInfo.ArgumentList.Add(argument);
        Process.Start(startInfo)?.Dispose();
    }
}
