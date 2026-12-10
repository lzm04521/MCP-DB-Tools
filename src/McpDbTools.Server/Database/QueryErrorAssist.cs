using System.Text.RegularExpressions;
using McpDbTools.Server.Configuration;

namespace McpDbTools.Server.Database;

/// <summary>
/// db_query 错误自愈的纯函数部分（doc/20260901 P1）：猜列名/表名类失败（约占全部失败 40%）的
/// 错误消息分类（SQL Server 另按驱动错误号分类）、SQL 表名启发式提取、列清单按与猜错列名的
/// 相近程度排序、辅助文本格式化。查询编排在 DbQueryTool（走并发闸门与审计）。
/// </summary>
public static class QueryErrorAssist
{
    public enum AssistKind { None, InvalidColumn, InvalidTable }

    /// <summary>分类结果：Kind + 从错误消息提取的坏列名/表名（ORA-00942 不含名字，为 null）。</summary>
    public sealed record ErrorSignal(AssistKind Kind, string? BadName)
    {
        /// <summary>全部坏名：SQL Server 207 一次报多列时为多个；其余路径为单元素或空。</summary>
        public IReadOnlyList<string> BadNames { get; init; } = Array.Empty<string>();
    }

    // 四方言"列名/表名不存在"错误家族（IgnoreCase，匹配错误消息任意位置）
    private static readonly Regex SsInvalidColumn = new(@"Invalid column name '(?<n>[^']+)'", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SsInvalidTable = new(@"Invalid object name '(?<n>[^']+)'", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex MyUnknownColumn = new(@"Unknown column '(?<n>[^']+)'", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex MyTableMissing = new(@"Table '(?<n>[^']+)' doesn't exist", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    // 别名限定（"S"."STATE"）取最后一段列名：以前会把别名 S 当成坏列名
    private static readonly Regex OraInvalidIdentifier = new(@"ORA-00904:\s*(?:""[^""]*""\.)*""(?<n>[^""]+)""", RegexOptions.Compiled);
    private static readonly Regex OraTableMissing = new(@"ORA-00942", RegexOptions.Compiled);
    private static readonly Regex PgColumnMissing = new(@"column ""(?<n>[^""]+)"" does not exist", RegexOptions.Compiled);
    private static readonly Regex PgRelationMissing = new(@"relation ""(?<n>[^""]+)"" does not exist", RegexOptions.Compiled);

    // SQL Server 错误消息里的第一个单引号内容（中英文消息同形：列名 'x' 无效。/ Invalid column name 'x'）
    private static readonly Regex QuotedName = new(@"'(?<n>[^']+)'", RegexOptions.Compiled);

    // SQL Server 错误号：208 对象名无效、207 列名无效（按错误号分类，中文实例的消息正则认不出）
    private const int SsInvalidObjectNumber = 208;
    private const int SsInvalidColumnNumber = 207;

    /// <summary>
    /// 按数据库类型分类错误消息。未命中已知家族返回 None（超时/语法错/权限等不做辅助）。
    /// </summary>
    public static ErrorSignal Classify(DatabaseType type, string errorMessage)
        => Classify(type, errorMessage, Array.Empty<VendorError>());

    /// <summary>
    /// 按数据库类型分类错误消息。SQL Server 优先按驱动错误号（208 先于 207，整表不存在时列错误是派生噪音），
    /// 其余方言与没有命中错误号的场景走消息正则兜底。
    /// </summary>
    public static ErrorSignal Classify(DatabaseType type, string errorMessage, IReadOnlyList<VendorError> vendorErrors)
    {
        if (type == DatabaseType.SqlServer)
        {
            ErrorSignal? byNumber = ClassifySqlServerByErrorNumber(vendorErrors);
            if (byNumber is not null)
            {
                return byNumber;
            }
        }

        Match m;
        switch (type)
        {
            case DatabaseType.SqlServer:
                m = SsInvalidColumn.Match(errorMessage);
                if (m.Success) return Build(AssistKind.InvalidColumn, badName: m.Groups["n"].Value);
                m = SsInvalidTable.Match(errorMessage);
                if (m.Success) return Build(AssistKind.InvalidTable, badName: m.Groups["n"].Value);
                break;
            case DatabaseType.MySql:
                m = MyUnknownColumn.Match(errorMessage);
                if (m.Success) return Build(AssistKind.InvalidColumn, badName: m.Groups["n"].Value);
                m = MyTableMissing.Match(errorMessage);
                if (m.Success) return Build(AssistKind.InvalidTable, badName: m.Groups["n"].Value);
                break;
            case DatabaseType.Oracle:
                m = OraInvalidIdentifier.Match(errorMessage);
                if (m.Success) return Build(AssistKind.InvalidColumn, badName: m.Groups["n"].Value);
                if (OraTableMissing.IsMatch(errorMessage)) return Build(AssistKind.InvalidTable);
                break;
            case DatabaseType.PostgreSql:
                m = PgColumnMissing.Match(errorMessage);
                if (m.Success) return Build(AssistKind.InvalidColumn, badName: m.Groups["n"].Value);
                m = PgRelationMissing.Match(errorMessage);
                if (m.Success) return Build(AssistKind.InvalidTable, badName: m.Groups["n"].Value);
                break;
        }
        return new ErrorSignal(AssistKind.None, null);
    }

    /// <summary>SQL Server 按错误号分类；没有 208/207 时返回 null 交给消息正则兜底。</summary>
    private static ErrorSignal? ClassifySqlServerByErrorNumber(IReadOnlyList<VendorError> vendorErrors)
    {
        // 208 先于 207：整张表不存在时列名报错是派生噪音
        foreach (VendorError e in vendorErrors)
        {
            if (e.Number == SsInvalidObjectNumber)
            {
                return Build(AssistKind.InvalidTable, badName: FirstQuotedName(e.Message));
            }
        }

        bool sawInvalidColumn = false;
        var names = new List<string>();
        foreach (VendorError e in vendorErrors)
        {
            if (e.Number != SsInvalidColumnNumber) continue;
            sawInvalidColumn = true;
            string? name = FirstQuotedName(e.Message);
            if (name is not null)
            {
                names.Add(name);
            }
        }
        return sawInvalidColumn ? Build(AssistKind.InvalidColumn, badNames: names) : null;
    }

    private static string? FirstQuotedName(string message)
    {
        Match m = QuotedName.Match(message);
        return m.Success ? m.Groups["n"].Value : null;
    }

    /// <summary>
    /// 统一整理 BadNames：已取到多个名字就用它们，否则单坏名转单元素、没有名字为空；
    /// BadName 取首个名字，保持既有调用方（表名错误、Oracle 单名）不变。
    /// </summary>
    private static ErrorSignal Build(AssistKind kind, IReadOnlyList<string>? badNames = null, string? badName = null)
    {
        IReadOnlyList<string> all = badNames is { Count: > 0 }
            ? badNames
            : badName is not null
                ? new[] { badName }
                : Array.Empty<string>();
        return new ErrorSignal(kind, all.Count > 0 ? all[0] : null) { BadNames = all };
    }

    // FROM/JOIN/UPDATE/INTO 后的标识符（可带 schema 前缀）；首字符须字母/下划线——天然跳过子查询括号
    private static readonly Regex TableRefPattern = new(
        @"\b(?:FROM|JOIN|UPDATE|INTO)\s+([A-Za-z_][A-Za-z0-9_$#]*(?:\.[A-Za-z_][A-Za-z0-9_$#]*)?)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// 从 SQL 启发式提取引用的表名（不含 CTE 剔除——CTE 名查列清单会空结果被自然跳过）。
    /// 按出现顺序去重（忽略大小写），最多 3 个。提取不到返回空列表（调用方不辅助）。
    /// </summary>
    public static IReadOnlyList<string> ExtractTableNames(string sql)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = new List<string>();
        foreach (Match m in TableRefPattern.Matches(sql))
        {
            if (seen.Add(m.Groups[1].Value))
            {
                names.Add(m.Groups[1].Value);
                if (names.Count >= 3)
                {
                    break;
                }
            }
        }
        return names;
    }

    // 坏名进入 LIKE/列清单查询前的最小安全校验：纯标识符（拒绝引号/空白/通配符混入消息提取值）
    private static readonly Regex PlainIdentifier = new(@"^[A-Za-z_][A-Za-z0-9_$#]*$", RegexOptions.Compiled);

    /// <summary>坏名是否为纯标识符（可安全用于辅助查询）；schema.table 形式取末段后校验。</summary>
    public static bool IsPlainIdentifier(string? name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        string bare = StripSchema(name);
        return PlainIdentifier.IsMatch(bare);
    }

    /// <summary>去掉 schema 前缀取末段（dbo.Users → Users；无点原样返回）。</summary>
    public static string StripSchema(string name)
    {
        int lastDot = name.LastIndexOf('.');
        return lastDot >= 0 && lastDot < name.Length - 1 ? name[(lastDot + 1)..] : name;
    }

    /// <summary>
    /// 列名与猜错名的相近程度，只用于排序（设计 5.4 的公式原文，结果不做钳制）：
    /// 编辑距离相似度在 0~1 之间（两串先统一大写：库里列名多是大写、模型常写小写，如 usr_nme 对 USER_NAME
    /// 从小写口径的 0.11 提升到 0.78）；分词包含度为「坏名词数 ÷ 列名词数」，坏名词数多于列名词数
    /// 且每个词都是前缀时可能超过 1（如坏名 AB_A、列 AB 得 2）。取两者较大值。
    /// </summary>
    internal static double Similarity(string column, string badName)
    {
        string a = column.ToUpperInvariant();
        string b = badName.ToUpperInvariant();
        int maxLen = Math.Max(a.Length, b.Length);
        double edit = maxLen == 0 ? 1 : 1.0 - (double)EditDistance(a, b) / maxLen;
        return Math.Max(edit, TokenContainment(column, badName));
    }

    /// <summary>标准动态规划编辑距离（纯函数、输入规模小，不引入依赖）。</summary>
    private static int EditDistance(string a, string b)
    {
        var prev = new int[b.Length + 1];
        var cur = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++) prev[j] = j;
        for (int i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            for (int j = 1; j <= b.Length; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
            }
            (prev, cur) = (cur, prev);
        }
        return prev[b.Length];
    }

    /// <summary>
    /// 分词包含度：两边按 _ 切词（忽略大小写、去空词），坏名的每个词都是列名某个词的前缀时
    /// 取「坏名词数 ÷ 列名词数」，否则 0。TYPE 对 TYPE_ 得满分，QTY 对 PANEL_QTY 得 0.5。
    /// </summary>
    private static double TokenContainment(string column, string badName)
    {
        string[] columnTokens = Tokenize(column);
        string[] badTokens = Tokenize(badName);
        if (columnTokens.Length == 0 || badTokens.Length == 0) return 0;
        foreach (string bad in badTokens)
        {
            bool matched = false;
            foreach (string token in columnTokens)
            {
                if (token.StartsWith(bad, StringComparison.OrdinalIgnoreCase))
                {
                    matched = true;
                    break;
                }
            }
            if (!matched) return 0;
        }
        return (double)badTokens.Length / columnTokens.Length;
    }

    private static string[] Tokenize(string name)
        => name.Split('_', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>
    /// 按与坏名的相近度降序稳定排序（并列保持自然顺序）。先去重（区分大小写、保留首次出现）；
    /// 坏名为空或全都短于 3 个字符时保持自然顺序——别名写错（如 W）这类短名排序只会是噪音。
    /// </summary>
    internal static IReadOnlyList<string> RankColumns(IReadOnlyList<string> columns, IReadOnlyList<string>? badNames)
    {
        List<string> distinct = columns.Distinct().ToList();
        List<string> usable = badNames?.Where(n => n.Length >= 3).ToList() ?? new List<string>();
        if (usable.Count == 0)
        {
            return distinct;
        }
        return distinct.OrderByDescending(c => usable.Max(n => Similarity(c, n))).ToList();
    }

    /// <summary>列名错误辅助文本：每表一行 "表 X 列: a, b, c"（先去重，再按与坏名的相近度排序取前 15 列；
    /// 超出时注明总数并指向 db_schema 完整清单）。去重防跨 schema 列并集的重复项挤掉有效信息（保留首次出现顺序）。</summary>
    public static string FormatColumnAssist(IReadOnlyList<(string Table, IReadOnlyList<string> Columns)> tables, IReadOnlyList<string>? badNames = null)
    {
        var sb = new System.Text.StringBuilder();
        foreach ((string table, IReadOnlyList<string> columns) in tables)
        {
            IReadOnlyList<string> ranked = RankColumns(columns, badNames);
            sb.Append("表 ").Append(table).Append(" 列: ").Append(string.Join(", ", ranked.Take(15)));
            if (ranked.Count > 15)
            {
                sb.Append(", …（共 ").Append(ranked.Count).Append(" 列，完整清单用 db_schema(table=").Append(table).Append(")）");
            }
            sb.Append('\n');
        }
        return sb.ToString().TrimEnd('\n');
    }

    /// <summary>表名错误辅助文本：相近表清单（截前 10）；无相近时引导 db_schema。</summary>
    public static string FormatTableAssist(IReadOnlyList<string> candidates) =>
        candidates.Count == 0
            ? "未找到相近表，可用 db_schema 查表清单"
            : $"相近表: {string.Join(", ", candidates.Take(10))}{(candidates.Count > 10 ? ", …" : "")}";
}
