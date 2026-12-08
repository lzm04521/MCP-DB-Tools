using McpDbTools.Server.Hosting;

namespace McpDbTools.Tests;

/// <summary>启动失败提示文案的测试：正文含原因与处理指引；Web 宿主启动失败的原因带端口与原始消息。弹窗本身不做单测。</summary>
public class StartupErrorTests
{
    [Fact]
    public void BuildMessage_ContainsReasonAndInstructions()
    {
        string reason = "配置文件内容无效（C:\\data\\config.json）：" + Environment.NewLine + "databases →「p」的值不能为空（应为对象）";

        string message = StartupError.BuildMessage(reason);

        Assert.StartsWith("程序无法启动，即将退出。", message);
        Assert.Contains("原因：", message);
        Assert.Contains("C:\\data\\config.json", message);
        Assert.EndsWith("请修正后重新启动。", message);
    }

    [Fact]
    public void WebHostFailureReason_IncludesPortAndExceptionMessage()
    {
        string reason = StartupError.WebHostFailureReason(61123, new IOException("address already in use"));

        Assert.Equal("Web 服务启动失败（端口 61123）：address already in use", reason);
    }
}
