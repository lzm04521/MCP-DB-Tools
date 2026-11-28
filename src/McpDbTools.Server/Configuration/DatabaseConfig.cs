using System.Text.Json.Serialization;

namespace McpDbTools.Server.Configuration;

/// <summary>
/// 数据库类型枚举。新增类型时同步更新 <see cref="DatabaseProviderFactory"/> 与 SqlGuard 白名单。
/// </summary>
[JsonConverter(typeof(DatabaseTypeJsonConverter))]
public enum DatabaseType
{
    SqlServer,
    MySql,
    Oracle,
    PostgreSql
}

/// <summary>
/// 单个环境（数据库实例）的配置。
/// 对应 config.json 中某项目 environments 节点下的一个条目（环境名 → DatabaseConfig）。
/// </summary>
public sealed class DatabaseConfig
{
    /// <summary>环境显示名，仅用于 Admin UI 展示，不影响 MCP 调用参数。</summary>
    [JsonPropertyName("displayName")]
    public string? DisplayName { get; init; }

    /// <summary>是否生产环境。用于 Admin UI 风险提示。</summary>
    [JsonPropertyName("isProduction")]
    public bool IsProduction { get; init; }

    /// <summary>是否允许写操作（DML/DDL）。与 IsProduction 互斥；生产环境运行时强制 false。</summary>
    [JsonPropertyName("allowWrite")]
    public bool AllowWrite { get; init; }

    /// <summary>
    /// 禁止全模糊匹配（默认 false）。开启后该环境的 db_query 拒绝首字符为通配符的 LIKE，
    /// 以及 INSTR / CHARINDEX 等字符串定位函数与数字比较——这类写法无法使用索引、必然全表扫描。
    /// 仅性能保护，与安全校验无关；与 IsProduction / AllowWrite 无互斥。
    /// </summary>
    [JsonPropertyName("blockFuzzyMatch")]
    public bool BlockFuzzyMatch { get; init; }

    /// <summary>数据库类型</summary>
    [JsonPropertyName("type")]
    public DatabaseType Type { get; init; }

    /// <summary>ADO.NET 连接字符串</summary>
    [JsonPropertyName("connectionString")]
    public string ConnectionString { get; init; } = string.Empty;

    /// <summary>最大返回行数，默认 1000。运行时由 MCP Tool 的 limit 参数覆盖。</summary>
    [JsonPropertyName("maxRows")]
    public int MaxRows { get; init; } = 1000;

    /// <summary>命令执行超时（秒），默认 120（客户端 30s 已放弃后无需继续空耗数据库）。</summary>
    [JsonPropertyName("commandTimeout")]
    public int CommandTimeout { get; init; } = 120;

    /// <summary>
    /// 连接池上限。&lt;=0 表示未配置，回退到全局 defaultMaxPoolSize（内置默认 100）。
    /// 解析阶段拼接到各驱动的连接串（SQL Server: Max Pool Size；MySQL: Maximum Pool Size；Oracle: Max Pool Size）。
    /// </summary>
    [JsonPropertyName("maxPoolSize")]
    public int MaxPoolSize { get; init; }

    /// <summary>
    /// 建立连接的超时（秒）。&lt;=0 表示未配置，回退到全局 defaultConnectTimeoutSeconds（内置默认 60）。
    /// 解析阶段拼接到各驱动的连接串；同时作为 ExecuteQueryAsync.OpenAsync 的 CTS 兜底超时。
    /// </summary>
    [JsonPropertyName("connectTimeoutSeconds")]
    public int ConnectTimeoutSeconds { get; init; }

    /// <summary>
    /// 该环境最大并发查询数。&lt;=0 表示未配置，回退到全局 defaultMaxConcurrency（内置默认 10）。
    /// 由 QueryConcurrencyLimiter 在运行时强制。
    /// </summary>
    [JsonPropertyName("maxConcurrency")]
    public int MaxConcurrency { get; init; }

    /// <summary>
    /// 第三层：项目额外阻止关键字，叠加到全局与按类型默认之上。
    /// 仅可追加，不能缩减上层阻止集合。
    /// </summary>
    [JsonPropertyName("disabledKeywords")]
    public List<string> DisabledKeywords { get; init; } = new();
}

/// <summary>
/// 单个项目的配置：含默认环境与多环境数据库实例。
/// 对应 config.json 中 databases 节点下的一个条目（项目名 → ProjectConfig）。
/// </summary>
public sealed class ProjectConfig
{
    /// <summary>项目显示名，仅用于 Admin UI 展示，不影响 MCP 调用参数。</summary>
    [JsonPropertyName("displayName")]
    public string? DisplayName { get; init; }

