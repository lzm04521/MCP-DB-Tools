using System.Data.Common;
using System.Diagnostics;
using McpDbTools.Server.Configuration;
using Microsoft.Extensions.Logging;
using Oracle.ManagedDataAccess.Client;
using DatabaseType = McpDbTools.Server.Configuration.DatabaseType;

namespace McpDbTools.Server.Database;

/// <summary>Oracle 提供者。使用 ODP.NET 托管驱动（3.21.x，兼容 11g R2+）。</summary>
public sealed class OracleProvider : DatabaseProviderBase
{
    public override DatabaseType DatabaseType => DatabaseType.Oracle;

    /// <summary><paramref name="logger"/> 是会话异常自愈事件的日志出口（丢弃连接池、不重试的原因）；省略时不记日志。</summary>
    public OracleProvider(ILogger<OracleProvider>? logger = null)
        : base(logger)
    {
    }

    protected override DbConnection CreateConnection(string connectionString)
        => new OracleConnection(connectionString);

    /// <summary>ODP.NET 绑定变量仅识别 : 前缀且 TABLE 为 Oracle 保留字（ORA-00936/ORA-01745），元数据占位符改写为 :tbl（见基类 SchemaPlaceholder）。</summary>
    protected override (string Token, string ParamName) SchemaPlaceholder => (":tbl", ":tbl");

    /// <summary>
    /// 带用户模板的占位符沿用冒号前缀（ODP.NET 只认 : 绑定变量），owner 占位符改写为 :own。
    /// </summary>
    protected override (string Token, string ParamName) OwnerSchemaPlaceholder => (":own", ":own");

    /// <summary>ODP.NET 把取消报告成 ORA-01013，而不是抛 OperationCanceledException；按完整错误栈里的错误号判断（见 ProviderFailureRules.IsOracleCancel）。</summary>
    internal override bool IsCancelError(DbException ex)
        => ex is OracleException o && ProviderFailureRules.IsOracleCancel(o.Errors.Cast<OracleError>().Select(e => e.Number));

    /// <summary>
    /// 清掉这条连接所在环境的连接池：空闲连接立即关闭，在用的归还时丢弃，之后拿到的都是新会话。
    /// 直接把持有的这条连接交给驱动。不能用它的 ConnectionString 去定位连接池：ODP.NET 在连接打开后
    /// 默认不再返回密码（Persist Security Info=false），拿到的串比建池时少一个属性，会落到另一个池键上、静默空转。
    /// 清池的粒度由驱动决定：按去掉密码值之外的连接串属性定位，两个只差密码的环境会被一起清（代价只是多一次重连）。
    /// </summary>
    protected internal override void DiscardConnection(DbConnection conn)
        => OracleConnection.ClearPool((OracleConnection)conn);

