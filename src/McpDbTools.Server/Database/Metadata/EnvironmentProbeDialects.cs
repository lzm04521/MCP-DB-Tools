using System.Globalization;
using McpDbTools.Server.Configuration;

namespace McpDbTools.Server.Database;

/// <summary>
/// 环境实际信息采集的探测语句与解析（设计文档 7.2–7.5 / 5.1）。
/// <para>语句全部是程序内常量：无参数、无 SET、无锁提示，只查数据字典、系统视图与会话信息，
/// 不访问业务表。解析只读取每个结果的首行，取不到的字段整体省略。</para>
/// </summary>
public static class EnvironmentProbeDialects
{
    /// <summary>四种库的语句组，SQL 为设计文档 7.2–7.5 的原样语句。</summary>
    public static IReadOnlyList<ProbeGroup> Groups(DatabaseType type) => type switch
    {
        DatabaseType.SqlServer => new[]
        {
            new ProbeGroup("core", true, new[] { SqlServerCoreSql }),
        },
        DatabaseType.MySql => new[]
        {
            new ProbeGroup("core", true, new[] { MySqlCoreSql }),
            new ProbeGroup("iso", false, new[] { MySqlIsoTransactionSql, MySqlIsoTxSql }),
            new ProbeGroup("grants", false, new[] { MySqlGrantsSql }),
        },
        DatabaseType.Oracle => new[]
        {
            new ProbeGroup("core", true, new[] { OracleCoreSql }),
            new ProbeGroup("role", false, new[] { OracleRoleSql }),
            new ProbeGroup("instance", false, new[] { OracleInstanceSql }),
            new ProbeGroup("grants", false, new[] { OracleGrantsSql }),
        },
        DatabaseType.PostgreSql => new[]
        {
            new ProbeGroup("core", true, new[] { PostgreSqlCoreSql }),
        },
        _ => throw new NotSupportedException($"不支持的数据库类型: {type}"),
    };

    /// <summary>
    /// 把采集成功的各组解析为字段；取不到的字段不出现。succeeded 的键是组名。
    /// 键按设计文档 5.1 的顺序插入：ver、iso、类型专属、ro、priv、cs、tz。
    /// </summary>
    public static IReadOnlyDictionary<string, string> Parse(
        DatabaseType type, IReadOnlyDictionary<string, QueryResult> succeeded)
    {
        var facts = new Dictionary<string, string>(StringComparer.Ordinal);
        switch (type)
        {
            case DatabaseType.SqlServer:
                ParseSqlServer(succeeded, facts);
                break;
            case DatabaseType.MySql:
                ParseMySql(succeeded, facts);
                break;
            case DatabaseType.Oracle:
                ParseOracle(succeeded, facts);
                break;
            case DatabaseType.PostgreSql:
                ParsePostgreSql(succeeded, facts);
                break;
            default:
                throw new NotSupportedException($"不支持的数据库类型: {type}");
        }
        return facts;
    }

    // ───────── 语句组（设计文档 7.2–7.5，逐字照抄） ─────────

    // SQL Server（7.2）：单组 core，必需
    private const string SqlServerCoreSql = """
        SELECT CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(50)) AS ver,
               d.is_read_committed_snapshot_on AS rcsi,
               d.snapshot_isolation_state_desc AS snap,
               d.is_read_only AS ro,
               d.collation_name AS coll,
               s.transaction_isolation_level AS iso,
               IS_MEMBER('db_owner') AS dbowner,
               IS_SRVROLEMEMBER('sysadmin') AS sysadmin,
               DATENAME(TZoffset, SYSDATETIMEOFFSET()) AS tz
        FROM sys.databases AS d
        CROSS JOIN sys.dm_exec_sessions AS s
        WHERE d.database_id = DB_ID() AND s.session_id = @@SPID
        """;

    // MySQL M1（7.3）：组 core，必需
    private const string MySqlCoreSql = """
        SELECT VERSION() AS ver,
               @@global.read_only AS ro,
               @@session.autocommit AS autocommit,
               @@session.sql_mode AS mode,
               @@lower_case_table_names AS lctn,
               @@collation_database AS coll,
               TIMEDIFF(NOW(), UTC_TIMESTAMP()) AS tz
        """;

