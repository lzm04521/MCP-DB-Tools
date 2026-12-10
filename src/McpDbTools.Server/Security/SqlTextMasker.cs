using McpDbTools.Server.Configuration;

namespace McpDbTools.Server.Security;

/// <summary>掩码扫描结果。Masked、Code、Stripped 都和输入等长：被抹掉的字符换成空格，其余原样保留。</summary>
/// <param name="Masked">
/// 注释、字符串字面量、带引号标识符都抹掉；MySQL 可执行注释只抹首尾标记。
/// 首关键字、过程调用校验、CTE 判定看这一份——关键字写成带引号的标识符之后就不是关键字。
/// </param>
/// <param name="Code">
/// 注释和 '…' 字符串字面量（含 Oracle 替代引号、PostgreSQL dollar-quoting）抹掉，带引号的标识符保留：
/// "…"、[…]、`…`。黑名单和「转交执行」的触发判断看这一份——按名字匹配的阻止关键字和构造
/// （DBMS_XMLGEN、dblink_exec 等）可能写成带引号的标识符。MySQL 的 "…" 默认是字符串，
/// 但服务器开 ANSI_QUOTES 时是标识符，扫描器不读服务器设置，所以也保留。
/// </param>
/// <param name="Stripped">只抹注释，字面量保留。</param>
/// <param name="Complete">
/// false 表示文本结束时还有未闭合的引号或注释，或遇到了扫描器不建模、分不清的写法：
/// MySQL / PostgreSQL 字符串和带引号标识符里的反斜杠；PostgreSQL 里数值字面量、或 $1 这类参数占位符后面直接跟 $；
/// MySQL 的 -- 后面是空格、Tab、换行、回车以外的 ASCII 控制字符，或者非 ASCII 字符（见 IsUncertainDashDashFollower）；
/// MySQL 带版本号的可执行注释里，字符串、带引号标识符或行注释吞掉了一个 */（见 ContainsCommentClose）；
/// 行注释停在了服务器未必也在这里结束的位置（见 IsUncertainLineEnd）；
/// Oracle 块注释里又出现 /*（是否嵌套没有源码级的依据，按不嵌套扫不安全时判不完整，见 ContainsBlockCommentOpen）。
/// 扫描停在拿不准的位置：那之后的三段文本都是原文，不可信，做全文检查（如黑名单）应改用原始 SQL；那之前的部分是准的。
/// </param>
internal sealed record SqlMaskResult(string Masked, string Code, string Stripped, bool Complete);

/// <summary>
/// 一条注释到哪里为止的一种读法。扫描不完整时守卫要在原文上按「注释当空白」找被注释隔开的多词关键字（见 SqlGuard.ContainsPhrase），
/// 而注释到哪里为止有三处没有依据：
/// Nested——块注释嵌不嵌套：SQL Server、PostgreSQL 的文档写明嵌套，MySQL 读过词法器源码确认不嵌套，Oracle 没有依据；
/// CrEndsLineComment——单独的 \r 结不结束行注释：MySQL 的词法器只认 \n、PostgreSQL 两个都认（都有源码依据），SQL Server、Oracle 的文档只说「到行尾」；
/// DashDashUncertainIsComment——MySQL 的 -- 后面是拿不准的字符（非 ASCII、别的控制字符）时算不算注释，取决于连接字符集；其余方言的 -- 总是注释。
/// 没有依据的地方两种读法各找一遍（见 Readings）。
/// </summary>
internal readonly record struct CommentReading(bool Nested, bool CrEndsLineComment, bool DashDashUncertainIsComment);

/// <summary>
/// 读原文时要定的四件事：注释怎么读（CommentReading），加上字符串里的反斜杠算不算转义、MySQL 的双引号是字符串还是标识符。
/// 反斜杠：MySQL 默认算，NO_BACKSLASH_ESCAPES 时不算；PostgreSQL 只有 E'…' 一定算，普通字符串取决于 standard_conforming_strings。
/// 双引号：MySQL 默认是字符串，ANSI_QUOTES 开着时是标识符。这些都取决于服务器设置，扫描器读不到：Mask 遇到反斜杠判不完整，
/// StripCommentsAndLiterals 按给定的读法读下去（见 LexicalReadings）。
/// </summary>
internal readonly record struct LexicalReading(CommentReading Comment, bool BackslashEscapes, bool DoubleQuoteIsIdentifier);

/// <summary>
/// 按方言规则识别 SQL 里的注释、字符串字面量、带引号标识符，产出与输入等长的掩码文本。纯函数。
/// 只判断每个字符是「代码」还是「数据 / 注释」，不解析语法、不认关键字。
/// </summary>
internal static class SqlTextMasker
{

    // ───────── 读原文的读法：给守卫在扫描不完整时于原文上补查用（见 CommentReading）─────────

