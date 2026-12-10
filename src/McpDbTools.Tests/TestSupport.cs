using System.Diagnostics;
using System.Text.Json;
using McpDbTools.Server.Configuration;
using McpDbTools.Server.Database;
using Microsoft.Extensions.Logging;
using McpDbTools.Server.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace McpDbTools.Tests;

/// <summary>
/// 环境实际信息采集相关测试的共享工具：配置 JSON 构造、记录文件读写、探测语句结果行、
/// 时序等待与有界否定断言、可捕获日志器与降级文件日志器的构造、带计数的 provider 桩。
/// 集中一份，避免跨测试文件逐字复制（B1）。
/// </summary>
internal static class TestSupport
{
    /// <summary>服务每次采集结束记的那条日志的固定前缀（保存记录之后才记，可当作"本次采集已全部收尾"的信号）。</summary>
    internal const string CompletionLog = "环境信息采集结束";

    /// <summary>"没有再探测"否定断言的有界等待窗口（毫秒）。</summary>
    internal const int ProbeQuietWindowMs = 250;

    // ───────── 配置 JSON 构造 ─────────

    /// <summary>config.json 的 databases 节点：项目 → 环境 → 类型与连接串。</summary>
    internal static string Databases(params (string Project, Dictionary<string, object> Environments)[] projects)
        => JsonSerializer.Serialize(new
        {
            databases = projects.ToDictionary(p => p.Project, p => new { environments = p.Environments })
        });

    /// <summary>环境名 → 环境配置。</summary>
    internal static Dictionary<string, object> Envs(params (string Name, object Env)[] envs)
        => envs.ToDictionary(e => e.Name, e => e.Env);

    /// <summary>同一项目下 count 个同类型环境（e1..eN）。</summary>
    internal static Dictionary<string, object> SameEnvs(int count, DatabaseType type)
        => Enumerable.Range(1, count).ToDictionary(i => "e" + i, i => (object)Env(type));

    /// <summary>单个环境节点：类型 + 连接串（可选建连超时）。</summary>
    internal static Dictionary<string, object> Env(
        DatabaseType type, string connectionString = TestConnectionString, int connectTimeoutSeconds = 0)
    {
        var env = new Dictionary<string, object>
        {
            ["type"] = type.ToString().ToLowerInvariant(),
            ["connectionString"] = connectionString
        };
        if (connectTimeoutSeconds > 0)
        {
            env["connectTimeoutSeconds"] = connectTimeoutSeconds;
        }
        return env;
    }

    /// <summary>测试用假连接串（只用于指纹与桩，不连库）。</summary>
    internal const string TestConnectionString = "Server=stub;Database=x;User Id=u;Password=S3cret!;";

    // ───────── 记录文件 ─────────

    /// <summary>不经服务直接读记录文件，断言落盘内容。</summary>
    internal static Dictionary<EnvKey, EnvironmentInfoRecord> LoadRecords(string recordsPath)
        => new EnvironmentInfoStore(recordsPath, NullLogger<EnvironmentInfoStore>.Instance).Load();

    /// <summary>预置记录文件；服务构造时读入，所以要在创建服务之前调用。</summary>
    internal static void SeedRecords(string recordsPath, params EnvironmentInfoRecord[] records)
        => new EnvironmentInfoStore(recordsPath, NullLogger<EnvironmentInfoStore>.Instance).Save(records);

    /// <summary>一条记录：指纹取环境当前配置，键取配置里的规范键。</summary>
    internal static EnvironmentInfoRecord SeedRecord(
        ResolvedDatabase db, DateTimeOffset collectedAt, string status, string? error = null,
        params (string Key, string Value)[] facts)
        => new()
        {
            Project = db.ProjectName,
            Environment = db.Environment,
            Fingerprint = EnvironmentInfoRules.Fingerprint(db.Type, db.ConnectionString),
            CollectedAt = collectedAt,
            Status = status,
            Error = error,
            Facts = facts.ToDictionary(f => f.Key, f => f.Value, StringComparer.Ordinal)
        };

    // ───────── 探测结果行（列与值类型同 EnvironmentProbeDialectsTests） ─────────

    internal static QueryResult Ok(string[] columns, params object?[] row)
        => QueryResult.Ok("p", "stub", columns.ToList(), new List<object?[]> { row }, EnvironmentInfoRules.ProbeMaxRows, false, 0);

    internal static QueryResult OkNoRows(params string[] columns)
        => QueryResult.Ok("p", "stub", columns.ToList(), new List<object?[]>(), EnvironmentInfoRules.ProbeMaxRows, false, 0);

    internal static QueryResult Fail(string error, string errorCode = "QUERY_ERROR")
        => QueryResult.Fail("p", "stub", error, errorCode);

