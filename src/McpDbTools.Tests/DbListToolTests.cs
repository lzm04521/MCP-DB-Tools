using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using McpDbTools.Server.Configuration;
using McpDbTools.Server.Database;
using McpDbTools.Server.Tools;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using static McpDbTools.Tests.TestSupport;

namespace McpDbTools.Tests;

/// <summary>
/// db_list 工具行为矩阵测试：验证按需加载（项目索引/单项目全环境/单环境）与错误兜底，
/// 以及随环境详情返回的实际信息（info）在 text / json 两档的渲染。
/// 覆盖 spec 第五节行为矩阵全部 5 种情形 + 空白字符串 + 项目无环境边界。
/// </summary>
public class DbListToolTests : IDisposable
{
    private readonly string _tempDir;
    private readonly ILoggerFactory _loggerFactory = LoggerFactory.Create(_ => { });
    private ConfigStore? _store;
    private EnvironmentInfoService? _service;

    /// <summary>探测语句的桩处理器：默认阻塞到取消（视图恒为"采集中"），用例可替换为返回成功/失败/部分结果。</summary>
    private Func<string, CancellationToken, Task<QueryResult>> _probeHandler = BlockingProbeAsync;

    /// <summary>按数据库类型的桩实例，供断言"没有触发采集"。</summary>
    private readonly Dictionary<DatabaseType, ProbeStub> _stubs = new();

    public DbListToolTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "mcpdblist-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    private DbListTool CreateTool(string databasesJson) => CreateTool(databasesJson, seed: null);

    /// <summary>创建工具；seed 在 ConfigStore 建好、采集服务构造之前执行（服务构造时读入记录文件）。</summary>
    private DbListTool CreateTool(string databasesJson, Action<ConfigStore>? seed)
    {
        string configPath = Path.Combine(_tempDir, "config.json");
        string json = $$"""{"databases":{{databasesJson}}}""";
        File.WriteAllText(configPath, json);

        var options = Options.Create(new ConfigStoreOptions { ConfigPath = configPath });
        _store = new ConfigStore(_loggerFactory.CreateLogger<ConfigStore>(), options);
        seed?.Invoke(_store);
        // 桩 provider 覆盖四种库类型：请求路径只取视图，采集本身由用例按需换成成功/失败/部分结果
        var providers = Enum.GetValues<DatabaseType>().ToDictionary(
            type => type,
            type =>
            {
                var stub = new ProbeStub(type, (sql, ct) => _probeHandler(sql, ct));
                _stubs[type] = stub;
                return (IDatabaseProvider)stub;
            });
        _service = new EnvironmentInfoService(
            _store,
            new DatabaseProviderFactory(providers),
            options,
            _loggerFactory.CreateLogger<EnvironmentInfoService>());
        return new DbListTool(_store, _service);
    }

    /// <summary>预置 env-info.json（服务构造前调用）。</summary>
    private void SeedRecords(params EnvironmentInfoRecord[] records)
        => TestSupport.SeedRecords(Path.Combine(_tempDir, "env-info.json"), records);

    /// <summary>取配置快照里的环境，供 RefreshAsync 使用。</summary>
    private ResolvedDatabase Resolve(string project, string environment)
        => _store!.GetResolved().Projects[project].Environments[environment];

    /// <summary>不经服务直接读 env-info.json，断言落盘内容。</summary>
    private Dictionary<EnvKey, EnvironmentInfoRecord> LoadRecords()
        => TestSupport.LoadRecords(Path.Combine(_tempDir, "env-info.json"));

    // ───────── 行为 1：不传 project → 项目索引（不带环境） ─────────

    [Fact]
    public async Task NoProject_ReturnsLightweightIndex_WithoutEnvironments()
    {
        var tool = CreateTool("""{"erp-system":{"defaultEnvironment":"prod","environments":{"prod":{"type":"sqlserver","connectionString":"cs"}}},"crm-mysql":{"defaultEnvironment":"prod","environments":{"prod":{"type":"mysql","connectionString":"cs"}}}}""");
        string json = await tool.ListProjects(format: "json");

        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.GetProperty("success").GetBoolean());
        JsonElement projects = doc.RootElement.GetProperty("projects");
        Assert.Equal(2, projects.GetArrayLength());