    /// <summary>按数据库类型列出注释的读法：有依据的只有一种，没有依据的各两种。</summary>
    internal static CommentReading[] Readings(DatabaseType type) => type switch
    {
        DatabaseType.MySql =>
        [
            new CommentReading(Nested: false, CrEndsLineComment: false, DashDashUncertainIsComment: true),
            new CommentReading(Nested: false, CrEndsLineComment: false, DashDashUncertainIsComment: false)
        ],
        DatabaseType.PostgreSql => [new CommentReading(Nested: true, CrEndsLineComment: true, DashDashUncertainIsComment: true)],
        DatabaseType.SqlServer =>
        [
            new CommentReading(Nested: true, CrEndsLineComment: true, DashDashUncertainIsComment: true),
            new CommentReading(Nested: true, CrEndsLineComment: false, DashDashUncertainIsComment: true)
        ],
        _ =>   // Oracle：两处都没有依据
        [
            new CommentReading(Nested: false, CrEndsLineComment: true, DashDashUncertainIsComment: true),
            new CommentReading(Nested: false, CrEndsLineComment: false, DashDashUncertainIsComment: true),
            new CommentReading(Nested: true, CrEndsLineComment: true, DashDashUncertainIsComment: true),
            new CommentReading(Nested: true, CrEndsLineComment: false, DashDashUncertainIsComment: true)
        ]
    };

