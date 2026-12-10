using McpDbTools.Server.Configuration;
using McpDbTools.Server.Security;

namespace McpDbTools.Tests;

/// <summary>
/// 掩码扫描器：按方言识别注释、字符串字面量、带引号标识符，产出与输入等长的掩码文本。
/// 断言用「掩码文本按空白切开后的代码片段」：它同时说明哪些保留、哪些抹掉、抹掉后两侧的代码没有被粘在一起。
/// </summary>
public class SqlTextMaskerTests
{
    private static readonly DatabaseType[] AllTypes =
        { DatabaseType.SqlServer, DatabaseType.Oracle, DatabaseType.PostgreSql, DatabaseType.MySql };

    // 按任意空白切分。断言因此不区分换行符是保留还是被抹成空格——两者对守卫等价（行注释只抹到行尾字符之前，换行符留在掩码文本里）。
    private static string[] Tokens(string text) =>
        text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    private static string[] Segments(string sql, DatabaseType type) => Tokens(SqlTextMasker.Mask(sql, type).Masked);

    // ───────── 通用 ─────────

    [Fact]
    public void DoubleDashInsideLiteral_IsData_NotCommentStart()
    {
        SqlMaskResult r = SqlTextMasker.Mask("SELECT 'a--b'; DROP TABLE t", DatabaseType.SqlServer);

        Assert.Equal(new[] { "SELECT", ";", "DROP", "TABLE", "t" }, Tokens(r.Masked));
        Assert.True(r.Complete);
    }

    [Fact]
    public void BlockCommentMarkerInsideLiteral_IsData()
    {
        SqlMaskResult r = SqlTextMasker.Mask("SELECT '/*'; DROP TABLE t -- */", DatabaseType.SqlServer);

        Assert.Equal(new[] { "SELECT", ";", "DROP", "TABLE", "t" }, Tokens(r.Masked));
        Assert.True(r.Complete);
    }

    [Fact]
    public void DoubledQuote_InsideLiteral_IsEscape()
    {
        Assert.Equal(new[] { "SELECT", "AS", "x" }, Segments("SELECT 'it''s -- fine' AS x", DatabaseType.SqlServer));
    }

    [Fact]
    public void QuoteInsideLineComment_DoesNotOpenLiteral()
    {
        SqlMaskResult r = SqlTextMasker.Mask("SELECT 1 -- it's fine\n, 2", DatabaseType.SqlServer);

        Assert.Equal(new[] { "SELECT", "1", ",", "2" }, Tokens(r.Masked));
        Assert.True(r.Complete);
    }

    [Fact]
    public void QuoteInsideBlockComment_DoesNotOpenLiteral()
    {
        Assert.Equal(new[] { "SELECT", "1", ",", "2" }, Segments("SELECT 1 /* it's fine */, 2", DatabaseType.SqlServer));
    }

    [Fact]
    public void UnterminatedLiteral_IsIncomplete()
    {
        Assert.False(SqlTextMasker.Mask("SELECT 'abc", DatabaseType.SqlServer).Complete);
    }

    [Fact]
    public void UnterminatedBlockComment_IsIncomplete()
    {
        Assert.False(SqlTextMasker.Mask("SELECT 1 /* abc", DatabaseType.SqlServer).Complete);
    }

    [Theory]
    [InlineData("SELECT 'a--b' FROM t")]
    [InlineData("SELECT q'[a'b]' FROM dual")]
    [InlineData("SELECT $$x'y$$, $tag$z$tag$")]
    [InlineData("SELECT `a``b`, 'c''d'")]
    [InlineData("SELECT 'abc")]
    public void Outputs_AreSameLengthAsInput(string sql)
    {
        foreach (DatabaseType type in AllTypes)
        {
            SqlMaskResult r = SqlTextMasker.Mask(sql, type);
            Assert.Equal(sql.Length, r.Masked.Length);
            Assert.Equal(sql.Length, r.Stripped.Length);
            Assert.Equal(sql.Length, r.Code.Length);
        }
    }

    [Fact]
    public void Stripped_KeepsLiterals_RemovesComments()
    {
        SqlMaskResult r = SqlTextMasker.Mask("SELECT 'a--b' /* c */ FROM t", DatabaseType.SqlServer);

        Assert.Equal(new[] { "SELECT", "'a--b'", "FROM", "t" }, Tokens(r.Stripped));
        Assert.DoesNotContain("/* c */", r.Stripped);
    }

    [Fact]
    public void Masked_DoesNotGlueAdjacentCode()
    {
        // 用空格替换而不是删除：没有空格隔开的字面量抹掉后，两侧的关键字不能粘成一个词
        Assert.Equal(new[] { "SELECT", "FROM", "t" }, Segments("SELECT'a'FROM t", DatabaseType.SqlServer));
    }

    [Fact]
    public void PureCode_IsUnchanged()
    {
        const string sql = "SELECT a, b FROM t WHERE a = 1";

        Assert.Equal(sql, SqlTextMasker.Mask(sql, DatabaseType.SqlServer).Masked);
        Assert.Equal(sql, SqlTextMasker.Mask(sql, DatabaseType.SqlServer).Stripped);
    }

    // ───────── SQL Server ─────────

    [Fact]
    public void SqlServer_NationalPrefix_OutsideRegion()
    {
        Assert.Equal(new[] { "SELECT", "N", "FROM", "t" }, Segments("SELECT N'a--b' FROM t", DatabaseType.SqlServer));
    }

    [Fact]
    public void SqlServer_DoubleQuotedIdentifier_MarkerInsideIsData()
    {
        Assert.Equal(new[] { "SELECT", "FROM", "t" }, Segments("SELECT \"a\"\"b--c\" FROM t", DatabaseType.SqlServer));
    }

    [Fact]
    public void SqlServer_BracketIdentifier_EscapedClosingBracket()
    {
        Assert.Equal(new[] { "SELECT", "FROM", "t" }, Segments("SELECT [a]]b--c] FROM t", DatabaseType.SqlServer));
    }

    [Fact]
    public void SqlServer_NestedBlockComment_MaskedWhole()
    {
        Assert.Equal(new[] { "SELECT", "a", "FROM", "t" }, Segments("SELECT a /* x /* y */ z */ FROM t", DatabaseType.SqlServer));
    }

    [Fact]
    public void SqlServer_UnterminatedBracket_IsIncomplete()
    {
        Assert.False(SqlTextMasker.Mask("SELECT [abc", DatabaseType.SqlServer).Complete);
    }

    [Fact]
    public void SqlServer_BackslashInLiteral_IsOrdinaryCharacter()
    {
        SqlMaskResult r = SqlTextMasker.Mask("SELECT 'a\\b' FROM t", DatabaseType.SqlServer);

        Assert.True(r.Complete);
        Assert.Equal(new[] { "SELECT", "FROM", "t" }, Tokens(r.Masked));
    }

