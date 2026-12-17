using McpDbTools.Server.Configuration;
using McpDbTools.Server.Database;
using Microsoft.Extensions.Logging.Abstractions;
using DatabaseType = McpDbTools.Server.Configuration.DatabaseType;

namespace McpDbTools.Tests;

/// <summary>
/// 执行阶段"取消类 DbException"的归类（doc/20261217-bug报告）：ODP.NET 在令牌取消后抛的是 OracleException ORA-01013，
/// 不是 OperationCanceledException。旧实现把它落成 QUERY_ERROR「查询执行错误: ORA-01013」，审计里因此看不出是超时还是客户端中断。
/// 现在按令牌状态归到 QUERY_TIMEOUT / 客户端取消。用脚本化假 ADO.NET 走基类真实执行路径。
/// </summary>
public class ProviderCancelClassificationTests
{
    /// <summary>测试库配置（ProviderSessionRecoveryTests 共用）：MySql 类型、可写，超时秒数可调。</summary>
    internal static ResolvedDatabase MakeDb(int timeoutSeconds = 30) => new()
    {
        ProjectName = "myproj",
        Environment = "demo",
        RequiresVpn = true,
        Type = DatabaseType.MySql,
        ConnectionString = "cs",
        DatabaseName = null,
        IsProduction = false,
        AllowWrite = true,
        BlockFuzzyMatch = false,
        MaxRows = 1000,
        CommandTimeout = timeoutSeconds,
        ReadCommandTimeout = timeoutSeconds,
        MaxPoolSize = 100,
        ConnectTimeoutSeconds = 15,
        MaxConcurrency = 4,
        MaxConcurrencyWaitSeconds = 30,
        DisabledKeywords = new HashSet<string>()
    };

    /// <summary>按顺序消费步骤的 provider；脚本用完后一律正常完成。</summary>
    private static ScriptedProvider Provider(params FakeStep[] steps)
    {
        var queue = new Queue<FakeStep>(steps);
        return new ScriptedProvider(NullLogger.Instance, (_, _) => queue.Count > 0 ? queue.Dequeue() : FakeStep.Reader);
    }

    // ───────── 工具自己的超时定时器到点，驱动以 DbException 报告取消 → QUERY_TIMEOUT ─────────

    [Fact]
    public async Task ExecuteQueryAsync_TimerFired_DriverReportsCancelAsDbException_ReturnsQueryTimeout()
    {
        ScriptedProvider provider = Provider(FakeStep.CancelWhenTokenCanceled);

        QueryResult r = await provider.ExecuteQueryAsync("myproj", MakeDb(timeoutSeconds: 1), "SELECT 1", 10, CancellationToken.None);

        Assert.Equal("QUERY_TIMEOUT", r.ErrorCode);
        Assert.Equal(DatabaseProviderBase.QueryTimeoutMessage(1), r.Error);
    }

    [Fact]
    public async Task ExecuteNonQueryAsync_TimerFired_DriverReportsCancelAsDbException_ReturnsQueryTimeout()
    {
        ScriptedProvider provider = Provider(FakeStep.CancelWhenTokenCanceled);

        QueryResult r = await provider.ExecuteNonQueryAsync("myproj", MakeDb(timeoutSeconds: 1), "UPDATE t SET a = 1", CancellationToken.None);

        Assert.Equal("QUERY_TIMEOUT", r.ErrorCode);
        Assert.Equal(DatabaseProviderBase.WriteTimeoutMessage(1), r.Error);
    }

    [Fact]
    public async Task ExecuteSchemaQueryAsync_TimerFired_DriverReportsCancelAsDbException_ReturnsQueryTimeout()
    {
        ScriptedProvider provider = Provider(FakeStep.CancelWhenTokenCanceled);

        QueryResult r = await provider.ExecuteSchemaQueryAsync("myproj", MakeDb(timeoutSeconds: 1),
            SchemaDialects.TablesLikeSql(DatabaseType.MySql), "ORD%", CancellationToken.None);

        Assert.Equal("QUERY_TIMEOUT", r.ErrorCode);
        Assert.Equal(DatabaseProviderBase.QueryTimeoutMessage(1), r.Error);
    }

    [Fact]
    public async Task GetSchemaAsync_TimerFired_DriverReportsCancelAsDbException_ReturnsQueryTimeoutSection()
    {
        ScriptedProvider provider = Provider(FakeStep.CancelWhenTokenCanceled);

        IReadOnlyList<SchemaSection> sections = await provider.GetSchemaAsync("myproj", MakeDb(timeoutSeconds: 1), "ORDERS", CancellationToken.None);

        SchemaSection section = Assert.Single(sections);
        Assert.Equal("columns", section.Name); // 段名是出错的那一段
        Assert.Equal("QUERY_TIMEOUT", section.Result.ErrorCode);
        Assert.Equal(DatabaseProviderBase.QueryTimeoutMessage(1), section.Result.Error);
    }

    // ───────── 调用方取消，驱动以 DbException 报告取消 → 与抛 OperationCanceledException 等价 ─────────

    [Theory]
    [InlineData("query")]
    [InlineData("write")]
    [InlineData("schemaQuery")]
    [InlineData("schemaSections")]
    public async Task ExternalCanceled_DriverReportsDbException_ThrowsOperationCanceled(string path)
    {
        var provider = new ScriptedProvider(NullLogger.Instance, (_, _) => FakeStep.CancelWhenTokenCanceled);
        using var cts = new CancellationTokenSource();
        provider.OnExecuting = cts.Cancel; // 命令开始执行后调用方才取消，建连阶段不受影响
        ResolvedDatabase db = MakeDb();

        Task task = path switch
        {
            "query" => provider.ExecuteQueryAsync("myproj", db, "SELECT 1", 10, cts.Token),
            "write" => provider.ExecuteNonQueryAsync("myproj", db, "UPDATE t SET a = 1", cts.Token),
            "schemaQuery" => provider.ExecuteSchemaQueryAsync("myproj", db, SchemaDialects.TablesLikeSql(DatabaseType.MySql), "ORD%", cts.Token),
            _ => provider.GetSchemaAsync("myproj", db, "ORDERS", cts.Token)
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
    }

    // ───────── 与取消无关的驱动报错：归类不变 ─────────

    [Fact]
    public async Task ExecuteQueryAsync_PlainDbException_StaysQueryError()
    {
        ScriptedProvider provider = Provider(FakeStep.PlainError);

        QueryResult r = await provider.ExecuteQueryAsync("myproj", MakeDb(), "SELECT 1", 10, CancellationToken.None);

        Assert.Equal("QUERY_ERROR", r.ErrorCode);
        Assert.StartsWith("查询执行错误: ", r.Error);
    }
}
