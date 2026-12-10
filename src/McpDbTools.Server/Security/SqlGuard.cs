using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using McpDbTools.Server.Configuration;

namespace McpDbTools.Server.Security;

/// <summary>SQL 语句分类，供 DbQueryTool 选执行路径。</summary>
public enum StatementKind { Read, Write }

/// <summary>
/// SQL 校验结果。
/// </summary>
public sealed record SqlGuardResult
{
    public bool Allowed { get; init; }
    public StatementKind Kind { get; init; }
    public string Reason { get; init; } = string.Empty;
    public string ErrorCode { get; init; } = string.Empty;

    public static SqlGuardResult Allow(StatementKind kind = StatementKind.Read) => new() { Allowed = true, Kind = kind };
    public static SqlGuardResult Deny(string reason, string code) => new() { Allowed = false, Reason = reason, ErrorCode = code };
}

/// <summary>
/// SQL 安全守卫：白名单（按数据库类型）+ 黑名单（三层合并的阻止关键字）双重校验。
/// </summary>
public interface ISqlGuard
{
    /// <summary>校验 SQL 是否允许执行。</summary>
    SqlGuardResult Validate(string sql, ResolvedDatabase database);
}

/// <summary>
/// SQL 安全守卫实现。
/// <para>
/// 校验流程：
/// <list type="number">
/// <item>扫描 SQL 并选定检查文本：注释、字符串字面量、带引号的标识符按各方言的规则识别（SqlTextMasker）。
/// 首关键字、DBCC、CTE 判定看抹掉它们之后的文本，黑名单看只抹掉注释与字符串字面量的文本；
/// 扫描不完整时两者都改看原文（原文的首个标记过不了白名单，黑名单字样也一个不会少；被注释隔开的多词关键字、过程组写法再按「注释当空白」补查）；
/// MySQL 的带版本号的可执行注释有两种读法（服务器版本较低时整段被丢弃）：会换掉首条语句、或拼出关键字的写法直接拒绝，
/// 其余的按丢弃之后的文本再检查一遍</item>
/// <item>提取首句首关键字，按数据库类型做白名单判断</item>
/// <item>DBCC 子命令校验（仅放行只读诊断子命令）</item>
/// <item>只读环境的过程调用校验（SQL Server 只开放内置的只读诊断过程，其余数据库不开放过程调用）</item>
/// <item>对整段 SQL 做黑名单检查，拦截多语句注入（如 SELECT 1; DROP TABLE x、SELECT 'a--b'; DROP TABLE x）；
/// 出现「转交执行」的构造、或过程调用没有经过校验（写环境）时，字符串字面量也纳入检查</item>
/// <item>写环境下 WITH 开头的语句再做 CTE 写动词判定</item>
/// </list>
/// </para>
/// </summary>
public sealed class SqlGuard : ISqlGuard
{
    // 块注释 /* ... */（跨行）与行注释 -- ...
    private static readonly Regex CommentPattern = new(@"/\*.*?\*/|--[^\r\n]*", RegexOptions.Singleline | RegexOptions.Compiled);
    // 连续空白归一
    private static readonly Regex WhitespacePattern = new(@"\s+", RegexOptions.Compiled);

