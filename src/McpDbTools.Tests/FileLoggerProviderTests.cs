using McpDbTools.Server.Logging;
using Microsoft.Extensions.Logging;

namespace McpDbTools.Tests;

/// <summary>
/// 文件日志写入保护的测试：写入失败不抛、瞬时失败重试、持续失败降级、恢复后补缺口行，
/// 以及正常写入的格式不回归。全部使用临时目录，不触碰真实数据目录。
/// </summary>
public sealed class FileLoggerProviderTests : IDisposable
{
    private const string Category = "Test.Category";

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "mcpdbfilelog-" + Guid.NewGuid().ToString("N"));
    private string LogDir => Path.Combine(_tempDir, "logs");
    private string LogPath => Path.Combine(LogDir, $"app-{DateTime.Today:yyyyMMdd}.txt");

    /// <summary>不重试的写入器：等待函数换成空实现，用例不因重试而变慢。</summary>
    private static LogFileWriter NoRetryWriter() => new(0, TimeSpan.Zero, static _ => { });

    private FileLogger CreateLogger(LogFileWriter writer) => new(Category, LogDir, writer);

    private static void WriteOne(ILogger logger, string message) => logger.LogInformation(message);

    /// <summary>用同名文件占住日志目录：写入器也建不出目录，用来制造持续的写入失败。</summary>
    private void OccupyLogDirWithFile()
    {
        Directory.CreateDirectory(_tempDir);
        File.WriteAllText(LogDir, "占住日志目录路径的同名文件");
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* 测试清理 */ }
    }

    // ───────── 写入失败不抛 ─────────

    [Fact]
    public void Log_DirectoryCannotBeCreated_DoesNotThrowAndEntersDegraded()
    {
        OccupyLogDirWithFile();
        LogFileWriter writer = NoRetryWriter();
        FileLogger logger = CreateLogger(writer);

        // 日志目录建不出来（路径被同名文件占住，写入器也建不回）：写入失败，Log 不得外抛
        Exception? exception = Record.Exception(() => WriteOne(logger, "m1"));

        Assert.Null(exception);
        Assert.True(writer.IsDegraded);
        Assert.False(File.Exists(LogPath));
    }

    [Fact]
    public void Log_FormatterThrows_CountsAsDroppedAndDoesNotPropagate()
    {
        LogFileWriter writer = NoRetryWriter();
        FileLogger logger = CreateLogger(writer);

        Exception? exception = Record.Exception(() => logger.Log<object?>(
            LogLevel.Information, 0, null, null, static (_, _) => throw new InvalidOperationException("格式化失败")));

        Assert.Null(exception);
        Assert.True(writer.IsDegraded);

        Directory.CreateDirectory(LogDir);
        WriteOne(logger, "m2");
        Assert.Contains("此前有 1 条日志未能写入", File.ReadAllLines(LogPath)[0]);
    }

    [Fact]
    public void Constructor_LogDirOccupiedByFile_DoesNotThrow()
    {
        Directory.CreateDirectory(_tempDir);
        File.WriteAllText(LogDir, "占住日志目录路径的同名文件");

        Exception? exception = Record.Exception(() => _ = new FileLoggerProvider(LogDir));

        Assert.Null(exception);
        var provider = new FileLoggerProvider(LogDir);
        // 尚未尝试写入：不算降级
        Assert.False(provider.IsDegraded);

        provider.CreateLogger(Category).LogInformation("m1");

        Assert.True(provider.IsDegraded);
    }

    // ───────── 重试与降级 ─────────

    [Fact]
    public void Append_TransientLock_IsRetriedAndNoGapLine()
    {
        Directory.CreateDirectory(LogDir);
        // 独占日志文件；第一次写入撞上占用，等待函数里释放句柄，重试时文件已可用（不依赖时序）
        using var hold = new FileStream(LogPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        int waits = 0;
        LogFileWriter writer = new(2, TimeSpan.Zero, _ => { waits++; hold.Dispose(); });
        FileLogger logger = CreateLogger(writer);

        WriteOne(logger, "m1");

        Assert.Equal(1, waits);
        Assert.False(writer.IsDegraded);
        string[] lines = File.ReadAllLines(LogPath);
        Assert.Single(lines);
        Assert.Contains("m1", lines[0]);
    }

    [Fact]
    public void Append_PersistentFailure_RetriesOnlyOnFirstEntry()
    {
        Directory.CreateDirectory(LogDir);
        int waits = 0;
        LogFileWriter writer = new(2, TimeSpan.Zero, _ => Interlocked.Increment(ref waits));
        FileLogger logger = CreateLogger(writer);

        using (var hold = new FileStream(LogPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
        {
            WriteOne(logger, "m1");
            WriteOne(logger, "m2");
            WriteOne(logger, "m3");
        }

        // 只有故障开始的第一条做了 2 次重试等待；降级后每条只试一次、不等待
        Assert.Equal(2, waits);
        Assert.True(writer.IsDegraded);
    }

    // ───────── 恢复与缺口行 ─────────

    [Fact]
    public void Append_AfterRecovery_WritesGapLineBeforeNextEntry()
    {
        OccupyLogDirWithFile();
        LogFileWriter writer = NoRetryWriter();
        FileLogger logger = CreateLogger(writer);
        WriteOne(logger, "m1");
        WriteOne(logger, "m2");

        File.Delete(LogDir); // 障碍清除：目录由写入器建回
        WriteOne(logger, "m3");

        // 丢弃的两条不补写：文件里只有缺口行和恢复后的第一条
        Assert.Collection(File.ReadAllLines(LogPath),
            first =>
            {
                Assert.Contains("此前有 2 条日志未能写入", first);
                Assert.Contains("最后一次错误", first);
            },
            second => Assert.Contains("[Information] " + Category + ": m3", second));
        Assert.False(writer.IsDegraded);
    }

    [Fact]
    public void Append_GapLineItselfFails_CountKeepsGrowing()
    {
        OccupyLogDirWithFile();
        LogFileWriter writer = NoRetryWriter();
        FileLogger logger = CreateLogger(writer);
        WriteOne(logger, "m1"); // 目录建不出来：丢弃第 1 条

        File.Delete(LogDir);
        Directory.CreateDirectory(LogDir);
        using (var hold = new FileStream(LogPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
        {
            WriteOne(logger, "m2"); // 缺口行与 m2 都没写进去：计数不清零
        }
        Assert.True(writer.IsDegraded);

        WriteOne(logger, "m3");

        Assert.Collection(File.ReadAllLines(LogPath),
            first => Assert.Contains("此前有 2 条日志未能写入", first),
            second => Assert.Contains("[Information] " + Category + ": m3", second));
    }

    [Fact]
    public void Append_DirectoryDeleted_IsRebuiltOnNextWriteWithoutLosingTheEntry()
    {
        Directory.CreateDirectory(LogDir);
        LogFileWriter writer = NoRetryWriter();
        FileLogger logger = CreateLogger(writer);
        WriteOne(logger, "before");

        Directory.Delete(LogDir, recursive: true); // 运行中日志目录被整个删掉，没人建回
        WriteOne(logger, "after");

        // 旧文件随目录一起没了；目录由写入器自己建回，这一条不丢，所以没有缺口行
        Assert.True(Directory.Exists(LogDir));
        Assert.Collection(File.ReadAllLines(LogPath),
            only => Assert.Contains("[Information] " + Category + ": after", only));
        Assert.False(writer.IsDegraded);
    }

    [Fact]
    public void Append_DirectoryUnwritableThenFreed_RecoversWithGapLineAtNewFileHead()
    {
        OccupyLogDirWithFile(); // 目录建不出来：写入持续失败
        LogFileWriter writer = NoRetryWriter();
        FileLogger logger = CreateLogger(writer);
        WriteOne(logger, "lost");
        Assert.True(writer.IsDegraded);

        File.Delete(LogDir); // 障碍清除，此时目录并不存在
        WriteOne(logger, "after");

        // 降级期间目录也建得回来；新文件开头是缺口行
        Assert.True(Directory.Exists(LogDir));
        Assert.Collection(File.ReadAllLines(LogPath),
            first => Assert.Contains("此前有 1 条日志未能写入", first),
            second => Assert.Contains("[Information] " + Category + ": after", second));
        Assert.False(writer.IsDegraded);
    }

    [Fact]
    public void Append_ConcurrentWritersWhileLocked_AllDroppedAndGapCountIsExact()
    {
        Directory.CreateDirectory(LogDir);
        LogFileWriter writer = NoRetryWriter();
        FileLogger loggerA = new("A", LogDir, writer);
        FileLogger loggerB = new("B", LogDir, writer);

        using (var hold = new FileStream(LogPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
        {
            Parallel.For(0, 50, i => WriteOne(i % 2 == 0 ? loggerA : loggerB, "m" + i));
        }
        Assert.True(writer.IsDegraded);

        WriteOne(loggerA, "last");

        Assert.Collection(File.ReadAllLines(LogPath),
            first => Assert.Contains("此前有 50 条日志未能写入", first),
            second => Assert.Contains("[Information] A: last", second));
    }

    // ───────── 正常写入不回归 ─────────

    [Fact]
    public void Log_NormalWrite_FormatUnchanged()
    {
        Directory.CreateDirectory(LogDir);
        FileLogger logger = CreateLogger(NoRetryWriter());

        logger.LogInformation("m1");
        logger.LogError(new InvalidOperationException("boom"), "m2");

        string[] lines = File.ReadAllLines(LogPath);
        Assert.Matches(@"^\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3} \[Information\] Test\.Category: m1$", lines[0]);
        Assert.Matches(@"^\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3} \[Error\] Test\.Category: m2$", lines[1]);
        // 异常堆栈另起一行
        Assert.Contains("InvalidOperationException: boom", lines[2]);
    }
}