    /// <summary>
    /// 按数据库类型列出读原文的全部读法：Readings 的每一种，配上字符串里的反斜杠算不算转义（MySQL、PostgreSQL 取决于服务器设置，各读两遍）、
    /// 配上 MySQL 的双引号是不是标识符（ANSI_QUOTES，各读两遍）。每一种读法对应服务器的一种设置：服务器怎么读这条 SQL，这里就有一种读法与它相同。
    /// 不随设置变的那几条（PostgreSQL 的 E'…' 一定转义，各家的双引号标识符、MySQL 的反引号标识符不转义）写在 StripCommentsAndLiterals 里。
    /// SQL Server、Oracle 的字符串里反斜杠就是普通字符。
    /// </summary>
    internal static LexicalReading[] LexicalReadings(DatabaseType type)
    {
        bool escapesDiffer = type is DatabaseType.MySql or DatabaseType.PostgreSql;
        bool doubleQuoteDiffers = type == DatabaseType.MySql;
        var readings = new List<LexicalReading>();
        foreach (CommentReading comment in Readings(type))
        {
            for (int e = 0; e < (escapesDiffer ? 2 : 1); e++)
            {
                for (int d = 0; d < (doubleQuoteDiffers ? 2 : 1); d++)
                {
                    readings.Add(new LexicalReading(comment, BackslashEscapes: escapesDiffer && e == 0, DoubleQuoteIsIdentifier: !doubleQuoteDiffers || d == 0));
                }
            }
        }

        return readings.ToArray();
    }
    public static SqlMaskResult Mask(string sql, DatabaseType type)
    {
        char[] masked = sql.ToCharArray();
        char[] code = sql.ToCharArray();
        char[] stripped = sql.ToCharArray();
        bool complete = true;
        bool nestedComments = type is DatabaseType.SqlServer or DatabaseType.PostgreSql;
        bool backslashSensitive = type is DatabaseType.MySql or DatabaseType.PostgreSql;
        int n = sql.Length;

        // PostgreSQL：每个下标所在的「标识符字符串」的开头下标（$ 分支要用）。预先算好，总耗时才是线性的——
        // 每遇到一个 $ 再往回找的话，一长串 $ 的输入会变成平方级。SQL 里没有 $ 时用不到，不分配
        int[] runStarts = type == DatabaseType.PostgreSql && sql.Contains('$') ? IdentifierRunStarts(sql) : [];
        // 上一个被整体消费掉的区域（注释、字面量、带引号标识符）的结尾下标。服务器的词法器在区域结束后重新起算，
        // 所以 $ 分支回溯标识符串时不能越过它——dollar-quoting 的结尾是 $，而 $ 又是标识符字符
        int lastRegionEnd = 0;
        // MySQL 带版本号的可执行注释（/*!50000 … */）有两种读法，取决于服务器版本，扫描器分不清：
        // 版本号不大于服务器版本时内容是代码、到词法层面遇到的第一个 */ 结束（本扫描器的主模型）；
        // 版本号更大时整段是被丢弃的注释，按原文找到配对的 */ 就结束，引号、#、-- 都不算数。
        // 两种读法只要在同一个 */ 处结束就都安全（内容当代码扫只会更严）。分叉出在两种情况，都判不完整：
        // 内容里开始的字符串、带引号标识符、行注释把一个 */ 吞了进去（按原文读，服务器在那里就出注释了，见 ContainsCommentClose）；
        // 内容里又出现 /*!（见 /*! 分支）。内容里的普通块注释 /* … */ 不算：两种读法都到第一个 */ 为止。
        // 所以记下「正在带版本号的可执行注释里」这个状态
        bool inVersionedExecComment = false;

        int i = 0;
        while (i < n)
        {
            char c = sql[i];
            char next = i + 1 < n ? sql[i + 1] : '\0';

            // MySQL 可执行注释 /*! … */（含 /*!50000 形态）：只抹开头的标记，中间内容照常往下扫。
            // 内容里再出现 /* 时按普通块注释处理，到第一个 */ 为止
            if (c == '/' && next == '*' && type == DatabaseType.MySql && i + 2 < n && sql[i + 2] == '!')
            {
                int markerEnd = i + 3;
                while (markerEnd < n && char.IsDigit(sql[markerEnd])) markerEnd++;
                // 已经在带版本号的可执行注释里时又出现 /*!：按「内容是代码」读它是新的可执行注释、随后的 */ 会结束外层注释；
                // 按「整段是注释」读它只是嵌套的普通注释（服务器只看 /*），那个 */ 被它吞掉。两种读法从这里分叉，只能判不完整
                if (inVersionedExecComment) { complete = false; break; }
                BlankAll(masked, code, stripped, i, markerEnd);
                // 标记后面至少 5 位数字才是带版本号的（MySQL 只认 5 位，8.4 起还认 6 位加空白）：
                // 进入「两种读法」状态，到可执行注释的 */ 为止（见上面的说明）
                inVersionedExecComment = markerEnd - (i + 3) >= 5;
                i = lastRegionEnd = markerEnd;
            }
            else if (c == '*' && next == '/' && type == DatabaseType.MySql)
            {
                // 可执行注释的结尾（或不成对的 */）：抹掉标记，继续扫后面的内容。
                // 不成对的 */ 服务器会当成 * 和 / 两个运算符：这里一并抹掉，抹掉的只是这两个字符，藏不下关键字
                BlankAll(masked, code, stripped, i, i + 2);
                i = lastRegionEnd = i + 2;
                inVersionedExecComment = false;
            }
            else if (c == '/' && next == '*')
            {
                int end = FindBlockCommentEnd(sql, i, nestedComments);
                if (end < 0) { complete = false; break; }
                BlankAll(masked, code, stripped, i, end);
                // Oracle 的块注释按不嵌套扫，但「不嵌套」只有文档层面的依据（不像 MySQL 那样读过源码）。
                // 万一它其实嵌套，第一个 */ 之后的文本对服务器还是注释——一个引号就能开出幻影字符串。内容里又出现 /* 时判不完整。
                // 范围要取到收尾的 */：内容末尾的 / 与收尾的 * 挨在一起也是一对 /*（/* x /*/ ' y */ z */ 在嵌套的读法下整段是注释）
                if (type == DatabaseType.Oracle && ContainsBlockCommentOpen(sql, i + 2, end)) { complete = false; break; }
                i = lastRegionEnd = end;
            }
            // MySQL：-- 后面是非 ASCII 字符时，它算不算空白取决于连接字符集（latin1 里 0xA0 算空白，utf8 里不算）；
            // 是别的 ASCII 控制字符时，查过的字符表里都算控制字符，其余字符集没逐个查。扫描器读不到连接字符集：判不完整
            else if (c == '-' && next == '-' && type == DatabaseType.MySql && i + 2 < n && IsUncertainDashDashFollower(sql[i + 2]))
            {
                complete = false;
                break;
            }
            else if (c == '-' && next == '-' && IsLineCommentStart(sql, i, type))
            {
                int end = FindLineEnd(sql, i + 2);
                BlankAll(masked, code, stripped, i, end);
                if (IsUncertainLineEnd(sql, i + 2, end)) { complete = false; break; }
                if (inVersionedExecComment && ContainsCommentClose(sql, i, end)) { complete = false; break; }
                i = lastRegionEnd = end;
            }
            else if (c == '#' && type == DatabaseType.MySql)
            {
                int end = FindLineEnd(sql, i + 1);
                BlankAll(masked, code, stripped, i, end);
                if (IsUncertainLineEnd(sql, i + 1, end)) { complete = false; break; }
                if (inVersionedExecComment && ContainsCommentClose(sql, i, end)) { complete = false; break; }
                i = lastRegionEnd = end;
            }
            else if (c == '\'' || c == '"' || (c == '`' && type == DatabaseType.MySql))
            {
                if (!TrySkipQuoted(sql, i, backslashSensitive, out int end)) { complete = false; break; }
                Blank(masked, i, end);   // 字面量、带引号的标识符都只在掩码文本里抹掉
                // 代码文本里只抹 '…'：其余的 "…"、`…` 是带引号的标识符。
                // MySQL 的 "…" 默认是字符串，但开 ANSI_QUOTES 时是标识符——扫描器不读服务器设置，一并保留
                if (c == '\'') Blank(code, i, end);
                if (inVersionedExecComment && ContainsCommentClose(sql, i, end)) { complete = false; break; }
                i = lastRegionEnd = end;
            }
            else if (c == '[' && type == DatabaseType.SqlServer)
            {
                if (!TrySkipBracketed(sql, i, out int end)) { complete = false; break; }
                Blank(masked, i, end);
                i = lastRegionEnd = end;
            }
            // Oracle 替代引号：不看 q 前面是什么字符（见 TrySkipAltQuoted 的说明）。
            // 前一个字符是 n / N 时它是 nq'…' 的前缀，一起抹掉（设计 5.3：nq'X…X' 整段是抹掉区域）
            else if ((c == 'q' || c == 'Q') && next == '\'' && type == DatabaseType.Oracle)
            {
                if (!TrySkipAltQuoted(sql, i, out int end)) { complete = false; break; }
                int regionStart = i > 0 && (sql[i - 1] == 'n' || sql[i - 1] == 'N') ? i - 1 : i;
                Blank(masked, regionStart, end);
                Blank(code, regionStart, end);
                i = lastRegionEnd = end;
            }
            else if (c == '$' && type == DatabaseType.PostgreSql)
            {
                int runStart = Math.Max(runStarts[i], lastRegionEnd);
                if (runStart < i && (char.IsDigit(sql[runStart]) || sql[runStart] == '$'))
                {
                    // 数值字面量后面直接跟 $（1$$…$$；PostgreSQL 14 及以下还可以写成 1x$$…，数字后面直接跟标识符）：
                    // 两种读法扫描器分不清，判不完整，交给调用方按原文检查。
                    // 开头是 $ 的串同理：PostgreSQL 的标识符不能以 $ 开头，$1 是参数占位符、词法器在它后面重新起算
                    // （$1$tag$…$tag$ 是占位符加一段字符串），不能把后面的 $ 算进同一个「标识符串」
                    complete = false;
                    break;
                }
                if (runStart < i || !TryReadDollarQuote(sql, i, out int contentStart, out string close))
                {
                    // 前面紧挨着不以数字开头的标识符：$ 属于那个标识符（a1$$ 是一个标识符），不是字符串起点
                    i++;
                    continue;
                }
                int closeAt = sql.IndexOf(close, contentStart, StringComparison.Ordinal);
                if (closeAt < 0) { complete = false; break; }
                int end = closeAt + close.Length;
                Blank(masked, i, end);
                Blank(code, i, end);
                i = lastRegionEnd = end;
            }
            else
            {
                i++;
            }
        }

        return new SqlMaskResult(new string(masked), new string(code), new string(stripped), complete);
    }

