using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace McpDbTools.Server.Database;

/// <summary>
/// env-info.json 的读写。文件是可再生的缓存：
/// 读取失败按空记录处理，写入失败只记 Error 日志、不抛出，不影响调用方主流程。
/// </summary>
public sealed class EnvironmentInfoStore
{
    /// <summary>当前支持的文件结构版本；更高版本的文件按空记录处理（前向兼容）。</summary>
    private const int SupportedVersion = 1;

    /// <summary>记录文件的序列化选项：小驼峰、缩进、中文不转义。AdminConfigService 靠配置模型上的 JsonPropertyName 得到小驼峰，没有命名策略，这里显式指定。</summary>
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly string _filePath;
    private readonly ILogger<EnvironmentInfoStore> _logger;

    /// <summary>指定记录文件路径与日志器；生产传入数据目录下的 env-info.json。</summary>
    public EnvironmentInfoStore(string filePath, ILogger<EnvironmentInfoStore> logger)
    {
        _filePath = filePath;
        _logger = logger;
    }

    /// <summary>文件不存在、解析失败或 Version 大于 1 → 空字典；解析失败记 Error 日志，不抛出（日志器自己抛出时同样不抛出）。</summary>
    public Dictionary<EnvKey, EnvironmentInfoRecord> Load()
    {
        if (!File.Exists(_filePath))
        {
            return new Dictionary<EnvKey, EnvironmentInfoRecord>();
        }

        try
        {
            string json = File.ReadAllText(_filePath);
            EnvironmentInfoFile? file = JsonSerializer.Deserialize<EnvironmentInfoFile>(json, JsonOptions);
            if (file is null || file.Version > SupportedVersion)
            {
                return new Dictionary<EnvKey, EnvironmentInfoRecord>();
            }

            var records = new Dictionary<EnvKey, EnvironmentInfoRecord>();
            foreach (EnvironmentInfoRecord? record in file.Items ?? new List<EnvironmentInfoRecord>())
            {
                // 手工编辑或旧版本可能缺键/缺集合：无法构成键的跳过，空集合归一成空，下游可直接遍历
                if (record is null || record.Project is null || record.Environment is null)
                {
                    continue;
                }
                record.Facts ??= new Dictionary<string, string>(StringComparer.Ordinal);
                record.Partial ??= new List<string>();
                // 同键记录后者覆盖前者
                records[new EnvKey(record.Project, record.Environment)] = record;
            }
            return records;
        }
        catch (Exception ex)
        {
            // 记录文件是可再生的缓存，解析失败不能阻止启动：记日志也不得抛出（日志器失效时无处可报）
            _logger.LogSafely(LogLevel.Error, ex, "读取环境信息记录文件失败，按空记录处理：{FilePath}", _filePath);
            return new Dictionary<EnvKey, EnvironmentInfoRecord>();
        }
    }

    /// <summary>整文件重写：写临时文件再替换。失败只记 Error 日志并清理临时文件，不抛出（日志器自己抛出时同样不抛出）。</summary>
    public void Save(IReadOnlyCollection<EnvironmentInfoRecord> records)
    {
        // 临时文件与目标同目录，保证替换在同一卷内完成；替换前排序，使相同输入产出相同文件内容
        string tempPath = _filePath + ".tmp";
        try
        {
            var file = new EnvironmentInfoFile
            {
                Items = records
                    .OrderBy(r => r.Project, StringComparer.Ordinal)
                    .ThenBy(r => r.Environment, StringComparer.Ordinal)
                    .ToList()
            };
            string json = JsonSerializer.Serialize(file, JsonOptions);
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, _filePath, overwrite: true);
        }
        catch (Exception ex)
        {
            // 先清理再记日志，且记日志不得抛出：日志器会随日志文件被占用、磁盘满、无写权限而失败，
            // 不能让它跳过临时文件的清理，也不能让它带破 Save"不抛出"的约定
            TryDeleteTemp(tempPath);
            _logger.LogSafely(LogLevel.Error, ex, "写入环境信息记录文件失败，本次记录仅保留在内存：{FilePath}", _filePath);
        }
    }

    /// <summary>清理临时文件；清理本身失败也只记日志，不覆盖原始写入失败的上报。</summary>
    private void TryDeleteTemp(string tempPath)
    {
        try
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
        catch (Exception ex)
        {
            _logger.LogSafely(LogLevel.Warning, ex, "清理环境信息记录临时文件失败：{TempPath}", tempPath);
        }
    }
}
