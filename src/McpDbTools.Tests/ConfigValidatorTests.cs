using System.Text.Json;
using McpDbTools.Server.Configuration;

namespace McpDbTools.Tests;

/// <summary>
/// 配置内容校验的测试：声明为非可空的节点不能是 null，问题文案带路径；
/// 合法配置（省略节点、空对象、可空节点写 null）不报错。
/// </summary>
public class ConfigValidatorTests
{
    private static DatabasesConfig Parse(string json)
        => JsonSerializer.Deserialize<DatabasesConfig>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

    [Fact]
    public void FindNullProblems_ValidConfig_ReturnsEmpty()
    {
        // 可空节点写 null、省略 connectionString、connectionString 为空串、项目没有环境：都合法
        Assert.Empty(ConfigValidator.FindNullProblems(
            Parse("""{"maintenance":null,"databases":{"myproj":{"displayName":null,"defaultEnvironment":null,"environments":{"prod":{"type":"sqlserver"},"blank":{"type":"sqlserver","connectionString":""}}},"empty":{}}}""")));
        Assert.Empty(ConfigValidator.FindNullProblems(Parse("""{"databases":{}}""")));
        Assert.Empty(ConfigValidator.FindNullProblems(new DatabasesConfig()));
    }

    [Theory]
    [InlineData("""{"databases":null}""", "databases 不能为 null（可省略或写 {}）")]
    [InlineData("""{"databases":{"myproj":null}}""", "databases →「myproj」的值不能为空（应为对象）")]
    [InlineData("""{"databases":{"myproj":{"environments":null}}}""", "databases →「myproj」→ environments 不能为 null（可省略或写 {}）")]
    [InlineData("""{"databases":{"myproj":{"environments":{"prod":null}}}}""", "databases →「myproj」→ environments →「prod」的值不能为空（应为对象）")]
    [InlineData("""{"databases":{"myproj":{"environments":{"prod":{"type":"sqlserver","connectionString":null}}}}}""", "databases →「myproj」→ environments →「prod」→ connectionString 不能为 null（可省略）")]
    [InlineData("""{"databases":{"myproj":{"environments":{"prod":{"type":"sqlserver","disabledKeywords":null}}}}}""", "databases →「myproj」→ environments →「prod」→ disabledKeywords 不能为 null（可省略或写 []）")]
    public void FindNullProblems_NullInNonNullableNode_ReturnsMessageWithPath(string json, string expected)
        => Assert.Equal(new[] { expected }, ConfigValidator.FindNullProblems(Parse(json)));

    [Fact]
    public void FindNullProblems_MultipleProblems_ListsAllInOrder()
    {
        var config = Parse("""{"databases":{"alpha":null,"beta":{"environments":{"prod":null}},"gamma":{"environments":{"prod":{"disabledKeywords":null}}}}}""");

        Assert.Equal(new[]
        {
            "databases →「alpha」的值不能为空（应为对象）",
            "databases →「beta」→ environments →「prod」的值不能为空（应为对象）",
            "databases →「gamma」→ environments →「prod」→ disabledKeywords 不能为 null（可省略或写 []）",
        }, ConfigValidator.FindNullProblems(config));
    }

    [Fact]
    public void FindNullProblems_DictionaryOnly_UsesDatabasesPrefix()
    {
        var projects = JsonSerializer.Deserialize<Dictionary<string, ProjectConfig>>("""{"myproj":null}""")!;

        Assert.Equal(new[] { "databases →「myproj」的值不能为空（应为对象）" }, ConfigValidator.FindNullProblems(projects));
    }
}
