using System.Text.Json.Serialization;

namespace McpDbTools.Server.Admin;

/// <summary>测试连接请求：用入参的连接字符串即时测试，不落盘。</summary>
public sealed class TestConnectionRequest
{
    [JsonPropertyName("databaseType")]
    public string DatabaseType { get; init; } = "sqlserver";

    [JsonPropertyName("connectionString")]
    public string ConnectionString { get; init; } = string.Empty;

    /// <summary>连接超时秒数，默认 5。非法值由后端归一化。</summary>
    [JsonPropertyName("timeoutSeconds")]
    public int TimeoutSeconds { get; init; } = 5;
}

/// <summary>测试连接结果。</summary>
public sealed class TestConnectionResult
{
    [JsonPropertyName("success")]
    public bool Success { get; init; }

    [JsonPropertyName("elapsedMs")]
    public long ElapsedMs { get; init; }

    [JsonPropertyName("error")]
    public string? Error { get; init; }
}

/// <summary>重置连接池请求：只对已保存的环境生效，按已保存的项目名、环境名定位。</summary>
public sealed class ResetPoolRequest
{
    [JsonPropertyName("project")]
    public string Project { get; init; } = string.Empty;

    [JsonPropertyName("environment")]
    public string Environment { get; init; } = string.Empty;
}

/// <summary>
/// 重置连接池结果。驱动不报告「实际清掉了多少连接」（ODP.NET 对从未建立的池也不报错），
/// 所以成功只表示重置已执行、没有出错，不代表一定有连接被关闭。
/// </summary>
public sealed class ResetPoolResult
{
    [JsonPropertyName("success")]
    public bool Success { get; init; }

    [JsonPropertyName("error")]
    public string? Error { get; init; }
}

/// <summary>单个备份文件信息（列表项）。</summary>
public sealed class BackupItem
{
    [JsonPropertyName("name")]
    public string Name { get; init; } = string.Empty;

    /// <summary>生成时间（UTC ISO 8601，取文件最后写入时间）。</summary>
    [JsonPropertyName("time")]
    public string Time { get; init; } = string.Empty;

    /// <summary>文件大小（字节）。</summary>
    [JsonPropertyName("sizeBytes")]
    public long SizeBytes { get; init; }
}

/// <summary>备份列表响应。</summary>
public sealed class BackupListResponse
{
    [JsonPropertyName("items")]
    public List<BackupItem> Items { get; init; } = new();

    [JsonPropertyName("directory")]
    public string Directory { get; init; } = string.Empty;
}

/// <summary>恢复备份请求。</summary>
public sealed class RestoreBackupRequest
{
    [JsonPropertyName("name")]
    public string Name { get; init; } = string.Empty;
}

/// <summary>恢复备份结果。</summary>
public sealed class RestoreResult
{
    [JsonPropertyName("success")]
    public bool Success { get; init; }

    [JsonPropertyName("error")]
    public string? Error { get; init; }

    /// <summary>恢复的备份文件名。</summary>
    [JsonPropertyName("restoredName")]
    public string? RestoredName { get; init; }

    /// <summary>恢复前自动产生的当前配置快照名（可用于撤销）。</summary>
    [JsonPropertyName("snapshotName")]
    public string? SnapshotName { get; init; }
}

/// <summary>删除备份结果。</summary>
public sealed class DeleteBackupResult
{
    [JsonPropertyName("success")]
    public bool Success { get; init; }

    [JsonPropertyName("error")]
    public string? Error { get; init; }

    [JsonPropertyName("name")]
    public string? Name { get; init; }
}