    /// <summary>
    /// 默认环境名。db_query 未显式指定 environment 时使用。
    /// 为空时调用方必须显式指定 environment，否则返回 ENVIRONMENT_REQUIRED 错误。
    /// </summary>
    [JsonPropertyName("defaultEnvironment")]
    public string? DefaultEnvironment { get; init; }

    /// <summary>
    /// 该项目的数据库是否需要 VPN 才能访问。null（存量配置缺字段）视为 true。
    /// 仅影响连接失败提示文案的分流（提示检查 VPN / 网络），不影响任何执行行为。
    /// </summary>
    [JsonPropertyName("requiresVpn")]
    public bool? RequiresVpn { get; init; }

    /// <summary>环境名 → 该环境的数据库配置。环境名自由命名（如 dev/test/prod/xiqing-prod）。</summary>
    [JsonPropertyName("environments")]
    public Dictionary<string, DatabaseConfig> Environments { get; init; } = new();
}

/// <summary>
/// 配置文件根模型（对应 config.json 整体结构）。
/// 三层阻止关键字：全局通用 → 按类型 → 按项目。
/// <para>审计日志已改为本地 SQLite（audit.db）全局记录，不再由 config.json 配置；
/// 若旧文件残留 audit 节点，反序列化时会因没有对应属性而被静默忽略。</para>
/// </summary>
public sealed class DatabasesConfig
{
    /// <summary>第一层：全局通用阻止关键字。未配置时使用 <see cref="DefaultDisabledKeywords.BuiltInReadOnly"/>。</summary>
    [JsonPropertyName("defaultDisabledKeywords")]
    public List<string>? DefaultDisabledKeywords { get; init; }

    /// <summary>第一层写池：用于 AllowWrite=true 环境的全局阻止关键字。未配置时使用 BuiltInWrite。</summary>
    [JsonPropertyName("defaultWriteDisabledKeywords")]
    public List<string>? DefaultWriteDisabledKeywords { get; init; }

    /// <summary>第二层：按数据库类型追加的阻止关键字。未配置时为空。</summary>
    [JsonPropertyName("defaultDisabledKeywordsByType")]
    public Dictionary<DatabaseType, List<string>>? DefaultDisabledKeywordsByType { get; init; }

    /// <summary>每环境最大并发查询数的全局默认值。未配置时内置默认 10。</summary>
    [JsonPropertyName("defaultMaxConcurrency")]
    public int? DefaultMaxConcurrency { get; init; }

    /// <summary>超载排队最长等待秒数的全局默认值。未配置时内置默认 5。</summary>
    [JsonPropertyName("defaultMaxConcurrencyWaitSeconds")]
    public int? DefaultMaxConcurrencyWaitSeconds { get; init; }

    /// <summary>连接池上限的全局默认值。未配置时内置默认 100。</summary>
    [JsonPropertyName("defaultMaxPoolSize")]
    public int? DefaultMaxPoolSize { get; init; }

    /// <summary>建立连接超时秒数的全局默认值。未配置时内置默认 60。</summary>
    [JsonPropertyName("defaultConnectTimeoutSeconds")]
    public int? DefaultConnectTimeoutSeconds { get; init; }

    /// <summary>
    /// 只读语句执行的服务端硬超时上限（秒）。未配置/非法时内置默认 300。
    /// 读路径有效超时 = min(环境 commandTimeout, 本值)；写路径不受此限（用环境 commandTimeout）。
    /// </summary>
    [JsonPropertyName("maxQueryTimeoutSeconds")]
    public int? MaxQueryTimeoutSeconds { get; init; }

    /// <summary>
    /// 服务监听端口（Admin UI 与 MCP 共用同一端口）。null/未配置时启动用内置默认 61123。
    /// 改后需重启进程才生效（Kestrel 启动时绑定端口）。保存 projects/keywords/maintenance 时原样透传。
    /// </summary>
    [JsonPropertyName("port")]
    public int? Port { get; init; }

    /// <summary>
    /// 运维清理设置（审计日志/备份自动清理）。缺省时为 null，按内置默认（全部关闭）处理。
    /// 保存 projects/keywords 时由后端 ToConfig 原样透传，不会被全量替换丢失。
    /// </summary>
    [JsonPropertyName("maintenance")]
    public MaintenanceConfig? Maintenance { get; init; }

    /// <summary>项目名 → 项目配置（含多环境）。JSON 节点名为 databases。</summary>
    [JsonPropertyName("databases")]
    public Dictionary<string, ProjectConfig> Projects { get; init; } = new();
}