    private static void Blank(char[] buffer, int from, int to) => Array.Fill(buffer, ' ', from, to - from);

    /// <summary>注释在三段文本里都抹掉。</summary>
    private static void BlankAll(char[] masked, char[] code, char[] stripped, int from, int to)
    {
        Blank(masked, from, to);
        Blank(code, from, to);
        Blank(stripped, from, to);
    }

    /// <summary>
    /// MySQL 要求 -- 后面紧跟空白或控制字符才是注释；其余三种方言的 -- 总是注释。
    /// MySQL 按连接字符集给那个字符分类：空格、Tab、换行、回车在每种字符集里都是空白，可以确定是注释；
    /// 非 ASCII 字符取决于连接字符集（latin1 里 0xA0 算空白），别的 ASCII 控制字符只在查过的几张表里核对过，
    /// 由 IsUncertainDashDashFollower 交给调用方判不完整。
    /// </summary>
    private static bool IsLineCommentStart(string sql, int index, DatabaseType type) =>
        type != DatabaseType.MySql || index + 2 == sql.Length || sql[index + 2] is ' ' or '\t' or '\n' or '\r';

    /// <summary>MySQL 的 -- 后面是这个字符时，扫描器不能确定它算不算空白 / 控制字符：非 ASCII 字符取决于连接字符集，别的 ASCII 控制字符没有逐个字符集核对。只能判不完整。</summary>
    private static bool IsUncertainDashDashFollower(char c) =>
        (c <= ' ' && c is not ' ' and not '\t' and not '\n' and not '\r') || c == '\u007F' || c >= '\u0080';

    /// <summary>
    /// 行尾：\r 或 \n 里先出现的那个，没有则是文本末尾。PostgreSQL 的词法器两个都认；
    /// 其余三种的文档只说「到行尾」，MySQL 的词法器只认 \n——停在单独的 \r 上时由 IsUncertainLineEnd 判不完整。
    /// </summary>
    private static int FindLineEnd(string sql, int from)
    {
        for (int j = from; j < sql.Length; j++)
        {
            if (sql[j] is '\r' or '\n') return j;
        }
        return sql.Length;
    }

