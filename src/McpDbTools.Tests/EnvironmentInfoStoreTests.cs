using System.Text.Json;
using McpDbTools.Server.Database;
using Microsoft.Extensions.Logging;

namespace McpDbTools.Tests;

/// <summary>
/// env-info.json 读写的测试：读失败按空记录处理，写失败只记 Error 日志、不抛出。
/// 全部使用临时目录，不触碰真实数据目录。
/// </summary>
public class EnvironmentInfoStoreTests : IDisposable
{
    private readonly string _tempDir;
    private readonly CapturingLogger<EnvironmentInfoStore> _logger = new();

    public EnvironmentInfoStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "mcpdbtest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    private string FilePath => Path.Combine(_tempDir, "env-info.json");

    private EnvironmentInfoStore CreateStore() => new(FilePath, _logger);

    private static EnvironmentInfoRecord MakeRecord(string project = "myproj", string environment = "Prod")
        => new()
        {
            Project = project,
            Environment = environment,
            Fingerprint = "0123456789abcdef",
            CollectedAt = new DateTimeOffset(2026, 12, 7, 14, 30, 0, TimeSpan.FromHours(8)),
            Status = "partial",
            Error = "QUERY_CONNECT_TIMEOUT",
            Partial = new List<string> { "版本:QUERY_TIMEOUT" },
            Facts = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["dbVersion"] = "13.0.1601.5",
                ["字符集"] = "utf8mb4"
            }
        };

    [Fact]
    public void Load_MissingFile_ReturnsEmpty()
    {
        Assert.False(File.Exists(FilePath));

        var loaded = CreateStore().Load();

        Assert.Empty(loaded);
    }

    [Fact]
    public void Save_ThenLoad_RoundTrips()
    {
        var record = MakeRecord();

        CreateStore().Save(new[] { record });
        var loaded = CreateStore().Load();

        KeyValuePair<EnvKey, EnvironmentInfoRecord> pair = Assert.Single(loaded);
        Assert.Equal(new EnvKey("myproj", "Prod"), pair.Key);
        Assert.Equal(record.Project, pair.Value.Project);
        Assert.Equal(record.Environment, pair.Value.Environment);
        Assert.Equal(record.Fingerprint, pair.Value.Fingerprint);
        Assert.Equal(record.CollectedAt, pair.Value.CollectedAt);
        // DateTimeOffset 相等只比较瞬时；这里单独验证 +08:00 偏移被原样保留
        Assert.Equal(TimeSpan.FromHours(8), pair.Value.CollectedAt.Offset);
        Assert.Equal(record.Status, pair.Value.Status);
        Assert.Equal(record.Error, pair.Value.Error);
        Assert.Equal(record.Partial, pair.Value.Partial);
        Assert.Equal("13.0.1601.5", pair.Value.Facts["dbVersion"]);
        Assert.Equal("utf8mb4", pair.Value.Facts["字符集"]);
        // 中文不转义（UnsafeRelaxedJsonEscaping）且缩进输出，便于人工查看
        string raw = File.ReadAllText(FilePath);
        Assert.Contains("字符集", raw);
        Assert.Contains('\n', raw);
    }

    [Fact]
    public void Load_CorruptedFile_ReturnsEmpty()
    {
        File.WriteAllText(FilePath, "{ not json");

        var loaded = CreateStore().Load();

        Assert.Empty(loaded);
        Assert.Contains(_logger.Entries, e => e.Level == LogLevel.Error && e.Exception is not null);
    }

    [Fact]
    public void Load_CorruptedFileAndLogUnwritable_ReturnsEmptyAndDoesNotThrow()
    {
        // 日志写不进去：用真实的、日志目录已被删掉的文件日志器
        var store = new EnvironmentInfoStore(FilePath, TestSupport.CreateDegradedFileLogger<EnvironmentInfoStore>(Path.Combine(_tempDir, "logs")));
        File.WriteAllText(FilePath, "{ not json");

        // Load 的约定是不抛出：记录文件是可再生的缓存，解析失败又报不出去时也要按空记录返回，不能阻止启动
        Exception? exception = Record.Exception(() => store.Load());
        Assert.Null(exception);
        Assert.Empty(store.Load());
    }

    [Fact]
    public void Load_NewerVersion_ReturnsEmpty()
    {
        File.WriteAllText(FilePath, """
            {
              "version": 2,
              "items": [
                {
                  "project": "myproj",
                  "environment": "Prod",
                  "fingerprint": "0123456789abcdef",
                  "collectedAt": "2026-12-07T14:30:00+08:00",
                  "status": "ok",
                  "facts": { "dbVersion": "13.0.1601.5" }
                }
              ]
            }
            """);

        var loaded = CreateStore().Load();

        Assert.Empty(loaded);
        // 更高版本属前向兼容场景，不是解析失败，不记 Error
        Assert.DoesNotContain(_logger.Entries, e => e.Level == LogLevel.Error);
    }

    [Fact]
    public void Load_DuplicateKey_LastRecordWins()
    {
        File.WriteAllText(FilePath, """
            {
              "version": 1,
              "items": [
                { "project": "myproj", "environment": "Prod", "status": "failed" },
                { "project": "myproj", "environment": "Prod", "status": "ok" }
              ]
            }
            """);

        var loaded = CreateStore().Load();

        KeyValuePair<EnvKey, EnvironmentInfoRecord> pair = Assert.Single(loaded);
        Assert.Equal("ok", pair.Value.Status);
    }

    [Fact]
    public void Load_EntriesWithoutKey_Skipped_NullCollectionsNormalized()
    {
        // 手工编辑/旧版本可能写出 null 键与 null 集合：前者无法构成键应跳过，后者归一成空集合
        File.WriteAllText(FilePath, """
            {
              "version": 1,
              "items": [
                { "project": null, "environment": "Prod", "status": "ok" },
                { "project": "myproj", "environment": null, "status": "ok" },
                { "project": "ERP", "environment": "Test", "status": "ok", "facts": null, "partial": null }
              ]
            }
            """);

        var loaded = CreateStore().Load();

        KeyValuePair<EnvKey, EnvironmentInfoRecord> pair = Assert.Single(loaded);
        Assert.Equal(new EnvKey("ERP", "Test"), pair.Key);
        Assert.Empty(pair.Value.Facts);
        Assert.Empty(pair.Value.Partial);
    }

    [Fact]
    public void Save_SortsByProjectThenEnvironment()
    {
        var store = CreateStore();

        store.Save(new[]
        {
            MakeRecord("ERP", "Test"),
            MakeRecord("ERP", "Dev"),
            MakeRecord("Alpha", "Prod")
        });

        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(FilePath));
        List<JsonElement> items = doc.RootElement.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(
            new[] { "Alpha", "ERP", "ERP" },
            items.Select(e => e.GetProperty("project").GetString()!).ToArray());
        Assert.Equal(
            new[] { "Prod", "Dev", "Test" },
            items.Select(e => e.GetProperty("environment").GetString()!).ToArray());
    }

    [Fact]
    public void Save_OverwritesPreviousContent()
    {
        var store = CreateStore();

        store.Save(new[] { MakeRecord("myproj", "Prod") });
        store.Save(new[] { MakeRecord("ERP", "Test") });

        var loaded = store.Load();

        KeyValuePair<EnvKey, EnvironmentInfoRecord> pair = Assert.Single(loaded);
        Assert.Equal(new EnvKey("ERP", "Test"), pair.Key);
    }

    [Fact]
    public void Save_TargetLocked_LogsErrorAndDoesNotThrow()
    {
        var store = CreateStore();
        File.WriteAllText(FilePath, "{}");
        using (new FileStream(FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            // 目标文件被独占占用：Save 必须吞掉异常
            Exception? exception = Record.Exception(() => store.Save(new[] { MakeRecord() }));
            Assert.Null(exception);
        }

        Assert.Contains(_logger.Entries, e => e.Level == LogLevel.Error && e.Exception is not null);
        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));
        Assert.Equal("{}", File.ReadAllText(FilePath)); // 替换失败，原文件保持原样
    }

    [Fact]
    public void Save_TargetLockedAndLogUnwritable_CleansTempAndDoesNotThrow()
    {
        // 日志写不进去：用真实的、日志目录已被删掉的文件日志器
        var store = new EnvironmentInfoStore(FilePath, TestSupport.CreateDegradedFileLogger<EnvironmentInfoStore>(Path.Combine(_tempDir, "logs")));
        File.WriteAllText(FilePath, "{}");
        using (new FileStream(FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            // Save 的约定是不抛出：日志写不进去也不能带出去
            Exception? exception = Record.Exception(() => store.Save(new[] { MakeRecord() }));
            Assert.Null(exception);
        }

        // 日志报不出去，临时文件照样被清理，原文件保持原样
        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));
        Assert.Equal("{}", File.ReadAllText(FilePath));
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* 测试清理，忽略 */ }
    }
}
