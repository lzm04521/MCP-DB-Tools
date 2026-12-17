using System.Collections;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using McpDbTools.Server.Configuration;
using McpDbTools.Server.Database;
using Microsoft.Extensions.Logging;
using DatabaseType = McpDbTools.Server.Configuration.DatabaseType;

namespace McpDbTools.Tests;

/// <summary>脚本里的一步：一条命令执行时该做什么。</summary>
internal enum FakeStep
{
    /// <summary>正常完成：读路径返回一行一列（c=1）的 reader，写路径返回受影响 1 行。</summary>
    Reader,

    /// <summary>抛普通 DbException（不是取消）。</summary>
    PlainError,

    /// <summary>抛"驱动报告取消"的 DbException。Gate 非空时先在栅栏上等齐再抛。</summary>
    CancelError,

    /// <summary>等到令牌被取消（最多 10 秒）后抛"驱动报告取消"的 DbException——模拟 ODP.NET 在令牌取消后的报法。</summary>
    CancelWhenTokenCanceled,

    /// <summary>先等 <see cref="ScriptedProvider.Delay"/>，再抛"驱动报告取消"的 DbException。Gate 非空时先在栅栏上等齐。</summary>
    CancelErrorAfterDelay
}

/// <summary>驱动把"语句被取消"报告成的 DbException（如 ODP.NET 的 ORA-01013）。ScriptedProvider 只把它当取消。</summary>
internal sealed class FakeCancelException(string message) : DbException(message);

/// <summary>与取消无关的驱动报错。</summary>
internal sealed class FakePlainException(string message) : DbException(message);

/// <summary>
/// 按脚本执行的 provider：每条命令执行时向脚本要一步。脚本按（第几个连接，该连接上第几条命令）取步，
/// 既能表达"首条命令失败、重试成功"，也能表达"每个连接的首条命令都失败"。
/// DatabaseType 用 MySql：Oracle 的单表元数据要求先解析归属，测不到段循环。
/// 用短路 fake ADO.NET 走基类真实执行路径（思路同 ProviderSchemaPlaceholderTests）。
/// </summary>
internal sealed class ScriptedProvider : DatabaseProviderBase
{
    public const string CancelMessage = "ORA-01013: user requested cancel of current operation";
    public const string PlainMessage = "ORA-00942: table or view does not exist";

    /// <summary>等令牌的上限：令牌迟迟不取消时也抛取消异常，不让用例挂死。</summary>
    private static readonly TimeSpan TokenWaitLimit = TimeSpan.FromSeconds(10);

    private readonly Func<int, int, FakeStep> _script;
    private int _connections;
    private int _attempts;
    private int _discarded;

    public ScriptedProvider(ILogger logger, Func<int, int, FakeStep> script)
        : base(logger)
    {
        _script = script;
    }

    public override DatabaseType DatabaseType => DatabaseType.MySql;

    /// <summary>已执行的命令数（每次尝试至少执行一条）。</summary>
    public int Attempts => Volatile.Read(ref _attempts);

    public int ConnectionsCreated => Volatile.Read(ref _connections);

    /// <summary>被丢弃的连接数（DiscardConnection 调用次数）。</summary>
    public int Discarded => Volatile.Read(ref _discarded);

    /// <summary>非空时，取消类步骤（CancelError / CancelErrorAfterDelay）抛之前先在栅栏上等齐，用来让并发请求同时失败。</summary>
    public Barrier? Gate { get; set; }

    /// <summary>CancelErrorAfterDelay 的等待时长。</summary>
    public TimeSpan Delay { get; set; } = TimeSpan.Zero;

    /// <summary>每条命令开始执行时回调（取步之后、执行之前）。</summary>
    public Action? OnExecuting { get; set; }

    /// <summary>DiscardConnection 计数之后回调。</summary>
    public Action? OnDiscard { get; set; }

    /// <summary>非空时，该序号的连接在打开时抛普通 DbException（模拟建连失败）。</summary>
    public int? FailOpenFor { get; set; }

    /// <summary>非空时，该序号的连接在关闭（归还连接池）时抛普通 DbException——坏会话最容易在归还时报错。</summary>
    public int? FailCloseFor { get; set; }

    /// <summary>归还时报的不是 DbException（而是 InvalidOperationException 之类），用来验静默释放不挑异常类型。</summary>
    public bool CloseFailureIsNotDbError { get; set; }

    /// <summary>最近一次出错的命令所在的连接。</summary>
    public DbConnection? LastFailing { get; private set; }

    /// <summary>最近一次被丢弃的连接。</summary>
    public DbConnection? LastDiscarded { get; private set; }

