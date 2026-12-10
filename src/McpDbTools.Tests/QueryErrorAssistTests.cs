using McpDbTools.Server.Configuration;
using McpDbTools.Server.Database;

namespace McpDbTools.Tests;

/// <summary>
/// 错误自愈纯函数测试（doc/20260901 P1）：四方言错误家族分类、SQL 表名启发式提取、
/// 坏名安全校验、辅助文本格式化（截断）。查询编排在 DbQueryToolTests 用 stub 覆盖。
/// </summary>
public class QueryErrorAssistTests
{
    // ───────── Classify：四方言"列名/表名不存在"家族 ─────────

    [Theory]
    [InlineData(DatabaseType.SqlServer, "Invalid column name 'usr_nme'.", QueryErrorAssist.AssistKind.InvalidColumn, "usr_nme")]
    [InlineData(DatabaseType.SqlServer, "SqlException: Invalid object name 'T_USER'.", QueryErrorAssist.AssistKind.InvalidTable, "T_USER")]
    [InlineData(DatabaseType.MySql, "Unknown column 'a.x' in 'field list'", QueryErrorAssist.AssistKind.InvalidColumn, "a.x")]
    [InlineData(DatabaseType.MySql, "Table 'erp.t_user' doesn't exist", QueryErrorAssist.AssistKind.InvalidTable, "erp.t_user")]
    [InlineData(DatabaseType.Oracle, "ORA-00904: \"USR_NME\": invalid identifier", QueryErrorAssist.AssistKind.InvalidColumn, "USR_NME")]
    [InlineData(DatabaseType.Oracle, "ORA-00942: table or view does not exist", QueryErrorAssist.AssistKind.InvalidTable, null)]
    [InlineData(DatabaseType.PostgreSql, "column \"usr_nme\" does not exist", QueryErrorAssist.AssistKind.InvalidColumn, "usr_nme")]
    [InlineData(DatabaseType.PostgreSql, "relation \"t_user\" does not exist", QueryErrorAssist.AssistKind.InvalidTable, "t_user")]
    public void Classify_KnownFamilies(DatabaseType type, string message, QueryErrorAssist.AssistKind kind, string? badName)
    {
        QueryErrorAssist.ErrorSignal s = QueryErrorAssist.Classify(type, message);
        Assert.Equal(kind, s.Kind);
        Assert.Equal(badName, s.BadName);
    }

    [Theory]
    [InlineData(DatabaseType.SqlServer, "Execution Timeout Expired.")]
    [InlineData(DatabaseType.Oracle, "ORA-01013: user requested cancel of current operation")]
    [InlineData(DatabaseType.Oracle, "ORA-00933: SQL command not properly ended")] // 语法错不在辅助范围
    [InlineData(DatabaseType.PostgreSql, "permission denied for table t")]
    public void Classify_UnknownFamilies_None(DatabaseType type, string message)
    {
        Assert.Equal(QueryErrorAssist.AssistKind.None, QueryErrorAssist.Classify(type, message).Kind);
    }

    // ───────── SQL Server 按错误号判定（使用审计 T2）：中文报错的实例不靠消息正则 ─────────

    [Fact]
    public void Classify_SqlServer_ChineseInvalidColumn_ByErrorNumber207()
    {
        QueryErrorAssist.ErrorSignal s = QueryErrorAssist.Classify(DatabaseType.SqlServer, "列名 'usr_nme' 无效。",
            new[] { new VendorError(207, "列名 'usr_nme' 无效。") });
        Assert.Equal(QueryErrorAssist.AssistKind.InvalidColumn, s.Kind);
        Assert.Equal(new[] { "usr_nme" }, s.BadNames);
    }

    [Fact]
    public void Classify_SqlServer_MultipleInvalidColumns_ListsAllBadNames()
    {
        QueryErrorAssist.ErrorSignal s = QueryErrorAssist.Classify(DatabaseType.SqlServer, "列名 'qty' 无效。\r\n列名 'type' 无效。",
            new[] { new VendorError(207, "列名 'qty' 无效。"), new VendorError(207, "列名 'type' 无效。") });
        Assert.Equal(QueryErrorAssist.AssistKind.InvalidColumn, s.Kind);
        Assert.Equal(new[] { "qty", "type" }, s.BadNames);
        Assert.Equal("qty", s.BadName); // 首个别名兼容旧调用方
    }

