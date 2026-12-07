using System.Text.Json.Serialization;

namespace McpDbTools.Server.Database;

/// <summary>环境实际信息记录的状态（对应 env-info.json 中的 status 字符串）。</summary>
public enum EnvironmentInfoStatus
{
    /// <summary>无记录或记录已失效（连接串变更）：展示"采集中"。</summary>
    Pending,

    /// <summary>采集完成，字段完整。</summary>
    Ok,

    /// <summary>必需组成功，部分可选组未取到。</summary>
    Partial,

    /// <summary>采集失败（含必需组失败）。</summary>
    Failed
}

/// <summary>记录键：(项目名, 环境名)，取自配置里的规范键，而不是调用方传入的大小写。</summary>
public readonly record struct EnvKey(string Project, string Environment);

/// <summary>探测语句组。SqlVariants 依次尝试，第一个成功即止。</summary>
public sealed record ProbeGroup(string Name, bool Required, IReadOnlyList<string> SqlVariants);

/// <summary>env-info.json 根对象。</summary>
public sealed class EnvironmentInfoFile
{
    /// <summary>文件结构版本，当前为 1。</summary>
    [JsonPropertyName("version")]
    public int Version { get; set; } = 1;

    /// <summary>全部环境的采集记录。</summary>
    [JsonPropertyName("items")]
    public List<EnvironmentInfoRecord> Items { get; set; } = new();
}

/// <summary>单个环境的一条采集记录。</summary>
public sealed class EnvironmentInfoRecord
{
    /// <summary>项目名（配置中的规范键）。</summary>
    [JsonPropertyName("project")]
    public string Project { get; set; } = "";

    /// <summary>环境名（配置中的规范键）。</summary>
    [JsonPropertyName("environment")]
    public string Environment { get; set; } = "";

    /// <summary>采集时的连接配置指纹（只存哈希，不存连接串）。</summary>
    [JsonPropertyName("fingerprint")]
    public string Fingerprint { get; set; } = "";

    /// <summary>采集完成时间（本地时间带偏移）。</summary>
    [JsonPropertyName("collectedAt")]
    public DateTimeOffset CollectedAt { get; set; }

    /// <summary>采集状态："ok" | "partial" | "failed"。</summary>
    [JsonPropertyName("status")]
    public string Status { get; set; } = "";

    /// <summary>failed 时的原因类别（设计文档 5.3）。</summary>
    [JsonPropertyName("error")]
    public string? Error { get; set; }

    /// <summary>未取到的可选组："组名:原因类别"（按执行顺序）。</summary>
    [JsonPropertyName("partial")]
    public List<string> Partial { get; set; } = new();

    /// <summary>采集到的字段（键 → 值）；取不到的字段整体省略。</summary>
    [JsonPropertyName("facts")]
    public Dictionary<string, string> Facts { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>db_list 渲染用的视图：状态、字段、采集时间与失败信息。</summary>
public sealed record EnvironmentInfoView(
    EnvironmentInfoStatus Status,
    IReadOnlyDictionary<string, string> Facts,
    DateTimeOffset? CollectedAt,
    string? Error,
    IReadOnlyList<string> Partial);

/// <summary>新鲜度判定的结论：展示什么、是否触发后台采集。</summary>
public sealed record EnvironmentInfoDecision(EnvironmentInfoView View, bool ShouldRefresh);
