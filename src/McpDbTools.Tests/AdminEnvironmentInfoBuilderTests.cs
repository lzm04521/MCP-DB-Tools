using System.Globalization;
using System.Text.Json;
using McpDbTools.Server.Admin;
using McpDbTools.Server.Configuration;
using McpDbTools.Server.Database;

namespace McpDbTools.Tests;

/// <summary>
/// Admin 页面环境实际信息构造器的测试：字段顺序与中文名、值的展示文案、各状态的字段。
/// 契约见 doc/20261208-设计文档-Admin页面显示环境实际信息.md 第 5.2、5.3 节。
/// </summary>
public class AdminEnvironmentInfoBuilderTests
{
    private static readonly DateTimeOffset CollectedAt = new(2026, 12, 8, 13, 59, 42, TimeSpan.FromHours(8));

    /// <summary>构造视图；Pending 没有采集时间。</summary>
    private static EnvironmentInfoView View(
        EnvironmentInfoStatus status, IReadOnlyList<string> partial, string? error, params (string Key, string Value)[] facts)
        => new(status, facts.ToDictionary(f => f.Key, f => f.Value, StringComparer.Ordinal),
            status == EnvironmentInfoStatus.Pending ? null : CollectedAt, error, partial);

    private static string CollectedAtText()
        => CollectedAt.LocalDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    private static string Value(AdminEnvironmentInfoItem item, string key)
        => Assert.Single(item.Facts, f => f.Key == key).Value;

    // ============ 字段顺序与中文名 ============

    [Theory]
    [InlineData(DatabaseType.SqlServer, "ver,iso,rcsi,snapshot,ro,priv,cs,tz",
        "版本,隔离级别,读已提交行版本（RCSI）,快照隔离,数据库只读,账号权限,比较区分大小写,时区")]
    [InlineData(DatabaseType.MySql, "ver,iso,autocommit,mode,tblCase,ro,priv,cs,tz",
        "版本,隔离级别,自动提交,sql_mode,表名区分大小写,数据库只读,账号权限,比较区分大小写,时区")]
    [InlineData(DatabaseType.Oracle, "ver,iso,dbRole,schema,charset,ro,priv,cs,tz",
        "版本,隔离级别,数据库角色,当前 schema,字符集,数据库只读,账号权限,比较区分大小写,时区")]
    [InlineData(DatabaseType.PostgreSql, "ver,iso,inRecovery,stmtTimeout,lockTimeout,ro,priv,cs,tz",
        "版本,隔离级别,只读副本,语句超时,锁等待超时,数据库只读,账号权限,比较区分大小写,时区")]
    public void BuildItem_FactsFollowDbListOrder_WithChineseLabels(DatabaseType type, string expectedKeys, string expectedLabels)
    {
        // 字段故意倒序传入：顺序必须来自顺序表，不是字典顺序
        string[] keys = expectedKeys.Split(',');
        var facts = keys.Reverse().Select(k => (k, "v-" + k)).ToArray();

        AdminEnvironmentInfoItem item = AdminEnvironmentInfoBuilder.BuildItem(
            "myproj", "Test", type, View(EnvironmentInfoStatus.Ok, Array.Empty<string>(), null, facts), false);

        Assert.Equal(keys, item.Facts.Select(f => f.Key));
        Assert.Equal(expectedLabels.Split(','), item.Facts.Select(f => f.Label));
        Assert.Equal(keys.Select(k => "v-" + k), item.Facts.Select(f => f.Value));
        Assert.Equal("ok", item.Status);
        Assert.Equal("myproj", item.Project);
        Assert.Equal("Test", item.Environment);
        Assert.Equal(CollectedAtText(), item.CollectedAt);
    }

    // ============ 值的展示文案（设计文档 5.3） ============

    [Fact]
    public void BuildItem_DisplayValues_AreHumanized()
    {
        EnvironmentInfoView view = View(EnvironmentInfoStatus.Ok, Array.Empty<string>(), null,
            ("ro", "y"), ("cs", "n"), ("rcsi", "on"), ("snapshot", "off"), ("autocommit", "1"),
            ("tblCase", "ci"), ("inRecovery", "t"), ("priv", "sysadmin"), ("mode", ""), ("ver", "8.0.28"));

        AdminEnvironmentInfoItem item = AdminEnvironmentInfoBuilder.BuildItem("myproj", "Test", DatabaseType.SqlServer, view, false);

        Assert.Equal("是", Value(item, "ro"));
        Assert.Equal("否", Value(item, "cs"));
        Assert.Equal("开启", Value(item, "rcsi"));
        Assert.Equal("关闭", Value(item, "snapshot"));
        Assert.Equal("开启", Value(item, "autocommit"));
        Assert.Equal("否", Value(item, "tblCase"));
        Assert.Equal("是", Value(item, "inRecovery"));
        Assert.Equal("系统管理员", Value(item, "priv"));
        Assert.Equal("（空）", Value(item, "mode"));
        Assert.Equal("8.0.28", Value(item, "ver"));
    }

