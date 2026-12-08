using System.Windows.Forms;

namespace McpDbTools.Server.Hosting;

/// <summary>
/// 启动失败提示。Program.cs 是无控制台的 WinExe，启动阶段的异常原先只是静默退出；
/// 这里给出能照着处理的信息：原因 + 退出码，交互会话里弹置顶对话框。
/// </summary>
internal static class StartupError
{
    /// <summary>对话框标题（冒烟脚本按它找窗口）。</summary>
    internal const string Caption = "McpDbTools 启动失败";

    /// <summary>对话框正文：处理指引 + 原因。</summary>
    internal static string BuildMessage(string reason)
        => "程序无法启动，即将退出。" + Environment.NewLine + Environment.NewLine
            + "原因：" + Environment.NewLine + reason + Environment.NewLine + Environment.NewLine
            + "请修正后重新启动。";

    /// <summary>Web 宿主后台启动失败（如端口被占用）时的原因文案。</summary>
    internal static string WebHostFailureReason(int port, Exception ex)
        => $"Web 服务启动失败（端口 {port}）：{ex.Message}";

    /// <summary>
    /// 退出码设为 1；交互会话里弹置顶对话框。
    /// 非交互会话（计划任务、服务承载）不弹窗——对话框没人点，进程会一直挂着；退出码已足够让任务计划程序看到失败。
    /// </summary>
    internal static void Report(string reason)
    {
        Environment.ExitCode = 1;
        if (Environment.UserInteractive)
        {
            // DefaultDesktopOnly 让对话框置顶：启动失败时不能被别的窗口挡住，否则等同于静默退出
            MessageBox.Show(BuildMessage(reason), Caption, MessageBoxButtons.OK, MessageBoxIcon.Error,
                MessageBoxDefaultButton.Button1, MessageBoxOptions.DefaultDesktopOnly);
        }
    }
}