    [Fact]
    public void SqlServer_Hash_IsNotComment()
    {
        Assert.Equal(new[] { "SELECT", "a", "#", "b" }, Segments("SELECT a # b", DatabaseType.SqlServer));
    }

    // ───────── Oracle ─────────

    [Fact]
    public void Oracle_AltQuotedLiteral_MaskedWhole()
    {
        Assert.Equal(new[] { "SELECT", "FROM", "dual" }, Segments("SELECT q'[it's fine]' FROM dual", DatabaseType.Oracle));
    }

    [Fact]
    public void Oracle_AltQuotedLiteral_WithQuoteInside_DoesNotDesync()
    {
        // 当成普通单引号处理的话，扫描器会从这里开始错位，把 DROP 抹进「字符串」里
        SqlMaskResult r = SqlTextMasker.Mask("SELECT q'[a'b]' FROM dual; DROP TABLE t; --'", DatabaseType.Oracle);

        Assert.Equal(new[] { "SELECT", "FROM", "dual;", "DROP", "TABLE", "t;" }, Tokens(r.Masked));
        Assert.True(r.Complete);
    }

    [Fact]
    public void Oracle_AltQuotedLiteral_PairedAndArbitraryDelimiters()
    {
        Assert.Equal(
            new[] { "SELECT", ",", ",", ",", "FROM", "dual" },
            Segments("SELECT q'{a{b}' , q'<c>d>' , q'(e)f)' , q'!a b!' FROM dual", DatabaseType.Oracle));
    }

    [Fact]
    public void Oracle_AltQuotedLiteral_Unterminated_IsIncomplete()
    {
        Assert.False(SqlTextMasker.Mask("SELECT q'[abc", DatabaseType.Oracle).Complete);
    }

    [Fact]
    public void Oracle_NationalAltQuotedLiteral_MaskedWhole()
    {
        // nq'[…]' 是国家字符的替代引号。把 q 当成标识符的末尾、把后面的 ' 当普通字符串起点的话，
        // 扫描器会从错位处开始把 FROM … DROP TABLE 整段吞进一段幻影字符串
        SqlMaskResult r = SqlTextMasker.Mask("SELECT nq'[a'b]' FROM dual; DROP TABLE t; --'", DatabaseType.Oracle);

        Assert.Equal(new[] { "SELECT", "FROM", "dual;", "DROP", "TABLE", "t;" }, Tokens(r.Masked));
        Assert.True(r.Complete);
    }

    [Fact]
    public void Oracle_QFollowedByQuote_AfterIdentifierChar_StillTreatedAsAltQuote()
    {
        // 不看 q 前面是什么字符：这种文本在 Oracle 里本来就是语法错误；按替代引号扫，找不到结尾就判不完整（找得到结尾时会把两者之间的文本一起抹掉，见 TrySkipAltQuoted 的说明）
        Assert.False(SqlTextMasker.Mask("SELECT aq'x' FROM dual", DatabaseType.Oracle).Complete);
    }

    [Fact]
    public void Oracle_BlockComment_NestedOpen_IsIncomplete()
    {
        // Oracle 在第一个 */ 就结束了注释，后面的 DROP 是代码；但内容里又出现 /* 时拿不准
        //（「不嵌套」只有文档层面的依据，万一它其实嵌套，这里的引号就会开出幻影字符串），所以判不完整、交给守卫按原文检查
        SqlMaskResult r = SqlTextMasker.Mask("SELECT 1 /* a /* b */ ; DROP TABLE t -- x */", DatabaseType.Oracle);

        Assert.False(r.Complete);
    }

    // ───────── PostgreSQL ─────────

    [Fact]
    public void PostgreSql_DollarQuoted_MaskedWhole()
    {
        SqlMaskResult r = SqlTextMasker.Mask("SELECT $$a--b$$; DROP TABLE t", DatabaseType.PostgreSql);

        Assert.Equal(new[] { "SELECT", ";", "DROP", "TABLE", "t" }, Tokens(r.Masked));
        Assert.True(r.Complete);
    }

    [Fact]
    public void PostgreSql_DollarQuoted_WithQuoteInside_MaskedWhole()
    {
        // 不识别 $$ 的话，里面的 ' 会打开一段幻影字符串，把 DROP 抹掉
        SqlMaskResult r = SqlTextMasker.Mask("SELECT $$it's fine$$; DROP TABLE t; --'", DatabaseType.PostgreSql);

        Assert.Equal(new[] { "SELECT", ";", "DROP", "TABLE", "t;" }, Tokens(r.Masked));
        Assert.True(r.Complete);
    }

    [Fact]
    public void PostgreSql_DollarQuoted_WithTag()
    {
        Assert.Equal(new[] { "SELECT", "FROM", "t" }, Segments("SELECT $tag$a'b$tag$ FROM t", DatabaseType.PostgreSql));
    }

    [Fact]
    public void PostgreSql_DollarQuoted_NonAsciiTag_MaskedWhole()
    {
        // PostgreSQL 的 tag 可以含非 ASCII 字符。不认的话，里面的 ' 会让扫描器错位，把 DROP 抹进「字符串」
        SqlMaskResult r = SqlTextMasker.Mask("SELECT $×$a'$×$; DROP TABLE t; SELECT $×$'$×$", DatabaseType.PostgreSql);

        Assert.Equal(new[] { "SELECT", ";", "DROP", "TABLE", "t;", "SELECT" }, Tokens(r.Masked));
        Assert.True(r.Complete);
    }

    [Fact]
    public void PostgreSql_DollarAfterLetter_IsPartOfIdentifier_NotQuoteStart()
    {
        // PostgreSQL：紧跟在标识符后面的 $ 属于标识符。当成字符串起点反而会抹掉真正的代码
        Assert.Equal(new[] { "SELECT", "a$$b$$" }, Segments("SELECT a$$b$$", DatabaseType.PostgreSql));
    }

    [Fact]
    public void PostgreSql_DollarAfterIdentifierEndingWithDigit_IsPartOfIdentifier_NotQuoteStart()
    {
        // a1$$ 是一个标识符：标识符里可以有数字和 $（PostgreSQL 文档：dollar-quoting 跟在标识符后面必须用空白隔开，
        // 否则分隔符算作前面标识符的一部分）。只看「前一个字符是不是数字」会把这里当成字符串起点，
        // 从这里到下一个 $$ 之间的 DROP 就被抹进「字符串」了——那是真正的代码
        SqlMaskResult r = SqlTextMasker.Mask("SELECT 1 AS a1$$ ; DROP TABLE t; SELECT 2 AS b$$", DatabaseType.PostgreSql);

        Assert.Equal(new[] { "SELECT", "1", "AS", "a1$$", ";", "DROP", "TABLE", "t;", "SELECT", "2", "AS", "b$$" }, Tokens(r.Masked));
        Assert.True(r.Complete);
    }

