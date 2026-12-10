using System.Collections;
using System.Data;
using System.Data.Common;
using McpDbTools.Server.Configuration;
using McpDbTools.Server.Database;
using DatabaseType = McpDbTools.Server.Configuration.DatabaseType;

namespace McpDbTools.Tests;

/// <summary>
/// 元数据占位符方言适配的防回归测试（doc/20260902-bug报告-db_schema-Oracle元数据查询ORA-00936）：
/// ODP.NET 仅识别 : 前缀绑定变量，Oracle 路径最终 CommandText/参数名不得含 @table（否则真库报 ORA-00936）；
/// 默认前缀（SqlClient/MySqlConnector/Npgsql 兼容 @）保持原样零改动。
/// 用短路 fake ADO.NET 走基类真实执行路径（纯逻辑 stub 测不到绑定层，正是原 bug 的单测盲区）：
/// fake command 记录 CommandText 与参数后抛 DbException 短路，无需实现 reader。
/// </summary>
public class ProviderSchemaPlaceholderTests
{
    // ───────── 短路 fake ADO.NET ─────────

    private sealed class FakeDbException(string message) : DbException(message);

    private sealed class FakeDbConnection : DbConnection
    {
        public List<FakeDbCommand> Commands { get; } = new();
        /// <summary>执行前先等待的时长：计时用例用它制造一段确定的执行耗时。</summary>
        public TimeSpan ExecuteDelay { get; set; }
        /// <summary>true 时命令返回带数据的 reader（走完成功路径）；false 时命令抛 DbException 短路。</summary>
        public bool ReturnReader { get; set; }
        /// <summary>true 时返回的 reader 只有列、没有数据行（ReturnReader 为 true 时才生效）：验证列段 0 行短路用。</summary>
        public bool ReturnEmptyReader { get; set; }

