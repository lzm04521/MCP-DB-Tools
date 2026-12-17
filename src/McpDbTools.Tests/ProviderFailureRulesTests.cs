using McpDbTools.Server.Database;

namespace McpDbTools.Tests;

/// <summary>
/// 执行阶段 DbException 的取消来源归类与会话异常文案（纯函数）。
/// 背景（doc/20261217-bug报告）：工具没有请求取消，驱动却把语句被取消报告成普通 DbException（ODP.NET 的 ORA-01013），
/// 旧实现一律当成执行错误。
/// </summary>
public class ProviderFailureRulesTests
{
    [Fact]
    public void Classify_ExternalCancel_WinsOverServerTimeout()
        => Assert.Equal(CancelFailureKind.ClientCanceled,
            ProviderFailureRules.Classify(timeoutFired: true, clientCanceled: true, driverReportedCancel: true));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Classify_TimerFired_IsServerTimeout_RegardlessOfDriverFlag(bool driverReportedCancel)
        => Assert.Equal(CancelFailureKind.ServerTimeout,
            ProviderFailureRules.Classify(timeoutFired: true, clientCanceled: false, driverReportedCancel));

    [Fact]
    public void Classify_NoTokenFired_DriverReportsCancel_IsSessionFault()
        => Assert.Equal(CancelFailureKind.SessionFault,
            ProviderFailureRules.Classify(timeoutFired: false, clientCanceled: false, driverReportedCancel: true));

    [Fact]
    public void Classify_NoTokenFired_OtherError_IsNone()
        => Assert.Equal(CancelFailureKind.None,
            ProviderFailureRules.Classify(timeoutFired: false, clientCanceled: false, driverReportedCancel: false));

    [Theory]
    [InlineData(new[] { 1013 }, true)]
    [InlineData(new[] { 604, 1013 }, true)]   // 递归 SQL 包裹（oracle/dotnet-db-samples #481）
    [InlineData(new[] { 2055, 1013 }, true)]   // 其它形态的包裹：栈里出现 ORA-01013 就是取消
    [InlineData(new[] { 604 }, false)]
    [InlineData(new[] { 942 }, false)]
    // 应用自定义错误（RAISE_APPLICATION_ERROR，-20001 对应错误号 20001）不算取消：只看错误号不看消息文本，
    // 否则消息里提到 ORA-01013 就会被当成会话异常去清池、重发
    [InlineData(new[] { 20001 }, false)]
    public void IsOracleCancel(int[] errorNumbers, bool expected)
        => Assert.Equal(expected, ProviderFailureRules.IsOracleCancel(errorNumbers));

    [Fact]
    public void SessionFaultMessages_ContainDriverMessageAndResetHint()
    {
        const string driver = "ORA-01013: user requested cancel of current operation";

        string read = ProviderFailureRules.ReadSessionFaultMessage(driver);
        Assert.Contains(driver, read);
        Assert.Contains("并未请求取消", read);
        Assert.Contains("重试一次", read);
        Assert.Contains("重置连接池", read);

        string write = ProviderFailureRules.WriteSessionFaultMessage(driver);
        Assert.Contains(driver, write);
        Assert.Contains("并未请求取消", write);
        Assert.Contains("不自动重试", write);
        Assert.Contains("重置连接池", write);
    }
}