    [Fact]
    public void Classify_SqlServer_ChineseInvalidObject_ByErrorNumber208()
    {
        QueryErrorAssist.ErrorSignal s = QueryErrorAssist.Classify(DatabaseType.SqlServer, "对象名 'T_USR' 无效。",
            new[] { new VendorError(208, "对象名 'T_USR' 无效。") });
        Assert.Equal(QueryErrorAssist.AssistKind.InvalidTable, s.Kind);
        Assert.Equal("T_USR", s.BadName);
    }

    [Fact]
    public void Classify_SqlServer_ObjectAndColumnNumbers_ObjectErrorWins()
    {
        // 整张表不存在时列名报错是派生噪音：同时出现 208 与 207 时按表名错误处理
        QueryErrorAssist.ErrorSignal s = QueryErrorAssist.Classify(DatabaseType.SqlServer, "列名 'x' 无效。\r\n对象名 'T_USR' 无效。",
            new[] { new VendorError(207, "列名 'x' 无效。"), new VendorError(208, "对象名 'T_USR' 无效。") });
        Assert.Equal(QueryErrorAssist.AssistKind.InvalidTable, s.Kind);
        Assert.Equal("T_USR", s.BadName);
    }

    [Fact]
    public void Classify_SqlServer_NoVendorErrors_FallsBackToMessageRegex()
    {
        // 消息正则只认英文：没有错误号的路径维持现状
        Assert.Equal(QueryErrorAssist.AssistKind.None, QueryErrorAssist.Classify(DatabaseType.SqlServer, "列名 'usr_nme' 无效。").Kind);
        Assert.Equal(QueryErrorAssist.AssistKind.InvalidColumn, QueryErrorAssist.Classify(DatabaseType.SqlServer, "Invalid column name 'usr_nme'").Kind);
    }

    [Fact]
    public void Classify_SqlServer_UnrelatedNumbers_FallsBackToMessageRegex()
    {
        QueryErrorAssist.ErrorSignal s = QueryErrorAssist.Classify(DatabaseType.SqlServer, "Invalid column name 'x'",
            new[] { new VendorError(5000, "Invalid column name 'x'") });
        Assert.Equal(QueryErrorAssist.AssistKind.InvalidColumn, s.Kind);
        Assert.Equal(new[] { "x" }, s.BadNames);
    }

    [Fact]
    public void Classify_Oracle_AliasQualifiedBadName_TakesLastSegment()
    {
        // 以前取到的是别名 S，现在取列名
        QueryErrorAssist.ErrorSignal s = QueryErrorAssist.Classify(DatabaseType.Oracle, "ORA-00904: \"S\".\"STATE\": invalid identifier");
        Assert.Equal("STATE", s.BadName);
        Assert.Equal(new[] { "STATE" }, s.BadNames);
    }

    // ───────── 列名相近度排序（使用审计 T3） ─────────

    [Fact]
    public void RankColumns_PutsClosestToFront_TypeToTypeUnderscore()
    {
        // 真实形态改写：TYPE_ 排在第 21 位，按自然顺序的前 15 列提示里看不到它
        List<string> columns = Enumerable.Range(1, 20).Select(i => $"C{i}").Append("TYPE_").ToList();

        IReadOnlyList<string> ranked = QueryErrorAssist.RankColumns(columns, new[] { "TYPE" });

        Assert.Equal("TYPE_", ranked[0]);
    }

    [Fact]
    public void RankColumns_TokenContainment_BringsAllQtyColumnsFirst_InNaturalOrder()
    {
        List<string> columns = new() { "ID", "NAME", "PANEL_QTY", "STATE", "PLAN_QTY", "PRINTED_QTY" };

        IReadOnlyList<string> ranked = QueryErrorAssist.RankColumns(columns, new[] { "QTY" });

        // STATE 对 QTY 的编辑距离相似度是 0.2，大于 ID / NAME 的 0：按分数降序它排在这两者之前（设计没有设阈值）
        Assert.Equal(new[] { "PANEL_QTY", "PLAN_QTY", "PRINTED_QTY", "STATE", "ID", "NAME" }, ranked);
    }

    [Fact]
    public void RankColumns_Ties_KeepNaturalOrder()
    {
        // B_QTY 与 A_QTY 对 QTY 的得分相同：谁也不许因为排序算法不稳定而换位
        List<string> columns = new() { "B_QTY", "A_QTY", "X_TYPE_" };

        IReadOnlyList<string> ranked = QueryErrorAssist.RankColumns(columns, new[] { "QTY" });

        Assert.Equal(new[] { "B_QTY", "A_QTY", "X_TYPE_" }, ranked);
    }