    [Theory]
    [InlineData("SELECT 1$$a--b$$; DROP TABLE t")]           // 数字后面直接跟 $$
    [InlineData("SELECT 1x$$ ; DROP TABLE t; SELECT 2x$$")]  // PostgreSQL 14 及以下：数字后面可以直接跟标识符
    [InlineData("SELECT $1$tag$'x$tag$ ; DROP TABLE t --'")] // $1 是参数占位符，服务器在 $tag$ 处重新起算
    public void PostgreSql_DollarAfterNumericLiteral_IsIncomplete(string sql)
    {
        // 数值字面量后面直接跟 $ 有两种读法（数字加 dollar-quoting / 数字加标识符），扫描器分不清：
        // 判不完整，交给守卫按原文检查，不让任何一种读法把后面的代码抹掉
        Assert.False(SqlTextMasker.Mask(sql, DatabaseType.PostgreSql).Complete);
    }

    [Fact]
    public void PostgreSql_ParameterPlaceholder_NotAffected()
    {
        SqlMaskResult r = SqlTextMasker.Mask("SELECT $1, $tag", DatabaseType.PostgreSql);

        Assert.Equal(new[] { "SELECT", "$1,", "$tag" }, Tokens(r.Masked));
        Assert.True(r.Complete);
    }

    [Fact]
    public void PostgreSql_LongDollarRun_IsLinear()
    {
        // dollar-quoting 的 $ 分支要查「$ 所在的标识符串开头」。逐个往回找的话，一长串 $ 是平方级（16 万个要 46 秒）；
        // 预先算好之后是线性。上限放得很宽：线性是毫秒级，平方级远远超不过去
        string sql = "SELECT " + new string('$', 160_000);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        SqlMaskResult r = SqlTextMasker.Mask(sql, DatabaseType.PostgreSql);
        sw.Stop();

        Assert.True(r.Complete);
        Assert.Equal(new[] { "SELECT" }, Tokens(r.Masked));   // 每四个 $ 是一对空的 $$…$$，整串都被当成字符串抹掉
        Assert.True(sw.ElapsedMilliseconds < 5_000, $"耗时 {sw.ElapsedMilliseconds}ms");
    }

    [Theory]
    [InlineData("SELECT $tag$abc")]
    [InlineData("SELECT $$abc")]
    public void PostgreSql_DollarQuoted_Unterminated_IsIncomplete(string sql)
    {
        Assert.False(SqlTextMasker.Mask(sql, DatabaseType.PostgreSql).Complete);
    }

    [Theory]
    [InlineData("SELECT 'a\\'b'")]
    [InlineData("SELECT E'a\\'b'")]
    [InlineData("SELECT \"a\\b\" FROM t")]
    public void PostgreSql_BackslashInsideQuotes_IsIncomplete(string sql)
    {
        // 是不是转义取决于 standard_conforming_strings 与 E'' 前缀，两种理解都会在另一种设置下抹掉真正的代码
        Assert.False(SqlTextMasker.Mask(sql, DatabaseType.PostgreSql).Complete);
    }

    [Fact]
    public void PostgreSql_BackslashOutsideQuotes_IsOrdinaryCharacter()
    {
        Assert.True(SqlTextMasker.Mask("SELECT a \\\\ b", DatabaseType.PostgreSql).Complete);
    }

    [Fact]
    public void PostgreSql_Hash_IsNotComment()
    {
        Assert.Equal(new[] { "SELECT", "a", "#", "b" }, Segments("SELECT a # b", DatabaseType.PostgreSql));
    }

    [Fact]
    public void PostgreSql_NestedBlockComment_MaskedWhole()
    {
        Assert.Equal(new[] { "SELECT", "1" }, Segments("SELECT /* a /* b */ c */ 1", DatabaseType.PostgreSql));
    }

    [Fact]
    public void PostgreSql_EscapeStringPrefix_OutsideRegion()
    {
        Assert.Equal(new[] { "SELECT", "E", "FROM", "t" }, Segments("SELECT E'a--b' FROM t", DatabaseType.PostgreSql));
    }

    // ───────── MySQL ─────────

    [Theory]
    [InlineData("SELECT 1 -- c\n, 2")]
    [InlineData("SELECT 1 --\tc\n, 2")]
    public void MySql_DashDashFollowedByWhitespace_IsComment(string sql)
    {
        Assert.Equal(new[] { "SELECT", "1", ",", "2" }, Segments(sql, DatabaseType.MySql));
    }

    [Fact]
    public void MySql_DashDashFollowedByDigit_IsTwoMinusSigns()
    {
        // MySQL 里这是 1 - (-1)，不是注释
        Assert.Equal(new[] { "SELECT", "1", "--1;", "DROP", "TABLE", "t" }, Segments("SELECT 1 --1; DROP TABLE t", DatabaseType.MySql));
    }

    [Fact]
    public void MySql_Hash_IsComment()
    {
        Assert.Equal(new[] { "SELECT", "1", ",", "2" }, Segments("SELECT 1 #c\n, 2", DatabaseType.MySql));
    }

    [Fact]
    public void MySql_BacktickIdentifier_EscapedBacktick()
    {
        Assert.Equal(new[] { "SELECT", "FROM", "t" }, Segments("SELECT `a``b--c` FROM t", DatabaseType.MySql));
    }

    [Fact]
    public void MySql_DoubleQuotedLiteral_EscapedQuote()
    {
        Assert.Equal(new[] { "SELECT", "FROM", "t" }, Segments("SELECT \"a\"\"b--c\" FROM t", DatabaseType.MySql));
    }

    [Theory]
    [InlineData("SELECT /*! DROP TABLE t */ 1")]
    [InlineData("SELECT /*!50000 DROP TABLE t */ 1")]
    public void MySql_ExecutableComment_ContentIsKept(string sql)
    {
        // 可执行注释里的内容会被服务器执行，只能抹掉首尾标记
        Assert.Equal(new[] { "SELECT", "DROP", "TABLE", "t", "1" }, Segments(sql, DatabaseType.MySql));
    }

    [Fact]
    public void MySql_OptimizerHintComment_MaskedAsNormalComment()
    {
        Assert.Equal(new[] { "SELECT", "1" }, Segments("SELECT /*+ BKA(t1) */ 1", DatabaseType.MySql));
    }

    [Fact]
    public void MySql_BlockComment_NotNested()
    {
        // MySQL 在第一个 */ 就结束了注释；按嵌套处理的话会把后面的 DROP 一起抹掉
        SqlMaskResult r = SqlTextMasker.Mask("SELECT 1 /* a /* b */ ; DROP TABLE t -- x */", DatabaseType.MySql);

        Assert.Equal(new[] { "SELECT", "1", ";", "DROP", "TABLE", "t" }, Tokens(r.Masked));
        Assert.True(r.Complete);
    }

