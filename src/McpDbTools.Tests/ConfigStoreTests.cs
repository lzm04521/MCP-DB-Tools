using McpDbTools.Server.Configuration;
using Microsoft.Extensions.Options;

namespace McpDbTools.Tests;

/// <summary>
/// ConfigStore 加载与热重载的测试：内容非法时启动即报错并带文件路径；
/// 热重载遇到非法内容保留上一次的快照、不触发 Reloaded。全部使用临时目录。
/// </summary>
public sealed class ConfigStoreTests : IDisposable
{
    private const string OneProjectJson = """{"databases":{"myproj":{"environments":{"prod":{"type":"sqlserver","connectionString":"cs"}}}}}""";
    private const string TwoProjectsJson = """{"databases":{"myproj":{"environments":{"prod":{"type":"sqlserver","connectionString":"cs"}}},"other":{"environments":{"prod":{"type":"mysql","connectionString":"cs"}}}}}""";

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "mcpdbstore-" + Guid.NewGuid().ToString("N"));
    private readonly CapturingLogger<ConfigStore> _logger = new();
    private string ConfigPath => Path.Combine(_tempDir, "config.json");

    public ConfigStoreTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    private ConfigStore OpenStore()
        => new(_logger, Options.Create(new ConfigStoreOptions { ConfigPath = ConfigPath }));

    /// <summary>写入配置并构造，相当于带这份配置启动。</summary>
    private ConfigStore CreateStore(string json)
    {
        File.WriteAllText(ConfigPath, json);
        return OpenStore();
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* 测试清理 */ }
    }

    // ───────── 启动：内容非法 ─────────

    [Fact]
    public void Constructor_ProjectValueNull_ThrowsWithConfigPathAndNode()
    {
        File.WriteAllText(ConfigPath, """{"databases":{"myproj":null}}""");

        InvalidDataException ex = Assert.Throws<InvalidDataException>(() => OpenStore());

        Assert.Contains(ConfigPath, ex.Message);
        Assert.Contains("databases →「myproj」的值不能为空（应为对象）", ex.Message);
    }

    [Fact]
    public void Constructor_MalformedJson_ThrowsWithConfigPath()
    {
        File.WriteAllText(ConfigPath, "{ not json");

        InvalidDataException ex = Assert.Throws<InvalidDataException>(() => OpenStore());

        Assert.Contains(ConfigPath, ex.Message);
        Assert.Contains("配置文件解析失败", ex.Message);
    }

    // ───────── 热重载：失败保留旧配置 ─────────

    [Fact]
    public async Task Reload_InvalidContent_KeepsPreviousSnapshot_DoesNotRaiseReloaded()
    {
        using ConfigStore store = CreateStore(OneProjectJson);
        int reloaded = 0;
        store.Reloaded += () => reloaded++;

        File.WriteAllText(ConfigPath, """{"databases":{"myproj":null}}""");
        await TestSupport.UntilAsync(() => _logger.Count("配置热重载失败") == 1, "热重载失败已上报");

        Assert.Single(store.Current.Projects);
        Assert.Equal(0, reloaded);
    }

    [Fact]
    public async Task Reload_MalformedJson_KeepsPreviousSnapshot_DoesNotRaiseReloaded()
    {
        using ConfigStore store = CreateStore(OneProjectJson);
        int reloaded = 0;
        store.Reloaded += () => reloaded++;

        File.WriteAllText(ConfigPath, "{ not json");
        await TestSupport.UntilAsync(() => _logger.Count("配置热重载失败") == 1, "热重载失败已上报");

        Assert.Single(store.Current.Projects);
        Assert.Equal(0, reloaded);
    }

    // ───────── 热重载：文件不在 ─────────

    [Fact]
    public async Task Reload_FileGoneAfterChange_KeepsCurrentSnapshot_DoesNotRaiseReloaded()
    {
        using ConfigStore store = CreateStore(OneProjectJson);
        int reloaded = 0;
        store.Reloaded += () => reloaded++;

        // 变更事件之后的去抖窗口内文件被移走：重载执行时文件已不在
        File.WriteAllText(ConfigPath, OneProjectJson);
        File.Delete(ConfigPath);
        await TestSupport.UntilAsync(() => _logger.Count("保持当前配置继续运行") == 1, "重载看到文件不在");

        Assert.Single(store.Current.Projects);
        Assert.Equal(0, reloaded);
    }

    [Fact]
    public async Task Reload_FileBackAfterGone_RaisesReloadedWithNewContent()
    {
        using ConfigStore store = CreateStore(OneProjectJson);
        int reloaded = 0;
        store.Reloaded += () => reloaded++;

        File.WriteAllText(ConfigPath, OneProjectJson);
        File.Delete(ConfigPath);
        await TestSupport.UntilAsync(() => _logger.Count("保持当前配置继续运行") == 1, "重载看到文件不在");

        File.WriteAllText(ConfigPath, TwoProjectsJson);
        await TestSupport.UntilAsync(() => reloaded == 1, "文件恢复后重载");

        Assert.Equal("myproj, other", string.Join(", ", store.Current.Projects.Keys.OrderBy(k => k, StringComparer.Ordinal)));
    }
}