    /// <summary>白名单：按数据库类型允许的首关键字集合。</summary>
    private static readonly IReadOnlyDictionary<DatabaseType, IReadOnlySet<string>> WhitelistByType =
        new Dictionary<DatabaseType, IReadOnlySet<string>>
        {
            [DatabaseType.SqlServer] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "SELECT", "WITH", "EXEC", "EXECUTE", "DBCC",
                "SP_HELP", "SP_TABLES", "SP_COLUMNS", "SP_PKEYS", "SP_SPACEUSED", "SP_HELPTEXT"
            },
            [DatabaseType.MySql] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                // CALL 过首关键字白名单后在过程调用校验处被拒（只读环境）；写环境在白名单处按动态 SQL 入口拒绝
                "SELECT", "WITH", "EXEC", "EXECUTE", "CALL",
                "SHOW", "DESCRIBE", "DESC", "EXPLAIN"
            },
            [DatabaseType.Oracle] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                // CALL 过首关键字白名单后在过程调用校验处被拒（只读环境）；写环境在白名单处按动态 SQL 入口拒绝
                "SELECT", "WITH", "EXEC", "EXECUTE", "CALL",
                "DESCRIBE", "DESC"
            },
            [DatabaseType.PostgreSql] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                // CALL 过首关键字白名单后在过程调用校验处被拒（只读环境）；写环境在白名单处按动态 SQL 入口拒绝
                "SELECT", "WITH", "CALL", "EXPLAIN", "SHOW", "TABLE", "VALUES"
            }
        };

    /// <summary>
    /// 写白名单：在只读白名单基础上追加的写动词首关键字。仅用于 AllowWrite=true 环境。
    /// <para>不放 EXEC/EXECUTE/CALL/PREPARE —— 动态 SQL 是多语句注入主路径，必须经黑名单拦截。</para>
    /// <para>COMMENT 放行补表/列中文注释的运维需求（仅元数据注释，风险低于 ALTER/DROP）；只读环境仍拒绝。</para>
    /// </summary>
    private static readonly IReadOnlySet<string> WriteVerbKeywords =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "INSERT", "UPDATE", "DELETE", "CREATE", "ALTER", "DROP", "MERGE", "REPLACE", "COMMENT"
        };

    /// <summary>
    /// 动态 SQL 入口关键字。写环境下即使首关键字在只读白名单也拒绝（多语句注入防线），
    /// 只读环境继续按只读白名单放行（保持既有行为）。
    /// </summary>
    private static readonly IReadOnlySet<string> DynamicSqlKeywords =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "EXEC", "EXECUTE", "CALL", "PREPARE"
        };

    /// <summary>SqlServer DBCC 只读诊断子命令白名单（仅基础只读形态，修复选项单独拦截）。</summary>
    private static readonly IReadOnlySet<string> SqlServerDbccReadOnlySubcommands =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "SHOW_STATISTICS", "SHOWCONTIG",
            "CHECKDB", "CHECKTABLE", "CHECKALLOC", "CHECKCATALOG",
            "SQLPERF", "INPUTBUFFER", "OPENTRAN", "USEROPTIONS",
            "TRACESTATUS", "PROCCACHE"
        };

    /// <summary>DBCC 修复选项修饰符（即使子命令在白名单也拒）。</summary>
    private static readonly IReadOnlySet<string> DbccRepairModifiers =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "REPAIR_ALLOW_DATA_LOSS", "REPAIR_REBUILD", "REPAIR_FAST", "REPAIR"
        };

    /// <summary>
    /// 只读环境（SQL Server）开放的内置只读诊断过程。字母序，也是拒绝消息里名单的顺序。
    /// 代码常量，不从配置读——内置关键字只是配置缺省时的回退值。
    /// </summary>
    private static readonly string[] SqlServerReadOnlyProcs =
    {
        "sp_columns", "sp_databases", "sp_enum_errorlogs", "sp_help", "sp_helpdb", "sp_helpfile",
        "sp_helptext", "sp_pkeys", "sp_readerrorlog", "sp_spaceused", "sp_tables", "sp_who", "sp_who2",
        "xp_enum_errorlogs", "xp_readerrorlog"
    };

    private static readonly HashSet<string> SqlServerReadOnlyProcSet =
        new(SqlServerReadOnlyProcs, StringComparer.OrdinalIgnoreCase);

    /// <summary>拒绝消息里带的名单：15 个过程，逗号分隔。</summary>
    private static readonly string SqlServerReadOnlyProcList = string.Join(", ", SqlServerReadOnlyProcs);

    /// <summary>
    /// 测试用：SQL Server 首关键字白名单里的名字。批的首条语句可以省略 EXEC 直接写过程名，
    /// 所以这里能不带 EXEC 调用的名字必须都在只读诊断过程里（有用例校验这条不变式）。
    /// </summary>
    internal static IReadOnlySet<string> SqlServerFirstKeywords => WhitelistByType[DatabaseType.SqlServer];

    /// <summary>测试用：这个名字是不是只读环境开放的只读诊断过程（忽略大小写，与校验时用的是同一个集合）。</summary>
    internal static bool IsSqlServerReadOnlyProc(string name) => SqlServerReadOnlyProcSet.Contains(name);

    /// <summary>
    /// 过程调用里转到链接服务器或外部数据源执行的子句（EXEC … AT 名称）。
    /// 现行 T-SQL 语法只允许它跟在带括号的动态 SQL 后面；这里按防御处理——过程名后面出现就拒，
    /// 免得白名单里的过程被转到别的服务器上执行（旧版本引擎上这种写法合不合法没有核实）。
    /// </summary>
    private static readonly Regex AtLinkedServerPattern = new(
        @"(?<![\w@$#])AT(?![\w@$#])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private const string SqlServerProcListPrefix = "只读环境只开放内置的只读诊断过程: ";

    /// <summary>SQL Server 的过程调用关键字（CALL 不是 T-SQL 关键字，可能有同名列）。</summary>
    private static readonly Regex SqlServerProcCallPattern = new(
        @"(?<![\w@$#])(?:EXECUTE|EXEC)(?![\w@$#])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>PostgreSQL 的过程调用关键字（EXEC 在 PG 里不是关键字，可能有同名列）。</summary>
    private static readonly Regex PostgreSqlProcCallPattern = new(
        @"(?<![\w@$#])(?:EXECUTE|CALL)(?![\w@$#])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>过程调用里切换执行身份的子句。</summary>
    private static readonly Regex ExecuteAsPattern = new(
        @"\bEXECUTE\s+AS\b|\bAS\s+(?:LOGIN|USER|CALLER|SELF|OWNER)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// 「转交执行」构造：出现即把字符串字面量也纳入黑名单检查（仅去注释文本）。
    /// 名单是代码常量——内置关键字只是配置缺省时的回退值，不能靠配置保证。
    /// Oracle 的 DBMS_ 包不逐个列举：凡是用到 DBMS_ 包的语句一律算（列举过 DBMS_SQL、DBMS_XMLGEN 这类，漏了旧名 DBMS_XMLSAVE）。
    /// DBLINK 要连带它的 dblink_exec 等变体，所以写成 DBLINK(?:_\w+)?。
    /// 名单穷举不完，只列已知的：PostgreSQL 的 pg_execute_server_program、pg_cron 的 cron.schedule（把 SQL 留到以后执行，点号两侧可隔空白）、
    /// SQL/XML 映射函数 query_to_xml 一族（执行参数里的查询文本，是自带的函数、不需要扩展）、pg_background 的 launch / exec，
    /// MySQL 的 sys_exec / sys_eval（lib_mysqludf_sys）。用户自定义的函数、包里的动态 SQL 管不到，是已知限制。
    /// </summary>
    private static readonly Regex PassthroughPattern = new(
        @"(?<![\w@$#])(?:OPENQUERY|OPENROWSET|OPENDATASOURCE|EXEC_DDL_STATEMENT|DBLINK(?:_\w+)?|DBMS_\w+|PREPARE|PG_EXECUTE_SERVER_PROGRAM|CRON""?\s*\.\s*""?SCHEDULE(?:_IN_DATABASE)?|QUERY_TO_XML(?:SCHEMA|_AND_XMLSCHEMA)?|PG_BACKGROUND_(?:LAUNCH|EXEC)|SYS_EXEC|SYS_EVAL)(?![\w@$#])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>PostgreSQL 的函数 / 过程定义：函数体是字符串字面量，会被整段抹掉，而调用它时才执行——必须让函数体参与黑名单检查。</summary>
    private static readonly Regex PgRoutineBodyPattern = new(
        @"\bCREATE\s+(?:OR\s+REPLACE\s+)?(?:FUNCTION|PROCEDURE)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>PostgreSQL 的 DO 语句（匿名块）：只在语句开头算，ON CONFLICT DO NOTHING 不算。</summary>
    private static readonly Regex DoStatementPattern = new(
        @"(?:\A|;)\s*DO(?![\w@$#])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>Oracle、MySQL 的过程调用关键字（SQL Server、PostgreSQL 各有自己的模式，见 ProcCallPattern）。
    /// 按标识符边界匹配，@execute、is_execute 这类不算。任何一处出现都触发「转交执行」。</summary>
    private static readonly Regex DefaultProcCallPattern = new(
        @"(?<![\w@$#])(?:EXECUTE|EXEC|CALL)(?![\w@$#])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static Regex ProcCallPattern(DatabaseType type) => type switch
    {
        DatabaseType.SqlServer => SqlServerProcCallPattern,
        DatabaseType.PostgreSql => PostgreSqlProcCallPattern,
        _ => DefaultProcCallPattern,   // Oracle、MySQL：EXECUTE / EXEC / CALL
    };

    /// <summary>扫描不完整、改用原文检查时附在拒绝消息末尾的说明。</summary>
    private const string RawScanNote = "（SQL 里有扫描器拿不准的写法：未闭合的字符串或注释、字符串里带反斜杠、注释的结束位置不确定等，已按原文整段检查，注释和字符串里的字样同样会被拦）";

    /// <summary>去注释 + 空白归一 + 转大写。FuzzyMatchGuard 用这一份；SqlGuard 自己改用 SqlTextMasker（见 Validate）。</summary>
    internal static string Normalize(string sql) => Squash(CommentPattern.Replace(sql, " "));

    /// <summary>空白归一 + 转大写，不删注释。守卫选定的检查文本在扫描之后都要过这一步。</summary>
    internal static string Squash(string text) => WhitespacePattern.Replace(text, " ").Trim().ToUpperInvariant();

    /// <summary>
    /// MySQL 的带版本号的可执行注释（/*! 后面至少 5 位数字）有两种读法：版本号不大于服务器版本时内容是代码；更大时整段被丢弃。
    /// 守卫读不到服务器版本，所以除了按「内容是代码」检查，还要看丢弃之后的文本（discarded：把这种注释删掉之后的文本）。
    /// 返回值是丢弃之后含义会变、要直接拒绝的写法：
    ///   BeforeFirstToken——第一个非空白字符之前有这种注释：首条语句换成了注释后面的语句；
    ///   Nested——注释内容里还有一段注释：服务器丢弃时的配对规则与这里按原文找第一个 */ 不一致；
    ///   JoinsTokens——注释前后都紧贴标识符字符（如 DR/*!99999 x */OP）：丢弃后前后拼成一个关键字。
    /// 只看原文、不区分标记是不是真的注释标记：写在普通注释里的同样写法也会判真，属于少见的误拒（拒绝消息里已提示去掉）。
    /// </summary>
    private enum VersionedCommentRisk { None, BeforeFirstToken, Nested, JoinsTokens }

    private static VersionedCommentRisk FindVersionedCommentRisk(string sql, SqlMaskResult scan, bool rawScan, out string? discarded)
    {
        discarded = null;
        string leading = rawScan ? sql : scan.Masked;
        int first = 0;
        while (first < leading.Length && char.IsWhiteSpace(leading[first])) first++;

        StringBuilder? kept = null;   // 删掉注释之后的文本
        int copied = 0;               // 原文里已经写进 kept 的位置
        // 删掉一段之后，下一个标记从已删到的位置起找：紧挨着上一段收尾开始的标记（*/*! 这种重叠写法）已随上一段删掉
        for (int at = sql.IndexOf("/*!", StringComparison.Ordinal); at >= 0; at = sql.IndexOf("/*!", Math.Max(at + 3, copied), StringComparison.Ordinal))
        {
            int digits = at + 3;
            while (digits < sql.Length && char.IsDigit(sql[digits])) digits++;
            if (digits - (at + 3) < 5)
            {
                continue;   // 不带版本号（或不足 5 位）的可执行注释只有一种读法：内容一定是代码
            }

            if (at < first)
            {
                return VersionedCommentRisk.BeforeFirstToken;
            }

            int close = sql.IndexOf("*/", digits, StringComparison.Ordinal);
            if (close < 0)
            {
                break;   // 没有闭合：扫描器已判不完整，走原文检查
            }

            if (at > 0 && IsIdentChar(sql[at - 1]) && close + 2 < sql.Length && IsIdentChar(sql[close + 2]))
            {
                return VersionedCommentRisk.JoinsTokens;
            }

            if (sql.IndexOf("/*", digits, close - digits, StringComparison.Ordinal) >= 0)
            {
                return VersionedCommentRisk.Nested;
            }

            if (!rawScan && !HasVisibleContent(scan.Stripped, digits, close))
            {
                continue;   // 写在字符串、行注释、普通注释里，或内容只有空白与注释：丢弃它不改变有哪些记号
            }

            // 删掉整段注释，原位留一个空格，免得两边的记号粘连（会粘成关键字的情形上面已经拒绝）
            kept ??= new StringBuilder(sql.Length);
            kept.Append(sql, copied, at - copied).Append(' ');
            copied = close + 2;
        }

        if (kept != null && copied > 0)
        {
            kept.Append(sql, copied, sql.Length - copied);
            discarded = kept.ToString();
        }

        return VersionedCommentRisk.None;
    }

    /// <summary>原文 [from, to) 这一段在只去注释文本里有没有可见字符（字符串、带引号的标识符都算）。</summary>
    private static bool HasVisibleContent(string stripped, int from, int to)
    {
        for (int i = from; i < to; i++)
        {
            if (!char.IsWhiteSpace(stripped[i]))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>MySQL 未加引号的标识符能用的字符：字母、数字、下划线、美元符。</summary>
    private static bool IsIdentChar(char c) => char.IsLetterOrDigit(c) || c == '_' || c == '$';

    public SqlGuardResult Validate(string sql, ResolvedDatabase database)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            return SqlGuardResult.Deny("SQL 语句为空", "SQL_PARSE_ERROR");
        }

        return ValidateCore(sql, database, checkDiscardedReading: true);
    }

    /// <summary>
    /// 校验的主体。checkDiscardedReading 为 true 时，MySQL 语句里若有带版本号的可执行注释，
    /// 还要按「整段被丢弃」的读法把注释删掉之后再过一遍（见方法里的说明）。
    /// </summary>
    private SqlGuardResult ValidateCore(string sql, ResolvedDatabase database, bool checkDiscardedReading)
    {
        // 1. 扫描并选定检查文本
        //    首关键字、DBCC、CTE 判定看掩码文本（注释、字符串字面量、带引号标识符都已抹掉）；
        //    黑名单看代码文本（注释、字面量抹掉，带引号的标识符保留）。
        //    扫描不完整（未闭合的引号或注释、字符串里带反斜杠等）时，首关键字和黑名单都改用原始 SQL：扫描器对这段 SQL 的切分不可信，
        //    而原文里的黑名单字样一个都不会少——注意不能退回 Normalize 的输出，那份文本正是先删注释、不认字面量的。
        //    原文里注释原样留着，被注释隔开的多词关键字（DROP/* c */TABLE）在它上面对不上：黑名单段、过程调用段各有一处按「注释当空白」在原文上补查。
        SqlMaskResult scan = SqlTextMasker.Mask(sql, database.Type);
        bool rawScan = !scan.Complete;
        string normalized = Squash(rawScan ? sql : scan.Masked);
        string code = Squash(rawScan ? sql : scan.Code);

        if (normalized.Length == 0)
        {
            return SqlGuardResult.Deny("SQL 语句去注释后为空", "SQL_PARSE_ERROR");
        }

        // MySQL 的带版本号的可执行注释有两种读法（版本号不大于服务器版本时内容是代码，更大时整段被丢弃），守卫读不到服务器版本。
        // 丢弃之后首条语句会变、注释会拼出关键字、内容里还有注释的写法直接拒绝；
        // 其余的把注释删掉之后的文本再按同样的规则整段过一遍，两遍都通过才放行。
        // 注意「内容当代码扫只会更严」并不成立：丢弃内容会让被隔开的两个词变得相邻（多词关键字），对首关键字白名单也不成立。
        if (checkDiscardedReading && database.Type == DatabaseType.MySql)
        {
            VersionedCommentRisk risk = FindVersionedCommentRisk(sql, scan, rawScan, out string? discarded);
            switch (risk)
            {
                case VersionedCommentRisk.BeforeFirstToken:
                    return SqlGuardResult.Deny(
                        "不允许的语句类型: 以带版本号的可执行注释开头（/*!50000 … */ 这类写法；服务器版本较低时整段是注释，注释后面的语句才是第一条）。去掉这段注释再试",
                        "SQL_BLOCKED");
                case VersionedCommentRisk.Nested:
                    return SqlGuardResult.Deny(
                        "不允许的写法: 带版本号的可执行注释里还有一段注释（/* … */）。服务器版本较低时整段被丢弃，它和哪一段配对、到哪里结束，与这里按原文找的不一致。去掉里面那段注释，或都改成普通注释",
                        "SQL_BLOCKED");
                case VersionedCommentRisk.JoinsTokens:
                    return SqlGuardResult.Deny(
                        "不允许的写法: 带版本号的可执行注释紧贴着前后的字符（如 DR/*!99999 x */OP）。服务器版本较低时整段注释被丢弃，前后会拼成一个关键字。去掉这段注释，或改成普通注释（/* … */）",
                        "SQL_BLOCKED");
            }

            if (!string.IsNullOrWhiteSpace(discarded))
            {
                SqlGuardResult other = ValidateCore(discarded, database, checkDiscardedReading: false);
                if (!other.Allowed)
                {
                    // 第二遍的文本自己也扫描不完整时，原因里已经带了「按原文整段检查」的说明，不再叠加
                    string reason = other.Reason.Contains(RawScanNote) ? other.Reason : other.Reason + "（MySQL 的带版本号的可执行注释在服务器版本较低时会被整段丢弃；这是按丢弃之后的文本检查的结果）";
                    return SqlGuardResult.Deny(reason, other.ErrorCode);
                }
            }
        }

        // 2. 白名单：提取首句首关键字
        //    多语句按分号切分，只取第一句判断首关键字
        string firstStatement = normalized.Split(';')[0].Trim();
        string firstKeyword = firstStatement.Split(' ', 2)[0];

        // 双白名单：AllowWrite=true 时允许只读白名单 ∪ 写动词首关键字；
        // AllowWrite=false（含生产兜底）只放行只读白名单，行为同今天。
        // 写环境额外排斥 EXEC/EXECUTE/CALL/PREPARE：这些是动态 SQL 入口，
        // 即使在只读白名单也拒绝，避免绕过黑名单（如 sp_executesql）。
        WhitelistByType.TryGetValue(database.Type, out var whitelist);
        bool allowWrite = database.AllowWrite;
        bool inReadOnlyWhitelist = whitelist is not null && whitelist.Contains(firstKeyword);
        bool isWriteVerb = WriteVerbKeywords.Contains(firstKeyword);
        bool isDynamicSql = DynamicSqlKeywords.Contains(firstKeyword);
        bool whitelistPass = allowWrite
            ? ((inReadOnlyWhitelist || isWriteVerb) && !isDynamicSql)
            : inReadOnlyWhitelist;

        if (!whitelistPass)
        {
            // 扫描不完整时首关键字取自原文，可能是注释的起始符之类：原因末尾说明已按原文整段检查（与黑名单、过程调用的拒绝原因一致）
            return SqlGuardResult.Deny(
                $"不允许的语句类型: {Shorten(firstKeyword)}（数据库类型 {database.Type} " +
                $"{(allowWrite ? "允许只读与写操作（动态 SQL 入口拒）" : "仅允许只读查询")}）{(rawScan ? RawScanNote : "")}",
                "SQL_BLOCKED");
        }

        // 2.5 DBCC 子命令二次校验：仅放行只读诊断白名单子命令，禁带修复选项。
        //      通过也不在这里返回——同一条批里后面的语句还要过黑名单。
        if (firstKeyword.Equals("DBCC", StringComparison.OrdinalIgnoreCase))
        {
            SqlGuardResult dbcc = ValidateDbcc(firstStatement, normalized);
            if (!dbcc.Allowed)
            {
                return dbcc;
            }
        }

        // 2.6 批的首条语句可以省略 EXEC、直接写过程名（sp_help 't'）。首关键字是只读诊断过程时，
        //     这条路径没有 EXEC 关键字、走不到下面的过程调用校验，所以在这里按同样的规则补上：
        //     过程组写法（sp_help;2 执行的是同名过程的另一个成员）、切换执行身份与转到链接服务器的子句。
        //     扫描不完整时主文本是原文，关键字可能只是字面量、注释里的字样：过程调用的拒绝原因末尾说明已按原文整段检查（与黑名单一致）
        string procCallNote = rawScan ? RawScanNote : "";
        string? rawText = null;   // 转成大写的原文：空白没归一，行注释到哪里结束还在。扫描不完整时在原文上补查用（2.9 段与黑名单段）
        bool bareProc = !allowWrite && database.Type == DatabaseType.SqlServer && SqlServerReadOnlyProcSet.Contains(firstKeyword);
        if (bareProc)
        {
            SqlGuardResult? rejected = ValidateBareProcCall(normalized, firstStatement, firstKeyword);
            if (rejected is not null)
            {
                return SqlGuardResult.Deny(rejected.Reason + procCallNote, "SQL_BLOCKED");
            }
        }

        // 2.8 只读环境的过程调用：主文本里每一处 EXEC / EXECUTE / CALL 都要过校验（不限于首句）。
        //     主文本里字面量已抹掉，参数里的字样既不会被当成本次调用的目标，也不会被当成第二条语句。
        Regex procCallPattern = ProcCallPattern(database.Type);
        // 只匹配这一次：是否出现、SQL Server 的逐处校验、后面黑名单段的「转交执行」判断都用这一份结果
        MatchCollection procCalls = procCallPattern.Matches(normalized);
        bool procCallValidated = false;
        if (procCalls.Count > 0 && !allowWrite)
        {
            if (database.Type != DatabaseType.SqlServer)
            {
                Match first = procCalls[0];
                string target = ReadToken(normalized, first.Index + first.Length);
                return SqlGuardResult.Deny(
                    (target.Length == 0
                        ? "只读环境不允许出现过程调用关键字（关键字后面没有过程名）"
                        : $"只读环境不允许执行过程: {target}")
                    + $"。{database.Type} 只读环境不开放过程调用，请改用查询语句{procCallNote}",
                    "SQL_BLOCKED");
            }

            // 每一处调用所在语句的结尾、以及这句话里目标之后的子句校验结论，同一句里的多处调用共用一份：
            // 调用是按下标从小到大来的；每一处各自向后扫到分号、各做一次匹配的话，一句话里有很多处调用时会是平方级
            int statementEnd = -1;          // -1 表示还没算过
            SqlGuardResult? statementClauses = null;
            foreach (Match call in procCalls)
            {
                SqlGuardResult? rejected = ValidateSqlServerProcCall(normalized, call.Index + call.Length, database.Type, reading: null,
                    ref statementEnd, ref statementClauses);
                if (rejected is not null)
                {
                    return SqlGuardResult.Deny(rejected.Reason + procCallNote, rejected.ErrorCode);
                }
            }
            procCallValidated = true;
        }

        // 2.9 扫描不完整时（只读环境、SQL Server）再对转成大写的原文查一遍上面两项。上面两处看的是空白归一后的原文，注释原样留着，
        //     过程名与 ;2 之间隔着注释时（EXEC sp_help -- c\r;2）对不上过程组。原文里空白没归一，行注释到哪里结束还在，
        //     过程名后面可以连注释一起跳过去（SkipGap）；注释到哪里为止有几种读法就查几遍（SqlTextMasker.Readings）。
        //     只会更严：目标名、子句的检查与上面相同，多出来的只有隔着注释的过程组写法
        if (rawScan && !allowWrite && database.Type == DatabaseType.SqlServer)
        {
            rawText ??= sql.ToUpperInvariant();
            MatchCollection rawCalls = procCallPattern.Matches(rawText);
            foreach (CommentReading reading in SqlTextMasker.Readings(database.Type))
            {
                int rawStatementEnd = -1;
                SqlGuardResult? rawClauses = null;
                SqlGuardResult? rejected = bareProc
                    ? ValidateSqlServerProcCall(rawText, 0, database.Type, reading, ref rawStatementEnd, ref rawClauses)
                    : null;
                for (int c = 0; rejected is null && c < rawCalls.Count; c++)
                {
                    rejected = ValidateSqlServerProcCall(rawText, rawCalls[c].Index + rawCalls[c].Length, database.Type, reading,
                        ref rawStatementEnd, ref rawClauses);
                }
                if (rejected is not null)
                {
                    return SqlGuardResult.Deny(rejected.Reason + procCallNote, rejected.ErrorCode);
                }
            }
        }

        // 3. 黑名单：对整段 SQL 检查阻止关键字（含多语句，拦截注入），一次报出全部命中。
        //    主文本是代码文本：按名字匹配的阻止关键字和「转交执行」的构造可能写成带引号的标识符
        //    （"DBMS_XMLGEN"、[xp_cmdshell]），在掩码文本里是空白。
        //    出现「转交执行」的构造时，再加一份仅去注释文本：字面量可能就是要执行的代码。
        //    每个关键字用词边界匹配，避免误伤包含该词的标识符。
        //    扫描不完整时主文本是原文，注释原样留着：服务器把注释当空白，被注释隔开的多词关键字（DROP/* c */TABLE）、
        //    注释里的分号隔开的 SELECT … INTO 在原文上对不上。原文上没命中的多词关键字和 SELECT INTO 再按「注释当空白」找一遍（RawLookup）。
        List<string> texts = new() { code };
        if (!rawScan && (PassthroughPattern.IsMatch(code) || DoStatementPattern.IsMatch(normalized)
                          || (database.Type == DatabaseType.PostgreSql && PgRoutineBodyPattern.IsMatch(normalized))
                          || (procCalls.Count > 0 && !procCallValidated)))
        {
            texts.Add(Squash(scan.Stripped));
        }

        // 扫描不完整时的补查（见 RawLookup）：原文上没命中的多词关键字、SELECT INTO 再按「注释当空白」找一遍
        RawLookup? rawLookup = rawScan ? new RawLookup(sql.ToUpperInvariant(), database.Type) : null;

        // 排序规则：先按命中的是哪份文本（代码文本 = 代码里的命中，排在前面；仅去注释文本 = 字面量里的命中，排在后面），
        // 再按在该文本里的位置，最后按关键字名。两份文本长度不同、下标不在同一个坐标系，不能直接比位置。
        List<(int TextIndex, int Position, string Keyword)> hits = new();
        foreach (string keyword in database.DisabledKeywords)
        {
            if (string.IsNullOrWhiteSpace(keyword))
            {
                continue;
            }

            int hitText = -1;
            int hitAt = -1;
            for (int t = 0; t < texts.Count && hitText < 0; t++)
            {
                hitAt = FindKeyword(keyword, texts[t], blanked: null);
                if (hitAt >= 0)
                {
                    hitText = t;   // 以先命中的那份文本为准
                }
            }

            // 原文路径上的补查，算在代码文本那份里（那条路径上它就是原文）；位置已换算到这份文本里（RawLookup.Find），排序时与别的命中可比
            if (hitText < 0 && rawScan)
            {
                hitAt = rawLookup!.Find(keyword);
                if (hitAt >= 0)
                {
                    hitText = 0;
                }
            }

            if (hitText >= 0)
            {
                hits.Add((hitText, hitAt, keyword));
            }
        }

        if (hits.Count > 0)
        {
            hits.Sort((a, b) => a.TextIndex != b.TextIndex ? a.TextIndex.CompareTo(b.TextIndex)
                : a.Position != b.Position ? a.Position.CompareTo(b.Position)
                : string.CompareOrdinal(a.Keyword, b.Keyword));
            string names = string.Join("、", hits.Select(h => h.Keyword).Distinct(StringComparer.OrdinalIgnoreCase));
            return SqlGuardResult.Deny($"SQL 包含被阻止的关键字: {names}{(rawScan ? RawScanNote : "")}", "SQL_BLOCKED");
        }
        // 4. CTE 写二次判定：WITH 开头时扫整段是否含写动词（如 WITH cte AS (...) INSERT ...）。
        //    写动词首关键字（INSERT/UPDATE/...）直接标 Write；
        //    WITH 包裹的写语句需要二次扫描，因为首关键字是 WITH 而非写动词。
        StatementKind kind = StatementKind.Read;
        if (allowWrite)
        {
            if (isWriteVerb)
            {
                kind = StatementKind.Write;
            }
            else if (firstKeyword.Equals("WITH", StringComparison.OrdinalIgnoreCase))
            {
                foreach (string verb in WriteVerbKeywords)
                {
                    if (Regex.IsMatch(normalized, $@"\b{verb}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                    {
                        kind = StatementKind.Write;
                        break;
                    }
                }
            }
        }
        return SqlGuardResult.Allow(kind);
    }

    /// <summary>
    /// DBCC 子命令二次校验：仅放行只读诊断白名单子命令，且禁带修复选项。
    /// </summary>
    private static SqlGuardResult ValidateDbcc(string firstStatement, string normalized)
    {
        var tokens = firstStatement.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length < 2)
        {
            return SqlGuardResult.Deny("DBCC 缺少子命令", "SQL_BLOCKED");
        }

        // 子命令可能紧贴括号，如 SQLPERF(logspace)
        string sub = tokens[1];
        int paren = sub.IndexOf('(');
        if (paren >= 0) sub = sub[..paren];

        if (!SqlServerDbccReadOnlySubcommands.Contains(sub))
        {
            // 子命令写成带引号的标识符（如 DBCC [SHRINKDATABASE](…)）时，掩码文本里这一段是空白：消息里说明原因，不留一个空名字
            string message = sub.Length > 0
                        ? $"不允许的 DBCC 子命令: {Shorten(sub)}（仅允许只读诊断子命令）"
                : "不允许的 DBCC 子命令: 缺失，或写成了带引号的标识符 / 方括号名（仅允许只读诊断子命令）";
            return SqlGuardResult.Deny(message, "SQL_BLOCKED");
        }

        // 修复选项检测：CHECKDB/CHECKTABLE/CHECKALLOC 带 REPAIR_* 时写数据
        foreach (string mod in DbccRepairModifiers)
        {
            string pattern = @$"\b{Regex.Escape(mod)}\b";
            if (Regex.IsMatch(normalized, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            {
                return SqlGuardResult.Deny(
                    $"DBCC 修复选项不允许: {mod}",
                    "SQL_BLOCKED");
            }
        }

        return SqlGuardResult.Allow();
    }

    /// <summary>
    /// 校验只读环境（SQL Server）里的一处过程调用。start 是主文本里 EXEC / EXECUTE 之后的下标。
    /// 返回 null 表示通过。
    /// 调用方按下标从小到大逐处调用；statementEnd 与 statementClauses 是同一句里多处调用共用的缓存，
    /// 进到新的一句才重算（每一处各自向后扫到分号、各做一次匹配的话，一句话里有很多处调用时会是平方级）。
    /// reading 为 null 时 text 是空白已归一、注释已抹掉的文本，过程名前后只跳空格；
    /// 不为 null 时 text 是转成大写的原文，过程名与 ;2 之间连注释一起跳（见 SkipGap）。
    /// </summary>
    private static SqlGuardResult? ValidateSqlServerProcCall(
        string text, int start, DatabaseType type, CommentReading? reading, ref int statementEnd, ref SqlGuardResult? statementClauses)
    {
        int i = SkipGap(text, start, type, reading);
        int nameEnd = i;
        while (nameEnd < text.Length && !char.IsWhiteSpace(text[nameEnd]) && text[nameEnd] != ';' && text[nameEnd] != '(') nameEnd++;
        string target = text[i..nameEnd];

        // 只认不带引号、不带变量的 1 ~ 3 段标识符；中间的段可以是空的（master..xp_readerrorlog），最后一段不能
        string[] parts = target.Split('.');
        bool shapeOk = parts[^1].Length > 0 && parts.All(p => p.Length == 0 || p.All(IsProcNameChar));
        if (!shapeOk || target.Equals("AS", StringComparison.OrdinalIgnoreCase))
        {
            return SqlGuardResult.Deny($"只读环境不允许执行动态 SQL 或变量（EXEC 后须直接跟过程名）。{SqlServerProcListPrefix}{SqlServerReadOnlyProcList}", "SQL_BLOCKED");
        }

        if (parts.Length >= 4 || !SqlServerReadOnlyProcSet.Contains(parts[^1]))
        {
            return SqlGuardResult.Deny($"只读环境不允许执行: {Shorten(target)}。{SqlServerProcListPrefix}{SqlServerReadOnlyProcList}", "SQL_BLOCKED");
        }

        string? groupSuffix = FindProcedureGroupSuffix(text, nameEnd, type, reading);
        if (groupSuffix is not null)
        {
            return DenyProcedureGroup(target, groupSuffix);
        }

        // 本条语句里目标之后的部分：不许切换执行身份，不许转到链接服务器上执行。
        // statementEnd 落在本处目标之前，说明进到了新的一句：重新找这一句的结尾、重新匹配一次。
        // 结论非空时当次就返回了，不会带到后面的调用，所以缓存它是安全的
        if (statementEnd < nameEnd)
        {
            statementEnd = text.IndexOf(';', nameEnd);
            if (statementEnd < 0) statementEnd = text.Length;
            statementClauses = RejectProcCallClauses(target, text[nameEnd..statementEnd]);
        }
        return statementClauses;
    }

    /// <summary>
    /// 批的首条语句省略 EXEC、直接写过程名时（sp_help 't'）的校验：过程组写法、切换执行身份、转到链接服务器的子句。
    /// firstStatement、firstKeyword 取自同一份主文本。返回 null 表示通过。
    /// </summary>
    private static SqlGuardResult? ValidateBareProcCall(string text, string firstStatement, string firstKeyword)
    {
        string? groupSuffix = FindProcedureGroupSuffix(text, firstKeyword.Length, DatabaseType.SqlServer, reading: null);
        return groupSuffix is null
            ? RejectProcCallClauses(firstKeyword, firstStatement[firstKeyword.Length..])
            : DenyProcedureGroup(firstKeyword, groupSuffix);
    }

    /// <summary>拒绝消息里显示的名字最多这么长，超出的部分换成省略号（SQL 没有长度上限，过程名、过程组号都可以写得很长）。</summary>
    private const int MaxShownNameLength = 60;

    private static string Shorten(string name)
    {
        if (name.Length <= MaxShownNameLength)
        {
            return name;
        }

        int cut = MaxShownNameLength - 1;
        if (char.IsHighSurrogate(name[cut - 1]))
        {
            cut--;   // 不把代理对切成两半
        }

        return name[..cut] + "…";
    }

    /// <summary>
    /// 过程组写法（EXEC proc;2）：;2 是模块名的一部分，指同名过程的另一个成员，不是语句分隔符。
    /// at 是目标名在 text 里的结束下标。目标名与 ; 之间、; 与数字之间只隔空白或注释就算（注释在服务器眼里就是空白）；
    /// ; 与数字之间有没有空白都算——下一条语句以数字开头本身就是语法错误，所以不会误拒合法的写法。
    /// 返回 ;number 这一段文字（如 ";2"），不是过程组时返回 null。reading 见 SkipGap。
    /// </summary>
    private static string? FindProcedureGroupSuffix(string text, int at, DatabaseType type, CommentReading? reading)
    {
        int group = SkipGap(text, at, type, reading);
        if (group >= text.Length || text[group] != ';')
        {
            return null;
        }

        int digits = SkipGap(text, group + 1, type, reading);
        if (digits >= text.Length || !char.IsAsciiDigit(text[digits]))
        {
            return null;
        }

        int digitsEnd = digits;
        while (digitsEnd < text.Length && char.IsAsciiDigit(text[digitsEnd])) digitsEnd++;
        return ";" + text[digits..digitsEnd];
    }

    private static SqlGuardResult DenyProcedureGroup(string target, string groupSuffix) => SqlGuardResult.Deny(
        $"只读环境不允许执行过程组的成员: {Shorten(target + groupSuffix)}（;number 指同名过程的另一个成员，不在只读诊断过程里）。{SqlServerProcListPrefix}{SqlServerReadOnlyProcList}",
        "SQL_BLOCKED");

    /// <summary>过程调用里目标之后的部分（rest）不许出现的子句：切换执行身份、转到链接服务器。返回 null 表示没有。</summary>
    private static SqlGuardResult? RejectProcCallClauses(string target, string rest)
    {
        if (ExecuteAsPattern.IsMatch(rest))
        {
            return SqlGuardResult.Deny($"只读环境不允许在过程调用里切换执行身份: {Shorten(target)}。{SqlServerProcListPrefix}{SqlServerReadOnlyProcList}", "SQL_BLOCKED");
        }

        if (AtLinkedServerPattern.IsMatch(rest))
        {
            return SqlGuardResult.Deny($"只读环境不允许在链接服务器上执行过程调用: {Shorten(target)}。{SqlServerProcListPrefix}{SqlServerReadOnlyProcList}", "SQL_BLOCKED");
        }

        return null;
    }

    private static bool IsProcNameChar(char c) => char.IsLetterOrDigit(c) || c == '_' || c == '$' || c == '#';

    /// <summary>从 start 起跳过空白，读到第一个空格、分号、左括号或引号为止的一段文字（最多 60 个字符），用于拒绝消息里显示目标名。</summary>
    private static string ReadToken(string text, int start)
    {
        while (start < text.Length && text[start] == ' ') start++;   // start 指向关键字后面：先跳过那个空格
        int end = start;
        while (end < text.Length && text[end] != ' ' && text[end] != ';' && text[end] != '(' && text[end] != '\'' && end - start < 60) end++;
        return text[start..end];
    }


    // ===== SELECT INTO 的线性判定 =====

    /// <summary>
    /// 「SELECT … INTO」判定里隔断 SELECT 与 INTO 的写动词：它们后面的 INTO 是合法写法（如 INSERT INTO 已有表）。
    /// 与原来那个正则里的那一组相同，不随 WriteVerbKeywords 变。
    /// </summary>
    private static readonly string[] SelectIntoBarriers = { "INSERT", "UPDATE", "DELETE", "MERGE", "REPLACE", "CREATE", "ALTER", "DROP" };

    /// <summary>
    /// 「SELECT … INTO」的线性判定，与它取代的正则等价：有一处 SELECT，之后在同一句里（没有分号隔着）、中间没有出现别的写动词，
    /// 就遇到了 INTO。返回那处 SELECT 的位置，没有返回 -1。
    /// 原正则每遇到一个 SELECT 就向后扫到 INTO 或分号，子查询很多时是平方级（12,800 个 SELECT 要一分钟）。
    /// blanked 不为 null 时，是同一段文本把注释、字符串字面量、带引号的标识符换成空白之后的样子（SqlTextMasker.StripCommentsAndLiterals），
    /// 只给扫描不完整的原文路径用：原文里注释、字符串原样留着，里面的分号和写动词不是代码，不能隔断。
    /// SELECT 和 INTO 不看它在这份文本里是不是空白：那份文本是按某一种读法抹掉字符串的，读法不对时会把真代码一起抹掉，
    /// 真代码里的 SELECT、INTO 只能从原文里找。多报不少报。
    /// text 是转成大写的。
    /// </summary>
    internal static int ContainsSelectInto(string text, string? blanked)
    {
        int selectAt = -1;
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (!IsWordChar(c))
            {
                if (c == ';' && !IsBlanked(blanked, i))
                {
                    selectAt = -1;
                }

                i++;
                continue;
            }

            int end = i + 1;
            while (end < text.Length && IsWordChar(text[end])) end++;
            ReadOnlySpan<char> word = text.AsSpan(i, end - i);
            if (word.SequenceEqual("SELECT"))
            {
                selectAt = i;
            }
            else if (word.SequenceEqual("INTO"))
            {
                if (selectAt >= 0)
                {
                    return selectAt;
                }
            }
            else if (selectAt >= 0 && !IsBlanked(blanked, i) && IsSelectIntoBarrier(word))
            {
                selectAt = -1;
            }

            i = end;
        }

        return -1;
    }

    private static bool IsSelectIntoBarrier(ReadOnlySpan<char> word)
    {
        foreach (string barrier in SelectIntoBarriers)
        {
            if (word.SequenceEqual(barrier))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>blanked 不为 null、且 at 处在它里面是空白：原文的 at 处在注释或字符串里，不是代码。</summary>
    private static bool IsBlanked(string? blanked, int at) => blanked is not null && char.IsWhiteSpace(blanked[at]);

    /// <summary>正则 \b 眼里的单词字符（\w：字母、组合标记、十进制数字、连接标点，如下划线）。按 UTF-16 代码单元判断，与正则一致。</summary>
    private static bool IsWordChar(char c) => c < 0x80
        ? char.IsAsciiLetterOrDigit(c) || c == '_'
        : char.IsLetterOrDigit(c) || CharUnicodeInfo.GetUnicodeCategory(c) is UnicodeCategory.NonSpacingMark or UnicodeCategory.ConnectorPunctuation;

    // ===== 黑名单：在一份文本里找关键字；扫描不完整时再到原文上补查 =====

    /// <summary>
    /// 这个关键字在 text 里的位置（SELECT INTO 是那处 SELECT 的位置），没有出现返回 -1。
    /// SELECT INTO 走线性判定；其余关键字按 BuildKeywordPattern 的模式做词边界匹配。blanked 只给 SELECT INTO 用。
    /// </summary>
    private static int FindKeyword(string keyword, string text, string? blanked)
    {
        if (keyword.Trim().Equals("SELECT INTO", StringComparison.OrdinalIgnoreCase))
        {
            return ContainsSelectInto(text, blanked);
        }

        Match match = Regex.Match(text, BuildKeywordPattern(keyword), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return match.Success ? match.Index : -1;
    }

    /// <summary>
    /// 扫描不完整时在原文上补查用的东西（ValidateCore 的黑名单段）：转成大写的原文、注释的几种读法、读原文的几种读法，
    /// 以及按读法算好的辅助文本与辅助表——用到哪份才算哪份。
    /// 原文里注释原样留着，服务器却把注释当空白：被注释隔开的多词关键字（DROP/* c */TABLE）、注释里的分号隔开的 SELECT … INTO
    /// 在原文上对不上，所以原文上没命中的要到这儿再找一遍。
    /// </summary>
    private sealed class RawLookup
    {
        private readonly string _rawText;
        private readonly DatabaseType _type;
        private readonly bool _hasComments;
        private readonly CommentReading[] _commentReadings;
        private readonly LexicalReading[] _lexicalReadings;
        private readonly int[][] _skipTables;     // 与 _commentReadings 下标对应（SqlTextMasker.CommentSkipTable），用到哪份才算哪份
        private readonly string[] _blanked;       // 与 _lexicalReadings 下标对应（SqlTextMasker.StripCommentsAndLiterals），用到哪份才算哪份

        public RawLookup(string rawText, DatabaseType type)
        {
            _rawText = rawText;
            _type = type;
            _hasComments = HasCommentMarker(rawText, type);
            _commentReadings = SqlTextMasker.Readings(type);
            _lexicalReadings = SqlTextMasker.LexicalReadings(type);
            _skipTables = new int[_commentReadings.Length][];
            _blanked = new string[_lexicalReadings.Length];
        }

        /// <summary>
        /// 这个关键字在原文上按「注释当空白」有没有出现（原文上查过、没命中才来这儿）。
        /// 返回第一个词（SELECT INTO 是那处 SELECT）在空白归一后的文本里的位置——与黑名单在那份文本上的命中同一个坐标系，
        /// 调用方按位置排先后；没有返回 -1。
        /// 多词关键字：只有原文里有注释标记时才可能被注释隔开；每一部分都得是单纯的词——正则是按 \s+ 把各部分连起来的，
        /// 含别的字符的自定义关键字在原文路径上不补查，与改前一致。单字关键字不会被注释隔开，不在这儿。
        /// SELECT INTO：分号、写动词在不在代码里按读原文的读法逐种判断，注释里的、字符串里的都不算隔断。
        /// </summary>
        public int Find(string keyword)
        {
            string trimmed = keyword.Trim();
            if (trimmed.Equals("SELECT INTO", StringComparison.OrdinalIgnoreCase))
            {
                for (int r = 0; r < _lexicalReadings.Length; r++)
                {
                    _blanked[r] ??= SqlTextMasker.StripCommentsAndLiterals(_rawText, _type, _lexicalReadings[r]);
                    int at = ContainsSelectInto(_rawText, _blanked[r]);
                    if (at >= 0)
                    {
                        return PositionAfterSquash(_rawText, at);
                    }
                }

                return -1;
            }

            string[] words = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (!_hasComments || words.Length < 2 || Array.Exists(words, word => !IsPlainWord(word)))
            {
                return -1;
            }

            for (int w = 0; w < words.Length; w++)
            {
                words[w] = words[w].ToUpperInvariant();
            }

            for (int r = 0; r < _commentReadings.Length; r++)
            {
                _skipTables[r] ??= SqlTextMasker.CommentSkipTable(_rawText, _type, _commentReadings[r]);
                int at = ContainsPhrase(_rawText, words, _skipTables[r]!);
                if (at >= 0)
                {
                    return PositionAfterSquash(_rawText, at);
                }
            }

            return -1;
        }
    }

    /// <summary>
    /// 原文里 at 处（非空白字符）对应到 Squash(原文) 里的下标：开头的空白去掉，中间每串空白算一个空格。
    /// 原文上的补查（RawLookup.Find）找到的位置用它换算，才能与归一后文本上的命中比先后；只对命中的关键字各算一次，与到 at 的距离成正比。
    /// </summary>
    private static int PositionAfterSquash(string rawText, int at)
    {
        int squashed = 0;
        bool seenChar = false;
        bool inSpace = false;
        for (int i = 0; i < at; i++)
        {
            if (char.IsWhiteSpace(rawText[i]))
            {
                if (seenChar && !inSpace)
                {
                    squashed++;   // 一串空白算一个空格
                }

                inSpace = true;
            }
            else
            {
                squashed++;
                seenChar = true;
                inSpace = false;
            }
        }

        return squashed;
    }

    /// <summary>原文里有没有注释标记（含 MySQL 的 # 注释与不成对的 */）。没有的话多词关键字被注释隔不开，不用补查。</summary>
    private static bool HasCommentMarker(string rawText, DatabaseType type) =>
        rawText.Contains("--", StringComparison.Ordinal) || rawText.Contains("/*", StringComparison.Ordinal)
        || (type == DatabaseType.MySql && (rawText.Contains('#') || rawText.Contains("*/", StringComparison.Ordinal)));

    private static bool IsPlainWord(string word) => word.Length > 0 && word.All(IsWordChar);

    /// <summary>
    /// 多词关键字的各词在原文里是不是「相邻」：相邻两词之间只隔着空白或注释（服务器把注释当空白）。
    /// 只给扫描不完整的原文路径用：那时黑名单看的是原文，注释原样留着，DROP/* c */TABLE 对不上 DROP\s+TABLE。
    /// 第一个词的每一次出现都看：从它后面就地往后跳过空白和注释（skip 是 SqlTextMasker.CommentSkipTable 算好的「停在哪儿」），
    /// 看下一个词在不在那儿。不先把注释抹掉再找：那种做法不认字符串，字符串里的注释符后面同一行的真代码会被当成注释抹掉
    /// （SELECT 'a--b'; DROP/* c */TABLE）。也不能看完一处出现就从它后面停下的位置接着找：那一处要是在字符串里，
    /// 它后面的 -- 只是字符串里的字样，同一行后面真正的关键字会被跳过（SELECT 'x DROP -- y' , 1; DROP/* c */TABLE）。
    /// 从一个词的后面就地往后跳是准的：那个词要是代码，它后面就不在字符串里；它要是字符串或注释里的字样，多报的只是「它加上紧跟在后面的那几个词」这一处短语，别处的命中不受影响。
    /// 注释到哪里为止有几种读法时每种各找一遍（SqlTextMasker.Readings，见 RawLookup.Find），任何一种读法下相邻就算。
    /// 返回第一个词的位置，没有返回 -1。text 是转成大写的原文，words 也都是大写。
    /// </summary>
    internal static int ContainsPhrase(string text, string[] words, int[] skip)
    {
        string first = words[0];
        int from = 0;
        while (from <= text.Length - first.Length)
        {
            int at = text.IndexOf(first, from, StringComparison.Ordinal);
            while (at >= 0 && !IsWordAt(text, at, first, needLeftBoundary: true))
            {
                at = text.IndexOf(first, at + 1, StringComparison.Ordinal);
            }

            if (at < 0)
            {
                return -1;
            }

            int next = skip[at + first.Length];
            int w = 1;
            while (w < words.Length && IsWordAt(text, next, words[w], needLeftBoundary: false))
            {
                w++;
                next = skip[next + words[w - 1].Length];
            }

            if (w == words.Length)
            {
                return at;
            }

            from = at + 1;
        }

        return -1;
    }

    /// <summary>text 的 at 处是不是单词 word（调用方保证都是大写）。后面必须是单词的结尾；前面紧挨着空白或注释时不用再看左边界。</summary>
    private static bool IsWordAt(string text, int at, string word, bool needLeftBoundary)
    {
        if (at < 0 || at + word.Length > text.Length || !text.AsSpan(at, word.Length).SequenceEqual(word))
        {
            return false;
        }

        if (needLeftBoundary && at > 0 && IsWordChar(text[at - 1]))
        {
            return false;
        }

        int after = at + word.Length;
        return after == text.Length || !IsWordChar(text[after]);
    }

    /// <summary>
    /// 从 at 起跳过空白，返回停下的位置。reading 为 null 时只跳空格（用在空白已归一、注释已抹掉的文本上）；
    /// 不为 null 时连注释一起跳，按那种读法读注释的结束位置（SqlTextMasker.CommentEnd），跳过注释之后再跳空白，直到停在别的字符上。
    /// </summary>
    private static int SkipGap(string text, int at, DatabaseType type, CommentReading? reading)
    {
        int i = at;
        while (i < text.Length)
        {
            if (reading is null)
            {
                if (text[i] != ' ')
                {
                    break;
                }

                i++;
                continue;
            }

            if (char.IsWhiteSpace(text[i]))
            {
                i++;
                continue;
            }

            int end = SqlTextMasker.CommentEnd(text, i, type, reading.Value);
            if (end < 0)
            {
                break;
            }

            i = end;
        }

        return i;
    }

    /// <summary>
    /// 构造关键字的词边界匹配模式。
    /// 默认按 \s+ 相邻连接多词关键字（BULK INSERT, ALTER DATABASE 等短语型）。
    /// SELECT INTO 不在这里：它要判的是「SELECT 之后、同一句里、中间没有出现别的写动词，就遇到了 INTO」，由 ContainsSelectInto 线性判定
    /// （SELECT 与 INTO 之间可能有列/星号："SELECT * INTO newt"；又不能误伤 "SELECT ... INSERT INTO"，INSERT INTO 已有表是合法写法）。
    /// REPLACE 特殊：后随 ( 为函数调用（SELECT REPLACE(col,'a','b')），仅拦语句形态。
    /// </summary>
    private static string BuildKeywordPattern(string keyword)
    {
        string trimmed = keyword.Trim();

        // 只读黑名单的 REPLACE 误伤 REPLACE(col,..) 函数调用（doc/20260901 P3，误伤 8 次）。
        // 仅拦截语句形态——REPLACE INTO t / REPLACE t VALUES(...)（MySQL 的 INTO 可省略，短语匹配会漏拦）；
        // 后随 ( （允许空白前缀 REPLACE (col)）判定为函数调用放行。
        if (trimmed.Equals("REPLACE", StringComparison.OrdinalIgnoreCase))
        {
            return @"\bREPLACE\b(?!\s*\()";
        }

        // 默认：相邻连接（仅空白），多词短语如 BULK INSERT / ALTER DATABASE / DROP TABLE
        string[] parts = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string joined = string.Join(@"\s+", parts.Select(Regex.Escape));
        return @$"\b{joined}\b";
    }
}
