using System.Diagnostics;
using System.Drawing;
using System.Reflection;
using System.Windows.Forms;
using McpDbTools.Server;
using McpDbTools.Server.Logging;
using Microsoft.Extensions.Hosting;

namespace McpDbTools.Server.Hosting;

/// <summary>
/// 系统托盘宿主：单 exe 同时承载 MCP/Admin Web 服务与托盘 UI。
/// <para>
/// 主线程跑 WinForms 消息循环（<see cref="Application.Run"/>），Web 宿主由 Program 在后台 Task 启动。
/// 托盘菜单负责"打开管理页"与"退出"。退出走 <see cref="IHostApplicationLifetime.StopApplication"/>，
/// Web 宿主优雅停止（含审计队列排空，ShutdownTimeout=15s）后，<see cref="IHostApplicationLifetime.ApplicationStopped"/>
/// 回调调用 <see cref="Application.Exit"/> 退出消息循环。
/// </para>
/// <para>
/// 图标暂用 <see cref="SystemIcons.Application"/> 系统占位，后续替换品牌 .ico（见实施文档阶段 1）。
/// </para>
/// </summary>
internal sealed class TrayHost : IDisposable
{
    private readonly IHostApplicationLifetime _lifetime;
    private readonly int _port;
    private readonly FileLoggerProvider _fileLogger;
    private readonly NotifyIcon _notifyIcon;
    private readonly ContextMenuStrip _menu;
    private readonly ToolStripMenuItem _logFailureItem;
    private readonly System.Windows.Forms.Timer _logHealthTimer;
    private readonly Control _uiMarshaler;
    private bool _balloonShown;

