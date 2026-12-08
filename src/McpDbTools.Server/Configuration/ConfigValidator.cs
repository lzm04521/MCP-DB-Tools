namespace McpDbTools.Server.Configuration;

/// <summary>
/// 配置内容校验：模型里声明为非可空的节点不能是 null。
/// <para>
/// 反序列化对 "项目名": null 这样的写法不报错，只会留下值为 null 的条目，之后在每个解引用处抛空引用。
/// 加载 config.json 与导入合并共用这一份检查，把问题一次列全并带上路径。
/// </para>
/// </summary>
internal static class ConfigValidator
{
    /// <summary>校验整个配置根。返回带路径的问题文案，没有问题返回空列表。</summary>
    internal static List<string> FindNullProblems(DatabasesConfig config)
    {
        var problems = new List<string>();
        if (config.Projects is null)
        {
            // databases 整个是 null：没有可以继续深入的结构
            problems.Add("databases 不能为 null（可省略或写 {}）");
            return problems;
        }

        problems.AddRange(FindNullProblems(config.Projects));
        return problems;
    }

    /// <summary>只校验 databases 字典（导入合并用），路径前缀固定为 databases。</summary>
    internal static List<string> FindNullProblems(Dictionary<string, ProjectConfig> projects)
    {
        var problems = new List<string>();
        // 值可能是 null（JSON 里写成 null），逐个判空
        foreach (var (projectName, project) in projects)
        {
            string projectPath = $"databases →「{projectName}」";
            if (project is null)
            {
                problems.Add($"{projectPath}的值不能为空（应为对象）");
                continue;
            }
            if (project.Environments is null)
            {
                problems.Add($"{projectPath}→ environments 不能为 null（可省略或写 {{}}）");
                continue;
            }

            foreach (var (envName, env) in project.Environments)
            {
                string envPath = $"{projectPath}→ environments →「{envName}」";
                if (env is null)
                {
                    problems.Add($"{envPath}的值不能为空（应为对象）");
                    continue;
                }
                if (env.ConnectionString is null)
                {
                    problems.Add($"{envPath}→ connectionString 不能为 null（可省略）");
                }
                if (env.DisabledKeywords is null)
                {
                    problems.Add($"{envPath}→ disabledKeywords 不能为 null（可省略或写 []）");
                }
            }
        }
        return problems;
    }
}
