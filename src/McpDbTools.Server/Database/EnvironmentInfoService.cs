using System.Diagnostics;
using McpDbTools.Server.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace McpDbTools.Server.Database;

/// <summary>
/// 环境实际信息采集服务（设计文档 6）。
/// <para>
/// 设计要点：
/// <list type="bullet">
/// <item>取用（<see cref="Get"/>）只读内存记录并立即返回；记录过期时在后台探一次，请求线程上不做任何数据库工作。</item>
/// <item>单飞：同一环境同一时刻只有一个采集在跑（按 <see cref="EnvKey"/> 的在途项去重）；
/// 全局并发上限 <see cref="EnvironmentInfoRules.MaxParallelProbes"/>，超出排队。</item>
/// <item>预算：一次采集的总预算 = 环境建连超时 + 语句预算，拿到并发槽位后启动；到期归为"采集超时"。</item>
/// <item>落库前复核：写记录前重新读配置，环境已移除或连接配置已变则丢弃本次结果，不把旧库的记录写回来。</item>
/// <item>关停：<see cref="Dispose"/> 取消在途采集（含排队中的），被取消的结果不写回。</item>
/// <item>不经并发闸门、不写审计；记录文件与日志不含连接串、驱动原始报错。</item>
/// </list>
/// </para>
/// </summary>
public sealed class EnvironmentInfoService : IDisposable
{
    /// <summary>记录文件名，位于数据目录下（与 config.json 同级）。</summary>
    private const string RecordsFileName = "env-info.json";

    private readonly ConfigStore _configStore;
    private readonly DatabaseProviderFactory _providerFactory;
    private readonly ILogger<EnvironmentInfoService> _logger;
    private readonly EnvironmentInfoStore _store;
    private readonly TimeSpan _statementBudget;

    /// <summary>
    /// 保护 <see cref="_records"/> 与 <see cref="_inFlight"/>。两处必须各自在这把锁内一次完成：
    /// 取用时的"新鲜度判定 + 在途登记"，采集结束时的"写记录 + 摘除在途项"。
    /// 锁内只做内存操作，不做 I/O、不等待。
    /// </summary>
    private readonly object _syncLock = new();
    private readonly Dictionary<EnvKey, EnvironmentInfoRecord> _records;

    /// <summary>在途采集：同一环境的后到触发直接复用这一项，不再另起探测。采集结束（含丢弃）时在 _syncLock 内摘除。</summary>
    private readonly Dictionary<EnvKey, Lazy<Task<EnvironmentInfoView>>> _inFlight = new();
    private bool _disposed;

    /// <summary>
    /// 只用于串行化记录文件的整文件重写（<see cref="EnvironmentInfoStore.Save"/> 共用同一个临时文件，不能并发）。
    /// 只按"_saveLock → _syncLock"的顺序嵌套持有，反向不嵌套。
    /// </summary>
    private readonly object _saveLock = new();

    private readonly SemaphoreSlim _probeSlots =
        new(EnvironmentInfoRules.MaxParallelProbes, EnvironmentInfoRules.MaxParallelProbes);

    /// <summary>
    /// 关停令牌源。Dispose 后不释放：在途采集的线程仍在读它的 Token，释放会让其抛 ObjectDisposedException；
    /// 它没有计时器，不释放不占非托管资源（<see cref="_probeSlots"/> 同理）。
    /// </summary>
    private readonly CancellationTokenSource _shutdownCts = new();

    /// <summary>生产用：语句预算取 <see cref="EnvironmentInfoRules.StatementBudget"/>。</summary>
    public EnvironmentInfoService(ConfigStore configStore, DatabaseProviderFactory providerFactory,
        IOptions<ConfigStoreOptions> options, ILogger<EnvironmentInfoService> logger)
        : this(configStore, providerFactory, options, logger, EnvironmentInfoRules.StatementBudget)
    {
    }

    /// <summary>测试用：可缩短语句预算。公开构造传 EnvironmentInfoRules.StatementBudget。</summary>
    internal EnvironmentInfoService(ConfigStore configStore, DatabaseProviderFactory providerFactory,
        IOptions<ConfigStoreOptions> options, ILogger<EnvironmentInfoService> logger, TimeSpan statementBudget)
    {
        _configStore = configStore;
        _providerFactory = providerFactory;
        _logger = logger;
        _statementBudget = statementBudget;
        // 记录文件的可再生缓存：读取失败由 Store 记 Error 并按空记录处理，不阻止启动
        _store = new EnvironmentInfoStore(
            Path.Combine(DataDirectoryResolver.EnsureExists(options.Value.ConfigPath), RecordsFileName),
            new StoreLogger(logger));
        // 启动只读入已有记录，不主动采集
        _records = _store.Load();
        _configStore.Reloaded += OnConfigReloaded;
    }