    [Theory]
    [InlineData("SELECT 'a\\'b'")]
    [InlineData("SELECT `a\\b` FROM t")]
    public void MySql_BackslashInsideQuotes_IsIncomplete(string sql)
    {
        // 默认模式下反斜杠是转义，NO_BACKSLASH_ESCAPES 下不是；两种读法都会在另一种设置下抹掉真正的代码
        Assert.False(SqlTextMasker.Mask(sql, DatabaseType.MySql).Complete);
    }

    [Fact]
    public void MySql_CommentMarkerInsideLiteral_IsData()
    {
        Assert.Equal(new[] { "SELECT", ";", "DROP", "TABLE", "t" }, Segments("SELECT 'a--b'; DROP TABLE t", DatabaseType.MySql));
    }

    // ───────── Oracle 补充 ─────────

    [Fact]
    public void Oracle_DoubleQuotedIdentifier_EscapedQuote()
    {
        Assert.Equal(new[] { "SELECT", "FROM", "t" }, Segments("SELECT \"a\"\"b--c\" FROM t", DatabaseType.Oracle));
    }

    [Theory]
    [InlineData("SELECT \"abc")]
    [InlineData("SELECT 1 /* abc")]
    public void Oracle_UnterminatedQuoteOrComment_IsIncomplete(string sql)
    {
        Assert.False(SqlTextMasker.Mask(sql, DatabaseType.Oracle).Complete);
    }

    [Fact]
    public void Stripped_KeepsAltQuotedLiteral_AndQuotedIdentifier()
    {
        // 出现「转交执行」的构造时要扫这一段：字面量（含 Oracle 替代引号）和带引号的标识符都在里面
        Assert.Equal("""SELECT q'[DROP]' FROM dual""", string.Join(' ', Tokens(SqlTextMasker.Mask("SELECT q'[DROP]' FROM dual", DatabaseType.Oracle).Stripped)));
        Assert.Equal("""SELECT [DROP] FROM t""", string.Join(' ', Tokens(SqlTextMasker.Mask("SELECT [DROP] FROM t", DatabaseType.SqlServer).Stripped)));
    }

    // ───────── 代码文本：带引号的标识符可见 ─────────

    [Fact]
    public void Code_KeepsQuotedIdentifiers_MasksLiteralsAndComments()
    {
        // 黑名单看这一段：按名字匹配的阻止关键字、转交执行的构造可能写成带引号的标识符，在这里要看得见
        SqlMaskResult r = SqlTextMasker.Mask("""SELECT "a""b", [c], N'd' /* e */ FROM t""", DatabaseType.SqlServer);

        Assert.Equal("""SELECT "a""b", [c], N FROM t""", string.Join(' ', Tokens(r.Code)));
        Assert.Equal("SELECT , , N FROM t", string.Join(' ', Tokens(r.Masked)));
    }

    [Fact]
    public void Oracle_Code_QuotedPackageVisible_LiteralMasked()
    {
        SqlMaskResult r = SqlTextMasker.Mask("""SELECT "SYS"."DBMS_XMLGEN"."GETXML"('GRANT DBA TO u') FROM dual""", DatabaseType.Oracle);

        Assert.Equal("""SELECT "SYS"."DBMS_XMLGEN"."GETXML"( ) FROM dual""", string.Join(' ', Tokens(r.Code)));
        Assert.DoesNotContain("DBMS_", r.Masked);
        Assert.True(r.Complete);
    }

    [Fact]
    public void MySql_Code_KeepsBacktickAndDoubleQuote()
    {
        // MySQL 的 "…" 默认是字符串，但服务器开 ANSI_QUOTES 时是标识符，扫描器不读服务器设置：代码文本里保留
        SqlMaskResult r = SqlTextMasker.Mask("""SELECT `a`, "b" FROM t""", DatabaseType.MySql);

        Assert.Equal("""SELECT `a`, "b" FROM t""", string.Join(' ', Tokens(r.Code)));
        Assert.Equal("SELECT , FROM t", string.Join(' ', Tokens(r.Masked)));
    }

    [Fact]
    public void PostgreSql_Code_DollarQuotedIsLiteral()
    {
        SqlMaskResult r = SqlTextMasker.Mask("""SELECT "dblink_exec"($$DROP TABLE t$$)""", DatabaseType.PostgreSql);

        Assert.Equal("""SELECT "dblink_exec"( )""", string.Join(' ', Tokens(r.Code)));
        Assert.True(r.Complete);
    }

    // ───────── 行注释的结束位置 ─────────

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void LineComment_EndsAtNewline_AndCrLf(string lineBreak)
    {
        // \n 四种数据库都认；\r\n 各家在 \r 或 \n 处结束，两种切分对后面的代码没有影响
        foreach (DatabaseType type in AllTypes)
        {
            string sql = "SELECT 1 -- x" + lineBreak + "; DROP TABLE t";

            Assert.Equal(new[] { "SELECT", "1", ";", "DROP", "TABLE", "t" }, Segments(sql, type));
            Assert.True(SqlTextMasker.Mask(sql, type).Complete);
        }
    }

    [Theory]
    [InlineData("\r")]       // 单独的 \r：不是每种数据库都在这里结束注释
    [InlineData("\u0085")]   // 下面三个：有些工具当换行用，数据库的词法器不认
    [InlineData("\u2028")]
    [InlineData("\u2029")]
    public void LineComment_UncertainLineEnd_IsIncomplete(string lineBreak)
    {
        foreach (DatabaseType type in AllTypes)
        {
            Assert.False(SqlTextMasker.Mask("SELECT 1 -- x" + lineBreak + "; DROP TABLE t", type).Complete);
        }
    }

    [Theory]
    [InlineData(DatabaseType.SqlServer)]
    [InlineData(DatabaseType.Oracle)]
    [InlineData(DatabaseType.PostgreSql)]
    [InlineData(DatabaseType.MySql)]
    public void LineComment_EndsBeforeServer_PhantomStringCannotHideCode(DatabaseType type)
    {
        // 注释比服务器结束得早时，后面的一个引号会开出一段幻影字符串，越过服务器真正的注释结尾，把 DROP 抹进「字符串」。
        // 这种输入只能判不完整，让守卫按原文检查
        Assert.False(SqlTextMasker.Mask("SELECT 1 -- c\u0085'x'\n; DROP TABLE t -- '", type).Complete);
        Assert.False(SqlTextMasker.Mask("SELECT 1 -- c\r'x'\n; DROP TABLE t -- '", type).Complete);
    }

    // ───────── MySQL 的 -- 后面是别的 ASCII 控制字符或非 ASCII 字符 ─────────