    internal static QueryResult SqlServerCore() => Ok(
        new[] { "ver", "rcsi", "snap", "ro", "coll", "iso", "dbowner", "sysadmin", "tz" },
        "13.0.1601.5", true, "ON", false, "Chinese_PRC_CI_AS", (short)2, 1, 1, "+08:00");

    internal static QueryResult MySqlCore() => Ok(
        new[] { "ver", "ro", "autocommit", "mode", "lctn", "coll", "tz" },
        "8.0.28", 0L, 1L, "", 1, "utf8mb4_0900_ai_ci", new TimeSpan(8, 0, 0));

    internal static QueryResult MySqlIso() => Ok(new[] { "iso" }, "READ-COMMITTED");

    internal static QueryResult MySqlGrants() => OkNoRows("priv");

    internal static QueryResult OracleCore() => Ok(
        new[] { "current_schema", "session_user", "is_dba", "utc_offset_hours" },
        "APP_SCHEMA", "APP_SCHEMA", "FALSE", 8m);

    internal static QueryResult OracleRole() => Ok(new[] { "db_role" }, "PHYSICAL STANDBY");

    internal static QueryResult OracleInstance() => Ok(new[] { "ver", "open_mode" }, "19.0.0.0.0", "READ ONLY");

    internal static QueryResult OracleGrants() => Ok(
        new[] { "charset", "dba_role", "any_table_privs" }, "AL32UTF8", 0m, 0m);

    internal static QueryResult PostgreSqlCore() => Ok(
        new[] { "ver", "iso", "session_ro", "default_ro", "in_recovery", "stmt_timeout", "lock_timeout", "superuser", "tz_seconds" },
        "14.5", "read committed", "off", "off", false, "0", "0", true, 28800);

    // ───────── 时序 ─────────

    /// <summary>门：续体异步执行，放行时不会在调用 SetResult 的测试线程上接着跑探测。</summary>
    internal static TaskCompletionSource NewGate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>轮询等待条件成立（每 50ms 一次，上限 5 秒）；不用固定等待凑时序。</summary>
    internal static async Task UntilAsync(Func<bool> condition, string what)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.Elapsed > TimeSpan.FromSeconds(5))
            {
                throw new TimeoutException($"等待超时（5 秒）：{what}");
            }
            await Task.Delay(50);
        }
    }

    /// <summary>等待 count 次采集结束。服务先保存记录、后记结束日志，返回后即可断言记录文件。</summary>
    internal static Task WaitForProbesAsync(CapturingLogger<EnvironmentInfoService> logger, int count = 1)
        => UntilAsync(() => logger.Count(CompletionLog) >= count, $"{count} 次采集结束");

    /// <summary>有界窗口内断言桩没有再收到调用（用于"没有触发采集"的否定断言，避免零等待的假通过）。</summary>
    internal static Task AssertNoProbeAsync(ProbeStub stub, int expectedCalls, string what)
        => AssertNoProbeAsync(new[] { stub }, expectedCalls, what);

    /// <summary>有界窗口内断言这些桩的调用总数没有变化。</summary>
    internal static async Task AssertNoProbeAsync(
        IEnumerable<ProbeStub> stubs, int expectedCalls, string what)
    {
        ProbeStub[] snapshot = stubs.ToArray();
        int Calls() => snapshot.Sum(stub => stub.Calls);
        Assert.True(Calls() == expectedCalls, $"{what}：等待前已调用 {Calls()} 次");
        await Task.Delay(ProbeQuietWindowMs);
        Assert.True(Calls() == expectedCalls, $"{what}：{ProbeQuietWindowMs}ms 后又收到调用（累计 {Calls()} 次）");
    }

    // ───────── 日志器 ─────────

    /// <summary>
    /// 真实的、当前写不进去的文件日志器：用同名文件占住日志目录。
    /// 不能靠删目录来制造——目录缺失时写入器会自己建回；占住路径则写入器也建不出来。
    /// 文件日志器写不进去时不抛（FileLogger.Log 内兜底），用它证明流程在此情况下照常收尾。
    /// </summary>
    internal static ILogger<T> CreateDegradedFileLogger<T>(string logDir)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(logDir)!);
        File.WriteAllText(logDir, "占住日志目录路径的同名文件");
        var provider = new FileLoggerProvider(logDir, retentionDays: 1);
        return LoggerFactory.Create(b => b.AddProvider(provider)).CreateLogger<T>();
    }
}

