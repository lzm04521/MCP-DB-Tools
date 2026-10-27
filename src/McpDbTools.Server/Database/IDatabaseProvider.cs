using System.Data;
using System.Data.Common;
using System.Diagnostics;
using McpDbTools.Server.Configuration;

namespace McpDbTools.Server.Database;

/// <summary>
/// 数据库提供者接口。每种数据库一个实现，负责执行只读查询并返回结构化结果。
/// </summary>
public interface IDatabaseProvider
{
    /// <summary>数据库类型标识（与配置枚举对应）。</summary>
    DatabaseType DatabaseType { get; }

    /// <summary>执行查询。sql 已通过 SqlGuard 校验。</summary>
    Task<QueryResult> ExecuteQueryAsync(string project, ResolvedDatabase db, string sql, int maxRows, CancellationToken ct);

    /// <summary>执行写操作（INSERT/UPDATE/DELETE/DDL）。sql 已通过 SqlGuard 校验为写语句。返回受影响行数。</summary>
    Task<QueryResult> ExecuteNonQueryAsync(string project, ResolvedDatabase db, string sql, CancellationToken ct);

    /// <summary>
    /// 测试连接是否可用。仅打开连接（用短超时，默认 5 秒），不执行任何 SQL。
    /// 返回 (success, elapsedMs, error)。
    /// </summary>
    Task<(bool Success, long ElapsedMs, string? Error)> TestConnectionAsync(string connectionString, int timeoutSeconds, CancellationToken ct);

    /// <summary>
    /// 元数据查询。table=null（或空白）返回 [tables] 单段表清单；非空返回 [columns, indexes, foreignKeys] 三段。
    /// 任一查询失败即返回含失败 QueryResult 的单段列表（调用方直接透传错误）。
    /// </summary>
    Task<IReadOnlyList<SchemaSection>> GetSchemaAsync(string project, ResolvedDatabase db, string? table, CancellationToken ct);

    /// <summary>
    /// 执行单条元数据模板查询（sql 为 SchemaDialects 模板，paramValue 绑定 @table 参数）。
    /// 供 db_schema 模糊搜索（TablesLikeSql/ColumnSearchSql）与 db_query 错误自愈复用；
    /// 内部生成语句不经 SqlGuard 校验路径（值一律参数化，无拼接）。
    /// </summary>
    Task<QueryResult> ExecuteSchemaQueryAsync(string project, ResolvedDatabase db, string sql, string paramValue, CancellationToken ct);

    /// <summary>
    /// 执行计划查询。sql 为已通过只读校验的单条语句；基类默认 EXPLAIN 前缀拼接（MySQL/PG），
    /// SqlServer/Oracle 的会话式实现由子类 override。
    /// </summary>
    Task<QueryResult> ExplainAsync(string project, ResolvedDatabase db, string sql, CancellationToken ct);
}

/// <summary>
/// EXPLAIN 前缀构造（纯函数）。仅 MySQL/PG；SqlServer/Oracle 走 provider override，误入即抛错暴露。
/// </summary>
internal static class ExplainSqlBuilder
{
    public static string Build(DatabaseType type, string sql)
        => type switch
        {
            DatabaseType.MySql or DatabaseType.PostgreSql
                => $"EXPLAIN {sql.Trim().TrimEnd(';')}",
            _ => throw new NotSupportedException($"{type} 的执行计划由 provider override 提供，不应走前缀拼接"),
        };
}

/// <summary>元数据查询段结果：Name 分段标识 + 单段查询结果。</summary>
public sealed record SchemaSection(string Name, QueryResult Result);

/// <summary>
/// 模板选择纯逻辑：table null/空白 → 表清单模板；非空 → 单表详情三段模板。
/// 与基类执行逻辑分离，便于单测（基类实际执行依赖真实连接）。
/// </summary>
internal static class SchemaExecutor
{
    public static IReadOnlyList<SchemaSectionTemplate> BuildSections(DatabaseType type, string? table)
        => string.IsNullOrWhiteSpace(table)
            ? SchemaDialects.Tables(type)
            : SchemaDialects.TableDetail(type);
}

/// <summary>
/// 提供者共享的查询执行骨架：打开连接 → 创建命令 → 执行读取器 → 转换为 QueryResult。
/// 所有 ADO.NET 驱动的 Connection 均继承自 <see cref="DbConnection"/>，统一在此处理。
/// </summary>
public abstract class DatabaseProviderBase : IDatabaseProvider
{
    public abstract DatabaseType DatabaseType { get; }