    // MySQL M2（7.3）：组 iso，可选；两个变体依次尝试，第一个成功即止
    private const string MySqlIsoTransactionSql =
        "SELECT @@session.transaction_isolation AS iso";

    private const string MySqlIsoTxSql =
        "SELECT @@session.tx_isolation AS iso";

    // MySQL M3（7.3）：组 grants，可选
    private const string MySqlGrantsSql = """
        SELECT PRIVILEGE_TYPE AS priv
        FROM information_schema.USER_PRIVILEGES
        WHERE PRIVILEGE_TYPE IN ('SUPER', 'ALL PRIVILEGES')
          AND GRANTEE LIKE CONCAT('''', SUBSTRING_INDEX(CURRENT_USER(), '@', 1), '''@%')
        """;

    // Oracle O1（7.4）：组 core，必需
    private const string OracleCoreSql = """
        SELECT SYS_CONTEXT('USERENV', 'CURRENT_SCHEMA') AS current_schema,
               SYS_CONTEXT('USERENV', 'SESSION_USER') AS session_user,
               SYS_CONTEXT('USERENV', 'ISDBA') AS is_dba,
               (CAST(SYSTIMESTAMP AS DATE) - CAST(SYS_EXTRACT_UTC(SYSTIMESTAMP) AS DATE)) * 24 AS utc_offset_hours
        FROM DUAL
        """;

    // Oracle O2（7.4）：组 role，可选（12c 起才有，11g 报 ORA-02003）
    private const string OracleRoleSql = """
        SELECT SYS_CONTEXT('USERENV', 'DATABASE_ROLE') AS db_role
        FROM DUAL
        """;

    // Oracle O3（7.4）：组 instance，可选（需要数据字典权限）
    private const string OracleInstanceSql = """
        SELECT (SELECT version FROM V$INSTANCE) AS ver,
               (SELECT open_mode FROM V$DATABASE) AS open_mode
        FROM DUAL
        """;

    // Oracle O4（7.4）：组 grants，可选
    private const string OracleGrantsSql = """
        SELECT (SELECT value FROM NLS_DATABASE_PARAMETERS WHERE parameter = 'NLS_CHARACTERSET') AS charset,
               (SELECT COUNT(*) FROM SESSION_ROLES WHERE role = 'DBA') AS dba_role,
               (SELECT COUNT(*) FROM SESSION_PRIVS
                 WHERE privilege LIKE '% ANY %TABLE%'
                   AND privilege NOT LIKE 'SELECT%' AND privilege NOT LIKE 'READ%') AS any_table_privs
        FROM DUAL
        """;

    // PostgreSQL（7.5）：单组 core，必需
    private const string PostgreSqlCoreSql = """
        SELECT current_setting('server_version') AS ver,
               current_setting('transaction_isolation') AS iso,
               current_setting('transaction_read_only') AS session_ro,
               current_setting('default_transaction_read_only') AS default_ro,
               pg_is_in_recovery() AS in_recovery,
               current_setting('statement_timeout') AS stmt_timeout,
               current_setting('lock_timeout') AS lock_timeout,
               (SELECT rolsuper FROM pg_catalog.pg_roles WHERE rolname = current_user) AS superuser,
               EXTRACT(EPOCH FROM (now()::timestamp - (now() AT TIME ZONE 'UTC')))::int AS tz_seconds
        """;

    // ───────── 各方言解析 ─────────

    private static void ParseSqlServer(
        IReadOnlyDictionary<string, QueryResult> succeeded, Dictionary<string, string> facts)
    {
        if (Succeeded(succeeded, "core") is not QueryResult core)
        {
            return;
        }

        bool? sysadmin = Truth(core, "sysadmin");
        bool? dbowner = Truth(core, "dbowner");
        string? collation = Cell(core, "coll");

        Add(facts, "ver", Cell(core, "ver"));
        Add(facts, "iso", SqlServerIsolation(Cell(core, "iso")));
        Add(facts, "rcsi", BoolText(Truth(core, "rcsi"), "on", "off"));
        Add(facts, "snapshot", Cell(core, "snap")?.ToLowerInvariant());
        Add(facts, "ro", BoolText(Truth(core, "ro"), "y", "n"));
        Add(facts, "priv",
            sysadmin == true ? "sysadmin"
            : dbowner == true ? "dba"
            : sysadmin is not null || dbowner is not null ? "normal"
            : null);
        Add(facts, "cs", SqlServerCaseSensitivity(collation));
        Add(facts, "tz", Cell(core, "tz"));
    }