    /// <summary>取用：返回本次应展示的视图；需要采集时在后台发起，不等待，立即返回。</summary>
    public EnvironmentInfoView Get(string project, string environment, ResolvedDatabase db)
    {
        EnvKey key = new(db.ProjectName, db.Environment);
        string fingerprint = EnvironmentInfoRules.Fingerprint(db.Type, db.ConnectionString);
        EnvironmentInfoView view;
        Lazy<Task<EnvironmentInfoView>>? started = null;

        lock (_syncLock)
        {
            if (_disposed)
            {
                // 已释放：不抛出、不采集，按"无记录"返回
                return EnvironmentInfoRules.Pending().View;
            }

            _records.TryGetValue(key, out EnvironmentInfoRecord? record);
            EnvironmentInfoDecision decision = EnvironmentInfoRules.Evaluate(record, fingerprint, DateTimeOffset.Now);
            view = decision.View;

            // 已有采集在途时忽略本次触发（单飞）；登记在途项与上面的新鲜度判定在同一把锁内
            if (decision.ShouldRefresh && !_inFlight.ContainsKey(key))
            {
                started = StartProbeLocked(key, project, db, fingerprint);
            }
        }

        // 锁外启动：Task.Run 只把采集排入线程池
        _ = started?.Value;
        return view;
    }

    /// <summary>立即采集并等待完成（去重、并发上限、预算同样生效）。因关停被取消时返回 Pending 视图。</summary>
    public Task<EnvironmentInfoView> RefreshAsync(string project, string environment, ResolvedDatabase db)
    {
        EnvKey key = new(db.ProjectName, db.Environment);
        string fingerprint = EnvironmentInfoRules.Fingerprint(db.Type, db.ConnectionString);
        Lazy<Task<EnvironmentInfoView>> entry;

        lock (_syncLock)
        {
            if (_disposed)
            {
                return Task.FromResult(EnvironmentInfoRules.Pending().View);
            }

            // 已有采集在途就直接等它；否则不看新鲜度，立即发起一次
            entry = _inFlight.TryGetValue(key, out Lazy<Task<EnvironmentInfoView>>? inFlight)
                ? inFlight
                : StartProbeLocked(key, project, db, fingerprint);
        }

        return entry.Value;
    }

    /// <summary>
    /// 只读快照：当前配置里每个环境的视图、库类型与是否有采集在途，供 Admin 页面展示。
    /// 视图与取用走同一个新鲜度判定（无记录或连接配置已变更 → Pending，不带旧记录的任何字段）；
    /// 与取用不同，这里判定为需要重采也不发起采集。只读内存：不读文件、不连库、不写日志。
    /// </summary>
    public IReadOnlyDictionary<EnvKey, (DatabaseType Type, EnvironmentInfoView View, bool InFlight)> Snapshot()
    {
        // 读配置、算指纹都在锁外：锁内只查表，不占取用与采集收尾也要用的锁
        ResolvedConfig config = _configStore.GetResolved();
        DateTimeOffset now = DateTimeOffset.Now;
        var targets = new List<(EnvKey Key, DatabaseType Type, string Fingerprint)>();
        foreach (KeyValuePair<string, ResolvedProject> project in config.Projects)
        {
            foreach (KeyValuePair<string, ResolvedDatabase> environment in project.Value.Environments)
            {
                ResolvedDatabase db = environment.Value;
                targets.Add((
                    new EnvKey(db.ProjectName, db.Environment),
                    db.Type,
                    EnvironmentInfoRules.Fingerprint(db.Type, db.ConnectionString)));
            }
        }

        var snapshot = new Dictionary<EnvKey, (DatabaseType Type, EnvironmentInfoView View, bool InFlight)>();
        lock (_syncLock)
        {
            foreach ((EnvKey key, DatabaseType type, string fingerprint) in targets)
            {
                _records.TryGetValue(key, out EnvironmentInfoRecord? record);
                snapshot[key] = (
                    type,
                    EnvironmentInfoRules.Evaluate(record, fingerprint, now).View,
                    _inFlight.ContainsKey(key));
            }
        }
        return snapshot;
    }

