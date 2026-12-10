using McpDbTools.Server.Configuration;

namespace McpDbTools.Server.Database;

/// <summary>
/// 元数据采样的服务端限行语句（使用审计 T7）。
/// 采样语句由工具自己拼接、不经 SqlGuard 校验，行数必须在语句里由数据库端限制：
/// 只截 provider 的 maxRows 时服务端仍会返回 sampleRows 行，客户端读满上限后会把采样段标成 truncated。
/// </summary>
internal static class SampleSqlBuilder
{
    /// <summary>
    /// 构造服务端限行的采样语句。table 为已校验的表标识符（可带一段前缀），不再转义；
    /// SQL Server 用 TOP (rows)（noLock 时加 WITH (NOLOCK)），Oracle 用 ROWNUM，MySQL / PostgreSQL 用 LIMIT。
    /// rows ≤ 0 抛 <see cref="ArgumentOutOfRangeException"/>；noLock 只对 SQL Server 有意义。
    /// </summary>
    public static string Build(DatabaseType type, string table, int rows, bool noLock)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rows);
        return type switch
        {
            DatabaseType.SqlServer => $"SELECT TOP ({rows}) * FROM {table}" + (noLock ? " WITH (NOLOCK)" : string.Empty),
            DatabaseType.Oracle => $"SELECT * FROM {table} WHERE ROWNUM <= {rows}",
            DatabaseType.MySql or DatabaseType.PostgreSql => $"SELECT * FROM {table} LIMIT {rows}",
            _ => throw new ArgumentOutOfRangeException(nameof(type), type, "不支持的数据库类型"),
        };
    }
}
