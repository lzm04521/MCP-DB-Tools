using McpDbTools.Server.Configuration;
using McpDbTools.Server.Database;

namespace McpDbTools.Tests;

/// <summary>
/// 环境实际信息采集的纯规则测试：指纹、总预算、新鲜度判定与失败分类。
/// 纯逻辑，不依赖真实数据库与文件系统（设计文档 6.1 / 5.3）。
/// </summary>
public class EnvironmentInfoRulesTests
{
    /// <summary>当前时间固定为**本地日期**的 12:30，避免测试在 UTC±N 机器上落到前一天（B4）。</summary>
    private static readonly DateTimeOffset Now = new(DateTime.Today.AddHours(12).AddMinutes(30));
    private const string Fingerprint = "0123456789abcdef";

    private static EnvironmentInfoRecord OkRecord(DateTimeOffset collectedAt, string fingerprint = Fingerprint)
        => new()
        {
            Project = "myproj",
            Environment = "Prod",
            Fingerprint = fingerprint,
            CollectedAt = collectedAt,
            Status = "ok",
            Facts = new Dictionary<string, string>(StringComparer.Ordinal) { ["ver"] = "13.0.1601.5" }
        };

    private static EnvironmentInfoRecord FailedRecord(DateTimeOffset collectedAt)
        => new()
        {
            Project = "myproj",
            Environment = "Prod",
            Fingerprint = Fingerprint,
            CollectedAt = collectedAt,
            Status = "failed",
            Error = EnvironmentInfoRules.CategoryConnectTimeout
        };

    [Fact]
    public void Fingerprint_IsStable_16HexChars_SensitiveToTypeAndSecret()
    {
        const string connectionString = "Server=db01.example;Database=erp;User Id=app;Password=P@ss";

        string first = EnvironmentInfoRules.Fingerprint(DatabaseType.SqlServer, connectionString);
        string second = EnvironmentInfoRules.Fingerprint(DatabaseType.SqlServer, connectionString);

        Assert.Equal(first, second);
        Assert.Equal(16, first.Length);
        Assert.Matches("^[0-9a-f]{16}$", first);
        // 类型或连接串任一字符变化都必须改变指纹
        Assert.NotEqual(first, EnvironmentInfoRules.Fingerprint(DatabaseType.MySql, connectionString));
        Assert.NotEqual(first, EnvironmentInfoRules.Fingerprint(
            DatabaseType.SqlServer, "Server=db01.example;Database=erp;User Id=app;Password=P@ss2"));
        // 指纹只输出哈希，不含连接串片段
        Assert.DoesNotContain("P@ss", first);
        Assert.DoesNotContain("Server", first);
    }

    [Fact]
    public void TotalBudget_EqualsConnectTimeoutPlusStatementBudget()
    {
        Assert.Equal(TimeSpan.FromSeconds(30), EnvironmentInfoRules.TotalBudget(15, TimeSpan.FromSeconds(15)));
    }

    [Fact]
    public void Thresholds_ArePinnedToDesignDocument()
    {
        // 阈值是设计文档 6.3 / 9 的硬约束，改动必须是有意识的（B2）
        Assert.Equal(TimeSpan.FromSeconds(15), EnvironmentInfoRules.StatementBudget);
        Assert.Equal(TimeSpan.FromSeconds(30), EnvironmentInfoRules.TotalBudget(15, EnvironmentInfoRules.StatementBudget));
        Assert.Equal(4, EnvironmentInfoRules.MaxParallelProbes);
        Assert.Equal(16, EnvironmentInfoRules.ProbeMaxRows);
        Assert.Equal(TimeSpan.FromMinutes(30), EnvironmentInfoRules.FailureBackoff);
    }

    [Fact]
    public void Evaluate_NoRecord_ReturnsPendingAndRefreshes()
    {
        EnvironmentInfoDecision decision = EnvironmentInfoRules.Evaluate(null, Fingerprint, Now);

        Assert.Equal(EnvironmentInfoStatus.Pending, decision.View.Status);
        Assert.True(decision.ShouldRefresh);
        Assert.Empty(decision.View.Facts);
        Assert.Null(decision.View.CollectedAt);
    }