    [Fact]
    public void BuildItem_DisplayValues_OtherBranchesAndUnrecognizedRawValues()
    {
        EnvironmentInfoView view = View(EnvironmentInfoStatus.Ok, Array.Empty<string>(), null,
            ("ro", "n"), ("cs", "y"), ("rcsi", "weird"), ("autocommit", "0"), ("tblCase", "cs"), ("inRecovery", "f"));

        AdminEnvironmentInfoItem item = AdminEnvironmentInfoBuilder.BuildItem("myproj", "Test", DatabaseType.SqlServer, view, false);

        Assert.Equal("否", Value(item, "ro"));
        Assert.Equal("是", Value(item, "cs"));
        Assert.Equal("weird", Value(item, "rcsi"));
        Assert.Equal("关闭", Value(item, "autocommit"));
        Assert.Equal("是", Value(item, "tblCase"));
        Assert.Equal("否", Value(item, "inRecovery"));
        Assert.Equal("普通账号", Privilege("normal"));
        Assert.Equal("DBA", Privilege("dba"));

        string Privilege(string level)
            => Value(AdminEnvironmentInfoBuilder.BuildItem("myproj", "Test", DatabaseType.SqlServer,
                View(EnvironmentInfoStatus.Ok, Array.Empty<string>(), null, ("priv", level)), false), "priv");
    }

    [Fact]
    public void BuildItem_UnknownKey_GoesLastWithKeyAsLabelAndRawValue()
    {
        EnvironmentInfoView view = View(EnvironmentInfoStatus.Ok, Array.Empty<string>(), null,
            ("futureFlag", "x1"), ("ver", "13.0.1601.5"));

        AdminEnvironmentInfoItem item = AdminEnvironmentInfoBuilder.BuildItem("myproj", "Test", DatabaseType.SqlServer, view, false);

        Assert.Equal(new[] { "ver", "futureFlag" }, item.Facts.Select(f => f.Key));
        Assert.Equal("futureFlag", item.Facts[1].Label);
        Assert.Equal("x1", item.Facts[1].Value);
    }

    // ============ 各状态的字段 ============

    [Fact]
    public void BuildItem_Pending_HasNoFactsTimeErrorOrPartial()
    {
        AdminEnvironmentInfoItem item = AdminEnvironmentInfoBuilder.BuildItem(
            "myproj", "Test", DatabaseType.SqlServer, EnvironmentInfoRules.Pending().View, true);

        Assert.Equal("pending", item.Status);
        Assert.True(item.InFlight);
        Assert.Empty(item.Facts);
        Assert.Null(item.CollectedAt);
        Assert.Null(item.Error);
        Assert.Empty(item.Partial);
    }

    [Fact]
    public void BuildItem_Failed_HasErrorAndTime_NoFacts()
    {
        EnvironmentInfoView view = View(EnvironmentInfoStatus.Failed, Array.Empty<string>(), EnvironmentInfoRules.CategoryConnectTimeout);

        AdminEnvironmentInfoItem item = AdminEnvironmentInfoBuilder.BuildItem("myproj", "Test", DatabaseType.SqlServer, view, false);

        Assert.Equal("failed", item.Status);
        Assert.Equal("连接超时", item.Error);
        Assert.Equal(CollectedAtText(), item.CollectedAt);
        Assert.Empty(item.Facts);
        Assert.Empty(item.Partial);
    }

    [Fact]
    public void BuildItem_Partial_HasFactsAndMissingGroupsWithChineseLabels()
    {
        EnvironmentInfoView view = View(EnvironmentInfoStatus.Partial,
            new[] { "role:无权限", "grants:无权限", "weirdgroup" }, null, ("ver", "19.0.0.0.0"));

        AdminEnvironmentInfoItem item = AdminEnvironmentInfoBuilder.BuildItem("myproj", "Test", DatabaseType.Oracle, view, false);

        Assert.Equal("partial", item.Status);
        Assert.Equal("19.0.0.0.0", Value(item, "ver"));
        Assert.Null(item.Error);
        Assert.Equal(
            new[] { ("role", "数据库角色", "无权限"), ("grants", "权限与字符集", "无权限"), ("weirdgroup", "weirdgroup", "") },
            item.Partial.Select(p => (p.Group, p.Label, p.Reason)).ToArray());
    }

    // ============ 整份快照与 JSON 属性名 ============

    [Fact]
    public void Build_MapsEveryEnvironment_AndJsonUsesThePropertyNamesThePageReads()
    {
        var snapshot = new Dictionary<EnvKey, (DatabaseType Type, EnvironmentInfoView View, bool InFlight)>
        {
            [new EnvKey("myproj", "Test")] = (DatabaseType.SqlServer,
                View(EnvironmentInfoStatus.Ok, Array.Empty<string>(), null, ("ver", "13.0.1601.5")), false),
            [new EnvKey("myproj", "Prod")] = (DatabaseType.SqlServer, EnvironmentInfoRules.Pending().View, true)
        };

        AdminEnvironmentInfoResponse response = AdminEnvironmentInfoBuilder.Build(snapshot);

        AdminEnvironmentInfoItem test = Assert.Single(response.Items, i => i.Environment == "Test");
        Assert.Equal("myproj", test.Project);
        Assert.Equal("13.0.1601.5", Value(test, "ver"));
        AdminEnvironmentInfoItem prod = Assert.Single(response.Items, i => i.Environment == "Prod");
        Assert.True(prod.InFlight);

        using JsonDocument json = JsonDocument.Parse(JsonSerializer.Serialize(response));
        JsonElement item = json.RootElement.GetProperty("items")[0];
        Assert.Equal(
            new[] { "project", "environment", "status", "inFlight", "collectedAt", "error", "partial", "facts" },
            item.EnumerateObject().Select(p => p.Name).ToArray());
        Assert.Equal(new[] { "key", "label", "value" }, item.GetProperty("facts")[0].EnumerateObject().Select(p => p.Name).ToArray());
    }
}
