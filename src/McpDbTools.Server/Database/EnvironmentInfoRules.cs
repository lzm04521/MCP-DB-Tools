using System.Security.Cryptography;
using System.Text;
using McpDbTools.Server.Configuration;

namespace McpDbTools.Server.Database;

/// <summary>
/// 环境实际信息采集的纯规则：指纹、总预算、新鲜度判定、失败分类。
/// 无 I/O、无状态，便于单测与各任务复用（设计文档 5.3 / 6.1）。
/// </summary>
public static class EnvironmentInfoRules
{
    /// <summary>全局并发采集上限。超出排队，避免一次配置变更后同时打开大量连接。</summary>
    public const int MaxParallelProbes = 4;

    /// <summary>单条探测语句最多返回的行数（版本/配置查询均只取首行）。</summary>
    public const int ProbeMaxRows = 16;

    /// <summary>语句执行预算：一次采集的总预算 = 环境建连超时 + 本值。</summary>
    public static readonly TimeSpan StatementBudget = TimeSpan.FromSeconds(15);

    /// <summary>失败退避：失败后 30 分钟内不再采集。</summary>
    public static readonly TimeSpan FailureBackoff = TimeSpan.FromMinutes(30);

    /// <summary>失败类别：建连超时（QUERY_CONNECT_TIMEOUT）。</summary>
    public const string CategoryConnectTimeout = "连接超时";

    /// <summary>失败类别：必需组建连阶段失败（`QUERY_CONNECT_FAILED`，或报错含连接关键字）。</summary>
    public const string CategoryUnreachable = "连不上";

    /// <summary>失败类别：权限不足（permission denied / ORA-00942 等）。</summary>
    public const string CategoryNoPermission = "无权限";

    /// <summary>失败类别：语句执行超预算或 QUERY_TIMEOUT。</summary>
    public const string CategoryProbeTimeout = "采集超时";

    /// <summary>失败类别：其余失败。</summary>
    public const string CategoryFailed = "失败";

    // 权限类报错关键字（不区分大小写子串匹配）
    private static readonly string[] PermissionKeywords =
    {
        "permission denied",
        "permission was denied",
        "command denied",
        "ORA-00942",
        "ORA-01031"
    };

    // 连接类报错关键字（不区分大小写子串匹配）
    private static readonly string[] ConnectionKeywords =
    {
        "connect",
        "connection",
        "login failed",
        "logon denied",
        "access denied for user",
        "password authentication failed",
        "ORA-12154",
        "ORA-12541",
        "ORA-12505",
        "ORA-12514",
        "ORA-12543"
    };

    /// <summary>
    /// 连接配置指纹：SHA-256（UTF-8 的 "{类型}\n{连接串}"）十六进制小写的前 16 位。
    /// 只输出哈希，不泄露连接串；类型用枚举名原样，形式跨版本稳定。
    /// </summary>
    public static string Fingerprint(DatabaseType type, string connectionString)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{type}\n{connectionString}"));
        return Convert.ToHexString(hash)[..16].ToLowerInvariant();
    }

    /// <summary>
    /// 一次采集的总预算：环境建连超时 + 语句预算。
    /// 不可达的库由 ExecuteQueryAsync 的建连超时先到期（早 statementBudget），归类确定。
    /// </summary>
    public static TimeSpan TotalBudget(int connectTimeoutSeconds, TimeSpan statementBudget)
        => TimeSpan.FromSeconds(connectTimeoutSeconds) + statementBudget;

    /// <summary>无记录或指纹不同时的结论：Pending + 触发采集，不展示旧记录。</summary>
    public static EnvironmentInfoDecision Pending()
        => new(
            new EnvironmentInfoView(
                EnvironmentInfoStatus.Pending,
                new Dictionary<string, string>(StringComparer.Ordinal),
                null,
                null,
                Array.Empty<string>()),
            ShouldRefresh: true);

    /// <summary>
    /// 新鲜度判定（设计文档 6.1）。"今天"按本地日期；记录日期不是今天（含未来）即过期。
    /// 失败记录按距今时长退避；部分取到视同采集完成，不按失败重试。
    /// </summary>
    public static EnvironmentInfoDecision Evaluate(
        EnvironmentInfoRecord? record, string currentFingerprint, DateTimeOffset now)
    {
        // 无记录或连接配置已变更：不展示旧记录，立即重新采集
        if (record is null || !string.Equals(record.Fingerprint, currentFingerprint, StringComparison.Ordinal))
        {
            return Pending();
        }

        // 非 ok/partial 一律按失败处理；时长为负（时钟回拨）按不足退避处理
        bool completed = record.Status is "ok" or "partial";
        if (!completed)
        {
            bool backoffElapsed = now - record.CollectedAt >= FailureBackoff;
            return new EnvironmentInfoDecision(FailedView(record), backoffElapsed);
        }

        EnvironmentInfoStatus status = record.Status == "partial"
            ? EnvironmentInfoStatus.Partial
            : EnvironmentInfoStatus.Ok;
        bool stale = record.CollectedAt.LocalDateTime.Date != now.LocalDateTime.Date;
        return new EnvironmentInfoDecision(
            new EnvironmentInfoView(status, record.Facts, record.CollectedAt, record.Error, record.Partial),
            stale);
    }

    /// <summary>
    /// 失败分类（设计文档 5.3）：错误码优先，其次报错文案关键字；只给类别，不透出驱动原始报错。
    /// 例外：QUERY_CONNECT_FAILED 排在权限关键字之后，报错含权限字样时仍归无权限。
    /// </summary>
    public static string ClassifyFailure(string? errorCode, string? error, bool requiredGroup)
    {
        if (errorCode == "QUERY_CONNECT_TIMEOUT")
        {
            return CategoryConnectTimeout;
        }
        if (errorCode == "QUERY_TIMEOUT")
        {
            return CategoryProbeTimeout;
        }
        if (ContainsAny(error, PermissionKeywords))
        {
            return CategoryNoPermission;
        }
        if (errorCode == "QUERY_CONNECT_FAILED")
        {
            // 驱动在建连阶段直接报错：必需组才算"连不上"，可选组失败不影响环境可用性。
            // 排在权限关键字之后：建连报错里带权限字样（如 permission denied for database）说明连得上但账号没权限，归"无权限"更准
            return requiredGroup ? CategoryUnreachable : CategoryFailed;
        }
        // 仅必需组的连接失败才归为"连不上"；可选组失败不影响环境可用性
        if (requiredGroup && ContainsAny(error, ConnectionKeywords))
        {
            return CategoryUnreachable;
        }
        return CategoryFailed;
    }

    private static EnvironmentInfoView FailedView(EnvironmentInfoRecord record)
        => new(EnvironmentInfoStatus.Failed, record.Facts, record.CollectedAt, record.Error, record.Partial);

    private static bool ContainsAny(string? text, string[] keywords)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }
        foreach (string keyword in keywords)
        {
            if (text.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }
}
