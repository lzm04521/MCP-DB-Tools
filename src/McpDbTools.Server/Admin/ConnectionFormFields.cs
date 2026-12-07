using McpDbTools.Server.Configuration;

namespace McpDbTools.Server.Admin;

/// <summary>
/// 连接字符串表单的字段定义：每种数据库类型暴露哪些字段、用什么控件。
/// 由解析接口随响应下发，前端按定义通用渲染，不写死任何类型知识（加一种数据库只改这里）。
/// </summary>
public static class ConnectionFormFields
{
    /// <summary>下拉首项：不写该关键字。"没写"与"写成 False"对默认开启的选项含义不同，必须能区分。</summary>
    private const string BlankDefaultLabel = "默认（不写）";

    public static IReadOnlyList<ConnectionFormField> For(DatabaseType type) => type switch
    {
        DatabaseType.SqlServer => SqlServer(),
        DatabaseType.MySql => MySql(),
        DatabaseType.PostgreSql => PostgreSql(),
        DatabaseType.Oracle => Oracle(),
        _ => throw new NotSupportedException($"不支持的数据库类型: {type}")
    };

    // SQL Server：Data Source 拆成服务器 / 端口 / 实例名；encrypt 多一项"严格"（驱动的独立取值 Strict，三态表示不了）
    private static List<ConnectionFormField> SqlServer() => new()
    {
        Text("server", "服务器", "主机名或 IP"),
        Number("port", "端口", "1433"),
        Text("instance", "实例名"),
        Text("database", "数据库"),
        Select(
            "auth", "认证方式",
            string.Empty,
            new[]
            {
                Option("sql", "账号密码"),
                Option("windows", "Windows 身份验证")
            }),
        Text("user", "用户名"),
        Password("password", "密码"),
        Select(
            "encrypt", "加密连接",
            "驱动默认开启；内网自签名证书的库通常需要关闭，或开启下面的「信任服务器证书」",
            new[]
            {
                Option(string.Empty, BlankDefaultLabel),
                Option("true", "开启"),
                Option("false", "关闭"),
                Option("strict", "严格")
            }),
        TriState("trustCert", "信任服务器证书")
    };

    private static List<ConnectionFormField> MySql() => new()
    {
        Text("server", "服务器"),
        Number("port", "端口", "3306"),
        Text("database", "数据库"),
        Text("user", "用户名"),
        Password("password", "密码"),
        Select("sslMode", "SSL 模式", "驱动默认 Preferred",
            EnumOptions("None", "Preferred", "Required", "VerifyCA", "VerifyFull")),
        TriState("allowPublicKeyRetrieval", "允许获取公钥", "MySQL 8 默认认证方式在未加密连接下通常需要开启")
    };

    private static List<ConnectionFormField> PostgreSql() => new()
    {
        Text("host", "主机"),
        Number("port", "端口", "5432"),
        Text("database", "数据库"),
        Text("user", "用户名"),
        Password("password", "密码"),
        Select("sslMode", "SSL 模式", "驱动默认 Prefer",
            EnumOptions("Disable", "Allow", "Prefer", "Require", "VerifyCA", "VerifyFull"))
    };

    // Oracle 数据源写法太多（TNS 别名 / EZConnect / 完整描述符），不拆分
    private static List<ConnectionFormField> Oracle() => new()
    {
        Text("dataSource", "数据源", "TNS 别名 / 主机:端口/服务名 / (DESCRIPTION=…) 均可"),
        Text("user", "用户名"),
        Password("password", "密码")
    };

    private static ConnectionFormField Text(string key, string label, string placeholder = "")
        => new() { Key = key, Label = label, Control = "text", Placeholder = placeholder };

    private static ConnectionFormField Number(string key, string label, string placeholder)
        => new() { Key = key, Label = label, Control = "number", Placeholder = placeholder };

    private static ConnectionFormField Password(string key, string label)
        => new() { Key = key, Label = label, Control = "password" };

    private static ConnectionFormField Select(string key, string label, string hint, IReadOnlyList<ConnectionFormOption> options)
        => new() { Key = key, Label = label, Control = "select", Hint = hint, Options = options.ToList() };

    /// <summary>三态下拉：默认（不写）/ 开启 / 关闭。</summary>
    private static ConnectionFormField TriState(string key, string label, string hint = "")
        => Select(key, label, hint, TriStateOptions());

    private static ConnectionFormOption Option(string value, string label)
        => new() { Value = value, Label = label };

    // 选项列表每次新建，调用方可原样放进响应
    private static List<ConnectionFormOption> TriStateOptions() => new()
    {
        Option(string.Empty, BlankDefaultLabel),
        Option("true", "开启"),
        Option("false", "关闭")
    };

    /// <summary>枚举型下拉：首项"默认（不写）"，其后为各枚举取值（值与显示文案相同）。</summary>
    private static List<ConnectionFormOption> EnumOptions(params string[] names)
    {
        var options = new List<ConnectionFormOption> { Option(string.Empty, BlankDefaultLabel) };
        foreach (string name in names)
        {
            options.Add(Option(name, name));
        }

        return options;
    }
}
