using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using McpDbTools.Server.Configuration;
using McpDbTools.Server.Database;
using DatabaseType = McpDbTools.Server.Configuration.DatabaseType;

namespace McpDbTools.Tests;

/// <summary>
/// 建连阶段失败的归类（使用审计 T9）：驱动在建连阶段直接抛出的 DbException 返回 QUERY_CONNECT_FAILED 并提示停止重试，
/// 不再混进执行阶段的 QUERY_ERROR。建连兜底计时先触发的分支（QUERY_CONNECT_TIMEOUT）也在这里验（HangingConnection）。执行阶段的归类见 ProviderSchemaPlaceholderTests（用执行即抛的短路 fake 命令）。
/// </summary>
public class ConnectFailureTests
{
    private const string DriverMessage = "ORA-12154: TNS:could not resolve the connect identifier specified";
    private const string VpnHint = "——该环境需要 VPN：未连接请先连接 VPN 后重试一次；已连接仍失败说明是环境或配置问题，请停止重试并提示用户检查";

    private sealed class FakeDbException(string message) : DbException(message);

    /// <summary>连接对象建得出来、打不开——等价于驱动在 OpenAsync 里报错。</summary>
    private sealed class UnopenableConnection : DbConnection
    {
        // 基类的 ConnectionString 是「非空属性 + setter 带 [AllowNull]」：这里同样加 [AllowNull]，
        // 否则重写的可空性不匹配，会新增一条 CS8765 警告（写成 string? 则换出一条 CS8764）
        [AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;
        public override string Database => "fake";
        public override string DataSource => "fake";
        public override string ServerVersion => "0";
        public override ConnectionState State => ConnectionState.Closed;
        public override void ChangeDatabase(string databaseName) { }
        public override void Close() { }
        public override void Open() => throw new FakeDbException(DriverMessage);
        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotSupportedException();
        protected override DbCommand CreateDbCommand() => throw new NotSupportedException();
    }

    /// <summary>连接对象本身建不出来（驱动在创建连接时即报错）。</summary>
    private sealed class CreateThrowsProvider : DatabaseProviderBase
    {
        public override DatabaseType DatabaseType => DatabaseType.Oracle;
        protected override DbConnection CreateConnection(string connectionString) => throw new FakeDbException(DriverMessage);
    }

    /// <summary>连接对象建得出来、打不开。</summary>
    private sealed class OpenThrowsProvider : DatabaseProviderBase
    {
        public override DatabaseType DatabaseType => DatabaseType.Oracle;
        protected override DbConnection CreateConnection(string connectionString) => new UnopenableConnection();
    }

    /// <summary>连接一直挂起、直到传入的令牌被取消——等价于驱动没有自己的建连超时，只能靠基类的建连兜底计时砍断。</summary>
    private sealed class HangingConnection : DbConnection
    {
        // ConnectionString 的 [AllowNull] 理由同 UnopenableConnection
        [AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;
        public override string Database => "fake";
        public override string DataSource => "fake";
        public override string ServerVersion => "0";
        public override ConnectionState State => ConnectionState.Closed;
        public override void ChangeDatabase(string databaseName) { }
        public override void Close() { }
        public override void Open() => throw new InvalidOperationException("基类走 OpenAsync，不应调到这里");
        public override async Task OpenAsync(CancellationToken cancellationToken)
            => await Task.Delay(Timeout.Infinite, cancellationToken);
        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotSupportedException();
        protected override DbCommand CreateDbCommand() => throw new NotSupportedException();
    }

    /// <summary>连接对象建得出来，但一直打不开（挂起）。</summary>
    private sealed class HangingOpenProvider : DatabaseProviderBase
    {
        public override DatabaseType DatabaseType => DatabaseType.Oracle;
        protected override DbConnection CreateConnection(string connectionString) => new HangingConnection();
    }

    /// <summary>true = CreateConnection 抛，false = OpenAsync 抛。两处都算建连阶段。</summary>
    private static DatabaseProviderBase Provider(bool createThrows) =>
        createThrows ? new CreateThrowsProvider() : new OpenThrowsProvider();