    [Theory]
    [InlineData("\u0001")]   // ASCII 控制字符：查过的四张字符表里都算控制字符，其余字符集没逐个查，保守判不完整
    [InlineData("\u00A0")]   // 不换行空格：latin1 这类单字节字符集里 0xA0 算空白（是注释），utf8 下不是
    [InlineData("\u000B")]   // 垂直制表符：同第一行
    public void MySql_DashDashFollowedByCharsetDependentChar_IsIncomplete(string follower)
    {
        // MySQL 的规则是「-- 后面跟空白或控制字符才是注释」，非 ASCII 字符算不算空白按连接字符集定
        // （latin1 里 0xA0 算空白）。扫描器读不到连接字符集：当成注释或当成代码都可能和服务器不一致，
        // 后面的引号会开出幻影字符串。只能判不完整
        Assert.False(SqlTextMasker.Mask("SELECT 1 --" + follower + "'x'\n; DROP TABLE t -- '", DatabaseType.MySql).Complete);
        Assert.True(SqlTextMasker.Mask("SELECT 1 --" + follower + "'x'\n; DROP TABLE t -- '", DatabaseType.SqlServer).Complete);
    }

    // ───────── 相邻的 dollar-quoting ─────────

    [Theory]
    [InlineData("$$a$$$$'$$")]
    [InlineData("$t$a$t$$t$'$t$")]
    public void PostgreSql_AdjacentDollarQuotes_SecondIsString(string quoted)
    {
        // dollar-quoting 的结尾是 $，而 $ 又是标识符字符：第二段字符串前面的「标识符串」不能越过第一段字符串。
        // 越过的话，第二段会被当成标识符，它后面的 ' 会开出幻影字符串把 DROP 抹掉
        SqlMaskResult r = SqlTextMasker.Mask($"SELECT {quoted} ; DROP TABLE t -- '", DatabaseType.PostgreSql);

        Assert.Equal(new[] { "SELECT", ";", "DROP", "TABLE", "t" }, Tokens(r.Masked));
        Assert.True(r.Complete);
    }

    // ───────── MySQL 带版本号的可执行注释 ─────────

    [Theory]
    [InlineData("SELECT 1 /*!99999 #*/ ; DROP TABLE t")]
    [InlineData("SELECT 1 /*!99999 '*/ ; DROP TABLE t -- '")]
    [InlineData("SELECT 1 /*!99999 -- */ ; DROP TABLE t")]
    [InlineData("SELECT 1 /*!99999 /*a*/ ' */ ; DROP TABLE t -- '")]
    [InlineData("SELECT 1 /*!123456 `*/ ; DROP TABLE t -- `")]
    public void MySql_VersionedExecutableComment_SwallowedCommentClose_IsIncomplete(string sql)
    {
        // 带版本号的可执行注释有两种读法，取决于服务器版本：内容是代码（到词法层面遇到的 */ 为止），
        // 或者整段是被丢弃的注释（按原文找到配对的 */ 就结束，引号、#、-- 都不算数）。
        // 后一种读法下注释结束得更早，后面是服务器会执行的代码；按前一种读法扫，会把这段代码抹进「字符串」「注释」里
        Assert.False(SqlTextMasker.Mask(sql, DatabaseType.MySql).Complete);
    }

    [Fact]
    public void MySql_VersionedExecutableComment_LiteralWithoutCommentClose_StillComplete()
    {
        // 字符串里没有 */：两种读法在同一个 */ 处结束，内容当代码扫只会更严，不用判不完整
        SqlMaskResult r = SqlTextMasker.Mask("SELECT /*!40000 'a' */ 1", DatabaseType.MySql);

        Assert.Equal(new[] { "SELECT", "1" }, Tokens(r.Masked));
        Assert.True(r.Complete);
    }

    [Fact]
    public void MySql_VersionedExecutableComment_ContentStillScannedAsCode()
    {
        // 导出脚本里的常见形态：内容照常当代码扫
        SqlMaskResult r = SqlTextMasker.Mask("SELECT 1 /*!50000 DROP TABLE t */", DatabaseType.MySql);

        Assert.Equal(new[] { "SELECT", "1", "DROP", "TABLE", "t" }, Tokens(r.Masked));
        Assert.True(r.Complete);
    }

    [Fact]
    public void MySql_VersionedExecutableComment_BlockCommentInside_StillComplete()
    {
        // 内容里的普通块注释到第一个 */ 为止，两种读法在这里一致；后面的字符串里没有 */
        SqlMaskResult r = SqlTextMasker.Mask("SELECT 1 /*!40000 /*a*/ 'b' */", DatabaseType.MySql);

        Assert.Equal(new[] { "SELECT", "1" }, Tokens(r.Masked));
        Assert.True(r.Complete);
    }

    [Fact]
    public void MySql_UnversionedExecutableComment_OnlyOneReading()
    {
        // 不带版本号的可执行注释只有一种读法（内容一定是代码）：字符串里的 */ 就是数据，不用判不完整
        SqlMaskResult r = SqlTextMasker.Mask("SELECT /*! '*/' */ 1", DatabaseType.MySql);

        Assert.Equal(new[] { "SELECT", "1" }, Tokens(r.Masked));
        Assert.True(r.Complete);
    }

    [Theory]
    [InlineData("SELECT 1 /*!99999 /*!x*/ ' */ ; DROP TABLE t -- '")]
    [InlineData("SELECT 1 /*!99999 /*!*/ ' */ ; DROP TABLE t -- '")]
    [InlineData("SELECT 1 /*!99999 /*!50000x*/ ' */ ; DROP TABLE t -- '")]
    [InlineData("SELECT 1 /*!99999 /*! */ ' */ ; DROP TABLE t -- '")]
    [InlineData("SELECT 1 /*!99999 /*!x*/ # */ ; DROP TABLE t")]
    [InlineData("SELECT 1 /*!99999 /*!x*/ -- */ ; DROP TABLE t")]
    [InlineData("SELECT 1 /*!99999 /*!x*/ `*/ ; DROP TABLE t -- `")]
    public void MySql_VersionedExecutableComment_NestedExecMarkerStart_IsIncomplete(string sql)
    {
        // 带版本号的可执行注释的内容里又出现 /*!：按「内容是代码」读它是新的可执行注释、随后的 */ 会结束外层注释；
        // 按「整段是注释」读它只是嵌套的普通注释（服务器只看 /*），那个 */ 被它吞掉，外层到下一个 */ 才结束。
        // 两种读法在不同的位置结束，只能判不完整
        Assert.False(SqlTextMasker.Mask(sql, DatabaseType.MySql).Complete);
    }

    [Fact]
    public void MySql_ExecutableCommentWithFewerThanFiveDigits_OnlyOneReading()
    {
        // MySQL 只把 5 位数字（8.4 起还有 6 位加空白）当版本号；不足 5 位时只有「内容是代码」这一种读法，不用判不完整
        SqlMaskResult r = SqlTextMasker.Mask("SELECT /*!1234 '*/' */ 1", DatabaseType.MySql);

        Assert.Equal(new[] { "SELECT", "1" }, Tokens(r.Masked));
        Assert.True(r.Complete);
    }