    /// <summary>退订热重载事件并取消在途采集；不阻塞等待在途任务结束。可重复调用。</summary>
    public void Dispose()
    {
        lock (_syncLock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
        }

        _configStore.Reloaded -= OnConfigReloaded;
        // 锁外取消：取消回调里驱动要做收尾，不能占着取用也要用的锁。
        // 驱动注册的取消回调可能抛异常（Cancel 会包成 AggregateException）：Dispose 本身不得抛出，
        // 否则其后各单例的释放（包括审计队列排空）会被带断
        try
        {
            _shutdownCts.Cancel();
        }
        catch (Exception ex)
        {
            _logger.LogError("取消在途环境信息采集时出现异常：异常类型={ExceptionType}", ex.GetType().Name);
        }
    }

    /// <summary>登记在途项并返回它（须在 _syncLock 内调用）。Lazy 只是各等待方共享的句柄，任务在首次取 Value 时才排入线程池。</summary>
    private Lazy<Task<EnvironmentInfoView>> StartProbeLocked(
        EnvKey key, string project, ResolvedDatabase db, string fingerprint)
    {
        var entry = new Lazy<Task<EnvironmentInfoView>>(
            () => Task.Run(() => ProbeAsync(key, project, db, fingerprint)),
            LazyThreadSafetyMode.ExecutionAndPublication);
        _inFlight[key] = entry;
        return entry;
    }

    /// <summary>
    /// 一次采集的全过程：探测 → 异常归类 → 收尾。探测过程中的取消与异常都在这里归类成记录或丢弃，
    /// 不会作为故障逃出返回的任务（文件日志器自身不抛，见 FileLogger.Log，日志写不进去也拦不住流程走到收尾）；
    /// 收尾时在途项一律摘除。
    /// </summary>
    private async Task<EnvironmentInfoView> ProbeAsync(EnvKey key, string project, ResolvedDatabase db, string fingerprint)
    {
        Stopwatch stopwatch = Stopwatch.StartNew();
        EnvironmentInfoRecord? record;
        try
        {
            record = await ProbeCoreAsync(key, project, db, fingerprint).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_shutdownCts.IsCancellationRequested)
        {
            // 关停取消：丢弃本次结果，不把上次的成功记录覆盖成失败
            record = null;
        }
        catch (OperationCanceledException)
        {
            // 关停令牌未取消而 ct 到期 = 预算到期
            record = FailureRecord(key, fingerprint, EnvironmentInfoRules.CategoryProbeTimeout);
        }
        catch (Exception ex)
        {
            // 只记异常类型名与堆栈：message 可能带驱动原始报错、主机名；堆栈只含方法与源码位置。
            // 不把异常对象传给 logger，避免它把 message 带出去
            string stackTrace = string.IsNullOrEmpty(ex.StackTrace) ? "" : " 堆栈=" + ex.StackTrace;
            _logger.LogWarning(
                "环境信息采集出现未预期异常，按失败处理：{Project}/{Environment} 异常类型={ExceptionType}{StackTrace}",
                key.Project, key.Environment, ex.GetType().Name, stackTrace);
            record = FailureRecord(key, fingerprint, EnvironmentInfoRules.CategoryFailed);
        }

        return Complete(key, record, fingerprint, stopwatch.ElapsedMilliseconds);
    }

