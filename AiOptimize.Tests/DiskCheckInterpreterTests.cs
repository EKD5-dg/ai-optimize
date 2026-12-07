using AiOptimize.Services;

namespace AiOptimize.Tests;

public class DiskCheckInterpreterTests
{
    [Fact]
    public void Interpret_ExitCode0_Healthy()
    {
        var result = DiskCheckInterpreter.Interpret(0);
        Assert.Equal(SystemCheckStatus.Healthy, result.Status);
        Assert.True(result.IsHealthy);
        Assert.NotEmpty(result.Message);
    }

    [Fact]
    public void Interpret_ExitCode1_ErrorsFound()
    {
        var result = DiskCheckInterpreter.Interpret(1);
        // 只有“明确发现错误”才是 ErrorsFound（可安排修复）
        Assert.Equal(SystemCheckStatus.ErrorsFound, result.Status);
        Assert.False(result.IsHealthy);
        Assert.NotEmpty(result.Message);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(99)]
    public void Interpret_UncertainExitCode_FailedNotErrorsFound(int exitCode)
    {
        var result = DiskCheckInterpreter.Interpret(exitCode);
        // 未能确认结果的退出码必须归为 Failed，避免把“没查完”当成“发现问题”去排修复
        Assert.Equal(SystemCheckStatus.Failed, result.Status);
        Assert.False(result.IsHealthy);
        Assert.NotEmpty(result.Message);
    }

    [Fact]
    public void Interpret_MessageUsesProvidedSystemDrive()
    {
        var result = DiskCheckInterpreter.Interpret(0, "D:");
        Assert.Contains("D:", result.Message);
    }
}