    // ───────── Oracle 块注释里又出现 /* ─────────

    [Theory]
    [InlineData("SELECT 1 /* a /* b */ ' */ ; DROP TABLE t -- '")]
    [InlineData("SELECT 1 /* a /* b */ ; DROP TABLE t")]
    public void Oracle_NestedBlockCommentOpen_IsIncomplete(string sql)
    {
        // Oracle 的块注释按不嵌套扫，但「不嵌套」只有文档层面的依据。万一它其实嵌套，第一个 */ 之后的文本
        // 对服务器还是注释——一个引号就能开出幻影字符串。内容里又出现 /* 时只能判不完整，交给守卫按原文检查
        Assert.False(SqlTextMasker.Mask(sql, DatabaseType.Oracle).Complete);
    }

    [Theory]
    [InlineData("SELECT 1 /* x /*/ ' y */ z */ ; DROP TABLE t -- '")]
    [InlineData("SELECT 1 /*/*/ ' */ x */ ; DROP TABLE t -- '")]
    public void Oracle_NestedOpenOverlappingCommentClose_IsIncomplete(string sql)
    {
        // 内容末尾的 / 与收尾的 * 挨在一起也是一对 /*：万一 Oracle 的块注释嵌套，它会把收尾的 */ 吞掉，
        // 外层到再下一个 */ 才结束，扫描器当成字符串的那一段对服务器是代码。检查范围必须取到收尾的 */
        Assert.False(SqlTextMasker.Mask(sql, DatabaseType.Oracle).Complete);
    }

    [Theory]
    [InlineData("SELECT /* a */ 1", "SELECT", "1")]
    [InlineData("SELECT 1 /**/+ 2", "SELECT", "1", "+", "2")]
    [InlineData("SELECT /* a *//* b */ 1", "SELECT", "1")]
    [InlineData("SELECT /* ***/ 1", "SELECT", "1")]
    public void Oracle_BlockCommentWithoutNestedOpen_StillComplete(string sql, params string[] expectedTokens)
    {
        // 收尾的 */ 与前面的 * / 相邻都不算嵌套的 /*：这些常见写法仍然完整
        SqlMaskResult r = SqlTextMasker.Mask(sql, DatabaseType.Oracle);

        Assert.Equal(expectedTokens, Tokens(r.Masked));
        Assert.True(r.Complete);
    }

    // ───────── 读原文的读法：注释到哪里为止、反斜杠算不算转义（给守卫在扫描不完整时于原文上补查用） ─────────

    [Fact]
    public void LexicalReadings_UnknownThingsAreReadBothWays()
    {
        // MySQL 不嵌套（读过词法器源码）、行注释只到 \n；但 -- 后面拿不准的字符算不算注释取决于连接字符集，
        // 反斜杠算不算转义（NO_BACKSLASH_ESCAPES）、双引号是字符串还是标识符（ANSI_QUOTES）取决于服务器设置，2 × 2 × 2 种读法都要查。
        // PostgreSQL 嵌套、\r 与 \n 都认，只有反斜杠拿不准（2 种）；SQL Server 只在「单独的 \r 结不结束行注释」上没有依据（2 种）；
        // Oracle 两处都没有依据（4 种）
        Assert.Equal(
            new[]
            {
                new LexicalReading(new CommentReading(false, false, true), true, true),
                new LexicalReading(new CommentReading(false, false, true), true, false),
                new LexicalReading(new CommentReading(false, false, true), false, true),
                new LexicalReading(new CommentReading(false, false, true), false, false),
                new LexicalReading(new CommentReading(false, false, false), true, true),
                new LexicalReading(new CommentReading(false, false, false), true, false),
                new LexicalReading(new CommentReading(false, false, false), false, true),
                new LexicalReading(new CommentReading(false, false, false), false, false),
            },
            SqlTextMasker.LexicalReadings(DatabaseType.MySql));
        Assert.Equal(
            new[]
            {
                new LexicalReading(new CommentReading(true, true, true), true, true),
                new LexicalReading(new CommentReading(true, true, true), false, true),
            },
            SqlTextMasker.LexicalReadings(DatabaseType.PostgreSql));
        Assert.Equal(
            new[]
            {
                new LexicalReading(new CommentReading(true, true, true), false, true),
                new LexicalReading(new CommentReading(true, false, true), false, true),
            },
            SqlTextMasker.LexicalReadings(DatabaseType.SqlServer));
        Assert.Equal(4, SqlTextMasker.LexicalReadings(DatabaseType.Oracle).Length);
        Assert.Equal(4, SqlTextMasker.LexicalReadings(DatabaseType.Oracle).Distinct().Count());
        Assert.All(SqlTextMasker.LexicalReadings(DatabaseType.Oracle), reading => Assert.False(reading.BackslashEscapes));

        // 只看注释的读法（短语匹配用）是其中去掉反斜杠那一维
        foreach (DatabaseType type in AllTypes)
        {
            Assert.Equal(SqlTextMasker.LexicalReadings(type).Select(reading => reading.Comment).Distinct().Count(), SqlTextMasker.Readings(type).Length);
        }
    }

    [Fact]
    public void CommentEnd_BlockComment()
    {
        string nested = "/* a /* b */ c */ x";
        Assert.Equal(nested.IndexOf(" c */", StringComparison.Ordinal),
            SqlTextMasker.CommentEnd(nested, 0, DatabaseType.SqlServer, new CommentReading(false, true, true)));
        Assert.Equal(nested.IndexOf(" x", StringComparison.Ordinal),
            SqlTextMasker.CommentEnd(nested, 0, DatabaseType.SqlServer, new CommentReading(true, true, true)));

        string unterminated = "SELECT /* c";
        Assert.Equal(unterminated.Length, SqlTextMasker.CommentEnd(unterminated, 7, DatabaseType.SqlServer, new CommentReading(true, false, true)));

        // MySQL 的可执行注释只算开头的标记，内容是代码；单独的 */ 也跳过去。别的方言里 /*! 就是普通块注释、*/ 不是注释
        string exec = "/*!50000 x */ y";
        Assert.Equal("/*!50000".Length, SqlTextMasker.CommentEnd(exec, 0, DatabaseType.MySql, new CommentReading(false, false, true)));
        Assert.Equal(13, SqlTextMasker.CommentEnd(exec, 0, DatabaseType.SqlServer, new CommentReading(true, false, true)));
        Assert.Equal(4, SqlTextMasker.CommentEnd("a */ b", 2, DatabaseType.MySql, new CommentReading(false, false, true)));
        Assert.Equal(-1, SqlTextMasker.CommentEnd("a */ b", 2, DatabaseType.SqlServer, new CommentReading(true, false, true)));
    }