    private static void ParseMySql(
        IReadOnlyDictionary<string, QueryResult> succeeded, Dictionary<string, string> facts)
    {
        if (Succeeded(succeeded, "core") is not QueryResult core)
        {
            return;
        }

        string? collation = Cell(core, "coll");
        // TIMEDIFF 由驱动映射为 TimeSpan；null/DBNull 或类型不符时省略 tz
        string? tz = FirstRowValue(core, "tz") is TimeSpan offset
            ? FormatOffset((decimal)offset.TotalMinutes)
            : null;

        Add(facts, "ver", Cell(core, "ver"));
        Add(facts, "iso", NormalizeIsolation(Cell(Succeeded(succeeded, "iso"), "iso")));
        Add(facts, "autocommit", Cell(core, "autocommit"));
        Add(facts, "mode", Cell(core, "mode"));
        Add(facts, "tblCase", MySqlTableCase(Cell(core, "lctn")));
        Add(facts, "ro", BoolText(Truth(core, "ro"), "y", "n"));
        Add(facts, "priv", MySqlPrivilege(succeeded));
        Add(facts, "cs", MySqlCaseSensitivity(collation));
        Add(facts, "tz", tz);
    }

    private static void ParseOracle(
        IReadOnlyDictionary<string, QueryResult> succeeded, Dictionary<string, string> facts)
    {
        if (Succeeded(succeeded, "core") is not QueryResult core)
        {
            return;
        }

        QueryResult? role = Succeeded(succeeded, "role");
        QueryResult? instance = Succeeded(succeeded, "instance");
        QueryResult? grants = Succeeded(succeeded, "grants");

        string? dbRole = Cell(role, "db_role")?.Replace(' ', '_').ToUpperInvariant();
        string? openMode = Cell(instance, "open_mode");
        decimal? utcHours = Number(core, "utc_offset_hours");

        Add(facts, "ver", Cell(instance, "ver"));
        // 工具的连接从不设置隔离级别，Oracle 默认 READ COMMITTED，没有直接查询入口
        Add(facts, "iso", "READ_COMMITTED");
        Add(facts, "dbRole", dbRole);
        Add(facts, "schema", Cell(core, "current_schema"));
        Add(facts, "charset", Cell(grants, "charset"));
        Add(facts, "ro", OracleReadOnly(openMode, dbRole));
        Add(facts, "priv", OraclePrivilege(core, grants));
        // Oracle 普通 SELECT 不与 DML 互等锁，字符串比较是否区分大小写按引擎常量给出
        Add(facts, "cs", "y");
        Add(facts, "tz", utcHours is decimal hours ? FormatOffset(hours * 60m) : null);
    }

    private static void ParsePostgreSql(
        IReadOnlyDictionary<string, QueryResult> succeeded, Dictionary<string, string> facts)
    {
        if (Succeeded(succeeded, "core") is not QueryResult core)
        {
            return;
        }

        string? sessionRo = Cell(core, "session_ro");
        string? defaultRo = Cell(core, "default_ro");
        string? inRecoveryText = Cell(core, "in_recovery");
        bool? inRecovery = Truth(inRecoveryText);
        bool? superuser = Truth(core, "superuser");
        decimal? tzSeconds = Number(core, "tz_seconds");

        // 只读：会话/默认只读或处于恢复中为 y；否则三者取到任一个即 n
        string? readOnly =
            Truth(sessionRo) == true || Truth(defaultRo) == true || inRecovery == true ? "y"
            : sessionRo is not null || defaultRo is not null || inRecoveryText is not null ? "n"
            : null;

        Add(facts, "ver", FirstToken(Cell(core, "ver")));
        Add(facts, "iso", NormalizeIsolation(Cell(core, "iso")));
        Add(facts, "inRecovery", BoolText(inRecovery, "t", "f"));
        Add(facts, "stmtTimeout", Cell(core, "stmt_timeout"));
        Add(facts, "lockTimeout", Cell(core, "lock_timeout"));
        Add(facts, "ro", readOnly);
        Add(facts, "priv", BoolText(superuser, "sysadmin", "normal"));
        // PostgreSQL 普通 SELECT 是 MVCC 快照读，不与 DML 互等锁；字符串比较大小写敏感是引擎常量
        Add(facts, "cs", "y");
        Add(facts, "tz", tzSeconds is decimal seconds ? FormatOffset(seconds / 60m) : null);
    }