    /// <summary>
    /// 行注释是不是停在了「服务器未必也在这里结束」的位置：注释内容里有 U+0085、U+2028、U+2029
    /// （有些工具把它们当换行，四种数据库的词法器都不认，所以注释会一直延续到 \r 或 \n，MySQL 只到 \n）；
    /// 或者停在单独的 \r 上（不是 \r\n 的一部分，不是每种数据库都在这里结束注释）。
    /// 注释比服务器结束得早并不只是「多扫出一些字样」：后面的文本里一个引号会开出一段幻影字符串，
    /// 越过服务器真正的注释结尾，把服务器会执行的代码抹掉。遇到这两种情况只能判不完整，交给调用方按原文检查。
    /// </summary>
    private static bool IsUncertainLineEnd(string sql, int commentStart, int commentEnd)
    {
        for (int j = commentStart; j < commentEnd; j++)
        {
            if (sql[j] is '\u0085' or '\u2028' or '\u2029') return true;
        }
        return commentEnd < sql.Length && sql[commentEnd] == '\r'
               && (commentEnd + 1 >= sql.Length || sql[commentEnd + 1] != '\n');
    }

    /// <summary>
    /// [from, to) 这段里有没有 */。MySQL 带版本号的可执行注释里开始的字符串、带引号标识符、行注释如果吞掉了一个 */，
    /// 「内容是代码」与「整段是注释」两种读法的结束位置就不同（见 Mask 里的说明），只能判不完整。
    /// </summary>
    private static bool ContainsCommentClose(string sql, int from, int to) =>
        to - from >= 2 && sql.IndexOf("*/", from, to - from, StringComparison.Ordinal) >= 0;

    /// <summary>[from, to) 这段里有没有 /*。Oracle 的块注释按不嵌套扫完后用它核对：内容里又出现 /* 时，万一服务器其实嵌套，按不嵌套扫就不可信。</summary>
    private static bool ContainsBlockCommentOpen(string sql, int from, int to) =>
        to - from >= 2 && sql.IndexOf("/*", from, to - from, StringComparison.Ordinal) >= 0;

    /// <summary>块注释结束位置（*/ 之后）。没闭合返回 -1。</summary>
    private static int FindBlockCommentEnd(string sql, int openIndex, bool nested)
    {
        if (!nested)
        {
            int at = sql.IndexOf("*/", openIndex + 2, StringComparison.Ordinal);
            return at < 0 ? -1 : at + 2;
        }
        int depth = 1;
        int j = openIndex + 2;
        while (j < sql.Length)
        {
            if (j + 1 < sql.Length && sql[j] == '/' && sql[j + 1] == '*') { depth++; j += 2; }
            else if (j + 1 < sql.Length && sql[j] == '*' && sql[j + 1] == '/')
            {
                depth--;
                j += 2;
                if (depth == 0) return j;
            }
            else j++;
        }
        return -1;
    }

    /// <summary>'…'、"…"、`…`：同字符连写两次是转义。不完整返回 false。</summary>
    private static bool TrySkipQuoted(string sql, int start, bool backslashSensitive, out int end)
    {
        char quote = sql[start];
        int j = start + 1;
        while (j < sql.Length)
        {
            char ch = sql[j];
            // 反斜杠是不是转义取决于服务器设置，扫描器不读设置：遇到就判不完整，交给调用方走原文
            if (backslashSensitive && ch == '\\') { end = 0; return false; }
            if (ch == quote)
            {
                if (j + 1 < sql.Length && sql[j + 1] == quote) { j += 2; continue; }
                end = j + 1;
                return true;
            }
            j++;
        }
        end = 0;
        return false;
    }

    /// <summary>SQL Server 的 […]：]] 是转义。</summary>
    private static bool TrySkipBracketed(string sql, int start, out int end)
    {
        int j = start + 1;
        while (j < sql.Length)
        {
            if (sql[j] == ']')
            {
                if (j + 1 < sql.Length && sql[j + 1] == ']') { j += 2; continue; }
                end = j + 1;
                return true;
            }
            j++;
        }
        end = 0;
        return false;
    }

    /// <summary>
    /// Oracle 替代引号 q'X…X'。X 是 [ { &lt; ( 时以配对的 ] } &gt; ) 加 ' 结束，否则以同一个字符加 ' 结束。
    /// start 指向 q。不完整返回 false。
    /// q 前面是什么字符都算替代引号：nq'…'（国家字符）的 n 前缀必须认，否则扫描器会错位、把真实代码吞进幻影字符串；
    /// 把 q 当作标识符末尾的写法（如 aq'x'）在 Oracle 里本来就是语法错误（标识符后面不能直接跟字符串），语句不会执行。按替代引号扫时：找不到结尾就判不完整；找得到结尾（后面的注释或字符串里恰好有同样的 X'）会把两者之间的文本一起抹掉，所以不能依赖它「只会更严」。
    /// </summary>
    private static bool TrySkipAltQuoted(string sql, int start, out int end)
    {
        if (start + 2 >= sql.Length) { end = 0; return false; }
        char open = sql[start + 2];
        char close = open switch { '[' => ']', '{' => '}', '<' => '>', '(' => ')', _ => open };
        int j = start + 3;
        while (j + 1 < sql.Length)
        {
            if (sql[j] == close && sql[j + 1] == '\'') { end = j + 2; return true; }
            j++;
        }
        end = 0;
        return false;
    }