/// <summary>
/// 脚本化桩 provider：<see cref="ExecuteQueryAsync"/> 委托给可设置的 <see cref="Handler"/>，
/// 并统计调用次数、在途数与见过的 SQL；其余成员不在采集路径上，一律抛 <see cref="NotSupportedException"/>。
/// </summary>
internal sealed class ProbeStub : IDatabaseProvider
{
    private int _calls;
    private int _inFlight;
    private int _maxInFlight;
    private readonly object _logLock = new();
    private readonly List<string> _sqlLog = new();

    public ProbeStub(DatabaseType type, Func<string, CancellationToken, Task<QueryResult>>? handler = null)
    {
        DatabaseType = type;
        Handler = handler;
    }

    public DatabaseType DatabaseType { get; }

    public Func<string, CancellationToken, Task<QueryResult>>? Handler { get; set; }

    /// <summary>ExecuteQueryAsync 的调用次数。</summary>
    public int Calls => Volatile.Read(ref _calls);

    /// <summary>当前在 Handler 内的调用数。</summary>
    public int InFlight => Volatile.Read(ref _inFlight);

    /// <summary>在途数的峰值。</summary>
    public int MaxInFlight => Volatile.Read(ref _maxInFlight);

    /// <summary>按调用顺序见过的 SQL。</summary>
    public IReadOnlyList<string> SqlLog
    {
        get { lock (_logLock) return _sqlLog.ToArray(); }
    }

    public int LastMaxRows { get; private set; }

    public async Task<QueryResult> ExecuteQueryAsync(
        string project, ResolvedDatabase db, string sql, int maxRows, CancellationToken ct)
    {
        Interlocked.Increment(ref _calls);
        LastMaxRows = maxRows;
        lock (_logLock)
        {
            _sqlLog.Add(sql);
        }
        UpdateMax(Interlocked.Increment(ref _inFlight));
        try
        {
            Func<string, CancellationToken, Task<QueryResult>> handler =
                Handler ?? throw new InvalidOperationException("ProbeStub 未设置 Handler");
            return await handler(sql, ct);
        }
        finally
        {
            Interlocked.Decrement(ref _inFlight);
        }
    }

    private void UpdateMax(int current)
    {
        int seen = Volatile.Read(ref _maxInFlight);
        while (current > seen)
        {
            int previous = Interlocked.CompareExchange(ref _maxInFlight, current, seen);
            if (previous == seen)
            {
                return;
            }
            seen = previous;
        }
    }

    public Task<QueryResult> ExecuteNonQueryAsync(string project, ResolvedDatabase db, string sql, CancellationToken ct)
        => throw new NotSupportedException("环境信息采集不执行写操作");

    public Task<(bool Success, long ElapsedMs, string? Error)> TestConnectionAsync(string connectionString, int timeoutSeconds, CancellationToken ct)
        => throw new NotSupportedException("环境信息采集不测试连接");

    public Task<IReadOnlyList<SchemaSection>> GetSchemaAsync(string project, ResolvedDatabase db, string? table, CancellationToken ct)
        => throw new NotSupportedException("环境信息采集不查元数据");

    public Task<IReadOnlyList<SchemaSection>> GetSchemaAsync(string project, ResolvedDatabase db, string? table, string? owner, CancellationToken ct)
        => GetSchemaAsync(project, db, table, ct);

    public Task<QueryResult> ExecuteSchemaQueryAsync(string project, ResolvedDatabase db, string sql, string paramValue, CancellationToken ct)
        => throw new NotSupportedException("环境信息采集不查元数据");

    public Task<QueryResult> ExecuteSchemaQueryAsync(string project, ResolvedDatabase db, string sql, string paramValue, string? owner, CancellationToken ct)
        => ExecuteSchemaQueryAsync(project, db, sql, paramValue, ct);

    public Task<QueryResult> ExplainAsync(string project, ResolvedDatabase db, string sql, CancellationToken ct)
        => throw new NotSupportedException("环境信息采集不看执行计划");
}

/// <summary>
/// 最小可捕获日志器：线程安全地记录级别、异常对象与格式化后的消息，
/// 供断言"记了 Error / 日志里没有驱动原始报错 / 没有带异常对象"。
/// </summary>
internal sealed class CapturingLogger<T> : ILogger<T>
{
    private readonly object _sync = new();
    private readonly List<(LogLevel Level, Exception? Exception, string Message)> _entries = new();

    public (LogLevel Level, Exception? Exception, string Message)[] Entries
    {
        get { lock (_sync) return _entries.ToArray(); }
    }

    public int ErrorCount
    {
        get { lock (_sync) return _entries.Count(e => e.Level == LogLevel.Error); }
    }

    public int Count(string messagePart)
    {
        lock (_sync)
        {
            return _entries.Count(e => e.Message.Contains(messagePart, StringComparison.Ordinal));
        }
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (_sync)
        {
            _entries.Add((logLevel, exception, formatter(state, exception)));
        }
    }
}
