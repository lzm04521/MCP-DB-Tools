using System.Text.RegularExpressions;
using McpDbTools.Server.Configuration;

namespace McpDbTools.Server.Security;

/// <summary>
/// 扫表类模糊匹配守卫（环境开关 blockFuzzyMatch，默认关闭）。
/// <para>性质是性能保护，不是安全校验：首字符为通配符的 LIKE、以及字符串定位函数与数字比较，
/// 四类数据库下都无法使用索引，必然全表扫描。</para>
/// <para>仅由 DbQueryTool 调用；db_explain 只出计划不执行，不经过这里。预处理复用 <see cref="SqlGuard.Normalize"/>。</para>
/// </summary>
public static class FuzzyMatchGuard
{
    // 规则 A：LIKE / NOT LIKE / ILIKE 后跟字符串字面量，首字符是 % 或 _（含 N'…'、LIKE BINARY、括号包裹）。
    // 该正则不含嵌套量词，耗时随输入长度线性增长。
    private static readonly Regex LeadingWildcardPattern = new(
        @"\bI?LIKE\s+(?:BINARY\s+)?N?\s*\(?\s*'[%_]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // 规则 B 的函数名 + 左括号（可带空白）。括号配对与比较判断走手写线性扫描：
    // 历史查询里 SELECT 列表中嵌套/多次调用（audit 6719、4730）会让嵌套量词正则回溯爆炸。
    private static readonly Regex LocateFunctionPattern = new(
        @"\b(?:CHARINDEX|PATINDEX|INSTR|LOCATE|POSITION|STRPOS)\s*\(",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// 命中返回拒绝原因（单行，含改写引导）；开关未开或未命中返回 null。
    /// </summary>
    /// <param name="sql">原始 SQL（内部先去注释、归一、转大写）。</param>
    /// <param name="db">环境快照；<see cref="ResolvedDatabase.BlockFuzzyMatch"/> 为 false 时直接放行。</param>
    public static string? FindViolation(string sql, ResolvedDatabase db)
    {
        if (!db.BlockFuzzyMatch || string.IsNullOrWhiteSpace(sql))
        {
            return null;
        }

        string normalized = SqlGuard.Normalize(sql);

        Match wildcard = LeadingWildcardPattern.Match(normalized);
        if (wildcard.Success)
        {
            return BuildReason(normalized, wildcard.Index, wildcard.Length);
        }

        foreach (Match fn in LocateFunctionPattern.Matches(normalized))
        {
            int close = FindMatchingParen(normalized, fn.Index + fn.Length - 1);
            if (close < 0)
            {
                continue;
            }
            if (IsComparedWithNumberAfter(normalized, close + 1) || IsNumberComparedBefore(normalized, fn.Index))
            {
                return BuildReason(normalized, fn.Index, close - fn.Index + 1);
            }
        }

        return null;
    }

    /// <summary>命中提示：命中片段前 30 字符起、长度 = 命中长度 + 60（越界按文本边界截断）。</summary>
    private static string BuildReason(string normalized, int hitIndex, int hitLength)
    {
        int start = Math.Max(0, hitIndex - 30);
        int length = Math.Min(normalized.Length - start, hitLength + 60);
        string snippet = normalized.Substring(start, length);

        return "该环境已开启「禁止全模糊匹配」，拒绝执行：" + snippet
            + "。首字符为通配符的 LIKE 或 INSTR/CHARINDEX 等包含匹配无法使用索引，会全表扫描。"
            + "请改写（不要换用其它包含匹配写法绕过）：① 前缀匹配 列 LIKE '关键字%'（可走索引）；"
            + "② 等值或范围条件，或先按时间等条件缩小范围；③ 查表名/列名/注释改用 db_schema（支持模糊搜索）。";
    }

    /// <summary>
    /// 从 leftParenIndex 处的 '(' 起线性查找配对的 ')'；字符串字面量内的括号不计入，'' 视为转义。找不到返回 -1。
    /// </summary>
    private static int FindMatchingParen(string text, int leftParenIndex)
    {
        int depth = 0;
        bool inQuote = false;
        for (int i = leftParenIndex; i < text.Length; i++)
        {
            char c = text[i];
            if (inQuote)
            {
                if (c != '\'')
                {
                    continue;
                }
                if (i + 1 < text.Length && text[i + 1] == '\'')
                {
                    i++; // '' 转义，仍在字面量内
                }
                else
                {
                    inQuote = false;
                }
                continue;
            }

            if (c == '\'')
            {
                inQuote = true;
            }
            else if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                depth--;
                if (depth == 0)
                {
                    return i;
                }
            }
        }
        return -1;
    }

    /// <summary>start 起跳过空白后是否为「比较运算符 + 数字」（如 '&gt; 0'、'= 0'、'&lt;&gt; 0'）。</summary>
    private static bool IsComparedWithNumberAfter(string text, int start)
    {
        int i = SkipSpaces(text, start);
        i = SkipOperatorForward(text, i, out bool matched);
        if (!matched)
        {
            return false;
        }
        i = SkipSpaces(text, i);
        return i < text.Length && char.IsDigit(text[i]);
    }

    /// <summary>funcIndex 之前是否为「数字 + 比较运算符」（如 '0 &lt;'、'0 &lt;&gt;'）。</summary>
    private static bool IsNumberComparedBefore(string text, int funcIndex)
    {
        int i = funcIndex - 1;
        while (i >= 0 && text[i] == ' ')
        {
            i--;
        }

        if (i >= 1)
        {
            string two = text.Substring(i - 1, 2);
            if (two is ">=" or "<=" or "<>" or "!=")
            {
                i -= 2;
            }
            else if (text[i] is '=' or '<' or '>')
            {
                i -= 1;
            }
            else
            {
                return false;
            }
        }
        else if (i == 0 && (text[i] is '=' or '<' or '>'))
        {
            i = -1;
        }
        else
        {
            return false;
        }

        while (i >= 0 && text[i] == ' ')
        {
            i--;
        }
        if (i < 0)
        {
            return false;
        }

        bool hasDigit = false;
        while (i >= 0 && char.IsDigit(text[i]))
        {
            hasDigit = true;
            i--;
        }
        if (!hasDigit)
        {
            return false;
        }
        // 数字前不能再是标识符字符，避免命中列名/别名中的数字（如 COL1 <CHARINDEX）
        return i < 0 || !(char.IsLetterOrDigit(text[i]) || text[i] == '_' || text[i] == '.');
    }

    private static int SkipSpaces(string text, int i)
    {
        while (i < text.Length && text[i] == ' ')
        {
            i++;
        }
        return i;
    }

    /// <summary>前向匹配比较运算符：两字符（&gt;= &lt;= &lt;&gt; !=）优先，其次单字符（= &gt; &lt;）。</summary>
    private static int SkipOperatorForward(string text, int i, out bool matched)
    {
        matched = false;
        if (i + 1 < text.Length)
        {
            string two = text.Substring(i, 2);
            if (two is ">=" or "<=" or "<>" or "!=")
            {
                matched = true;
                return i + 2;
            }
        }
        if (i < text.Length && text[i] is '=' or '>' or '<')
        {
            matched = true;
            return i + 1;
        }
        return i;
    }
}
