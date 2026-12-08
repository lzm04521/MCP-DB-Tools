using System.Globalization;
using McpDbTools.Server.Configuration;
using McpDbTools.Server.Database;
using McpDbTools.Server.Tools;

namespace McpDbTools.Server.Admin;

/// <summary>
/// 把采集服务的只读快照转成 Admin 页面的环境实际信息响应：字段按 db_list 的顺序，
/// 配上中文名与给人看的值（设计文档 20261208-Admin页面显示环境实际信息 5.2、5.3）。
/// 入参只有库类型与视图，从结构上拿不到连接串。
/// </summary>
public static class AdminEnvironmentInfoBuilder
{
    /// <summary>字段中文名（设计文档 5.3）；表里没有的键取键名原样。</summary>
    private static readonly Dictionary<string, string> FactLabels = new(StringComparer.Ordinal)
    {
        ["ver"] = "版本",
        ["iso"] = "隔离级别",
        ["rcsi"] = "读已提交行版本（RCSI）",
        ["snapshot"] = "快照隔离",
        ["autocommit"] = "自动提交",
        ["mode"] = "sql_mode",
        ["tblCase"] = "表名区分大小写",
        ["dbRole"] = "数据库角色",
        ["schema"] = "当前 schema",
        ["charset"] = "字符集",
        ["inRecovery"] = "只读副本",
        ["stmtTimeout"] = "语句超时",
        ["lockTimeout"] = "锁等待超时",
        ["ro"] = "数据库只读",
        ["priv"] = "账号权限",
        ["cs"] = "比较区分大小写",
        ["tz"] = "时区"
    };

    /// <summary>未取到的可选语句组的中文名；未知组名原样。</summary>
    private static readonly Dictionary<string, string> GroupLabels = new(StringComparer.Ordinal)
    {
        ["core"] = "基本信息",
        ["iso"] = "隔离级别",
        ["grants"] = "权限与字符集",
        ["role"] = "数据库角色",
        ["instance"] = "实例信息"
    };

    /// <summary>整份快照转响应：每个环境一项，顺序同快照（即配置里的顺序），不排序。</summary>
    public static AdminEnvironmentInfoResponse Build(
        IReadOnlyDictionary<EnvKey, (DatabaseType Type, EnvironmentInfoView View, bool InFlight)> snapshot)
    {
        var response = new AdminEnvironmentInfoResponse();
        foreach (KeyValuePair<EnvKey, (DatabaseType Type, EnvironmentInfoView View, bool InFlight)> entry in snapshot)
        {
            response.Items.Add(BuildItem(
                entry.Key.Project, entry.Key.Environment, entry.Value.Type, entry.Value.View, entry.Value.InFlight));
        }
        return response;
    }

    /// <summary>
    /// 单个环境转响应项。Pending 视图本身没有字段、时间、失败原因与未取到的组，直接映射即为空。
    /// </summary>
    public static AdminEnvironmentInfoItem BuildItem(
        string project, string environment, DatabaseType type, EnvironmentInfoView view, bool inFlight)
        => new()
        {
            Project = project,
            Environment = environment,
            Status = ProjectListBuilder.StatusText(view.Status),
            InFlight = inFlight,
            // 记录存的是带本地偏移的时间；转成本地时间给页面，浏览器与服务同机
            CollectedAt = view.CollectedAt is DateTimeOffset collectedAt
                ? collectedAt.LocalDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
                : null,
            Error = view.Error,
            Partial = view.Partial.Select(ToPartial).ToList(),
            Facts = ProjectListBuilder.OrderedFacts(view, type).Select(ToFact).ToList()
        };

    private static AdminEnvironmentInfoFact ToFact(KeyValuePair<string, string> fact)
        => new()
        {
            Key = fact.Key,
            Label = FactLabels.TryGetValue(fact.Key, out var label) ? label : fact.Key,
            Value = DisplayValue(fact.Key, fact.Value)
        };

    /// <summary>
    /// 值的展示文案（设计文档 5.3）：编码值转成文字，其余原样。
    /// 取不到的字段不会出现，但取到的值可能是空串（如 MySQL 的 sql_mode 为空），显示"（空）"。
    /// </summary>
    private static string DisplayValue(string key, string value)
    {
        if (value.Length == 0)
        {
            return "（空）";
        }
        return (key, value) switch
        {
            ("ro", "y") or ("cs", "y") or ("inRecovery", "t") => "是",
            ("ro", "n") or ("cs", "n") or ("inRecovery", "f") => "否",
            ("tblCase", "ci") => "否",
            ("tblCase", "cs") => "是",
            ("rcsi", "on") or ("snapshot", "on") or ("autocommit", "1") => "开启",
            ("rcsi", "off") or ("snapshot", "off") or ("autocommit", "0") => "关闭",
            ("priv", "normal") => "普通账号",
            ("priv", "dba") => "DBA",
            ("priv", "sysadmin") => "系统管理员",
            _ => value
        };
    }

    /// <summary>记录里的每一项是"组名:原因类别"（按执行顺序）；没有冒号时整串作组名、原因为空。</summary>
    private static AdminEnvironmentInfoPartial ToPartial(string entry)
    {
        int separator = entry.IndexOf(':');
        string group = separator < 0 ? entry : entry[..separator];
        return new AdminEnvironmentInfoPartial
        {
            Group = group,
            Label = GroupLabels.TryGetValue(group, out var label) ? label : group,
            Reason = separator < 0 ? "" : entry[(separator + 1)..]
        };
    }
}
