using McpDbTools.Server.Hosting;
using Microsoft.Extensions.Hosting;

namespace McpDbTools.Tests;

/// <summary>
/// 托盘宿主里不依赖界面、可以单测的一小段收尾逻辑：停宿主之后一定结束消息循环。
/// 托盘本身的界面行为（菜单、气泡、弹窗）不做单测，靠实例冒烟。
/// </summary>
public class TrayHostTests
{
    /// <summary>停止时抛异常的宿主生命周期。</summary>
    private sealed class ThrowingLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => default;

        public CancellationToken ApplicationStopping => default;

        public CancellationToken ApplicationStopped => default;

        public void StopApplication() => throw new InvalidOperationException("停止回调里抛出");
    }

    [Fact]
    public void StopThenExit_WhenStopThrows_StillExitsAndRethrows()
    {
        bool exited = false;

        // 停宿主抛异常：退出不能被跳过，异常也不吞（交给界面线程的统一处理）
        Exception? exception = Record.Exception(
            () => TrayHost.StopThenExit(new ThrowingLifetime(), () => exited = true));

        Assert.True(exited);
        Assert.IsType<InvalidOperationException>(exception);
    }

    [Fact]
    public void StopThenExit_WhenStopSucceeds_StopsBeforeExit()
    {
        var order = new List<string>();
        var lifetime = new RecordingLifetime(order);

        TrayHost.StopThenExit(lifetime, () => order.Add("exit"));

        Assert.Equal(new[] { "stop", "exit" }, order);
    }

    private sealed class RecordingLifetime(List<string> order) : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => default;

        public CancellationToken ApplicationStopping => default;

        public CancellationToken ApplicationStopped => default;

        public void StopApplication() => order.Add("stop");
    }
}
