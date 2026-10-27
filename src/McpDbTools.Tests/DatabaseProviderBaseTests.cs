using McpDbTools.Server.Database;

namespace McpDbTools.Tests;

/// <summary>
/// DatabaseProviderBase.ConnectTimeoutMessage 纯函数测试：建连超时失败文案按项目级 requiresVpn 分流。
/// </summary>
public class DatabaseProviderBaseTests
{
    [Fact]
    public void ConnectTimeoutMessage_VpnProject_HintsVpn()
    {
        string msg = DatabaseProviderBase.ConnectTimeoutMessage(15, requiresVpn: true);

        Assert.Contains("15 秒", msg);
        Assert.Contains("VPN 未连接", msg);
        Assert.Contains("停止重试", msg);
    }

    [Fact]
    public void ConnectTimeoutMessage_NonVpnProject_HintsNetwork()
    {
        string msg = DatabaseProviderBase.ConnectTimeoutMessage(10, requiresVpn: false);

        Assert.Contains("10 秒", msg);
        Assert.Contains("网络不通", msg);
        Assert.Contains("停止重试", msg);
        Assert.DoesNotContain("VPN", msg);
    }

    [Fact]
    public void QueryTimeoutMessage_IncludesSecondsAndExplainHint()
    {
        string msg = DatabaseProviderBase.QueryTimeoutMessage(300);

        Assert.Contains("300 秒", msg);
        Assert.Contains("被服务端中止", msg);
        Assert.Contains("db_explain", msg);
    }

    [Fact]
    public void WriteTimeoutMessage_IncludesSecondsAndBatchHint()
    {
        string msg = DatabaseProviderBase.WriteTimeoutMessage(600);

        Assert.Contains("600 秒", msg);
        Assert.Contains("写操作", msg);
        Assert.Contains("分批", msg);
        // 写超时与执行计划无关，不应引导 db_explain
        Assert.DoesNotContain("db_explain", msg);
    }
}
