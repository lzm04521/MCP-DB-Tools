using System.Text.Json;
using McpDbTools.Server.Audit;
using McpDbTools.Server.Configuration;
using McpDbTools.Server.Database;
using McpDbTools.Server.Security;
using McpDbTools.Server.Tools;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace McpDbTools.Tests;

/// <summary>
/// db_query 的项目/环境解析逻辑测试（不连接真实数据库，覆盖 SQL 校验前的解析与错误码路径）。
/// </summary>
public class DbQueryToolTests : IDisposable
{
    private readonly string _tempDir;

    public DbQueryToolTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "mcpdbq-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    /// <summary>写临时 config.json 并构造 ConfigStore + DbQueryTool（audit 落临时 db，测试结束随目录删除）。</summary>
    private DbQueryTool CreateTool(string databasesJson)
    {
        string configPath = Path.Combine(_tempDir, "config.json");
        string json = $$"""{"databases":{{databasesJson}}}""";
        File.WriteAllText(configPath, json);

        using var loggerFactory = LoggerFactory.Create(_ => { });
        var options = Options.Create(new ConfigStoreOptions { ConfigPath = configPath });
        var store = new ConfigStore(
            loggerFactory.CreateLogger<ConfigStore>(),
            options);
        var audit = new AuditLogger(options, loggerFactory.CreateLogger<AuditLogger>(), new AuditCounter(options, loggerFactory.CreateLogger<AuditCounter>()));
        return new DbQueryTool(store, new SqlGuard(), new DatabaseProviderFactory(), audit, new QueryConcurrencyLimiter());
    }

    [Fact]
    public async Task ProjectNotFound_ReturnsProjectNotFoundCode()
    {
        var tool = CreateTool("""{"erp":{"defaultEnvironment":"prod","environments":{"prod":{"type":"sqlserver","connectionString":"cs"}}}}""");
        string text = await tool.ExecuteQuery("nope", "SELECT 1");

        Assert.StartsWith("FAIL PROJECT_NOT_FOUND", text);
    }

    [Fact]
    public async Task EnvironmentRequired_WhenNoDefaultAndNotSpecified()
    {
        // 无 defaultEnvironment，且未指定 environment
        var tool = CreateTool("""{"erp":{"environments":{"prod":{"type":"sqlserver","connectionString":"cs"}}}}""");
        string text = await tool.ExecuteQuery("erp", "SELECT 1");

        Assert.StartsWith("FAIL ENVIRONMENT_REQUIRED", text);
        Assert.Contains("prod", text); // 提示可用环境
    }

    [Fact]
    public async Task EnvironmentNotFound_ReturnsCode_AndListsAvailable()
    {
        var tool = CreateTool("""{"erp":{"defaultEnvironment":"prod","environments":{"prod":{"type":"sqlserver","connectionString":"cs"}}}}""");
        string text = await tool.ExecuteQuery("erp", "SELECT 1", environment: "staging");

        Assert.StartsWith("FAIL ENVIRONMENT_NOT_FOUND", text);
        Assert.Contains("prod", text);
    }

    [Fact]
    public async Task DefaultEnvironment_Used_WhenNotSpecified_ThenSqlGuardRuns()
    {
        // 不传 environment → 走 defaultEnvironment=prod → 解析成功后进入 SQL 校验，DROP 被拦截
        var tool = CreateTool("""{"erp":{"defaultEnvironment":"prod","environments":{"prod":{"type":"sqlserver","connectionString":"cs"}}}}""");
        string text = await tool.ExecuteQuery("erp", "DROP TABLE x");

        Assert.StartsWith("FAIL SQL_BLOCKED", text);
        Assert.Contains("@erp/prod", text); // 失败行回显解析后的环境
    }

    [Fact]
    public async Task ExplicitEnvironment_OverridesDefault()
    {
        // defaultEnvironment=test，但显式传 prod → 用 prod
        var tool = CreateTool("""{"erp":{"defaultEnvironment":"test","environments":{"test":{"type":"sqlserver","connectionString":"cs"},"prod":{"type":"sqlserver","connectionString":"cs"}}}}""");
        string text = await tool.ExecuteQuery("erp", "DROP TABLE x", environment: "prod");

        Assert.Contains("@erp/prod", text);
    }

    /// <summary>Stub provider：返回预设的 QueryResult，用于验证审计是否记录结果（绕过真实数据库）。</summary>
    private sealed class StubProvider : IDatabaseProvider
    {
        private readonly QueryResult _result;
        public StubProvider(QueryResult result, DatabaseType type)
        {
            _result = result;
            DatabaseType = type;
        }
        public DatabaseType DatabaseType { get; }
        // spy 标志：T6 路由测试断言"写语句→NonQuery、读语句→Query"用
        public bool ExecuteQueryCalled { get; private set; }
        public bool ExecuteNonQueryCalled { get; private set; }
        // spy：记录 provider 实际收到的 SQL 与 maxRows（offset 拼接/dryRun 变换断言用）
        public string? LastSql { get; private set; }
        public int LastMaxRows { get; private set; }
        // P1 错误自愈断言用：记录元数据辅助查询 (sql, value)，可注入按 sql 路由的返回结果
        public List<(string Sql, string Value)> SchemaCalls { get; } = new();
        // P1 错误自愈带用户断言用：记录带 owner 的辅助查询（仍走同一个 SchemaQueryHandler）
        public List<(string Sql, string Value, string? Owner)> SchemaOwnerCalls { get; } = new();
        public Func<string, string, QueryResult>? SchemaQueryHandler { get; set; }
        public Task<QueryResult> ExecuteSchemaQueryAsync(string project, ResolvedDatabase db, string sql, string paramValue, CancellationToken ct)
        {
            SchemaCalls.Add((sql, paramValue));
            return Task.FromResult(SchemaQueryHandler is not null
                ? SchemaQueryHandler(sql, paramValue)
                : QueryResult.Fail(project, db.Type.ToString(), "stub 未配置 SchemaQueryHandler", "QUERY_ERROR"));
        }
        public Task<QueryResult> ExecuteQueryAsync(string project, ResolvedDatabase db, string sql, int maxRows, CancellationToken ct)
        {
            ExecuteQueryCalled = true;
            LastSql = sql;
            LastMaxRows = maxRows;
            return Task.FromResult(_result);
        }
        public Task<QueryResult> ExecuteNonQueryAsync(string project, ResolvedDatabase db, string sql, CancellationToken ct)
        {
            ExecuteNonQueryCalled = true;
            LastSql = sql;
            return Task.FromResult(_result);
        }
        public Task<(bool Success, long ElapsedMs, string? Error)> TestConnectionAsync(string connectionString, int timeoutSeconds, CancellationToken ct)
            => Task.FromResult<(bool, long, string?)>((true, 0, null));
        public Task<IReadOnlyList<SchemaSection>> GetSchemaAsync(string project, ResolvedDatabase db, string? table, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<SchemaSection>>(new List<SchemaSection>());
        public Task<IReadOnlyList<SchemaSection>> GetSchemaAsync(string project, ResolvedDatabase db, string? table, string? owner, CancellationToken ct)
            => GetSchemaAsync(project, db, table, ct);
        public Task<QueryResult> ExecuteSchemaQueryAsync(string project, ResolvedDatabase db, string sql, string paramValue, string? owner, CancellationToken ct)
        {
            // 先记带用户的调用，再委托原签名：两个列表都要有这一条（断言一次 owner 调用 = 一次实际查询）
            SchemaOwnerCalls.Add((sql, paramValue, owner));
            return ExecuteSchemaQueryAsync(project, db, sql, paramValue, ct);
        }
        public Task<QueryResult> ExplainAsync(string project, ResolvedDatabase db, string sql, CancellationToken ct)
            => Task.FromResult(_result);
    }

