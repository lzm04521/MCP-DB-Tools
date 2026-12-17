using System.Data;
using System.Data.Common;
using System.Diagnostics;
using McpDbTools.Server.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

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
    /// 任一查询失败即返回含失败 QueryResult 的单段列表（调用方直接透传错误）；列段 0 行即查不到，
    /// 直接返回单段 TABLE_NOT_FOUND。Oracle 的单表三段必须带用户，走这个签名会在连接打开之后抛 InvalidOperationException。
    /// </summary>
    Task<IReadOnlyList<SchemaSection>> GetSchemaAsync(string project, ResolvedDatabase db, string? table, CancellationToken ct);

    /// <summary>
    /// 元数据查询（带用户）。owner 非空白时改用带用户的单表详情三段模板（owner 绑定 @owner，
    /// 先于表参数绑定；Oracle 的三段必须带用户）。owner 为 null 或空白时与原签名等价。
    /// 模板带用户参数而 owner 为 null 或空白时（建连之后、查询之前）抛 InvalidOperationException：
    /// 未绑定或空白的用户占位符不能发给数据库，调用方必须先解析归属。列段 0 行即查不到，直接返回单段 TABLE_NOT_FOUND。
    /// </summary>
    Task<IReadOnlyList<SchemaSection>> GetSchemaAsync(string project, ResolvedDatabase db, string? table, string? owner, CancellationToken ct);

    /// <summary>
    /// 执行单条元数据模板查询（sql 为 SchemaDialects 模板，paramValue 绑定 @table 参数）。
    /// 供 db_schema 模糊搜索（TablesLikeSql/ColumnSearchSql）与 db_query 错误自愈复用；
    /// 内部生成语句不经 SqlGuard 校验路径（值一律参数化，无拼接）。
    /// </summary>
    Task<QueryResult> ExecuteSchemaQueryAsync(string project, ResolvedDatabase db, string sql, string paramValue, CancellationToken ct);

    /// <summary>
    /// 执行单条元数据模板查询（带用户）。owner 非空白时 CommandText 的 @owner 改写为方言 token，
    /// 且先于表参数绑定；owner 为 null 或空白时与原签名等价。
    /// </summary>
    Task<QueryResult> ExecuteSchemaQueryAsync(string project, ResolvedDatabase db, string sql, string paramValue, string? owner, CancellationToken ct);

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
/// 模板选择纯逻辑：table null/空白 → 表清单模板；非空且 owner 非空白 → 带用户的单表详情模板；
/// 非空且 owner null/空白 → 现有单表详情模板。
/// 与基类执行逻辑分离，便于单测（基类实际执行依赖真实连接）。
/// </summary>
internal static class SchemaExecutor
{
    public static IReadOnlyList<SchemaSectionTemplate> BuildSections(DatabaseType type, string? table, string? owner = null)
        => string.IsNullOrWhiteSpace(table)
            ? SchemaDialects.Tables(type)
            : string.IsNullOrWhiteSpace(owner)
                ? SchemaDialects.TableDetail(type)
                : SchemaDialects.TableDetailByOwner(type);
}

/// <summary>
/// 提供者共享的查询执行骨架：打开连接 → 创建命令 → 执行读取器 → 转换为 QueryResult。
/// 所有 ADO.NET 驱动的 Connection 均继承自 <see cref="DbConnection"/>，统一在此处理。
/// </summary>
public abstract class DatabaseProviderBase : IDatabaseProvider
{
    /// <summary>自愈事件的日志出口（会话异常、丢弃连接、重试结果）。没有日志器的场合（测试桩）用 NullLogger。</summary>
    protected readonly ILogger _logger;

    protected DatabaseProviderBase()
        : this(logger: null)
    {
    }

    protected DatabaseProviderBase(ILogger? logger)
    {
        _logger = logger ?? NullLogger.Instance;
    }

    public abstract DatabaseType DatabaseType { get; }

    /// <summary>由子类创建对应驱动类型的连接对象。</summary>
    protected abstract DbConnection CreateConnection(string connectionString);

    /// <summary>
    /// 从驱动异常提取厂商错误列表（错误号 + 消息）。基类默认空（只有 SQL Server 带可用的错误号），
    /// 供 QueryErrorAssist 按错误号分类；仅内部消费，不进入返回格式或审计。
    /// </summary>
    internal virtual IReadOnlyList<VendorError> GetVendorErrors(DbException ex) => Array.Empty<VendorError>();

    /// <summary>
    /// 驱动把"语句被取消"报告为 DbException 时返回 true。多数驱动取消时抛 OperationCanceledException，用不到它；
    /// ODP.NET 报告的是 OracleException ORA-01013（见 OracleProvider），归类时必须能把它认出来。
    /// </summary>
    internal virtual bool IsCancelError(DbException ex) => false;