    // ───────── 归一化规则 ─────────

    /// <summary>SQL Server 数字隔离级别 → 统一名称：0 UNSPECIFIED / 1 READ_UNCOMMITTED / 2 READ_COMMITTED / 3 REPEATABLE_READ / 4 SERIALIZABLE / 5 SNAPSHOT。</summary>
    private static string? SqlServerIsolation(string? value) => value switch
    {
        "0" => "UNSPECIFIED",
        "1" => "READ_UNCOMMITTED",
        "2" => "READ_COMMITTED",
        "3" => "REPEATABLE_READ",
        "4" => "SERIALIZABLE",
        "5" => "SNAPSHOT",
        _ => null,
    };

    /// <summary>SQL Server 排序规则：含 _CS 或以 _BIN/_BIN2 结尾 → y；含 _CI → n（后缀判断不区分大小写）。</summary>
    private static string? SqlServerCaseSensitivity(string? collation)
    {
        if (collation is null)
        {
            return null;
        }
        if (collation.Contains("_CS", StringComparison.OrdinalIgnoreCase)
            || collation.EndsWith("_BIN", StringComparison.OrdinalIgnoreCase)
            || collation.EndsWith("_BIN2", StringComparison.OrdinalIgnoreCase))
        {
            return "y";
        }
        return collation.Contains("_CI", StringComparison.OrdinalIgnoreCase) ? "n" : null;
    }

    /// <summary>MySQL 排序规则：以 _ci 结尾 → n；以 _cs/_bin 结尾 → y。</summary>
    private static string? MySqlCaseSensitivity(string? collation)
    {
        if (collation is null)
        {
            return null;
        }
        if (collation.EndsWith("_ci", StringComparison.OrdinalIgnoreCase))
        {
            return "n";
        }
        return collation.EndsWith("_cs", StringComparison.OrdinalIgnoreCase)
            || collation.EndsWith("_bin", StringComparison.OrdinalIgnoreCase)
            ? "y"
            : null;
    }

    /// <summary>MySQL lower_case_table_names：0 → cs，1/2 → ci。</summary>
    private static string? MySqlTableCase(string? value) => value switch
    {
        "0" => "cs",
        "1" or "2" => "ci",
        _ => null,
    };

    /// <summary>MySQL grants：组成功即有行 → sysadmin，0 行 → normal；组未成功时省略。</summary>
    private static string? MySqlPrivilege(IReadOnlyDictionary<string, QueryResult> succeeded)
    {
        if (Succeeded(succeeded, "grants") is not QueryResult grants)
        {
            return null;
        }
        return grants.Rows.Count > 0 ? "sysadmin" : "normal";
    }

    /// <summary>
    /// Oracle 只读判定（设计文档 7.4）：open_mode READ ONLY → y；READ WRITE → n；
    /// 其余 dbRole 含 STANDBY → y（为 MOUNTED / READ ONLY WITH APPLY 等取值兜底）。
    /// 逻辑/快照备库以 READ WRITE 打开，按 5.1 的"是否只读"定义先判为 n。
    /// </summary>
    private static string? OracleReadOnly(string? openMode, string? dbRole)
    {
        if (string.Equals(openMode, "READ ONLY", StringComparison.OrdinalIgnoreCase))
        {
            return "y";
        }
        if (string.Equals(openMode, "READ WRITE", StringComparison.OrdinalIgnoreCase))
        {
            return "n";
        }
        if (dbRole is not null && dbRole.Contains("STANDBY", StringComparison.Ordinal))
        {
            return "y";
        }
        return null;
    }

