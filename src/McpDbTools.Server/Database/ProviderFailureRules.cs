namespace McpDbTools.Server.Database;

/// <summary>
/// 执行阶段失败的取消来源。驱动对"语句被取消"的报法不统一：多数抛 OperationCanceledException，
/// ODP.NET 报告的是 OracleException ORA-01013。所以归类不能只看异常类型，还要看本工具的令牌状态。
/// </summary>
internal enum CancelFailureKind
{
    /// <summary>不是取消：普通执行错误。</summary>
    None,

    /// <summary>工具自己的超时定时器到点。</summary>
    ServerTimeout,

    /// <summary>调用方（MCP 请求 / 采集预算）取消了令牌。</summary>
    ClientCanceled,

    /// <summary>驱动报告语句被取消，但工具没有请求过取消：该环境的连接会话异常。</summary>
    SessionFault
}

/// <summary>执行阶段 DbException 的取消归类与会话异常文案。纯函数，不持有连接，便于单测。</summary>
internal static class ProviderFailureRules
{
    /// <summary>会话异常的错误码。</summary>
    internal const string SessionFaultCode = "QUERY_SESSION_FAULT";

    /// <summary>
    /// 执行阶段拿到 DbException 时的归类。调用方取消优先于服务端超时：两个令牌可能前后脚触发，对外按"客户端先放弃"处理。
    /// </summary>
    internal static CancelFailureKind Classify(bool timeoutFired, bool clientCanceled, bool driverReportedCancel)
        => clientCanceled ? CancelFailureKind.ClientCanceled
        : timeoutFired ? CancelFailureKind.ServerTimeout
        : driverReportedCancel ? CancelFailureKind.SessionFault
        : CancelFailureKind.None;

    /// <summary>
    /// ODP.NET 的取消报成 ORA-01013。只看错误栈里的错误号，不看消息文本：ORA-01013 可能是顶层错误，
    /// 也可能被 ORA-00604 / ORA-02055 等包裹在内层（OracleException.Errors 是完整错误栈）；
    /// 而应用自定义错误（RAISE_APPLICATION_ERROR）的消息里提到 ORA-01013 并不代表语句被取消。
    /// </summary>
    internal static bool IsOracleCancel(IEnumerable<int> errorNumbers)
        => errorNumbers.Contains(1013);

    /// <summary>会话异常文案：固定前后缀，中间是本次已采取的动作。</summary>
    internal static string SessionFaultMessage(string driverMessage, string action)
        => $"数据库报告语句被取消（{driverMessage}），但工具并未请求取消：多为该环境的连接会话异常（也可能是数据库侧的取消）。{action}。请停止重试，并提示用户在管理页对该环境执行「重置连接池」，或重启服务";

    /// <summary>读语句：已丢弃旧连接并用新连接重试一次，仍然失败。</summary>
    internal static string ReadSessionFaultMessage(string driverMessage)
        => SessionFaultMessage(driverMessage, "已丢弃旧连接并用新连接重试一次，仍然失败");

    /// <summary>写语句：不自动重试。</summary>
    internal static string WriteSessionFaultMessage(string driverMessage)
        => SessionFaultMessage(driverMessage, "语句已被数据库中止；已丢弃该连接，写操作不自动重试，可重试一次");
}
