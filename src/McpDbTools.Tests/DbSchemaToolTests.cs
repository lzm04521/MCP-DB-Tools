using System.Text.Json;
using System.Text.RegularExpressions;
using McpDbTools.Server.Audit;
using McpDbTools.Server.Configuration;
using McpDbTools.Server.Database;
using McpDbTools.Server.Tools;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace McpDbTools.Tests;

/// <summary>
/// db_schema 工具测试：项目/环境解析矩阵、表名标识符校验、两级加载、sample 采样（stub 注入）。
/// </summary>
public class DbSchemaToolTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "mcpdbs-" + Guid.NewGuid().ToString("N"));

    public DbSchemaToolTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose() { try { Directory.Delete(_tempDir, true); } catch { /* 测试清理 */ } }

    private DbSchemaTool CreateTool(SchemaStubProvider stub, string databasesJson) => CreateToolWithAudit(stub, databasesJson).Tool;

    /// <summary>与 CreateTool 相同，但把审计日志器交出来：要断言审计记录的用例用。</summary>
    private (DbSchemaTool Tool, AuditLogger Audit) CreateToolWithAudit(SchemaStubProvider stub, string databasesJson)
    {
        string configPath = Path.Combine(_tempDir, "config.json");
        File.WriteAllText(configPath, $$"""{"databases":{{databasesJson}}}""");
        using var loggerFactory = LoggerFactory.Create(_ => { });
        var options = Options.Create(new ConfigStoreOptions { ConfigPath = configPath });
        var store = new ConfigStore(loggerFactory.CreateLogger<ConfigStore>(), options);
        var audit = new AuditLogger(options, loggerFactory.CreateLogger<AuditLogger>(), new AuditCounter(options, loggerFactory.CreateLogger<AuditCounter>()));
        var factory = new DatabaseProviderFactory(
            new Dictionary<DatabaseType, IDatabaseProvider> { [stub.DatabaseType] = stub });
        return (new DbSchemaTool(store, factory, audit, new QueryConcurrencyLimiter()), audit);
    }

    [Fact]
    public async Task ProjectNotFound_ReturnsProjectNotFoundCode()
    {
        var tool = CreateTool(new SchemaStubProvider(DatabaseType.MySql),
            """{"erp":{"environments":{"dev":{"type":"mysql","connectionString":"cs"}}}}""");

        string text = await tool.GetSchema("nope");

        Assert.StartsWith("FAIL PROJECT_NOT_FOUND", text);
    }

    [Fact]
    public async Task EnvironmentNotFound_ReturnsCode_AndListsAvailable()
    {
        var tool = CreateTool(new SchemaStubProvider(DatabaseType.MySql),
            """{"erp":{"defaultEnvironment":"dev","environments":{"dev":{"type":"mysql","connectionString":"cs"}}}}""");

        string text = await tool.GetSchema("erp", environment: "staging");

        Assert.StartsWith("FAIL ENVIRONMENT_NOT_FOUND", text);
        Assert.Contains("dev", text);
    }

    [Fact]
    public async Task TableListMode_ReturnsTextSections()
    {
        var stub = new SchemaStubProvider(DatabaseType.MySql);
        stub.Sections = new List<SchemaSection>
        {
            new("tables", QueryResult.Ok("erp", "MySql",
                new List<string> { "schema_name", "table_name" },
                new List<object?[]> { new object?[] { null, "orders" } }, 1000, false, 5, "dev")),
        };
        var tool = CreateTool(stub,
            """{"erp":{"defaultEnvironment":"dev","environments":{"dev":{"type":"mysql","connectionString":"cs"}}}}""");

        string text = await tool.GetSchema("erp");

        // 状态行末尾是工具层总耗时（真实时间，只验证格式）；段头末尾是该段查询自己的耗时（桩给定）
        Assert.Matches(@"^OK tables @erp/dev \(mysql\) \d+(?:\.\d)?m?s\n", text);
        Assert.Equal(
            "OK tables @erp/dev (mysql)\n" +
            "# tables (1)\n" +
            "schema_name\ttable_name\n" +
            "\\N\torders",
            StripElapsed(text));
    }

    [Fact]
    public async Task TableMode_ReturnsTextSections_WithSample()
    {
        var stub = new SchemaStubProvider(DatabaseType.MySql);
        stub.Sections = new List<SchemaSection>
        {
            new("columns", QueryResult.Ok("erp", "MySql", new List<string> { "column_name" },
                new List<object?[]> { new object?[] { "id" } }, 1000, false, 1, "dev")),
        };
        var tool = CreateTool(stub,
            """{"erp":{"defaultEnvironment":"dev","environments":{"dev":{"type":"mysql","connectionString":"cs"}}}}""");

        string text = await tool.GetSchema("erp", table: "orders", sample: 5);

        // 耗时只验证格式，整段文本用 StripElapsed 去掉后再逐字比对
        Assert.Matches(@"^OK table=orders @erp/dev \(mysql\) \d+(?:\.\d)?m?s\n", text);
        // 末段 sample：stub ExecuteQueryAsync 返回单列单行 c/1
        Assert.Equal(
            "OK table=orders @erp/dev (mysql)\n" +
            "# columns (1)\n" +
            "column_name\n" +
            "id\n" +
            "# sample (1)\n" +
            "c\n" +
            "1",
            StripElapsed(text));
    }

    [Fact]
    public async Task SchemaFailure_ShortCircuits_AndReturnsErrorCode()
    {
        var stub = new SchemaStubProvider(DatabaseType.MySql);
        stub.Sections = new List<SchemaSection>
        {
            new("columns", QueryResult.Fail("erp", "MySql", "元数据查询错误: 表不存在", "QUERY_ERROR", 3, "dev")),
        };
        var tool = CreateTool(stub,
            """{"erp":{"defaultEnvironment":"dev","environments":{"dev":{"type":"mysql","connectionString":"cs"}}}}""");

        string text = await tool.GetSchema("erp", table: "nope");

        Assert.StartsWith("FAIL QUERY_ERROR", text);
    }

    [Fact]
    public async Task UnhandledException_WrappedAsQueryUnhandled_NotEscaping()
    {
        // provider 抛非 DbException 逃逸异常：工具层兜底包装为 FAIL QUERY_UNHANDLED（与 db_query 阶段 3 同模式），
        // 不让异常崩到 MCP SDK 层（doc/20260828 §9）
        var stub = new SchemaStubProvider(DatabaseType.MySql) { GetSchemaThrows = new InvalidOperationException("boom") };
        var tool = CreateTool(stub,
            """{"erp":{"defaultEnvironment":"dev","environments":{"dev":{"type":"mysql","connectionString":"cs"}}}}""");

        string text = await tool.GetSchema("erp");

        Assert.StartsWith("FAIL QUERY_UNHANDLED @erp/dev: 未处理异常: boom", text);
    }

    [Theory]
    [InlineData("orders; DROP TABLE x")]
    [InlineData("订单")]
    [InlineData("\"quoted\"")]
    [InlineData("a b")]
    [InlineData("a.b.c")] // 两段前缀：参数校验拒绝，不进归属解析
    public async Task Table_InvalidIdentifier_ReturnsParameterError(string table)
    {
        var tool = CreateTool(new SchemaStubProvider(DatabaseType.MySql),
            """{"erp":{"defaultEnvironment":"dev","environments":{"dev":{"type":"mysql","connectionString":"cs"}}}}""");

        string text = await tool.GetSchema("erp", table: table);

        Assert.StartsWith("FAIL PARAMETER_ERROR", text);
    }

    [Fact]
    public async Task Sample_WithoutTable_ReturnsParameterError()
    {
        var tool = CreateTool(new SchemaStubProvider(DatabaseType.MySql),
            """{"erp":{"defaultEnvironment":"dev","environments":{"dev":{"type":"mysql","connectionString":"cs"}}}}""");

        string text = await tool.GetSchema("erp", sample: 5);

        Assert.StartsWith("FAIL PARAMETER_ERROR", text);
    }

    [Fact]
    public async Task Sample_ValidTable_ExecutesSampledQuery_CappedByMaxRows()
    {
        var stub = new SchemaStubProvider(DatabaseType.MySql);
        stub.Sections = new List<SchemaSection>
        {
            new("columns", QueryResult.Ok("erp", "MySql", new List<string> { "column_name" },
                new List<object?[]> { new object?[] { "id" } }, 1000, false, 1, "dev")),
        };
        var tool = CreateTool(stub,
            """{"erp":{"defaultEnvironment":"dev","environments":{"dev":{"type":"mysql","connectionString":"cs","maxRows":20}}}}""");

        string text = await tool.GetSchema("erp", table: "orders", sample: 5);

        Assert.StartsWith("SELECT * FROM orders", stub.LastSampleSql);
        Assert.Equal(5, stub.LastSampleMaxRows); // sample < maxRows 取 sample
        Assert.StartsWith("OK table=orders @erp/dev (mysql)", text);
    }

    /// <summary>DbSchemaTool 专用 stub：预设 GetSchemaAsync 段 + 采样 spy；可注入逃逸异常验证工具层兜底。</summary>
    // ───────── 模糊搜索与列名反查（doc/20260901 P2） ─────────

    [Fact]
    public async Task TableFuzzyMode_PatternWithPercent_LikeSearchSingleSection()
    {
        var stub = new SchemaStubProvider(DatabaseType.SqlServer)
        {
            SchemaSearchHandler = (sql, value) => QueryResult.Ok("erp", "SqlServer",
                new List<string> { "schema_name", "table_name", "table_comment", "row_count" },
                new List<object?[]> { new object?[] { "dbo", "AUDIT_LOG", null, 100L } }, 1000, false, 3, "dev")
        };
        var tool = CreateTool(stub,
            """{"erp":{"defaultEnvironment":"dev","environments":{"dev":{"type":"sqlserver","connectionString":"cs"}}}}""");

        string text = await tool.GetSchema("erp", table: "AUD_T%");

        // 状态行 tables~模式 + 单段 tables；_ 按字面转义 !_
        Assert.StartsWith("OK tables~AUD_T% @erp/dev (sqlserver)", text);
        Assert.Contains("# tables (1)", text);
        Assert.Contains("AUDIT_LOG", text);
        (string sql, string value) = Assert.Single(stub.SchemaSearchCalls);
        Assert.Equal("AUD!_T%", value);
        Assert.Contains("LIKE @table ESCAPE '!'", sql);
        // 走 ExecuteSchemaQueryAsync 而非 GetSchemaAsync 段路径
        Assert.Empty(stub.Sections);
    }

    [Fact]
    public async Task ColumnSearchMode_ExactName_EqualsMatch()
    {
        var stub = new SchemaStubProvider(DatabaseType.MySql)
        {
            SchemaSearchHandler = (sql, value) => QueryResult.Ok("erp", "MySql",
                new List<string> { "schema_name", "table_name", "column_name" },
                new List<object?[]> { new object?[] { "erp", "orders", "CREATE_TIME" }, new object?[] { "erp", "users", "CREATE_TIME" } },
                1000, false, 2, "dev")
        };
        var tool = CreateTool(stub,
            """{"erp":{"defaultEnvironment":"dev","environments":{"dev":{"type":"mysql","connectionString":"cs"}}}}""");

        string text = await tool.GetSchema("erp", column: "CREATE_TIME");

        Assert.StartsWith("OK column=CREATE_TIME @erp/dev (mysql)", text);
        Assert.Contains("# matches (2)", text);
        Assert.Contains("orders", text);
        (string sql, string value) = Assert.Single(stub.SchemaSearchCalls);
        // 精确名不做 LIKE 转义，原值绑定
        Assert.Equal("CREATE_TIME", value);
        Assert.Contains("= @table", sql);
        Assert.DoesNotContain("LIKE", sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ColumnSearchMode_FuzzyName_LikeMatch()
    {
        var stub = new SchemaStubProvider(DatabaseType.Oracle)
        {
            SchemaSearchHandler = (_, _) => QueryResult.Ok("erp", "Oracle",
                new List<string> { "schema_name", "table_name", "column_name" },
                new List<object?[]>(), 1000, false, 1, "dev")
        };
        var tool = CreateTool(stub,
            """{"erp":{"defaultEnvironment":"dev","environments":{"dev":{"type":"oracle","connectionString":"cs"}}}}""");

        string text = await tool.GetSchema("erp", column: "CREATE_%");

        Assert.StartsWith("OK column=CREATE_% @erp/dev (oracle)", text);
        (string sql, string value) = Assert.Single(stub.SchemaSearchCalls);
        Assert.Equal("CREATE!_%", value);
        Assert.Contains("LIKE UPPER(@table) ESCAPE '!'", sql);
    }

    [Fact]
    public async Task ColumnAndTable_MutuallyExclusive()
    {
        var tool = CreateTool(new SchemaStubProvider(DatabaseType.MySql),
            """{"erp":{"defaultEnvironment":"dev","environments":{"dev":{"type":"mysql","connectionString":"cs"}}}}""");

        string text = await tool.GetSchema("erp", table: "t1", column: "c1");

        Assert.StartsWith("FAIL PARAMETER_ERROR", text);
        Assert.Contains("互斥", text);
    }

    [Fact]
    public async Task TableFuzzy_RejectsSample()
    {
        var tool = CreateTool(new SchemaStubProvider(DatabaseType.MySql),
            """{"erp":{"defaultEnvironment":"dev","environments":{"dev":{"type":"mysql","connectionString":"cs"}}}}""");

        string text = await tool.GetSchema("erp", table: "T%", sample: 5);

        Assert.StartsWith("FAIL PARAMETER_ERROR", text);
        Assert.Contains("sample", text);
    }

    [Fact]
    public async Task TableFuzzy_RejectsIllegalPatternChars()
    {
        var tool = CreateTool(new SchemaStubProvider(DatabaseType.MySql),
            """{"erp":{"defaultEnvironment":"dev","environments":{"dev":{"type":"mysql","connectionString":"cs"}}}}""");

        string text = await tool.GetSchema("erp", table: "T;DROP%");

        Assert.StartsWith("FAIL PARAMETER_ERROR", text);
    }

    [Fact]
    public async Task ColumnSearch_RejectsIllegalChars()
    {
        var tool = CreateTool(new SchemaStubProvider(DatabaseType.MySql),
            """{"erp":{"defaultEnvironment":"dev","environments":{"dev":{"type":"mysql","connectionString":"cs"}}}}""");

        string text = await tool.GetSchema("erp", column: "c1;--");

        Assert.StartsWith("FAIL PARAMETER_ERROR", text);
    }

    // ───────── 表的归属解析与查不到的统一返回（使用审计 T5 / T3 / T8） ─────────

    private const string DevOracleConfig =
        """{"erp":{"defaultEnvironment":"dev","environments":{"dev":{"type":"oracle","connectionString":"cs"}}}}""";

    private const string DevSqlServerConfig =
        """{"erp":{"defaultEnvironment":"dev","environments":{"dev":{"type":"sqlserver","connectionString":"cs"}}}}""";

    private const string DevMySqlConfig =
        """{"erp":{"defaultEnvironment":"dev","environments":{"dev":{"type":"mysql","connectionString":"cs"}}}}""";

    private const string DevPgConfig =
        """{"erp":{"defaultEnvironment":"dev","environments":{"dev":{"type":"postgresql","connectionString":"cs"}}}}""";

    private static readonly string[] OwnerColumns = { "schema_name", "column_count", "is_current" };
    private static readonly string[] SynonymColumns = { "synonym_owner", "schema_name", "table_name", "db_link" };
    private static readonly string[] TableColumns = { "schema_name", "table_name", "table_comment", "row_count" };

    private static QueryResult Rows(string[] columns, params object?[][] rows)
        => QueryResult.Ok("erp", "Oracle", columns.ToList(), rows.ToList(), 1000, false, rows.Length, "dev");

    private static object?[] Owner(string name, int cols, int isCurrent) => new object?[] { name, (long)cols, (long)isCurrent };

    private static QueryResult OneColumnSection()
        => Rows(new[] { "column_name" }, new object?[] { "ID" });

    [Fact]
    public async Task Oracle_UnqualifiedTable_ResolvesOwner_ThenQueriesSectionsWithIt()
    {
        var stub = new SchemaStubProvider(DatabaseType.Oracle)
        {
            SchemaSearchHandler = (_, _) => Rows(OwnerColumns, Owner("UAT_A", 30, 0), Owner("APP_A", 32, 0)),
            Sections = new List<SchemaSection> { new("columns", OneColumnSection()) },
        };
        var tool = CreateTool(stub, DevOracleConfig);

        string text = await tool.GetSchema("erp", table: "WO");

        (string sql, string value) = Assert.Single(stub.SchemaSearchCalls);
        Assert.Contains("GROUP BY c.owner", sql);
        Assert.Equal("WO", value);
        (string? table, string? owner) = Assert.Single(stub.SchemaDetailCalls);
        Assert.Equal("WO", table);
        Assert.Equal("APP_A", owner);
        // 状态行与段头末尾带耗时：整段文本用 StripElapsed 去掉后再比对
        Assert.StartsWith("OK table=WO @erp/dev (oracle)\n# columns (1)\ncolumn_name\nID", StripElapsed(text));
    }

    [Fact]
    public async Task Oracle_UnqualifiedTable_FellBackToAnotherOwner_AppendsNote()
    {
        var stub = new SchemaStubProvider(DatabaseType.Oracle)
        {
            SchemaSearchHandler = (_, _) => Rows(OwnerColumns, Owner("UAT_A", 30, 0), Owner("APP_A", 32, 0)),
            Sections = new List<SchemaSection> { new("columns", OneColumnSection()) },
        };
        var tool = CreateTool(stub, DevOracleConfig);

        string text = await tool.GetSchema("erp", table: "WO");

        Assert.EndsWith(
            "\n提示: 表 WO 在多个用户下存在（APP_A、UAT_A），当前账号默认 schema 下没有，已显示 APP_A（列数最多，并列时取用户名排序靠前的）；要查指定用户请写 用户名.表名",
            text);
    }

    [Fact]
    public async Task Oracle_UnqualifiedTable_MoreThanFourOwners_ListsFirstFourWithTotal()
    {
        var stub = new SchemaStubProvider(DatabaseType.Oracle)
        {
            SchemaSearchHandler = (_, _) => Rows(OwnerColumns,
                Owner("S0", 10, 0), Owner("S1", 10, 0), Owner("S2", 10, 0), Owner("S3", 10, 0), Owner("S4", 10, 0), Owner("S5", 10, 0)),
            Sections = new List<SchemaSection> { new("columns", OneColumnSection()) },
        };
        var tool = CreateTool(stub, DevOracleConfig);

        string text = await tool.GetSchema("erp", table: "WO");

        Assert.Contains("（S0、S1、S2、S3 等 6 个）", text);
    }

    [Fact]
    public async Task Oracle_UnqualifiedTable_CurrentSchemaHasIt_NoNote()
    {
        var stub = new SchemaStubProvider(DatabaseType.Oracle)
        {
            SchemaSearchHandler = (_, _) => Rows(OwnerColumns, Owner("APP_A", 32, 0), Owner("UAT_A", 30, 1)),
            Sections = new List<SchemaSection> { new("columns", OneColumnSection()) },
        };
        var tool = CreateTool(stub, DevOracleConfig);

        string text = await tool.GetSchema("erp", table: "WO");

        Assert.Equal("UAT_A", Assert.Single(stub.SchemaDetailCalls).Owner);
        Assert.DoesNotContain("提示:", text);
    }

    [Fact]
    public async Task Oracle_QualifiedTable_LocksThatOwner_NoNote()
    {
        var stub = new SchemaStubProvider(DatabaseType.Oracle)
        {
            SchemaSearchHandler = (_, _) => Rows(OwnerColumns, Owner("APP_A", 32, 0), Owner("UAT_A", 30, 1)),
            Sections = new List<SchemaSection> { new("columns", OneColumnSection()) },
        };
        var tool = CreateTool(stub, DevOracleConfig);

        string text = await tool.GetSchema("erp", table: "APP_A.WO");

        (_, string value) = Assert.Single(stub.SchemaSearchCalls);
        Assert.Equal("WO", value); // 归属查询用去掉前缀的表名
        (string? table, string? owner) = Assert.Single(stub.SchemaDetailCalls);
        Assert.Equal("WO", table);
        Assert.Equal("APP_A", owner); // 即使另一个用户是当前 schema，也锁定指定的用户
        Assert.StartsWith("OK table=APP_A.WO @erp/dev (oracle)", text);
        Assert.DoesNotContain("提示:", text);
    }

    [Fact]
    public async Task Oracle_QualifiedTable_OwnerDoesNotHaveIt_ReturnsTableNotFound()
    {
        var stub = new SchemaStubProvider(DatabaseType.Oracle)
        {
            SchemaSearchHandler = (sql, _) => sql.Contains("LIKE") ? Rows(TableColumns) : Rows(OwnerColumns, Owner("UAT_A", 30, 1)),
            Sections = new List<SchemaSection> { new("columns", OneColumnSection()) },
        };
        var tool = CreateTool(stub, DevOracleConfig);

        string text = await tool.GetSchema("erp", table: "APP_A.WO");

        Assert.StartsWith("FAIL TABLE_NOT_FOUND @erp/dev: 表 APP_A.WO 不存在或当前账号无权查看。未找到相近表，可用 db_schema 查表清单", text);
        Assert.Empty(stub.SchemaDetailCalls);
    }

    [Fact]
    public async Task Oracle_SynonymName_ResolvesThroughSynonym_AndNotesIt()
    {
        var stub = new SchemaStubProvider(DatabaseType.Oracle)
        {
            // V$SESSION 本身不是表：归属查询 0 行 → 查同义词 → 对 V_$SESSION 再查归属
            SchemaSearchHandler = (sql, value) => value != "V$SESSION"
                ? Rows(OwnerColumns, Owner("SYS", 103, 0))
                : sql.Contains("all_synonyms")
                    ? Rows(SynonymColumns, new object?[] { "PUBLIC", "SYS", "V_$SESSION", null })
                    : Rows(OwnerColumns),
            Sections = new List<SchemaSection> { new("columns", OneColumnSection()) },
        };
        var tool = CreateTool(stub, DevOracleConfig);

        string text = await tool.GetSchema("erp", table: "V$SESSION");

        Assert.Equal(new[] { "V$SESSION", "V$SESSION", "V_$SESSION" }, stub.SchemaSearchCalls.Select(c => c.Value));
        (string? table, string? owner) = Assert.Single(stub.SchemaDetailCalls);
        Assert.Equal("V_$SESSION", table);
        Assert.Equal("SYS", owner);
        Assert.StartsWith("OK table=V$SESSION @erp/dev (oracle)", text); // 状态行用入参原样
        Assert.Contains("\n提示: V$SESSION 是同义词，已按 SYS.V_$SESSION 查询", text);
    }

    [Fact]
    public async Task Oracle_SynonymToDbLink_TreatedAsNotFound()
    {
        var stub = new SchemaStubProvider(DatabaseType.Oracle)
        {
            SchemaSearchHandler = (sql, _) => sql.Contains("all_synonyms")
                ? Rows(SynonymColumns, new object?[] { "PUBLIC", "REMOTE", "T", "DBLINK" })
                : Rows(OwnerColumns),
        };
        var tool = CreateTool(stub, DevOracleConfig);

        string text = await tool.GetSchema("erp", table: "SRC");

        Assert.StartsWith("FAIL TABLE_NOT_FOUND @erp/dev: 表 SRC 不存在或当前账号无权查看。", text);
        Assert.Empty(stub.SchemaDetailCalls);
    }

    [Fact]
    public async Task Oracle_ChainedSynonym_OnlyOneHop_TreatedAsNotFound()
    {
        var stub = new SchemaStubProvider(DatabaseType.Oracle)
        {
            SchemaSearchHandler = (sql, _) => sql.Contains("all_synonyms")
                ? Rows(SynonymColumns, new object?[] { "PUBLIC", "APP_A", "V2", null })
                : Rows(OwnerColumns), // V1、V2 都不是表
        };
        var tool = CreateTool(stub, DevOracleConfig);

        string text = await tool.GetSchema("erp", table: "V1");

        // 只解析一跳：归属查询、同义词查询、对被指向表的归属查询，然后是查不到后的相近表搜索——正好四次
        Assert.Equal(new[] { "V1", "V1", "V2", "%V1%" }, stub.SchemaSearchCalls.Select(c => c.Value));
        Assert.StartsWith("FAIL TABLE_NOT_FOUND @erp/dev: 表 V1 不存在或当前账号无权查看。", text);
    }

    [Fact]
    public async Task Oracle_QualifiedSynonymName_NoSynonymLookup_TreatedAsNotFound()
    {
        // 带前缀时不做同义词解析：SYS.V$SESSION 不是表，也不再去查同义词
        var stub = new SchemaStubProvider(DatabaseType.Oracle)
        {
            SchemaSearchHandler = (sql, _) => sql.Contains("LIKE") ? Rows(TableColumns) : Rows(OwnerColumns),
        };
        var tool = CreateTool(stub, DevOracleConfig);

        string text = await tool.GetSchema("erp", table: "SYS.V$SESSION");

        Assert.StartsWith("FAIL TABLE_NOT_FOUND @erp/dev: 表 SYS.V$SESSION 不存在或当前账号无权查看。", text);
        Assert.DoesNotContain(stub.SchemaSearchCalls, c => c.Sql.Contains("all_synonyms"));
    }

    [Fact]
    public async Task Oracle_UnknownTable_ReturnsTableNotFound_WithSimilarTables_AndSkipsSample()
    {
        var stub = new SchemaStubProvider(DatabaseType.Oracle)
        {
            SchemaSearchHandler = (sql, _) => sql.Contains("LIKE")
                ? Rows(TableColumns, new object?[] { "APP_A", "WO_HISTORY", null, 5L }, new object?[] { "APP_A", "WO_HISTORY", null, 5L })
                : Rows(OwnerColumns),
        };
        var tool = CreateTool(stub, DevOracleConfig);

        string text = await tool.GetSchema("erp", table: "WO_NOPE", sample: 3);

        Assert.StartsWith("FAIL TABLE_NOT_FOUND @erp/dev: 表 WO_NOPE 不存在或当前账号无权查看。相近表: WO_HISTORY", text); // 候选去重
        Assert.Equal("%WO!_NOPE%", stub.SchemaSearchCalls[^1].Value); // _ 转义、% 保留
        Assert.Null(stub.LastSampleSql);
    }

    [Fact]
    public async Task ProviderReportedNotFound_SameShape_AndSkipsSample()
    {
        // SQL Server 等方言由 provider 的列段 0 行短路报 TABLE_NOT_FOUND，工具层补相近表
        var stub = new SchemaStubProvider(DatabaseType.SqlServer)
        {
            Sections = new List<SchemaSection>
            {
                new("columns", QueryResult.Fail("erp", "SqlServer", SchemaTarget.NotFoundMessage("WO"), "TABLE_NOT_FOUND", 0, "dev")),
            },
            SchemaSearchHandler = (_, _) => Rows(TableColumns, new object?[] { "dbo", "WO_HISTORY", null, 5L }),
        };
        var (tool, audit) = CreateToolWithAudit(stub, DevSqlServerConfig);
        using (audit)
        {
            string text = await tool.GetSchema("erp", table: "WO", sample: 3);

            Assert.StartsWith("FAIL TABLE_NOT_FOUND @erp/dev: 表 WO 不存在或当前账号无权查看。相近表: WO_HISTORY", text);
            Assert.Null(stub.LastSampleSql);
            audit.Flush();
            // 相近表查询成功也记一条审计：加上 TABLE_NOT_FOUND 的失败审计共两条
            IReadOnlyList<AuditEntry> entries = audit.Query(new AuditLogQuery { Project = "erp" }).Items;
            Assert.Equal(2, entries.Count);
            AuditEntry searchEntry = Assert.Single(entries, e => e.Sql == "db_schema:WO 相近表");
            Assert.True(searchEntry.Success);
            AuditEntry entry = Assert.Single(entries, e => e.Sql == "db_schema:WO");
            Assert.False(entry.Success);
            Assert.StartsWith("表 WO 不存在", entry.Error);
        }
    }

    [Fact]
    public async Task ProviderReportedNotFound_MaxConcurrencyOne_StillAppendsSimilarTables()
    {
        // 归属解析里那次相近表查询在并发闸门之外；provider 报查不到后的那次也必须在闸门释放之后——
        // 限流器不可重入，maxConcurrency = 1 时拿着闸门再申请会等满排队超时并抛 RATE_LIMITED
        var stub = new SchemaStubProvider(DatabaseType.SqlServer)
        {
            Sections = new List<SchemaSection>
            {
                new("columns", QueryResult.Fail("erp", "SqlServer", SchemaTarget.NotFoundMessage("WO"), "TABLE_NOT_FOUND", 0, "dev")),
            },
            SchemaSearchHandler = (_, _) => Rows(TableColumns, new object?[] { "dbo", "WO_HISTORY", null, 5L }),
        };
        var (tool, audit) = CreateToolWithAudit(stub,
            """{"erp":{"defaultEnvironment":"dev","environments":{"dev":{"type":"sqlserver","connectionString":"cs","maxConcurrency":1}}}}""");
        using (audit)
        {
            string text = await tool.GetSchema("erp", table: "WO");

            Assert.StartsWith("FAIL TABLE_NOT_FOUND @erp/dev: 表 WO 不存在或当前账号无权查看。相近表: WO_HISTORY", text);
            audit.Flush();
            IReadOnlyList<AuditEntry> entries = audit.Query(new AuditLogQuery { Project = "erp" }).Items;
            Assert.Equal(2, entries.Count);
            AuditEntry searchEntry = Assert.Single(entries, e => e.Sql == "db_schema:WO 相近表");
            Assert.True(searchEntry.Success);
            // 没有多出的 RATE_LIMITED 审计：唯一的失败审计就是 TABLE_NOT_FOUND 这一条（限流会给相近表查询另记一条失败审计）
            AuditEntry entry = Assert.Single(entries, e => !e.Success);
            Assert.Equal("db_schema:WO", entry.Sql);
            Assert.StartsWith("表 WO 不存在", entry.Error);
        }
    }

    [Fact]
    public async Task TableNotFound_SimilarTableQueryFails_ReturnsFirstHalfOnly()
    {
        // 相近表查询本身失败（权限、超时等）：没查成就不能说「未找到相近表」，只返回前半句；那次失败由 RunSearchAsync 记审计
        var stub = new SchemaStubProvider(DatabaseType.Oracle)
        {
            SchemaSearchHandler = (sql, _) => sql.Contains("LIKE")
                ? QueryResult.Fail("erp", "Oracle", "ORA-01031: insufficient privileges", "QUERY_ERROR")
                : Rows(OwnerColumns),
        };
        var tool = CreateTool(stub, DevOracleConfig);

        string text = await tool.GetSchema("erp", table: "WO");

        Assert.Equal("FAIL TABLE_NOT_FOUND @erp/dev: 表 WO 不存在或当前账号无权查看", text);
    }

    [Fact]
    public async Task MySql_UnqualifiedTable_PassesNoOwner_QualifiedTable_PassesSchema()
    {
        var stub = new SchemaStubProvider(DatabaseType.MySql)
        {
            Sections = new List<SchemaSection> { new("columns", OneColumnSection()) },
        };
        var tool = CreateTool(stub, DevMySqlConfig);

        await tool.GetSchema("erp", table: "orders");
        await tool.GetSchema("erp", table: "app.orders");

        // 期望值的元素类型标成 (string?, string?)：与 SchemaDetailCalls 的记录类型可空性一致（不标会新增 CS8620 警告）
        Assert.Equal(new (string?, string?)[] { ("orders", null), ("orders", "app") }, stub.SchemaDetailCalls);
        Assert.Empty(stub.SchemaSearchCalls); // MySQL 不做归属查询
    }

    [Fact]
    public async Task SqlServer_Table_PassesThroughIncludingSchemaPrefix()
    {
        var stub = new SchemaStubProvider(DatabaseType.SqlServer)
        {
            Sections = new List<SchemaSection> { new("columns", OneColumnSection()) },
        };
        var tool = CreateTool(stub, DevSqlServerConfig);

        string text = await tool.GetSchema("erp", table: "dbo.ORDERS");

        (string? table, string? owner) = Assert.Single(stub.SchemaDetailCalls);
        Assert.Equal("dbo.ORDERS", table);
        Assert.Null(owner);
        Assert.Empty(stub.SchemaSearchCalls);
        Assert.StartsWith("OK table=dbo.ORDERS @erp/dev (sqlserver)", text);
    }

    [Fact]
    public async Task PostgreSql_QualifiedTable_ReturnsParameterError_WithoutTouchingProvider()
    {
        var stub = new SchemaStubProvider(DatabaseType.PostgreSql);
        var tool = CreateTool(stub, DevPgConfig);

        string text = await tool.GetSchema("erp", table: "app.orders");

        Assert.StartsWith("FAIL PARAMETER_ERROR @erp/dev: PostgreSQL 暂不支持带 schema 前缀的表名，请只传表名", text);
        Assert.Empty(stub.SchemaDetailCalls);
        Assert.Empty(stub.SchemaSearchCalls);
    }

    [Fact]
    public async Task PostgreSql_TableList_DoesNotTouchPrefixCheck()
    {
        // PostgreSQL 查表清单（不传 table）：带前缀的参数校验必须带 hasTable 前置条件，否则这里会空引用逃到 SDK 层
        var stub = new SchemaStubProvider(DatabaseType.PostgreSql)
        {
            Sections = new List<SchemaSection> { new("tables", OneColumnSection()) },
        };
        var tool = CreateTool(stub, DevPgConfig);

        string text = await tool.GetSchema("erp");

        Assert.StartsWith("OK tables @erp/dev (postgresql)", text);
        Assert.Null(Assert.Single(stub.SchemaDetailCalls).Table);
    }

    [Fact]
    public async Task Oracle_OwnerRowsMalformed_WrappedAsQueryUnhandled_NotEscaping()
    {
        // 归属查询返回的行不符合约定（列序应为 schema_name/column_count/is_current，这里拿到桩的默认搜索结果 dbo/T1/C1）：
        // 选用户时 Convert.ToInt64("C1") 抛 FormatException。归属解析处理的是数据库行数据，与 provider 调用守同一个约定——
        // 记一条失败审计并返回 FAIL QUERY_UNHANDLED，不让异常逃逸不记审计或崩到 SDK 层
        var stub = new SchemaStubProvider(DatabaseType.Oracle);
        var (tool, audit) = CreateToolWithAudit(stub, DevOracleConfig);

        string text;
        using (audit)
        {
            text = await tool.GetSchema("erp", table: "ORDERS");
            audit.Flush();

            // 归属查询本身成功（只是行内容不合约定）：先记一条成功审计，加上 QUERY_UNHANDLED 的失败审计共两条
            IReadOnlyList<AuditEntry> entries = audit.Query(new AuditLogQuery { Project = "erp" }).Items;
            Assert.Equal(2, entries.Count);
            AuditEntry ownerEntry = Assert.Single(entries, e => e.Sql == "db_schema:ORDERS 归属");
            Assert.True(ownerEntry.Success);
            AuditEntry entry = Assert.Single(entries, e => e.Sql == "db_schema:ORDERS");
            Assert.False(entry.Success);
            Assert.StartsWith("未处理异常: ", entry.Error);
        }

        Assert.StartsWith("FAIL QUERY_UNHANDLED @erp/dev: 未处理异常:", text);
    }

    // ───────── 审计结果记录：db_schema 成功路径落盘 sections 格式 result_json（doc/20260902 审计结果记录） ─────────

    [Fact]
    public async Task Success_WritesSectionsResultJsonToAudit()
    {
        var stub = new SchemaStubProvider(DatabaseType.MySql)
        {
            Sections = new List<SchemaSection>
            {
                new("columns", QueryResult.Ok("erp", "MySql",
                    new List<string> { "column_name", "data_type" },
                    new List<object?[]> { new object?[] { "id", "int" } }, 1000, false, 1, "dev")),
                new("indexes", QueryResult.Ok("erp", "MySql",
                    new List<string> { "index_name" },
                    new List<object?[]> { new object?[] { "pk_orders" } }, 1000, false, 1, "dev")),
            }
        };
        var (tool, audit) = CreateToolWithAudit(stub,
            """{"erp":{"defaultEnvironment":"dev","environments":{"dev":{"type":"mysql","connectionString":"cs"}}}}""");
        // audit 不用 using：先 DisposeAsync 排空队列并落盘，之后还要查库

        string text = await tool.GetSchema("erp", table: "ORDERS");

        Assert.StartsWith("OK table=ORDERS", text);
        await audit.DisposeAsync(); // 排空队列，保证审计落盘

        using var conn = new SqliteConnection($"Data Source={Path.Combine(_tempDir, "audit.db")}");
        conn.Open();
        using (var logCmd = conn.CreateCommand())
        {
            logCmd.CommandText = "SELECT success FROM audit_log WHERE sql = 'db_schema:ORDERS'";
            Assert.Equal(1L, (long)logCmd.ExecuteScalar()!); // 成功记录一条
        }
        using (var resultCmd = conn.CreateCommand())
        {
            resultCmd.CommandText = "SELECT result_json FROM audit_log_result WHERE audit_id = (SELECT id FROM audit_log WHERE sql = 'db_schema:ORDERS')";
            string json = (string)resultCmd.ExecuteScalar()!;
            Assert.Contains("\"sections\"", json);          // 多段格式与 db_query 单结果格式区分
            Assert.Contains("\"name\":\"columns\"", json);
            Assert.Contains("\"name\":\"indexes\"", json);
            Assert.Contains("pk_orders", json);             // 段内数据在
        }
    }

    [Fact]
    public async Task InternalSearchAudits_OwnerSearchSuccess_IsRecorded()
    {
        // 归属查询的结果不进总审计：成功也要记一条（行数、耗时），否则 Oracle 单表模式每次调用新增的字典查询成功时一条都不进审计
        var stub = new SchemaStubProvider(DatabaseType.Oracle)
        {
            SchemaSearchHandler = (_, _) => Rows(OwnerColumns, Owner("APP_A", 32, 1)),
            Sections = new List<SchemaSection>
            {
                new("columns", OneColumnSection()),
                new("indexes", Rows(new[] { "index_name" }, new object?[] { "PK_WO" })),
                new("foreignKeys", Rows(new[] { "column_name" }, new object?[] { "LINE_ID" })),
            },
        };
        var (tool, audit) = CreateToolWithAudit(stub, DevOracleConfig);
        using (audit)
        {
            string text = await tool.GetSchema("erp", table: "WO");

            Assert.StartsWith("OK table=WO @erp/dev (oracle)", text);
            audit.Flush();
            IReadOnlyList<AuditEntry> entries = audit.Query(new AuditLogQuery { Project = "erp" }).Items;
            Assert.Equal(2, entries.Count);
            AuditEntry ownerEntry = Assert.Single(entries, e => e.Sql == "db_schema:WO 归属");
            Assert.True(ownerEntry.Success);
            Assert.Equal(1, ownerEntry.RowCount);
            Assert.Null(ownerEntry.Error);
            AuditEntry successEntry = Assert.Single(entries, e => e.Sql == "db_schema:WO");
            Assert.True(successEntry.Success);
        }
    }

    [Fact]
    public async Task InternalSearchAudits_FuzzyTableSearchSuccess_IsNotDuplicated()
    {
        // 模糊搜表名的结果由总审计记录：搜索本身成功时不再记一条，否则同一次调用记两条
        var stub = new SchemaStubProvider(DatabaseType.Oracle)
        {
            SchemaSearchHandler = (_, _) => Rows(OwnerColumns, Owner("APP_A", 32, 1)),
        };
        var (tool, audit) = CreateToolWithAudit(stub, DevOracleConfig);
        using (audit)
        {
            string text = await tool.GetSchema("erp", table: "WO%");

            Assert.StartsWith("OK tables~WO% @erp/dev (oracle)", text);
            audit.Flush();
            AuditEntry entry = Assert.Single(audit.Query(new AuditLogQuery { Project = "erp" }).Items); // 只有总审计
            Assert.Equal("db_schema:WO%", entry.Sql);
            Assert.True(entry.Success);
        }
    }

    // ───────── 耗时输出（使用审计 T11） ─────────
    // 本节三条单表用例用 Oracle 桩：Oracle 的单表模式先做归属解析，所以都设了 SchemaSearchHandler 返回一行归属结果
    //（当前 schema 的单个用户，不触发说明行）；耗时格式与方言无关

    /// <summary>
    /// 去掉 db_schema 状态行与各段头末尾的耗时。整段输出的断言都用它：状态行的总耗时是真实时间，
    /// 不能也不必写死；段头的耗时来自各段结果，由专门的用例验证。
    /// 只做测试辅助。要求行首是 "OK " 或 "# "、行内先出现 ")" 或 "[truncated]"、其后紧跟形如耗时的文本，
    /// 所以只会碰状态行和段头；理论上会误伤 sample 段里首列值以 "# " 开头、同行含 ")"、后面又跟着 " 3ms" 这类文本的数据行。
    /// </summary>
    internal static string StripElapsed(string text) =>
        Regex.Replace(text, @"(?<=^(?:OK|\#) [^\n]*?(?:\)|\[truncated\])) \d+(?:\.\d)?m?s", string.Empty, RegexOptions.Multiline);

    private const string OracleDevConfig =
        """{"erp":{"defaultEnvironment":"dev","environments":{"dev":{"type":"oracle","connectionString":"cs"}}}}""";

    [Fact]
    public async Task SectionHeaders_CarryEachSectionsOwnElapsed_TruncatedMarkerStaysAtLineEnd()
    {
        var stub = new SchemaStubProvider(DatabaseType.Oracle) { SchemaSearchHandler = (_, _) => Rows(OwnerColumns, Owner("APP_A", 32, 1)) };
        stub.Sections = new List<SchemaSection>
        {
            new("columns", QueryResult.Ok("erp", "Oracle", new List<string> { "column_name" },
                new List<object?[]> { new object?[] { "id" } }, 1000, false, 318, "dev")),
            new("indexes", QueryResult.Ok("erp", "Oracle", new List<string> { "index_name" },
                new List<object?[]> { new object?[] { "pk" } }, 1000, true, 4100, "dev")),
        };
        var tool = CreateTool(stub, OracleDevConfig);

        string text = await tool.GetSchema("erp", table: "ORDERS");

        Assert.Contains("\n# columns (1) 318ms\n", text);
        Assert.Contains("\n# indexes (1) 4.1s [truncated]\n", text); // 截断标记仍在行尾
    }

    [Fact]
    public async Task SectionElapsedZero_PrintsZeroMs()
    {
        var stub = new SchemaStubProvider(DatabaseType.Oracle) { SchemaSearchHandler = (_, _) => Rows(OwnerColumns, Owner("APP_A", 32, 1)) };
        stub.Sections = new List<SchemaSection>
        {
            new("columns", QueryResult.Ok("erp", "Oracle", new List<string> { "column_name" },
                new List<object?[]> { new object?[] { "id" } }, 1000, false, 0, "dev")),
        };
        var tool = CreateTool(stub, OracleDevConfig);

        string text = await tool.GetSchema("erp", table: "ORDERS");

        Assert.Contains("\n# columns (1) 0ms\n", text);
    }

    [Fact]
    public async Task SearchMode_StatusLineAndSectionHeaderCarryElapsed()
    {
        var stub = new SchemaStubProvider(DatabaseType.SqlServer)
        {
            SchemaSearchHandler = (sql, value) => QueryResult.Ok("erp", "SqlServer",
                new List<string> { "schema_name", "table_name" },
                new List<object?[]> { new object?[] { "dbo", "AUDIT_LOG" } }, 1000, false, 3, "dev"),
        };
        var tool = CreateTool(stub,
            """{"erp":{"defaultEnvironment":"dev","environments":{"dev":{"type":"sqlserver","connectionString":"cs"}}}}""");

        string text = await tool.GetSchema("erp", table: "AUD_T%");

        Assert.Matches(@"^OK tables~AUD_T% @erp/dev \(sqlserver\) \d+(?:\.\d)?m?s\n# tables \(1\) 3ms\n", text);
    }

    [Fact]
    public async Task Failure_NoElapsedInOutput()
    {
        var stub = new SchemaStubProvider(DatabaseType.MySql);
        stub.Sections = new List<SchemaSection>
        {
            new("columns", QueryResult.Fail("erp", "MySql", "元数据查询错误: 表不存在", "QUERY_ERROR", 3, "dev")),
        };
        var tool = CreateTool(stub,
            """{"erp":{"defaultEnvironment":"dev","environments":{"dev":{"type":"mysql","connectionString":"cs"}}}}""");

        string text = await tool.GetSchema("erp", table: "nope");

        Assert.Equal("FAIL QUERY_ERROR @erp/dev: 元数据查询错误: 表不存在", text); // 失败态不输出耗时，与 db_query 一致
    }

    [Fact]
    public async Task SectionFailure_AuditCarriesRealElapsed()
    {
        var stub = new SchemaStubProvider(DatabaseType.MySql) { SectionsDelay = TimeSpan.FromMilliseconds(50) };
        stub.Sections = new List<SchemaSection>
        {
            new("columns", QueryResult.Fail("erp", "MySql", "元数据查询错误: 表不存在", "QUERY_ERROR", 0, "dev")),
        };
        var (tool, audit) = CreateToolWithAudit(stub,
            """{"erp":{"defaultEnvironment":"dev","environments":{"dev":{"type":"mysql","connectionString":"cs"}}}}""");
        using (audit)
        {
            await tool.GetSchema("erp", table: "nope");
            audit.Flush();

            AuditEntry entry = Assert.Single(audit.Query(new AuditLogQuery { Project = "erp" }).Items);
            Assert.False(entry.Success);
            Assert.True(entry.ElapsedMs >= 30, $"实际 {entry.ElapsedMs}ms"); // 以前失败路径固定写 0
        }
    }

    [Fact]
    public async Task SearchFailure_AuditCarriesRealElapsed()
    {
        var stub = new SchemaStubProvider(DatabaseType.SqlServer)
        {
            SearchDelay = TimeSpan.FromMilliseconds(50),
            SchemaSearchHandler = (_, _) => QueryResult.Fail("erp", "SqlServer", "元数据查询错误: 表不存在", "QUERY_ERROR"),
        };
        var (tool, audit) = CreateToolWithAudit(stub,
            """{"erp":{"defaultEnvironment":"dev","environments":{"dev":{"type":"sqlserver","connectionString":"cs"}}}}""");
        using (audit)
        {
            await tool.GetSchema("erp", table: "NOPE%");
            audit.Flush();

            AuditEntry entry = Assert.Single(audit.Query(new AuditLogQuery { Project = "erp" }).Items);
            Assert.False(entry.Success);
            Assert.True(entry.ElapsedMs >= 30, $"实际 {entry.ElapsedMs}ms");
        }
    }

    [Fact]
    public async Task StatusLineElapsed_IsWholeCallStopwatch_NotSectionValues()
    {
        // 桩在返回段之前先等 50ms，而段结果自带的耗时都是 0：状态行的耗时只能来自工具层的整次调用计时。
        // 这里排除的是「取某段耗时或各段之和」（那样会输出 0ms）；不对真实耗时做数值断言
        var stub = new SchemaStubProvider(DatabaseType.Oracle)
        {
            SectionsDelay = TimeSpan.FromMilliseconds(50),
            SchemaSearchHandler = (_, _) => Rows(OwnerColumns, Owner("APP_A", 32, 1)),
        };
        stub.Sections = new List<SchemaSection>
        {
            new("columns", QueryResult.Ok("erp", "Oracle", new List<string> { "column_name" },
                new List<object?[]> { new object?[] { "id" } }, 1000, false, 0, "dev")),
        };
        var tool = CreateTool(stub, OracleDevConfig);

        string statusLine = (await tool.GetSchema("erp", table: "ORDERS")).Split('\n')[0];

        Assert.Matches(@"^OK table=ORDERS @erp/dev \(oracle\) \d+(?:\.\d)?m?s$", statusLine);
        Assert.DoesNotContain(" 0ms", statusLine);
    }

    // ───────── 采样改服务端限行（使用审计 T7） ─────────

    [Fact]
    public async Task Sample_SqlServer_UsesTopN_WithNoLock_NoTruncatedMark()
    {
        var stub = new SchemaStubProvider(DatabaseType.SqlServer)
        {
            Sections = new List<SchemaSection> { new("columns", OneColumnSection()) },
        };
        var tool = CreateTool(stub, DevSqlServerConfig);

        string text = await tool.GetSchema("erp", table: "orders", sample: 5);

        Assert.Equal("SELECT TOP (5) * FROM orders WITH (NOLOCK)", stub.LastSampleSql);
        Assert.Contains("# sample (1)\n", StripElapsed(text));
        Assert.DoesNotContain("[truncated", text);
    }

    [Fact]
    public async Task Sample_MaxRowsLowerThanSample_UsesCappedRowsInStatementAndExecution()
    {
        // 上限真正生效：语句与执行上限必须同取 cappedRows，否则服务端多返回行会把采样段标成 truncated
        var stub = new SchemaStubProvider(DatabaseType.SqlServer)
        {
            Sections = new List<SchemaSection> { new("columns", OneColumnSection()) },
        };
        var tool = CreateTool(stub,
            """{"erp":{"defaultEnvironment":"dev","environments":{"dev":{"type":"sqlserver","connectionString":"cs","maxRows":2}}}}""");

        await tool.GetSchema("erp", table: "orders", sample: 5);

        Assert.Equal("SELECT TOP (2) * FROM orders WITH (NOLOCK)", stub.LastSampleSql);
        Assert.Equal(2, stub.LastSampleMaxRows);
    }

    [Theory]
    [InlineData("NOLOCK")]
    [InlineData("WITH")] // skill 里写的是「被阻止的关键字是 NOLOCK/WITH」：只禁了 WITH 的环境也不加提示
    public async Task Sample_EnvironmentDisablesHintKeyword_OmitsHint(string disabledKeyword)
    {
        var stub = new SchemaStubProvider(DatabaseType.SqlServer)
        {
            Sections = new List<SchemaSection> { new("columns", OneColumnSection()) },
        };
        var tool = CreateTool(stub,
            """{"erp":{"defaultEnvironment":"dev","environments":{"dev":{"type":"sqlserver","connectionString":"cs","disabledKeywords":["NOLOCK"]}}}}"""
                .Replace("NOLOCK", disabledKeyword));

        await tool.GetSchema("erp", table: "orders", sample: 5);

        Assert.Equal("SELECT TOP (5) * FROM orders", stub.LastSampleSql);
    }

    [Fact]
    public async Task Sample_Oracle_UnqualifiedTable_UsesResolvedOwnerQualifiedName()
    {
        var stub = new SchemaStubProvider(DatabaseType.Oracle)
        {
            SchemaSearchHandler = (_, _) => Rows(OwnerColumns, Owner("UAT_A", 30, 0), Owner("APP_A", 32, 0)),
            Sections = new List<SchemaSection> { new("columns", OneColumnSection()) },
        };
        var tool = CreateTool(stub, DevOracleConfig);

        await tool.GetSchema("erp", table: "WO", sample: 3);

        Assert.Equal("SELECT * FROM APP_A.WO WHERE ROWNUM <= 3", stub.LastSampleSql); // 不带前缀的 WO 在登录账号的默认 schema 下查不到
    }

    [Fact]
    public async Task Sample_Oracle_SynonymName_UsesNameAsTyped()
    {
        var stub = new SchemaStubProvider(DatabaseType.Oracle)
        {
            SchemaSearchHandler = (sql, value) => value != "V$SESSION"
                ? Rows(OwnerColumns, Owner("SYS", 103, 0))
                : sql.Contains("all_synonyms")
                    ? Rows(SynonymColumns, new object?[] { "PUBLIC", "SYS", "V_$SESSION", null })
                    : Rows(OwnerColumns),
            Sections = new List<SchemaSection> { new("columns", OneColumnSection()) },
        };
        var tool = CreateTool(stub, DevOracleConfig);

        await tool.GetSchema("erp", table: "V$SESSION", sample: 3);

        Assert.Equal("SELECT * FROM V$SESSION WHERE ROWNUM <= 3", stub.LastSampleSql); // 同义词本身能被 SQL 解析
    }

    [Fact]
    public async Task Sample_Oracle_ResolvedOwnerNotPlainIdentifier_SkipsSampleWithNote()
    {
        var stub = new SchemaStubProvider(DatabaseType.Oracle)
        {
            SchemaSearchHandler = (_, _) => Rows(OwnerColumns, Owner("ODD NAME", 3, 0)),
            Sections = new List<SchemaSection> { new("columns", OneColumnSection()) },
        };
        var tool = CreateTool(stub, DevOracleConfig);

        string text = await tool.GetSchema("erp", table: "WO", sample: 3);

        Assert.Null(stub.LastSampleSql);
        Assert.StartsWith("OK table=WO @erp/dev (oracle)\n# columns (1)\ncolumn_name\nID", StripElapsed(text)); // 结构信息照常返回
        Assert.EndsWith("\n提示: 未采样：所属用户名不是常规标识符", text);
    }

    [Fact]
    public async Task Sample_Oracle_OwnerWithDot_SkipsSampleWithNote()
    {
        // IsPlainIdentifier 先取点号后的末段：归属查询返回 A.B 时它只看 B，点号前的内容不经任何校验。
        // 采样语句不经 SqlGuard，这里是唯一的信任边界，整串带点号就必须跳过采样
        var stub = new SchemaStubProvider(DatabaseType.Oracle)
        {
            SchemaSearchHandler = (_, _) => Rows(OwnerColumns, Owner("A.B", 3, 0)),
            Sections = new List<SchemaSection> { new("columns", OneColumnSection()) },
        };
        var tool = CreateTool(stub, DevOracleConfig);

        string text = await tool.GetSchema("erp", table: "WO", sample: 3);

        Assert.Null(stub.LastSampleSql);
        Assert.EndsWith("\n提示: 未采样：所属用户名不是常规标识符", text);
    }

    [Fact]
    public async Task Sample_Failure_KeepsSections_AndAppendsNote()
    {
        var stub = new SchemaStubProvider(DatabaseType.Oracle)
        {
            // 带前缀也要先过归属查询：桩的默认处理返回的是 ["dbo","T1","C1"]，匹配不到 APP_A 会变成 TABLE_NOT_FOUND
            SchemaSearchHandler = (_, _) => Rows(OwnerColumns, Owner("APP_A", 32, 0)),
            Sections = new List<SchemaSection> { new("columns", OneColumnSection()) },
            SampleResult = QueryResult.Fail("erp", "Oracle", "ORA-00942: table or view does not exist", "QUERY_ERROR", 10, "dev"),
        };
        var (tool, audit) = CreateToolWithAudit(stub, DevOracleConfig);
        using (audit)
        {
            string text = await tool.GetSchema("erp", table: "APP_A.WO", sample: 3);

            Assert.StartsWith("OK table=APP_A.WO @erp/dev (oracle)\n# columns (1)\ncolumn_name\nID", StripElapsed(text));
            Assert.EndsWith("\n提示: 采样失败: ORA-00942: table or view does not exist", text);
            Assert.DoesNotContain("# sample", text);

            // 采样失败记一条失败审计；整次调用仍成功，再记一条总审计；带前缀时的归属查询成功另记一条（共三条）
            audit.Flush();
            IReadOnlyList<AuditEntry> entries = audit.Query(new AuditLogQuery { Project = "erp" }).Items;
            Assert.Equal(3, entries.Count);
            AuditEntry ownerEntry = Assert.Single(entries, e => e.Sql == "db_schema:APP_A.WO 归属");
            Assert.True(ownerEntry.Success);
            AuditEntry sampleEntry = Assert.Single(entries, e => e.Sql == "db_schema:APP_A.WO sample");
            Assert.False(sampleEntry.Success);
            Assert.Equal("ORA-00942: table or view does not exist", sampleEntry.Error);
            AuditEntry successEntry = Assert.Single(entries, e => e.Sql == "db_schema:APP_A.WO");
            Assert.True(successEntry.Success);
        }
    }

    [Fact]
    public async Task Sample_RateLimited_KeepsSections_AndAppendsNote()
    {
        // 限流落在采样阶段：列 / 索引 / 外键已经取到，后果与采样失败相同——同样降级成 OK + 结构信息 + 提示行，不整单 FAIL RATE_LIMITED
        var rateLimited = new QueryRateLimitedException("erp", "dev", 30, 1);
        var stub = new SchemaStubProvider(DatabaseType.SqlServer)
        {
            Sections = new List<SchemaSection> { new("columns", OneColumnSection()) },
            SampleThrows = rateLimited,
        };
        var (tool, audit) = CreateToolWithAudit(stub, DevSqlServerConfig);
        using (audit)
        {
            string text = await tool.GetSchema("erp", table: "WO", sample: 3);

            Assert.StartsWith("OK table=WO @erp/dev (sqlserver)", StripElapsed(text));
            Assert.Contains("# columns", text);
            Assert.DoesNotContain("# sample", text);
            Assert.EndsWith("\n提示: 采样失败: " + rateLimited.Message, text);

            // 采样限流记一条失败审计；整次调用仍成功，再记一条总审计（共两条）
            audit.Flush();
            IReadOnlyList<AuditEntry> entries = audit.Query(new AuditLogQuery { Project = "erp" }).Items;
            Assert.Equal(2, entries.Count);
            AuditEntry sampleEntry = Assert.Single(entries, e => e.Sql == "db_schema:WO sample");
            Assert.False(sampleEntry.Success);
            Assert.Equal(rateLimited.Message, sampleEntry.Error);
            AuditEntry successEntry = Assert.Single(entries, e => e.Sql == "db_schema:WO"); // 总审计只有这一条且成功：没有 RATE_LIMITED 的失败总审计
            Assert.True(successEntry.Success);
        }
    }

    [Fact]
    public async Task Sample_Canceled_ReturnsQueryCanceled_AndWritesAudit()
    {
        // 客户端在采样阶段取消：与三段块一致返回 FAIL QUERY_CANCELED（客户端已经放弃，返回 OK + 三段没有意义），并记一条采样的失败审计
        var stub = new SchemaStubProvider(DatabaseType.SqlServer)
        {
            Sections = new List<SchemaSection> { new("columns", OneColumnSection()) },
            SampleThrows = new OperationCanceledException(),
        };
        var (tool, audit) = CreateToolWithAudit(stub, DevSqlServerConfig);
        using (audit)
        {
            string text = await tool.GetSchema("erp", table: "WO", sample: 3);

            Assert.Equal("FAIL QUERY_CANCELED @erp/dev: 查询被取消", text);
            audit.Flush();
            AuditEntry entry = Assert.Single(audit.Query(new AuditLogQuery { Project = "erp" }).Items); // 只有这一条：没有成功总审计
            Assert.Equal("db_schema:WO sample", entry.Sql);
            Assert.False(entry.Success);
            Assert.StartsWith("查询被取消", entry.Error);
        }
    }

    [Fact]
    public async Task Sample_AmbiguityNoteAndSampleFailure_BothNotes_InFixedOrder()
    {
        var stub = new SchemaStubProvider(DatabaseType.Oracle)
        {
            SchemaSearchHandler = (_, _) => Rows(OwnerColumns, Owner("UAT_A", 30, 0), Owner("APP_A", 32, 0)),
            Sections = new List<SchemaSection> { new("columns", OneColumnSection()) },
            SampleResult = QueryResult.Fail("erp", "Oracle", "ORA-01031: insufficient privileges", "QUERY_ERROR", 10, "dev"),
        };
        var tool = CreateTool(stub, DevOracleConfig);

        string text = await tool.GetSchema("erp", table: "WO", sample: 3);

        Assert.EndsWith(
            "\n提示: 表 WO 在多个用户下存在（APP_A、UAT_A），当前账号默认 schema 下没有，已显示 APP_A（列数最多，并列时取用户名排序靠前的）；要查指定用户请写 用户名.表名" +
            "\n提示: 采样失败: ORA-01031: insufficient privileges",
            text);
    }

    internal sealed class SchemaStubProvider : IDatabaseProvider
    {
        public DatabaseType DatabaseType { get; }
        public List<SchemaSection> Sections { get; set; } = new();
        public string? LastSampleSql { get; private set; }
        public int LastSampleMaxRows { get; private set; }
        /// <summary>非 null 时 ExecuteQueryAsync（采样）返回它：注入采样失败用。</summary>
        public QueryResult? SampleResult { get; set; }
        /// <summary>非 null 时 ExecuteQueryAsync（采样）以它为异常结束：注入采样阶段的限流 / 取消用。</summary>
        public Exception? SampleThrows { get; set; }
        public Exception? GetSchemaThrows { get; set; }
        // 模糊搜索/列名反查模式（P2）断言用：记录 (sql, value)，可注入返回结果
        public List<(string Sql, string Value)> SchemaSearchCalls { get; } = new();
        public Func<string, string, QueryResult>? SchemaSearchHandler { get; set; }
        public SchemaStubProvider(DatabaseType type) => DatabaseType = type;

        /// <summary>返回段之前的等待：断言失败审计带真实耗时的用例用它。</summary>
        public TimeSpan SectionsDelay { get; set; }
        /// <summary>模糊搜 / 列名反查返回之前的等待，作用同上。</summary>
        public TimeSpan SearchDelay { get; set; }

        public async Task<QueryResult> ExecuteSchemaQueryAsync(string project, ResolvedDatabase db, string sql, string paramValue, CancellationToken ct)
        {
            SchemaSearchCalls.Add((sql, paramValue));
            if (SearchDelay > TimeSpan.Zero) await Task.Delay(SearchDelay, ct);
            return SchemaSearchHandler is not null
                ? SchemaSearchHandler(sql, paramValue)
                : QueryResult.Ok(project, db.Type.ToString(),
                    new List<string> { "schema_name", "table_name", "column_name" },
                    new List<object?[]> { new object?[] { "dbo", "T1", "C1" } }, 1000, false, 1, db.Environment);
        }

        public async Task<IReadOnlyList<SchemaSection>> GetSchemaAsync(string project, ResolvedDatabase db, string? table, CancellationToken ct)
        {
            if (SectionsDelay > TimeSpan.Zero) await Task.Delay(SectionsDelay, ct);
            if (GetSchemaThrows is not null) throw GetSchemaThrows;
            return Sections;
        }

        /// <summary>单表详情的调用记录（三段查询用的表名, 归属用户）：断言工具层解析出的归属用。</summary>
        public List<(string? Table, string? Owner)> SchemaDetailCalls { get; } = new();
        /// <summary>可注入的段返回（拿得到表名与归属用户）；不设时沿用 Sections。</summary>
        public Func<string?, string?, Task<IReadOnlyList<SchemaSection>>>? SchemaDetailHandler { get; set; }

        public async Task<IReadOnlyList<SchemaSection>> GetSchemaAsync(string project, ResolvedDatabase db, string? table, string? owner, CancellationToken ct)
        {
            SchemaDetailCalls.Add((table, owner));
            return SchemaDetailHandler is not null
                ? await SchemaDetailHandler(table, owner)
                : await GetSchemaAsync(project, db, table, ct);
        }

        public Task<QueryResult> ExecuteSchemaQueryAsync(string project, ResolvedDatabase db, string sql, string paramValue, string? owner, CancellationToken ct)
            => ExecuteSchemaQueryAsync(project, db, sql, paramValue, ct);

        public Task<QueryResult> ExecuteQueryAsync(string project, ResolvedDatabase db, string sql, int maxRows, CancellationToken ct)
        {
            LastSampleSql = sql;
            LastSampleMaxRows = maxRows;
            // 异常用 Task.FromException 而不是同步 throw：真实 provider 是 async 方法，异常在调用方 await 时才抛出
            return SampleThrows is not null
                ? Task.FromException<QueryResult>(SampleThrows)
                : Task.FromResult(SampleResult ?? QueryResult.Ok(project, db.Type.ToString(),
                    new List<string> { "c" }, new List<object?[]> { new object?[] { 1 } }, maxRows, false, 1, db.Environment));
        }

        public Task<QueryResult> ExecuteNonQueryAsync(string project, ResolvedDatabase db, string sql, CancellationToken ct)
            => throw new NotSupportedException("db_schema 不执行写操作");
        public Task<QueryResult> ExplainAsync(string project, ResolvedDatabase db, string sql, CancellationToken ct)
            => throw new NotSupportedException("db_schema 不执行 explain");
        public Task<(bool Success, long ElapsedMs, string? Error)> TestConnectionAsync(string cs, int t, CancellationToken ct)
            => throw new NotSupportedException();
    }
}