    /// <summary>Oracle 权限：is_dba 为真 → dba；grants 成功且任一计数 > 0 → dba；两计数都取到且都不大于 0 → normal。</summary>
    private static string? OraclePrivilege(QueryResult core, QueryResult? grants)
    {
        if (Truth(core, "is_dba") == true)
        {
            return "dba";
        }
        if (grants is null)
        {
            return null;
        }
        decimal? dbaRole = Number(grants, "dba_role");
        decimal? anyTablePrivs = Number(grants, "any_table_privs");
        if (dbaRole > 0 || anyTablePrivs > 0)
        {
            return "dba";
        }
        return dbaRole is not null && anyTablePrivs is not null ? "normal" : null;
    }

    /// <summary>隔离级别归一：大写，连字符与空格换下划线（MySQL 的 READ-COMMITTED、PG 的 read committed）。</summary>
    private static string? NormalizeIsolation(string? value)
        => value?.Replace('-', '_').Replace(' ', '_').ToUpperInvariant();

    /// <summary>
    /// 取第一个空白之前的部分。PostgreSQL 的 server_version 在 Debian / Homebrew 构建上形如
    /// "16.4 (Debian 16.4-1.pgdg120+1)"，只保留版本号本身。空串或全空白按缺失处理。
    /// </summary>
    private static string? FirstToken(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }
        int end = 0;
        while (end < value.Length && !char.IsWhiteSpace(value[end]))
        {
            end++;
        }
        return end == 0 ? null : value[..end];
    }

    /// <summary>时区偏移格式化为 ±HH:mm：0 → +00:00，8 → +08:00，5.5 小时 → +05:30，-3 → -03:00。</summary>
    private static string FormatOffset(decimal totalMinutes)
    {
        decimal rounded = decimal.Round(totalMinutes, 0, MidpointRounding.AwayFromZero);
        decimal absolute = decimal.Abs(rounded);
        int hours = (int)(absolute / 60m);
        int minutes = (int)(absolute % 60m);
        return $"{(rounded < 0 ? '-' : '+')}{hours:00}:{minutes:00}";
    }

    // ───────── 单元格读取 ─────────

    /// <summary>取组结果首行中指定列的原值；组缺失、无行、列缺失、null/DBNull 均返回 null。</summary>
    private static object? FirstRowValue(QueryResult? result, string column)
    {
        if (result is null || result.Rows.Count == 0)
        {
            return null;
        }
        // Oracle 未加引号的别名会被折叠为大写，列名匹配不区分大小写
        int index = result.Columns.FindIndex(
            name => string.Equals(name, column, StringComparison.OrdinalIgnoreCase));
        object?[] row = result.Rows[0];
        if (index < 0 || index >= row.Length)
        {
            return null;
        }
        object? value = row[index];
        return value is DBNull ? null : value;
    }

    /// <summary>单元格文本：bool → true/false，其余用 InvariantCulture；缺失返回 null。</summary>
    private static string? Cell(QueryResult? result, string column)
    {
        object? value = FirstRowValue(result, column);
        return value switch
        {
            null => null,
            bool flag => flag ? "true" : "false",
            _ => Convert.ToString(value, CultureInfo.InvariantCulture),
        };
    }

    /// <summary>真值判定：true / 1 / on 为真，false / 0 / off 为假，其余按缺失处理。</summary>
    private static bool? Truth(string? text) => text?.ToLowerInvariant() switch
    {
        "true" or "1" or "on" => true,
        "false" or "0" or "off" => false,
        _ => null,
    };

    private static bool? Truth(QueryResult? result, string column) => Truth(Cell(result, column));

    /// <summary>数值单元格；无法解析按缺失处理。</summary>
    private static decimal? Number(QueryResult? result, string column)
        => decimal.TryParse(
            Cell(result, column), NumberStyles.Number, CultureInfo.InvariantCulture, out decimal value)
            ? value
            : null;

    /// <summary>只取成功的组结果；失败或未提供的组按缺失处理。</summary>
    private static QueryResult? Succeeded(
        IReadOnlyDictionary<string, QueryResult> succeeded, string group)
    {
        if (!succeeded.TryGetValue(group, out QueryResult? result) || !result.Success)
        {
            return null;
        }
        return result;
    }

    private static string? BoolText(bool? value, string whenTrue, string whenFalse) => value switch
    {
        true => whenTrue,
        false => whenFalse,
        null => null,
    };

    private static void Add(Dictionary<string, string> facts, string key, string? value)
    {
        if (value is not null)
        {
            facts[key] = value;
        }
    }
}