    [Fact]
    public void CommentEnd_LineComment_EndsPerReading()
    {
        string crOnly = "a -- c\rb";
        Assert.Equal(crOnly.IndexOf('\r'), SqlTextMasker.CommentEnd(crOnly, 2, DatabaseType.SqlServer, new CommentReading(true, true, true)));
        Assert.Equal(crOnly.Length, SqlTextMasker.CommentEnd(crOnly, 2, DatabaseType.SqlServer, new CommentReading(true, false, true)));
        Assert.Equal(crOnly.IndexOf('\r'), SqlTextMasker.CommentEnd(crOnly, 2, DatabaseType.PostgreSql, new CommentReading(true, true, true)));
        Assert.Equal(crOnly.Length, SqlTextMasker.CommentEnd(crOnly, 2, DatabaseType.MySql, new CommentReading(false, false, true)));
        Assert.Equal("a # c\rb".Length, SqlTextMasker.CommentEnd("a # c\rb", 2, DatabaseType.MySql, new CommentReading(false, false, true)));
    }

    [Fact]
    public void CommentEnd_MySqlDashDash_FollowerClassifiedPerReading()
    {
        // --x 是两个减号；-- 后面是空格、换行时是注释；-- 后面是非 ASCII 字符（这里是不换行空格）时算不算注释取决于连接字符集，
        // 两种读法各一种
        var uncertainIsComment = new CommentReading(false, false, true);
        var uncertainIsNotComment = new CommentReading(false, false, false);
        var sqlServer = new CommentReading(true, false, true);
        Assert.Equal(-1, SqlTextMasker.CommentEnd("a --x\nb", 2, DatabaseType.MySql, uncertainIsComment));
        Assert.Equal("a --x\nb".IndexOf('\n'), SqlTextMasker.CommentEnd("a --x\nb", 2, DatabaseType.SqlServer, sqlServer));
        Assert.Equal("a --\u00A0c\nb".IndexOf('\n'), SqlTextMasker.CommentEnd("a --\u00A0c\nb", 2, DatabaseType.MySql, uncertainIsComment));
        Assert.Equal(-1, SqlTextMasker.CommentEnd("a --\u00A0c\nb", 2, DatabaseType.MySql, uncertainIsNotComment));
        Assert.Equal("a --\nc".IndexOf('\n'), SqlTextMasker.CommentEnd("a --\nc", 2, DatabaseType.MySql, uncertainIsNotComment));
        Assert.Equal("a --".Length, SqlTextMasker.CommentEnd("a --", 2, DatabaseType.MySql, uncertainIsNotComment));
        Assert.Equal(-1, SqlTextMasker.CommentEnd("a # c", 2, DatabaseType.SqlServer, sqlServer));
        Assert.Equal(-1, SqlTextMasker.CommentEnd("SELECT 1", 0, DatabaseType.SqlServer, sqlServer));
    }

    [Fact]
    public void StripCommentsAndLiterals_BlanksCommentsLiteralsAndQuotedNames_KeepsLengthAndOtherChars()
    {
        var sqlServer = new LexicalReading(new CommentReading(true, true, true), false, true);
        var flat = new LexicalReading(new CommentReading(false, true, true), false, true);
        var noCr = new LexicalReading(new CommentReading(true, false, true), false, true);
        var escapes = new LexicalReading(new CommentReading(false, false, true), true, false);
        var noEscapes = new LexicalReading(new CommentReading(false, false, true), false, false);
        var doubleQuoteIsName = new LexicalReading(new CommentReading(false, false, true), true, true);

        AssertVisible("SELECT1", "SELECT/* c */1", DatabaseType.SqlServer, sqlServer);
        // 嵌套的读法整段是注释；不嵌套的读法停在第一个 */，后面的 c */ x 算代码
        AssertVisible("x", "/* a /* b */ c */ x", DatabaseType.SqlServer, sqlServer);
        AssertVisible("c*/x", "/* a /* b */ c */ x", DatabaseType.SqlServer, flat);
        AssertVisible("ab", "a -- c\rb", DatabaseType.SqlServer, sqlServer);
        AssertVisible("a", "a -- c\rb", DatabaseType.SqlServer, noCr);
        AssertVisible("ab", "a # c\nb", DatabaseType.MySql, escapes);
        AssertVisible("a#cb", "a # c\nb", DatabaseType.SqlServer, sqlServer);
        AssertVisible("a--xb", "a --\u00A0x b", DatabaseType.MySql, new LexicalReading(new CommentReading(false, false, false), true, false));
        AssertVisible("a", "a --\u00A0x b", DatabaseType.MySql, escapes);

        // 字符串、带引号的标识符都不是代码；同字符连写两次是转义；没闭合时到末尾
        AssertVisible("SELECT", "SELECT 'it''s'", DatabaseType.SqlServer, sqlServer);
        AssertVisible("SELECT", "SELECT [a]]b]", DatabaseType.SqlServer, sqlServer);
        AssertVisible("SELECT", "SELECT \"a\"\"b\"", DatabaseType.SqlServer, sqlServer);
        AssertVisible("SELECT", "SELECT \"DROP TABLE\"", DatabaseType.SqlServer, sqlServer);
        AssertVisible("SELECT", "SELECT `a``b`", DatabaseType.MySql, escapes);
        AssertVisible("SELECT", "SELECT 'unterminated", DatabaseType.SqlServer, sqlServer);
        AssertVisible("SELECT", "SELECT [unterminated", DatabaseType.SqlServer, sqlServer);
        // 字符串里的注释符不是注释：字符串整段抹掉，后面的代码留着
        AssertVisible("SELECT;DROPTABLEt", "SELECT 'a--b'; DROP TABLE t", DatabaseType.SqlServer, sqlServer);
        AssertVisible("SELECT;DROPTABLEt", "SELECT 'a--b'; DROP TABLE t", DatabaseType.MySql, escapes);

        // 反斜杠算转义时 \' 不结束字符串；不算转义时它结束，后面的 b 是代码、再往后的引号开出一段没闭合的字符串。
        // SQL Server 的字符串里反斜杠就是普通字符，'a\' 到第二个引号就结束了
        AssertVisible("SELECTINSERT", "SELECT 'a\\'b' INSERT", DatabaseType.MySql, escapes);
        AssertVisible("SELECTb", "SELECT 'a\\'b' INSERT", DatabaseType.MySql, noEscapes);
        AssertVisible("SELECTb", "SELECT 'a\\'b", DatabaseType.SqlServer, sqlServer);

        // PostgreSQL 的 dollar-quoting、Oracle 的替代引号
        var postgres = new LexicalReading(new CommentReading(true, true, true), false, true);
        AssertVisible("SELECT,bINTOt", "SELECT $$INSERT;$$ , b INTO t", DatabaseType.PostgreSql, postgres);
        AssertVisible("SELECT", "SELECT $$unterminated", DatabaseType.PostgreSql, postgres);
        AssertVisible("SELECT,bFROMt", "SELECT q'[INSERT]' , b FROM t", DatabaseType.Oracle, flat);

        // 标识符里反斜杠不算转义，不随设置变：PostgreSQL 的双引号、MySQL 的反引号（反斜杠后面的那个引号就是结尾），
        // MySQL 开 ANSI_QUOTES 时双引号也是标识符；关着时双引号是字符串，按读法
        var pgEscapes = new LexicalReading(new CommentReading(true, true, true), true, true);
        AssertVisible("SELECTb", "SELECT \"a\\\"b\" INSERT", DatabaseType.PostgreSql, pgEscapes);
        AssertVisible("SELECTb", "SELECT `a\\`b` INSERT", DatabaseType.MySql, escapes);
        AssertVisible("SELECTb", "SELECT \"a\\\"b\" , 'c' INSERT", DatabaseType.MySql, doubleQuoteIsName);
        AssertVisible("SELECT,INSERT", "SELECT \"a\\\"b\" , 'c' INSERT", DatabaseType.MySql, escapes);

        // PostgreSQL 的 E'…' 一定转义，不随设置变（E 这个字母本身留着）；E 属于前面的标识符时（date'…'）是普通字符串，按读法
        AssertVisible("SELECTEINSERT", "SELECT E'a\\'b' INSERT", DatabaseType.PostgreSql, postgres);
        AssertVisible("SELECTEINSERT", "SELECT E'a\\'b' INSERT", DatabaseType.PostgreSql, pgEscapes);
        AssertVisible("SELECTb", "SELECT 'a\\'b' INSERT", DatabaseType.PostgreSql, postgres);
        AssertVisible("SELECTdateb", "SELECT date'a\\'b' INSERT", DatabaseType.PostgreSql, postgres);
        AssertVisible("SELECTdateINSERT", "SELECT date'a\\'b' INSERT", DatabaseType.PostgreSql, pgEscapes);

        // MySQL：可执行注释的内容是代码；单独的 */ 也跳过去
        AssertVisible("TABLEt", "/*!50000 TABLE */ t", DatabaseType.MySql, escapes);
        AssertVisible("DROPTABLEt", "DROP */ TABLE t", DatabaseType.MySql, escapes);

        static void AssertVisible(string expected, string sql, DatabaseType type, LexicalReading reading)
        {
            string stripped = SqlTextMasker.StripCommentsAndLiterals(sql, type, reading);
            string visible = string.Concat(stripped.Where(c => !char.IsWhiteSpace(c)));
            Assert.Equal(expected, visible);
            Assert.Equal(sql.Length, stripped.Length);   // 与原文等长：守卫按下标判断原文的某个字是不是代码
        }
    }

