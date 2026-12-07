using AiOptimize.Services;

namespace AiOptimize.Tests;

public class SfcInterpreterTests
{
    [Fact]
    public void Interpret_ExitCode0_Healthy()
    {
        var result = SfcInterpreter.Interpret(0);
        Assert.Equal(SystemCheckStatus.Healthy, result.Status);
        Assert.True(result.IsHealthy);
        Assert.NotEmpty(result.Message);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(-1073741819)]
    public void Interpret_NonZeroExitCode_Failed(int exitCode)
    {
        var result = SfcInterpreter.Interpret(exitCode);
        // 非零退出码不能确认系统文件状态：归类 Failed，而不是“发现问题可修复”
        Assert.Equal(SystemCheckStatus.Failed, result.Status);
        Assert.False(result.IsHealthy);
        Assert.NotEmpty(result.Message);
    }
}