        // 项目索引只含 name + defaultEnvironment，不含 environments
        JsonElement erp = projects[0];
        Assert.Equal("erp-system", erp.GetProperty("name").GetString());
        Assert.Equal("prod", erp.GetProperty("defaultEnvironment").GetString());
        Assert.False(erp.TryGetProperty("environments", out _)); // 关键：不带环境详情
        // 项目索引不触发任何环境的采集（B6）
        await AssertNoProbeAsync(0, "项目索引不触发采集");
    }

    // ───────── 行为 2：传 project（存在）、不传 environment → 该项目全环境详情 ─────────

    [Fact]
    public async Task ProjectOnly_ReturnsAllEnvironmentsWithDetails()
    {
        var tool = CreateTool("""{"erp-system":{"defaultEnvironment":"prod","environments":{"test":{"type":"mysql","connectionString":"cs","maxRows":500,"maxConcurrency":4,"maxPoolSize":50,"connectTimeoutSeconds":10,"commandTimeout":20},"prod":{"type":"sqlserver","isProduction":true,"connectionString":"cs"}}}}""");
        string json = await tool.ListProjects(project: "erp-system", format: "json");

        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.GetProperty("success").GetBoolean());
        JsonElement projects = doc.RootElement.GetProperty("projects");
        Assert.Equal(1, projects.GetArrayLength());

        JsonElement erp = projects[0];
        Assert.Equal("erp-system", erp.GetProperty("name").GetString());
        Assert.Equal("prod", erp.GetProperty("defaultEnvironment").GetString());

        JsonElement envs = erp.GetProperty("environments");
        Assert.Equal(2, envs.GetArrayLength());

        // test 环境：保留字段透传；运行参数不再暴露（Agent 决策无用，见 spec §5）
        JsonElement testEnv = envs.EnumerateArray().First(e => e.GetProperty("name").GetString() == "test");
        Assert.Equal("mysql", testEnv.GetProperty("type").GetString());
        Assert.False(testEnv.GetProperty("isProduction").GetBoolean());
        Assert.Equal(500, testEnv.GetProperty("maxRows").GetInt32());
        Assert.False(testEnv.TryGetProperty("maxConcurrency", out _));
        Assert.False(testEnv.TryGetProperty("maxPoolSize", out _));
        Assert.False(testEnv.TryGetProperty("connectTimeoutSeconds", out _));
        Assert.False(testEnv.TryGetProperty("commandTimeout", out _));

        // prod 环境：生产标识与类型
        JsonElement prodEnv = envs.EnumerateArray().First(e => e.GetProperty("name").GetString() == "prod");
        Assert.Equal("sqlserver", prodEnv.GetProperty("type").GetString());
        Assert.True(prodEnv.GetProperty("isProduction").GetBoolean());
    }

    // ───────── 行为 3：传 project + environment（均存在）→ 单环境详情 ─────────

    [Fact]
    public async Task ProjectAndEnvironment_ReturnsSingleEnvironment()
    {
        var tool = CreateTool("""{"erp-system":{"defaultEnvironment":"prod","environments":{"test":{"type":"mysql","connectionString":"cs"},"prod":{"type":"sqlserver","isProduction":true,"connectionString":"cs"}}}}""");
        string json = await tool.ListProjects(project: "erp-system", environment: "prod", format: "json");

        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.GetProperty("success").GetBoolean());
        JsonElement envs = doc.RootElement.GetProperty("projects")[0].GetProperty("environments");
        Assert.Equal(1, envs.GetArrayLength()); // 关键：只返回单环境
        Assert.Equal("prod", envs[0].GetProperty("name").GetString());
        Assert.Equal("sqlserver", envs[0].GetProperty("type").GetString());
        Assert.True(envs[0].GetProperty("isProduction").GetBoolean());
    }

    // ───────── 行为 4：project 存在 + environment 不存在 → ENVIRONMENT_NOT_FOUND + 全环境详情 ─────────

    [Fact]
    public async Task EnvironmentNotFound_ReturnsAllEnvironmentDetails()
    {
        var tool = CreateTool("""{"erp-system":{"defaultEnvironment":"prod","environments":{"test":{"type":"mysql","connectionString":"cs"},"prod":{"type":"sqlserver","connectionString":"cs"}}}}""");
        string json = await tool.ListProjects(project: "erp-system", environment: "staging", format: "json");

        using var doc = JsonDocument.Parse(json);
        Assert.False(doc.RootElement.GetProperty("success").GetBoolean());
        Assert.Equal("ENVIRONMENT_NOT_FOUND", doc.RootElement.GetProperty("errorCode").GetString());
        Assert.Contains("staging", doc.RootElement.GetProperty("error").GetString());

        // 兜底：返回该项目全环境详情（对象数组，非名字数组）
        Assert.True(doc.RootElement.TryGetProperty("environments", out JsonElement envs));
        Assert.Equal(2, envs.GetArrayLength());
        Assert.True(envs[0].TryGetProperty("name", out _));
        Assert.True(envs[0].TryGetProperty("type", out _)); // 详情对象，含运行参数
        // 不应有 availableProjects（那是项目兜底）
        Assert.False(doc.RootElement.TryGetProperty("availableProjects", out _));
    }

    [Fact]
    public async Task EnvironmentNotFound_Text_DoesNotProbeAnyEnvironment()
    {
        var tool = CreateTool("""{"erp-system":{"defaultEnvironment":"prod","environments":{"test":{"type":"mysql","connectionString":"cs"},"prod":{"type":"sqlserver","connectionString":"cs"}}}}""");

        string text = await tool.ListProjects(project: "erp-system", environment: "staging");

        // text 档只返回 FAIL 单行、不渲染任何环境：不得为该项目全部环境发起后台采集
        Assert.StartsWith("FAIL ENVIRONMENT_NOT_FOUND: 环境不存在: staging", text);
        await AssertNoProbeAsync(0, "text 档环境不存在时不触发采集");
    }

    // ───────── 行为 5：project 不存在 → PROJECT_NOT_FOUND + 项目名列表 ─────────

    [Fact]
    public async Task ProjectNotFound_ReturnsProjectNameArray()
    {
        var tool = CreateTool("""{"erp-system":{"defaultEnvironment":"prod","environments":{"prod":{"type":"sqlserver","connectionString":"cs"}}},"crm-mysql":{"defaultEnvironment":"prod","environments":{"prod":{"type":"mysql","connectionString":"cs"}}}}""");
        string json = await tool.ListProjects(project: "nope", format: "json");

        using var doc = JsonDocument.Parse(json);
        Assert.False(doc.RootElement.GetProperty("success").GetBoolean());
        Assert.Equal("PROJECT_NOT_FOUND", doc.RootElement.GetProperty("errorCode").GetString());
        Assert.Contains("nope", doc.RootElement.GetProperty("error").GetString());

        // 兜底：availableProjects 是字符串数组（非对象数组）
        Assert.True(doc.RootElement.TryGetProperty("availableProjects", out JsonElement available));
        Assert.Equal(JsonValueKind.String, available[0].ValueKind); // 关键：字符串而非对象
        Assert.Equal("erp-system", available[0].GetString());
        Assert.Equal("crm-mysql", available[1].GetString());
        // 不应有 environments 字段
        Assert.False(doc.RootElement.TryGetProperty("environments", out _));
    }

    // ───────── 边界：project 不存在时，environment 传了也忽略 ─────────

    [Fact]
    public async Task ProjectNotFound_EnvironmentIgnored_PrecedenceProjectFirst()
    {
        var tool = CreateTool("""{"erp-system":{"defaultEnvironment":"prod","environments":{"prod":{"type":"sqlserver","connectionString":"cs"}}}}""");
        // project 不存在 + environment 也传了 → 应只返回 PROJECT_NOT_FOUND（判断顺序：先 project）
        string json = await tool.ListProjects(project: "nope", environment: "whatever", format: "json");

        using var doc = JsonDocument.Parse(json);
        Assert.False(doc.RootElement.GetProperty("success").GetBoolean());
        Assert.Equal("PROJECT_NOT_FOUND", doc.RootElement.GetProperty("errorCode").GetString());
        Assert.True(doc.RootElement.TryGetProperty("availableProjects", out _));
        Assert.False(doc.RootElement.TryGetProperty("environments", out _)); // 不走环境兜底
    }

    // ───────── 边界：空白字符串等同未传 ─────────

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task BlankProject_TreatedAsNotProvided(string? blankProject)
    {
        var tool = CreateTool("""{"erp-system":{"defaultEnvironment":"prod","environments":{"prod":{"type":"sqlserver","connectionString":"cs"}}}}""");
        string json = await tool.ListProjects(project: blankProject, format: "json");

        using var doc = JsonDocument.Parse(json);
        // 空白 project 等同未传 → 返回项目索引（success）
        Assert.True(doc.RootElement.GetProperty("success").GetBoolean());
        Assert.True(doc.RootElement.GetProperty("projects")[0].TryGetProperty("name", out _));
        Assert.False(doc.RootElement.GetProperty("projects")[0].TryGetProperty("environments", out _));
    }

    [Fact]
    public async Task BlankEnvironment_TreatedAsNotProvided()
    {
        var tool = CreateTool("""{"erp-system":{"defaultEnvironment":"prod","environments":{"prod":{"type":"sqlserver","connectionString":"cs"},"test":{"type":"mysql","connectionString":"cs"}}}}""");
        // project 传了，environment 为空白 → 等同只传 project → 返回该项目全环境
        string json = await tool.ListProjects(project: "erp-system", environment: "  ", format: "json");

        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.GetProperty("success").GetBoolean());
        JsonElement envs = doc.RootElement.GetProperty("projects")[0].GetProperty("environments");
        Assert.Equal(2, envs.GetArrayLength()); // 返回全部环境，而非单环境
    }

    // ───────── 边界：项目存在但无环境 ─────────

    [Fact]
    public async Task ProjectWithoutEnvironments_ReturnsEmptyEnvironmentsArray()
    {
        // environments 为空字典（理论合法边界）
        var tool = CreateTool("""{"empty-proj":{"defaultEnvironment":null,"environments":{}}}""");
        string json = await tool.ListProjects(project: "empty-proj", format: "json");

        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.GetProperty("success").GetBoolean());
        JsonElement envs = doc.RootElement.GetProperty("projects")[0].GetProperty("environments");
        Assert.Equal(0, envs.GetArrayLength()); // 空环境数组
    }

    // ───────── 边界：环境详情含 databaseName（从连接串按类型解析）─────────

    [Fact]
    public async Task EnvironmentDetails_IncludesDatabaseName_FromConnectionString()
    {
        var tool = CreateTool("""{"erp-system":{"defaultEnvironment":"prod","environments":{"prod":{"type":"sqlserver","connectionString":"Server=.;Initial Catalog=OrderDb;User Id=sa;Password=p;"}}}}""");
        string json = await tool.ListProjects(project: "erp-system", environment: "prod", format: "json");

        using var doc = JsonDocument.Parse(json);
        JsonElement env = doc.RootElement.GetProperty("projects")[0].GetProperty("environments")[0];
        Assert.Equal("OrderDb", env.GetProperty("databaseName").GetString());
    }

    // ───────── T7：环境详情暴露 allowWrite（非生产透传）─────────

    [Fact]
    public async Task ListProjects_Project_Environment_Exposes_AllowWrite()
    {
        // dev 环境显式配置 allowWrite=true（非生产），应透传到 db_list 输出
        var tool = CreateTool("""{"erp-system":{"defaultEnvironment":"dev","environments":{"dev":{"type":"sqlserver","connectionString":"cs","allowWrite":true}}}}""");
        string json = await tool.ListProjects(project: "erp-system", environment: "dev", format: "json");

        using var doc = JsonDocument.Parse(json);
        JsonElement env = doc.RootElement.GetProperty("projects")[0].GetProperty("environments")[0];
        Assert.True(env.GetProperty("allowWrite").GetBoolean());
    }

    // ───────── text 档（缺省）：纯文本形状（行为矩阵结构断言走上方 json 档） ─────────

    [Fact]
    public async Task TextDefault_Index_EachProjectOneLine()
    {
        var tool = CreateTool("""{"erp-system":{"defaultEnvironment":"prod","environments":{"prod":{"type":"sqlserver","connectionString":"cs"}}},"crm-mysql":{"defaultEnvironment":"test","environments":{"test":{"type":"mysql","connectionString":"cs"}}}}""");
        string text = await tool.ListProjects();

        Assert.Equal("erp-system (default prod)\ncrm-mysql (default test)", text);
    }

    [Fact]
    public async Task TextDefault_Environments_HeaderAndAlignedRows()
    {
        var tool = CreateTool("""{"erp-system":{"defaultEnvironment":"prod","environments":{"test":{"type":"mysql","connectionString":"Database=testdb;","maxRows":500},"prod":{"type":"sqlserver","isProduction":true,"connectionString":"Server=.;Initial Catalog=OrderDb;"}}}}""");
        string text = await tool.ListProjects(project: "erp-system");

        // 项目头行 + 每环境一行（tab 分列）：name type databaseName prod write maxRows；
        // databaseName 从连接串解析（test 无 Database= 前缀差异，mysql 取 testdb），prod 未配 maxRows 用默认 1000；
        // 环境行之后跟一行 info（未采集完成 → 采集中）
        Assert.Equal(
            "erp-system (default prod)\n" +
            "test\tmysql\ttestdb\tprod=n\twrite=n\tmaxRows=500\n" +
            "  info\t采集中\n" +
            "prod\tsqlserver\tOrderDb\tprod=y\twrite=n\tmaxRows=1000\n" +
            "  info\t采集中",
            text);
    }

    [Fact]
    public async Task TextDefault_SingleEnvironment_OnlyRequestedRow()
    {
        var tool = CreateTool("""{"erp-system":{"defaultEnvironment":"prod","environments":{"test":{"type":"mysql","connectionString":"cs"},"prod":{"type":"sqlserver","isProduction":true,"connectionString":"cs"}}}}""");
        string text = await tool.ListProjects(project: "erp-system", environment: "prod");

        string[] lines = text.Split('\n');
        Assert.Equal(3, lines.Length); // 头行 + 单环境行 + info 行
        Assert.StartsWith("prod\tsqlserver", lines[1]);
        Assert.Equal("  info\t采集中", lines[2]);
        Assert.DoesNotContain("\ntest\t", text);
    }

    [Fact]
    public async Task TextDefault_Error_FailLineWithFallbackInMessage()
    {
        var tool = CreateTool("""{"erp-system":{"defaultEnvironment":"prod","environments":{"prod":{"type":"sqlserver","connectionString":"cs"}}}}""");
        string text = await tool.ListProjects(project: "nope");

        // 兜底项目列表并入 error 文案（可用项目已含在消息中）
        Assert.StartsWith("FAIL PROJECT_NOT_FOUND: 项目不存在: nope。可用项目: erp-system", text);
    }

    // ───────── 环境实际信息（info）：text 四种状态与 json 四种状态 ─────────

    [Fact]
    public async Task Json_PendingInfo_HasOnlyStatus()
    {
        var tool = CreateTool("""{"p":{"defaultEnvironment":"e","environments":{"e":{"type":"sqlserver","connectionString":"cs"}}}}""");
        string json = await tool.ListProjects(project: "p", format: "json");

        using var doc = JsonDocument.Parse(json);
        JsonElement info = doc.RootElement.GetProperty("projects")[0].GetProperty("environments")[0].GetProperty("info");
        Assert.Equal("pending", info.GetProperty("status").GetString());
        // pending 时 info 只有 status 一个属性，不带 collectedAt / error / partial
        Assert.Single(info.EnumerateObject());
    }

    [Fact]
    public async Task Text_OkInfo_FieldsInOrderThenDate()
    {
        var tool = CreateTool("""{"p":{"defaultEnvironment":"e","environments":{"e":{"type":"sqlserver","connectionString":"Server=.;Initial Catalog=OrderDb;"}}}}""");
        _probeHandler = (_, _) => Task.FromResult(SqlServerCore());
        EnvironmentInfoView view = await _service!.RefreshAsync("p", "e", Resolve("p", "e"));
        Assert.Equal(EnvironmentInfoStatus.Ok, view.Status);

        string text = await tool.ListProjects(project: "p");

        // 字段按 ver、iso、类型专属、ro、priv、cs、tz 顺序输出，行尾是采集日期（本地时间）
        string date = view.CollectedAt!.Value.LocalDateTime.ToString("MM-dd", CultureInfo.InvariantCulture);
        Assert.Equal(
            "p (default e)\n" +
            "e\tsqlserver\tOrderDb\tprod=n\twrite=n\tmaxRows=1000\n" +
            "  info\tver=13.0.1601.5 iso=READ_COMMITTED rcsi=on snapshot=on ro=n priv=sysadmin cs=n tz=+08:00 @" + date,
            text);
    }

    [Fact]
    public async Task Text_FailedInfo_ShowsCategoryAndTime()
    {
        var tool = CreateTool("""{"p":{"defaultEnvironment":"e","environments":{"e":{"type":"sqlserver","connectionString":"cs"}}}}""");
        _probeHandler = (_, _) => Task.FromResult(Fail("connection refused"));
        EnvironmentInfoView view = await _service!.RefreshAsync("p", "e", Resolve("p", "e"));
        Assert.Equal(EnvironmentInfoStatus.Failed, view.Status);

        string text = await tool.ListProjects(project: "p");

        // 只展示失败类别，不透出驱动原始报错；失败行带采集时间（本地时间）
        string time = view.CollectedAt!.Value.LocalDateTime.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
        string[] lines = text.Split('\n');
        Assert.Equal(3, lines.Length);
        Assert.Equal("  info\t采集失败:连不上 @" + time, lines[2]);
    }

    [Fact]
    public async Task Json_PartialInfo_HasFactsAndPartialArray()
    {
        var tool = CreateTool("""{"p":{"defaultEnvironment":"e","environments":{"e":{"type":"mysql","connectionString":"cs"}}}}""");
        // iso 组（可选）两个变体都失败 → partial；core 与 grants 成功
        _probeHandler = (sql, _) =>
            sql.Contains("isolation", StringComparison.Ordinal) ? Task.FromResult(Fail("permission denied"))
            : sql.Contains("USER_PRIVILEGES", StringComparison.Ordinal) ? Task.FromResult(OkNoRows("priv"))
            : Task.FromResult(MySqlCore());
        EnvironmentInfoView view = await _service!.RefreshAsync("p", "e", Resolve("p", "e"));
        Assert.Equal(EnvironmentInfoStatus.Partial, view.Status);

        string json = await tool.ListProjects(project: "p", format: "json");

        using var doc = JsonDocument.Parse(json);
        JsonElement info = doc.RootElement.GetProperty("projects")[0].GetProperty("environments")[0].GetProperty("info");
        Assert.Equal("partial", info.GetProperty("status").GetString());
        // 字段顺序与 text 档一致（取到的字段 → status → collectedAt → partial）
        Assert.Equal(
            new[] { "ver", "autocommit", "mode", "tblCase", "ro", "priv", "cs", "tz", "status", "collectedAt", "partial" },
            info.EnumerateObject().Select(property => property.Name));
        Assert.Equal(
            view.CollectedAt!.Value.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture),
            info.GetProperty("collectedAt").GetString());
        Assert.Equal("iso:无权限", Assert.Single(info.GetProperty("partial").EnumerateArray()).GetString());

        // text 档同一视图：字段照常输出，未取到的组追加在行尾
        string text = await tool.ListProjects(project: "p");
        string date = view.CollectedAt!.Value.LocalDateTime.ToString("MM-dd", CultureInfo.InvariantCulture);
        Assert.Equal(
            "p (default e)\n" +
            "e\tmysql\t\\N\tprod=n\twrite=n\tmaxRows=1000\n" +
            "  info\tver=8.0.28 autocommit=1 mode= tblCase=ci ro=n priv=normal cs=n tz=+08:00 partial=iso:无权限 @" + date,
            text);
    }

    [Fact]
    public async Task EnvironmentNameDifferentCase_RecordUsesCanonicalKey()
    {
        // 配置里的环境键是 "Prod"，调用方传 "PROD"
        var tool = CreateTool("""{"p":{"defaultEnvironment":"Prod","environments":{"Prod":{"type":"sqlserver","connectionString":"cs"}}}}""");
        _probeHandler = (_, _) => Task.FromResult(SqlServerCore());

        string json = await tool.ListProjects(project: "p", environment: "PROD", format: "json");

        // 环境名匹配不区分大小写：走的是单环境成功分支，不是 ENVIRONMENT_NOT_FOUND
        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.GetProperty("success").GetBoolean());
        Assert.False(doc.RootElement.TryGetProperty("errorCode", out _));
        JsonElement env = Assert.Single(
            doc.RootElement.GetProperty("projects")[0].GetProperty("environments").EnumerateArray());
        // 输出用配置里的写法（不是调用方传入的大小写）；落盘也用配置里的规范键（下方断言）
        Assert.Equal("Prod", env.GetProperty("name").GetString());

        // 请求触发的后台采集落盘时用配置里的规范键（而不是调用方的大小写）
        await UntilAsync(() => LoadRecords().Count == 1, "环境信息记录写入");
        EnvironmentInfoRecord record = Assert.Single(LoadRecords().Values);
        Assert.Equal("p", record.Project);
        Assert.Equal("Prod", record.Environment);
    }

    [Fact]
    public async Task EnvironmentNameDifferentCase_TextOutputContainsEnvironmentLine()
    {
        // 配置里的环境键是 "Prod"，调用时传 "prod"：查找忽略大小写，输出必须是配置里的写法
        var tool = CreateTool("""{"p":{"defaultEnvironment":"Prod","environments":{"Prod":{"type":"sqlserver","connectionString":"cs"}}}}""");

        string text = await tool.ListProjects(project: "p", environment: "prod");

        // 默认探测桩阻塞，视图恒为"采集中"
        Assert.Equal(
            "p (default Prod)\n" +
            "Prod\tsqlserver\t\\N\tprod=n\twrite=n\tmaxRows=1000\n" +
            "  info\t采集中",
            text);
    }

    [Fact]
    public async Task ProjectNameDifferentCase_OutputUsesConfiguredName()
    {
        // 配置里的项目键是 "MyProj"，调用时传 "myproj"：text 的头行与环境行、json 的 name 都用配置里的写法
        var tool = CreateTool("""{"MyProj":{"defaultEnvironment":"Prod","environments":{"Prod":{"type":"sqlserver","connectionString":"cs"}}}}""");
        _probeHandler = (_, _) => Task.FromResult(SqlServerCore());

        string text = await tool.ListProjects(project: "myproj", environment: "PROD");
        string json = await tool.ListProjects(project: "myproj", environment: "PROD", format: "json");

        Assert.StartsWith("MyProj (default Prod)\nProd\t", text);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("MyProj", doc.RootElement.GetProperty("projects")[0].GetProperty("name").GetString());
    }

    [Fact]
    public async Task ProjectNameDifferentCase_EnvironmentNotFound_EchoesCallerSpelling()
    {
        // 报错文案仍回显调用方的写法，方便对照自己传了什么
        var tool = CreateTool("""{"MyProj":{"defaultEnvironment":"Prod","environments":{"Prod":{"type":"sqlserver","connectionString":"cs"}}}}""");

        string text = await tool.ListProjects(project: "myproj", environment: "nosuch");

        Assert.Equal("FAIL ENVIRONMENT_NOT_FOUND: 环境不存在: nosuch。项目 myproj 可用环境: Prod", text);
    }

    [Fact]
    public async Task EnvironmentNotFound_Fallback_EnvironmentsIncludeInfo()
    {
        var tool = CreateTool("""{"p":{"defaultEnvironment":"a","environments":{"a":{"type":"mysql","connectionString":"cs"},"b":{"type":"sqlserver","connectionString":"cs"}}}}""");
        string json = await tool.ListProjects(project: "p", environment: "staging", format: "json");

        using var doc = JsonDocument.Parse(json);
        Assert.Equal("ENVIRONMENT_NOT_FOUND", doc.RootElement.GetProperty("errorCode").GetString());
        JsonElement envs = doc.RootElement.GetProperty("environments");
        Assert.Equal(2, envs.GetArrayLength());
        // 兜底列表与项目全环境响应共用同一构造器：每个环境都带 info
        Assert.All(envs.EnumerateArray(), env =>
        {
            JsonElement info = env.GetProperty("info");
            Assert.Equal("pending", info.GetProperty("status").GetString());
            Assert.Single(info.EnumerateObject());
        });
    }

    // ───────── 展示形态的显式契约（B8）与请求路径不阻塞（B10） ─────────

    [Fact]
    public async Task Json_OkInfo_FieldsThenStatusAndCollectedAt_SingleEnvironment()
    {
        var tool = CreateTool("""{"p":{"defaultEnvironment":"e","environments":{"e":{"type":"sqlserver","connectionString":"Server=.;Initial Catalog=OrderDb;"}}}}""");
        _probeHandler = (_, _) => Task.FromResult(SqlServerCore());
        EnvironmentInfoView view = await _service!.RefreshAsync("p", "e", Resolve("p", "e"));
        Assert.Equal(EnvironmentInfoStatus.Ok, view.Status);

        string json = await tool.ListProjects(project: "p", environment: "e", format: "json");

        using var doc = JsonDocument.Parse(json);
        JsonElement env = Assert.Single(
            doc.RootElement.GetProperty("projects")[0].GetProperty("environments").EnumerateArray());
        JsonElement info = env.GetProperty("info");
        // ok：字段按设计顺序在前，随后 status 与 collectedAt；不带 error / partial
        Assert.Equal(
            new[] { "ver", "iso", "rcsi", "snapshot", "ro", "priv", "cs", "tz", "status", "collectedAt" },
            info.EnumerateObject().Select(property => property.Name));
        Assert.Equal("ok", info.GetProperty("status").GetString());
        Assert.Equal("13.0.1601.5", info.GetProperty("ver").GetString());
        Assert.Equal(
            view.CollectedAt!.Value.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture),
            info.GetProperty("collectedAt").GetString());
        Assert.False(info.TryGetProperty("error", out _));
        Assert.False(info.TryGetProperty("partial", out _));
    }

    [Fact]
    public async Task Json_FailedInfo_HasErrorCategory()
    {
        var tool = CreateTool("""{"p":{"defaultEnvironment":"e","environments":{"e":{"type":"sqlserver","connectionString":"cs"}}}}""");
        _probeHandler = (_, _) => Task.FromResult(Fail("connection refused"));
        EnvironmentInfoView view = await _service!.RefreshAsync("p", "e", Resolve("p", "e"));
        Assert.Equal(EnvironmentInfoStatus.Failed, view.Status);

        string json = await tool.ListProjects(project: "p", format: "json");

        using var doc = JsonDocument.Parse(json);
        JsonElement info = doc.RootElement.GetProperty("projects")[0].GetProperty("environments")[0].GetProperty("info");
        // failed：没有字段，status + collectedAt + error（原因类别，不是驱动原始报错）
        Assert.Equal(new[] { "status", "collectedAt", "error" }, info.EnumerateObject().Select(property => property.Name));
        Assert.Equal("failed", info.GetProperty("status").GetString());
        Assert.Equal("连不上", info.GetProperty("error").GetString());
        Assert.Equal(
            view.CollectedAt!.Value.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture),
            info.GetProperty("collectedAt").GetString());
    }

    [Fact]
    public async Task Text_MultipleOptionalGroupsFail_AppendsAllPartialEntries()
    {
        var tool = CreateTool("""{"p":{"defaultEnvironment":"e","environments":{"e":{"type":"oracle","connectionString":"cs"}}}}""");
        _probeHandler = (sql, _) => Task.FromResult(sql switch
        {
            _ when sql.Contains("DATABASE_ROLE", StringComparison.Ordinal) => Fail("permission denied"),
            _ when sql.Contains("V$INSTANCE", StringComparison.Ordinal) => Fail("permission denied"),
            _ when sql.Contains("NLS_CHARACTERSET", StringComparison.Ordinal) => OracleGrants(),
            _ => OracleCore()
        });
        EnvironmentInfoView view = await _service!.RefreshAsync("p", "e", Resolve("p", "e"));
        Assert.Equal(EnvironmentInfoStatus.Partial, view.Status);

        string text = await tool.ListProjects(project: "p");

        Assert.Contains(" partial=role:无权限,instance:无权限", text);
    }

    [Fact]
    public async Task Text_YesterdayRecord_ShowsItsOwnCollectionDate()
    {
        // 预置昨天的记录：服务构造时读入，渲染时必须带它自己的采集日期（不是今天）
        var tool = CreateTool(
            """{"p":{"defaultEnvironment":"e","environments":{"e":{"type":"sqlserver","connectionString":"cs"}}}}""",
            store =>
            {
                ResolvedDatabase db = store.GetResolved().Projects["p"].Environments["e"];
                SeedRecords(SeedRecord(db, DateTimeOffset.Now.AddDays(-1), "ok", facts: ("ver", "12.0.5600.0")));
            });

        string text = await tool.ListProjects(project: "p");

        string yesterday = DateTimeOffset.Now.AddDays(-1).LocalDateTime.ToString("MM-dd", CultureInfo.InvariantCulture);
        Assert.Contains($"  info\tver=12.0.5600.0 @{yesterday}", text);
    }

    [Fact]
    public async Task Text_OracleInfo_FieldsInDesignOrder()
    {
        var tool = CreateTool("""{"p":{"defaultEnvironment":"e","environments":{"e":{"type":"oracle","connectionString":"cs"}}}}""");
        _probeHandler = (sql, _) => Task.FromResult(sql switch
        {
            _ when sql.Contains("DATABASE_ROLE", StringComparison.Ordinal) => OracleRole(),
            _ when sql.Contains("V$INSTANCE", StringComparison.Ordinal) => OracleInstance(),
            _ when sql.Contains("NLS_CHARACTERSET", StringComparison.Ordinal) =>
                Ok(new[] { "charset", "dba_role", "any_table_privs" }, "AL32UTF8", 1m, 12m),
            _ => OracleCore()
        });
        EnvironmentInfoView view = await _service!.RefreshAsync("p", "e", Resolve("p", "e"));
        Assert.Equal(EnvironmentInfoStatus.Ok, view.Status);

        string text = await tool.ListProjects(project: "p");

        string[] lines = text.Split('\n');
        Assert.StartsWith(
            "  info\tver=19.0.0.0.0 iso=READ_COMMITTED dbRole=PHYSICAL_STANDBY schema=APP_SCHEMA " +
            "charset=AL32UTF8 ro=y priv=dba cs=y tz=+08:00 @",
            lines[2]);
    }

    [Fact]
    public async Task Text_PostgreSqlInfo_FieldsInDesignOrder()
    {
        var tool = CreateTool("""{"p":{"defaultEnvironment":"e","environments":{"e":{"type":"postgresql","connectionString":"cs"}}}}""");
        _probeHandler = (_, _) => Task.FromResult(PostgreSqlCore());
        EnvironmentInfoView view = await _service!.RefreshAsync("p", "e", Resolve("p", "e"));
        Assert.Equal(EnvironmentInfoStatus.Ok, view.Status);

        string text = await tool.ListProjects(project: "p");

        string[] lines = text.Split('\n');
        Assert.StartsWith(
            "  info\tver=14.5 iso=READ_COMMITTED inRecovery=f stmtTimeout=0 lockTimeout=0 " +
            "ro=n priv=sysadmin cs=y tz=+08:00 @",
            lines[2]);
    }

    [Fact]
    public async Task ProbeHandlerThrows_ListProjectsStillReturnsImmediately()
    {
        _probeHandler = (_, _) => throw new InvalidOperationException("桩直接抛出");
        var tool = CreateTool("""{"p":{"defaultEnvironment":"e","environments":{"e":{"type":"sqlserver","connectionString":"cs"}}}}""");

        Stopwatch stopwatch = Stopwatch.StartNew();
        string text = await tool.ListProjects(project: "p");
        stopwatch.Stop();

        // db_list 保持即时返回：探测抛异常也不得阻塞请求路径（宽松上界，避免负载下误报）
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(1), $"请求路径被探测阻塞：{stopwatch.Elapsed}");
        Assert.Contains("  info\t采集中", text);
    }

    // ───────── 辅助 ─────────

    /// <summary>默认桩：一直阻塞到服务释放（取消），保证取用路径上的视图恒为"采集中"。</summary>
    private static async Task<QueryResult> BlockingProbeAsync(string sql, CancellationToken ct)
    {
        await Task.Delay(Timeout.Infinite, ct);
        throw new InvalidOperationException("不可达：阻塞探测只应被取消");
    }

    /// <summary>有界窗口内断言这些桩没有新的探测调用。</summary>
    private Task AssertNoProbeAsync(int expectedCalls, string what)
        => TestSupport.AssertNoProbeAsync(_stubs.Values, expectedCalls, what);

    public void Dispose()
    {
        _service?.Dispose();
        _store?.Dispose();
        _loggerFactory.Dispose();
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* 测试清理，忽略 */ }
    }
}
