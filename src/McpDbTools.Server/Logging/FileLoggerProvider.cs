using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;

namespace McpDbTools.Server.Logging;

/// <summary>
/// 按日期滚动的文件日志 provider。
/// <para>
/// 写入数据目录 logs/app-yyyyMMdd.txt，UTF-8 编码，线程安全（多 category 共享一个写入器）。
/// 托盘模式无控制台窗口，文件日志是唯一可见的运行时诊断通道。
/// </para>
/// <para>
/// 写入失败不打断业务：写入器自身不抛（见 <see cref="LogFileWriter"/>），故障期间进入降级，
/// 恢复后在文件里补一行缺口说明。<see cref="IsDegraded"/> 与 <see cref="LastWriteError"/> 供托盘提示使用。
/// </para>
/// <para>
/// 启动时按保留天数清理旧文件；清理失败不影响日志功能。建不了日志目录也不抛，随后第一次写入自然进入降级。
/// </para>
/// </summary>
public sealed class FileLoggerProvider : ILoggerProvider
{
    private readonly string _logDir;
    private readonly int _retentionDays;
    private readonly LogFileWriter _writer = new();
    private readonly ConcurrentDictionary<string, FileLogger> _loggers = new(StringComparer.OrdinalIgnoreCase);

    public FileLoggerProvider(string logDir, int retentionDays = 30)
    {
        _logDir = logDir;
        _retentionDays = retentionDays > 0 ? retentionDays : 30;
        try
        {
            Directory.CreateDirectory(_logDir);
        }
        catch (Exception)
        {
            // 建不了目录（无权限、路径被同名文件占住）不阻止启动：第一次写入会失败并进入降级，由托盘提示
        }
        PurgeOldLogs();
    }

    /// <summary>日志目录，供托盘提示指出是哪个目录。</summary>
    public string LogDirectory => _logDir;

    /// <summary>日志文件当前写不进去（上一次写入失败后尚未恢复）。</summary>
    public bool IsDegraded => _writer.IsDegraded;

    /// <summary>最近一次写入失败的摘要（异常类型与消息）；从未失败或已恢复为 null。</summary>
    public string? LastWriteError => _writer.LastWriteError;

    public ILogger CreateLogger(string categoryName) =>
        _loggers.GetOrAdd(categoryName, name => new FileLogger(name, _logDir, _writer));

    public void Dispose()
    {
        // 无需释放：FileLogger 每次写入即开即关，不持有常驻句柄
    }

    /// <summary>删除早于保留天数的 app-yyyyMMdd.txt 文件。文件名无法解析日期的跳过。</summary>
    private void PurgeOldLogs()
    {
        try
        {
            DateTime cutoff = DateTime.Today.AddDays(-_retentionDays);
            const string prefix = "app-";
            foreach (string file in Directory.EnumerateFiles(_logDir, "app-*.txt"))
            {
                string name = Path.GetFileNameWithoutExtension(file);
                if (name.Length != prefix.Length + 8 || !name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (DateTime.TryParseExact(name.AsSpan(prefix.Length), "yyyyMMdd", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out DateTime date) && date < cutoff)
                {
                    File.Delete(file);
                }
            }
        }
        catch
        {
            // 清理失败不阻断日志写入
        }
    }
}

/// <summary>
/// 日志文件的写入器：所有 category 共用一把写锁和一份失败状态（状态只在写锁内修改）。
/// <para>
/// 不向外抛。写入失败时：健康状态下先短重试（瞬时占用多能就此过去）；仍失败则丢弃并记入缺口、进入降级；
/// 降级期间每条只试一次、不等待，磁盘长期不可写时请求不会被日志拖慢。恢复后在下一条日志前补一行缺口说明。
/// 日志目录在运行中被删时由写入器建回（见 <see cref="Append"/>）。
/// </para>
/// </summary>
internal sealed class LogFileWriter
{
    /// <summary>健康状态下首次失败后最多再试的次数。</summary>
    internal const int DefaultRetryCount = 2;

    /// <summary>每次重试前的等待。</summary>
    internal static readonly TimeSpan DefaultRetryDelay = TimeSpan.FromMilliseconds(100);

    private readonly object _writeLock = new();
    private readonly int _retryCount;
    private readonly TimeSpan _retryDelay;
    private readonly Action<TimeSpan> _wait;

    // 缺口状态：只在 _writeLock 内读写
    private int _droppedCount;
    private DateTime _droppedSince;
    private DateTime _droppedUntil;
    private string? _lastError;
    private volatile bool _degraded;

    internal LogFileWriter() : this(DefaultRetryCount, DefaultRetryDelay, static delay => Thread.Sleep(delay))
    {
    }

    /// <summary>测试用：可调重试次数与间隔，等待函数可替换成计数或释放占用。</summary>
    internal LogFileWriter(int retryCount, TimeSpan retryDelay, Action<TimeSpan> wait)
    {
        _retryCount = retryCount;
        _retryDelay = retryDelay;
        _wait = wait;
    }

    internal bool IsDegraded => _degraded;

    internal string? LastWriteError => _lastError;