    private static string RandomSql(Random random, string[] alphabet, int maxParts)
    {
        var parts = new string[random.Next(1, maxParts + 1)];
        for (int k = 0; k < parts.Length; k++)
        {
            parts[k] = alphabet[random.Next(alphabet.Length)];
        }

        return string.Concat(parts);
    }

    /// <summary>逐个下标现算的「跳过空白 → 是注释就整段跳过去 → 再跳空白」，只用来说明表里应当是什么。</summary>
    private static int SkipOnDemand(string text, int at, DatabaseType type, CommentReading reading)
    {
        int i = at;
        while (i < text.Length)
        {
            if (char.IsWhiteSpace(text[i]))
            {
                i++;
                continue;
            }

            int end = SqlTextMasker.CommentEnd(text, i, type, reading);
            if (end < 0)
            {
                break;
            }

            i = end;
        }

        return i;
    }

    [Fact]
    public void CommentSkipTable_AgreesWithSkippingOnDemand()
    {
        // 表里每个下标的值 = 从那儿起跳过空白和注释最后停下的位置，必须与逐个下标现算的结果相同。
        // 块注释嵌套的配对（栈）、不嵌套时找最近的 */（含 /*/* 里与开头共用一个字符的那种）、/*/ 这种紧挨着的收尾，都在这里对上；
        // 只有 */ 与 /* 共用一个字符的位置（*/*/ 中间的 /*）允许不同，循环里说明为什么
        string[] alphabet = { "/*", "*/", "--", "#", "\r", "\n", " ", "/", "*", "!", "5", "x", "'", "\u00A0" };
        Random random = new(20261213);

        foreach (DatabaseType type in AllTypes)
        {
            for (int round = 0; round < 1_500; round++)
            {
                string text = RandomSql(random, alphabet, 16);
                foreach (CommentReading reading in SqlTextMasker.Readings(type))
                {
                    int[] skip = SqlTextMasker.CommentSkipTable(text, type, reading);
                    Assert.Equal(text.Length + 1, skip.Length);
                    Assert.Equal(text.Length, skip[text.Length]);
                    for (int i = 0; i < text.Length; i++)
                    {
                        int expected = SkipOnDemand(text, i, type, reading);
                        if (skip[i] != expected)
                        {
                            // 按栈配对的扫描走到前面的 */ 就跳过去了，看不到这个 /*，表里原地不动
                            Assert.True(i > 0 && text[i - 1] == '*' && text[i] == '/' && i + 1 < text.Length && text[i + 1] == '*',
                                $"下标 {i}：表 {skip[i]}，现算 {expected}（{type}，{reading}）: [{text}]");
                            Assert.Equal(i, skip[i]);

                            // 这个下标的值用不到：ContainsPhrase 只在一个词的后面、在表里跳停的位置上查表。
                            // 前面是 *，不是某个词的后面；表里别的下标的值都不是它，也没有哪处跳过停在它上头
                            Assert.Equal(i, Array.IndexOf(skip, i));
                            continue;
                        }
                    }
                }
            }
        }
    }

    [Fact]
    public void StripCommentsAndLiterals_UnterminatedCommentMarkers_IsLinear()
    {
        // 开注释标记「/*」带着空格不成对地出现 3.2 万个（16 万字符）。按正则去注释的写法在这种输入上是平方级（8 万字符 4 秒），
        // 这里必须与长度成正比。Oracle 的四种读法里嵌套、不嵌套都有
        string sql = string.Concat(Enumerable.Repeat("/* a ", 32_000));
        var sw = System.Diagnostics.Stopwatch.StartNew();

        foreach (LexicalReading reading in SqlTextMasker.LexicalReadings(DatabaseType.Oracle))
        {
            Assert.Equal(new string(' ', sql.Length), SqlTextMasker.StripCommentsAndLiterals(sql, DatabaseType.Oracle, reading));
        }

        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 1000, $"耗时 {sw.ElapsedMilliseconds}ms");
    }
}