    [Fact]
    public void Evaluate_FingerprintChanged_ReturnsPending_AndHidesOldRecord()
    {
        EnvironmentInfoRecord record = OkRecord(Now.AddMinutes(-5), "aaaaaaaaaaaaaaaa");

        EnvironmentInfoDecision decision = EnvironmentInfoRules.Evaluate(record, Fingerprint, Now);

        Assert.Equal(EnvironmentInfoStatus.Pending, decision.View.Status);
        Assert.Empty(decision.View.Facts);
        Assert.Null(decision.View.CollectedAt);
        Assert.Null(decision.View.Error);
        Assert.Empty(decision.View.Partial);
        Assert.True(decision.ShouldRefresh);
    }

    [Fact]
    public void Evaluate_OkCollectedToday_NoRefresh()
    {
        EnvironmentInfoRecord record = OkRecord(Now.AddMinutes(-5));

        EnvironmentInfoDecision decision = EnvironmentInfoRules.Evaluate(record, Fingerprint, Now);

        Assert.Equal(EnvironmentInfoStatus.Ok, decision.View.Status);
        Assert.False(decision.ShouldRefresh);
        Assert.Equal(record.CollectedAt, decision.View.CollectedAt);
        Assert.Equal("13.0.1601.5", decision.View.Facts["ver"]);
    }

    [Fact]
    public void Evaluate_OkCollectedYesterday_RefreshesButStillShowsRecord()
    {
        EnvironmentInfoRecord record = OkRecord(Now.AddDays(-1));

        EnvironmentInfoDecision decision = EnvironmentInfoRules.Evaluate(record, Fingerprint, Now);

        Assert.Equal(EnvironmentInfoStatus.Ok, decision.View.Status);
        Assert.True(decision.ShouldRefresh);
        KeyValuePair<string, string> fact = Assert.Single(decision.View.Facts);
        Assert.Equal("ver", fact.Key);
        Assert.Equal("13.0.1601.5", fact.Value);
        Assert.Equal(record.CollectedAt, decision.View.CollectedAt);
    }

    [Fact]
    public void Evaluate_PartialCollectedToday_TreatedAsCompleted()
    {
        EnvironmentInfoRecord record = OkRecord(Now.AddHours(-2));
        record.Status = "partial";
        record.Partial.Add("role:无权限");

        EnvironmentInfoDecision decision = EnvironmentInfoRules.Evaluate(record, Fingerprint, Now);

        Assert.Equal(EnvironmentInfoStatus.Partial, decision.View.Status);
        Assert.False(decision.ShouldRefresh);
        Assert.Equal(new[] { "role:无权限" }, decision.View.Partial);
    }

    [Fact]
    public void Evaluate_FailedWithinBackoff_NoRefresh()
    {
        EnvironmentInfoRecord record = FailedRecord(Now.AddMinutes(-29));

        EnvironmentInfoDecision decision = EnvironmentInfoRules.Evaluate(record, Fingerprint, Now);

        Assert.Equal(EnvironmentInfoStatus.Failed, decision.View.Status);
        Assert.False(decision.ShouldRefresh);
        Assert.Equal(EnvironmentInfoRules.CategoryConnectTimeout, decision.View.Error);
        Assert.Equal(record.CollectedAt, decision.View.CollectedAt);
    }

    [Fact]
    public void Evaluate_FailedAfterBackoff_Refreshes()
    {
        EnvironmentInfoRecord record = FailedRecord(Now.AddMinutes(-31));

        EnvironmentInfoDecision decision = EnvironmentInfoRules.Evaluate(record, Fingerprint, Now);

        Assert.Equal(EnvironmentInfoStatus.Failed, decision.View.Status);
        Assert.True(decision.ShouldRefresh);
        Assert.Equal(EnvironmentInfoRules.CategoryConnectTimeout, decision.View.Error);
    }

