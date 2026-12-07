using System.Text.RegularExpressions;

namespace McpDbTools.Server.Admin;

/// <summary>
/// SQL Server 连接串里 Data Source 与「服务器 / 端口 / 实例名」三项的互转。
/// 驱动的构造器只把 Data Source 当一个整串，拆分只能自己做；
/// 带协议前缀（tcp: np: lpc: via:）、以 ( 或 [ 开头、或不符合 主机[\实例][,端口] 的，整串放服务器不拆。
/// </summary>
internal static class SqlServerDataSource
{
    private static readonly Regex Pattern = new(
        @"^(?<host>[^\\,]+)(?:\\(?<instance>[^,]*))?(?:,(?<port>\d+))?$", RegexOptions.Compiled);

    private static readonly string[] ProtocolPrefixes = { "tcp:", "np:", "lpc:", "via:" };

    /// <summary>拆 Data Source。能拆的返回主机、端口、实例名三项；不能拆的整串放在 Server，另两项为空。</summary>
    internal static (string Server, string Port, string Instance) Split(string dataSource)
    {
        string value = dataSource.Trim();
        if (IsOpaque(value))
        {
            return (value, string.Empty, string.Empty);
        }

        Match match = Pattern.Match(value);
        return match.Success
            ? (match.Groups["host"].Value, match.Groups["port"].Value, match.Groups["instance"].Value)
            : (value, string.Empty, string.Empty);
    }

    /// <summary>端口和实例名都为空时原样返回 server（保证没拆的形式原样往返），否则拼成 主机\实例,端口。</summary>
    internal static string Format(string server, string port, string instance)
    {
        if (string.IsNullOrEmpty(port) && string.IsNullOrEmpty(instance))
        {
            return server;
        }

        string result = server;
        if (!string.IsNullOrEmpty(instance))
        {
            result += "\\" + instance;
        }

        if (!string.IsNullOrEmpty(port))
        {
            result += "," + port;
        }

        return result;
    }

    private static bool IsOpaque(string value)
        => value.StartsWith('(') || value.StartsWith('[')
            || ProtocolPrefixes.Any(prefix => value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
}