        public override string ConnectionString { get; set; } = string.Empty;
        public override string Database => "fake";
        public override string DataSource => "fake";
        public override string ServerVersion => "0";
        public override ConnectionState State => ConnectionState.Open;
        public override void ChangeDatabase(string databaseName) { }
        public override void Close() { }
        public override void Open() { }
        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel)
            => throw new NotSupportedException();
        protected override DbCommand CreateDbCommand()
        {
            var cmd = new FakeDbCommand(this) { ExecuteDelay = ExecuteDelay, ReturnReader = ReturnReader, ReturnEmptyReader = ReturnEmptyReader };
            Commands.Add(cmd);
            return cmd;
        }
    }

    private sealed class FakeDbParameterCollection : DbParameterCollection
    {
        private readonly List<DbParameter> _items = new();
        public override int Count => _items.Count;
        public override object SyncRoot => _items;
        public override int Add(object value) { _items.Add((DbParameter)value); return _items.Count - 1; }
        public override void AddRange(Array values) { foreach (object v in values) _items.Add((DbParameter)v); }
        public override void Clear() => _items.Clear();
        public override bool Contains(object value) => _items.Contains((DbParameter)value);
        public override bool Contains(string value) => IndexOf(value) >= 0;
        public override void CopyTo(Array array, int index) => ((ICollection)_items).CopyTo(array, index);
        public override IEnumerator GetEnumerator() => _items.GetEnumerator();
        public override int IndexOf(object value) => _items.IndexOf((DbParameter)value);
        public override int IndexOf(string parameterName) => _items.FindIndex(p => p.ParameterName == parameterName);
        public override void Insert(int index, object value) => _items.Insert(index, (DbParameter)value);
        public override void Remove(object value) => _items.Remove((DbParameter)value);
        public override void RemoveAt(int index) => _items.RemoveAt(index);
        public override void RemoveAt(string parameterName) => _items.RemoveAt(IndexOf(parameterName));
        protected override DbParameter GetParameter(int index) => _items[index];
        protected override DbParameter GetParameter(string parameterName) => _items[IndexOf(parameterName)];
        protected override void SetParameter(int index, DbParameter value) => _items[index] = value;
        protected override void SetParameter(string parameterName, DbParameter value) => _items[IndexOf(parameterName)] = value;
    }

    private sealed class FakeDbCommand(FakeDbConnection owner) : DbCommand
    {
        public List<FakeDbParameter> CapturedParameters { get; } = new();
        public TimeSpan ExecuteDelay { get; set; }
        public bool ReturnReader { get; set; }
        public bool ReturnEmptyReader { get; set; }

        public override string CommandText { get; set; } = string.Empty;
        public override int CommandTimeout { get; set; }
        public override CommandType CommandType { get; set; }
        public override bool DesignTimeVisible { get; set; }
        public override UpdateRowSource UpdatedRowSource { get; set; }
        protected override DbConnection? DbConnection { get; set; } = owner;
        protected override DbTransaction? DbTransaction { get; set; }
        protected override DbParameterCollection DbParameterCollection { get; } = new FakeDbParameterCollection();

        public override void Cancel() { }
        public override void Prepare() { }
        protected override DbParameter CreateDbParameter()
        {
            var p = new FakeDbParameter();
            CapturedParameters.Add(p);
            return p;
        }
        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
            => throw new FakeDbException("short-circuit: captured before reader");

        protected override async Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken)
        {
            if (ExecuteDelay > TimeSpan.Zero)
            {
                await Task.Delay(ExecuteDelay, cancellationToken);
            }
            if (!ReturnReader)
            {
                return await base.ExecuteDbDataReaderAsync(behavior, cancellationToken); // 转调同步版，那里抛 DbException
            }
            // 默认带一行数据的 reader：列段 0 行会被当成「表不存在」而短路返回，
            // 要验这条分支时用 ReturnEmptyReader 打开（只有列、没有数据行）
            var table = new DataTable();
            table.Columns.Add("c", typeof(int));
            if (!ReturnEmptyReader)
            {
                table.Rows.Add(1);
            }
            return new DataTableReader(table);
        }
        public override int ExecuteNonQuery() => throw new FakeDbException("short-circuit: captured before non-query");
        public override object? ExecuteScalar() => throw new NotSupportedException();
    }

    private sealed class FakeDbParameter : DbParameter
    {
        public override DbType DbType { get; set; }
        public override ParameterDirection Direction { get; set; }
        public override bool IsNullable { get; set; }
        public override string ParameterName { get; set; } = string.Empty;
        public override int Size { get; set; }
        public override string SourceColumn { get; set; } = string.Empty;
        public override bool SourceColumnNullMapping { get; set; }
        public override DataRowVersion SourceVersion { get; set; }
        public override object? Value { get; set; }
        public override void ResetDbType() { }
    }

    // ───────── stub provider：仅覆写占位符方言形式，连接返回短路 fake ─────────

    private sealed class OracleStubProvider : DatabaseProviderBase
    {
        public override DatabaseType DatabaseType => DatabaseType.Oracle;
        protected override (string Token, string ParamName) SchemaPlaceholder => (":tbl", ":tbl");
        // 与 OracleProvider 的覆写保持一致：ODP.NET 只认冒号前缀，owner 占位符同为 :own
        protected override (string Token, string ParamName) OwnerSchemaPlaceholder => (":own", ":own");
        private readonly FakeDbConnection _conn = new();
        public FakeDbConnection Connection => _conn;
        protected override DbConnection CreateConnection(string connectionString) => _conn;
    }

    private sealed class DefaultPrefixStubProvider : DatabaseProviderBase
    {
        public override DatabaseType DatabaseType => DatabaseType.SqlServer;
        private readonly FakeDbConnection _conn = new();
        public FakeDbConnection Connection => _conn;
        protected override DbConnection CreateConnection(string connectionString) => _conn;
    }

    private static ResolvedDatabase MakeDb(DatabaseType type) => new()
    {
        ProjectName = "erp",
        Environment = "prod",
        RequiresVpn = true,
        Type = type,
        ConnectionString = "cs",
        DatabaseName = null,
        IsProduction = true,
        AllowWrite = false,
        BlockFuzzyMatch = false,
        MaxRows = 1000,
        CommandTimeout = 30,
        ReadCommandTimeout = 30,
        MaxPoolSize = 100,
        ConnectTimeoutSeconds = 15,
        MaxConcurrency = 4,
        MaxConcurrencyWaitSeconds = 30,
        DisabledKeywords = new HashSet<string>()
    };

    // ───────── 纯函数 ─────────

    [Fact]
    public void AdaptSchemaTemplate_Oracle_ReplacesAtWithColon()
    {
        var provider = new OracleStubProvider();
        (string sql, string paramName) = provider.AdaptSchemaTemplate("WHERE t.table_name = UPPER(@table) ESCAPE '!'");

        Assert.Equal("WHERE t.table_name = UPPER(:tbl) ESCAPE '!'", sql);
        Assert.Equal(":tbl", paramName);
        Assert.DoesNotContain("@table", sql);
    }

    [Fact]
    public void AdaptSchemaTemplate_DefaultPrefix_ReturnsTemplateUnchanged()
    {
        var provider = new DefaultPrefixStubProvider();
        const string template = "WHERE c.table_name = UPPER(@table)";
        (string sql, string paramName) = provider.AdaptSchemaTemplate(template);

        Assert.Same(template, sql); // 默认前缀零替换，字节不变
        Assert.Equal("@table", paramName);
    }

    // ───────── 执行路径接线（GetSchemaAsync 表详情三段） ─────────
    // Oracle 单表三段现在都带用户参数：不带用户的调用由守卫拒绝（见文件末尾 GetSchemaAsync_OracleTableWithoutOwner_Throws_MustResolveOwnerFirst）

    [Fact]
    public async Task GetSchemaAsync_DefaultPrefix_KeepsAtPlaceholder()
    {
        var provider = new DefaultPrefixStubProvider();

        await provider.GetSchemaAsync("erp", MakeDb(DatabaseType.SqlServer), "ORDERS", CancellationToken.None);

        FakeDbCommand cmd = Assert.Single(provider.Connection.Commands);
        Assert.Contains("@table", cmd.CommandText);
        FakeDbParameter p = Assert.Single(cmd.CapturedParameters);
        Assert.Equal("@table", p.ParameterName);
    }

    [Fact]
    public async Task GetSchemaAsync_ColumnsSectionReturnsNoRows_ShortCircuitsToTableNotFound()
    {
        // 列段 0 行即查不到（一张表不可能没有列）：SQL Server / PostgreSQL / MySQL 查不到表时都靠这条短路返回 TABLE_NOT_FOUND，
        // 索引段、外键段不再执行。用 SQL Server 验证（默认前缀、不带用户的主路径）
        var provider = new DefaultPrefixStubProvider();
        provider.Connection.ReturnReader = true;
        provider.Connection.ReturnEmptyReader = true;

        IReadOnlyList<SchemaSection> sections = await provider.GetSchemaAsync("erp", MakeDb(DatabaseType.SqlServer), "ORDERS", CancellationToken.None);

        SchemaSection section = Assert.Single(sections);
        Assert.Equal("columns", section.Name);
        Assert.False(section.Result.Success);
        Assert.Equal("TABLE_NOT_FOUND", section.Result.ErrorCode);
        Assert.Equal(SchemaTarget.NotFoundMessage("ORDERS"), section.Result.Error);
        Assert.Single(provider.Connection.Commands); // 只执行了列段：索引段、外键段没有发出
    }

    // ───────── 执行路径接线（ExecuteSchemaQueryAsync：模糊搜索/列名反查/错误自愈共用） ─────────

    [Fact]
    public async Task ExecuteSchemaQueryAsync_Oracle_CommandTextAndParamUseColonPlaceholder()
    {
        var provider = new OracleStubProvider();
        string likeSql = SchemaDialects.TablesLikeSql(DatabaseType.Oracle);

        await provider.ExecuteSchemaQueryAsync("erp", MakeDb(DatabaseType.Oracle), likeSql, "ORD%", CancellationToken.None);

        FakeDbCommand cmd = Assert.Single(provider.Connection.Commands);
        Assert.Contains(":tbl", cmd.CommandText);
        Assert.DoesNotContain("@table", cmd.CommandText);
        Assert.DoesNotContain("@", cmd.CommandText); // 模糊模板含 ESCAPE '!'，全文不得残留任何 @
        FakeDbParameter p = Assert.Single(cmd.CapturedParameters);
        Assert.Equal(":tbl", p.ParameterName);
        Assert.Equal("ORD%", p.Value);
    }

    [Fact]
    public async Task ExecuteSchemaQueryAsync_DefaultPrefix_KeepsAtPlaceholder()
    {
        var provider = new DefaultPrefixStubProvider();
        string likeSql = SchemaDialects.TablesLikeSql(DatabaseType.SqlServer);

        await provider.ExecuteSchemaQueryAsync("erp", MakeDb(DatabaseType.SqlServer), likeSql, "ORD%", CancellationToken.None);

        FakeDbCommand cmd = Assert.Single(provider.Connection.Commands);
        Assert.Contains("@table", cmd.CommandText);
        FakeDbParameter p = Assert.Single(cmd.CapturedParameters);
        Assert.Equal("@table", p.ParameterName);
    }

    // ───────── 元数据查询计时（使用审计 T11）：每段 / 每条结果带自己的执行耗时 ─────────
    // 只断言下限：fake 命令先等 30ms，结果必须盖住这段等待；不对真实耗时做数值断言，也不设上限。下限断言不区分「每段各自计时」和「一个累计计时器」（两者都盖得住）；要区分得设上限，会带来偶发，所以不设。

    private static readonly TimeSpan SectionWait = TimeSpan.FromMilliseconds(30);

    [Fact]
    public async Task GetSchemaAsync_EachSectionCarriesItsOwnElapsed()
    {
        var provider = new DefaultPrefixStubProvider();
        provider.Connection.ExecuteDelay = SectionWait;
        provider.Connection.ReturnReader = true;

        IReadOnlyList<SchemaSection> sections = await provider.GetSchemaAsync("erp", MakeDb(DatabaseType.SqlServer), "ORDERS", CancellationToken.None);

        // fake 每段返回一行，所以不论 A 组的「列段 0 行短路」有没有实施，这里都拿得到三段
        Assert.Equal(new[] { "columns", "indexes", "foreignKeys" }, sections.Select(s => s.Name));
        Assert.All(sections, s => Assert.True(s.Result.Success, s.Result.Error));
        Assert.All(sections, s => Assert.True(s.Result.ExecutionTimeMs >= 20, $"{s.Name}: {s.Result.ExecutionTimeMs}ms")); // 以前固定写 0
    }

    [Fact]
    public async Task ExecuteSchemaQueryAsync_SuccessCarriesElapsed()
    {
        var provider = new DefaultPrefixStubProvider();
        provider.Connection.ExecuteDelay = SectionWait;
        provider.Connection.ReturnReader = true;

        QueryResult r = await provider.ExecuteSchemaQueryAsync("erp", MakeDb(DatabaseType.SqlServer),
            SchemaDialects.TablesLikeSql(DatabaseType.SqlServer), "ORD%", CancellationToken.None);

        Assert.True(r.Success, r.Error);
        Assert.True(r.ExecutionTimeMs >= 20, $"实际 {r.ExecutionTimeMs}ms");
    }

    [Fact]
    public async Task ExecuteSchemaQueryAsync_FailureCarriesElapsed()
    {
        // 短路 fake（先等 30ms，再执行即抛）：失败结果同样带已用时间
        var provider = new DefaultPrefixStubProvider();
        provider.Connection.ExecuteDelay = SectionWait;

        QueryResult r = await provider.ExecuteSchemaQueryAsync("erp", MakeDb(DatabaseType.SqlServer),
            SchemaDialects.TablesLikeSql(DatabaseType.SqlServer), "ORD%", CancellationToken.None);

        Assert.Equal("QUERY_ERROR", r.ErrorCode);
        Assert.True(r.ExecutionTimeMs >= 20, $"实际 {r.ExecutionTimeMs}ms");
    }

    [Fact]
    public async Task GetSchemaAsync_SectionFailureCarriesElapsed()
    {
        // 短路 fake（等待后执行即抛）：段内失败带的是这一段已用的时间（以前固定写 0）
        var provider = new DefaultPrefixStubProvider();
        provider.Connection.ExecuteDelay = SectionWait;

        IReadOnlyList<SchemaSection> sections = await provider.GetSchemaAsync("erp", MakeDb(DatabaseType.SqlServer), "ORDERS", CancellationToken.None);

        SchemaSection section = Assert.Single(sections);
        Assert.Equal("columns", section.Name);
        Assert.Equal("QUERY_ERROR", section.Result.ErrorCode);
        Assert.True(section.Result.ExecutionTimeMs >= 20, $"实际 {section.Result.ExecutionTimeMs}ms");
    }

    // ───────── 建连成功之后的驱动异常仍归执行阶段（使用审计 T9 的反向断言） ─────────

    [Fact]
    public async Task ExecuteQueryAsync_ExecutePhaseDbException_StaysQueryError()
    {
        QueryResult r = await new DefaultPrefixStubProvider()
            .ExecuteQueryAsync("erp", MakeDb(DatabaseType.SqlServer), "SELECT 1", 10, CancellationToken.None);

        Assert.Equal("QUERY_ERROR", r.ErrorCode);
        Assert.StartsWith("查询执行错误: short-circuit", r.Error);
    }

    [Fact]
    public async Task ExecuteNonQueryAsync_ExecutePhaseDbException_StaysQueryError()
    {
        QueryResult r = await new DefaultPrefixStubProvider()
            .ExecuteNonQueryAsync("erp", MakeDb(DatabaseType.SqlServer), "UPDATE t SET a = 1", CancellationToken.None);

        Assert.Equal("QUERY_ERROR", r.ErrorCode);
        Assert.StartsWith("写操作执行错误: short-circuit", r.Error);
    }

    [Fact]
    public async Task ExecuteSchemaQueryAsync_ExecutePhaseDbException_StaysQueryError()
    {
        QueryResult r = await new DefaultPrefixStubProvider().ExecuteSchemaQueryAsync("erp", MakeDb(DatabaseType.SqlServer),
            SchemaDialects.TablesLikeSql(DatabaseType.SqlServer), "ORD%", CancellationToken.None);

        Assert.Equal("QUERY_ERROR", r.ErrorCode);
        Assert.StartsWith("元数据查询错误: short-circuit", r.Error);
    }

    // ───────── 执行路径接线（带用户的元数据模板：先绑用户、后绑表） ─────────

    [Fact]
    public async Task ExecuteSchemaQueryAsync_OracleWithOwner_BindsOwnerBeforeTable()
    {
        var provider = new OracleStubProvider();
        string sql = SchemaDialects.ColumnsByOwnerSql(DatabaseType.Oracle);

        await provider.ExecuteSchemaQueryAsync("erp", MakeDb(DatabaseType.Oracle), sql, "ORDERS", "APP", CancellationToken.None);

        FakeDbCommand cmd = Assert.Single(provider.Connection.Commands);
        Assert.Contains(":own", cmd.CommandText); // 先兜底存在性，避免 IndexOf 缺失时 -1 恒真
        Assert.True(cmd.CommandText.IndexOf(":own", StringComparison.Ordinal) < cmd.CommandText.IndexOf(":tbl", StringComparison.Ordinal));
        Assert.DoesNotContain("@", cmd.CommandText);
        Assert.Equal(new[] { ":own", ":tbl" }, cmd.CapturedParameters.Select(p => p.ParameterName));
        Assert.Equal(new[] { "APP", "ORDERS" }, cmd.CapturedParameters.Select(p => p.Value));
    }

    [Fact]
    public async Task ExecuteSchemaQueryAsync_DefaultPrefixWithOwner_KeepsAtPlaceholders()
    {
        var provider = new DefaultPrefixStubProvider();
        string sql = SchemaDialects.ColumnsByOwnerSql(DatabaseType.MySql);

        await provider.ExecuteSchemaQueryAsync("erp", MakeDb(DatabaseType.MySql), sql, "orders", "app", CancellationToken.None);

        FakeDbCommand cmd = Assert.Single(provider.Connection.Commands);
        Assert.True(cmd.CommandText.IndexOf("@owner", StringComparison.Ordinal) < cmd.CommandText.IndexOf("@table", StringComparison.Ordinal));
        Assert.Equal(new[] { "@owner", "@table" }, cmd.CapturedParameters.Select(p => p.ParameterName));
    }

    [Fact]
    public async Task ExecuteSchemaQueryAsync_WithoutOwner_BehavesAsBefore()
    {
        var provider = new OracleStubProvider();
        string sql = SchemaDialects.TablesLikeSql(DatabaseType.Oracle);

        await provider.ExecuteSchemaQueryAsync("erp", MakeDb(DatabaseType.Oracle), sql, "ORD%", CancellationToken.None);

        FakeDbCommand cmd = Assert.Single(provider.Connection.Commands);
        Assert.Single(cmd.CapturedParameters); // 不传用户：只绑表参数，字节不变
    }

    [Fact]
    public async Task ExecuteSchemaQueryAsync_BlankOwner_BehavesAsWithoutOwner()
    {
        // 空白 owner 等同没传：不能把空串绑给 @owner（Oracle UPPER('') 为 NULL、MySQL 无匹配，会静默返回成功 0 行）
        var provider = new OracleStubProvider();
        string sql = SchemaDialects.ColumnsByOwnerSql(DatabaseType.Oracle);

        await provider.ExecuteSchemaQueryAsync("erp", MakeDb(DatabaseType.Oracle), sql, "ORDERS", "", CancellationToken.None);

        FakeDbCommand cmd = Assert.Single(provider.Connection.Commands);
        Assert.DoesNotContain(":own", cmd.CommandText);
        FakeDbParameter p = Assert.Single(cmd.CapturedParameters);
        Assert.Equal(":tbl", p.ParameterName);
        Assert.Equal("ORDERS", p.Value);
    }

    [Fact]
    public async Task GetSchemaAsync_OracleWithOwner_FirstSectionBindsOwnerThenTable()
    {
        var provider = new OracleStubProvider();

        await provider.GetSchemaAsync("erp", MakeDb(DatabaseType.Oracle), "ORDERS", "APP", CancellationToken.None);

        // fake 在第一段的 ExecuteReader 处就短路，而段循环遇到失败即返回，所以只留得下一条命令；
        // 三段模板各自的占位符由 SchemaDialectsTests 的 TableDetailByOwner_* 覆盖
        FakeDbCommand cmd = Assert.Single(provider.Connection.Commands);
        Assert.Contains(":own", cmd.CommandText);
        Assert.Contains(":tbl", cmd.CommandText);
        Assert.True(cmd.CommandText.IndexOf(":own", StringComparison.Ordinal) < cmd.CommandText.IndexOf(":tbl", StringComparison.Ordinal));
        Assert.DoesNotContain("@", cmd.CommandText);
        Assert.Equal(new[] { ":own", ":tbl" }, cmd.CapturedParameters.Select(p => p.ParameterName));
        Assert.Equal(new[] { "APP", "ORDERS" }, cmd.CapturedParameters.Select(p => p.Value));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")] // 空白等同没传：不能静默把空串绑给 :own、查出 0 行再报「表不存在」
    public async Task GetSchemaAsync_OracleTableWithoutOwner_Throws_MustResolveOwnerFirst(string? owner)
    {
        var provider = new OracleStubProvider();

        // Oracle 三段都带用户参数：没解析归属就查会把未绑定（或空白）的 :own 发给数据库，必须在这里显式拒绝
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => provider.GetSchemaAsync("erp", MakeDb(DatabaseType.Oracle), "ORDERS", owner, CancellationToken.None));

        Assert.Empty(provider.Connection.Commands);
    }
}
