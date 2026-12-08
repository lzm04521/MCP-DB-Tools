using System.Diagnostics;
using McpDbTools.Server.Configuration;
using McpDbTools.Server.Database;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using DatabaseType = McpDbTools.Server.Configuration.DatabaseType;
using static McpDbTools.Tests.TestSupport;

namespace McpDbTools.Tests;

/// <summary>
/// 环境实际信息采集服务的测试（桩 provider 不连库，全部使用临时目录）。
/// 覆盖设计文档第 6 节：取用时只读内存并立即返回、单飞、并发上限、预算到期与关停取消的区分、
/// 落库前复核、热重载处理，以及记录文件 / 视图 / 日志不含连接串与驱动原始报错。
/// </summary>
public class EnvironmentInfoServiceTests
{
    // ───────── 取用：只读内存记录、立即返回 ─────────

    [Fact]
    public async Task Get_NoRecord_ReturnsPendingThenBackgroundProbeFillsRecord()
    {
        var stub = new ProbeStub(DatabaseType.SqlServer) { Handler = (_, _) => Task.FromResult(SqlServerCore()) };
        using Fixture f = new(Databases(("p", Envs(("e", Env(DatabaseType.SqlServer))))));
        f.CreateService(stub);
        ResolvedDatabase db = f.Resolve("p", "e");

        EnvironmentInfoView first = f.Service.Get("p", "e", db);

        // 立即返回 Pending：无字段、无采集时间
        Assert.Equal(EnvironmentInfoStatus.Pending, first.Status);
        Assert.Empty(first.Facts);
        Assert.Null(first.CollectedAt);
        Assert.Null(first.Error);

        await WaitForProbesAsync(f.ServiceLogger);
        EnvironmentInfoView view = f.Service.Get("p", "e", db);
        Assert.Equal(EnvironmentInfoStatus.Ok, view.Status);
        Assert.Equal("13.0.1601.5", view.Facts["ver"]);
        Assert.NotNull(view.CollectedAt);
        // 当天已采集，之后的取用不再触发
        await AssertNoProbeAsync(stub, 1, "当天已采集后的取用不再触发");
        Assert.Equal(EnvironmentInfoRules.ProbeMaxRows, stub.LastMaxRows);

        KeyValuePair<EnvKey, EnvironmentInfoRecord> saved = Assert.Single(f.LoadRecords());
        Assert.Equal(new EnvKey("p", "e"), saved.Key);
        Assert.Equal("ok", saved.Value.Status);
        Assert.Equal("13.0.1601.5", saved.Value.Facts["ver"]);
    }

    [Fact]
    public async Task Get_ConcurrentCalls_SameEnvironment_ProbesOnce()
    {
        TaskCompletionSource gate = NewGate();
        var stub = new ProbeStub(DatabaseType.SqlServer)
        {
            Handler = async (_, ct) => { await gate.Task.WaitAsync(ct); return SqlServerCore(); }
        };
        using Fixture f = new(Databases(("p", Envs(("e", Env(DatabaseType.SqlServer))))));
        f.CreateService(stub);
        ResolvedDatabase db = f.Resolve("p", "e");
        TaskCompletionSource start = NewGate();

        // 10 个取用同时发出；探测挂在 Handler 里，等它们全部返回后再放行
        Task<EnvironmentInfoView>[] gets = Enumerable.Range(0, 10)
            .Select(_ => Task.Run(async () => { await start.Task; return f.Service.Get("p", "e", db); }))
            .ToArray();
        start.SetResult();
        EnvironmentInfoView[] views = await Task.WhenAll(gets);

        Assert.All(views, view => Assert.Equal(EnvironmentInfoStatus.Pending, view.Status));
        gate.SetResult();
        await WaitForProbesAsync(f.ServiceLogger);

        Assert.Equal(1, stub.Calls);
        Assert.Equal(EnvironmentInfoStatus.Ok, f.Service.Get("p", "e", db).Status);
    }

    [Fact]
    public async Task Get_ArgumentsWithDifferentCase_StoresRecordUnderConfigKey()
    {
        var stub = new ProbeStub(DatabaseType.SqlServer) { Handler = (_, _) => Task.FromResult(SqlServerCore()) };
        // 配置里的键是 "Proj" / "Prod"
        using Fixture f = new(Databases(("Proj", Envs(("Prod", Env(DatabaseType.SqlServer))))));
        f.CreateService(stub);
        ResolvedDatabase db = f.Resolve("Proj", "Prod");

        EnvironmentInfoView view = await f.Service.RefreshAsync("PROJ", "prod", db);

        Assert.Equal(EnvironmentInfoStatus.Ok, view.Status);
        KeyValuePair<EnvKey, EnvironmentInfoRecord> saved = Assert.Single(f.LoadRecords());
        Assert.Equal(new EnvKey("Proj", "Prod"), saved.Key);
        // 按规范键取用命中同一条记录
        Assert.Equal(EnvironmentInfoStatus.Ok, f.Service.Get("Proj", "Prod", db).Status);
    }

    [Fact]
    public async Task Get_StaleCompletedRecord_ShowsRecordAndRefreshesInBackground()
    {
        var stub = new ProbeStub(DatabaseType.SqlServer) { Handler = (_, _) => Task.FromResult(SqlServerCore()) };
        using Fixture f = new(Databases(("p", Envs(("e", Env(DatabaseType.SqlServer))))));
        ResolvedDatabase db = f.Resolve("p", "e");
        // 预置一条昨天的 ok 记录（版本与桩返回的不同）
        f.SeedRecords(SeedRecord(db, DateTimeOffset.Now.AddDays(-1), "ok", facts: ("ver", "12.0.5600.0")));
        f.CreateService(stub);

        EnvironmentInfoView stale = f.Service.Get("p", "e", db);

        // 昨天的记录原样展示（带原采集时间），同时在后台刷新
        Assert.Equal(EnvironmentInfoStatus.Ok, stale.Status);
        Assert.Equal("12.0.5600.0", stale.Facts["ver"]);
        Assert.NotNull(stale.CollectedAt);

        await WaitForProbesAsync(f.ServiceLogger);
        Assert.Equal("13.0.1601.5", f.Service.Get("p", "e", db).Facts["ver"]);
        await AssertNoProbeAsync(stub, 1, "过期记录只刷新一次，后续取用不再探测");
    }

    [Fact]
    public async Task Get_FailedRecordWithinBackoff_DoesNotProbeAgain()
    {
        var stub = new ProbeStub(DatabaseType.SqlServer) { Handler = (_, _) => Task.FromResult(Fail("查询执行错误: syntax error")) };
        using Fixture f = new(Databases(("p", Envs(("e", Env(DatabaseType.SqlServer))))));
        f.CreateService(stub);
        ResolvedDatabase db = f.Resolve("p", "e");

        Assert.Equal(EnvironmentInfoStatus.Pending, f.Service.Get("p", "e", db).Status);
        await WaitForProbesAsync(f.ServiceLogger);

        // 失败后 30 分钟内再取用三次：都返回失败记录，不再探测
        for (int i = 0; i < 3; i++)
        {
            EnvironmentInfoView view = f.Service.Get("p", "e", db);
            Assert.Equal(EnvironmentInfoStatus.Failed, view.Status);
            Assert.Equal("失败", view.Error);
        }
        await AssertNoProbeAsync(stub, 1, "失败退避期内不再探测");
    }