    internal override bool IsCancelError(DbException ex) => ex is FakeCancelException;

    protected internal override void DiscardConnection(DbConnection conn)
    {
        LastDiscarded = conn;
        Interlocked.Increment(ref _discarded);
        OnDiscard?.Invoke();
    }

    protected override DbConnection CreateConnection(string connectionString)
        => new ScriptedConnection(this, Interlocked.Increment(ref _connections) - 1);

    /// <summary>取脚本里的下一步；计数并触发 OnExecuting。</summary>
    internal FakeStep Begin(int connectionIndex, int commandIndex)
    {
        Interlocked.Increment(ref _attempts);
        OnExecuting?.Invoke();
        return _script(connectionIndex, commandIndex);
    }

    /// <summary>取消类步骤抛异常之前的等待（栅栏 / 延时 / 等令牌）。</summary>
    internal async Task WaitAsync(FakeStep step, CancellationToken cancellationToken)
    {
        if (step == FakeStep.CancelErrorAfterDelay)
        {
            await Task.Delay(Delay, cancellationToken);
        }
        if (step == FakeStep.CancelWhenTokenCanceled)
        {
            // 不能用 await Task.Delay(…, ct)：令牌取消时它抛的是 OperationCanceledException，而这里要模拟的是驱动抛 DbException
            Task canceled = Task.Delay(Timeout.Infinite, cancellationToken).ContinueWith(_ => { });
            await await Task.WhenAny(canceled, Task.Delay(TokenWaitLimit));
        }
    }

    /// <summary>同步版（ExecuteNonQuery 路径）：等到令牌取消或超时。</summary>
    internal void Wait(CancellationToken cancellationToken)
        => cancellationToken.WaitHandle.WaitOne(TokenWaitLimit);

    internal static Exception ErrorFor(FakeStep step)
        => step == FakeStep.PlainError
            ? new FakePlainException(PlainMessage)
            : new FakeCancelException(CancelMessage);

    /// <summary>记下出错的连接，再给出该步对应的异常。</summary>
    internal Exception Fail(DbConnection connection, FakeStep step)
    {
        LastFailing = connection;
        return ErrorFor(step);
    }

    /// <summary>栅栏等待（同步，最多 10 秒）。</summary>
    internal void WaitGate()
        => Gate?.SignalAndWait(TokenWaitLimit);

    /// <summary>一行一列（c=1）的 reader。</summary>
    internal static DbDataReader Reader()
    {
        var table = new DataTable();
        table.Columns.Add("c", typeof(int));
        table.Rows.Add(1);
        return new DataTableReader(table);
    }
}

internal sealed class ScriptedConnection(ScriptedProvider owner, int index) : DbConnection
{
    private int _commands;
    private ConnectionState _state = ConnectionState.Closed;

    // ConnectionString 的 [AllowNull] 理由同 ProviderSchemaPlaceholderTests 的假件：基类该属性非空、setter 带 [AllowNull]
    [AllowNull]
    public override string ConnectionString { get; set; } = string.Empty;
    public override string Database => "fake";
    public override string DataSource => "fake";
    public override string ServerVersion => "0";
    public override ConnectionState State => _state;
    public override void ChangeDatabase(string databaseName) { }
    public override void Close() => _state = ConnectionState.Closed;
    public override void Open() => throw new InvalidOperationException("基类走 OpenAsync，不应调到这里");

    // 基类 DbConnection 的默认 Dispose / DisposeAsync 不会调 Close（真实驱动是在自己的 Dispose 里归还连接的），
    // 所以"归还时的驱动异常"要在这里造
    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        if (owner.FailCloseFor == index)
        {
            throw owner.CloseFailureIsNotDbError
                ? new InvalidOperationException("Connection must be open for this operation")
                : new FakePlainException("ORA-03113: end-of-file on communication channel");
        }
        _state = ConnectionState.Closed;
    }

    public override Task OpenAsync(CancellationToken cancellationToken)
    {
        // 与真实驱动一致：令牌已取消时不开连接
        cancellationToken.ThrowIfCancellationRequested();
        if (owner.FailOpenFor == index)
        {
            throw new FakePlainException("ORA-12154: TNS:could not resolve the connect identifier specified");
        }
        _state = ConnectionState.Open;
        return Task.CompletedTask;
    }

    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotSupportedException();
    protected override DbCommand CreateDbCommand() => new ScriptedCommand(owner, this, index, _commands++);
}

internal sealed class ScriptedCommand(ScriptedProvider owner, ScriptedConnection connection, int connectionIndex, int commandIndex) : DbCommand
{
    private readonly FakeDbParameterCollection _parameters = new();