    /// <summary>
    /// Oracle 执行计划：同连接两条语句——EXPLAIN PLAN FOR（仅硬解析，不执行）写入 PLAN_TABLE，
    /// 再经 DBMS_XPLAN.DISPLAY() 读计划行集。无会话级 SET 状态，无需复位。
    /// 依赖 PLAN_TABLE 存在（现代库默认有）；精简权限账号缺失时由下方 DbException 包装为 QUERY_ERROR，
    /// 错误信息含 ORA- 号与提示。
    /// </summary>
    public override async Task<QueryResult> ExplainAsync(string project, ResolvedDatabase db, string sql, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connectCts.CancelAfter(TimeSpan.FromSeconds(db.ConnectTimeoutSeconds));
        // 连接在 finally 里静默释放：归还时的驱动异常不能顶替本次结果或正在传播的异常（理由见基类 DisposeQuietlyAsync）。
        // 连接对象的创建仍在 try 内，建连阶段各分支的行为不变
        OracleConnection? conn = null;
        try
        {
            conn = new OracleConnection(db.ConnectionString);
            try
            {
                await conn.OpenAsync(connectCts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return QueryResult.Fail(project, DatabaseType.ToString(), ConnectTimeoutMessage(db.ConnectTimeoutSeconds, db.RequiresVpn), "QUERY_CONNECT_TIMEOUT", sw.ElapsedMilliseconds, db.Environment);
            }
            catch (DbException ex)
            {
                // 建连阶段驱动直接报错（如 Oracle 的 ORA-12154 TNS 解析失败、SQL Server 登录前握手被断开）：归类为建连失败，不逃逸
                return QueryResult.Fail(project, DatabaseType.ToString(), ConnectFailedMessage(ex.Message, db.RequiresVpn), "QUERY_CONNECT_FAILED", sw.ElapsedMilliseconds, db.Environment);
            }

            (string planSql, string readSql) = BuildExplainStatements(sql);
            // 执行阶段服务端硬取消：读路径用 min(环境 commandTimeout, 全局读上限)；
            // ODP.NET 3.21 的 CommandTimeout 无效，网络挂起只能靠 CTS 中止
            using var queryCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            queryCts.CancelAfter(TimeSpan.FromSeconds(db.ReadCommandTimeout));
            try
            {
                await using (DbCommand plan = conn.CreateCommand())
                {
                    plan.CommandText = planSql;
                    plan.CommandTimeout = db.ReadCommandTimeout;
                    await plan.ExecuteNonQueryAsync(queryCts.Token);
                }

                await using DbCommand read = conn.CreateCommand();
                read.CommandText = readSql;
                read.CommandTimeout = db.ReadCommandTimeout;
                await using DbDataReader reader = await read.ExecuteReaderAsync(queryCts.Token);
                var (columns, rows, truncated) = await ReadAsync(reader, db.MaxRows, queryCts.Token);
                sw.Stop();
                return QueryResult.Ok(project, DatabaseType.ToString(), columns, rows, db.MaxRows, truncated, sw.ElapsedMilliseconds, db.Environment);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // 服务端执行超时 CTS 触发（外部未取消）
                sw.Stop();
                return QueryResult.Fail(project, DatabaseType.ToString(), QueryTimeoutMessage(db.ReadCommandTimeout), "QUERY_TIMEOUT", sw.ElapsedMilliseconds, db.Environment);
            }
            catch (DbException ex)
            {
                // 驱动可能把取消报成 DbException（如 ODP.NET 的 ORA-01013）：先按令牌状态归类，其余才是普通执行错误
                switch (ClassifyExecutionFailure(ex, queryCts, ct))
                {
                    case CancelFailureKind.ServerTimeout:
                        // 超时定时器已触发、驱动随后才报错：与上面「超时 CTS 触发」分支同一结果
                        sw.Stop();
                        return QueryResult.Fail(project, DatabaseType.ToString(), QueryTimeoutMessage(db.ReadCommandTimeout), "QUERY_TIMEOUT", sw.ElapsedMilliseconds, db.Environment);
                    case CancelFailureKind.ClientCanceled:
                        // 外部已取消：转成 OperationCanceledException，与驱动直接抛它时走同一条路（向上传播）
                        throw new OperationCanceledException("查询被取消", ex, ct);
                    case CancelFailureKind.SessionFault:
                        // 执行计划不自动重试（与写路径一致）：丢弃连接池后把会话异常报给调用方
                        TryDiscardConnection(conn, project, db);
                        sw.Stop();
                        _logger.LogWarning("数据库会话异常，已丢弃 {Project}/{Environment} 的连接池（执行计划不自动重试）：{DriverError}", project, db.Environment, ex.Message);
                        return QueryResult.Fail(project, DatabaseType.ToString(), ProviderFailureRules.SessionFaultMessage(ex.Message, "已丢弃该环境的连接池；执行计划不自动重试，可重试一次"), ProviderFailureRules.SessionFaultCode, sw.ElapsedMilliseconds, db.Environment);
                }

                sw.Stop();
                return QueryResult.Fail(project, DatabaseType.ToString(), $"执行计划查询错误: {ex.Message}（精简权限账号可能缺少 PLAN_TABLE）", "QUERY_ERROR", sw.ElapsedMilliseconds, db.Environment);
            }
        }
        finally
        {
            await DisposeQuietlyAsync(conn, project, db);
        }
    }

    /// <summary>EXPLAIN PLAN 双语句（纯函数，供测试与实现共用）。</summary>
    internal static (string PlanSql, string ReadSql) BuildExplainStatements(string sql)
        => ($"EXPLAIN PLAN FOR {sql.Trim().TrimEnd(';')}", "SELECT * FROM TABLE(DBMS_XPLAN.DISPLAY())");
}
