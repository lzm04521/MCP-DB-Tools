using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace McpDbTools.Server.Hosting;

/// <summary>
/// 在后台任务里运行 Web 宿主（主线程要留给托盘消息循环）。
/// <para>
/// 分步调用 StartAsync / WaitForShutdownAsync，不用 <see cref="WebApplication.RunAsync"/>：
/// RunAsync 在启动失败时会先把宿主释放掉再把异常抛出来，之后的失败处理全做不了——
/// 经宿主日志器记日志抛「已释放」异常，停宿主成了静默空操作，进程只剩一个没有 Web 服务的托盘。
/// </para>
/// </summary>
internal static class WebHostRunner
{
    /// <summary>
    /// 启动失败（如端口被占用）时记日志并回调 <paramref name="onStartupFailure"/>；
    /// 启动还没完成应用就请求停止（托盘点了「退出」或「重启」）时回调 <paramref name="onStartupAborted"/>，不当成启动失败。
    /// 任务正常结束，不抛异常。回调执行时宿主尚未释放、仍可停止；宿主的释放由调用方负责。
    /// </summary>
    internal static async Task RunAsync(
        WebApplication app, int adminPort, Action<string> onStartupFailure, Action onStartupAborted)
    {
        try
        {
            await app.StartAsync();
            await app.WaitForShutdownAsync();
        }
        catch (OperationCanceledException) when (IsStopRequested(app))
        {
            // 当成启动失败会弹「启动失败…canceled」还把退出码设成 1，盖住「用户自己要退出」这个真实原因
            app.Logger.LogInformation("Web 宿主启动完成前应用已请求停止");
            onStartupAborted();
        }
        catch (Exception ex)
        {
            app.Logger.LogError(ex, "Web 宿主异常退出");
            onStartupFailure(StartupError.WebHostFailureReason(adminPort, ex));
        }
    }

    /// <summary>应用是否已请求停止。没人请求停止却出现取消异常，仍算启动失败。</summary>
    private static bool IsStopRequested(WebApplication app)
        => app.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.IsCancellationRequested;
}