    [AllowNull]
    public override string CommandText { get; set; } = string.Empty;
    public override int CommandTimeout { get; set; }
    public override CommandType CommandType { get; set; }
    public override bool DesignTimeVisible { get; set; }
    public override UpdateRowSource UpdatedRowSource { get; set; }
    protected override DbConnection? DbConnection { get; set; }
    protected override DbTransaction? DbTransaction { get; set; }
    protected override DbParameterCollection DbParameterCollection => _parameters;

    public override void Cancel() { }
    public override void Prepare() { }
    protected override DbParameter CreateDbParameter() => new FakeDbParameter();

    protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
        => throw new NotSupportedException("基类走 Async 版，不应调到这里");

    protected override async Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken)
    {
        FakeStep step = owner.Begin(connectionIndex, commandIndex);
        if (step == FakeStep.Reader)
        {
            return ScriptedProvider.Reader();
        }
        if (step is FakeStep.CancelError or FakeStep.CancelErrorAfterDelay)
        {
            // 栅栏等待放到线程池：同步阻塞会让第一个请求在返回 Task 之前就卡住，第二个请求根本没机会进来
            await Task.Run(() => owner.WaitGate());
        }
        await owner.WaitAsync(step, cancellationToken);
        throw owner.Fail(connection, step);
    }

    public override int ExecuteNonQuery()
    {
        FakeStep step = owner.Begin(connectionIndex, commandIndex);
        if (step == FakeStep.Reader)
        {
            return 1;
        }
        if (step == FakeStep.CancelWhenTokenCanceled)
        {
            owner.Wait(CancellationToken.None);
        }
        throw owner.Fail(connection, step);
    }

    public override async Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken)
    {
        FakeStep step = owner.Begin(connectionIndex, commandIndex);
        if (step == FakeStep.Reader)
        {
            return 1;
        }
        if (step is FakeStep.CancelError or FakeStep.CancelErrorAfterDelay)
        {
            // 栅栏等待放到线程池：同步阻塞会让第一个请求在返回 Task 之前就卡住，第二个请求根本没机会进来
            await Task.Run(() => owner.WaitGate());
        }
        await owner.WaitAsync(step, cancellationToken);
        throw owner.Fail(connection, step);
    }

    public override object? ExecuteScalar() => throw new NotSupportedException();
}

internal sealed class FakeDbParameterCollection : DbParameterCollection
{
    private readonly List<DbParameter> _items = new();
    public override int Count => _items.Count;
    public override object SyncRoot => _items;
    public override int Add(object value) { _items.Add((DbParameter)value); return _items.Count - 1; }
    public override void AddRange(Array values) { foreach (object v in values) _items.Add((DbParameter)v); }
    public override void Clear() => _items.Clear();
    public override bool Contains(object value) => _items.Contains((DbParameter)value);
    public override bool Contains(string value) => IndexOf(value) >= 0;
    public override void CopyTo(Array array, int index) => ((ICollection)_items).CopyTo(array, index);
    public override IEnumerator GetEnumerator() => _items.GetEnumerator();
    public override int IndexOf(object value) => _items.IndexOf((DbParameter)value);
    public override int IndexOf(string parameterName) => _items.FindIndex(p => p.ParameterName == parameterName);
    public override void Insert(int index, object value) => _items.Insert(index, (DbParameter)value);
    public override void Remove(object value) => _items.Remove((DbParameter)value);
    public override void RemoveAt(int index) => _items.RemoveAt(index);
    public override void RemoveAt(string parameterName) => _items.RemoveAt(IndexOf(parameterName));
    protected override DbParameter GetParameter(int index) => _items[index];
    protected override DbParameter GetParameter(string parameterName) => _items[IndexOf(parameterName)];
    protected override void SetParameter(int index, DbParameter value) => _items[index] = value;
    protected override void SetParameter(string parameterName, DbParameter value) => _items[IndexOf(parameterName)] = value;
}

internal sealed class FakeDbParameter : DbParameter
{
    public override DbType DbType { get; set; }
    public override ParameterDirection Direction { get; set; }
    public override bool IsNullable { get; set; }
    [AllowNull]
    public override string ParameterName { get; set; } = string.Empty;
    public override int Size { get; set; }
    [AllowNull]
    public override string SourceColumn { get; set; } = string.Empty;
    public override bool SourceColumnNullMapping { get; set; }
    public override DataRowVersion SourceVersion { get; set; }
    public override object? Value { get; set; }
    public override void ResetDbType() { }
}