    private static ResolvedDatabase MakeDb(bool requiresVpn = true, int connectTimeoutSeconds = 15) => new()
    {
        ProjectName = "erp",
        Environment = "dev",
        RequiresVpn = requiresVpn,
        Type = DatabaseType.Oracle,
        ConnectionString = "cs",
        DatabaseName = null,
        IsProduction = false,
        AllowWrite = false,
        BlockFuzzyMatch = false,
        MaxRows = 1000,
        CommandTimeout = 30,
        ReadCommandTimeout = 30,
        MaxPoolSize = 100,
        ConnectTimeoutSeconds = connectTimeoutSeconds,
        MaxConcurrency = 4,
        MaxConcurrencyWaitSeconds = 30,
        DisabledKeywords = new HashSet<string>()
    };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteQueryAsync_ConnectDbException_ReturnsConnectFailed(bool createThrows)
    {
        QueryResult r = await Provider(createThrows).ExecuteQueryAsync("erp", MakeDb(), "SELECT 1 FROM dual", 10, CancellationToken.None);

        Assert.False(r.Success);
        Assert.Equal("QUERY_CONNECT_FAILED", r.ErrorCode);
        Assert.Equal($"连接数据库失败: {DriverMessage}{VpnHint}", r.Error);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteNonQueryAsync_ConnectDbException_ReturnsConnectFailed(bool createThrows)
    {
        QueryResult r = await Provider(createThrows).ExecuteNonQueryAsync("erp", MakeDb(), "UPDATE t SET a = 1", CancellationToken.None);

        Assert.Equal("QUERY_CONNECT_FAILED", r.ErrorCode);
        Assert.Equal($"连接数据库失败: {DriverMessage}{VpnHint}", r.Error);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteSchemaQueryAsync_ConnectDbException_ReturnsConnectFailed(bool createThrows)
    {
        QueryResult r = await Provider(createThrows).ExecuteSchemaQueryAsync("erp", MakeDb(),
            SchemaDialects.TablesLikeSql(DatabaseType.Oracle), "ORD%", CancellationToken.None);

        Assert.Equal("QUERY_CONNECT_FAILED", r.ErrorCode);
        Assert.Equal($"连接数据库失败: {DriverMessage}{VpnHint}", r.Error);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetSchemaAsync_ConnectDbException_ReturnsConnectFailedSection(bool createThrows)
    {
        IReadOnlyList<SchemaSection> sections = await Provider(createThrows).GetSchemaAsync("erp", MakeDb(), null, CancellationToken.None);

        SchemaSection section = Assert.Single(sections);
        Assert.Equal("tables", section.Name); // 段名沿用现状
        Assert.Equal("QUERY_CONNECT_FAILED", section.Result.ErrorCode);
        Assert.Equal($"连接数据库失败: {DriverMessage}{VpnHint}", section.Result.Error);
    }

    [Fact]
    public async Task ExecuteQueryAsync_ConnectDbException_NonVpnProject_HintsNetwork()
    {
        QueryResult r = await Provider(createThrows: true).ExecuteQueryAsync("erp", MakeDb(requiresVpn: false), "SELECT 1 FROM dual", 10, CancellationToken.None);

        Assert.Equal(
            $"连接数据库失败: {DriverMessage}——疑似网络不通、数据库服务未启动或连接配置有误，请停止重试并提示用户检查",
            r.Error);
    }

    // ───────── 建连兜底计时先触发（QUERY_CONNECT_TIMEOUT） ─────────
    // 真实驱动几乎都在兜底计时之前自己报错（配置解析时驱动的建连超时被设成同一个值），
    // 本机也造不出一直挂起的连接，所以这个分支只能在这里验：ConnectTimeoutSeconds = 1，每条约 1 秒。
    // 只断言下限（兜底计时的 1 秒必然盖得住），不设上限。

    private const string ConnectTimeoutError = "连接超时（1 秒）——疑似 VPN 未连接，请停止重试并提示用户检查 VPN";

    [Fact]
    public async Task ExecuteQueryAsync_ConnectTimeoutFallback_ReturnsConnectTimeoutWithElapsed()
    {
        QueryResult r = await new HangingOpenProvider()
            .ExecuteQueryAsync("erp", MakeDb(connectTimeoutSeconds: 1), "SELECT 1 FROM dual", 10, CancellationToken.None);

        Assert.Equal("QUERY_CONNECT_TIMEOUT", r.ErrorCode);
        Assert.Equal(ConnectTimeoutError, r.Error);
        Assert.True(r.ExecutionTimeMs >= 900, $"实际 {r.ExecutionTimeMs}ms");
    }

    [Fact]
    public async Task ExecuteNonQueryAsync_ConnectTimeoutFallback_ReturnsConnectTimeoutWithElapsed()
    {
        QueryResult r = await new HangingOpenProvider()
            .ExecuteNonQueryAsync("erp", MakeDb(connectTimeoutSeconds: 1), "UPDATE t SET a = 1", CancellationToken.None);

        Assert.Equal("QUERY_CONNECT_TIMEOUT", r.ErrorCode);
        Assert.Equal(ConnectTimeoutError, r.Error);
        Assert.True(r.ExecutionTimeMs >= 900, $"实际 {r.ExecutionTimeMs}ms");
    }

    [Fact]
    public async Task ExecuteSchemaQueryAsync_ConnectTimeoutFallback_ReturnsConnectTimeoutElapsedStaysZero()
    {
        QueryResult r = await new HangingOpenProvider().ExecuteSchemaQueryAsync("erp", MakeDb(connectTimeoutSeconds: 1),
            SchemaDialects.TablesLikeSql(DatabaseType.Oracle), "ORD%", CancellationToken.None);

        Assert.Equal("QUERY_CONNECT_TIMEOUT", r.ErrorCode);
        Assert.Equal(ConnectTimeoutError, r.Error);
        Assert.Equal(0, r.ExecutionTimeMs); // 这个方法的计时从建连成功之后才开始，建连超时时还没开始（见方法 summary）
    }

    [Fact]
    public async Task GetSchemaAsync_ConnectTimeoutFallback_ReturnsConnectTimeoutSectionWithElapsed()
    {
        IReadOnlyList<SchemaSection> sections =
            await new HangingOpenProvider().GetSchemaAsync("erp", MakeDb(connectTimeoutSeconds: 1), "ORDERS", CancellationToken.None);

        SchemaSection section = Assert.Single(sections);
        Assert.Equal("tables", section.Name);
        Assert.Equal("QUERY_CONNECT_TIMEOUT", section.Result.ErrorCode);
        Assert.Equal(ConnectTimeoutError, section.Result.Error);
        Assert.True(section.Result.ExecutionTimeMs >= 900, $"实际 {section.Result.ExecutionTimeMs}ms");
    }

    [Fact]
    public async Task ExternalCancellation_StillPropagates()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // 调用方已取消：建连阶段的取消原样上抛，不包装成任何失败结果
        // 新增的建连分支 catch (DbException ex) when (!connected) 在类型上就接不到取消异常；这条真正防的是
        // 前面那个 catch (OperationCanceledException) { throw; } 分支被删掉或改成包装成失败结果
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Provider(createThrows: false).ExecuteQueryAsync("erp", MakeDb(), "SELECT 1 FROM dual", 10, cts.Token));
    }
}
