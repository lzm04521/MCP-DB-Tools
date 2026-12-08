using System.ComponentModel;
using McpDbTools.Server.Configuration;
using McpDbTools.Server.Database;
using ModelContextProtocol.Server;

namespace McpDbTools.Server.Tools;

/// <summary>
/// 只读工具：列出数据库项目与环境，按需加载避免环境多时返回数据量过大。
/// <para>行为矩阵（project/environment 均可选，空白字符串等同未传）：</para>
/// <para>- 不传 project：返回所有项目名索引（轻量，不含环境详情）。</para>
/// <para>- 传 project（存在）、不传 environment：返回该项目全部环境详情。</para>
/// <para>- 传 project（存在）+ environment（存在）：返回单环境详情。</para>
/// <para>- 传 project（存在）+ environment（不存在）：ENVIRONMENT_NOT_FOUND + 该项目全环境详情。</para>
/// <para>- 传 project（不存在）：PROJECT_NOT_FOUND + 所有项目名列表（availableProjects）。</para>
/// <para>判断顺序：先校验 project，project 不存在时无论 environment 传什么都直接返回 PROJECT_NOT_FOUND。</para>
/// </summary>
[McpServerToolType]
public sealed class DbListTool
{
    private readonly ConfigStore _configStore;
    private readonly EnvironmentInfoService _environmentInfo;

    public DbListTool(ConfigStore configStore, EnvironmentInfoService environmentInfo)
    {
        _configStore = configStore;
        _environmentInfo = environmentInfo;
    }

    /// <summary>
    /// 列出数据库项目与环境，按需加载避免返回过多数据。
    /// project 可选：不传则返回所有项目名索引(轻量，不含环境)；传项目名则返回该项目全部环境详情；
    /// 同时传 environment 则返回单环境详情。
    /// environment 可选：配合 project 使用，单独传(不传 project)无意义。
    /// format 可选：text(缺省,纯文本)/json(JSON 结构)。空白字符串等同未传。
    /// text 返回：项目索引每项目一行 "name (default env)"；环境详情每环境两行——环境行
    /// "name	type	databaseName	prod=y|n	write=y|n	maxRows=N"，其后 info 行为后台采集的库实际情况
    /// （"采集中" / "键=值 ... @MM-dd" / 末尾追加 " partial=组名:类别,..." / "采集失败:原因 @MM-dd HH:mm"）；
    /// tab 分列；错误为 "FAIL 错误码: 消息"单行。
    /// json 返回：成功含 success/projects（环境对象带 info）；PROJECT_NOT_FOUND 附 availableProjects，
    /// ENVIRONMENT_NOT_FOUND 附 environments。
    /// </summary>
    [McpServerTool(Name = "db_list")]
    [Description("列出数据库项目与环境，查其他工具要用的项目名和环境名。")]
    public Task<string> ListProjects(
        [Description("项目名；不传则返回所有项目及其默认环境名")] string? project = null,
        [Description("环境名，需先传 project；不传则返回该项目的全部环境")] string? environment = null,
        [Description("返回格式，text（缺省）/json")] string? format = null,
        CancellationToken cancellationToken = default)
    {
        ResolvedConfig config = _configStore.GetResolved();

        // format 宽容解析：仅 "json"（Trim+忽略大小写）回退 JSON 结构，text 及其他值为缺省纯文本
        bool asJson = format?.Trim().Equals("json", StringComparison.OrdinalIgnoreCase) == true;

        // 空白字符串等同未传（与 db_query 环境解析逻辑一致）
        bool hasProject = !string.IsNullOrWhiteSpace(project);
        bool hasEnvironment = !string.IsNullOrWhiteSpace(environment);

        // 行为 1：不传 project → 项目索引（不带环境）
        if (!hasProject)
        {
            return Task.FromResult(asJson
                ? ProjectListBuilder.SerializeSuccess(ProjectListBuilder.BuildProjectIndex(config))
                : ProjectListBuilder.BuildProjectIndexText(config));
        }

        // 判断顺序：先校验 project
        if (!config.Projects.TryGetValue(project!, out ResolvedProject? proj))
        {
            // 行为 5：project 不存在 → PROJECT_NOT_FOUND + 项目名列表（无论 environment 传什么）
            List<string> names = ProjectListBuilder.BuildProjectNameList(config);
            string available = string.Join(", ", names);
            string error = $"项目不存在: {project}。可用项目: {available}";
            return Task.FromResult(asJson
                ? ProjectListBuilder.SerializeFail("PROJECT_NOT_FOUND", error, new { availableProjects = names })
                : ProjectListBuilder.SerializeFailText("PROJECT_NOT_FOUND", error));
        }

        // project 存在：找到对应 KeyValuePair 供详情构造使用。键用配置里的写法——查找忽略大小写，
        // 但输出要给 agent 正确的项目名，而不是回显调用方传入的大小写
        var projPair = new KeyValuePair<string, ResolvedProject>(proj.ProjectName, proj);

        // 行为 2/3：不传 environment → 该项目全环境详情
        if (!hasEnvironment)
        {
            Dictionary<string, EnvironmentInfoView> infos = GetInfos(proj, proj.Environments.Values);
            return Task.FromResult(asJson
                ? ProjectListBuilder.SerializeSuccess(new List<object> { ProjectListBuilder.BuildProjectWithEnvironments(projPair, infos) })
                : ProjectListBuilder.BuildProjectEnvironmentsText(projPair, infos));
        }

        // 传了 environment：校验是否存在
        if (!proj.Environments.TryGetValue(environment!, out ResolvedDatabase? db))
        {
            // 行为 4：environment 不存在 → ENVIRONMENT_NOT_FOUND + 该项目全环境详情。
            // text 档只返回 FAIL 单行、不渲染任何环境，不能为整个项目发起后台采集，所以视图只在 json 分支取
            string available = string.Join(", ", proj.Environments.Keys);
            string error = $"环境不存在: {environment}。项目 {project} 可用环境: {available}";
            return Task.FromResult(asJson
                ? ProjectListBuilder.SerializeFail("ENVIRONMENT_NOT_FOUND", error,
                    new { environments = ProjectListBuilder.BuildEnvironmentDetails(proj, GetInfos(proj, proj.Environments.Values)) })
                : ProjectListBuilder.SerializeFailText("ENVIRONMENT_NOT_FOUND", error));
        }

        // 行为 3：project + environment 均存在 → 单环境详情。环境键同样用配置里的写法（db.Environment）：
        // 传调用方的写法会让 text 档的过滤做区分大小写的比较，环境行被跳过、只剩项目头行
        Dictionary<string, EnvironmentInfoView> singleInfos = GetInfos(proj, new[] { db });
        return Task.FromResult(asJson
            ? ProjectListBuilder.SerializeSuccess(new List<object> { ProjectListBuilder.BuildSingleEnvironment(projPair, db.Environment, singleInfos) })
            : ProjectListBuilder.BuildProjectEnvironmentsText(projPair, singleInfos, db.Environment));
    }

    /// <summary>
    /// 对本次要渲染的环境各取一次视图。<see cref="EnvironmentInfoService.Get"/> 立即返回，
    /// 记录需要刷新时只在后台采集，请求路径不等待；键用配置里的规范环境键。
    /// </summary>
    private Dictionary<string, EnvironmentInfoView> GetInfos(
        ResolvedProject proj, IEnumerable<ResolvedDatabase> environments)
        => environments.ToDictionary(
            db => db.Environment,
            db => _environmentInfo.Get(proj.ProjectName, db.Environment, db),
            StringComparer.Ordinal);
}
