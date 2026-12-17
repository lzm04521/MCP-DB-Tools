using McpDbTools.Server.Database;
using Microsoft.Extensions.Logging;
using static McpDbTools.Tests.ProviderCancelClassificationTests;
using DatabaseType = McpDbTools.Server.Configuration.DatabaseType;

namespace McpDbTools.Tests;

/// <summary>
/// Oracle 会话异常自愈（doc/20261217-bug报告）：工具没有请求取消、驱动却报告语句被取消（ORA-01013）时，
/// 读路径丢弃该环境的连接池并用新连接重试一次；写路径只丢弃不重试；超时与客户端取消不得触发自愈。
/// 自愈事件只记文件日志、不写审计。用脚本化假 ADO.NET 走基类真实执行路径（ScriptedProvider）。
/// </summary>
public class ProviderSessionRecoveryTests
{
    private const string SelectSql = "SELECT 1";

    private static (ScriptedProvider Provider, CapturingLogger<ScriptedProvider> Logger) Provider(Func<int, int, FakeStep> script)
    {
        var logger = new CapturingLogger<ScriptedProvider>();
        return (new ScriptedProvider(logger, script), logger);
    }

    /// <summary>第 0 个连接的首条命令会话异常，其余正常。</summary>
    private static FakeStep FaultOnceOnFirstConnection(int connectionIndex, int commandIndex)
        => connectionIndex == 0 && commandIndex == 0 ? FakeStep.CancelError : FakeStep.Reader;

    // ───────── 读路径：丢弃连接池 + 用新连接重试一次 ─────────