    /// <summary>
    /// 丢弃 <paramref name="conn"/> 所在的连接池，使该连接归还时不被复用。在连接仍被持有时调用（清池先于归还）。
    /// 默认无操作；需要会话自愈的驱动覆写（见 OracleProvider）。
    /// </summary>
    protected internal virtual void DiscardConnection(DbConnection conn) { }

    /// <summary>
    /// 执行阶段 DbException 的取消归类（规则见 ProviderFailureRules.Classify）。只判定，不丢弃连接、不记日志：
    /// 会话异常的处置在 catch 块里就地做。<paramref name="timeoutCts"/> 是本条语句的超时定时器，尚未创建时传 null。
    /// 与 IsCancelError 同为 internal：返回类型是 internal 枚举，不能出现在 protected 签名上。
    /// </summary>
    internal CancelFailureKind ClassifyExecutionFailure(DbException ex, CancellationTokenSource? timeoutCts, CancellationToken ct)
        => ProviderFailureRules.Classify(timeoutCts?.IsCancellationRequested == true, ct.IsCancellationRequested, IsCancelError(ex));

    /// <summary>
    /// 自愈路径上丢弃连接（见 <see cref="DiscardConnection"/>）：失败只记 Warning，不覆盖正在处理的原始错误，也不打断重试。
    /// 清池面对畸形连接串可能抛参数异常，而畸形串是真实可达的（配置解析失败时保留原串）。
    /// </summary>
    protected void TryDiscardConnection(DbConnection conn, string project, ResolvedDatabase db)
    {
        try
        {
            DiscardConnection(conn);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "丢弃连接失败，{Project}/{Environment} 的连接池未被重置：{Message}", project, db.Environment, ex.Message);
        }
    }

    /// <summary>
    /// 释放连接并吞掉释放时的异常（只记 Warning）：归还连接时的报错不能顶替已经拿到的结果，也不能顶替正在传播的异常——
    /// 坏会话最容易在归还（登出）时报错，而会话异常的处置恰恰要等异常传到外层之后才做（重试）。
    /// 不挑异常类型（不只是 DbException）：目的就是不让释放阶段的任何报错改写本次结果。
    /// 连接对象还没创建（建连阶段就抛了）时什么都不做。protected：覆写了执行路径的驱动（OracleProvider.ExplainAsync）也要用。
    /// </summary>
    protected async Task DisposeQuietlyAsync(DbConnection? conn, string project, ResolvedDatabase db)
    {
        if (conn is null)
        {
            return;
        }

        try
        {
            await conn.DisposeAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "释放连接时数据库报错（不影响本次结果）：{Project}/{Environment}：{Message}", project, db.Environment, ex.Message);
        }
    }

    /// <summary>
    /// 读路径的会话异常自愈：一次尝试抛 <see cref="SessionFaultException"/>（连接池已丢弃）后用新连接再试一次，仍失败按 <paramref name="failure"/> 返回。
    /// 只对识别得出会话异常的驱动生效（见 <see cref="IsCancelError"/>，目前仅 Oracle）；其余驱动抛不出该异常，等于直接执行一次
    /// （基类的 ExplainAsync 委托给 ExecuteQueryAsync，所以 MySQL/PG 的 db_explain 结构上在这里面，同理不受影响）。
    /// 不启停计时器：查询与段循环的计时器由调用方在入口启动，返回的耗时覆盖两次尝试；单条元数据查询每次尝试自己计时。
    /// 首次失败后调用方已取消时直接抛 OperationCanceledException，第二次尝试不再发语句。
    /// </summary>
    private async Task<T> RunWithSessionRecoveryAsync<T>(
        string project, ResolvedDatabase db, Stopwatch sw, CancellationToken ct,
        Func<Task<T>> attempt, Func<SessionFaultException, long, T> failure)
    {
        try
        {
            return await attempt();
        }
        catch (SessionFaultException ex)
        {
            // 自愈事件只进文件日志，不写审计（审计里体现为一次成功，或重试后仍失败的那条失败记录）
            _logger.LogWarning("数据库会话异常，已丢弃 {Project}/{Environment} 的连接池并用新连接重试一次：{DriverError}", project, db.Environment, ex.Message);
        }

        ct.ThrowIfCancellationRequested();

        try
        {
            return await attempt();
        }
        catch (SessionFaultException ex)
        {
            sw.Stop();
            _logger.LogWarning("数据库会话异常，{Project}/{Environment} 重试一次后仍失败：{DriverError}", project, db.Environment, ex.Message);
            return failure(ex, sw.ElapsedMilliseconds);
        }
    }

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

    /// <summary>
    /// 建连失败文案（驱动在建连阶段直接抛出异常，不是超时）。按项目级 requiresVpn 分流。
    /// 与 ConnectTimeoutMessage 并列而不共用：超时文案里写死了秒数，这里没有。
    /// </summary>
    internal static string ConnectFailedMessage(string driverMessage, bool requiresVpn) => requiresVpn
        ? $"连接数据库失败: {driverMessage}——该环境需要 VPN：未连接请先连接 VPN 后重试一次；已连接仍失败说明是环境或配置问题，请停止重试并提示用户检查"
        : $"连接数据库失败: {driverMessage}——疑似网络不通、数据库服务未启动或连接配置有误，请停止重试并提示用户检查";

    internal static string QueryTimeoutMessage(int seconds) =>
        $"查询超过 {seconds} 秒被服务端中止——建议：缩小时间范围/加等值过滤/分页，或先用 db_explain 查看执行计划";

    internal static string WriteTimeoutMessage(int seconds) =>
        $"写操作超过 {seconds} 秒被服务端中止——建议：缩小影响范围分批执行";

    public async Task<QueryResult> ExecuteQueryAsync(string project, ResolvedDatabase db, string sql, int maxRows, CancellationToken ct)
    {
        // 计时器在公共方法入口启动：会话异常重试时，返回的耗时覆盖两次尝试
        var sw = Stopwatch.StartNew();
        return await RunWithSessionRecoveryAsync(project, db, sw, ct,
            () => ExecuteQueryAttemptAsync(project, db, sql, maxRows, sw, ct),
            (fault, elapsed) => QueryResult.Fail(project, DatabaseType.ToString(), ProviderFailureRules.ReadSessionFaultMessage(fault.Message), ProviderFailureRules.SessionFaultCode, elapsed, db.Environment));
    }

    /// <summary>读查询的一次尝试。抛 SessionFaultException 表示连接会话异常（连接池已丢弃），由调用方决定是否重试。</summary>
    private async Task<QueryResult> ExecuteQueryAttemptAsync(string project, ResolvedDatabase db, string sql, int maxRows, Stopwatch sw, CancellationToken ct)
    {
        bool connected = false; // 建连阶段标志——建连阶段的驱动异常归 QUERY_CONNECT_FAILED
        DbConnection? conn = null; // 在 finally 里释放：归还时的驱动异常不能顶替结果或正在传播的异常（见 DisposeQuietlyAsync）
        try
        {
            conn = CreateConnection(db.ConnectionString);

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

            connected = true;

            // 执行阶段服务端硬取消：读上限 = min(环境 commandTimeout, 全局 maxQueryTimeoutSeconds)。
            // ODP.NET 3.21 的 CommandTimeout 无效（23c 起才支持），网络挂起只能靠 CTS 中止。
            using var queryCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            queryCts.CancelAfter(TimeSpan.FromSeconds(db.ReadCommandTimeout));

            // 执行阶段单独包一层：catch 里要用到 conn 与 queryCts。两者的声明必须留在原处——
            // 连接对象的创建要留在 try 内（归建连失败），超时计时要从建连之后起算。
            try
            {
                await using DbCommand cmd = conn.CreateCommand();
                cmd.CommandText = sql;
                cmd.CommandTimeout = db.ReadCommandTimeout;

                await using DbDataReader reader = await cmd.ExecuteReaderAsync(queryCts.Token);

                var (columns, rows, truncated) = await ReadAsync(reader, maxRows, queryCts.Token);
                sw.Stop();

                return QueryResult.Ok(project, DatabaseType.ToString(), columns, rows, maxRows, truncated, sw.ElapsedMilliseconds, db.Environment);
            }
            catch (DbException ex)
            {
                // 驱动可能把取消报成 DbException（如 ODP.NET 的 ORA-01013）：先按令牌状态归类，其余才是普通执行错误
                switch (ClassifyExecutionFailure(ex, queryCts, ct))
                {
                    case CancelFailureKind.ServerTimeout:
                        // 超时定时器已触发、驱动随后才报错：与下面「超时 CTS 触发」分支同一结果
                        sw.Stop();
                        return QueryResult.Fail(project, DatabaseType.ToString(), QueryTimeoutMessage(db.ReadCommandTimeout), "QUERY_TIMEOUT", sw.ElapsedMilliseconds, db.Environment);
                    case CancelFailureKind.ClientCanceled:
                        // 外部已取消：转成 OperationCanceledException，与驱动直接抛它时走同一条路（向上传播）
                        throw new OperationCanceledException("查询被取消", ex, ct);
                    case CancelFailureKind.SessionFault:
                        // 工具没有请求取消，驱动却报告语句被取消：会话异常。趁连接仍被持有，清掉整个环境的连接池
                        //（这条连接归还时丢弃，之后拿到的都是新会话）；本方法只负责丢弃，重试由调用方决定
                        TryDiscardConnection(conn, project, db);
                        throw new SessionFaultException(ex);
                }

                return QueryResult.Fail(project, DatabaseType.ToString(), $"查询执行错误: {ex.Message}", "QUERY_ERROR", sw.ElapsedMilliseconds, db.Environment, GetVendorErrors(ex));
            }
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
        catch (DbException ex) when (!connected)
        {
            // 建连阶段（创建连接对象、打开连接）驱动直接报错：不是超时，但同样连不上，提示停止重试
            sw.Stop();
            return QueryResult.Fail(project, DatabaseType.ToString(), ConnectFailedMessage(ex.Message, db.RequiresVpn), "QUERY_CONNECT_FAILED", sw.ElapsedMilliseconds, db.Environment);
        }
        finally
        {
            // 归还连接时的驱动异常不能顶替结果或正在传播的异常：静默释放，只记日志
            await DisposeQuietlyAsync(conn, project, db);
        }
    }

    /// <summary>
    /// 执行写操作（INSERT/UPDATE/DELETE/DDL）。建连/超时骨架与 <see cref="ExecuteQueryAsync"/> 一致，
    /// 命令执行用 <see cref="DbCommand.ExecuteNonQueryAsync(CancellationToken)"/>，返回受影响行数。
    /// </summary>
    public async Task<QueryResult> ExecuteNonQueryAsync(string project, ResolvedDatabase db, string sql, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        bool connected = false; // 建连阶段标志——建连阶段的驱动异常归 QUERY_CONNECT_FAILED
        DbConnection? conn = null; // 在 finally 里释放：归还时的驱动异常不能顶替结果或正在传播的异常（见 DisposeQuietlyAsync）
        try
        {
            conn = CreateConnection(db.ConnectionString);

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

            connected = true;

            // 写路径硬取消用环境 commandTimeout（批量写/DDL 可能合理地长，不受全局读上限约束）
            using var queryCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            queryCts.CancelAfter(TimeSpan.FromSeconds(db.CommandTimeout));

            // 执行阶段单独包一层：catch 里要用到 conn 与 queryCts。两者的声明必须留在原处——
            // 连接对象的创建要留在 try 内（归建连失败），超时计时要从建连之后起算。
            try
            {
                await using DbCommand cmd = conn.CreateCommand();
                cmd.CommandText = sql;
                cmd.CommandTimeout = db.CommandTimeout;

                int affected = await cmd.ExecuteNonQueryAsync(queryCts.Token);
                sw.Stop();
                return QueryResult.OkWrite(project, DatabaseType.ToString(), affected, sw.ElapsedMilliseconds, db.Environment);
            }
            catch (DbException ex)
            {
                // 驱动可能把取消报成 DbException（如 ODP.NET 的 ORA-01013）：先按令牌状态归类，其余才是普通执行错误
                switch (ClassifyExecutionFailure(ex, queryCts, ct))
                {
                    case CancelFailureKind.ServerTimeout:
                        // 超时定时器已触发、驱动随后才报错：与下面「超时 CTS 触发」分支同一结果
                        sw.Stop();
                        return QueryResult.Fail(project, DatabaseType.ToString(), WriteTimeoutMessage(db.CommandTimeout), "QUERY_TIMEOUT", sw.ElapsedMilliseconds, db.Environment);
                    case CancelFailureKind.ClientCanceled:
                        // 外部已取消：转成 OperationCanceledException，与驱动直接抛它时走同一条路（向上传播）
                        throw new OperationCanceledException("查询被取消", ex, ct);
                    case CancelFailureKind.SessionFault:
                        // 写语句可能已经生效：只丢弃连接池，不自动重试，把会话异常报给调用方（由用户决定是否重发）
                        TryDiscardConnection(conn, project, db);
                        sw.Stop();
                        _logger.LogWarning("数据库会话异常，已丢弃 {Project}/{Environment} 的连接池（写操作不自动重试）：{DriverError}", project, db.Environment, ex.Message);
                        return QueryResult.Fail(project, DatabaseType.ToString(), ProviderFailureRules.WriteSessionFaultMessage(ex.Message), ProviderFailureRules.SessionFaultCode, sw.ElapsedMilliseconds, db.Environment);
                }

                return QueryResult.Fail(project, DatabaseType.ToString(), $"写操作执行错误: {ex.Message}", "QUERY_ERROR", sw.ElapsedMilliseconds, db.Environment);
            }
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
        catch (DbException ex) when (!connected)
        {
            // 建连阶段（创建连接对象、打开连接）驱动直接报错：不是超时，但同样连不上，提示停止重试
            sw.Stop();
            return QueryResult.Fail(project, DatabaseType.ToString(), ConnectFailedMessage(ex.Message, db.RequiresVpn), "QUERY_CONNECT_FAILED", sw.ElapsedMilliseconds, db.Environment);
        }
        finally
        {
            // 归还连接时的驱动异常不能顶替结果或正在传播的异常：静默释放，只记日志
            await DisposeQuietlyAsync(conn, project, db);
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
    /// 带用户模板占位符 @owner 的方言形式（SQL 内 token 与 DbParameter.ParameterName）。
    /// 默认 @ 前缀（SqlClient/MySqlConnector/Npgsql 兼容）；OracleProvider 覆写为 :own。
    /// </summary>
    protected virtual (string Token, string ParamName) OwnerSchemaPlaceholder
        => (SchemaDialects.OwnerParamName, SchemaDialects.OwnerParamName);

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
    /// 按方言适配带用户模板：SQL 内 @owner 改写为方言 token。token 一致时原样返回（零替换）。
    /// </summary>
    internal string AdaptOwnerTemplate(string templateSql)
    {
        string token = OwnerSchemaPlaceholder.Token;
        return token == SchemaDialects.OwnerParamName
            ? templateSql
            : templateSql.Replace(SchemaDialects.OwnerParamName, token);
    }

    /// <summary>
    /// 元数据查询执行：按 SchemaExecutor 选模板，逐段执行（表名经 DbParameter 参数化），
    /// 任一段失败即短路返回失败段。建连/超时/异常矩阵与 ExecuteQueryAsync 一致：
    /// 建连抛出的 DbException（如 ORA-12154）同样包装为失败段，不逃逸到 MCP SDK 层。
    /// </summary>
    public Task<IReadOnlyList<SchemaSection>> GetSchemaAsync(string project, ResolvedDatabase db, string? table, CancellationToken ct)
        => GetSchemaAsync(project, db, table, owner: null, ct);

    /// <summary>
    /// 元数据查询执行（带用户）：owner 非空白时用带用户的单表详情三段模板，
    /// 用户参数先于表参数绑定（ODP.NET 按位置绑定）。其余行为与原签名相同。
    /// 模板带用户参数而 owner 为 null 或空白时抛 InvalidOperationException（在建连之后：建连失败仍归建连失败的失败段）；
    /// 列段 0 行即查不到（一张表不可能没有列），不再执行其余各段，直接返回单段 TABLE_NOT_FOUND。
    /// </summary>
    public async Task<IReadOnlyList<SchemaSection>> GetSchemaAsync(string project, ResolvedDatabase db, string? table, string? owner, CancellationToken ct)
    {
        // 计时器在公共方法入口启动：会话异常重试时，整体耗时覆盖两次尝试（各段仍各自计时）
        var sw = Stopwatch.StartNew();
        return await RunWithSessionRecoveryAsync(project, db, sw, ct,
            () => GetSchemaAttemptAsync(project, db, table, owner, sw, ct),
            (fault, elapsed) => (IReadOnlyList<SchemaSection>)new[] { new SchemaSection(fault.SectionName ?? "tables", QueryResult.Fail(project, DatabaseType.ToString(), ProviderFailureRules.ReadSessionFaultMessage(fault.Message), ProviderFailureRules.SessionFaultCode, elapsed, db.Environment)) });
    }

    /// <summary>
    /// 元数据查询的一次尝试（行为见上面的公共方法）。段循环里抛 SessionFaultException 表示连接会话异常
    /// （连接池已丢弃，SectionName 为出错的段），由调用方决定是否重试。
    /// </summary>
    private async Task<IReadOnlyList<SchemaSection>> GetSchemaAttemptAsync(string project, ResolvedDatabase db, string? table, string? owner, Stopwatch sw, CancellationToken ct)
    {
        IReadOnlyList<SchemaSectionTemplate> sections = SchemaExecutor.BuildSections(db.Type, table, owner);
        bool connected = false; // 建连阶段标志——建连阶段的驱动异常归 QUERY_CONNECT_FAILED
        DbConnection? conn = null; // 在 finally 里释放：归还时的驱动异常不能顶替结果或正在传播的异常（见 DisposeQuietlyAsync）

        try
        {
            conn = CreateConnection(db.ConnectionString);
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(TimeSpan.FromSeconds(db.ConnectTimeoutSeconds));
            try
            {
                await conn.OpenAsync(connectCts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return new[] { new SchemaSection("tables", QueryResult.Fail(project, DatabaseType.ToString(), ConnectTimeoutMessage(db.ConnectTimeoutSeconds, db.RequiresVpn), "QUERY_CONNECT_TIMEOUT", sw.ElapsedMilliseconds, db.Environment)) };
            }

            connected = true;
            // 模板带用户参数而没有用户（owner 为 null 或空白，二者同义；Oracle 单表三段必须先解析归属）：
            // 未绑定或空白的用户占位符不能发给数据库，否则会静默查出 0 行；在执行任何一段之前显式拒绝。
            // 排在建连之后：建连失败仍归建连失败的失败段
            if (string.IsNullOrWhiteSpace(owner) && sections.Any(s => s.HasOwnerParam))
            {
                throw new InvalidOperationException($"{db.Type} 的单表元数据必须先解析归属（owner），不能直接按表名查询");
            }
            // 段循环共享执行硬取消：元数据查询同样受读上限约束（总预算 = ReadCommandTimeout）
            using var queryCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            queryCts.CancelAfter(TimeSpan.FromSeconds(db.ReadCommandTimeout));

            var results = new List<SchemaSection>();
            foreach (SchemaSectionTemplate section in sections)
            {
                // 每段各自计时（使用审计 T11）：从建命令前到读完为止；段内失败也带上已用时间
                var sectionSw = Stopwatch.StartNew();
                try
                {
                    await using DbCommand cmd = conn.CreateCommand();
                    (string sectionSql, string paramName) = AdaptSchemaTemplate(section.Sql);
                    if (section.HasOwnerParam)
                    {
                        sectionSql = AdaptOwnerTemplate(sectionSql);
                    }
                    cmd.CommandText = sectionSql;
                    cmd.CommandTimeout = db.ReadCommandTimeout;
                    // 用户参数必须先于表参数添加：ODP.NET 按位置绑定
                    if (section.HasOwnerParam)
                    {
                        DbParameter ownerParam = cmd.CreateParameter();
                        ownerParam.ParameterName = OwnerSchemaPlaceholder.ParamName;
                        ownerParam.Value = owner;
                        cmd.Parameters.Add(ownerParam);
                    }
                    if (section.HasTableParam)
                    {
                        DbParameter p = cmd.CreateParameter();
                        p.ParameterName = paramName;
                        p.Value = table;
                        cmd.Parameters.Add(p);
                    }
                    await using DbDataReader reader = await cmd.ExecuteReaderAsync(queryCts.Token);
                    var (columns, rows, truncated) = await ReadAsync(reader, db.MaxRows, queryCts.Token);
                    // 列段 0 行即查不到（一张表不可能没有列）：不再执行索引段、外键段，直接返回 TABLE_NOT_FOUND
                    if (section.Name == "columns" && rows.Count == 0)
                    {
                        return new[] { new SchemaSection("columns", QueryResult.Fail(project, DatabaseType.ToString(), SchemaTarget.NotFoundMessage(table!), "TABLE_NOT_FOUND", sectionSw.ElapsedMilliseconds, db.Environment)) };
                    }
                    results.Add(new SchemaSection(section.Name, QueryResult.Ok(project, DatabaseType.ToString(), columns, rows, db.MaxRows, truncated, sectionSw.ElapsedMilliseconds, db.Environment)));
                }
                catch (DbException ex)
                {
                    switch (ClassifyExecutionFailure(ex, queryCts, ct))
                    {
                        case CancelFailureKind.ServerTimeout:
                            // 超时定时器已触发、驱动随后才报错：与段内「元数据查询超时」分支同口径（段名 + 段内耗时）
                            return new[] { new SchemaSection(section.Name, QueryResult.Fail(project, DatabaseType.ToString(), QueryTimeoutMessage(db.ReadCommandTimeout), "QUERY_TIMEOUT", sectionSw.ElapsedMilliseconds, db.Environment)) };
                        case CancelFailureKind.ClientCanceled:
                            // 外部已取消：转成 OperationCanceledException，与驱动直接抛它时走同一条路（向上传播）
                            throw new OperationCanceledException("查询被取消", ex, ct);
                        case CancelFailureKind.SessionFault:
                            // 会话异常（理由见 ExecuteQueryAttemptAsync）：趁连接仍被持有清掉连接池，整次调用交给上层重试，段名随异常带出
                            TryDiscardConnection(conn, project, db);
                            throw new SessionFaultException(ex, section.Name);
                    }

                    // 任一段失败（表不存在等）即短路返回，调用方透传错误
                    return new[] { new SchemaSection(section.Name, QueryResult.Fail(project, DatabaseType.ToString(), $"元数据查询错误: {ex.Message}", "QUERY_ERROR", sectionSw.ElapsedMilliseconds, db.Environment)) };
                }
                catch (TimeoutException ex)
                {
                    return new[] { new SchemaSection(section.Name, QueryResult.Fail(project, DatabaseType.ToString(), $"元数据查询超时: {ex.Message}", "QUERY_TIMEOUT", sectionSw.ElapsedMilliseconds, db.Environment)) };
                }
            }
            return results;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // 服务端执行超时 CTS 触发（外部未取消）
            return new[] { new SchemaSection("tables", QueryResult.Fail(project, DatabaseType.ToString(), QueryTimeoutMessage(db.ReadCommandTimeout), "QUERY_TIMEOUT", sw.ElapsedMilliseconds, db.Environment)) };
        }
        catch (OperationCanceledException)
        {
            throw; // 客户端取消向上传播，不包装
        }
        catch (DbException ex) when (!connected)
        {
            // 建连阶段驱动直接报错：归类为建连失败（段名沿用现在的 tables）
            sw.Stop();
            return new[] { new SchemaSection("tables", QueryResult.Fail(project, DatabaseType.ToString(), ConnectFailedMessage(ex.Message, db.RequiresVpn), "QUERY_CONNECT_FAILED", sw.ElapsedMilliseconds, db.Environment)) };
        }
        catch (DbException ex)
        {
            // 建连之后未归入段循环的驱动异常：包装为失败段，不逃逸
            return new[] { new SchemaSection("tables", QueryResult.Fail(project, DatabaseType.ToString(), $"元数据查询错误: {ex.Message}", "QUERY_ERROR", sw.ElapsedMilliseconds, db.Environment)) };
        }
        finally
        {
            // 归还连接时的驱动异常不能顶替结果或正在传播的异常：静默释放，只记日志
            await DisposeQuietlyAsync(conn, project, db);
        }
    }

    /// <summary>
    /// 单条元数据模板查询：独立开连接（与 GetSchemaAsync 段循环的建连/超时/异常矩阵一致，
    /// 失败包装为 FAIL QueryResult 不逃逸）。paramValue 绑定 @table（LIKE 模式值需调用方先经
    /// QueryErrorAssist.EscapeLikePattern 转义）。
    /// 耗时从建连成功之后起算（不含建连）；建连超时或建连失败时计时尚未开始，耗时记 0。
    /// </summary>
    public Task<QueryResult> ExecuteSchemaQueryAsync(string project, ResolvedDatabase db, string sql, string paramValue, CancellationToken ct)
        => ExecuteSchemaQueryAsync(project, db, sql, paramValue, owner: null, ct);

    /// <summary>
    /// 单条元数据模板查询（带用户）：owner 非空白时 @owner 改写为方言 token 并先于表参数绑定；
    /// 空白等同没传。其余行为（建连/超时/异常矩阵、计时口径）与原签名相同。
    /// </summary>
    public async Task<QueryResult> ExecuteSchemaQueryAsync(string project, ResolvedDatabase db, string sql, string paramValue, string? owner, CancellationToken ct)
    {
        // 整条查询计时（使用审计 T11）：建连之后到读完；成功与失败都写。
        // 会话异常重试时每次尝试重新计时，返回最后一次尝试的耗时（不含建连）；建连超时或建连失败时计时尚未开始，耗时记 0。
        var sw = new Stopwatch();
        return await RunWithSessionRecoveryAsync(project, db, sw, ct,
            () => ExecuteSchemaQueryAttemptAsync(project, db, sql, paramValue, owner, sw, ct),
            (fault, elapsed) => QueryResult.Fail(project, DatabaseType.ToString(), ProviderFailureRules.ReadSessionFaultMessage(fault.Message), ProviderFailureRules.SessionFaultCode, elapsed, db.Environment));
    }

    /// <summary>单条元数据查询的一次尝试（计时口径见上面的公共方法）。抛 SessionFaultException 表示连接会话异常（连接池已丢弃），由调用方决定是否重试。</summary>
    private async Task<QueryResult> ExecuteSchemaQueryAttemptAsync(string project, ResolvedDatabase db, string sql, string paramValue, string? owner, Stopwatch sw, CancellationToken ct)
    {
        sw.Reset(); // 每次尝试从头计时：重试在建连阶段就失败时耗时记 0，而不是上一次尝试的耗时
        bool connected = false; // 建连阶段标志——建连阶段的驱动异常归 QUERY_CONNECT_FAILED
        DbConnection? conn = null; // 在 finally 里释放：归还时的驱动异常不能顶替结果或正在传播的异常（见 DisposeQuietlyAsync）
        try
        {
            conn = CreateConnection(db.ConnectionString);
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(TimeSpan.FromSeconds(db.ConnectTimeoutSeconds));
            try
            {
                await conn.OpenAsync(connectCts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // 建连超时：计时还没开始，保持 0
                return QueryResult.Fail(project, DatabaseType.ToString(), ConnectTimeoutMessage(db.ConnectTimeoutSeconds, db.RequiresVpn), "QUERY_CONNECT_TIMEOUT", 0, db.Environment);
            }

            connected = true;
            sw.Restart(); // 每次尝试重新计时（首次等同 Start）

            // 执行阶段服务端硬取消：与 ExecuteQueryAsync 读路径一致
            using var queryCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            queryCts.CancelAfter(TimeSpan.FromSeconds(db.ReadCommandTimeout));

            // 执行阶段单独包一层：catch 里要用到 conn 与 queryCts。两者的声明必须留在原处——
            // 连接对象的创建要留在 try 内（归建连失败），超时计时要从建连之后起算。
            try
            {
                await using DbCommand cmd = conn.CreateCommand();
                (string adaptedSql, string paramName) = AdaptSchemaTemplate(sql);
                if (!string.IsNullOrWhiteSpace(owner))
                {
                    adaptedSql = AdaptOwnerTemplate(adaptedSql);
                }
                cmd.CommandText = adaptedSql;
                cmd.CommandTimeout = db.ReadCommandTimeout;
                // 用户参数必须先于表参数添加：ODP.NET 按位置绑定
                if (!string.IsNullOrWhiteSpace(owner))
                {
                    DbParameter ownerParam = cmd.CreateParameter();
                    ownerParam.ParameterName = OwnerSchemaPlaceholder.ParamName;
                    ownerParam.Value = owner;
                    cmd.Parameters.Add(ownerParam);
                }
                DbParameter p = cmd.CreateParameter();
                p.ParameterName = paramName;
                p.Value = paramValue;
                cmd.Parameters.Add(p);

                await using DbDataReader reader = await cmd.ExecuteReaderAsync(queryCts.Token);
                var (columns, rows, truncated) = await ReadAsync(reader, db.MaxRows, queryCts.Token);
                return QueryResult.Ok(project, DatabaseType.ToString(), columns, rows, db.MaxRows, truncated, sw.ElapsedMilliseconds, db.Environment);
            }
            catch (DbException ex)
            {
                // 驱动可能把取消报成 DbException（如 ODP.NET 的 ORA-01013）：先按令牌状态归类，其余才是普通执行错误
                switch (ClassifyExecutionFailure(ex, queryCts, ct))
                {
                    case CancelFailureKind.ServerTimeout:
                        // 超时定时器已触发、驱动随后才报错：与下面「超时 CTS 触发」分支同一结果
                        return QueryResult.Fail(project, DatabaseType.ToString(), QueryTimeoutMessage(db.ReadCommandTimeout), "QUERY_TIMEOUT", sw.ElapsedMilliseconds, db.Environment);
                    case CancelFailureKind.ClientCanceled:
                        // 外部已取消：转成 OperationCanceledException，与驱动直接抛它时走同一条路（向上传播）
                        throw new OperationCanceledException("查询被取消", ex, ct);
                    case CancelFailureKind.SessionFault:
                        // 会话异常（理由见 ExecuteQueryAttemptAsync）；这次尝试的耗时到此为止
                        TryDiscardConnection(conn, project, db);
                        sw.Stop();
                        throw new SessionFaultException(ex);
                }

                return QueryResult.Fail(project, DatabaseType.ToString(), $"元数据查询错误: {ex.Message}", "QUERY_ERROR", sw.ElapsedMilliseconds, db.Environment);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // 服务端执行超时 CTS 触发（外部未取消）
            return QueryResult.Fail(project, DatabaseType.ToString(), QueryTimeoutMessage(db.ReadCommandTimeout), "QUERY_TIMEOUT", sw.ElapsedMilliseconds, db.Environment);
        }
        catch (OperationCanceledException)
        {
            throw; // 客户端取消向上传播，不包装
        }
        catch (DbException ex) when (!connected)
        {
            // 建连阶段（创建连接对象、打开连接）驱动直接报错：不是超时，但同样连不上，提示停止重试
            sw.Stop();
            return QueryResult.Fail(project, DatabaseType.ToString(), ConnectFailedMessage(ex.Message, db.RequiresVpn), "QUERY_CONNECT_FAILED", sw.ElapsedMilliseconds, db.Environment);
        }
        catch (TimeoutException ex)
        {
            return QueryResult.Fail(project, DatabaseType.ToString(), $"元数据查询超时: {ex.Message}", "QUERY_TIMEOUT", sw.ElapsedMilliseconds, db.Environment);
        }
        finally
        {
            // 归还连接时的驱动异常不能顶替结果或正在传播的异常：静默释放，只记日志
            await DisposeQuietlyAsync(conn, project, db);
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

    /// <summary>一次执行尝试内部抛出：连接会话异常（连接池已丢弃）。只有基类的执行方法抛，由外层的自愈逻辑处置。</summary>
    private sealed class SessionFaultException(DbException inner, string? sectionName = null) : Exception(inner.Message, inner)
    {
        /// <summary>段循环里出错的段名；其余路径为 null。</summary>
        public string? SectionName { get; } = sectionName;
    }
}