    [Fact]
    public void RankColumns_ShortBadName_KeepsNaturalOrder()
    {
        List<string> columns = new() { "ID", "WO_TYPE", "WORK_SHOP_ID" };
        Assert.Equal(columns, QueryErrorAssist.RankColumns(columns, new[] { "W" })); // 别名写错这类，排序只会是噪音
        Assert.Equal(columns, QueryErrorAssist.RankColumns(columns, null));
    }

    [Fact]
    public void RankColumns_MixedLengthBadNames_OnlyLongOnesCount()
    {
        List<string> columns = new() { "ID", "PLAN_QTY" };
        Assert.Equal(new[] { "PLAN_QTY", "ID" }, QueryErrorAssist.RankColumns(columns, new[] { "W", "QTY" }));
    }

    [Fact]
    public void RankColumns_DeduplicatesKeepingFirstOccurrence()
    {
        List<string> columns = new() { "ID", "ID", "QTY", "ID" };
        // 去重后的自然顺序是 ID、QTY；QTY 与坏名完全相同得满分，排到最前
        Assert.Equal(new[] { "QTY", "ID" }, QueryErrorAssist.RankColumns(columns, new[] { "QTY" }));
    }

    [Fact]
    public void Similarity_EditDistanceIgnoresCase()
    {
        // usrname 对 USER_NAME：统一大写后编辑距离 2、较长一方 9 → 0.78；区分大小写的话是 0
        Assert.Equal(1.0 - 2.0 / 9, QueryErrorAssist.Similarity("USER_NAME", "usrname"), 6);
    }

    [Fact]
    public void Similarity_TokenContainment_MultiWordBadName_AndZeroWhenAnyWordMisses()
    {
        Assert.Equal(1.0, QueryErrorAssist.Similarity("WO_TYPE", "WO_TY"));   // 每个词都是前缀：2 ÷ 2
        Assert.Equal(0.5, QueryErrorAssist.Similarity("PANEL_QTY", "QTY"));   // 1 ÷ 2
        Assert.Equal(1.0, QueryErrorAssist.Similarity("TYPE_", "TYPE"));      // 末尾下划线切出的空词不算：1 ÷ 1
        Assert.Equal(0.0, QueryErrorAssist.Similarity("PANEL_QTY", "UVW"));    // 任一词不是前缀 → 包含度 0；没有公共字符，编辑距离相似度也是 0
    }

    [Fact]
    public void RankColumns_MultipleUsableBadNames_TakesHighestScore()
    {
        // 只用第一个坏名 QTY 时两列都是 0 分、保持自然顺序；第二个坏名 CODE 让 CODE 升到最前
        List<string> columns = new() { "ID", "CODE" };
        Assert.Equal(new[] { "CODE", "ID" }, QueryErrorAssist.RankColumns(columns, new[] { "QTY", "CODE" }));
    }

    [Fact]
    public void FormatColumnAssist_Exactly15Columns_NoSuffix()
    {
        List<string> columns = Enumerable.Range(1, 15).Select(i => $"C{i}").ToList();
        string text = QueryErrorAssist.FormatColumnAssist(new List<(string, IReadOnlyList<string>)> { ("T1", columns) });
        Assert.Equal("表 T1 列: " + string.Join(", ", columns), text);
    }

    [Fact]
    public void FormatColumnAssist_16Columns_WritesTotalAndPointer()
    {
        List<string> columns = Enumerable.Range(1, 16).Select(i => $"C{i}").ToList();
        string text = QueryErrorAssist.FormatColumnAssist(new List<(string, IReadOnlyList<string>)> { ("T1", columns) });
        Assert.EndsWith("C15, …（共 16 列，完整清单用 db_schema(table=T1)）", text);
    }

    // ───────── ExtractTableNames：FROM/JOIN/UPDATE/INTO 启发式提取 ─────────

    [Fact]
    public void ExtractTableNames_FromJoin()
    {
        IReadOnlyList<string> tables = QueryErrorAssist.ExtractTableNames(
            "SELECT u.id, o.no FROM T_USERS u JOIN T_ORDER o ON o.uid = u.id WHERE u.name = (SELECT c FROM DUAL)");
        Assert.Equal(new[] { "T_USERS", "T_ORDER", "DUAL" }, tables);
    }

    [Fact]
    public void ExtractTableNames_SkipsSubqueryParen_IgnoresCaseDedupe()
    {
        IReadOnlyList<string> tables = QueryErrorAssist.ExtractTableNames(
            "SELECT * FROM (SELECT 1) x JOIN t1 a JOIN T1 b");
        Assert.Equal(new[] { "t1" }, tables);
    }

