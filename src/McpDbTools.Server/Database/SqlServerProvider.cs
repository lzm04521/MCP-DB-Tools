using System.Data.Common;
using System.Diagnostics;
using McpDbTools.Server.Configuration;
using Microsoft.Data.SqlClient;
using DatabaseType = McpDbTools.Server.Configuration.DatabaseType;

namespace McpDbTools.Server.Database;

/// <summary>SQL Server 提供者。连接池由 SqlClient 内置管理。</summary>
public sealed class SqlServerProvider : DatabaseProviderBase
{
    public override DatabaseType DatabaseType => DatabaseType.SqlServer;

    protected override DbConnection CreateConnection(string connectionString)
        => new SqlConnection(connectionString);

    /// <summary>
    /// SQL Server 的错误号是可靠的分类依据（207 列名无效、208 对象名无效）：中文实例的消息无法用英文正则识别，
    /// 故把 SqlException.Errors 逐条带出。非 SqlException 不当作「带了错误号」。
    /// </summary>
    internal override IReadOnlyList<VendorError> GetVendorErrors(DbException ex)
    {
        if (ex is not SqlException sql)
        {
            return Array.Empty<VendorError>();
        }
        var errors = new List<VendorError>(sql.Errors.Count);
        foreach (SqlError error in sql.Errors)
        {
            errors.Add(new VendorError(error.Number, error.Message));
        }
        return errors;
    }

    /// <summary>
    /// SQL Server 执行计划：同连接三步 SET SHOWPLAN_ALL ON → ExecuteReader(sql)（不实际执行，返回计划行集）
    /// → finally SET OFF。OFF 必须复位：连接池复用会话级 SET，不复位会污染池中连接（后续查询返回计划而非数据）。
    /// 双保险：SqlClient 归还池化连接时执行 sp_reset_connection 亦会重置 SET 选项；此处 finally 兜异常路径。
    /// </summary>
    public override async Task<QueryResult> ExplainAsync(string project, ResolvedDatabase db, string sql, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        await using var conn = new SqlConnection(db.ConnectionString);
        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connectCts.CancelAfter(TimeSpan.FromSeconds(db.ConnectTimeoutSeconds));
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

        string[] seq = BuildShowPlanSequence(sql);
        // 执行阶段服务端硬取消：读路径用 min(环境 commandTimeout, 全局读上限)
        using var queryCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        queryCts.CancelAfter(TimeSpan.FromSeconds(db.ReadCommandTimeout));
        try
        {
            await using (DbCommand on = conn.CreateCommand())
            {
                on.CommandText = seq[0];
                on.CommandTimeout = db.ReadCommandTimeout;
                await on.ExecuteNonQueryAsync(queryCts.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // 服务端执行超时 CTS 触发（外部未取消）
            return QueryResult.Fail(project, DatabaseType.ToString(), QueryTimeoutMessage(db.ReadCommandTimeout), "QUERY_TIMEOUT", sw.ElapsedMilliseconds, db.Environment);
        }
        catch (DbException ex)
        {
            // SET SHOWPLAN_ALL ON 失败（权限等）：包装为 QUERY_ERROR，不逃逸
            return QueryResult.Fail(project, DatabaseType.ToString(), $"执行计划查询错误: {ex.Message}", "QUERY_ERROR", sw.ElapsedMilliseconds, db.Environment);
        }

        try
        {
            await using DbCommand plan = conn.CreateCommand();
            plan.CommandText = seq[1];
            plan.CommandTimeout = db.ReadCommandTimeout;
            await using DbDataReader reader = await plan.ExecuteReaderAsync(queryCts.Token);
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
        finally
        {
            try
            {
                await using DbCommand off = conn.CreateCommand();
                off.CommandText = seq[2];
                off.CommandTimeout = db.CommandTimeout;
                // 复位不用业务取消令牌：主查询已取消/失败也要尽力复位，避免污染池化连接
                await off.ExecuteNonQueryAsync(CancellationToken.None);
            }
            catch
            {
                // 连接已死时复位无意义（连接销毁不归还池）；吞掉避免掩盖主异常——此处仅清理路径，非业务错误
            }
        }
    }

    /// <summary>SHOWPLAN 三步命令序列（纯函数，供测试与实现共用）。</summary>
    internal static string[] BuildShowPlanSequence(string sql)
        => new[] { "SET SHOWPLAN_ALL ON", sql.Trim().TrimEnd(';'), "SET SHOWPLAN_ALL OFF" };
}
