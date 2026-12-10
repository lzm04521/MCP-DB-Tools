using System.Data.Common;
using McpDbTools.Server.Configuration;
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

    [Fact]
    public void ConnectFailedMessage_VpnProject_KeepsDriverMessage_HintsVpnThenStop()
    {
        string msg = DatabaseProviderBase.ConnectFailedMessage("ORA-12154: TNS:could not resolve", requiresVpn: true);

        Assert.StartsWith("连接数据库失败: ORA-12154", msg); // 前半句带驱动原始消息
        Assert.Contains("VPN", msg);
        Assert.Contains("停止重试", msg);
    }

    [Fact]
    public void ConnectFailedMessage_NonVpnProject_HintsNetworkThenStop()
    {
        string msg = DatabaseProviderBase.ConnectFailedMessage("Can't connect to server", requiresVpn: false);

        Assert.StartsWith("连接数据库失败: Can't connect to server", msg);
        Assert.Contains("网络", msg);
        Assert.Contains("停止重试", msg);
        Assert.DoesNotContain("VPN", msg);
    }

    // ───────── 驱动错误列表钩子（使用审计 T2） ─────────

    private sealed class StubProvider : DatabaseProviderBase
    {
        public override DatabaseType DatabaseType => DatabaseType.MySql;
        protected override DbConnection CreateConnection(string connectionString) => throw new NotSupportedException();
    }

    private sealed class FakeDbException(string message) : DbException(message);

    [Fact]
    public void GetVendorErrors_Base_ReturnsEmpty()
    {
        Assert.Empty(new StubProvider().GetVendorErrors(new FakeDbException("x")));
    }

    [Fact]
    public void GetVendorErrors_SqlServer_NonSqlException_ReturnsEmpty()
    {
        // SqlServerProvider 只认 SqlException：别的 DbException 不能被当成「带了错误号」
        Assert.Empty(new SqlServerProvider().GetVendorErrors(new FakeDbException("x")));
    }
}
