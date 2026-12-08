using System.Net;
using System.Net.Sockets;
using McpDbTools.Server.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace McpDbTools.Tests;

/// <summary>
/// Web 宿主后台运行的测试：用真实 WebApplication 复现「端口被占用」的启动失败和「启动中途请求停止」。
/// 回归点：宿主在启动失败时若已自行释放，失败处理里再经宿主的日志器记日志就会抛异常，
/// 弹窗与停止全被跳过，进程变成一个没有 Web 服务的托盘。
/// </summary>
public class WebHostRunnerTests
{
    [Fact]
    public async Task RunAsync_WhenPortInUse_ReportsFailureAndHostIsStillStoppable()
    {
        // 先占住端口，让 Kestrel 绑定失败
        using var blocker = new TcpListener(IPAddress.Loopback, 0);
        blocker.Start();
        int port = ((IPEndPoint)blocker.LocalEndpoint).Port;
        await using WebApplication app = CreateApp(port);
        // 照正式用法：失败回调里弹窗提示（弹窗本身不做单测）
        List<string> reasons = new();
        int aborted = 0;
        Task run = WebHostRunner.RunAsync(app, port, reasons.Add, () => aborted++);

        await run.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Single(reasons);
        Assert.StartsWith($"Web 服务启动失败（端口 {port}）：", reasons[0]);
        Assert.Contains("already in use", reasons[0]);
        Assert.Equal(0, aborted);
        // 失败处理之后宿主还要停得下、释放得掉：进程在提示之后要经过这里退出
        await app.StopAsync().WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task RunAsync_WhenStarted_ReturnsOnlyAfterStopApplication()
    {
        await using WebApplication app = CreateApp(port: 0);
        IHostApplicationLifetime lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
        List<string> reasons = new();
        int aborted = 0;

        Task run = WebHostRunner.RunAsync(app, 0, reasons.Add, () => aborted++);

        await TestSupport.UntilAsync(() => lifetime.ApplicationStarted.IsCancellationRequested, "宿主启动完成");
        Assert.False(run.IsCompleted);

        lifetime.StopApplication();

        await run.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Empty(reasons);
        Assert.Equal(0, aborted);
    }

    [Fact]
    public async Task RunAsync_WhenStopRequestedDuringStartup_ReportsAbortedNotFailure()
    {
        var startup = new HangingStartupService();
        await using WebApplication app = CreateApp(0, startup);
        IHostApplicationLifetime lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
        List<string> reasons = new();
        int aborted = 0;

        Task run = WebHostRunner.RunAsync(app, 0, reasons.Add, () => aborted++);

        // 宿主卡在「启动还没完成」：这时像用户点「退出」那样请求停止
        await startup.Started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        lifetime.StopApplication();

        await run.WaitAsync(TimeSpan.FromSeconds(30));

        // 是用户要退出，不是启动失败：不弹窗、不设退出码
        Assert.Empty(reasons);
        Assert.Equal(1, aborted);
    }

    [Fact]
    public async Task RunAsync_WhenStartupCancelledWithoutStopRequest_ReportsFailure()
    {
        await using WebApplication app = CreateApp(0, new SelfCancellingStartupService());
        List<string> reasons = new();
        int aborted = 0;

        Task run = WebHostRunner.RunAsync(app, 0, reasons.Add, () => aborted++);

        await run.WaitAsync(TimeSpan.FromSeconds(30));

        // 没人请求停止却出现取消：仍按启动失败处理
        Assert.Single(reasons);
        Assert.Equal(0, aborted);
    }

    /// <summary>
    /// 不读环境里的配置来源；日志器只挂一个「释放后再写就抛」的提供器，复现默认提供器随宿主释放后的表现。
    /// 必须按类型注册：这样提供器由日志工厂创建并随它释放；按实例注册实测复现不了。
    /// </summary>
    private static WebApplication CreateApp(int port, IHostedService? startupService = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = Array.Empty<string>() });
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<ILoggerProvider, ThrowingAfterDisposeLoggerProvider>());
        if (startupService is not null)
        {
            builder.Services.AddSingleton(startupService);
        }
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, port));
        return builder.Build();
    }
}

/// <summary>随日志工厂释放；释放后再写日志抛 ObjectDisposedException。</summary>
internal sealed class ThrowingAfterDisposeLoggerProvider : ILoggerProvider
{
    private volatile bool _disposed;

    public ILogger CreateLogger(string categoryName) => new ThrowingLogger(this);

    public void Dispose() => _disposed = true;

    private sealed class ThrowingLogger(ThrowingAfterDisposeLoggerProvider owner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => ObjectDisposedException.ThrowIf(owner._disposed, this);
    }
}

/// <summary>启动时一直等到被取消的后台服务：把宿主停在「启动还没完成」这个阶段。</summary>
internal sealed class HangingStartupService : IHostedService
{
    internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task StartAsync(CancellationToken cancellationToken)
    {
        Started.TrySetResult();
        return Task.Delay(Timeout.Infinite, cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>启动时自己抛取消异常的后台服务：并没有人请求停止。</summary>
internal sealed class SelfCancellingStartupService : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => throw new OperationCanceledException("后台服务自己取消了启动");

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
