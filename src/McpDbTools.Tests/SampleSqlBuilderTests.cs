using McpDbTools.Server.Configuration;
using McpDbTools.Server.Database;

namespace McpDbTools.Tests;

/// <summary>
/// 采样语句构造测试（使用审计 T7）：服务端限行、SQL Server 的 NOLOCK 提示可关。
/// </summary>
public class SampleSqlBuilderTests
{
    [Fact]
    public void SqlServer_TopN_WithNoLock()
        => Assert.Equal("SELECT TOP (3) * FROM dbo.T WITH (NOLOCK)", SampleSqlBuilder.Build(DatabaseType.SqlServer, "dbo.T", 3, noLock: true));

    [Fact]
    public void SqlServer_TopN_WithoutNoLock()
        => Assert.Equal("SELECT TOP (3) * FROM dbo.T", SampleSqlBuilder.Build(DatabaseType.SqlServer, "dbo.T", 3, noLock: false));

    [Theory]
    [InlineData(DatabaseType.Oracle, "SELECT * FROM APP.T WHERE ROWNUM <= 3")]
    [InlineData(DatabaseType.MySql, "SELECT * FROM APP.T LIMIT 3")]
    [InlineData(DatabaseType.PostgreSql, "SELECT * FROM APP.T LIMIT 3")]
    public void RowLimiting_PerDialect(DatabaseType type, string expected)
        => Assert.Equal(expected, SampleSqlBuilder.Build(type, "APP.T", 3, noLock: true)); // noLock 只对 SQL Server 有意义

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void NonPositiveRows_Throws(int rows)
        => Assert.Throws<ArgumentOutOfRangeException>(() => SampleSqlBuilder.Build(DatabaseType.Oracle, "T", rows, noLock: false));
}
