using McpDbTools.Server.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace McpDbTools.Tests;

/// <summary>
/// ConfigStore 热重载事件测试。
/// 覆盖：文件变更触发 Reloaded 时快照已替换；订阅方抛异常被捕获且重载仍然成功。
/// </summary>
public class ConfigStoreReloadedEventTests : IDisposable
{
    private readonly string _tempDir;
    private readonly CapturingLogger<ConfigStore> _logger = new();

    public ConfigStoreReloadedEventTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "mcpdbstore-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    /// <summary>创建 ConfigStore，config.json 初始只含空 databases，便于后续写文件触发热重载。</summary>
    private ConfigStore CreateStore(out string configPath)
    {
        configPath = Path.Combine(_tempDir, "config.json");
        File.WriteAllText(configPath, """{"databases":{}}""");

        var options = Options.Create(new ConfigStoreOptions { ConfigPath = configPath });
        return new ConfigStore(_logger, options);
    }

    private const string OneProjectJson =
        """{"databases":{"p":{"environments":{"e":{"type":"sqlserver","connectionString":"cs"}}}}}""";

    [Fact]
    public async Task Reload_AfterFileChange_RaisesReloaded()
    {
        ConfigStore store = CreateStore(out string configPath);
        using (store)
        {
            var fired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            // 在事件处理器内同步捕获快照：若 Reloaded 在 _current = fresh 之前触发，这里会读到旧快照（0 个项目）
            int observedProjects = -1;
            store.Reloaded += () =>
            {
                observedProjects = store.Current.Projects.Count;
                fired.TrySetResult();
            };

            // FileSystemWatcher → 500ms 去抖 → Reload
            File.WriteAllText(configPath, OneProjectJson);
            await fired.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // 事件触发时快照已替换
            Assert.Equal(1, observedProjects);
            Assert.Single(store.Current.Projects);
        }
    }

    [Fact]
    public async Task Reload_SubscriberThrows_IsCaughtAndReloadStillSucceeds()
    {
        ConfigStore store = CreateStore(out string configPath);
        using (store)
        {
            bool subscriberRan = false;
            store.Reloaded += () =>
            {
                subscriberRan = true;
                throw new InvalidOperationException("订阅方故意抛异常");
            };

            File.WriteAllText(configPath, OneProjectJson);

            // 订阅方异常若未捕获会让定时器线程崩溃；轮询等待快照替换，避免依赖回调时序
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 10000 && store.Current.Projects.Count == 0)
            {
                await Task.Delay(50);
            }

            Assert.True(subscriberRan, "订阅方没有被调用");
            Assert.Single(store.Current.Projects);
            // 异常被捕获并上报（重载本身不表现为失败）
            Assert.Contains(_logger.Entries, e =>
                e.Level == LogLevel.Error && e.Message.Contains("配置重载事件处理异常", StringComparison.Ordinal));
        }
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* 测试清理 */ }
    }
}
