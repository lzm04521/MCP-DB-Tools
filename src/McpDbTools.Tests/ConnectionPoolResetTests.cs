using McpDbTools.Server.Configuration;
using McpDbTools.Server.Database;
using Oracle.ManagedDataAccess.Client;

namespace McpDbTools.Tests;

/// <summary>
/// 清池工具对"连接池尚未建立"与"畸形连接串"的处理（都不连库）。
/// 实测（2026-12-17；MySqlConnector 2.6.0 / SqlClient 7.0.1 / Npgsql 10.0.3 / ODP.NET 3.21.210）：
/// 池尚未建立时四种驱动都静默返回——ODP.NET 文档说找不到连接池会抛 InvalidOperationException，实际不抛，
/// 所以 Admin 的「重置连接池」没法区分「没有可清的东西」，成功只代表已执行、没出错；
/// 畸形连接串四种驱动都在构造连接对象时抛 ArgumentException，自愈路径与 Admin 路径都要兜住它
/// （畸形串真实可达：配置解析失败时保留原串）。
/// </summary>
public class ConnectionPoolResetTests
{
    private const string MalformedConnectionString = "not a connection string";

    /// <summary>随机串保证这个进程里从未为该连接串建过池。</summary>
    private static string FreshConnectionString(DatabaseType type)
    {
        string suffix = Guid.NewGuid().ToString("N");
        return type switch
        {
            DatabaseType.Oracle => $"User Id=demo;Password=demo;Data Source=pool-smoke-{suffix}",
            DatabaseType.PostgreSql => $"Host=pool-smoke-{suffix}.invalid;Database=demo;Username=demo;Password=demo",
            DatabaseType.MySql => $"Server=pool-smoke-{suffix}.invalid;Database=demo;User ID=demo;Password=demo",
            _ => $"Server=pool-smoke-{suffix}.invalid;Database=demo;User Id=demo;Password=demo;TrustServerCertificate=True"
        };
    }

    [Theory]
    [InlineData(DatabaseType.SqlServer)]
    [InlineData(DatabaseType.MySql)]
    [InlineData(DatabaseType.Oracle)]
    [InlineData(DatabaseType.PostgreSql)]
    public void ClearPool_PoolNeverCreated_DoesNotThrow(DatabaseType type)
    {
        Exception? ex = Record.Exception(() => ConnectionPoolReset.ClearPool(type, FreshConnectionString(type)));

        Assert.Null(ex);
    }

    [Theory]
    [InlineData(DatabaseType.SqlServer)]
    [InlineData(DatabaseType.MySql)]
    [InlineData(DatabaseType.Oracle)]
    [InlineData(DatabaseType.PostgreSql)]
    public void ClearPool_MalformedConnectionString_ThrowsArgumentException(DatabaseType type)
    {
        // 抛的是参数异常而不是别的：调用方不能只兜某一种异常类型
        Assert.ThrowsAny<ArgumentException>(() => ConnectionPoolReset.ClearPool(type, MalformedConnectionString));
    }

    [Fact]
    public void OracleProvider_DiscardConnection_OnNeverPooledConnection_DoesNotThrow()
    {
        // 自愈路径的生产实现把持有的连接对象直接交给驱动，不经 ConnectionString：ODP.NET 在连接打开后
        // 默认不再返回密码（Persist Security Info=false），拿它去定位连接池会落到另一个池键上、静默空转。
        // 这里只能验它对从未建过池的连接不抛；真实池上「坏会话归还即丢弃」要在真库上验
        var provider = new OracleProvider();

        Exception? ex = Record.Exception(
            () => provider.DiscardConnection(new OracleConnection(FreshConnectionString(DatabaseType.Oracle))));

        Assert.Null(ex);
    }
}
