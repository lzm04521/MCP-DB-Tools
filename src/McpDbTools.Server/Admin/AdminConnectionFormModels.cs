using System.Text.Json.Serialization;
using McpDbTools.Server.Configuration;

namespace McpDbTools.Server.Admin;

/// <summary>连接字符串表单：拆开请求。connectionString 可为空串或 null（返回空白表单）。</summary>
public sealed class ConnectionFormParseRequest
{
    [JsonPropertyName("databaseType")]
    public DatabaseType DatabaseType { get; init; }

    [JsonPropertyName("connectionString")]
    public string? ConnectionString { get; init; }
}

/// <summary>
/// 连接字符串表单：拼回请求。values 按字段 key 给值（缺的 key 当空），
/// others 为表单没有覆盖的其余参数，按列表顺序写入。
/// </summary>
public sealed class ConnectionFormBuildRequest
{
    [JsonPropertyName("databaseType")]
    public DatabaseType DatabaseType { get; init; }

    [JsonPropertyName("values")]
    public Dictionary<string, string?>? Values { get; init; }

    [JsonPropertyName("others")]
    public List<ConnectionFormOther>? Others { get; init; }
}

/// <summary>表单没有覆盖的连接串参数（关键字 + 值）。</summary>
public sealed class ConnectionFormOther
{
    [JsonPropertyName("key")]
    public string Key { get; init; } = string.Empty;

    [JsonPropertyName("value")]
    public string Value { get; init; } = string.Empty;
}

/// <summary>表单字段定义：前端按 key / control / options 通用渲染，不写死任何数据库类型知识。</summary>
public sealed class ConnectionFormField
{
    [JsonPropertyName("key")]
    public string Key { get; init; } = string.Empty;

    [JsonPropertyName("label")]
    public string Label { get; init; } = string.Empty;

    /// <summary>控件类型：text / password / number / select。</summary>
    [JsonPropertyName("control")]
    public string Control { get; init; } = string.Empty;

    [JsonPropertyName("placeholder")]
    public string Placeholder { get; init; } = string.Empty;

    /// <summary>字段下方的补充说明，可为空。</summary>
    [JsonPropertyName("hint")]
    public string Hint { get; init; } = string.Empty;

    /// <summary>下拉选项，仅 select 有；其他控件为 null。</summary>
    [JsonPropertyName("options")]
    public List<ConnectionFormOption>? Options { get; init; }
}

/// <summary>下拉字段的一个选项。value 是写入连接串的取值，空串表示不写该关键字。</summary>
public sealed class ConnectionFormOption
{
    [JsonPropertyName("value")]
    public string Value { get; init; } = string.Empty;

    [JsonPropertyName("label")]
    public string Label { get; init; } = string.Empty;
}

/// <summary>
/// 拆开结果。解析成功与失败都返回：失败时 fields 照常下发、values 全为空串，
/// parseError 为驱动给出的原始消息；成功时 parseError 为 null。
/// </summary>
public sealed class ConnectionFormParseResponse
{
    [JsonPropertyName("databaseType")]
    public DatabaseType DatabaseType { get; init; }

    /// <summary>按类型的字段定义，顺序即渲染顺序。</summary>
    [JsonPropertyName("fields")]
    public List<ConnectionFormField> Fields { get; init; } = new();

    /// <summary>每个字段一个字符串；fields 里出现的 key 都有，没有值时为空串。</summary>
    [JsonPropertyName("values")]
    public Dictionary<string, string?> Values { get; init; } = new();

    /// <summary>原串里显式写出、但不属于表单字段的关键字（构造器的规范写法 + 值）。</summary>
    [JsonPropertyName("others")]
    public List<ConnectionFormOther> Others { get; init; } = new();

    [JsonPropertyName("parseError")]
    public string? ParseError { get; init; }
}

/// <summary>拼回结果：构造器的规范输出。</summary>
public sealed class ConnectionFormBuildResponse
{
    [JsonPropertyName("connectionString")]
    public string ConnectionString { get; init; } = string.Empty;
}