    [Fact]
    public async Task ExecuteQueryAsync_SessionFault_DiscardsAndRetriesOnce_ThenSucceeds()
    {
        var (provider, logger) = Provider(FaultOnceOnFirstConnection);

        QueryResult r = await provider.ExecuteQueryAsync("myproj", MakeDb(), SelectSql, 10, CancellationToken.None);

        Assert.True(r.Success);
        Assert.Equal(2, provider.Attempts);
        Assert.Equal(2, provider.ConnectionsCreated); // 重试用的是新连接
        Assert.Equal(1, provider.Discarded);
        // 丢弃的是出错的那条连接本身（驱动的清池要靠它定位连接池），不是另建的连接
        Assert.Same(provider.LastFailing, provider.LastDiscarded);
        // 自愈事件只进日志（Warning），带上项目/环境
        Assert.Equal(1, logger.Count("myproj/demo"));
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("用新连接重试一次", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExecuteQueryAsync_SessionFaultTwice_ReturnsSessionFault_AfterExactlyTwoAttempts()
    {
        var (provider, logger) = Provider((_, _) => FakeStep.CancelError);

        QueryResult r = await provider.ExecuteQueryAsync("myproj", MakeDb(), SelectSql, 10, CancellationToken.None);

        Assert.False(r.Success);
        Assert.Equal(ProviderFailureRules.SessionFaultCode, r.ErrorCode);
        Assert.Equal(ProviderFailureRules.ReadSessionFaultMessage(ScriptedProvider.CancelMessage), r.Error);
        Assert.Equal(2, provider.Attempts); // 只重试一次
        Assert.Equal(2, provider.Discarded);
        Assert.Equal(1, logger.Count("重试一次后仍失败"));
    }

    [Fact]
    public async Task ExecuteSchemaQueryAsync_SessionFault_RetriesOnce()
    {
        var (provider, logger) = Provider(FaultOnceOnFirstConnection);

        QueryResult r = await provider.ExecuteSchemaQueryAsync("myproj", MakeDb(),
            SchemaDialects.TablesLikeSql(DatabaseType.MySql), "ORD%", CancellationToken.None);

        Assert.True(r.Success);
        Assert.Equal(2, provider.Attempts);
        Assert.Equal(1, provider.Discarded);
        Assert.Equal(1, logger.Count("用新连接重试一次"));
    }

    [Fact]
    public async Task GetSchemaAsync_SessionFaultInFirstSection_RetriesWholeCall()
    {
        // 第一次尝试在第 1 段就短路返回；重试把三段全部重跑（1 + 3 = 4 条命令）
        var (provider, _) = Provider(FaultOnceOnFirstConnection);

        IReadOnlyList<SchemaSection> sections = await provider.GetSchemaAsync("myproj", MakeDb(), "ORDERS", CancellationToken.None);

        Assert.Equal(new[] { "columns", "indexes", "foreignKeys" }, sections.Select(s => s.Name).ToArray());
        Assert.All(sections, s => Assert.True(s.Result.Success));
        Assert.Equal(4, provider.Attempts);
        Assert.Equal(2, provider.ConnectionsCreated);
        Assert.Equal(1, provider.Discarded);
    }

    [Fact]
    public async Task GetSchemaAsync_SessionFaultTwice_ReturnsFailingSectionName()
    {
        var (provider, _) = Provider((_, _) => FakeStep.CancelError);

        IReadOnlyList<SchemaSection> sections = await provider.GetSchemaAsync("myproj", MakeDb(), "ORDERS", CancellationToken.None);

        SchemaSection section = Assert.Single(sections);
        Assert.Equal("columns", section.Name); // 出错的那一段
        Assert.Equal(ProviderFailureRules.SessionFaultCode, section.Result.ErrorCode);
        Assert.Equal(2, provider.Attempts);
    }

    // ───────── 写路径：丢弃连接池，但不自动重试 ─────────

    [Fact]
    public async Task ExecuteNonQueryAsync_SessionFault_Discards_WithoutRetry()
    {
        var (provider, logger) = Provider((_, _) => FakeStep.CancelError);

        QueryResult r = await provider.ExecuteNonQueryAsync("myproj", MakeDb(), "UPDATE t SET a = 1", CancellationToken.None);

        Assert.False(r.Success);
        Assert.Equal(ProviderFailureRules.SessionFaultCode, r.ErrorCode);
        Assert.Equal(ProviderFailureRules.WriteSessionFaultMessage(ScriptedProvider.CancelMessage), r.Error);
        Assert.Equal(1, provider.Attempts); // 写语句可能已经生效，不重发
        Assert.Equal(1, provider.Discarded);
        Assert.Equal(1, logger.Count("写操作不自动重试"));
    }

    // ───────── 不得触发自愈的情形 ─────────

    [Fact]
    public async Task ExecuteQueryAsync_Timeout_DoesNotRetry_OrDiscard()
    {
        // 超时定时器到点后驱动以 DbException 报告取消：这是超时，不是会话异常（Review Focus 1）
        var (provider, logger) = Provider((_, _) => FakeStep.CancelWhenTokenCanceled);

        QueryResult r = await provider.ExecuteQueryAsync("myproj", MakeDb(timeoutSeconds: 1), SelectSql, 10, CancellationToken.None);

        Assert.Equal("QUERY_TIMEOUT", r.ErrorCode);
        Assert.Equal(1, provider.Attempts);
        Assert.Equal(0, provider.Discarded);
        Assert.Equal(0, logger.Count("会话异常"));
    }

    [Fact]
    public async Task SessionFault_ThenCallerCancels_SecondAttemptDoesNotExecute()
    {
        // 首次失败后调用方取消：重试不得再发语句（Review Focus 4）
        var (provider, _) = Provider((_, _) => FakeStep.CancelError);
        using var cts = new CancellationTokenSource();
        provider.OnDiscard = cts.Cancel;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => provider.ExecuteQueryAsync("myproj", MakeDb(), SelectSql, 10, cts.Token));

        Assert.Equal(1, provider.Attempts);
        Assert.Equal(1, provider.ConnectionsCreated);
    }

    // ───────── 并发与耗时 ─────────

    [Fact]
    public async Task TwoConcurrentRequests_BothHitSessionFault_BothRecover()
    {
        // 两个请求同时在各自连接上遇到会话异常（栅栏对齐）：各自丢弃、各自用新连接恢复（Review Focus 2）
        var (provider, logger) = Provider((connectionIndex, _) => connectionIndex < 2 ? FakeStep.CancelError : FakeStep.Reader);
        provider.Gate = new Barrier(2);

        Task<QueryResult> first = provider.ExecuteQueryAsync("myproj", MakeDb(), SelectSql, 10, CancellationToken.None);
        Task<QueryResult> second = provider.ExecuteQueryAsync("myproj", MakeDb(), "SELECT 2", 10, CancellationToken.None);
        QueryResult[] results = await Task.WhenAll(first, second);

        Assert.All(results, r => Assert.True(r.Success));
        Assert.Equal(4, provider.Attempts);
        Assert.Equal(4, provider.ConnectionsCreated);
        Assert.Equal(2, provider.Discarded);
        Assert.Equal(2, logger.Count("用新连接重试一次"));
        Assert.Equal(0, logger.Count("重试一次后仍失败"));
    }

    [Fact]
    public async Task RecoveredQuery_ElapsedCoversBothAttempts()
    {
        var (provider, _) = Provider((connectionIndex, commandIndex) =>
            connectionIndex == 0 && commandIndex == 0 ? FakeStep.CancelErrorAfterDelay : FakeStep.Reader);
        provider.Delay = TimeSpan.FromMilliseconds(300);

        QueryResult r = await provider.ExecuteQueryAsync("myproj", MakeDb(), SelectSql, 10, CancellationToken.None);

        Assert.True(r.Success);
        Assert.True(r.ExecutionTimeMs >= 280, $"耗时应覆盖两次尝试，实际 {r.ExecutionTimeMs}ms");
    }

    // ───────── 丢弃连接本身失败 ─────────

    [Fact]
    public async Task DiscardFailure_DoesNotMaskSessionFault()
    {
        // 清池抛异常（如畸形连接串）：只记日志，不能盖掉原始的会话异常，也不能中断重试
        var (provider, logger) = Provider((_, _) => FakeStep.CancelError);
        provider.OnDiscard = () => throw new ArgumentException("bad connection string");

        QueryResult r = await provider.ExecuteQueryAsync("myproj", MakeDb(), SelectSql, 10, CancellationToken.None);

        Assert.Equal(ProviderFailureRules.SessionFaultCode, r.ErrorCode);
        Assert.Equal(2, provider.Attempts);
        Assert.Equal(2, logger.Count("丢弃连接失败"));
        Assert.Equal(1, logger.Count("重试一次后仍失败"));
    }

    // ───────── 连接归还时报错（坏会话最容易在归还时报错） ─────────

    [Fact]
    public async Task SessionFaultAndCloseFailure_StillRecovers()
    {
        // 第一个连接既会话异常、归还时又报错：归还时的报错只记日志，不能顶替会话异常，也不能打断重试
        var (provider, logger) = Provider(FaultOnceOnFirstConnection);
        provider.FailCloseFor = 0;

        QueryResult r = await provider.ExecuteQueryAsync("myproj", MakeDb(), SelectSql, 10, CancellationToken.None);

        Assert.True(r.Success);
        Assert.Equal(2, provider.Attempts);
        Assert.Equal(1, provider.Discarded);
        Assert.Equal(1, logger.Count("释放连接时数据库报错"));
    }

    [Fact]
    public async Task SessionFaultTwiceAndCloseFailure_ReturnsSessionFault_NotMasked()
    {
        var (provider, logger) = Provider((_, _) => FakeStep.CancelError);
        provider.FailCloseFor = 0;

        QueryResult r = await provider.ExecuteQueryAsync("myproj", MakeDb(), SelectSql, 10, CancellationToken.None);

        Assert.Equal(ProviderFailureRules.SessionFaultCode, r.ErrorCode);
        Assert.Equal(2, provider.Attempts);
        Assert.Equal(2, provider.Discarded);
        Assert.Equal(1, logger.Count("释放连接时数据库报错"));
    }

    [Fact]
    public async Task WriteSessionFaultAndCloseFailure_ReturnsSessionFault()
    {
        var (provider, _) = Provider((_, _) => FakeStep.CancelError);
        provider.FailCloseFor = 0;

        QueryResult r = await provider.ExecuteNonQueryAsync("myproj", MakeDb(), "UPDATE t SET a = 1", CancellationToken.None);

        Assert.Equal(ProviderFailureRules.SessionFaultCode, r.ErrorCode);
    }

    [Fact]
    public async Task SessionFaultAndNonDbCloseFailure_StillRecovers()
    {
        // 归还时抛的不一定是 DbException（也可能是 InvalidOperationException 之类）：同样不能顶替会话异常、打断重试
        var (provider, logger) = Provider(FaultOnceOnFirstConnection);
        provider.FailCloseFor = 0;
        provider.CloseFailureIsNotDbError = true;

        QueryResult r = await provider.ExecuteQueryAsync("myproj", MakeDb(), SelectSql, 10, CancellationToken.None);

        Assert.True(r.Success);
        Assert.Equal(1, logger.Count("释放连接时数据库报错"));
    }

    [Theory]
    [InlineData("query")]
    [InlineData("write")]
    public async Task CloseFailureAfterSuccess_IsLogged_NotAnError(string path)
    {
        // 语句已经成功执行完，归还连接时的报错不该把结果变成失败：只记日志
        var (provider, logger) = Provider((_, _) => FakeStep.Reader);
        provider.FailCloseFor = 0;

        QueryResult r = path == "query"
            ? await provider.ExecuteQueryAsync("myproj", MakeDb(), SelectSql, 10, CancellationToken.None)
            : await provider.ExecuteNonQueryAsync("myproj", MakeDb(), "UPDATE t SET a = 1", CancellationToken.None);

        Assert.True(r.Success);
        Assert.Equal(1, logger.Count("释放连接时数据库报错"));
    }

    // ───────── 计时口径 ─────────

    [Fact]
    public async Task ExecuteSchemaQueryAsync_SecondAttemptFailsToConnect_ElapsedIsZero()
    {
        // 第一次尝试会话异常（耗时约 60ms），重试在建连阶段就失败：
        // 单条元数据查询的耗时口径是「不含建连」，建连失败应记 0，而不是上一次尝试的耗时
        var (provider, _) = Provider((connectionIndex, commandIndex) =>
            connectionIndex == 0 && commandIndex == 0 ? FakeStep.CancelErrorAfterDelay : FakeStep.Reader);
        provider.Delay = TimeSpan.FromMilliseconds(60);
        provider.FailOpenFor = 1;

        QueryResult r = await provider.ExecuteSchemaQueryAsync("myproj", MakeDb(),
            SchemaDialects.TablesLikeSql(DatabaseType.MySql), "ORD%", CancellationToken.None);

        Assert.False(r.Success);
        Assert.Equal("QUERY_CONNECT_FAILED", r.ErrorCode);
        Assert.Equal(0, r.ExecutionTimeMs);
    }
}
