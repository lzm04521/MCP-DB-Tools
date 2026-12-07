using Microsoft.Extensions.Logging;

namespace McpDbTools.Server.Database;

/// <summary>
/// 不向外抛的日志辅助：日志器自己失效（日志文件被占用、磁盘满、无写权限）时丢弃这一条。
/// <para>
/// 环境信息采集的约定是后台任务不故障、在途项必摘除、记录文件读写不抛出，这些路径上的日志
/// 不能把日志器的异常带进主流程。日志器是上报通道本身，它失效时没有别的通道可报，只能丢弃这一条。
/// </para>
/// </summary>
internal static class SafeLogger
{
    /// <summary>记日志；日志器自己抛出时吞掉。</summary>
    public static void LogSafely(
        this ILogger logger, LogLevel logLevel, Exception? exception, string message, params object?[] args)
    {
        try
        {
            logger.Log(logLevel, exception, message, args);
        }
        catch (Exception)
        {
            // 日志器失效，无处可报
        }
    }
}