    /// <summary>构造带开关控制 + stub provider 的工具：switchOn 控制 AuditRecordResults。</summary>
    private (DbQueryTool tool, AuditLogger audit) CreateToolWithSwitch(bool switchOn, QueryResult stubResult)
    {
        string configPath = Path.Combine(_tempDir, "config.json");
        string maintenance = switchOn
            ? "\"maintenance\":{\"auditRecordResults\":true}"
            : "\"maintenance\":{\"auditRecordResults\":false}";
        string json = "{\"databases\":{\"erp\":{\"defaultEnvironment\":\"prod\",\"environments\":{\"prod\":{\"type\":\"sqlserver\",\"connectionString\":\"cs\"}}}}," + maintenance + "}";
        File.WriteAllText(configPath, json);

        using var loggerFactory = LoggerFactory.Create(_ => { });
        var options = Options.Create(new ConfigStoreOptions { ConfigPath = configPath });
        var store = new ConfigStore(loggerFactory.CreateLogger<ConfigStore>(), options);
        var audit = new AuditLogger(options, loggerFactory.CreateLogger<AuditLogger>(), new AuditCounter(options, loggerFactory.CreateLogger<AuditCounter>()));
        // stub provider 只挂 sqlserver 类型
        var factory = new DatabaseProviderFactory(
            new Dictionary<DatabaseType, IDatabaseProvider>
            {
                [DatabaseType.SqlServer] = new StubProvider(stubResult, DatabaseType.SqlServer)
            });
        return (new DbQueryTool(store, new SqlGuard(), factory, audit, new QueryConcurrencyLimiter()), audit);
    }

    /// <summary>Stub 注入版 helper：databasesJson 参数化配置，stub 按其类型挂载；用于 offset/dryRun 断言 provider 收到的 SQL 与 maxRows。</summary>
    private (DbQueryTool tool, StubProvider stub) CreateToolWithStub(StubProvider stub, string databasesJson)
    {
        string configPath = Path.Combine(_tempDir, "config.json");
        File.WriteAllText(configPath, $$"""{"databases":{{databasesJson}}}""");
        using var loggerFactory = LoggerFactory.Create(_ => { });
        var options = Options.Create(new ConfigStoreOptions { ConfigPath = configPath });
        var store = new ConfigStore(loggerFactory.CreateLogger<ConfigStore>(), options);
        var audit = new AuditLogger(options, loggerFactory.CreateLogger<AuditLogger>(), new AuditCounter(options, loggerFactory.CreateLogger<AuditCounter>()));
        var factory = new DatabaseProviderFactory(
            new Dictionary<DatabaseType, IDatabaseProvider> { [stub.DatabaseType] = stub });
        return (new DbQueryTool(store, new SqlGuard(), factory, audit, new QueryConcurrencyLimiter()), stub);
    }

    [Fact]
    public async Task DbQuery_LogsResult_WhenSwitchOn()
    {
        var stubOk = new QueryResult
        {
            Success = true,
            Columns = new List<string> { "id", "name" },
            Rows = new List<object?[]> { new object?[] { 1, "a" } },
            RowCount = 1
        };
        var (tool, audit) = CreateToolWithSwitch(true, stubOk);
        using (audit)
        {
            await tool.ExecuteQuery("erp", "SELECT id, name FROM t");
            audit.Flush();

            // 验证主表有记录 + 子表有 result_json
            var page = audit.Query(new AuditLogQuery());
            AuditEntry entry = Assert.Single(page.Items);
            Assert.True(entry.Success);
            string? resultJson = audit.GetResultJson(entry.Id);
            Assert.NotNull(resultJson);
            Assert.Contains("\"columns\"", resultJson);
            Assert.Contains("\"rows\"", resultJson);
            Assert.Contains("id", resultJson);
        }
    }

    [Fact]
    public async Task DbQuery_SkipsResult_WhenSwitchOff()
    {
        var stubOk = new QueryResult
        {
            Success = true,
            Columns = new List<string> { "id" },
            Rows = new List<object?[]> { new object?[] { 1 } },
            RowCount = 1
        };
        var (tool, audit) = CreateToolWithSwitch(false, stubOk);
        using (audit)
        {
            await tool.ExecuteQuery("erp", "SELECT id FROM t");
            audit.Flush();

            var page = audit.Query(new AuditLogQuery());
            AuditEntry entry = Assert.Single(page.Items);
            Assert.True(entry.Success);
            // 开关关 → 子表无记录
            Assert.Null(audit.GetResultJson(entry.Id));
        }
    }

    [Fact]
    public async Task DbQuery_SkipsResult_WhenFailed()
    {
        // 开关 on，但 provider 返回失败 → 不记录结果
        var stubFail = new QueryResult
        {
            Success = false,
            Error = "boom",
            ErrorCode = "X"
        };
        var (tool, audit) = CreateToolWithSwitch(true, stubFail);
        using (audit)
        {
            await tool.ExecuteQuery("erp", "SELECT 1");
            audit.Flush();

            var page = audit.Query(new AuditLogQuery());
            AuditEntry entry = Assert.Single(page.Items);
            Assert.False(entry.Success);
            Assert.Null(audit.GetResultJson(entry.Id));
        }
    }

    /// <summary>单行单列结果，定位三件套与 BuildToolWithSpyProvider 一致（text 状态行依赖）。</summary>
    private static QueryResult OneRow()
        => QueryResult.Ok("erp", "SqlServer", new List<string> { "c" }, new List<object?[]> { new object?[] { "x" } }, 1000, false, 1, "dev");

    private const string FuzzyOn = """{"erp":{"defaultEnvironment":"dev","environments":{"dev":{"type":"sqlserver","connectionString":"cs","blockFuzzyMatch":true}}}}""";
    private const string FuzzyOff = """{"erp":{"defaultEnvironment":"dev","environments":{"dev":{"type":"sqlserver","connectionString":"cs"}}}}""";

    [Fact]
    public async Task BlockFuzzyMatch_On_RejectsLeadingWildcardLike_BeforeReachingProvider()
    {
        var (tool, spy) = CreateToolWithStub(new StubProvider(OneRow(), DatabaseType.SqlServer), FuzzyOn);

        string text = await tool.ExecuteQuery("erp", "SELECT c FROM t WHERE c LIKE '%x%'");

        Assert.StartsWith("FAIL FUZZY_MATCH_BLOCKED @erp/dev", text);
        Assert.False(spy.ExecuteQueryCalled);
    }

