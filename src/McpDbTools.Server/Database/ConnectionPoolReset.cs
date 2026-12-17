using McpDbTools.Server.Configuration;
using Microsoft.Data.SqlClient;
using MySqlConnector;
using Npgsql;
using Oracle.ManagedDataAccess.Client;
using DatabaseType = McpDbTools.Server.Configuration.DatabaseType;

namespace McpDbTools.Server.Database;

/// <summary>
/// 按驱动重置某个连接串的连接池，供 Admin 的「重置连接池」使用（传入的是配置里与建池完全相同的已解析连接串）。
/// 关闭的是空闲连接；正在使用的连接不受影响、归还时才被丢弃（ODP.NET 文档对 ClearPool 的说明，其余驱动同义）。
/// 用未打开的连接对象即可调用，不连库。会话异常自愈不走这里：那条路径手里只有已打开的连接，
/// 由 OracleProvider 直接把连接对象交给驱动（原因见下方 ClearPool 的说明）。
/// </summary>
internal static class ConnectionPoolReset
{
    /// <summary>
    /// 清空 <paramref name="connectionString"/> 对应的连接池，不连库。池尚未建立时四种驱动都静默返回
    /// （ODP.NET 文档说找不到池会抛 InvalidOperationException，3.21.210 实测不抛——调用方无从得知有没有东西可清）。
    /// 畸形连接串四种驱动都在构造连接对象时抛 <see cref="ArgumentException"/>，交给调用方：
    /// 自愈路径由 <c>DatabaseProviderBase.TryDiscardConnection</c> 兜住，Admin 路径转成失败结果。
    /// 不要拿已打开连接的 ConnectionString 来调用：ODP.NET 在连接打开后不再返回密码，会落到另一个池键上静默空转
    /// （自愈路径由 OracleProvider 直接把连接对象交给驱动；Admin 路径用的是配置里的完整串，与建池的串一致）。
    /// </summary>
    internal static void ClearPool(DatabaseType type, string connectionString)
    {
        switch (type)
        {
            case DatabaseType.SqlServer:
                SqlConnection.ClearPool(new SqlConnection(connectionString));
                break;
            case DatabaseType.MySql:
                MySqlConnection.ClearPool(new MySqlConnection(connectionString));
                break;
            case DatabaseType.Oracle:
                OracleConnection.ClearPool(new OracleConnection(connectionString));
                break;
            case DatabaseType.PostgreSql:
                NpgsqlConnection.ClearPool(new NpgsqlConnection(connectionString));
                break;
            default:
                throw new NotSupportedException($"不支持的数据库类型: {type}");
        }
    }
}