    /// <summary>
    /// PostgreSQL：每个下标所在的「标识符字符串」的开头下标（该下标不是标识符字符时就是它自己）。
    /// 一次正向扫描算好：dollar-quoting 的 $ 分支要对每个 $ 查这个值，逐个往回找的话，一长串 $ 的输入会变成平方级
    /// （16 万个连续的 $ 要 46 秒）。它是对原文算的，$ 分支用的时候要夹到上一个已消费区域的末尾（见 Mask 里的 lastRegionEnd）。
    /// </summary>
    private static int[] IdentifierRunStarts(string sql)
    {
        int[] starts = new int[sql.Length];
        for (int i = 0; i < sql.Length; i++)
        {
            starts[i] = i > 0 && IsIdentifierChar(sql[i - 1]) ? starts[i - 1] : i;
        }
        return starts;
    }

    /// <summary>PostgreSQL 的 unquoted 标识符里可以出现的字符：字母、数字、_、$，以及任何非 ASCII 字符。</summary>
    private static bool IsIdentifierChar(char c) => char.IsLetterOrDigit(c) || c == '_' || c == '$' || c >= '\u0080';

    /// <summary>PostgreSQL 的 dollar-quoting 的 tag 能以哪些字符开头：与 unquoted 标识符相同（字母、_、非 ASCII 字符）。</summary>
    private static bool IsIdentifierStart(char c) => char.IsLetter(c) || c == '_' || c >= '\u0080';

    /// <summary>读出 start 处的 $tag$ 或 $$。不是 dollar-quoting 的起点（如 $1、孤立的一个 $）返回 false。</summary>
    private static bool TryReadDollarQuote(string sql, int start, out int contentStart, out string close)
    {
        int j = start + 1;
        if (j < sql.Length && sql[j] == '$')
        {
            contentStart = j + 1;
            close = "$$";
            return true;
        }
        // tag 的规则与 unquoted 标识符相同，只是不能带 $
        if (j >= sql.Length || !IsIdentifierStart(sql[j])) { contentStart = 0; close = string.Empty; return false; }
        int k = j + 1;
        while (k < sql.Length && sql[k] != '$' && IsIdentifierChar(sql[k])) k++;
        if (k < sql.Length && sql[k] == '$')
        {
            contentStart = k + 1;
            close = sql[start..(k + 1)];
            return true;
        }
        contentStart = 0;
        close = string.Empty;
        return false;
    }

    // ───────── 按读法读原文：注释到哪里为止、反斜杠算不算转义 ─────────

    /// <summary>
    /// 把 text 里的注释、字符串字面量、带引号的标识符都换成等长的空白，其余原样保留，用来判断原文里哪些字是代码
    /// （SqlGuard.ContainsSelectInto 判断分号、写动词在不在代码里）。
    /// 与 Mask 不同，遇到拿不准的写法不停下来，按 reading 读下去——那正是 Mask 判不完整的原因；
    /// 引号里的反斜杠算不算转义见 BackslashEscapesAt。没有依据的读法由调用方各试一遍（SqlTextMasker.LexicalReadings）。
    /// </summary>
    internal static string StripCommentsAndLiterals(string text, DatabaseType type, LexicalReading reading)
    {
        char[] buffer = text.ToCharArray();
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            int end;
            if (c == '\'' || c == '"' || (c == '`' && type == DatabaseType.MySql))
            {
                end = QuotedEnd(text, i, BackslashEscapesAt(text, i, type, reading));
            }
            else if (c == '[' && type == DatabaseType.SqlServer)
            {
                end = TrySkipBracketed(text, i, out int bracketEnd) ? bracketEnd : text.Length;
            }
            else if (c == '$' && type == DatabaseType.PostgreSql && TryReadDollarQuote(text, i, out int contentStart, out string close))
            {
                int closeAt = text.IndexOf(close, contentStart, StringComparison.Ordinal);
                end = closeAt < 0 ? text.Length : closeAt + close.Length;
            }
            else if ((c == 'q' || c == 'Q') && i + 1 < text.Length && text[i + 1] == '\'' && type == DatabaseType.Oracle
                     && TrySkipAltQuoted(text, i, out int altEnd))
            {
                end = altEnd;
            }
            else
            {
                end = CommentEnd(text, i, type, reading.Comment);
            }

            if (end > i)
            {
                Blank(buffer, i, end);
                i = end;
            }
            else
            {
                i++;
            }
        }