    internal TrayHost(IHostApplicationLifetime lifetime, int port, FileLoggerProvider fileLogger)
    {
        _lifetime = lifetime;
        _port = port;
        _fileLogger = fileLogger;

        _menu = new ContextMenuStrip();
        _menu.Items.Add("打开管理页(&A)", null, (_, _) => OpenAdmin());
        // 日志写不进去期间才显示的故障行，由 RefreshLogHealth 控制
        _logFailureItem = new ToolStripMenuItem("文件日志写入失败（恢复后自动续写）")
        {
            Enabled = false,
            Visible = false
        };
        _menu.Items.Add(_logFailureItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add($"关于 McpDbTools(&B)  v{AppVersion.Current}", null, (_, _) => ShowAbout());
        _menu.Items.Add("重启服务(&R)", null, (_, _) => Restart());
        _menu.Items.Add("退出(&X)", null, (_, _) => Exit());

        _notifyIcon = new NotifyIcon
        {
            Icon = LoadAppIcon(),
            // NotifyIcon.Text 上限 63 字符
            Text = $"McpDbTools v{AppVersion.Current}",
            Visible = true,
            ContextMenuStrip = _menu
        };
        _notifyIcon.DoubleClick += (_, _) => OpenAdmin();

        // 退出路径：用户点"退出" → StopApplication → Web 宿主优雅停止 → ApplicationStopped → Exit 消息循环。
        // Application.Exit 线程安全，可从 ApplicationStopped 的后台回调直接调用。
        _lifetime.ApplicationStopped.Register(() => Application.Exit());

        // 日志健康检查跑在 UI 线程定时器上：托盘只在主线程操作，不做跨线程调用
        _logHealthTimer = new System.Windows.Forms.Timer { Interval = 5000 };
        _logHealthTimer.Tick += (_, _) => RefreshLogHealth();
        _logHealthTimer.Start();

        // 后台线程把回调排回 UI 线程用的隐藏控件；句柄必须在 UI 线程上创建，所以构造时立即创建
        _uiMarshaler = new Control();
        _ = _uiMarshaler.Handle;
    }

    /// <summary>
    /// UI 线程定时调用。日志写不进去期间显示菜单故障行，首次进入降级弹一次气泡
    /// （气泡受系统通知设置影响、不保证可见，菜单故障行是常驻的兜底）。
    /// 另做一次兜底退出：宿主已停止（ApplicationStopped 已触发）而消息循环还在跑时，由这里结束消息循环。
    /// </summary>
    private void RefreshLogHealth()
    {
        if (_lifetime.ApplicationStopped.IsCancellationRequested)
        {
            Application.Exit();
            return;
        }

        bool degraded = _fileLogger.IsDegraded;
        _logFailureItem.Visible = degraded;
        if (!degraded || _balloonShown)
        {
            return;
        }

        // 每个进程运行期最多弹一次：故障反复（如杀毒软件间歇占用）不重复打扰
        _balloonShown = true;
        string error = _fileLogger.LastWriteError ?? "未知原因";
        const int maxLength = 250;
        string text = $"{_fileLogger.LogDirectory} 下的日志暂时写不进去（{error}）。服务不受影响，恢复后会自动续写。";
        _notifyIcon.BalloonTipTitle = "文件日志写入失败";
        _notifyIcon.BalloonTipText = text.Length > maxLength ? text[..maxLength] : text;
        _notifyIcon.BalloonTipIcon = ToolTipIcon.Warning;
        _notifyIcon.ShowBalloonTip(10000);
    }

    /// <summary>在主线程跑 WinForms 消息循环。返回表示已 <see cref="Application.Exit"/>。</summary>
    internal void Run() => Application.Run();

    /// <summary>
    /// 后台线程调用：把 Web 宿主启动失败的提示排到 UI 线程，弹窗关闭后再停宿主。
    /// 两个顺序都不能反——弹窗要在 UI 线程上弹；先停宿主会结束托盘消息循环，弹窗就弹不出来。
    /// </summary>
    internal void PostStartupFailure(string reason) => PostToUi(() =>
    {
        try
        {
            StartupError.Report(reason);
        }
        finally
        {
            // 弹窗本身失败也要退：否则留下一个没有 Web 服务、也没人知道失败的托盘进程
            StopThenExit(_lifetime, Application.Exit);
        }
    });

    /// <summary>后台线程调用：启动还没完成用户就要求退出或重启。按正常退出收尾——不弹窗、不设退出码。</summary>
    internal void PostStartupAborted() => PostToUi(() => StopThenExit(_lifetime, Application.Exit));

    /// <summary>把动作排到 UI 线程执行。消息循环已退出、托盘已释放时什么都不做：已无从提示，原因已由调用方记日志。</summary>
    private void PostToUi(Action action)
    {
        if (!_uiMarshaler.IsHandleCreated)
        {
            return;
        }
        _uiMarshaler.BeginInvoke(action);
    }

    /// <summary>
    /// 停宿主后一定结束消息循环：没启动完的宿主不会触发 ApplicationStopped，等不到那条退出回调。
    /// 停宿主抛异常也不能把退出跳过去——否则会留下没有 Web 服务的托盘；异常照常向外抛。
    /// </summary>
    internal static void StopThenExit(IHostApplicationLifetime lifetime, Action exitLoop)
    {
        try
        {
            lifetime.StopApplication();
        }
        finally
        {
            exitLoop();
        }
    }

    /// <summary>用系统默认浏览器打开 Admin UI。打开失败不阻断（"关于"项含完整地址）。</summary>
    private void OpenAdmin()
    {
        try
        {
            Process.Start(new ProcessStartInfo($"http://127.0.0.1:{_port}/admin") { UseShellExecute = true });
        }
        catch (Exception)
        {
            // 忽略：用户可手动访问 URL
        }
    }

    /// <summary>从嵌入资源加载品牌图标（app.ico），失败回退系统默认图标。</summary>
    /// <para>
    /// csproj 给 Resource 项设 <c>&lt;LogicalName&gt;app.ico&lt;/LogicalName&gt;</c>，使图标成为顶层
    /// manifest 资源（命名 <c>app.ico</c>）。否则 SDK 会把图标打包进 <c>*.g.resources</c> 容器，
    /// <see cref="Assembly.GetManifestResourceNames"/> 看不到顶层 <c>app.ico</c>，无法直接读取。
    /// </para>
    private static Icon LoadAppIcon()
    {
        try
        {
            Assembly asm = typeof(TrayHost).Assembly;
            using Stream? stream = asm.GetManifestResourceStream("app.ico");
            return stream is not null ? new Icon(stream) : SystemIcons.Application;
        }
        catch
        {
            return SystemIcons.Application;
        }
    }

    private void ShowAbout()
    {
        MessageBox.Show(
            $"McpDbTools v{AppVersion.Current}\n\n" +
            $"Admin UI: http://127.0.0.1:{_port}/admin\n" +
            $"MCP:      http://127.0.0.1:{_port}/mcp",
            "关于 McpDbTools",
            MessageBoxButtons.OK,
            MessageBoxIcon.Information);
    }

    /// <summary>触发优雅退出：通知 Web 宿主停止，由 ApplicationStopped 回调完成消息循环退出。</summary>
    private void Exit() => _lifetime.StopApplication();

    /// <summary>重启：拉起新实例（延迟，等当前退出释放端口）后停当前实例。用于端口变更后应用新配置。</summary>
    private void Restart() => RestartHelper.RestartAndExit(_lifetime);

    public void Dispose()
    {
        _logHealthTimer.Dispose();
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _menu.Dispose();
        _uiMarshaler.Dispose();
    }
}
