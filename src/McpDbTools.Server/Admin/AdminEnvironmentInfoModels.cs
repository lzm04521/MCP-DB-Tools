using System.Text.Json.Serialization;

namespace McpDbTools.Server.Admin;

/// <summary>
/// 环境实际信息接口响应（GET /admin/api/environment-info）：当前配置里全部环境各一项。
/// 属性顺序即 JSON 输出顺序，页面只按属性名读取。
/// </summary>
public sealed class AdminEnvironmentInfoResponse
{
    [JsonPropertyName("items")]
    public List<AdminEnvironmentInfoItem> Items { get; init; } = new();
}

/// <summary>
/// 一个环境的实际信息。Pending（无记录或连接配置已变更）时 Facts 为空、CollectedAt / Error 为 null、Partial 为空，
/// 不带旧记录的任何字段。
/// </summary>
public sealed class AdminEnvironmentInfoItem
{
    /// <summary>项目名（配置中的规范键）。</summary>
    [JsonPropertyName("project")]
    public string Project { get; init; } = string.Empty;

    /// <summary>环境名（配置中的规范键）。</summary>
    [JsonPropertyName("environment")]
    public string Environment { get; init; } = string.Empty;

    /// <summary>采集状态：ok / partial / failed / pending，与 db_list json 档一致。</summary>
    [JsonPropertyName("status")]
    public string Status { get; init; } = string.Empty;

    /// <summary>该环境当前是否有采集在途（由别的触发点发起，本接口不发起采集）。</summary>
    [JsonPropertyName("inFlight")]
    public bool InFlight { get; init; }

    /// <summary>采集完成的本地时间（yyyy-MM-dd HH:mm）；没有可展示的记录时为 null。</summary>
    [JsonPropertyName("collectedAt")]
    public string? CollectedAt { get; init; }

    /// <summary>failed 时的原因类别（连接超时 / 连不上 / 无权限 / 采集超时 / 失败）。</summary>
    [JsonPropertyName("error")]
    public string? Error { get; init; }

    /// <summary>partial 时未取到的可选组，按执行顺序排列。</summary>
    [JsonPropertyName("partial")]
    public List<AdminEnvironmentInfoPartial> Partial { get; init; } = new();

    /// <summary>采集到的字段，顺序与 db_list 一致；表里没有的键排在最后。</summary>
    [JsonPropertyName("facts")]
    public List<AdminEnvironmentInfoFact> Facts { get; init; } = new();
}

/// <summary>一个采集字段：键、中文名、给人看的值。</summary>
public sealed class AdminEnvironmentInfoFact
{
    [JsonPropertyName("key")]
    public string Key { get; init; } = string.Empty;

    /// <summary>字段中文名；表里没有的键取键名原样。</summary>
    [JsonPropertyName("label")]
    public string Label { get; init; } = string.Empty;

    /// <summary>值的展示文案（如 y → 是）；不转的字段即原值，空串显示"（空）"。</summary>
    [JsonPropertyName("value")]
    public string Value { get; init; } = string.Empty;
}

/// <summary>未取到的可选组。</summary>
public sealed class AdminEnvironmentInfoPartial
{
    /// <summary>语句组名（如 role、grants）。</summary>
    [JsonPropertyName("group")]
    public string Group { get; init; } = string.Empty;

    /// <summary>语句组的中文名；未知组名原样。</summary>
    [JsonPropertyName("label")]
    public string Label { get; init; } = string.Empty;

    /// <summary>未取到的原因类别。</summary>
    [JsonPropertyName("reason")]
    public string Reason { get; init; } = string.Empty;
}