    /// <summary>
    /// 把一行（含行尾）追加到 <paramref name="path"/>；<paramref name="timestamp"/> 是这一行的时间戳，缺口行也用它。不抛。
    /// 日志目录不存在时先建回来再写：目录在运行中被删掉（如清理磁盘）不该让日志一直断到重启。
    /// </summary>
    internal void Append(string path, string line, DateTime timestamp)
    {
        lock (_writeLock)
        {
            // 降级期间只试一次、不等待：避免磁盘长期不可写时每条日志都阻塞
            int attempts = _degraded ? 1 : 1 + _retryCount;
            bool directoryRebuilt = false;
            for (int attempt = 0; ; attempt++)
            {
                if (attempt > 0)
                {
                    _wait(_retryDelay);
                }

                Exception? failure = TryAppendLocked(path, line, timestamp);
                if (failure is null)
                {
                    return;
                }

                // 目录被删：建回后马上再试，这一轮不占重试次数（每条最多建一次）
                if (!directoryRebuilt && failure is DirectoryNotFoundException && TryCreateDirectory(path))
                {
                    directoryRebuilt = true;
                    attempt--;
                    continue;
                }

                if (attempt + 1 >= attempts)
                {
                    RecordDroppedLocked(timestamp, failure);
                    return;
                }
            }
        }
    }

    /// <summary>追加一行；成功返回 null 并清掉缺口状态，失败返回异常。</summary>
    private Exception? TryAppendLocked(string path, string line, DateTime timestamp)
    {
        try
        {
            // 缺口行与这一条一次写入；写成功之后才清零，缺口行本身写失败时状态不变、下一条再带
            string text = _droppedCount > 0 ? FormatGapLine(timestamp) + line : line;
            File.AppendAllText(path, text, Encoding.UTF8);
            _droppedCount = 0;
            _lastError = null;
            _degraded = false;
            return null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return ex;
        }
    }

    /// <summary>把 <paramref name="path"/> 所在的目录建回来（连同缺失的上级目录）。建不了返回 false。</summary>
    private static bool TryCreateDirectory(string path)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }

    /// <summary>记一条没能写出的日志（消息格式化失败时由 FileLogger 调用）。不抛。</summary>
    internal void RecordDropped(DateTime timestamp, Exception error)
    {
        lock (_writeLock)
        {
            RecordDroppedLocked(timestamp, error);
        }
    }

    private void RecordDroppedLocked(DateTime timestamp, Exception error)
    {
        if (_droppedCount == 0)
        {
            _droppedSince = timestamp;
        }
        _droppedCount++;
        _droppedUntil = timestamp;
        _lastError = $"{error.GetType().Name}: {error.Message}";
        _degraded = true;
    }

    private string FormatGapLine(DateTime timestamp)
        => $"{timestamp:yyyy-MM-dd HH:mm:ss.fff} [Warning] {typeof(FileLoggerProvider).FullName}: "
            + $"此前有 {_droppedCount} 条日志未能写入（{_droppedSince:HH:mm:ss} 至 {_droppedUntil:HH:mm:ss}，最后一次错误：{_lastError}）"
            + Environment.NewLine;
}

/// <summary>
/// 单 category 的文件日志器。每次写入以 append 方式打开当日文件，UTF-8 落盘。
/// 多实例共享 provider 传入的写入器，保证同日文件并发追加安全。
/// </summary>
internal sealed class FileLogger : ILogger
{
    private readonly string _category;
    private readonly string _logDir;
    private readonly LogFileWriter _writer;

    internal FileLogger(string category, string logDir, LogFileWriter writer)
    {
        _category = category;
        _logDir = logDir;
        _writer = writer;
    }

    // 框架已按配置的最低级别过滤，provider 不再二次裁剪，避免丢失低于 Information 的诊断。
    public bool IsEnabled(LogLevel logLevel) => true;

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    /// <summary>
    /// 不向外抛：文件写不进去由写入器处理；消息格式化失败同样算丢了一条，计入缺口。
    /// 日志器是上报通道本身，它失效时没有别的通道可报。
    /// </summary>
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        try
        {
            DateTime now = DateTime.Now;
            string message = formatter(state, exception);
            string line = $"{now:yyyy-MM-dd HH:mm:ss.fff} [{logLevel}] {_category}: {message}";
            if (exception is not null)
            {
                line += Environment.NewLine + exception;
            }

            string path = Path.Combine(_logDir, $"app-{now:yyyyMMdd}.txt");
            _writer.Append(path, line + Environment.NewLine, now);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _writer.RecordDropped(DateTime.Now, ex);
        }
    }
}

/// <summary>FileLoggerProvider 的 DI 注册扩展。</summary>
public static class FileLoggerExtensions
{
    /// <summary>
    /// 启用按日滚动的文件日志，写入 <paramref name="logDir"/>，默认保留 30 天。
    /// 返回 provider 实例，供托盘读取写入状态。
    /// </summary>
    public static FileLoggerProvider AddDailyFile(this ILoggingBuilder builder, string logDir, int retentionDays = 30)
    {
        var provider = new FileLoggerProvider(logDir, retentionDays);
        builder.AddProvider(provider);
        return provider;
    }
}