    [Fact]
    public void Evaluate_FailedExactlyAtBackoff_Refreshes()
    {
        // 恰好满 30 分钟视为退避结束
        EnvironmentInfoRecord record = FailedRecord(Now.AddMinutes(-30));

        EnvironmentInfoDecision decision = EnvironmentInfoRules.Evaluate(record, Fingerprint, Now);

        Assert.True(decision.ShouldRefresh);
    }

    [Fact]
    public void Evaluate_FailedWithFutureTimestamp_TreatedAsWithinBackoff()
    {
        // 时钟回拨：记录时间比 now 新，时长为负，按不足 30 分钟处理
        EnvironmentInfoRecord record = FailedRecord(Now.AddMinutes(5));

        EnvironmentInfoDecision decision = EnvironmentInfoRules.Evaluate(record, Fingerprint, Now);

        Assert.Equal(EnvironmentInfoStatus.Failed, decision.View.Status);
        Assert.False(decision.ShouldRefresh);
    }

    [Fact]
    public void Evaluate_UnknownStatus_TreatedAsFailed()
    {
        EnvironmentInfoRecord record = OkRecord(Now.AddMinutes(-1));
        record.Status = "";

        EnvironmentInfoDecision decision = EnvironmentInfoRules.Evaluate(record, Fingerprint, Now);

        Assert.Equal(EnvironmentInfoStatus.Failed, decision.View.Status);
        Assert.False(decision.ShouldRefresh);
    }

    [Fact]
    public void Evaluate_CrossLocalMidnight_IsStale()
    {
        DateTime todayStart = DateTime.Today;
        DateTimeOffset now = new(todayStart.AddMinutes(1));
        EnvironmentInfoRecord record = OkRecord(new DateTimeOffset(todayStart.AddMinutes(-1)));

        EnvironmentInfoDecision decision = EnvironmentInfoRules.Evaluate(record, Fingerprint, now);

        Assert.Equal(EnvironmentInfoStatus.Ok, decision.View.Status);
        Assert.True(decision.ShouldRefresh);
    }

    [Theory]
    [InlineData("QUERY_CONNECT_TIMEOUT", null, true, "连接超时")]
    [InlineData("QUERY_TIMEOUT", null, true, "采集超时")]
    [InlineData("QUERY_ERROR", "查询执行错误: ORA-00942: table or view does not exist", false, "无权限")]
    [InlineData("QUERY_ERROR", "查询执行错误: The SELECT permission was denied.", false, "无权限")]
    [InlineData("QUERY_ERROR", "查询执行错误: Couldn't connect to server", true, "连不上")]
    [InlineData("QUERY_ERROR", "查询执行错误: ORA-12154: TNS:could not resolve the connect identifier", true, "连不上")]
    [InlineData("QUERY_ERROR", "查询执行错误: Access denied for user 'x'@'h'", true, "连不上")]
    [InlineData("QUERY_ERROR", "查询执行错误: ORA-01017: invalid username/password; logon denied", true, "连不上")]
    [InlineData("QUERY_ERROR", "查询执行错误: syntax error", true, "失败")]
    [InlineData("QUERY_ERROR", "查询执行错误: Couldn't connect to server", false, "失败")] // 可选组的连接失败不叫"连不上"
    [InlineData("SQL_BLOCKED", "blocked", true, "失败")]
    [InlineData("QUERY_CONNECT_FAILED", null, true, "连不上")]   // 错误码本身就是建连失败的确定信号，不看报错文案
    [InlineData("QUERY_CONNECT_FAILED", null, false, "失败")]   // 可选组的连接失败不叫"连不上"
    [InlineData("QUERY_CONNECT_FAILED", "连接数据库失败: permission denied for database x", true, "无权限")] // 权限关键字优先：能连上但没权限，不归"连不上"
    public void ClassifyFailure_MapsErrorCodeAndMessage(string? code, string? error, bool required, string expected)
    {
        Assert.Equal(expected, EnvironmentInfoRules.ClassifyFailure(code, error, required));
    }
}
