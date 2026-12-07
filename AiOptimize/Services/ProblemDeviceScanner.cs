using System.Diagnostics;
using System.Globalization;
using System.Management;
using AiOptimize.Models;

namespace AiOptimize.Services;

/// <summary>pnputil 硬件改动扫描结果；该操作不等于更新或安装驱动。</summary>
public sealed record DeviceRescanResult(bool Succeeded, int? ExitCode, string Message);

/// <summary>扫描有问题的硬件设备（WMI 查询 Win32_PnPEntity）。</summary>
public static class ProblemDeviceScanner
{
    /// <summary>获取所有状态非正常的设备。WMI 查询失败时抛异常，由调用方显示失败而不是误报健康。</summary>
    public static IReadOnlyList<ProblemDevice> Scan()
    {
        var list = new List<ProblemDevice>();
        using var searcher = new ManagementObjectSearcher(
            "SELECT Name, DeviceID, Status, ConfigManagerErrorCode FROM Win32_PnPEntity WHERE Status != 'OK'");
        foreach (var obj in searcher.Get())
        {
            using (obj)
            {
                string name = obj["Name"]?.ToString() ?? "未知设备";
                string deviceId = obj["DeviceID"]?.ToString() ?? "";
                string status = obj["Status"]?.ToString() ?? "未知";
                uint? errorCode = ReadConfigManagerErrorCode(obj["ConfigManagerErrorCode"]);
                string problem = DescribeProblem(errorCode, status);
                list.Add(new ProblemDevice(name, deviceId, status, problem));
            }
        }
        return list;
    }

    internal static uint? ReadConfigManagerErrorCode(object? value)
    {
        if (value is null) return null;
        try
        {
            return Convert.ToUInt32(value, CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
        {
            return null;
        }
    }

    internal static string DescribeProblem(uint? errorCode, string status) => errorCode switch
    {
        1 => "设备未正确配置",
        3 => "驱动程序损坏或版本不兼容",
        10 => "设备无法启动",
        12 => "资源冲突",
        22 => "设备已被禁用",
        24 => "设备不存在或驱动未安装",
        28 => "驱动程序未安装",
        29 => "设备固件未提供所需资源",
        31 => "驱动程序加载失败",
        32 => "驱动程序服务已被禁用",
        37 => "驱动程序返回错误",
        39 => "驱动程序损坏或丢失",
        41 => "驱动程序加载失败（硬件不存在）",
        43 => "驱动程序报告设备故障",
        45 => "设备已断开连接",
        47 => "设备被安全移除",
        48 => "驱动程序被阻止加载",
        49 => "设备堆栈损坏",
        50 => "设备无法启动（资源不足）",
        51 => "设备等待其他设备启动",
        52 => "驱动程序签名问题",
        uint code => $"设备状态异常（{status}，配置管理器错误码 {code}）",
        _ => $"设备状态异常（{status}，错误码未知）",
    };

    /// <summary>请求管理员权限运行 pnputil /scan-devices，并等待实际退出码。</summary>
    public static Task<DeviceRescanResult> RescanDevicesAsync() => RescanDevicesAsync(new SystemProcessStarter());

    internal static async Task<DeviceRescanResult> RescanDevicesAsync(IProcessStarter processStarter)
    {
        IProcessHandle? process = null;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = SystemToolPaths.GetToolPath("pnputil.exe"),
                WorkingDirectory = SystemToolPaths.System32Directory,
                UseShellExecute = true,
                Verb = "runas",
            };
            psi.ArgumentList.Add("/scan-devices");
            process = processStarter.Start(psi);
            await process.WaitForExitAsync(CancellationToken.None);
            if (process.ExitCode != 0)
            {
                return new DeviceRescanResult(false, process.ExitCode,
                    $"硬件改动扫描失败（pnputil 退出码 {process.ExitCode}）。请确认已允许管理员权限请求，或打开设备管理器手动扫描。");
            }

            return new DeviceRescanResult(true, process.ExitCode,
                "硬件改动扫描已完成（pnputil 退出码 0）。该操作只重新检测设备，不会下载或安装驱动；如设备仍异常，请打开设备管理器手动更新驱动。");
        }
        catch (Exception ex)
        {
            return new DeviceRescanResult(false, null,
                $"无法完成硬件改动扫描：{ex.Message}。请确认已允许管理员权限请求，或打开设备管理器手动操作。");
        }
        finally
        {
            process?.Dispose();
        }
    }
}