    [Fact]
    public async Task Get_FailedRecordAfterBackoff_ShowsFailureAndRefreshesInBackground()
    {
        var stub = new ProbeStub(DatabaseType.SqlServer) { Handler = (_, _) => Task.FromResult(SqlServerCore()) };
        using Fixture f = new(Databases(("p", Envs(("e", Env(DatabaseType.SqlServer))))));
        ResolvedDatabase db = f.Resolve("p", "e");
        // 预置一条 31 分钟前的失败记录：退避已满
        f.SeedRecords(SeedRecord(db, DateTimeOffset.Now.AddMinutes(-31), "failed", "连不上"));
        f.CreateService(stub);

        EnvironmentInfoView backoffElapsed = f.Service.Get("p", "e", db);

        // 仍返回失败记录，同时在后台重采
        Assert.Equal(EnvironmentInfoStatus.Failed, backoffElapsed.Status);
        Assert.Equal("连不上", backoffElapsed.Error);

        await WaitForProbesAsync(f.ServiceLogger);
        Assert.Equal(EnvironmentInfoStatus.Ok, f.Service.Get("p", "e", db).Status);
        await AssertNoProbeAsync(stub, 1, "退避已满只重采一次");
    }

    [Fact]
    public async Task Get_WhenSaveFails_ReturnsRecordAndDoesNotThrow()
    {
        var stub = new ProbeStub(DatabaseType.SqlServer) { Handler = (_, _) => Task.FromResult(SqlServerCore()) };
        using Fixture f = new(Databases(("p", Envs(("e", Env(DatabaseType.SqlServer))))));
        f.CreateService(stub);
        ResolvedDatabase db = f.Resolve("p", "e");
        File.WriteAllText(f.RecordsPath, "{}");
        using (new FileStream(f.RecordsPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            // 目标文件被独占占用：取用不抛出
            Exception? exception = Record.Exception(() => f.Service.Get("p", "e", db));
            Assert.Null(exception);
            // 等本次采集完整收尾（保存失败发生在结束日志之前）
            await WaitForProbesAsync(f.ServiceLogger);
            Assert.True(f.ServiceLogger.ErrorCount > 0, "保存失败没有上报 Error");

            // 内存记录保留，照常返回
            EnvironmentInfoView view = f.Service.Get("p", "e", db);
            Assert.Equal(EnvironmentInfoStatus.Ok, view.Status);
            Assert.Equal("13.0.1601.5", view.Facts["ver"]);
        }

        // 写入失败不动原文件、不残留临时文件；解除占用后下一次保存补上
        Assert.Equal("{}", File.ReadAllText(f.RecordsPath));
        Assert.Empty(Directory.GetFiles(f.TempDir, "*.tmp"));
        await f.Service.RefreshAsync("p", "e", db);
        Assert.Equal("ok", Assert.Single(f.LoadRecords()).Value.Status);
    }

    // ───────── 立即采集：分组执行与失败分类 ─────────

    [Fact]
    public async Task RefreshAsync_OptionalGroupsFail_ReturnsPartialKeepsCoreFacts()
    {
        const string noPermission = "查询执行错误: ORA-00942: table or view does not exist";
        var stub = new ProbeStub(DatabaseType.Oracle)
        {
            Handler = (sql, _) => Task.FromResult(sql switch
            {
                _ when sql.Contains("DATABASE_ROLE") => Fail(noPermission),   // role
                _ when sql.Contains("V$INSTANCE") => Fail(noPermission),      // instance
                _ when sql.Contains("NLS_CHARACTERSET") => OracleGrants(),
                _ => OracleCore()
            })
        };
        using Fixture f = new(Databases(("p", Envs(("e", Env(DatabaseType.Oracle))))));
        f.CreateService(stub);
        ResolvedDatabase db = f.Resolve("p", "e");

        EnvironmentInfoView view = await f.Service.RefreshAsync("p", "e", db);

        Assert.Equal(EnvironmentInfoStatus.Partial, view.Status);
        Assert.Equal(new[] { "role:无权限", "instance:无权限" }, view.Partial);
        Assert.Null(view.Error);
        Assert.Equal("READ_COMMITTED", view.Facts["iso"]);
        Assert.Equal("y", view.Facts["cs"]);
        Assert.Equal("+08:00", view.Facts["tz"]);
        Assert.Equal("APP_SCHEMA", view.Facts["schema"]);
        Assert.False(view.Facts.ContainsKey("ver"));
        Assert.False(view.Facts.ContainsKey("dbRole"));
        // 可选组失败不短路：四组都执行了
        Assert.Equal(4, stub.Calls);

        EnvironmentInfoRecord saved = Assert.Single(f.LoadRecords()).Value;
        Assert.Equal("partial", saved.Status);
        Assert.Equal(new[] { "role:无权限", "instance:无权限" }, saved.Partial);
    }

    [Fact]
    public async Task RefreshAsync_RequiredGroupFails_ReturnsFailedWithCategory()
    {
        var stub = new ProbeStub(DatabaseType.MySql)
        {
            Handler = (_, _) => Task.FromResult(Fail("查询执行错误: Couldn't connect to server"))
        };
        using Fixture f = new(Databases(("p", Envs(("e", Env(DatabaseType.MySql))))));
        f.CreateService(stub);
        ResolvedDatabase db = f.Resolve("p", "e");

        EnvironmentInfoView view = await f.Service.RefreshAsync("p", "e", db);

        Assert.Equal(EnvironmentInfoStatus.Failed, view.Status);
        Assert.Equal("连不上", view.Error);
        Assert.Empty(view.Facts);
        Assert.NotNull(view.CollectedAt);
        // 必需组失败即短路：iso / grants 没有发出
        Assert.Equal(1, stub.Calls);

        EnvironmentInfoRecord saved = Assert.Single(f.LoadRecords()).Value;
        Assert.Equal("failed", saved.Status);
        Assert.Equal("连不上", saved.Error);
    }

    [Fact]
    public async Task RefreshAsync_ConnectTimeoutCode_MapsToConnectTimeout()
    {
        var stub = new ProbeStub(DatabaseType.SqlServer)
        {
            Handler = (_, _) => Task.FromResult(Fail("连接超时（15 秒）——疑似网络不通", "QUERY_CONNECT_TIMEOUT"))
        };
        using Fixture f = new(Databases(("p", Envs(("e", Env(DatabaseType.SqlServer))))));
        f.CreateService(stub);
        ResolvedDatabase db = f.Resolve("p", "e");

        EnvironmentInfoView view = await f.Service.RefreshAsync("p", "e", db);

        Assert.Equal(EnvironmentInfoStatus.Failed, view.Status);
        Assert.Equal("连接超时", view.Error);
    }

    [Fact]
    public async Task RefreshAsync_MySqlIsoFallsBackToLegacyVariable()
    {
        var stub = new ProbeStub(DatabaseType.MySql)
        {
            Handler = (sql, _) => Task.FromResult(sql switch
            {
                _ when sql.Contains("VERSION()") => MySqlCore(),
                _ when sql.Contains("@@session.transaction_isolation") => Fail("查询执行错误: Unknown system variable 'transaction_isolation'"),
                _ when sql.Contains("@@session.tx_isolation") => MySqlIso(),
                _ => MySqlGrants()
            })
        };
        using Fixture f = new(Databases(("p", Envs(("e", Env(DatabaseType.MySql))))));
        f.CreateService(stub);
        ResolvedDatabase db = f.Resolve("p", "e");

        EnvironmentInfoView view = await f.Service.RefreshAsync("p", "e", db);

        Assert.Equal(EnvironmentInfoStatus.Ok, view.Status);
        Assert.Empty(view.Partial);
        Assert.Equal("READ_COMMITTED", view.Facts["iso"]);
        // 变体按顺序尝试：transaction_isolation 失败后才试 tx_isolation
        Assert.Equal(4, stub.Calls);
        Assert.Contains("@@session.transaction_isolation", stub.SqlLog[1]);
        Assert.Contains("@@session.tx_isolation", stub.SqlLog[2]);
    }

    [Fact]
    public async Task RefreshAsync_BudgetExpires_ReturnsProbeTimeout()
    {
        var stub = new ProbeStub(DatabaseType.SqlServer)
        {
            Handler = async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return SqlServerCore(); }
        };
        using Fixture f = new(Databases(("p", Envs(("e", Env(DatabaseType.SqlServer, connectTimeoutSeconds: 1))))));
        f.CreateService(TimeSpan.FromMilliseconds(300), stub);
        ResolvedDatabase db = f.Resolve("p", "e");
        Assert.Equal(1, db.ConnectTimeoutSeconds);

        Stopwatch stopwatch = Stopwatch.StartNew();
        EnvironmentInfoView view = await f.Service.RefreshAsync("p", "e", db).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(EnvironmentInfoStatus.Failed, view.Status);
        Assert.Equal("采集超时", view.Error);
        Assert.Empty(view.Facts);
        // 总预算 = 建连超时 1 秒 + 语句预算 300ms，到期后才算超时
        Assert.True(stopwatch.Elapsed >= TimeSpan.FromMilliseconds(1300), $"实际耗时 {stopwatch.Elapsed}");
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"超时后应及时返回，实际耗时 {stopwatch.Elapsed}");
    }

    [Fact]
    public async Task RefreshAsync_BudgetExpiresButDriverReportsFailure_StillReturnsProbeTimeout()
    {
        // 驱动把取消报成普通失败（ODP.NET 的 ORA-01013）且自己不抛：预算令牌到期必须优先归类为采集超时
        var stub = new ProbeStub(DatabaseType.SqlServer)
        {
            Handler = async (_, ct) =>
            {
                try
                {
                    await Task.Delay(Timeout.Infinite, ct);
                }
                catch (OperationCanceledException)
                {
                    // 模拟驱动吞掉取消、返回失败结果
                }
                return Fail("查询执行错误: ORA-01013: user requested cancel of current operation");
            }
        };
        using Fixture f = new(Databases(("p", Envs(("e", Env(DatabaseType.SqlServer, connectTimeoutSeconds: 1))))));
        f.CreateService(TimeSpan.FromMilliseconds(300), stub);
        ResolvedDatabase db = f.Resolve("p", "e");

        EnvironmentInfoView view = await f.Service.RefreshAsync("p", "e", db).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(EnvironmentInfoStatus.Failed, view.Status);
        Assert.Equal("采集超时", view.Error);
    }

    [Fact]
    public async Task RefreshAsync_OptionalGroupBudgetExpiresButDriverReportsFailure_StopsAndReturnsProbeTimeout()
    {
        // 可选组（MySQL 的 iso）同样要按预算到期归类：不能被记成 partial（部分取到视同完成、当天不再重采）
        var stub = new ProbeStub(DatabaseType.MySql)
        {
            Handler = async (sql, ct) =>
            {
                if (sql.Contains("VERSION()", StringComparison.Ordinal))
                {
                    return MySqlCore();
                }
                if (sql.Contains("USER_PRIVILEGES", StringComparison.Ordinal))
                {
                    return MySqlGrants();
                }
                try
                {
                    await Task.Delay(Timeout.Infinite, ct);
                }
                catch (OperationCanceledException)
                {
                    // 模拟驱动吞掉取消、返回失败结果
                }
                return Fail("查询执行错误: ORA-01013: user requested cancel of current operation");
            }
        };
        using Fixture f = new(Databases(("p", Envs(("e", Env(DatabaseType.MySql, connectTimeoutSeconds: 1))))));
        f.CreateService(TimeSpan.FromMilliseconds(300), stub);
        ResolvedDatabase db = f.Resolve("p", "e");

        EnvironmentInfoView view = await f.Service.RefreshAsync("p", "e", db).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(EnvironmentInfoStatus.Failed, view.Status);
        Assert.Equal("采集超时", view.Error);
        // core + iso 的第一个变体；后续变体与 grants 不再执行
        Assert.Equal(2, stub.Calls);
        Assert.DoesNotContain(stub.SqlLog, sql => sql.Contains("USER_PRIVILEGES", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Dispose_WhenCancellationCallbackThrows_DoesNotThrow()
    {
        TaskCompletionSource gate = NewGate();
        TaskCompletionSource registered = NewGate();
        var stub = new ProbeStub(DatabaseType.SqlServer)
        {
            Handler = async (_, ct) =>
            {
                // 模拟驱动在取消收尾时抛异常：CancellationTokenSource.Cancel 会把它包成 AggregateException
                ct.Register(() => throw new InvalidOperationException("取消收尾失败"));
                registered.SetResult();
                await gate.Task.WaitAsync(ct);
                return SqlServerCore();
            }
        };
        using Fixture f = new(Databases(("p", Envs(("e", Env(DatabaseType.SqlServer))))));
        f.CreateService(stub);
        ResolvedDatabase db = f.Resolve("p", "e");

        Task<EnvironmentInfoView> refresh = f.Service.RefreshAsync("p", "e", db);
        await registered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Dispose 本身不得抛出：其后各单例的释放（含审计队列排空）不能被取消回调带断
        Exception? exception = Record.Exception(() => f.Service.Dispose());
        Assert.Null(exception);
        Assert.Contains(f.ServiceLogger.Entries, e => e.Level == LogLevel.Error);
        Assert.Equal(EnvironmentInfoStatus.Pending, (await refresh.WaitAsync(TimeSpan.FromSeconds(5))).Status);
    }

    [Fact]
    public async Task RefreshAsync_ProviderThrowsUnexpectedException_ReturnsFailedAndServiceStaysUsable()
    {
        var stub = new ProbeStub(DatabaseType.SqlServer)
        {
            Handler = (_, _) => throw new InvalidOperationException("无法连接 host=10.1.2.3（驱动原始报错，不应进入日志）")
        };
        using Fixture f = new(Databases(("p", Envs(("e", Env(DatabaseType.SqlServer))))));
        f.CreateService(stub);
        ResolvedDatabase db = f.Resolve("p", "e");

        // 取用路径：立即返回 Pending，不抛出
        EnvironmentInfoView pending = f.Service.Get("p", "e", db);
        Assert.Equal(EnvironmentInfoStatus.Pending, pending.Status);
        await WaitForProbesAsync(f.ServiceLogger);
        EnvironmentInfoView afterFailure = f.Service.Get("p", "e", db);
        Assert.Equal(EnvironmentInfoStatus.Failed, afterFailure.Status);
        Assert.Equal("失败", afterFailure.Error);

        // 意外异常的日志含类型名与堆栈：没有 message、没有异常对象（避免把驱动原始报错带出去）
        (LogLevel level, Exception? exception, string message) =
            Assert.Single(f.ServiceLogger.Entries, e => e.Message.Contains("未预期异常"));
        Assert.Contains("InvalidOperationException", message);
        Assert.Contains("堆栈=", message);
        Assert.Null(exception);
        Assert.DoesNotContain("10.1.2.3", message);
        Assert.Equal(LogLevel.Warning, level);

        // 等待路径：返回失败视图，而不是把异常抛给调用方
        EnvironmentInfoView failed = await f.Service.RefreshAsync("p", "e", db);
        Assert.Equal(EnvironmentInfoStatus.Failed, failed.Status);
        Assert.Equal("失败", failed.Error);

        // 换回正常 Handler 再采一次：服务仍然可用
        stub.Handler = (_, _) => Task.FromResult(SqlServerCore());
        EnvironmentInfoView ok = await f.Service.RefreshAsync("p", "e", db);
        Assert.Equal(EnvironmentInfoStatus.Ok, ok.Status);
        Assert.Equal("13.0.1601.5", ok.Facts["ver"]);
    }

    [Fact]
    public async Task RefreshAsync_NeverExceedsParallelCap()
    {
        TaskCompletionSource gate = NewGate();
        var stub = new ProbeStub(DatabaseType.SqlServer)
        {
            Handler = async (_, ct) => { await gate.Task.WaitAsync(ct); return SqlServerCore(); }
        };
        using Fixture f = new(Databases(("p", SameEnvs(6, DatabaseType.SqlServer))));
        f.CreateService(stub);

        // 6 个环境同时采集，Handler 挂起
        Task<EnvironmentInfoView>[] refreshes = Enumerable.Range(1, 6)
            .Select(i => f.Service.RefreshAsync("p", "e" + i, f.Resolve("p", "e" + i)))
            .ToArray();
        await UntilAsync(() => stub.InFlight >= EnvironmentInfoRules.MaxParallelProbes, "占满并发槽位");

        // 第 5、6 个在排队：在途数稳定在上限，从未超过（期望写死 4，避免用常量自身证明常量）
        for (int i = 0; i < 10; i++)
        {
            Assert.Equal(4, stub.InFlight);
            Assert.Equal(4, stub.MaxInFlight);
            await Task.Delay(20);
        }
        Assert.Equal(4, stub.Calls);

        // 放行后 6 个全部完成，排队中的两个才进入
        gate.SetResult();
        EnvironmentInfoView[] views = await Task.WhenAll(refreshes).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.All(views, view => Assert.Equal(EnvironmentInfoStatus.Ok, view.Status));
        Assert.Equal(6, stub.Calls);
        Assert.Equal(4, stub.MaxInFlight);
        // 并发完成的采集各自触发保存：串行落盘后六条记录齐全
        Assert.Equal(
            new[] { "e1", "e2", "e3", "e4", "e5", "e6" },
            f.LoadRecords().Keys.Select(key => key.Environment).OrderBy(name => name, StringComparer.Ordinal));
    }

    // ───────── 配置变更、关停与记录文件 ─────────

    [Fact]
    public async Task RefreshAsync_ConfigChangedDuringProbe_DiscardsResult()
    {
        TaskCompletionSource gate = NewGate();
        var stub = new ProbeStub(DatabaseType.SqlServer)
        {
            Handler = async (_, ct) => { await gate.Task.WaitAsync(ct); return SqlServerCore(); }
        };
        using Fixture f = new(Databases(("p", Envs(("e", Env(DatabaseType.SqlServer))))));
        f.CreateService(stub);
        TaskCompletionSource reloaded = NewGate();
        f.Store.Reloaded += () => reloaded.TrySetResult();
        ResolvedDatabase oldDb = f.Resolve("p", "e");

        Task<EnvironmentInfoView> refresh = f.Service.RefreshAsync("p", "e", oldDb);
        await UntilAsync(() => stub.InFlight == 1, "探测进入挂起点");

        // 采集挂起期间改连接串，等热重载完成
        const string newConnectionString = "Server=stub;Database=y;User Id=u;Password=S3cret!;";
        f.WriteConfig(Databases(("p", Envs(("e", Env(DatabaseType.SqlServer, newConnectionString))))));
        await reloaded.Task.WaitAsync(TimeSpan.FromSeconds(10));
        ResolvedDatabase newDb = f.Resolve("p", "e");
        Assert.NotEqual(oldDb.ConnectionString, newDb.ConnectionString);

        // 放行：旧指纹的采集结果被丢弃，返回 Pending，也没有落库
        gate.SetResult();
        EnvironmentInfoView view = await refresh.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(EnvironmentInfoStatus.Pending, view.Status);
        await WaitForProbesAsync(f.ServiceLogger);
        Assert.Empty(f.LoadRecords());
        await AssertNoProbeAsync(stub, 1, "旧指纹的采集只发一次，丢弃后不自动重发");

        // 放行后的取用仍是 Pending，不是旧库的记录
        Assert.Equal(EnvironmentInfoStatus.Pending, f.Service.Get("p", "e", newDb).Status);
        await WaitForProbesAsync(f.ServiceLogger, 2);
    }

    [Fact]
    public async Task RefreshAsync_WhileConfigFileBecomesInvalid_ResultIsKeptAndEnvCanRefreshAgain()
    {
        TaskCompletionSource gate = NewGate();
        var stub = new ProbeStub(DatabaseType.SqlServer)
        {
            Handler = async (_, ct) => { await gate.Task.WaitAsync(ct); return SqlServerCore(); }
        };
        using Fixture f = new(Databases(("p", Envs(("e", Env(DatabaseType.SqlServer))))));
        f.CreateService(stub);
        int reloaded = 0;
        f.Store.Reloaded += () => reloaded++;
        ResolvedDatabase db = f.Resolve("p", "e");

        Task<EnvironmentInfoView> refresh = f.Service.RefreshAsync("p", "e", db);
        await UntilAsync(() => stub.InFlight == 1, "探测进入挂起点");

        // 采集挂起期间配置被改坏（项目节点为 null）：加载校验拒绝这次重载，旧配置继续生效，Reloaded 不触发
        f.WriteConfig("""{"databases":{"p":null}}""");
        await UntilAsync(() => f.StoreLogger.Count("配置热重载失败") == 1, "热重载被拒绝");

        // 放行：配置没变，复核通过，结果照常落库
        gate.SetResult();
        EnvironmentInfoView view = await refresh.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(EnvironmentInfoStatus.Ok, view.Status);
        Assert.Equal(0, reloaded);
        await WaitForProbesAsync(f.ServiceLogger);
        Assert.Equal("ok", Assert.Single(f.LoadRecords()).Value.Status);

        // 环境仍可再次采集：没有留下摘不掉的在途项
        EnvironmentInfoView again = await f.Service.RefreshAsync("p", "e", db).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(EnvironmentInfoStatus.Ok, again.Status);
        Assert.Equal(2, stub.Calls);
    }

    [Fact]
    public async Task Dispose_DuringInFlightProbe_DiscardsResultAndKeepsPreviousRecord()
    {
        TaskCompletionSource gate = NewGate();
        var stub = new ProbeStub(DatabaseType.SqlServer)
        {
            Handler = async (_, ct) => { await gate.Task.WaitAsync(ct); return SqlServerCore(); }
        };
        using Fixture f = new(Databases(("p", Envs(("e", Env(DatabaseType.SqlServer))))));
        ResolvedDatabase db = f.Resolve("p", "e");
        // 预置一条昨天的 ok 记录
        DateTimeOffset seededAt = DateTimeOffset.Now.AddDays(-1);
        f.SeedRecords(SeedRecord(db, seededAt, "ok", facts: ("ver", "12.0.5600.0")));
        f.CreateService(stub);

        Task<EnvironmentInfoView> refresh = f.Service.RefreshAsync("p", "e", db);
        await UntilAsync(() => stub.InFlight == 1, "探测进入挂起点");
        f.Service.Dispose();
        EnvironmentInfoView view = await refresh.WaitAsync(TimeSpan.FromSeconds(5));

        // 等待方拿到 Pending；原有记录没有被新结果覆盖、也没有被改成失败
        Assert.Equal(EnvironmentInfoStatus.Pending, view.Status);
        EnvironmentInfoRecord saved = Assert.Single(f.LoadRecords()).Value;
        Assert.Equal("ok", saved.Status);
        Assert.Equal(seededAt, saved.CollectedAt);
        Assert.Equal("12.0.5600.0", saved.Facts["ver"]);
        await UntilAsync(() => stub.InFlight == 0, "被取消的探测退出");
    }

    [Fact]
    public async Task Dispose_WithQueuedProbes_CancelsThemAllAndWritesNothing()
    {
        TaskCompletionSource gate = NewGate();
        var stub = new ProbeStub(DatabaseType.SqlServer)
        {
            Handler = async (_, ct) => { await gate.Task.WaitAsync(ct); return SqlServerCore(); }
        };
        using Fixture f = new(Databases(("p", SameEnvs(6, DatabaseType.SqlServer))));
        f.CreateService(stub);

        // 4 个占满槽位、2 个在排队时关停：6 个等待方都拿到 Pending，排队中的没有发出语句
        Task<EnvironmentInfoView>[] refreshes = Enumerable.Range(1, 6)
            .Select(i => f.Service.RefreshAsync("p", "e" + i, f.Resolve("p", "e" + i)))
            .ToArray();
        await UntilAsync(() => stub.InFlight >= EnvironmentInfoRules.MaxParallelProbes, "占满并发槽位");
        f.Service.Dispose();
        EnvironmentInfoView[] views = await Task.WhenAll(refreshes).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.All(views, view => Assert.Equal(EnvironmentInfoStatus.Pending, view.Status));
        Assert.Equal(EnvironmentInfoRules.MaxParallelProbes, stub.Calls);
        Assert.False(File.Exists(f.RecordsPath));
        await UntilAsync(() => stub.InFlight == 0, "被取消的探测退出");
    }

    [Fact]
    public async Task Calls_AfterDispose_ReturnPendingAndDoNotProbe()
    {
        var stub = new ProbeStub(DatabaseType.SqlServer) { Handler = (_, _) => Task.FromResult(SqlServerCore()) };
        using Fixture f = new(Databases(("p", Envs(("e", Env(DatabaseType.SqlServer))))));
        f.CreateService(stub);
        ResolvedDatabase db = f.Resolve("p", "e");
        f.Service.Dispose();

        EnvironmentInfoView view = f.Service.Get("p", "e", db);
        EnvironmentInfoView refreshed = await f.Service.RefreshAsync("p", "e", db);

        Assert.Equal(EnvironmentInfoStatus.Pending, view.Status);
        Assert.Equal(EnvironmentInfoStatus.Pending, refreshed.Status);
        await AssertNoProbeAsync(stub, 0, "释放后不再探测");
    }

    [Fact]
    public async Task OnConfigReloaded_WhileConfigFileGone_KeepsRecords()
    {
        var stub = new ProbeStub(DatabaseType.SqlServer) { Handler = (_, _) => Task.FromResult(SqlServerCore()) };
        using Fixture f = new(Databases(("p", Envs(("e", Env(DatabaseType.SqlServer))))));
        f.CreateService(stub);
        ResolvedDatabase db = f.Resolve("p", "e");
        EnvironmentInfoView ok = await f.Service.RefreshAsync("p", "e", db).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(EnvironmentInfoStatus.Ok, ok.Status);
        int reloaded = 0;
        f.Store.Reloaded += () => reloaded++;

        // 变更事件之后的去抖窗口内文件被移走：重载保持旧快照、不触发 Reloaded，记录不会被当成已删除的环境清掉
        f.WriteConfig(Databases(("p", Envs(("e", Env(DatabaseType.SqlServer))))));
        File.Delete(f.ConfigPath);
        await UntilAsync(() => f.StoreLogger.Count("保持当前配置继续运行") == 1, "重载看到文件不在");

        Assert.Equal(0, reloaded);
        Assert.Equal("ok", Assert.Single(f.LoadRecords()).Value.Status);
        Assert.Equal(EnvironmentInfoStatus.Ok, f.Service.Get("p", "e", db).Status);
    }

    [Fact]
    public async Task OnConfigReloaded_RefreshesChangedEnv_AndPrunesRemovedEnv()
    {
        var sqlServer = new ProbeStub(DatabaseType.SqlServer) { Handler = (_, _) => Task.FromResult(SqlServerCore()) };
        var mySql = new ProbeStub(DatabaseType.MySql)
        {
            Handler = (sql, _) => Task.FromResult(sql switch
            {
                _ when sql.Contains("VERSION()") => MySqlCore(),
                _ when sql.Contains("USER_PRIVILEGES") => MySqlGrants(),
                _ => MySqlIso()
            })
        };
        var postgreSql = new ProbeStub(DatabaseType.PostgreSql) { Handler = (_, _) => Task.FromResult(PostgreSqlCore()) };
        // 三个环境各用一种库类型：同类型的桩只有一个实例，按类型才能区分探测发给了谁
        const string e2Old = "Server=stub;Database=x2;User Id=u;Password=S3cret!;";
        const string e2New = "Server=stub;Database=y2;User Id=u;Password=S3cret!;";
        using Fixture f = new(Databases(("p", Envs(
            ("e1", Env(DatabaseType.SqlServer)),
            ("e2", Env(DatabaseType.MySql, e2Old)),
            ("e3", Env(DatabaseType.PostgreSql))))));
        // 预置三条今天的 ok 记录
        f.SeedRecords(
            SeedRecord(f.Resolve("p", "e1"), DateTimeOffset.Now, "ok"),
            SeedRecord(f.Resolve("p", "e2"), DateTimeOffset.Now, "ok"),
            SeedRecord(f.Resolve("p", "e3"), DateTimeOffset.Now, "ok"));
        f.CreateService(sqlServer, mySql, postgreSql);
        TaskCompletionSource reloaded = NewGate();
        f.Store.Reloaded += () => reloaded.TrySetResult();

        // 配置变更：e1 不变；e2 改连接串；e3 删除
        f.WriteConfig(Databases(("p", Envs(
            ("e1", Env(DatabaseType.SqlServer)),
            ("e2", Env(DatabaseType.MySql, e2New))))));
        await reloaded.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // 只对 e2 探测一次
        await WaitForProbesAsync(f.ServiceLogger);
        Assert.Equal(0, sqlServer.Calls);
        Assert.Equal(0, postgreSql.Calls);
        Assert.Single(mySql.SqlLog, sql => sql.Contains("VERSION()"));
        Assert.Equal(3, mySql.Calls);

        // 记录只剩 e1、e2；e2 是新连接配置的记录
        Dictionary<EnvKey, EnvironmentInfoRecord> saved = f.LoadRecords();
        Assert.Equal(new[] { "e1", "e2" }, saved.Keys.Select(k => k.Environment).OrderBy(k => k, StringComparer.Ordinal));
        Assert.Equal(EnvironmentInfoRules.Fingerprint(DatabaseType.MySql, f.Resolve("p", "e2").ConnectionString), saved[new EnvKey("p", "e2")].Fingerprint);
    }

    [Fact]
    public async Task OnConfigReloaded_ProbesOnlyMissingOrFingerprintChangedEnvironments()
    {
        var sqlServer = new ProbeStub(DatabaseType.SqlServer) { Handler = (_, _) => Task.FromResult(SqlServerCore()) };
        var mySql = new ProbeStub(DatabaseType.MySql)
        {
            Handler = (sql, _) => Task.FromResult(sql switch
            {
                _ when sql.Contains("VERSION()") => MySqlCore(),
                _ when sql.Contains("USER_PRIVILEGES") => MySqlGrants(),
                _ => MySqlIso()
            })
        };
        var postgreSql = new ProbeStub(DatabaseType.PostgreSql) { Handler = (_, _) => Task.FromResult(PostgreSqlCore()) };
        var oracle = new ProbeStub(DatabaseType.Oracle) { Handler = (_, _) => Task.FromResult(OracleCore()) };
        using Fixture f = new(Databases(("p", Envs(
            ("e1", Env(DatabaseType.SqlServer)),
            ("e2", Env(DatabaseType.MySql)),
            ("e3", Env(DatabaseType.PostgreSql)),
            ("e4", Env(DatabaseType.Oracle))))));
        // e1：昨天的 ok（指纹未变）→ 不探测；e2：31 分钟前的失败（指纹未变）→ 不探测；
        // e3：无记录 → 探测；e4：昨天的 ok 但指纹不同 → 探测
        EnvironmentInfoRecord staleFingerprint = SeedRecord(f.Resolve("p", "e4"), DateTimeOffset.Now.AddDays(-1), "ok");
        staleFingerprint.Fingerprint = EnvironmentInfoRules.Fingerprint(DatabaseType.Oracle, "Server=stub;Database=old;");
        f.SeedRecords(
            SeedRecord(f.Resolve("p", "e1"), DateTimeOffset.Now.AddDays(-1), "ok"),
            SeedRecord(f.Resolve("p", "e2"), DateTimeOffset.Now.AddMinutes(-31), "failed", "连不上"),
            staleFingerprint);
        f.CreateService(sqlServer, mySql, postgreSql, oracle);
        TaskCompletionSource reloaded = NewGate();
        f.Store.Reloaded += () => reloaded.TrySetResult();

        // 内容不变的热重载（Admin 只改端口/保留天数等也会走到这里）
        f.WriteConfig(Databases(("p", Envs(
            ("e1", Env(DatabaseType.SqlServer)),
            ("e2", Env(DatabaseType.MySql)),
            ("e3", Env(DatabaseType.PostgreSql)),
            ("e4", Env(DatabaseType.Oracle))))));
        await reloaded.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // 只有 e3、e4 各探测一次
        await WaitForProbesAsync(f.ServiceLogger, 2);
        Assert.Equal(1, postgreSql.Calls);
        Assert.Equal(
            EnvironmentProbeDialects.Groups(DatabaseType.Oracle).Sum(group => group.SqlVariants.Count),
            oracle.Calls);
        await AssertNoProbeAsync(sqlServer, 0, "昨天的记录指纹未变，热重载不探测");
        await AssertNoProbeAsync(mySql, 0, "失败且已满退避的记录指纹未变，热重载不探测");

        // e1、e2 的原记录保留
        Dictionary<EnvKey, EnvironmentInfoRecord> saved = f.LoadRecords();
        Assert.Equal("ok", saved[new EnvKey("p", "e1")].Status);
        Assert.Equal("failed", saved[new EnvKey("p", "e2")].Status);
    }

    // ───────── 不泄漏 ─────────

    [Fact]
    public async Task RecordsAndView_ContainNoSecretsOrRawError()
    {
        const string rawError = "查询执行错误: Unable to connect to any of the specified MySQL hosts. 10.1.2.3";
        var stub = new ProbeStub(DatabaseType.MySql) { Handler = (_, _) => Task.FromResult(Fail(rawError)) };
        using Fixture f = new(Databases(("p", Envs(("e", Env(DatabaseType.MySql))))));
        f.CreateService(stub);
        ResolvedDatabase db = f.Resolve("p", "e");
        // 前置条件：最终连接串里确实带着密码，下面的"不含"断言不是空转
        Assert.Contains("S3cret", db.ConnectionString);

        EnvironmentInfoView view = await f.Service.RefreshAsync("p", "e", db);

        // 视图只给类别，不给驱动原始报错
        Assert.Equal(EnvironmentInfoStatus.Failed, view.Status);
        Assert.Equal("连不上", view.Error);
        string file = File.ReadAllText(f.RecordsPath);
        Assert.Contains("\"status\": \"failed\"", file);
        Assert.DoesNotContain("S3cret", file);
        Assert.DoesNotContain("10.1.2.3", file);
        // 日志同样不含
        Assert.NotEmpty(f.ServiceLogger.Entries);
        Assert.All(f.ServiceLogger.Entries, entry =>
        {
            Assert.DoesNotContain("S3cret", entry.Message);
            Assert.DoesNotContain("10.1.2.3", entry.Message);
        });
    }

    // ───────── 日志写不进去 ─────────
    // 文件日志器直接写日志文件，日志文件被占用、磁盘满、无写权限时都写不进去；它自身不抛（FileLogger.Log 内兜底）。
    // 以下用例注入真实的、写不进去的文件日志器：后台采集任务不得以故障结束、在途项必须摘除、临时文件必须清理。

    [Fact]
    public async Task RefreshAsync_WhenLogUnwritable_UnexpectedExceptionReturnsFailedAndInFlightEntryIsReleased()
    {
        TaskCompletionSource gate = NewGate();
        var stub = new ProbeStub(DatabaseType.SqlServer)
        {
            Handler = async (_, ct) =>
            {
                await gate.Task.WaitAsync(ct);
                throw new InvalidOperationException("无法连接 host=10.1.2.3（驱动原始报错，不应进入日志）");
            }
        };
        using Fixture f = new(Databases(("p", Envs(("e", Env(DatabaseType.SqlServer))))));
        f.LoggerOverride = TestSupport.CreateDegradedFileLogger<EnvironmentInfoService>(Path.Combine(f.TempDir, "logs"));
        f.CreateService(stub);
        ResolvedDatabase db = f.Resolve("p", "e");

        // 取用路径不抛出，并由它发起后台采集；随后的 RefreshAsync 复用在途的那一个（门放开前只发出过一个探测），
        // 所以下面 await 到的就是 Get 发起的那个没人等待的后台任务
        EnvironmentInfoView pending = f.Service.Get("p", "e", db);
        Assert.Equal(EnvironmentInfoStatus.Pending, pending.Status);
        Task<EnvironmentInfoView> refresh = f.Service.RefreshAsync("p", "e", db);
        await UntilAsync(() => stub.InFlight == 1, "探测进入挂起点");
        Assert.Equal(1, stub.Calls);

        // 放行：探测抛出意外异常、日志写不进去 → 后台任务仍正常结束，等待方拿到失败视图而不是异常
        gate.SetResult();
        EnvironmentInfoView failed = await refresh.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(EnvironmentInfoStatus.Failed, failed.Status);
        Assert.Equal("失败", failed.Error);
        Assert.Equal("failed", Assert.Single(f.LoadRecords()).Value.Status);

        // 换回正常 Handler 再采一次 → Ok：在途项没有被上一次的异常卡住
        stub.Handler = (_, _) => Task.FromResult(SqlServerCore());
        EnvironmentInfoView ok = await f.Service.RefreshAsync("p", "e", db).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(EnvironmentInfoStatus.Ok, ok.Status);
        Assert.Equal("13.0.1601.5", ok.Facts["ver"]);
    }

    [Fact]
    public async Task RefreshAsync_WhenSaveFailsAndLogUnwritable_RetainsRecordInMemoryAndCleansTempFile()
    {
        var stub = new ProbeStub(DatabaseType.SqlServer) { Handler = (_, _) => Task.FromResult(SqlServerCore()) };
        using Fixture f = new(Databases(("p", Envs(("e", Env(DatabaseType.SqlServer))))));
        f.LoggerOverride = TestSupport.CreateDegradedFileLogger<EnvironmentInfoService>(Path.Combine(f.TempDir, "logs"));
        f.CreateService(stub);
        ResolvedDatabase db = f.Resolve("p", "e");
        File.WriteAllText(f.RecordsPath, "{}");
        using (new FileStream(f.RecordsPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            // 记录文件写不进去、失败又报不出去：采集照常完成，不向外抛
            EnvironmentInfoView view = await f.Service.RefreshAsync("p", "e", db).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(EnvironmentInfoStatus.Ok, view.Status);

            // 已写进内存的记录保留；临时文件已清理
            Assert.Equal("13.0.1601.5", f.Service.Get("p", "e", db).Facts["ver"]);
            Assert.Empty(Directory.GetFiles(f.TempDir, "*.tmp"));
        }

        // 原文件没动
        Assert.Equal("{}", File.ReadAllText(f.RecordsPath));

        // 解除占用后的下一次保存把内存里的记录补上
        await f.Service.RefreshAsync("p", "e", db).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("ok", Assert.Single(f.LoadRecords()).Value.Status);
    }

    [Fact]
    public async Task Dispose_DuringInFlightProbe_WhenLogUnwritable_ReturnsPendingWithoutThrowing()
    {
        TaskCompletionSource gate = NewGate();
        var stub = new ProbeStub(DatabaseType.SqlServer)
        {
            Handler = async (_, ct) => { await gate.Task.WaitAsync(ct); return SqlServerCore(); }
        };
        using Fixture f = new(Databases(("p", Envs(("e", Env(DatabaseType.SqlServer))))));
        f.LoggerOverride = TestSupport.CreateDegradedFileLogger<EnvironmentInfoService>(Path.Combine(f.TempDir, "logs"));
        f.CreateService(stub);
        ResolvedDatabase db = f.Resolve("p", "e");
        Task<EnvironmentInfoView> refresh = f.Service.RefreshAsync("p", "e", db);
        await UntilAsync(() => stub.InFlight == 1, "探测进入挂起点");

        // 关停取消走的是"丢弃 + 记一条 Information"：日志写不进去也不能让等待方吃到异常
        f.Service.Dispose();
        EnvironmentInfoView view = await refresh.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(EnvironmentInfoStatus.Pending, view.Status);
        Assert.False(File.Exists(f.RecordsPath));
        await UntilAsync(() => stub.InFlight == 0, "被取消的探测退出");
    }

    [Fact]
    public async Task CreateService_WhenRecordFileCorruptedAndLogUnwritable_StartsAndProbesNormally()
    {
        var stub = new ProbeStub(DatabaseType.SqlServer) { Handler = (_, _) => Task.FromResult(SqlServerCore()) };
        using Fixture f = new(Databases(("p", Envs(("e", Env(DatabaseType.SqlServer))))));
        ResolvedDatabase db = f.Resolve("p", "e");
        // 记录文件损坏、失败又报不出去：记录文件是可再生的缓存，解析失败按空记录处理，不能阻止服务启动
        File.WriteAllText(f.RecordsPath, "{ not json");
        f.LoggerOverride = TestSupport.CreateDegradedFileLogger<EnvironmentInfoService>(Path.Combine(f.TempDir, "logs"));

        f.CreateService(stub);

        EnvironmentInfoView view = await f.Service.RefreshAsync("p", "e", db).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(EnvironmentInfoStatus.Ok, view.Status);
        Assert.Equal("ok", Assert.Single(f.LoadRecords()).Value.Status);
    }

    // ───────── 只读快照：不触发采集（Admin 页面展示用） ─────────

    [Fact]
    public async Task Snapshot_NoRecord_IsPendingNotInFlight_AndDoesNotProbe()
    {
        var stub = new ProbeStub(DatabaseType.SqlServer) { Handler = (_, _) => Task.FromResult(SqlServerCore()) };
        using Fixture f = new(Databases(("p", Envs(("e", Env(DatabaseType.SqlServer))))));
        f.CreateService(stub);

        var snapshot = f.Service.Snapshot();

        KeyValuePair<EnvKey, (DatabaseType Type, EnvironmentInfoView View, bool InFlight)> entry = Assert.Single(snapshot);
        Assert.Equal(new EnvKey("p", "e"), entry.Key);
        Assert.Equal(DatabaseType.SqlServer, entry.Value.Type);
        Assert.Equal(EnvironmentInfoStatus.Pending, entry.Value.View.Status);
        Assert.Empty(entry.Value.View.Facts);
        Assert.Null(entry.Value.View.CollectedAt);
        Assert.False(entry.Value.InFlight);
        await AssertNoProbeAsync(stub, 0, "只读快照不触发采集");
        Assert.False(File.Exists(f.RecordsPath));
    }

    [Fact]
    public async Task Snapshot_OkRecordToday_ReturnsRecordWithoutProbing()
    {
        var stub = new ProbeStub(DatabaseType.SqlServer) { Handler = (_, _) => Task.FromResult(SqlServerCore()) };
        using Fixture f = new(Databases(("p", Envs(("e", Env(DatabaseType.SqlServer))))));
        f.SeedRecords(SeedRecord(f.Resolve("p", "e"), DateTimeOffset.Now, "ok", null,
            ("ver", "13.0.1601.5"), ("iso", "READ_COMMITTED")));
        f.CreateService(stub);

        (DatabaseType Type, EnvironmentInfoView View, bool InFlight) entry = f.Service.Snapshot()[new EnvKey("p", "e")];

        Assert.Equal(EnvironmentInfoStatus.Ok, entry.View.Status);
        Assert.Equal("13.0.1601.5", entry.View.Facts["ver"]);
        Assert.Equal("READ_COMMITTED", entry.View.Facts["iso"]);
        Assert.False(entry.InFlight);
        await AssertNoProbeAsync(stub, 0, "当天已采集的环境不重采");
    }

    [Fact]
    public async Task Snapshot_FingerprintMismatch_PendingWithoutOldFacts_AndDoesNotProbe()
    {
        var stub = new ProbeStub(DatabaseType.SqlServer) { Handler = (_, _) => Task.FromResult(SqlServerCore()) };
        using Fixture f = new(Databases(("p", Envs(("e", Env(DatabaseType.SqlServer))))));
        // 记录的指纹与环境当前配置对不上 = 连接串改过之后还没重采
        f.SeedRecords(new EnvironmentInfoRecord
        {
            Project = "p",
            Environment = "e",
            Fingerprint = "0123456789abcdef",
            CollectedAt = DateTimeOffset.Now,
            Status = "ok",
            Facts = new Dictionary<string, string>(StringComparer.Ordinal) { ["ver"] = "13.0.1601.5" }
        });
        f.CreateService(stub);

        (DatabaseType Type, EnvironmentInfoView View, bool InFlight) entry = f.Service.Snapshot()[new EnvKey("p", "e")];

        Assert.Equal(EnvironmentInfoStatus.Pending, entry.View.Status);
        Assert.Empty(entry.View.Facts);
        Assert.Null(entry.View.CollectedAt);
        Assert.False(entry.InFlight);
        // 新鲜度判定在这里会要求重采，快照也不得发起
        await AssertNoProbeAsync(stub, 0, "指纹不同时快照也不触发采集");
    }

    [Fact]
    public async Task Snapshot_WhileProbeInFlight_ReportsInFlight_ThenUpdatesWhenDone()
    {
        TaskCompletionSource gate = NewGate();
        var stub = new ProbeStub(DatabaseType.SqlServer)
        {
            Handler = async (_, ct) => { await gate.Task.WaitAsync(ct); return SqlServerCore(); }
        };
        using Fixture f = new(Databases(("p", Envs(("e", Env(DatabaseType.SqlServer))))));
        f.CreateService(stub);
        ResolvedDatabase db = f.Resolve("p", "e");
        EnvKey key = new("p", "e");

        Assert.False(f.Service.Snapshot()[key].InFlight);
        _ = f.Service.Get("p", "e", db); // 模拟别的触发点（agent 取用 / 配置变更）发起采集
        await UntilAsync(() => stub.InFlight == 1, "探测进入挂起点");
        (DatabaseType Type, EnvironmentInfoView View, bool InFlight) during = f.Service.Snapshot()[key];
        Assert.True(during.InFlight);
        Assert.Equal(EnvironmentInfoStatus.Pending, during.View.Status);

        gate.SetResult();
        await WaitForProbesAsync(f.ServiceLogger);

        (DatabaseType Type, EnvironmentInfoView View, bool InFlight) after = f.Service.Snapshot()[key];
        Assert.False(after.InFlight);
        Assert.Equal(EnvironmentInfoStatus.Ok, after.View.Status);
        Assert.Equal("13.0.1601.5", after.View.Facts["ver"]);
    }

    [Fact]
    public void Snapshot_IgnoresRecordsOfEnvironmentsNotInConfig()
    {
        using Fixture f = new(Databases(("p", Envs(("e", Env(DatabaseType.SqlServer))))));
        f.SeedRecords(new EnvironmentInfoRecord
        {
            Project = "p",
            Environment = "removed",
            Fingerprint = "0123456789abcdef",
            CollectedAt = DateTimeOffset.Now,
            Status = "ok"
        });
        f.CreateService();

        var snapshot = f.Service.Snapshot();

        Assert.Equal(new EnvKey("p", "e"), Assert.Single(snapshot).Key);
    }

    // ───────── 测试环境 ─────────

    /// <summary>
    /// 单个测试的运行环境：临时目录里的 config.json 与 env-info.json、ConfigStore，
    /// 以及用桩 provider 构造的采集服务。共享的配置/行/时序工具见 <see cref="TestSupport"/>。
    /// </summary>
    private sealed class Fixture : IDisposable
    {
        public string TempDir { get; } = Path.Combine(Path.GetTempPath(), "mcpdbenvinfo-" + Guid.NewGuid().ToString("N"));
        public string ConfigPath => Path.Combine(TempDir, "config.json");
        public string RecordsPath => Path.Combine(TempDir, "env-info.json");
        public CapturingLogger<EnvironmentInfoService> ServiceLogger { get; } = new();

        /// <summary>ConfigStore 的日志器：用例靠它等待「热重载被拒绝」「重载时文件不在」这类结果。</summary>
        public CapturingLogger<ConfigStore> StoreLogger { get; } = new();

        /// <summary>覆盖服务使用的日志器（默认用 <see cref="ServiceLogger"/>），用于注入写不进去的真实文件日志器。</summary>
        public ILogger<EnvironmentInfoService>? LoggerOverride { get; set; }
        public ConfigStore Store { get; }
        public EnvironmentInfoService Service { get; private set; } = null!;

        public Fixture(string databasesJson)
        {
            Directory.CreateDirectory(TempDir);
            WriteConfig(databasesJson);
            Store = new ConfigStore(StoreLogger, Options.Create(new ConfigStoreOptions { ConfigPath = ConfigPath }));
        }

        public void WriteConfig(string databasesJson) => File.WriteAllText(ConfigPath, databasesJson);

        /// <summary>预置记录文件；必须在 <see cref="CreateService(TimeSpan?, ProbeStub[])"/> 之前（服务构造时读入）。</summary>
        public void SeedRecords(params EnvironmentInfoRecord[] records)
            => TestSupport.SeedRecords(RecordsPath, records);

        public EnvironmentInfoService CreateService(params ProbeStub[] stubs) => CreateService(null, stubs);

        /// <summary>statementBudget 为空走公开构造（语句预算 15 秒），否则走可缩短预算的 internal 构造。</summary>
        public EnvironmentInfoService CreateService(TimeSpan? statementBudget, params ProbeStub[] stubs)
        {
            var factory = new DatabaseProviderFactory(stubs.ToDictionary(s => s.DatabaseType, s => (IDatabaseProvider)s));
            var options = Options.Create(new ConfigStoreOptions { ConfigPath = ConfigPath });
            ILogger<EnvironmentInfoService> logger = LoggerOverride ?? ServiceLogger;
            Service = statementBudget is null
                ? new EnvironmentInfoService(Store, factory, options, logger)
                : new EnvironmentInfoService(Store, factory, options, logger, statementBudget.Value);
            return Service;
        }

        public ResolvedDatabase Resolve(string project, string environment)
            => Store.GetResolved().Projects[project].Environments[environment];

        /// <summary>不经服务直接读记录文件，断言落盘内容。</summary>
        public Dictionary<EnvKey, EnvironmentInfoRecord> LoadRecords()
            => TestSupport.LoadRecords(RecordsPath);

        public void Dispose()
        {
            Service?.Dispose();
            Store.Dispose();
            try { Directory.Delete(TempDir, recursive: true); } catch { /* 测试清理 */ }
        }
    }
}
