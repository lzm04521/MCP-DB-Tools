using System.Diagnostics;
using McpDbTools.Server.Configuration;
using McpDbTools.Server.Security;

namespace McpDbTools.Tests;

/// <summary>
/// 「禁止全模糊匹配」守卫的规则测试：开关、两条规则的正反例、提示文案、超长输入耗时。
/// </summary>
public class FuzzyMatchGuardTests
{
    /// <summary>经 ResolvedConfigBuilder 构造单环境快照（与真实加载路径一致），避免手写全部 required 字段。</summary>
    private static ResolvedDatabase Db(bool blockFuzzyMatch, DatabaseType type = DatabaseType.SqlServer)
        => ResolvedConfigBuilder.Build(new DatabasesConfig
        {
            Projects = new Dictionary<string, ProjectConfig>(StringComparer.OrdinalIgnoreCase)
            {
                ["p"] = new ProjectConfig
                {
                    Environments = new Dictionary<string, DatabaseConfig>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["e"] = new DatabaseConfig { Type = type, ConnectionString = "cs", BlockFuzzyMatch = blockFuzzyMatch }
                    }
                }
            }
        }).Projects["p"].Environments["e"];

    [Theory]
    [InlineData("SELECT * FROM t WHERE c LIKE '%x%'")]
    [InlineData("SELECT * FROM t WHERE CHARINDEX('x', c) > 0")]
    public void Disabled_ReturnsNull(string sql)
    {
        Assert.Null(FuzzyMatchGuard.FindViolation(sql, Db(blockFuzzyMatch: false)));
    }

    [Theory]
    [InlineData("SELECT * FROM t WHERE c LIKE '%x%'")]
    [InlineData("SELECT * FROM t WHERE c LIKE N'%x%'")]
    [InlineData("SELECT * FROM t WHERE c NOT LIKE '%x%'")]
    [InlineData("SELECT * FROM t WHERE c LIKE '_x%'")]
    [InlineData("SELECT * FROM t WHERE c LIKE '%x'")]
    [InlineData("SELECT * FROM t WHERE c ILIKE '%x%'")]
    [InlineData("SELECT * FROM t WHERE c LIKE BINARY '%x%'")]
    [InlineData("SELECT * FROM t WHERE c\n  like\n  '%x%'")]
    [InlineData("SELECT * FROM t WHERE c LIKE ('%x%')")]
    [InlineData("SELECT * FROM t WHERE c LIKE '%it''s%'")]
    [InlineData("SELECT * FROM t WHERE c LIKE '%A--B%'")]
    [InlineData("SELECT * FROM t WHERE c LIKE '%'")]
    public void RuleA_RejectsLeadingWildcardPattern(string sql)
    {
        string? reason = FuzzyMatchGuard.FindViolation(sql, Db(blockFuzzyMatch: true));

        Assert.NotNull(reason);
        Assert.Contains("禁止全模糊匹配", reason);
    }

    [Theory]
    [InlineData("SELECT * FROM t WHERE c LIKE 'x%'")]
    [InlineData("SELECT * FROM t WHERE c LIKE 'dd%ddd%dddd'")]
    [InlineData("SELECT * FROM t WHERE c LIKE 'x%y%'")]
    [InlineData("SELECT DATE_FORMAT(d, '%Y%m%') FROM t")]
    [InlineData("SELECT REPLACE(c, '%x%', '') FROM t")]
    [InlineData("SELECT * FROM t -- LIKE '%x%'\nWHERE c = 1")]
    [InlineData("SELECT * FROM t WHERE c LIKE '100[%]'")]
    [InlineData(@"SELECT * FROM t WHERE c LIKE '\%x%' ESCAPE '\'")]
    public void RuleA_AllowsIndexablePatternsAndNonLikePositions(string sql)
    {
        Assert.Null(FuzzyMatchGuard.FindViolation(sql, Db(blockFuzzyMatch: true)));
    }

    [Theory]
    [InlineData("SELECT * FROM t WHERE CHARINDEX('x', c) > 0")]
    [InlineData("SELECT * FROM t WHERE CHARINDEX(N'x', c) > 0")]
    [InlineData("SELECT * FROM t WHERE DBMS_LOB.INSTR(d.RESPONSE, 'x') > 0")]
    [InlineData("SELECT * FROM t WHERE INSTR(c, 'it''s') > 0")]
    [InlineData("SELECT * FROM t WHERE LOCATE('x', c) >= 1")]
    [InlineData("SELECT * FROM t WHERE POSITION('x' IN c) > 0")]
    [InlineData("SELECT * FROM t WHERE STRPOS(c, 'x') <> 0")]
    [InlineData("SELECT * FROM t WHERE PATINDEX('%x%', c) > 0")]
    [InlineData("SELECT * FROM t WHERE CHARINDEX(SUBSTRING(c, 1, 10), 'x') = 0")]
    [InlineData("SELECT * FROM t WHERE 0 < CHARINDEX('x', c)")]
    [InlineData("SELECT * FROM t WHERE 0 <> INSTR(c, 'x')")]
    public void RuleB_RejectsLocateFunctionComparedWithNumber(string sql)
    {
        string? reason = FuzzyMatchGuard.FindViolation(sql, Db(blockFuzzyMatch: true));

        Assert.NotNull(reason);
        Assert.Contains("禁止全模糊匹配", reason);
    }

    [Theory]
    [InlineData("SELECT SUBSTRING(t, CHARINDEX('FROM', t), 200) FROM s")]
    [InlineData("SELECT CHARINDEX('x', c) AS POS FROM t")]
    public void RuleB_AllowsLocateFunctionWithoutComparison(string sql)
    {
        Assert.Null(FuzzyMatchGuard.FindViolation(sql, Db(blockFuzzyMatch: true)));
    }

    [Theory]
    [InlineData("SELECT * FROM t WHERE CHARINDEX('(', c) > 0")]          // 参数里的括号在字面量内，不能打乱配对
    [InlineData("SELECT * FROM t WHERE CHARINDEX(')', c) > 0")]
    [InlineData("SELECT * FROM t WHERE 0 <= CHARINDEX('x', c)")]          // 左侧 + 两字符运算符
    [InlineData("SELECT * FROM t WHERE 0 != INSTR(c, 'x')")]
    public void RuleB_ScannerEdgeCases_StillRejected(string sql)
    {
        string? reason = FuzzyMatchGuard.FindViolation(sql, Db(blockFuzzyMatch: true));

        Assert.NotNull(reason);
        Assert.Contains("禁止全模糊匹配", reason);
    }

    [Theory]
    [InlineData("SELECT * FROM t WHERE CHARINDEX('x', c")]                // 括号不闭合：放行且不抛异常
    [InlineData("SELECT * FROM t WHERE LEN(CHARINDEX('x', c)) AS P")]     // 外层是别的函数，无比较
    public void RuleB_ScannerEdgeCases_AllowedWithoutException(string sql)
    {
        Assert.Null(FuzzyMatchGuard.FindViolation(sql, Db(blockFuzzyMatch: true)));
    }

    [Fact]
    public void RuleB_KnownGap_LiteralWithLineCommentIsMissed()
    {
        // 已知限制（设计文档 5.2）：去注释把 '--' 之后截掉，比较部分丢失，规则 B 漏拦。
        // 这里固化现状；行为变化时该测试会失败，提醒同步更新文档。
        Assert.Null(FuzzyMatchGuard.FindViolation("SELECT * FROM t WHERE CHARINDEX('a--b', c) > 0", Db(blockFuzzyMatch: true)));
    }

    [Theory]
    [InlineData("SELECT ID, CHANGE_DATE, REMARK, CHANGE_USER_ID, DBMS_LOB.INSTR(OLD_LAYOUT, '5e5fe156a2766e5140621b6f78af7039') AS OLD_HAS_NODE, DBMS_LOB.INSTR(NEW_LAYOUT, '5e5fe156a2766e5140621b6f78af7039') AS NEW_HAS_NODE, DBMS_LOB.INSTR(NEW_LAYOUT, 'Left=''-134') AS NEW_HAS_NEG FROM JPT_SMOM.WIP_PROD_ROUT_EVENT WHERE ROUTING_ID = 13074 ORDER BY ID")]
    [InlineData("SELECT ID, ERP_BATCH_ID, REQUEST_DATE, RESPONSE_DATE, LEN(REQUEST_STR) AS REQ_LEN, CHARINDEX('\"FENTITY\"', REQUEST_STR) AS FENTITY_POS, CHARINDEX('[', REQUEST_STR, CHARINDEX('\"FENTITY\"', REQUEST_STR)) AS FENTITY_ARR_POS, RESPONSE_MESSAGE FROM UL_TRANS_LOG WHERE REQUEST_DATE >= '2026-09-29' ORDER BY REQUEST_DATE DESC")]
    public void RuleB_RealWorldSelectListCallsWithoutComparison_ReturnWithin500ms(string sql)
    {
        // 两条历史查询（audit 6719；4730 去掉尾部的全模糊 LIKE）：SELECT 列表里多次/嵌套定位函数但没有比较。
        // 用嵌套量词的正则在这里回溯爆炸（实测 25 秒未返回），规则 B 必须保持线性。
        var sw = Stopwatch.StartNew();
        string? reason = FuzzyMatchGuard.FindViolation(sql, Db(blockFuzzyMatch: true));
        sw.Stop();

        Assert.Null(reason);
        Assert.True(sw.ElapsedMilliseconds < 500, $"耗时 {sw.ElapsedMilliseconds}ms");
    }

    [Fact]
    public void Reason_ContainsHitSnippetAndGuidance()
    {
        string? reason = FuzzyMatchGuard.FindViolation("SELECT * FROM t WHERE CHARINDEX('x', c) > 0", Db(blockFuzzyMatch: true));

        Assert.Contains("CHARINDEX('X', C) > 0", reason); // 命中片段取自归一后的文本（大写）
        Assert.Contains("LIKE '关键字%'", reason);
        Assert.Contains("db_schema", reason);
    }

    [Theory]
    [InlineData(0)] // 规则 B：两万个不带比较的定位函数调用，每个都只应线性失败
    [InlineData(1)] // 规则 A：超长但首字符不是通配符的模式
    public void HugeInput_ReturnsWithin500ms(int shape)
    {
        string sql = shape == 0
            ? "SELECT * FROM t WHERE " + string.Concat(Enumerable.Repeat("CHARINDEX('x', c) + ", 20000)) + "1 = 1"
            : "SELECT * FROM t WHERE c LIKE 'a" + new string('b', 100_000) + "%'";

        var sw = Stopwatch.StartNew();
        string? reason = FuzzyMatchGuard.FindViolation(sql, Db(blockFuzzyMatch: true));
        sw.Stop();

        Assert.Null(reason);
        Assert.True(sw.ElapsedMilliseconds < 500, $"耗时 {sw.ElapsedMilliseconds}ms");
    }
}