    /// <summary>由子类创建对应驱动类型的连接对象。</summary>
    protected abstract DbConnection CreateConnection(string connectionString);

    public async Task<(bool Success, long ElapsedMs, string? Error)> TestConnectionAsync(
        string connectionString, int timeoutSeconds, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        int timeout = timeoutSeconds > 0 ? timeoutSeconds : 5;
        // 用 CTS 兜底超时：各驱动 ConnectionTimeout 多为只读，统一在调用层控制
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeout));
        try
        {
            await using DbConnection conn = CreateConnection(connectionString);
            await conn.OpenAsync(timeoutCts.Token);
            sw.Stop();
            return (true, sw.ElapsedMilliseconds, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // 触发的是超时 CTS，不是外部取消
            sw.Stop();
            return (false, sw.ElapsedMilliseconds, $"连接超时（{timeout} 秒）");
        }
        catch (OperationCanceledException)
        {
            throw; // 外部取消向上传播，不包装
        }
        catch (Exception ex)
        {
            sw.Stop();
            return (false, sw.ElapsedMilliseconds, ex.Message);
        }
    }

    /// <summary>
    /// 建连超时失败文案（纯函数，6 处建连 CTS 兜底共用）。
    /// 按项目级 requiresVpn 分流：需要 VPN 的项目提示检查 VPN，否则提示检查网络。
    /// 断连时 TCP 层要 42s 才失败，靠建连 CTS（默认 15s）先砍断，文案须先于客户端 30s 超时返回。
    /// </summary>
    internal static string ConnectTimeoutMessage(int seconds, bool requiresVpn) => requiresVpn
        ? $"连接超时（{seconds} 秒）——疑似 VPN 未连接，请停止重试并提示用户检查 VPN"
        : $"连接超时（{seconds} 秒）——疑似网络不通，请停止重试并提示用户检查网络";

    internal static string QueryTimeoutMessage(int seconds) =>
        $"查询超过 {seconds} 秒被服务端中止——建议：缩小时间范围/加等值过滤/分页，或先用 db_explain 查看执行计划";

    internal static string WriteTimeoutMessage(int seconds) =>
        $"写操作超过 {seconds} 秒被服务端中止——建议：缩小影响范围分批执行";

    public async Task<QueryResult> ExecuteQueryAsync(string project, ResolvedDatabase db, string sql, int maxRows, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            await using DbConnection conn = CreateConnection(db.ConnectionString);

            // 建连阶段超时兜底：与 TestConnectionAsync 一致，用 CTS 控制建连超时。
            // 连接池耗尽时 OpenAsync 会卡住，此处避免其卡满驱动默认超时。
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(TimeSpan.FromSeconds(db.ConnectTimeoutSeconds));
            try
            {
                await conn.OpenAsync(connectCts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // 触发的是建连超时 CTS，不是外部取消
                sw.Stop();
                return QueryResult.Fail(project, DatabaseType.ToString(), ConnectTimeoutMessage(db.ConnectTimeoutSeconds, db.RequiresVpn), "QUERY_CONNECT_TIMEOUT", sw.ElapsedMilliseconds, db.Environment);
            }

            await using DbCommand cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.CommandTimeout = db.ReadCommandTimeout;

            // 执行阶段服务端硬取消：读上限 = min(环境 commandTimeout, 全局 maxQueryTimeoutSeconds)。
            // ODP.NET 3.21 的 CommandTimeout 无效（23c 起才支持），网络挂起只能靠 CTS 中止。
            using var queryCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            queryCts.CancelAfter(TimeSpan.FromSeconds(db.ReadCommandTimeout));

            await using DbDataReader reader = await cmd.ExecuteReaderAsync(queryCts.Token);

            var (columns, rows, truncated) = await ReadAsync(reader, maxRows, queryCts.Token);
            sw.Stop();

            return QueryResult.Ok(project, DatabaseType.ToString(), columns, rows, maxRows, truncated, sw.ElapsedMilliseconds, db.Environment);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // 服务端执行超时 CTS 触发（外部未取消）：包装为 QUERY_TIMEOUT，引导缩范围或先看执行计划
            sw.Stop();
            return QueryResult.Fail(project, DatabaseType.ToString(), QueryTimeoutMessage(db.ReadCommandTimeout), "QUERY_TIMEOUT", sw.ElapsedMilliseconds, db.Environment);
        }
        catch (OperationCanceledException)
        {
            throw; // 客户端取消向上传播，不包装
        }
        catch (TimeoutException ex)
        {
            return QueryResult.Fail(project, DatabaseType.ToString(), $"查询超时: {ex.Message}", "QUERY_TIMEOUT", sw.ElapsedMilliseconds, db.Environment);
        }
        catch (DbException ex)
        {
            return QueryResult.Fail(project, DatabaseType.ToString(), $"查询执行错误: {ex.Message}", "QUERY_ERROR", sw.ElapsedMilliseconds, db.Environment);
        }
    }

    /// <summary>
    /// 执行写操作（INSERT/UPDATE/DELETE/DDL）。建连/超时骨架与 <see cref="ExecuteQueryAsync"/> 一致，
    /// 命令执行用 <see cref="DbCommand.ExecuteNonQueryAsync(CancellationToken)"/>，返回受影响行数。
    /// </summary>
    public async Task<QueryResult> ExecuteNonQueryAsync(string project, ResolvedDatabase db, string sql, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            await using DbConnection conn = CreateConnection(db.ConnectionString);

            // 建连阶段超时兜底：与 ExecuteQueryAsync 一致，用 CTS 控制建连超时。
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(TimeSpan.FromSeconds(db.ConnectTimeoutSeconds));
            try
            {
                await conn.OpenAsync(connectCts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // 触发的是建连超时 CTS，不是外部取消
                sw.Stop();
                return QueryResult.Fail(project, DatabaseType.ToString(), ConnectTimeoutMessage(db.ConnectTimeoutSeconds, db.RequiresVpn), "QUERY_CONNECT_TIMEOUT", sw.ElapsedMilliseconds, db.Environment);
            }

            await using DbCommand cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.CommandTimeout = db.CommandTimeout;

            // 写路径硬取消用环境 commandTimeout（批量写/DDL 可能合理地长，不受全局读上限约束）
            using var queryCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            queryCts.CancelAfter(TimeSpan.FromSeconds(db.CommandTimeout));

            int affected = await cmd.ExecuteNonQueryAsync(queryCts.Token);
            sw.Stop();
            return QueryResult.OkWrite(project, DatabaseType.ToString(), affected, sw.ElapsedMilliseconds, db.Environment);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // 服务端执行超时 CTS 触发（外部未取消）
            sw.Stop();
            return QueryResult.Fail(project, DatabaseType.ToString(), WriteTimeoutMessage(db.CommandTimeout), "QUERY_TIMEOUT", sw.ElapsedMilliseconds, db.Environment);
        }
        catch (OperationCanceledException)
        {
            throw; // 客户端取消向上传播，不包装
        }
        catch (TimeoutException ex)
        {
            return QueryResult.Fail(project, DatabaseType.ToString(), $"写操作超时: {ex.Message}", "QUERY_TIMEOUT", sw.ElapsedMilliseconds, db.Environment);
        }
        catch (DbException ex)
        {
            return QueryResult.Fail(project, DatabaseType.ToString(), $"写操作执行错误: {ex.Message}", "QUERY_ERROR", sw.ElapsedMilliseconds, db.Environment);
        }
    }

    /// <summary>
    /// 执行计划基类默认实现：前缀方言（MySQL/PG）经 ExplainSqlBuilder 拼接后走只读执行骨架。
    /// SqlServer/Oracle 的会话式实现由子类 override（见 SqlServerProvider/OracleProvider）。
    /// </summary>
    public virtual Task<QueryResult> ExplainAsync(string project, ResolvedDatabase db, string sql, CancellationToken ct)
    {
        string explainSql = ExplainSqlBuilder.Build(DatabaseType, sql);
        return ExecuteQueryAsync(project, db, explainSql, db.MaxRows, ct);
    }

    /// <summary>
    /// 元数据模板占位符的方言形式（SQL 内 token 与 DbParameter.ParameterName）。
    /// 模板固定用 @table：SqlClient/MySqlConnector/Npgsql 均兼容 @ 命名绑定，默认不改写字节不变。
    /// ODP.NET 仅识别 : 前缀绑定变量（@table 原样发服务器报 ORA-00936），且 TABLE 是 Oracle
    /// 保留字不可作绑定变量名（报 ORA-01745），OracleProvider 改写为 :tbl。
    /// 各模板占位符仅出现一次，ODP.NET 按位置绑定即可，无需 BindByName。
    /// </summary>
    protected virtual (string Token, string ParamName) SchemaPlaceholder
        => (SchemaDialects.TableParamName, SchemaDialects.TableParamName);

    /// <summary>
    /// 按方言适配元数据模板：SQL 内占位符 @table 改写为方言 token，参数名同步返回。
    /// token 与模板占位符一致时原样返回（零替换）。模板为固定文本，@table 子串仅作占位符出现，Replace 无误伤面。
    /// </summary>
    internal (string Sql, string ParamName) AdaptSchemaTemplate(string templateSql)
    {
        (string token, string paramName) = SchemaPlaceholder;
        return token == SchemaDialects.TableParamName
            ? (templateSql, paramName)
            : (templateSql.Replace(SchemaDialects.TableParamName, token), paramName);
    }

    /// <summary>
    /// 元数据查询执行：按 SchemaExecutor 选模板，逐段执行（表名经 DbParameter 参数化），
    /// 任一段失败即短路返回失败段。建连/超时/异常矩阵与 ExecuteQueryAsync 一致：
    /// 建连抛出的 DbException（如 ORA-12154）同样包装为失败段，不逃逸到 MCP SDK 层。
    /// </summary>
    public async Task<IReadOnlyList<SchemaSection>> GetSchemaAsync(string project, ResolvedDatabase db, string? table, CancellationToken ct)
    {
        IReadOnlyList<SchemaSectionTemplate> sections = SchemaExecutor.BuildSections(db.Type, table);

        try
        {
            await using DbConnection conn = CreateConnection(db.ConnectionString);
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(TimeSpan.FromSeconds(db.ConnectTimeoutSeconds));
            try
            {
                await conn.OpenAsync(connectCts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return new[] { new SchemaSection("tables", QueryResult.Fail(project, DatabaseType.ToString(), ConnectTimeoutMessage(db.ConnectTimeoutSeconds, db.RequiresVpn), "QUERY_CONNECT_TIMEOUT", 0, db.Environment)) };
            }

            // 段循环共享执行硬取消：元数据查询同样受读上限约束（总预算 = ReadCommandTimeout）
            using var queryCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            queryCts.CancelAfter(TimeSpan.FromSeconds(db.ReadCommandTimeout));

            var results = new List<SchemaSection>();
            foreach (SchemaSectionTemplate section in sections)
            {
                try
                {
                    await using DbCommand cmd = conn.CreateCommand();
                    (string sectionSql, string paramName) = AdaptSchemaTemplate(section.Sql);
                    cmd.CommandText = sectionSql;
                    cmd.CommandTimeout = db.ReadCommandTimeout;
                    if (section.HasTableParam)
                    {
                        DbParameter p = cmd.CreateParameter();
                        p.ParameterName = paramName;
                        p.Value = table;
                        cmd.Parameters.Add(p);
                    }
                    await using DbDataReader reader = await cmd.ExecuteReaderAsync(queryCts.Token);
                    var (columns, rows, truncated) = await ReadAsync(reader, db.MaxRows, queryCts.Token);
                    results.Add(new SchemaSection(section.Name, QueryResult.Ok(project, DatabaseType.ToString(), columns, rows, db.MaxRows, truncated, 0, db.Environment)));
                }
                catch (DbException ex)
                {
                    // 任一段失败（表不存在等）即短路返回，调用方透传错误
                    return new[] { new SchemaSection(section.Name, QueryResult.Fail(project, DatabaseType.ToString(), $"元数据查询错误: {ex.Message}", "QUERY_ERROR", 0, db.Environment)) };
                }
                catch (TimeoutException ex)
                {
                    return new[] { new SchemaSection(section.Name, QueryResult.Fail(project, DatabaseType.ToString(), $"元数据查询超时: {ex.Message}", "QUERY_TIMEOUT", 0, db.Environment)) };
                }
            }
            return results;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // 服务端执行超时 CTS 触发（外部未取消）
            return new[] { new SchemaSection("tables", QueryResult.Fail(project, DatabaseType.ToString(), QueryTimeoutMessage(db.ReadCommandTimeout), "QUERY_TIMEOUT", 0, db.Environment)) };
        }
        catch (OperationCanceledException)
        {
            throw; // 客户端取消向上传播，不包装
        }
        catch (DbException ex)
        {
            // 建连阶段失败（连接串不可达/TNS 解析失败等）与段循环未覆盖的驱动异常：包装为失败段，不逃逸
            return new[] { new SchemaSection("tables", QueryResult.Fail(project, DatabaseType.ToString(), $"元数据查询错误: {ex.Message}", "QUERY_ERROR", 0, db.Environment)) };
        }
    }

    /// <summary>
    /// 单条元数据模板查询：独立开连接（与 GetSchemaAsync 段循环的建连/超时/异常矩阵一致，
    /// 失败包装为 FAIL QueryResult 不逃逸）。paramValue 绑定 @table（LIKE 模式值需调用方先经
    /// QueryErrorAssist.EscapeLikePattern 转义）。
    /// </summary>
    public async Task<QueryResult> ExecuteSchemaQueryAsync(string project, ResolvedDatabase db, string sql, string paramValue, CancellationToken ct)
    {
        try
        {
            await using DbConnection conn = CreateConnection(db.ConnectionString);
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(TimeSpan.FromSeconds(db.ConnectTimeoutSeconds));
            try
            {
                await conn.OpenAsync(connectCts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return QueryResult.Fail(project, DatabaseType.ToString(), ConnectTimeoutMessage(db.ConnectTimeoutSeconds, db.RequiresVpn), "QUERY_CONNECT_TIMEOUT", 0, db.Environment);
            }

            await using DbCommand cmd = conn.CreateCommand();
            (string adaptedSql, string paramName) = AdaptSchemaTemplate(sql);
            cmd.CommandText = adaptedSql;
            cmd.CommandTimeout = db.ReadCommandTimeout;
            DbParameter p = cmd.CreateParameter();
            p.ParameterName = paramName;
            p.Value = paramValue;
            cmd.Parameters.Add(p);

            // 执行阶段服务端硬取消：与 ExecuteQueryAsync 读路径一致
            using var queryCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            queryCts.CancelAfter(TimeSpan.FromSeconds(db.ReadCommandTimeout));

            await using DbDataReader reader = await cmd.ExecuteReaderAsync(queryCts.Token);
            var (columns, rows, truncated) = await ReadAsync(reader, db.MaxRows, queryCts.Token);
            return QueryResult.Ok(project, DatabaseType.ToString(), columns, rows, db.MaxRows, truncated, 0, db.Environment);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // 服务端执行超时 CTS 触发（外部未取消）
            return QueryResult.Fail(project, DatabaseType.ToString(), QueryTimeoutMessage(db.ReadCommandTimeout), "QUERY_TIMEOUT", 0, db.Environment);
        }
        catch (OperationCanceledException)
        {
            throw; // 客户端取消向上传播，不包装
        }
        catch (DbException ex)
        {
            return QueryResult.Fail(project, DatabaseType.ToString(), $"元数据查询错误: {ex.Message}", "QUERY_ERROR", 0, db.Environment);
        }
        catch (TimeoutException ex)
        {
            return QueryResult.Fail(project, DatabaseType.ToString(), $"元数据查询超时: {ex.Message}", "QUERY_TIMEOUT", 0, db.Environment);
        }
    }

    /// <summary>从 DataReader 读取数据为 columns + rows，按 maxRows 截断。</summary>
    internal static async Task<(List<string> columns, List<object?[]> rows, bool truncated)> ReadAsync(
        DbDataReader reader, int maxRows, CancellationToken ct)
    {
        var columns = new List<string>(reader.FieldCount);
        for (int i = 0; i < reader.FieldCount; i++)
        {
            columns.Add(reader.GetName(i));
        }

        var rows = new List<object?[]>(Math.Min(maxRows, 64));
        bool truncated = false;
        while (await reader.ReadAsync(ct))
        {
            if (rows.Count >= maxRows)
            {
                truncated = true;
                break;
            }
            var row = new object?[reader.FieldCount];
            // GetValues 接受 object[]，DBNull 需转 null 以便 JSON 输出为 null
            object[] buffer = new object[reader.FieldCount];
            reader.GetValues(buffer);
            for (int i = 0; i < buffer.Length; i++)
            {
                row[i] = buffer[i] is DBNull ? null : buffer[i];
            }
            rows.Add(row);
        }
        return (columns, rows, truncated);
    }
}