    /// <summary>探测本体：等并发槽位 → 启动预算 → 按组执行语句并组装记录。取消与异常向上交给 <see cref="ProbeAsync"/> 归类。</summary>
    private async Task<EnvironmentInfoRecord> ProbeCoreAsync(
        EnvKey key, string project, ResolvedDatabase db, string fingerprint)
    {
        // 排队等并发槽位；关停时连排队中的采集一并取消。排队时间不计入预算
        await _probeSlots.WaitAsync(_shutdownCts.Token).ConfigureAwait(false);
        try
        {
            // 抢到槽位时可能已经关停（在途探测释放槽位与本任务取消回调竞争时，等待方会先拿到槽位）：
            // 此时不再向库发出任何语句
            _shutdownCts.Token.ThrowIfCancellationRequested();

            // 预算在拿到槽位后才启动：不可达的库总是先撞上 ExecuteQueryAsync 内部的建连超时，归类确定
            using CancellationTokenSource budgetCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token);
            budgetCts.CancelAfter(EnvironmentInfoRules.TotalBudget(db.ConnectTimeoutSeconds, _statementBudget));

            IDatabaseProvider provider = _providerFactory.Get(db.Type);
            var succeeded = new Dictionary<string, QueryResult>(StringComparer.Ordinal);
            var partial = new List<string>();

            foreach (ProbeGroup group in EnvironmentProbeDialects.Groups(db.Type))
            {
                // 组内按变体依次尝试，第一个成功的变体即止；成功但 0 行也算成功
                QueryResult? lastFailure = null;
                foreach (string sql in group.SqlVariants)
                {
                    QueryResult result = await provider
                        .ExecuteQueryAsync(project, db, sql, EnvironmentInfoRules.ProbeMaxRows, budgetCts.Token)
                        .ConfigureAwait(false);
                    if (!result.Success)
                    {
                        // 驱动可能把取消报成普通失败（如 ODP.NET 的 ORA-01013）：预算已到期时交给
                        // ProbeAsync 的取消分支归为"采集超时"，不能落成"失败"或 partial（部分取到视同完成，当天不再重采）
                        budgetCts.Token.ThrowIfCancellationRequested();
                    }
                    if (result.Success)
                    {
                        succeeded[group.Name] = result;
                        lastFailure = null;
                        break;
                    }
                    lastFailure = result;
                }

                if (lastFailure is null)
                {
                    continue;
                }

                string category = EnvironmentInfoRules.ClassifyFailure(lastFailure.ErrorCode, lastFailure.Error, group.Required);
                if (group.Required)
                {
                    // 必需组失败：整次失败，不再执行后续组
                    return FailureRecord(key, fingerprint, category);
                }
                partial.Add($"{group.Name}:{category}");
            }

            return new EnvironmentInfoRecord
            {
                Project = key.Project,
                Environment = key.Environment,
                Fingerprint = fingerprint,
                CollectedAt = DateTimeOffset.Now,
                Status = partial.Count == 0 ? "ok" : "partial",
                Facts = new Dictionary<string, string>(
                    EnvironmentProbeDialects.Parse(db.Type, succeeded), StringComparer.Ordinal),
                Partial = partial
            };
        }
        finally
        {
            _probeSlots.Release();
        }
    }

    /// <summary>
    /// 采集收尾：落库前复核 → 摘在途项并写记录（同一把锁内）→ 保存 → 记日志。
    /// 不向外抛：文件日志器自身不抛，保存经 <see cref="SaveRecords"/> 兜住。
    /// </summary>
    private EnvironmentInfoView Complete(EnvKey key, EnvironmentInfoRecord? record, string fingerprint, long elapsedMs)
    {
        // 复核要读当前配置，放在锁外做（锁内不做 I/O、不占取用线程）。
        // 这里只捕获不上报：上报放在摘除在途项之后，保证走到摘除之前不会抛出、不会留下摘不掉的在途项
        ResolvedDatabase? current = null;
        Exception? configReadError = null;
        if (record is not null)
        {
            try
            {
                current = FindEnvironment(_configStore.GetResolved(), key);
            }
            catch (Exception ex)
            {
                // 兜底：加载校验之后 GetResolved 正常情况下不会抛；保留这段是为了万一抛出时在途项仍一定被摘除
                configReadError = ex;
            }
        }

        string? discardReason = null;
        lock (_syncLock)
        {
            // 先摘在途项：此后该环境的取用才能再次发起采集
            _inFlight.Remove(key);

            if (record is null)
            {
                discardReason = "关停时在途采集被取消";
            }
            else if (_disposed)
            {
                discardReason = "服务已释放";
            }
            else if (configReadError is not null)
            {
                // 读不出当前配置就无法复核：不写入未经复核的结果
                discardReason = "读取当前配置失败，无法复核";
            }
            else if (current is null
                || EnvironmentInfoRules.Fingerprint(current.Type, current.ConnectionString) != fingerprint)
            {
                // 采集期间环境被移除或连接配置变了：旧指纹的结果不落库（下一次取用按当前配置触发）
                discardReason = "采集期间配置已变更（环境已移除或连接配置不同）";
            }
            else
            {
                _records[key] = record;
            }
        }

        if (configReadError is not null)
        {
            _logger.LogError(
                configReadError,
                "环境信息采集结束时读取当前配置失败，本次结果丢弃：{Project}/{Environment}",
                key.Project, key.Environment);
        }

        if (discardReason is not null)
        {
            _logger.LogInformation(
                "环境信息采集结束：{Project}/{Environment} 结果已丢弃（{Reason}） 耗时={ElapsedMs}ms",
                key.Project, key.Environment, discardReason, elapsedMs);
            return EnvironmentInfoRules.Pending().View;
        }

        SaveRecords();
        _logger.LogInformation(
            "环境信息采集结束：{Project}/{Environment} 状态={Status} 失败类别={Error} 未取到组={Partial} 耗时={ElapsedMs}ms",
            key.Project, key.Environment, record!.Status, record.Error ?? "-", string.Join(",", record.Partial), elapsedMs);
        // 复用新鲜度规则把记录转成视图：指纹传记录自身的，必然命中记录分支
        return EnvironmentInfoRules.Evaluate(record, record.Fingerprint, DateTimeOffset.Now).View;
    }

    /// <summary>
    /// 整文件保存。每次都取最新快照：并发完成的采集在此串行，后保存的那次一定包含先完成的采集写进的记录。
    /// 保存失败只由 Store 记 Error，内存记录保留，下次保存时补上。不向外抛。
    /// </summary>
    private void SaveRecords()
    {
        lock (_saveLock)
        {
            EnvironmentInfoRecord[] snapshot;
            lock (_syncLock)
            {
                snapshot = _records.Values.ToArray();
            }
            try
            {
                _store.Save(snapshot);
            }
            catch (Exception ex)
            {
                // Save 约定不抛出，这里不依赖它：万一它内部（比如它的日志器）抛了，也不能带进调用方——
                // 内存记录已经更新，落盘只是尽力而为
                _logger.LogError(ex, "保存环境信息记录时出现异常，本次记录仅保留在内存");
            }
        }
    }

    /// <summary>
    /// 配置热重载后的处理（跑在 ConfigStore 的定时器线程上）：只对**无记录或指纹不同**的环境调 <see cref="Get"/>
    /// 触发后台采集，再清掉已不在配置里的环境记录。
    /// 昨天的成功记录、已满退避的失败记录不在配置变更时重采：Admin 保存一次配置（哪怕只改端口）就会重写
    /// config.json，若对全部环境排队探测，就等同于设计否决的"定时全量采集"，会惊动没人用的库。
    /// 不同步等待、不做数据库工作；异常不得抛回 ConfigStore。
    /// </summary>
    private void OnConfigReloaded()
    {
        try
        {
            ResolvedConfig config = _configStore.GetResolved();
            foreach (KeyValuePair<string, ResolvedProject> project in config.Projects)
            {
                foreach (KeyValuePair<string, ResolvedDatabase> environment in project.Value.Environments)
                {
                    EnvKey key = new(environment.Value.ProjectName, environment.Value.Environment);
                    string fingerprint = EnvironmentInfoRules.Fingerprint(
                        environment.Value.Type, environment.Value.ConnectionString);
                    bool missingOrChanged;
                    lock (_syncLock)
                    {
                        missingOrChanged = !_records.TryGetValue(key, out EnvironmentInfoRecord? record)
                            || !string.Equals(record.Fingerprint, fingerprint, StringComparison.Ordinal);
                    }
                    if (missingOrChanged)
                    {
                        // Get 内部只把采集排入线程池；触发范围已由上面的判定限定
                        Get(project.Key, environment.Key, environment.Value);
                    }
                }
            }

            bool removed = false;
            lock (_syncLock)
            {
                if (_disposed)
                {
                    return;
                }
                foreach (EnvKey stale in _records.Keys.Where(key => FindEnvironment(config, key) is null).ToList())
                {
                    _records.Remove(stale);
                    removed = true;
                }
            }
            if (removed)
            {
                SaveRecords();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "配置热重载后的环境信息刷新失败");
        }
    }

    /// <summary>在给定配置快照里查找环境；已不在配置里返回 null。</summary>
    private static ResolvedDatabase? FindEnvironment(ResolvedConfig config, EnvKey key)
        => config.Projects.TryGetValue(key.Project, out ResolvedProject? project)
            && project.Environments.TryGetValue(key.Environment, out ResolvedDatabase? db)
                ? db
                : null;

    /// <summary>失败记录：没有字段，Error 为失败类别。</summary>
    private static EnvironmentInfoRecord FailureRecord(EnvKey key, string fingerprint, string category) => new()
    {
        Project = key.Project,
        Environment = key.Environment,
        Fingerprint = fingerprint,
        CollectedAt = DateTimeOffset.Now,
        Status = "failed",
        Error = category
    };

    /// <summary>
    /// 把记录文件的日志归到服务自己的类别下。
    /// <see cref="ILogger{TCategoryName}"/> 的协变只在两个类型有继承关系时成立，服务与 Store 互不相关、不能直接传，
    /// 所以把调用原样转发给服务的日志器（记录文件写入失败的 Error 不会因此丢失）。
    /// </summary>
    private sealed class StoreLogger(ILogger logger) : ILogger<EnvironmentInfoStore>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => logger.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => logger.IsEnabled(logLevel);

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => logger.Log(logLevel, eventId, state, exception, formatter);
    }
}