        return new string(buffer);
    }

    /// <summary>
    /// text[quoteAt] 这一段引号里的反斜杠算不算转义。不随服务器设置变的先定下来：标识符里从来不算转义
    /// （PostgreSQL、SQL Server、Oracle 的双引号，MySQL 的反引号，以及 MySQL 开着 ANSI_QUOTES 时的双引号），
    /// PostgreSQL 的 E'…' 一定算；其余的按读法（MySQL、PostgreSQL 的字符串）。
    /// 只按「全算 / 全不算」两种读法不够：一条 SQL 里混着两种字符串时，两种读法都会把某一种字符串里的分号当成代码
    /// （PostgreSQL 默认设置下 SELECT E'a\';x' , 'b\' , 'y;z' INTO t_new 会建表，两种读法都认为分号隔断了 SELECT 与 INTO）。
    /// E'…' 的 E 前面不能是标识符字符——否则 E 属于前面的标识符（如 date'2024-01-01' 里的字符串是普通字符串）。
    /// </summary>
    private static bool BackslashEscapesAt(string text, int quoteAt, DatabaseType type, LexicalReading reading)
    {
        char quote = text[quoteAt];
        if (quote == '`' || (quote == '"' && (type != DatabaseType.MySql || reading.DoubleQuoteIsIdentifier)))
        {
            return false;   // 标识符
        }

        if (reading.BackslashEscapes)
        {
            return true;
        }

        return quote == '\'' && type == DatabaseType.PostgreSql && quoteAt > 0 && (text[quoteAt - 1] == 'E' || text[quoteAt - 1] == 'e')
               && (quoteAt == 1 || !IsIdentifierChar(text[quoteAt - 2]));
    }

    /// <summary>MySQL 可执行注释开头的标记（/*! 加数字）到哪里结束。</summary>
    private static int ExecMarkerEnd(string text, int at)
    {
        int markerEnd = at + 3;
        while (markerEnd < text.Length && char.IsDigit(text[markerEnd])) markerEnd++;
        return markerEnd;
    }

    /// <summary>
    /// 每个下标上「从这儿往后跳过空白和注释，停在哪儿」：下标 i 的值就是从 i 起跳过空白和注释之后停下的位置，下标 Length 的值是 Length
    /// （只有 */ 与 /* 共用一个字符的位置例外，见嵌套那段的说明）。
    /// 守卫对多词关键字第一个词的每一次出现都要用一次（SqlGuard.ContainsPhrase）；逐个现算的话，注释套注释、
    /// 同一行里很多处注释时会重复扫描，变成平方级。两次线性扫描算好：先记下每个块注释到哪里结束，再从右往左推。
    /// </summary>
    internal static int[] CommentSkipTable(string text, DatabaseType type, CommentReading reading)
    {
        int n = text.Length;
        bool mysql = type == DatabaseType.MySql;
        int[] blockEnd = new int[n];   // 默认值 0 只会出现在没闭合的块注释上，下面换成文本末尾
        if (reading.Nested)
        {
            // 与 FindBlockCommentEnd 的深度计数是同一种配对：*/ 结束最近一个没结束的 /*。没闭合的留在栈里，后面按文本末尾算。
            // */ 与后面的 /* 共用一个字符的位置（*/*/ 中间的 /*）看不到：走到那儿时已经跳过去了，表里在那个下标上是原地不动。
            // 用不到那个下标：ContainsPhrase 只在一个词的后面、在表里跳停的位置上查表，那种位置前面是 *，也没有哪段注释正好停在它上头
            var open = new Stack<int>();
            for (int i = 0; i + 1 < n; )
            {
                if (text[i] == '/' && text[i + 1] == '*')
                {
                    open.Push(i);
                    i += 2;
                }
                else if (text[i] == '*' && text[i + 1] == '/' && open.Count > 0)
                {
                    blockEnd[open.Pop()] = i + 2;
                    i += 2;
                }
                else
                {
                    i++;
                }
            }

            foreach (int unclosed in open)
            {
                blockEnd[unclosed] = n;
            }
        }
        else
        {
            int close = -1;        // i 之后最近的一个 */ 的位置
            int afterClose = -1;   // 再往后的一个：最近的那个与 /* 共用一个字符时（/*/*）不算闭合，要看它后面的
            for (int i = n - 1; i >= 0; i--)
            {
                if (i + 1 < n && text[i] == '*' && text[i + 1] == '/')
                {
                    afterClose = close;
                    close = i;
                }

                if (i + 1 < n && text[i] == '/' && text[i + 1] == '*')
                {
                    int usable = close == i + 1 ? afterClose : close;   // /*/、/*/* 里紧挨着的 */ 不算闭合
                    blockEnd[i] = usable >= 0 ? usable + 2 : n;
                }
            }
        }

        int[] skip = new int[n + 1];
        skip[n] = n;
        int lineBreak = n;   // i 之后第一个换行的位置；reading 认 \r 的话 \r 也算换行
        for (int i = n - 1; i >= 0; i--)
        {
            char c = text[i];
            char next = i + 1 < n ? text[i + 1] : '\0';
            int end = -1;
            if (c == '/' && next == '*')
            {
                end = mysql && i + 2 < n && text[i + 2] == '!' ? ExecMarkerEnd(text, i) : blockEnd[i];
            }
            else if (mysql && c == '*' && next == '/')
            {
                end = i + 2;
            }
            else if (c == '-' && next == '-' && (!mysql || IsDashDashCommentStart(text, i, reading)))
            {
                end = lineBreak;
            }
            else if (mysql && c == '#')
            {
                end = lineBreak;
            }

            skip[i] = char.IsWhiteSpace(c) ? skip[i + 1] : end > i ? skip[end] : i;
            if (c == '\n' || reading.CrEndsLineComment && c == '\r')
            {
                lineBreak = i;
            }
        }

        return skip;
    }

    /// <summary>
    /// at 处是不是一条注释的开头：是的话返回它结束的位置（不含），不是返回 -1。
    /// 只认注释标记，不认字符串——字符串里的注释符在这里也算注释。用它的两处（SqlGuard 里从某个词的后面就地往后跳、StripCommentsAndLiterals）
    /// 都不会因此漏掉什么：就地往后跳是从某个词的后面开始的，那个词要是代码，它后面就不在字符串里；
    /// StripCommentsAndLiterals 先把字符串整段跳过去，轮不到它去看字符串里面的字。
    /// 注释到哪里为止按 reading（见 CommentReading），块注释没闭合时到文本末尾。
    /// MySQL 的可执行注释（/*! … */）只算开头的标记，内容是代码；单独的 */ 也跳过去。
    /// </summary>
    internal static int CommentEnd(string text, int at, DatabaseType type, CommentReading reading)
    {
        char c = text[at];
        char next = at + 1 < text.Length ? text[at + 1] : '\0';
        if (c == '/' && next == '*')
        {
            if (type == DatabaseType.MySql && at + 2 < text.Length && text[at + 2] == '!')
            {
                return ExecMarkerEnd(text, at);
            }

            int end = FindBlockCommentEnd(text, at, reading.Nested);
            return end >= 0 ? end : text.Length;
        }

        if (type == DatabaseType.MySql && c == '*' && next == '/') return at + 2;
        if (c == '-' && next == '-' && (type != DatabaseType.MySql || IsDashDashCommentStart(text, at, reading)))
        {
            return GapLineEnd(text, at + 2, reading);
        }

        return c == '#' && type == DatabaseType.MySql ? GapLineEnd(text, at + 1, reading) : -1;
    }

    /// <summary>
    /// MySQL 的 -- 是不是注释的开头，按读法定（CommentReading.DashDashUncertainIsComment）：
    /// 后面是空格、Tab、换行、回车，或文本到此结束，两种读法都算；后面是可打印的 ASCII 字符时确定是两个减号，不算；
    /// 后面是拿不准的字符（非 ASCII、别的控制字符，算不算空白取决于连接字符集，与 IsUncertainDashDashFollower 是同一组）时只有读法说了才算。
    /// </summary>
    private static bool IsDashDashCommentStart(string text, int at, CommentReading reading) =>
        at + 2 >= text.Length
        || (!(text[at + 2] > ' ' && text[at + 2] <= '~')
            && (reading.DashDashUncertainIsComment || text[at + 2] is ' ' or '\t' or '\n' or '\r'));

    /// <summary>行注释到哪里结束：reading 认 \r 的话到 \r 或 \n 里先出现的那个，否则只到 \n；都没有则到文本末尾。</summary>
    private static int GapLineEnd(string text, int from, CommentReading reading)
    {
        int at = reading.CrEndsLineComment ? text.AsSpan(from).IndexOfAny('\n', '\r') : text.AsSpan(from).IndexOf('\n');
        return at < 0 ? text.Length : from + at;
    }

    /// <summary>
    /// start 处的 '…'、"…"、`…` 到哪里结束（不含）：同字符连写两次是转义；backslashEscapes 时反斜杠跳过下一个字符。
    /// 没闭合时到文本末尾（服务器会报错，按最长的算只会多抹）。
    /// </summary>
    private static int QuotedEnd(string text, int start, bool backslashEscapes)
    {
        char quote = text[start];
        int j = start + 1;
        while (j < text.Length)
        {
            char ch = text[j];
            if (backslashEscapes && ch == '\\')
            {
                j += 2;
                continue;
            }

            if (ch == quote)
            {
                if (j + 1 < text.Length && text[j + 1] == quote)
                {
                    j += 2;
                    continue;
                }

                return j + 1;
            }

            j++;
        }

        return text.Length;
    }
}