    [Fact]
    public void ExtractTableNames_UpdateFromSubquery()
    {
        IReadOnlyList<string> tables = QueryErrorAssist.ExtractTableNames(
            "UPDATE T_A SET x = 1 WHERE id IN (SELECT id FROM T_B)");
        Assert.Equal(new[] { "T_A", "T_B" }, tables);
    }

    [Fact]
    public void ExtractTableNames_None()
    {
        Assert.Empty(QueryErrorAssist.ExtractTableNames("SELECT 1"));
    }

    // ───────── StripSchema / IsPlainIdentifier：坏名进辅助查询前的安全校验 ─────────

    [Theory]
    [InlineData("dbo.Users", "Users")]
    [InlineData("erp.t_user", "t_user")]
    [InlineData("T9", "T9")]
    public void StripSchema_TakesLastSegment(string input, string expected)
    {
        Assert.Equal(expected, QueryErrorAssist.StripSchema(input));
    }

    [Theory]
    [InlineData("T_USER", true)]
    [InlineData("dbo.Users", true)] // 去前缀后校验
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("T;DELETE", false)] // 消息提取值混入语句片段：拒
    [InlineData("T USER", false)]
    [InlineData("T'", false)]
    public void IsPlainIdentifier_GuardsMessageExtractedNames(string? name, bool expected)
    {
        Assert.Equal(expected, QueryErrorAssist.IsPlainIdentifier(name));
    }

    // ───────── 辅助文本格式化：列清单/相近表截断 ─────────

    [Fact]
    public void FormatColumnAssist_TruncatesAt15Columns_WithTotalAndDbSchemaPointer()
    {
        List<string> columns = Enumerable.Range(1, 20).Select(i => $"C{i}").ToList();
        string text = QueryErrorAssist.FormatColumnAssist(new List<(string, IReadOnlyList<string>)> { ("T1", columns) });
        Assert.StartsWith("表 T1 列: C1, C2, C3, C4, C5, C6, C7, C8, C9, C10, C11, C12, C13, C14, C15", text);
        Assert.EndsWith("…（共 20 列，完整清单用 db_schema(table=T1)）", text);
        Assert.DoesNotContain("C16", text);
    }

    [Fact]
    public void FormatColumnAssist_RanksByBadNames_ClosestFirst()
    {
        List<string> columns = Enumerable.Range(1, 20).Select(i => $"C{i}").Append("TYPE_").ToList();
        string text = QueryErrorAssist.FormatColumnAssist(
            new List<(string, IReadOnlyList<string>)> { ("T_WO", columns) }, new[] { "TYPE" });
        Assert.StartsWith("表 T_WO 列: TYPE_, C1, C2", text);
        Assert.EndsWith("…（共 21 列，完整清单用 db_schema(table=T_WO)）", text);
    }

    [Fact]
    public void FormatColumnAssist_PrefixedTable_PointerUsesNameAsWritten()
    {
        List<string> columns = Enumerable.Range(1, 20).Select(i => $"C{i}").ToList();
        string text = QueryErrorAssist.FormatColumnAssist(
            new List<(string, IReadOnlyList<string>)> { ("APP_A.WO", columns) });
        Assert.EndsWith("完整清单用 db_schema(table=APP_A.WO)）", text);
    }

    [Fact]
    public void FormatColumnAssist_DeduplicatesColumns_KeepsFirstOccurrence()
    {
        // 跨 schema 列并集的防御：重复列名只保留首次出现，截断前先去重（否则重复项挤掉有效信息）
        var columns = new List<string> { "ID", "ID", "CODE", "ID", "NAME" };
        string text = QueryErrorAssist.FormatColumnAssist(
            new List<(string, IReadOnlyList<string>)> { ("T1", columns) });
        Assert.Equal("表 T1 列: ID, CODE, NAME", text);
    }

    [Fact]
    public void FormatTableAssist_EmptyGuidesToFallback()
    {
        Assert.Contains("db_schema", QueryErrorAssist.FormatTableAssist(new List<string>()));
    }

    [Fact]
    public void FormatTableAssist_TruncatesAt10()
    {
        string text = QueryErrorAssist.FormatTableAssist(Enumerable.Range(1, 12).Select(i => $"T{i}").ToList());
        Assert.StartsWith("相近表: T1, T2", text);
        Assert.EndsWith("…", text);
        Assert.DoesNotContain("T11", text);
    }
}