    [Fact]
    public async Task BlockFuzzyMatch_Off_LeadingWildcardLike_ReachesProvider()
    {
        // 默认关闭：存量环境行为不变
        var (tool, spy) = CreateToolWithStub(new StubProvider(OneRow(), DatabaseType.SqlServer), FuzzyOff);

        string text = await tool.ExecuteQuery("erp", "SELECT c FROM t WHERE c LIKE '%x%'");

        Assert.True(spy.ExecuteQueryCalled);
        Assert.StartsWith("OK 1 rows @erp/dev", text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BlockFuzzyMatch_On_RejectsWriteStatementWithLeadingWildcard(bool dryRun)
    {
        // 写语句同样扫表；dryRun 在拦截点之后，不能先返回 DRYRUN_UNSUPPORTED
        string writeEnv = """{"erp":{"defaultEnvironment":"dev","environments":{"dev":{"type":"sqlserver","connectionString":"cs","allowWrite":true,"blockFuzzyMatch":true}}}}""";
        var (tool, spy) = CreateToolWithStub(new StubProvider(OneRow(), DatabaseType.SqlServer), writeEnv);

        string text = await tool.ExecuteQuery("erp", "UPDATE t SET a = 1 WHERE c LIKE '%x%'", dryRun: dryRun);

        Assert.StartsWith("FAIL FUZZY_MATCH_BLOCKED @erp/dev", text);
        Assert.False(spy.ExecuteQueryCalled);
        Assert.False(spy.ExecuteNonQueryCalled);
    }

    [Fact]
    public async Task BlockFuzzyMatch_On_SqlGuardRejection_TakesPrecedence()
    {
        var (tool, spy) = CreateToolWithStub(new StubProvider(OneRow(), DatabaseType.SqlServer), FuzzyOn);

        string text = await tool.ExecuteQuery("erp", "SELECT * FROM t; DROP TABLE t");

        Assert.StartsWith("FAIL SQL_BLOCKED", text);
        Assert.False(spy.ExecuteQueryCalled);
    }

    [Fact]
    public async Task GuardFailure_ReturnsSqlBlocked()
    {
        // SQL 校验失败：DbQueryTool 调 SqlGuard 拦截 DROP，返回 SQL_BLOCKED
        var tool = CreateTool("""{"erp":{"defaultEnvironment":"prod","environments":{"prod":{"type":"sqlserver","connectionString":"cs"}}}}""");
        string text = await tool.ExecuteQuery("erp", "DROP TABLE x");
        Assert.StartsWith("FAIL SQL_BLOCKED", text);
    }

    /// <summary>构造带抛异常 stub provider 的工具：验证逃逸异常路径也记审计（阶段 3）。</summary>
    private (DbQueryTool tool, AuditLogger audit) CreateToolWithThrowingProvider(Exception toThrow, bool allowWrite = false)
    {
        string configPath = Path.Combine(_tempDir, "config.json");
        // allowWrite=true 时 prod 环境带 allowWrite：dryRun 只对写语句生效，要走到 provider 必须先过写权限
        string env = allowWrite
            ? "\"prod\":{\"type\":\"sqlserver\",\"connectionString\":\"cs\",\"allowWrite\":true}"
            : "\"prod\":{\"type\":\"sqlserver\",\"connectionString\":\"cs\"}";
        string json = "{\"databases\":{\"erp\":{\"defaultEnvironment\":\"prod\",\"environments\":{" + env + "}}},\"maintenance\":{\"auditRecordResults\":true}}";
        File.WriteAllText(configPath, json);
        using var loggerFactory = LoggerFactory.Create(_ => { });
        var options = Options.Create(new ConfigStoreOptions { ConfigPath = configPath });
        var store = new ConfigStore(loggerFactory.CreateLogger<ConfigStore>(), options);
        var audit = new AuditLogger(options, loggerFactory.CreateLogger<AuditLogger>(), new AuditCounter(options, loggerFactory.CreateLogger<AuditCounter>()));
        var factory = new DatabaseProviderFactory(
            new Dictionary<DatabaseType, IDatabaseProvider>
            {
                [DatabaseType.SqlServer] = new ThrowingProvider(toThrow, DatabaseType.SqlServer)
            });
        return (new DbQueryTool(store, new SqlGuard(), factory, audit, new QueryConcurrencyLimiter()), audit);
    }

    [Fact]
    public async Task ExecuteQuery_Audit_Logged_OnUnhandledException()
    {
        // 非 DbException 逃逸异常：ExecuteQuery 兜底 catch 记审计 + 返回 QUERY_UNHANDLED（阶段 3）
        var (tool, audit) = CreateToolWithThrowingProvider(new InvalidOperationException("boom"));
        using (audit)
        {
            string json = await tool.ExecuteQuery("erp", "SELECT 1");
            audit.Flush(); // 移除生产 Flush 后，测试同步排空以读取（Flush 的正当测试用途）
            var page = audit.Query(new AuditLogQuery());
            AuditEntry entry = Assert.Single(page.Items);
            Assert.False(entry.Success);
            Assert.Contains("boom", entry.Error);
            Assert.StartsWith("FAIL QUERY_UNHANDLED", json);
        }
    }

    [Fact]
    public async Task ExecuteQuery_Audit_Logged_OnCancellation()
    {
        // OperationCanceledException：记审计 + 返回 QUERY_CANCELED（阶段 3）
        var (tool, audit) = CreateToolWithThrowingProvider(new OperationCanceledException());
        using (audit)
        {
            string json = await tool.ExecuteQuery("erp", "SELECT 1");
            audit.Flush(); // 测试同步排空
            var page = audit.Query(new AuditLogQuery());
            Assert.Single(page.Items);
            Assert.StartsWith("FAIL QUERY_CANCELED", json);
        }
    }

    [Fact]
    public async Task DryRun_Audit_Logged_OnCancellation()
    {
        // dryRun 的 COUNT 预估同样经 provider.ExecuteQueryAsync：客户端取消不能逃逸出工具层，
        // 要与主执行路径一致（记审计 + QUERY_CANCELED）
        var (tool, audit) = CreateToolWithThrowingProvider(new OperationCanceledException(), allowWrite: true);
        using (audit)
        {
            string json = await tool.ExecuteQuery("erp", "UPDATE t SET a = 1 WHERE id < 10", dryRun: true);
            audit.Flush(); // 测试同步排空
            var page = audit.Query(new AuditLogQuery());
            Assert.Single(page.Items);
            Assert.StartsWith("FAIL QUERY_CANCELED", json);
        }
    }

    /// <summary>抛指定异常的 stub provider，用于测试逃逸异常路径。</summary>
    private sealed class ThrowingProvider : IDatabaseProvider
    {
        private readonly Exception _ex;
        public ThrowingProvider(Exception ex, DatabaseType type) { _ex = ex; DatabaseType = type; }
        public DatabaseType DatabaseType { get; }
        // spy 标志：与 StubProvider 一致，便于复用断言路由
        public bool ExecuteQueryCalled { get; private set; }
        public bool ExecuteNonQueryCalled { get; private set; }
        public Task<QueryResult> ExecuteQueryAsync(string project, ResolvedDatabase db, string sql, int maxRows, CancellationToken ct)
        {
            ExecuteQueryCalled = true;
            return Task.FromException<QueryResult>(_ex);
        }
        public Task<QueryResult> ExecuteNonQueryAsync(string project, ResolvedDatabase db, string sql, CancellationToken ct)
        {
            ExecuteNonQueryCalled = true;
            return Task.FromException<QueryResult>(_ex);
        }
        public Task<(bool Success, long ElapsedMs, string? Error)> TestConnectionAsync(string connectionString, int timeoutSeconds, CancellationToken ct)
            => Task.FromResult<(bool, long, string?)>((false, 0, _ex.Message));
        public Task<IReadOnlyList<SchemaSection>> GetSchemaAsync(string project, ResolvedDatabase db, string? table, CancellationToken ct)
            => Task.FromException<IReadOnlyList<SchemaSection>>(_ex);
        public Task<IReadOnlyList<SchemaSection>> GetSchemaAsync(string project, ResolvedDatabase db, string? table, string? owner, CancellationToken ct)
            => GetSchemaAsync(project, db, table, ct);
        public Task<QueryResult> ExecuteSchemaQueryAsync(string project, ResolvedDatabase db, string sql, string paramValue, CancellationToken ct)
            => Task.FromException<QueryResult>(_ex);
        public Task<QueryResult> ExecuteSchemaQueryAsync(string project, ResolvedDatabase db, string sql, string paramValue, string? owner, CancellationToken ct)
            => ExecuteSchemaQueryAsync(project, db, sql, paramValue, ct);
        public Task<QueryResult> ExplainAsync(string project, ResolvedDatabase db, string sql, CancellationToken ct)
            => Task.FromException<QueryResult>(_ex);
    }

    /// <summary>
    /// 构造带 spy StubProvider + allowWrite 控制的工具：用于 T6 断言按 StatementKind 路由。
    /// allowWrite=true 时 dev 环境；否则 dev 不带 allowWrite（默认 false）。
    /// </summary>
    private (DbQueryTool tool, StubProvider spy) BuildToolWithSpyProvider(bool allowWrite)
    {
        string configPath = Path.Combine(_tempDir, "config.json");
        string env = allowWrite
            ? "\"dev\":{\"type\":\"sqlserver\",\"connectionString\":\"cs\",\"allowWrite\":true}"
            : "\"dev\":{\"type\":\"sqlserver\",\"connectionString\":\"cs\"}";
        string json = "{\"databases\":{\"erp\":{\"defaultEnvironment\":\"dev\",\"environments\":{" + env + "}}}}";
        File.WriteAllText(configPath, json);

        using var loggerFactory = LoggerFactory.Create(_ => { });
        var options = Options.Create(new ConfigStoreOptions { ConfigPath = configPath });
        var store = new ConfigStore(loggerFactory.CreateLogger<ConfigStore>(), options);
        var audit = new AuditLogger(options, loggerFactory.CreateLogger<AuditLogger>(), new AuditCounter(options, loggerFactory.CreateLogger<AuditCounter>()));
        var stub = new QueryResult
        {
            Success = true,
            // 定位三件套与真实 provider 一致（text 状态行 @项目/环境 (类型) 依赖）
            Project = "erp",
            Environment = "dev",
            DatabaseType = "SqlServer",
            Columns = new List<string> { "id" },
            Rows = new List<object?[]> { new object?[] { 1 } },
            RowCount = 1
        };
        var spy = new StubProvider(stub, DatabaseType.SqlServer);
        var factory = new DatabaseProviderFactory(
            new Dictionary<DatabaseType, IDatabaseProvider>
            {
                [DatabaseType.SqlServer] = spy
            });
        return (new DbQueryTool(store, new SqlGuard(), factory, audit, new QueryConcurrencyLimiter()), spy);
    }

    [Fact]
    public async Task WriteStatement_Routes_To_ExecuteNonQueryAsync()
    {
        // allowWrite=true → INSERT 首关键字在写白名单 → Kind=Write → 路由 ExecuteNonQueryAsync
        var (tool, spy) = BuildToolWithSpyProvider(allowWrite: true);
        await tool.ExecuteQuery("erp", "INSERT INTO t (a) VALUES (1)", "dev");
        Assert.True(spy.ExecuteNonQueryCalled);
        Assert.False(spy.ExecuteQueryCalled);
    }

    [Fact]
    public async Task ReadStatement_Routes_To_ExecuteQueryAsync()
    {
        // SELECT 即使在 allowWrite=true 环境也属 Kind=Read → 路由 ExecuteQueryAsync
        var (tool, spy) = BuildToolWithSpyProvider(allowWrite: true);
        await tool.ExecuteQuery("erp", "SELECT 1", "dev");
        Assert.True(spy.ExecuteQueryCalled);
        Assert.False(spy.ExecuteNonQueryCalled);
    }

    // ───────── format 参数：缺省 text / tsv、json 结构化回退 / 宽容解析 ─────────

    [Fact]
    public async Task Format_Default_IsText()
    {
        var (tool, _) = BuildToolWithSpyProvider(allowWrite: false);
        string text = await tool.ExecuteQuery("erp", "SELECT 1", "dev");

        // 缺省 text：状态行 + 表头 + TSV（stub 返回单列单行 id/1）
        Assert.Equal("OK 1 rows @erp/dev (sqlserver) 0ms\nid\n1", text);
    }

    [Fact]
    public async Task Format_TsvExplicit_ReturnsJsonWithRowset()
    {
        var (tool, _) = BuildToolWithSpyProvider(allowWrite: false);
        string json = await tool.ExecuteQuery("erp", "SELECT 1", "dev", format: "tsv");

        using var doc = JsonDocument.Parse(json);
        Assert.Equal("tsv", doc.RootElement.GetProperty("format").GetString());
        Assert.True(doc.RootElement.TryGetProperty("rowset", out _));
        Assert.False(doc.RootElement.TryGetProperty("rows", out _));
    }

    [Fact]
    public async Task Format_Json_ReturnsRowsArray()
    {
        var (tool, _) = BuildToolWithSpyProvider(allowWrite: false);
        string json = await tool.ExecuteQuery("erp", "SELECT 1", "dev", format: "json");

        using var doc = JsonDocument.Parse(json);
        Assert.Equal("json", doc.RootElement.GetProperty("format").GetString());
        Assert.True(doc.RootElement.TryGetProperty("rows", out _));
        Assert.False(doc.RootElement.TryGetProperty("rowset", out _));
    }

    [Theory]
    [InlineData("tsv")]
    [InlineData("TSV")]
    [InlineData(" tsv ")]
    public async Task Format_Tsv_TrimAndCaseInsensitive(string fmt)
    {
        var (tool, _) = BuildToolWithSpyProvider(allowWrite: false);
        string json = await tool.ExecuteQuery("erp", "SELECT 1", "dev", format: fmt);

        using var doc = JsonDocument.Parse(json);
        Assert.Equal("tsv", doc.RootElement.GetProperty("format").GetString());
    }

    [Theory]
    [InlineData("JSON")]
    [InlineData(" json ")]
    public async Task Format_Json_TrimAndCaseInsensitive(string fmt)
    {
        var (tool, _) = BuildToolWithSpyProvider(allowWrite: false);
        string json = await tool.ExecuteQuery("erp", "SELECT 1", "dev", format: fmt);

        using var doc = JsonDocument.Parse(json);
        Assert.Equal("json", doc.RootElement.GetProperty("format").GetString());
    }

    [Fact]
    public async Task Format_UnknownValue_FallsBackToText()
    {
        var (tool, _) = BuildToolWithSpyProvider(allowWrite: false);
        string text = await tool.ExecuteQuery("erp", "SELECT 1", "dev", format: "xml");

        Assert.Equal("OK 1 rows @erp/dev (sqlserver) 0ms\nid\n1", text);
    }

    [Fact]
    public async Task Format_AppliesToFailurePath()
    {
        // 失败路径（PROJECT_NOT_FOUND）也带 format 回显
        var tool = CreateTool("""{"erp":{"defaultEnvironment":"prod","environments":{"prod":{"type":"sqlserver","connectionString":"cs"}}}}""");
        string json = await tool.ExecuteQuery("nope", "SELECT 1", format: "json");

        using var doc = JsonDocument.Parse(json);
        Assert.Equal("PROJECT_NOT_FOUND", doc.RootElement.GetProperty("errorCode").GetString());
        Assert.Equal("json", doc.RootElement.GetProperty("format").GetString());
    }

    // ───────── offset 分页（P1）：拼接/错配/冲突/缺省零行为变化 ─────────

    [Fact]
    public async Task Offset_ReadStatement_PaginatesSqlAndReturnsOffsetFields()
    {
        var stubResult = QueryResult.Ok("erp", "SqlServer", new List<string> { "c" },
            new List<object?[]> { new object?[] { 1 } }, 50, truncated: true, elapsedMs: 5, "prod");
        var (tool, stub) = CreateToolWithStub(
            new StubProvider(stubResult, DatabaseType.SqlServer),
            """{"erp":{"defaultEnvironment":"prod","environments":{"prod":{"type":"sqlserver","connectionString":"cs","maxRows":50}}}}""");

        string text = await tool.ExecuteQuery("erp", "SELECT * FROM t ORDER BY id", offset: 100);

        // provider 收到的 SQL 已按方言拼接，fetch = min(未传 limit, maxRows=50)
        Assert.EndsWith("OFFSET 100 ROWS FETCH NEXT 50 ROWS ONLY", stub.LastSql);
        Assert.Equal(50, stub.LastMaxRows);
        Assert.Contains("(sqlserver, offset=100)", text);
        Assert.Contains("[truncated, nextOffset=101]", text); // offset + rowCount(1)，truncated=true
    }

    [Fact]
    public async Task Offset_WriteStatement_ReturnsParameterError()
    {
        var (tool, stub) = CreateToolWithStub(
            new StubProvider(QueryResult.OkWrite("erp", "MySql", 1, 5, "dev"), DatabaseType.MySql),
            """{"erp":{"defaultEnvironment":"dev","environments":{"dev":{"type":"mysql","connectionString":"cs","allowWrite":true}}}}""");

        string text = await tool.ExecuteQuery("erp", "UPDATE t SET a=1 WHERE id=1", offset: 10);

        Assert.StartsWith("FAIL PARAMETER_ERROR", text);
        Assert.False(stub.ExecuteNonQueryCalled); // 未触达 provider
    }

    [Fact]
    public async Task Offset_WithoutOrderBy_OnSqlServer_ReturnsOffsetRequiresOrderBy()
    {
        var (tool, stub) = CreateToolWithStub(
            new StubProvider(QueryResult.Ok("erp", "SqlServer", new(), new(), 1000, false, 5, "prod"), DatabaseType.SqlServer),
            """{"erp":{"defaultEnvironment":"prod","environments":{"prod":{"type":"sqlserver","connectionString":"cs"}}}}""");

        string text = await tool.ExecuteQuery("erp", "SELECT * FROM t", offset: 0);

        Assert.StartsWith("FAIL OFFSET_REQUIRES_ORDER_BY", text);
        Assert.False(stub.ExecuteQueryCalled);
    }

    [Fact]
    public async Task Offset_TrailingLimit_ReturnsParameterError()
    {
        var (tool, stub) = CreateToolWithStub(
            new StubProvider(QueryResult.Ok("erp", "MySql", new(), new(), 1000, false, 5, "dev"), DatabaseType.MySql),
            """{"erp":{"defaultEnvironment":"dev","environments":{"dev":{"type":"mysql","connectionString":"cs"}}}}""");

        string text = await tool.ExecuteQuery("erp", "SELECT * FROM t ORDER BY id LIMIT 5", offset: 0);

        Assert.StartsWith("FAIL PARAMETER_ERROR", text);
    }

    [Fact]
    public async Task Offset_Negative_ReturnsParameterError()
    {
        var (tool, _) = CreateToolWithStub(
            new StubProvider(QueryResult.Ok("erp", "MySql", new(), new(), 1000, false, 5, "dev"), DatabaseType.MySql),
            """{"erp":{"defaultEnvironment":"dev","environments":{"dev":{"type":"mysql","connectionString":"cs"}}}}""");

        string text = await tool.ExecuteQuery("erp", "SELECT * FROM t ORDER BY id", offset: -1);

        Assert.StartsWith("FAIL PARAMETER_ERROR", text);
    }

    [Fact]
    public async Task Offset_WithJsonFormat_RowsArrayAndOffsetCoexist()
    {
        var stubResult = QueryResult.Ok("erp", "MySql", new List<string> { "c" },
            new List<object?[]> { new object?[] { 1 } }, 50, truncated: true, elapsedMs: 5, "dev");
        var (tool, _) = CreateToolWithStub(
            new StubProvider(stubResult, DatabaseType.MySql),
            """{"erp":{"defaultEnvironment":"dev","environments":{"dev":{"type":"mysql","connectionString":"cs","maxRows":50}}}}""");

        string json = await tool.ExecuteQuery("erp", "SELECT * FROM t ORDER BY id", format: "json", offset: 10);

        using var doc = JsonDocument.Parse(json);
        Assert.Equal("json", doc.RootElement.GetProperty("format").GetString());
        Assert.Equal(10, doc.RootElement.GetProperty("offset").GetInt32());
        Assert.Equal(11, doc.RootElement.GetProperty("nextOffset").GetInt32());
        Assert.NotNull(doc.RootElement.GetProperty("rows")); // json 回退仍输出二维数组，与 offset 字段共存
    }

    [Fact]
    public async Task Offset_Omitted_BehaviorUnchanged_NoOffsetMarks()
    {
        // 缺省不传：text 状态行无 offset/截断标记，SQL 未被改写（零行为变化验证）
        var stubResult = QueryResult.Ok("erp", "MySql", new List<string> { "c" },
            new List<object?[]> { new object?[] { 1 } }, 1000, false, 5, "dev");
        var (tool, stub) = CreateToolWithStub(
            new StubProvider(stubResult, DatabaseType.MySql),
            """{"erp":{"defaultEnvironment":"dev","environments":{"dev":{"type":"mysql","connectionString":"cs"}}}}""");

        string text = await tool.ExecuteQuery("erp", "SELECT * FROM t ORDER BY id");

        Assert.Equal("OK 1 rows @erp/dev (mysql) 5ms\nc\n1", text);
        Assert.Equal("SELECT * FROM t ORDER BY id", stub.LastSql); // SQL 未被改写
    }

    // ───────── dryRun 写影响预估（P1）：COUNT 变换/错配/互斥/缺省零行为变化 ─────────

    [Fact]
    public async Task DryRun_Update_TransformsToCount_AndMarksEstimated()
    {
        var stubResult = QueryResult.Ok("erp", "MySql", new List<string> { "COUNT(*)" },
            new List<object?[]> { new object?[] { 42 } }, 1, false, 5, "dev");
        var (tool, stub) = CreateToolWithStub(
            new StubProvider(stubResult, DatabaseType.MySql),
            """{"erp":{"defaultEnvironment":"dev","environments":{"dev":{"type":"mysql","connectionString":"cs","allowWrite":true}}}}""");

        string text = await tool.ExecuteQuery("erp", "UPDATE t SET a=1 WHERE id<10", dryRun: true);

        // dryRun：COUNT 单行折叠为状态行 ~N affected (estimated)，无表体
        Assert.Equal("OK ~42 affected (estimated) @erp/dev (mysql) 5ms", text);
        // provider 收到的是 COUNT 只读查询（走 ExecuteQueryAsync 而非 NonQuery）
        Assert.StartsWith("SELECT COUNT(*) FROM t WHERE id<10", stub.LastSql);
        Assert.True(stub.ExecuteQueryCalled);
        Assert.False(stub.ExecuteNonQueryCalled);
    }

    [Fact]
    public async Task DryRun_OnReadOnlyStatement_ReturnsParameterError()
    {
        var (tool, stub) = CreateToolWithStub(
            new StubProvider(QueryResult.Ok("erp", "MySql", new(), new(), 1000, false, 5, "dev"), DatabaseType.MySql),
            """{"erp":{"defaultEnvironment":"dev","environments":{"dev":{"type":"mysql","connectionString":"cs"}}}}""");

        string text = await tool.ExecuteQuery("erp", "SELECT * FROM t", dryRun: true);

        Assert.StartsWith("FAIL PARAMETER_ERROR", text);
        Assert.False(stub.ExecuteQueryCalled);
    }

    [Fact]
    public async Task DryRun_WithLimitOrOffset_ReturnsParameterError()
    {
        var (tool, _) = CreateToolWithStub(
            new StubProvider(QueryResult.Ok("erp", "MySql", new(), new(), 1000, false, 5, "dev"), DatabaseType.MySql),
            """{"erp":{"defaultEnvironment":"dev","environments":{"dev":{"type":"mysql","connectionString":"cs","allowWrite":true}}}}""");

        string text = await tool.ExecuteQuery("erp", "UPDATE t SET a=1 WHERE id<10", dryRun: true, limit: 5);
        Assert.StartsWith("FAIL PARAMETER_ERROR", text);

        text = await tool.ExecuteQuery("erp", "UPDATE t SET a=1 WHERE id<10", dryRun: true, offset: 5);
        Assert.StartsWith("FAIL PARAMETER_ERROR", text);
    }

    [Fact]
    public async Task DryRun_Insert_ReturnsDryRunUnsupported()
    {
        var (tool, stub) = CreateToolWithStub(
            new StubProvider(QueryResult.Ok("erp", "MySql", new(), new(), 1000, false, 5, "dev"), DatabaseType.MySql),
            """{"erp":{"defaultEnvironment":"dev","environments":{"dev":{"type":"mysql","connectionString":"cs","allowWrite":true}}}}""");

        string text = await tool.ExecuteQuery("erp", "INSERT INTO t (a) VALUES (1)", dryRun: true);

        Assert.StartsWith("FAIL DRYRUN_UNSUPPORTED", text);
        Assert.False(stub.ExecuteNonQueryCalled);
    }

    [Fact]
    public async Task DryRun_Omitted_BehaviorUnchanged_NoEstimatedMark()
    {
        var (tool, _) = CreateToolWithStub(
            new StubProvider(QueryResult.OkWrite("erp", "MySql", 3, 5, "dev"), DatabaseType.MySql),
            """{"erp":{"defaultEnvironment":"dev","environments":{"dev":{"type":"mysql","connectionString":"cs","allowWrite":true}}}}""");

        string text = await tool.ExecuteQuery("erp", "UPDATE t SET a=1 WHERE id<10");

        // 正常执行：无 estimated 标记，写形状状态行
        Assert.Equal("OK 3 affected @erp/dev (mysql) 5ms", text);
    }

    // ───────── 错误自愈（doc/20260901 P1）：猜列名/表名失败自动附真实列清单/相近表 ─────────

    private const string DevSqlServerConfig =
        """{"erp":{"defaultEnvironment":"dev","environments":{"dev":{"type":"sqlserver","connectionString":"cs"}}}}""";

    private const string DevOracleConfig =
        """{"erp":{"defaultEnvironment":"dev","environments":{"dev":{"type":"oracle","connectionString":"cs"}}}}""";

    [Fact]
    public async Task ErrorAssist_InvalidColumn_AppendsRealColumns()
    {
        var fail = QueryResult.Fail("erp", "SqlServer", "Invalid column name 'usr_nme'", "QUERY_ERROR", 10, "dev");
        var stub = new StubProvider(fail, DatabaseType.SqlServer)
        {
            SchemaQueryHandler = (_, _) => QueryResult.Ok("erp", "SqlServer",
                new List<string> { "column_name" },
                new List<object?[]> { new object?[] { "ID" }, new object?[] { "USER_NAME" } }, 1000, false, 2, "dev")
        };
        var (tool, spy) = CreateToolWithStub(stub, DevSqlServerConfig);

        string text = await tool.ExecuteQuery("erp", "SELECT id, usr_nme FROM T_USERS");

        Assert.StartsWith("FAIL QUERY_ERROR @erp/dev: Invalid column name 'usr_nme'", text);
        Assert.Contains("表 T_USERS 列: USER_NAME, ID", text); // 按与 usr_nme 的相近度排序后 USER_NAME 在前
        (string sql, string value) = Assert.Single(spy.SchemaCalls);
        Assert.Equal("T_USERS", value); // 列清单模板按表名参数化查
        Assert.Contains("@table", sql);
    }

    [Fact]
    public async Task ErrorAssist_SqlServer_ChineseMessage_WithVendorErrors_AppendsColumns()
    {
        var fail = QueryResult.Fail("erp", "SqlServer", "列名 'usr_nme' 无效。", "QUERY_ERROR", 10, "dev",
            new[] { new VendorError(207, "列名 'usr_nme' 无效。") });
        var stub = new StubProvider(fail, DatabaseType.SqlServer)
        {
            SchemaQueryHandler = (_, _) => QueryResult.Ok("erp", "SqlServer",
                new List<string> { "column_name" }, new List<object?[]> { new object?[] { "ID" }, new object?[] { "USER_NAME" } }, 1000, false, 2, "dev"),
        };
        var (tool, _) = CreateToolWithStub(stub, DevSqlServerConfig);

        string text = await tool.ExecuteQuery("erp", "SELECT id, usr_nme FROM T_USERS");

        Assert.StartsWith("FAIL QUERY_ERROR @erp/dev: 列名 'usr_nme' 无效。", text);
        Assert.Contains("表 T_USERS 列: USER_NAME, ID", text); // 已按相近度排序：USER_NAME 对 usr_nme 是 0.78，ID 是 0
    }

    [Fact]
    public async Task ErrorAssist_SqlServer_ChineseInvalidObject_WithVendorErrors_AppendsSimilarTables()
    {
        var fail = QueryResult.Fail("erp", "SqlServer", "对象名 'T_USR' 无效。", "QUERY_ERROR", 10, "dev",
            new[] { new VendorError(208, "对象名 'T_USR' 无效。") });
        var stub = new StubProvider(fail, DatabaseType.SqlServer)
        {
            SchemaQueryHandler = (_, _) => QueryResult.Ok("erp", "SqlServer",
                new List<string> { "schema_name", "table_name" }, new List<object?[]> { new object?[] { "dbo", "T_USERS" } }, 1000, false, 1, "dev"),
        };
        var (tool, _) = CreateToolWithStub(stub, DevSqlServerConfig);

        string text = await tool.ExecuteQuery("erp", "SELECT * FROM T_USR");

        Assert.Contains("相近表: T_USERS", text);
    }

    [Fact]
    public async Task ErrorAssist_RanksColumnsByBadName()
    {
        var fail = QueryResult.Fail("erp", "Oracle", "ORA-00904: \"TYPE\": invalid identifier", "QUERY_ERROR", 10, "dev");
        List<object?[]> rows = Enumerable.Range(1, 20).Select(i => (object?[])new object?[] { $"C{i}" })
            .Append(new object?[] { "TYPE_" }).ToList();
        var stub = new StubProvider(fail, DatabaseType.Oracle)
        {
            SchemaQueryHandler = (_, _) => QueryResult.Ok("erp", "Oracle", new List<string> { "column_name" }, rows, 1000, false, rows.Count, "dev"),
        };
        var (tool, _) = CreateToolWithStub(stub, DevOracleConfig);

        string text = await tool.ExecuteQuery("erp", "SELECT TYPE FROM T_WO");

        Assert.Contains("表 T_WO 列: TYPE_, C1, C2", text);
        Assert.Contains("完整清单用 db_schema(table=T_WO)）", text);
    }

    [Fact]
    public async Task ErrorAssist_InvalidTable_AppendsSimilarTables_WithEscapedPattern()
    {
        // ORA-00942 不含坏名 → 从 SQL 提取；模糊值 %name%（_ 转义 !_
        var fail = QueryResult.Fail("erp", "Oracle", "ORA-00942: table or view does not exist", "QUERY_ERROR", 10, "dev");
        var stub = new StubProvider(fail, DatabaseType.Oracle)
        {
            SchemaQueryHandler = (_, _) => QueryResult.Ok("erp", "Oracle",
                new List<string> { "schema_name", "table_name", "table_comment", "row_count" },
                new List<object?[]> { new object?[] { "SCOTT", "T_USERS", null, 5L }, new object?[] { "SCOTT", "T_USER_LOG", null, 9L } },
                1000, false, 3, "dev")
        };
        var (tool, spy) = CreateToolWithStub(stub, DevOracleConfig);

        string text = await tool.ExecuteQuery("erp", "SELECT * FROM T_USR");

        Assert.Contains("相近表: T_USERS, T_USER_LOG", text);
        (_, string value) = Assert.Single(spy.SchemaCalls);
        Assert.Equal("%T!_USR%", value);
    }

    [Fact]
    public async Task ErrorAssist_UnknownErrorFamily_NoAssistQueries()
    {
        var fail = QueryResult.Fail("erp", "SqlServer", "Execution Timeout Expired.", "QUERY_TIMEOUT", 10, "dev");
        var (tool, spy) = CreateToolWithStub(new StubProvider(fail, DatabaseType.SqlServer), DevSqlServerConfig);

        string text = await tool.ExecuteQuery("erp", "SELECT * FROM T_SLOW");

        // 超时不在辅助范围：原错误原样返回，无辅助查询
        Assert.Equal("FAIL QUERY_TIMEOUT @erp/dev: Execution Timeout Expired.", text);
        Assert.Empty(spy.SchemaCalls);
    }

    [Fact]
    public async Task ErrorAssist_SchemaQueryFails_DegradesToOriginalError()
    {
        // 辅助查询抛异常：静默降级返回原错误（辅助永不放大失败）
        var fail = QueryResult.Fail("erp", "MySql", "Unknown column 'x' in 'field list'", "QUERY_ERROR", 10, "dev");
        var stub = new StubProvider(fail, DatabaseType.MySql)
        {
            SchemaQueryHandler = (_, _) => throw new InvalidOperationException("assist boom")
        };
        var (tool, _) = CreateToolWithStub(stub,
            """{"erp":{"defaultEnvironment":"dev","environments":{"dev":{"type":"mysql","connectionString":"cs"}}}}""");

        string text = await tool.ExecuteQuery("erp", "SELECT x FROM t1");

        Assert.Equal("FAIL QUERY_ERROR @erp/dev: Unknown column 'x' in 'field list'", text);
    }

    private const string DevMySqlConfig =
        """{"erp":{"defaultEnvironment":"dev","environments":{"dev":{"type":"mysql","connectionString":"cs"}}}}""";

    private const string DevPostgreSqlConfig =
        """{"erp":{"defaultEnvironment":"dev","environments":{"dev":{"type":"postgresql","connectionString":"cs"}}}}""";

    [Fact]
    public async Task ErrorAssist_Oracle_PrefixedTable_QueriesColumnsByOwner()
    {
        var fail = QueryResult.Fail("erp", "Oracle", "ORA-00904: \"REMARK\": invalid identifier", "QUERY_ERROR", 10, "dev");
        var stub = new StubProvider(fail, DatabaseType.Oracle)
        {
            // 两个列名与猜错的名字 REMARK 没有共同字符，相近度都是 0：Task 6 加入排序后并列、保持自然顺序，这条断言不用改
            SchemaQueryHandler = (_, _) => QueryResult.Ok("erp", "Oracle",
                new List<string> { "column_name" },
                new List<object?[]> { new object?[] { "ID" }, new object?[] { "QTY" } }, 1000, false, 2, "dev"),
        };
        var (tool, spy) = CreateToolWithStub(stub, DevOracleConfig);

        string text = await tool.ExecuteQuery("erp", "SELECT REMARK FROM APP_A.WO WHERE NO = 'X'");

        Assert.Contains("表 APP_A.WO 列: ID, QTY", text); // 以前拿 "APP_A.WO" 整串去比 table_name，0 行、没有提示
        Assert.Single(spy.SchemaCalls); // 只发一次带用户的列清单，没有额外的不带用户查询
        (string sql, string value, string? owner) = Assert.Single(spy.SchemaOwnerCalls);
        Assert.Contains("c.owner = UPPER(@owner)", sql);
        Assert.Equal("WO", value);
        Assert.Equal("APP_A", owner);
    }

    [Fact]
    public async Task ErrorAssist_MySql_PrefixedTable_QueriesColumnsBySchema()
    {
        var fail = QueryResult.Fail("erp", "MySql", "Unknown column 'x' in 'field list'", "QUERY_ERROR", 10, "dev");
        var stub = new StubProvider(fail, DatabaseType.MySql)
        {
            SchemaQueryHandler = (_, _) => QueryResult.Ok("erp", "MySql",
                new List<string> { "column_name" }, new List<object?[]> { new object?[] { "ID" } }, 1000, false, 1, "dev"),
        };
        var (tool, spy) = CreateToolWithStub(stub, DevMySqlConfig);

        string text = await tool.ExecuteQuery("erp", "SELECT x FROM app.t1");

        Assert.Contains("表 app.t1 列: ID", text);
        (string sql, string value, string? owner) = Assert.Single(spy.SchemaOwnerCalls);
        Assert.Contains("TABLE_SCHEMA = @owner", sql); // MySQL 带用户的列清单按库名等值过滤
        Assert.Equal("t1", value);
        Assert.Equal("app", owner);
    }

    [Fact]
    public async Task ErrorAssist_SqlServer_PrefixedTable_PassesQualifiedNameAsIs()
    {
        var fail = QueryResult.Fail("erp", "SqlServer", "Invalid column name 'usr_nme'", "QUERY_ERROR", 10, "dev");
        var stub = new StubProvider(fail, DatabaseType.SqlServer)
        {
            SchemaQueryHandler = (_, _) => QueryResult.Ok("erp", "SqlServer",
                new List<string> { "column_name" }, new List<object?[]> { new object?[] { "ID" } }, 1000, false, 1, "dev"),
        };
        var (tool, spy) = CreateToolWithStub(stub, DevSqlServerConfig);

        await tool.ExecuteQuery("erp", "SELECT usr_nme FROM dbo.T_USERS");

        (_, string value) = Assert.Single(spy.SchemaCalls); // OBJECT_ID 原生支持 schema.table，不带用户参数
        Assert.Equal("dbo.T_USERS", value);
        Assert.Empty(spy.SchemaOwnerCalls);
    }

    [Fact]
    public async Task ErrorAssist_Oracle_SynonymName_RetriesThroughSynonym()
    {
        var fail = QueryResult.Fail("erp", "Oracle", "ORA-00904: \"NUM_CPUS\": invalid identifier", "QUERY_ERROR", 10, "dev");
        var stub = new StubProvider(fail, DatabaseType.Oracle)
        {
            SchemaQueryHandler = (sql, value) => sql.Contains("all_synonyms")
                ? QueryResult.Ok("erp", "Oracle",
                    new List<string> { "synonym_owner", "schema_name", "table_name", "db_link" },
                    new List<object?[]> { new object?[] { "PUBLIC", "SYS", "V_$PARAMETER", null } }, 1000, false, 1, "dev")
                : sql.Contains("c.owner = UPPER(@owner)")
                    ? QueryResult.Ok("erp", "Oracle",
                        new List<string> { "column_name" },
                        new List<object?[]> { new object?[] { "NAME" }, new object?[] { "VALUE" } }, 1000, false, 2, "dev")
                    : QueryResult.Ok("erp", "Oracle", new List<string> { "column_name" }, new List<object?[]>(), 1000, false, 0, "dev"),
        };
        var (tool, spy) = CreateToolWithStub(stub, DevOracleConfig);

        string text = await tool.ExecuteQuery("erp", "SELECT NUM_CPUS FROM V$PARAMETER");

        Assert.Contains("表 V$PARAMETER 列: NAME, VALUE", text);
        Assert.Equal(new[] { "V$PARAMETER", "V$PARAMETER", "V_$PARAMETER" }, spy.SchemaCalls.Select(c => c.Value));
        (_, _, string? owner) = Assert.Single(spy.SchemaOwnerCalls);
        Assert.Equal("SYS", owner);
    }

    [Fact]
    public async Task ErrorAssist_Oracle_UnqualifiedTableStillMissing_NoSynonym_NoAssist()
    {
        var fail = QueryResult.Fail("erp", "Oracle", "ORA-00904: \"QTY\": invalid identifier", "QUERY_ERROR", 10, "dev");
        var stub = new StubProvider(fail, DatabaseType.Oracle)
        {
            SchemaQueryHandler = (_, _) => QueryResult.Ok("erp", "Oracle", new List<string> { "column_name" }, new List<object?[]>(), 1000, false, 0, "dev"),
        };
        var (tool, _) = CreateToolWithStub(stub, DevOracleConfig);

        string text = await tool.ExecuteQuery("erp", "SELECT QTY FROM NO_SUCH_TABLE");

        Assert.Equal("FAIL QUERY_ERROR @erp/dev: ORA-00904: \"QTY\": invalid identifier", text); // 没有提示，原错误原样
        Assert.Equal(2, stub.SchemaCalls.Count); // 列清单一次 + 同义词一次
    }

    [Fact]
    public async Task ErrorAssist_Oracle_ColumnsQueryFails_NoSynonymRetry()
    {
        // 列清单查询失败（权限/超时等）不再是「0 行」：不试同义词（辅助永不放大失败，也不误报同义词指向的列）
        var fail = QueryResult.Fail("erp", "Oracle", "ORA-00904: \"QTY\": invalid identifier", "QUERY_ERROR", 10, "dev");
        var stub = new StubProvider(fail, DatabaseType.Oracle)
        {
            SchemaQueryHandler = (_, _) => QueryResult.Fail("erp", "Oracle", "ORA-01031: insufficient privileges", "QUERY_ERROR", 10, "dev"),
        };
        var (tool, spy) = CreateToolWithStub(stub, DevOracleConfig);

        string text = await tool.ExecuteQuery("erp", "SELECT QTY FROM NO_SUCH_TABLE");

        Assert.Equal("FAIL QUERY_ERROR @erp/dev: ORA-00904: \"QTY\": invalid identifier", text); // 没有提示，原错误原样
        Assert.Single(spy.SchemaCalls); // 只发了列清单一次，没有同义词查询
    }

    [Fact]
    public async Task ErrorAssist_Oracle_PrefixedTableEmptyColumns_NoSynonymRetry()
    {
        // 带前缀的名字已拆成「用户 + 表名」：列清单 0 行也不做同义词解析（同义词解析只针对不带前缀的名字）
        var fail = QueryResult.Fail("erp", "Oracle", "ORA-00904: \"QTY\": invalid identifier", "QUERY_ERROR", 10, "dev");
        var stub = new StubProvider(fail, DatabaseType.Oracle)
        {
            SchemaQueryHandler = (_, _) => QueryResult.Ok("erp", "Oracle", new List<string> { "column_name" }, new List<object?[]>(), 1000, false, 0, "dev"),
        };
        var (tool, spy) = CreateToolWithStub(stub, DevOracleConfig);

        string text = await tool.ExecuteQuery("erp", "SELECT QTY FROM APP_A.WO");

        Assert.Equal("FAIL QUERY_ERROR @erp/dev: ORA-00904: \"QTY\": invalid identifier", text); // 没有提示，原错误原样
        Assert.Single(spy.SchemaCalls); // 只有带用户的列清单一次，没有同义词查询
    }

    [Fact]
    public async Task ErrorAssist_PostgreSql_PrefixedTable_PassesQualifiedNameAsIs()
    {
        // PG 列清单模板按 current_schema() 过滤，带前缀的表名仍原样传入（已知限制，本任务不处理）
        var fail = QueryResult.Fail("erp", "PostgreSql", "column \"x\" does not exist", "QUERY_ERROR", 10, "dev");
        var stub = new StubProvider(fail, DatabaseType.PostgreSql)
        {
            SchemaQueryHandler = (_, _) => QueryResult.Ok("erp", "PostgreSql",
                new List<string> { "column_name" }, new List<object?[]> { new object?[] { "ID" } }, 1000, false, 1, "dev"),
        };
        var (tool, spy) = CreateToolWithStub(stub, DevPostgreSqlConfig);

        string text = await tool.ExecuteQuery("erp", "SELECT x FROM app.t1");

        Assert.Contains("表 app.t1 列: ID", text);
        (_, string value) = Assert.Single(spy.SchemaCalls); // 表名原样（可含前缀），不带用户参数
        Assert.Equal("app.t1", value);
        Assert.Empty(spy.SchemaOwnerCalls);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* 测试清理，忽略 */ }
    }
}
