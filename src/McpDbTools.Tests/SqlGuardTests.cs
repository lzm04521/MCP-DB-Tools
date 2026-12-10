using System.Text.RegularExpressions;
using McpDbTools.Server.Configuration;
using McpDbTools.Server.Security;

namespace McpDbTools.Tests;

public class SqlGuardTests
{
    private readonly SqlGuard _guard = new();
    private const string ListPrefix = "只读诊断过程: ";
    /// <summary>构造带内置默认阻止关键字的项目（模拟真实三层合并结果）。</summary>
    private static ResolvedDatabase Db(DatabaseType type)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string k in DefaultDisabledKeywords.BuiltInReadOnly) set.Add(k.ToUpperInvariant());
        foreach (string k in DefaultDisabledKeywords.BuiltInByType[type]) set.Add(k.ToUpperInvariant());
        return new ResolvedDatabase
        {
            ProjectName = "test",
            Environment = "test",
            RequiresVpn = true,
            IsProduction = false,
            AllowWrite = false,
            BlockFuzzyMatch = false,
            Type = type,
            ConnectionString = "",
            DatabaseName = null,
            MaxRows = 1000,
            CommandTimeout = 30,
            ReadCommandTimeout = 30,
            MaxPoolSize = 100,
            ConnectTimeoutSeconds = 15,
            MaxConcurrency = 8,
            MaxConcurrencyWaitSeconds = 5,
            DisabledKeywords = set
        };
    }

    /// <summary>
    /// 构造可指定 AllowWrite/IsProduction 的环境，DisabledKeywords 按读写池内置默认合并。
    /// 模拟 ResolvedConfigBuilder 的合并结果：allowWrite 选 BuiltInWrite，否则 BuiltInReadOnly，再并 BuiltInByType。
    /// </summary>
    private static ResolvedDatabase BuildResolvedDatabase(DatabaseType type, bool allowWrite, bool isProduction = false)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        IEnumerable<string> global = allowWrite
            ? DefaultDisabledKeywords.BuiltInWrite
            : DefaultDisabledKeywords.BuiltInReadOnly;
        foreach (string k in global) set.Add(k.ToUpperInvariant());
        foreach (string k in DefaultDisabledKeywords.BuiltInByType[type]) set.Add(k.ToUpperInvariant());
        return new ResolvedDatabase
        {
            ProjectName = "test",
            Environment = "test",
            RequiresVpn = true,
            IsProduction = isProduction,
            AllowWrite = allowWrite,
            BlockFuzzyMatch = false,
            Type = type,
            ConnectionString = "",
            DatabaseName = null,
            MaxRows = 1000,
            CommandTimeout = 30,
            ReadCommandTimeout = 30,
            MaxPoolSize = 100,
            ConnectTimeoutSeconds = 15,
            MaxConcurrency = 8,
            MaxConcurrencyWaitSeconds = 5,
            DisabledKeywords = set
        };
    }

    [Theory]
    [InlineData("SELECT * FROM Users", true)]
    [InlineData("WITH cte AS (SELECT 1) SELECT * FROM cte", true)]
    [InlineData("EXEC sp_help 'Users'", true)]
    [InlineData("select id from t where x = 1", true)]  // 小写也应允许
    [InlineData("DROP TABLE Users", false)]
    [InlineData("DELETE FROM Users", false)]
    [InlineData("INSERT INTO Users VALUES(1)", false)]
    [InlineData("UPDATE Users SET name='x'", false)]
    [InlineData("TRUNCATE TABLE Users", false)]
    [InlineData("CREATE TABLE t(id int)", false)]
    [InlineData("ALTER TABLE t ADD c int", false)]
    public void SqlServer_BasicWhitelist(string sql, bool expected)
    {
        var r = _guard.Validate(sql, Db(DatabaseType.SqlServer));
        Assert.Equal(expected, r.Allowed);
    }

    [Theory]
    [InlineData("DBCC SQLPERF(logspace)", true)]
    [InlineData("DBCC SHOW_STATISTICS('Users', IX_Users_Name)", true)]
    [InlineData("DBCC CHECKDB('mydb') WITH PHYSICAL_ONLY", true)]
    [InlineData("DBCC CHECKTABLE('Users')", true)]
    [InlineData("DBCC CHECKALLOC('mydb')", true)]
    [InlineData("DBCC CHECKCATALOG('mydb')", true)]
    [InlineData("DBCC SHOWCONTIG(Users)", true)]
    [InlineData("DBCC OPENTRAN", true)]
    [InlineData("DBCC USEROPTIONS", true)]
    [InlineData("DBCC TRACESTATUS", true)]
    [InlineData("DBCC PROCCACHE", true)]
    [InlineData("DBCC INPUTBUFFER(52)", true)]
    [InlineData("DBCC SHRINKDATABASE(mydb, 10)", false)]
    [InlineData("DBCC SHRINKFILE(myfile, 10)", false)]
    [InlineData("DBCC WRITEPAGE(mydb, 1, 1, 1, 1, 0)", false)]
    [InlineData("DBCC TRACEON(3604)", false)]
    [InlineData("DBCC TRACEOFF(3604)", false)]
    [InlineData("DBCC FREEPROCCACHE", false)]
    [InlineData("DBCC DROPCLEANBUFFERS", false)]
    [InlineData("DBCC DBREPAIR(mydb, NODATA)", false)]
    public void SqlServer_Dbcc_SubcommandWhitelist(string sql, bool expected)
    {
        var r = _guard.Validate(sql, Db(DatabaseType.SqlServer));
        Assert.Equal(expected, r.Allowed);
    }

    [Theory]
    [InlineData("DBCC CHECKDB('mydb') WITH REPAIR_ALLOW_DATA_LOSS")]
    [InlineData("DBCC CHECKTABLE('Users') WITH REPAIR_REBUILD")]
    [InlineData("DBCC CHECKALLOC('mydb') WITH REPAIR_FAST")]
    public void SqlServer_Dbcc_RepairModifiers_Blocked(string sql)
    {
        var r = _guard.Validate(sql, Db(DatabaseType.SqlServer));
        Assert.False(r.Allowed);
        Assert.Equal("SQL_BLOCKED", r.ErrorCode);
        Assert.Contains("REPAIR", r.Reason);
    }

    [Fact]
    public void SqlServer_Dbcc_MissingSubcommand_Blocked()
    {
        var r = _guard.Validate("DBCC", Db(DatabaseType.SqlServer));
        Assert.False(r.Allowed);
        Assert.Equal("SQL_BLOCKED", r.ErrorCode);
    }

    [Fact]
    public void MultiStatement_Injection_Blocked()
    {
        // SELECT 通过白名单，但黑名单扫描全文拦截 DROP
        var r = _guard.Validate("SELECT 1; DROP TABLE Users", Db(DatabaseType.SqlServer));
        Assert.False(r.Allowed);
        Assert.Equal("SQL_BLOCKED", r.ErrorCode);
    }

    [Fact]
    public void BlacklistKeyword_InSelect_Blocked()
    {
        // xp_cmdshell 在黑名单，即使首关键字是 SELECT 也拦截
        var r = _guard.Validate("SELECT * FROM xp_cmdshell('dir')", Db(DatabaseType.SqlServer));
        Assert.False(r.Allowed);
        Assert.Equal("SQL_BLOCKED", r.ErrorCode);
    }

    [Fact]
    public void MultiWordKeyword_BulkInsert_Blocked()
    {
        var r = _guard.Validate("SELECT 1; BULK INSERT t FROM 'f'", Db(DatabaseType.SqlServer));
        Assert.False(r.Allowed);
    }

    [Fact]
    public void WordBoundary_PreventsFalsePositive()
    {
        // 列名 DropColumn 不应触发 DROP 黑名单（\b 边界匹配）
        var r = _guard.Validate("SELECT DropColumn FROM MyTable", Db(DatabaseType.SqlServer));
        Assert.True(r.Allowed);
    }

    [Theory]
    [InlineData("SELECT REPLACE(name, 'a', 'b') FROM Users")]
    [InlineData("SELECT REPLACE (name,'a','b') FROM Users")]  // 空格前缀也是函数调用
    [InlineData("SELECT id, REPLACE(phone, '-', '') FROM Users WHERE name LIKE '%a%'")]
    public void ReadOnly_ReplaceFunction_NotBlocked(string sql)
    {
        // REPLACE 在只读黑名单，但后随 ( 判定为函数调用放行（doc/20260901 P3，曾误伤 8 次）
        var r = _guard.Validate(sql, Db(DatabaseType.SqlServer));
        Assert.True(r.Allowed);
    }

    [Theory]
    [InlineData("SELECT 1; REPLACE INTO Users VALUES(1)")]  // 多语句注入：REPLACE INTO 仍拦
    [InlineData("SELECT 1; REPLACE Users VALUES(1)")]       // MySQL 的 INTO 可省略形态仍拦
    public void ReadOnly_ReplaceStatement_StillBlocked(string sql)
    {
        var r = _guard.Validate(sql, Db(DatabaseType.MySql));
        Assert.False(r.Allowed);
        Assert.Equal("SQL_BLOCKED", r.ErrorCode);
        Assert.Contains("REPLACE", r.Reason);
    }

    [Fact]
    public void Comment_RemovedBeforeValidation()
    {
        // 注释里的 DROP 应被去除，不影响白名单判断
        var r = _guard.Validate("SELECT 1 /* DROP TABLE x */ FROM t", Db(DatabaseType.SqlServer));
        Assert.True(r.Allowed);
    }

    [Fact]
    public void Show_NotAllowed_OnSqlServer()
    {
        Assert.False(_guard.Validate("SHOW TABLES", Db(DatabaseType.SqlServer)).Allowed);
    }

    [Fact]
    public void Show_Allowed_OnMySql()
    {
        Assert.True(_guard.Validate("SHOW TABLES", Db(DatabaseType.MySql)).Allowed);
    }

    [Theory]
    [InlineData("DESCRIBE Users", true)]
    [InlineData("DESC Users", true)]
    [InlineData("EXPLAIN SELECT * FROM Users", true)]
    [InlineData("OPTIMIZE TABLE Users", false)]
    [InlineData("LOAD DATA INFILE 'x' INTO TABLE t", false)]
    [InlineData("FLUSH TABLES", false)]
    public void MySql_DialectSpecific(string sql, bool expected)
    {
        Assert.Equal(expected, _guard.Validate(sql, Db(DatabaseType.MySql)).Allowed);
    }

    [Theory]
    [InlineData("SELECT * FROM ALL_TABLES", true)]
    [InlineData("DESC MyTable", true)]
    [InlineData("EXEC my_pkg.my_proc", false)]   // 只读环境不开放过程调用（T10）
    [InlineData("FLASHBACK TABLE t TO TIMESTAMP", false)]
    [InlineData("PURGE RECYCLEBIN", false)]
    [InlineData("ALTER SYSTEM FLUSH SHARED_POOL", false)]
    public void Oracle_DialectSpecific(string sql, bool expected)
    {
        Assert.Equal(expected, _guard.Validate(sql, Db(DatabaseType.Oracle)).Allowed);
    }

    [Theory]
    [InlineData("SELECT * FROM Users", true)]
    [InlineData("select id from t where x = 1", true)]            // 小写也放行
    [InlineData("WITH cte AS (SELECT 1) SELECT * FROM cte", true)]
    [InlineData("CALL my_proc()", false)]   // 只读环境不开放过程调用（T10）
    [InlineData("EXPLAIN SELECT * FROM Users", true)]
    [InlineData("SHOW server_version", true)]
    [InlineData("TABLE Users", true)]
    [InlineData("VALUES (1), (2)", true)]
    [InlineData("COPY t FROM '/etc/passwd'", false)]              // PG 黑名单拦 COPY
    [InlineData("VACUUM Users", false)]                            // PG 黑名单拦 VACUUM
    [InlineData("REFRESH MATERIALIZED VIEW v", false)]            // 多词关键字
    [InlineData("DELETE FROM Users", false)]                      // 全局黑名单
    [InlineData("EXEC prepared_stmt", false)]                     // PG 白名单不含 EXECUTE/EXEC
    public void PostgreSql_DialectSpecific(string sql, bool expected)
    {
        Assert.Equal(expected, _guard.Validate(sql, Db(DatabaseType.PostgreSql)).Allowed);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("/* only comment */")]
    public void EmptyOrCommentOnly_Rejected(string sql)
    {
        var r = _guard.Validate(sql, Db(DatabaseType.SqlServer));
        Assert.False(r.Allowed);
        Assert.Equal("SQL_PARSE_ERROR", r.ErrorCode);
    }

    [Fact]
    public void DeniedResult_ContainsReason()
    {
        var r = _guard.Validate("DROP TABLE x", Db(DatabaseType.SqlServer));
        Assert.False(r.Allowed);
        Assert.Contains("DROP", r.Reason);
    }

    // ===== T4：双白名单 + StatementKind + CTE 二次判定 =====

    [Theory]
    [InlineData("INSERT INTO t (a) VALUES (1)", StatementKind.Write)]
    [InlineData("UPDATE t SET a=1", StatementKind.Write)]
    [InlineData("DELETE FROM t", StatementKind.Write)]
    [InlineData("CREATE TABLE t (a int)", StatementKind.Write)]
    [InlineData("ALTER TABLE t ADD b int", StatementKind.Write)]
    [InlineData("DROP INDEX ix ON t", StatementKind.Write)]
    [InlineData("SELECT * FROM t", StatementKind.Read)]
    public void WriteEnv_Allows_DML_DDL_And_Reports_Kind(string sql, StatementKind expected)
    {
        var db = BuildResolvedDatabase(DatabaseType.SqlServer, allowWrite: true);
        var r = _guard.Validate(sql, db);
        Assert.True(r.Allowed, $"expected allow: {r.Reason}");
        Assert.Equal(expected, r.Kind);
    }

    [Fact]
    public void WriteEnv_Blocks_DropTable_DropColumn_Truncate()
    {
        var db = BuildResolvedDatabase(DatabaseType.SqlServer, allowWrite: true);
        Assert.False(_guard.Validate("DROP TABLE t", db).Allowed);
        Assert.False(_guard.Validate("ALTER TABLE t DROP COLUMN c", db).Allowed);
        Assert.False(_guard.Validate("TRUNCATE TABLE t", db).Allowed);
    }

    [Fact]
    public void WriteEnv_Blocks_AccountDdl()
    {
        var db = BuildResolvedDatabase(DatabaseType.SqlServer, allowWrite: true);
        Assert.False(_guard.Validate("CREATE USER eve IDENTIFIED BY 'pw'", db).Allowed);
        Assert.False(_guard.Validate("ALTER ROLE r WITH PASSWORD 'x'", db).Allowed);
    }

    [Fact]
    public void WriteEnv_Blocks_Exec_DynamicSql_At_Whitelist()
    {
        var db = BuildResolvedDatabase(DatabaseType.SqlServer, allowWrite: true);
        // EXEC 不在写白名单
        Assert.False(_guard.Validate("EXEC sp_help", db).Allowed);
    }

    [Fact]
    public void ReadOnlyEnv_Blocks_SelectInto_Via_Blacklist()
    {
        var db = BuildResolvedDatabase(DatabaseType.SqlServer, allowWrite: false);
        Assert.False(_guard.Validate("SELECT * INTO newt FROM t", db).Allowed);
    }

    [Fact]
    public void WriteEnv_Blocks_SelectInto_Via_WriteBlacklist()
    {
        var db = BuildResolvedDatabase(DatabaseType.SqlServer, allowWrite: true);
        Assert.False(_guard.Validate("SELECT * INTO newt FROM t", db).Allowed);
    }

    [Fact]
    public void ReadOnlyEnv_Blocks_sp_executesql_DoubleInsurance()
    {
        var db = BuildResolvedDatabase(DatabaseType.SqlServer, allowWrite: false);
        Assert.False(_guard.Validate("EXEC sp_executesql N'SELECT 1'", db).Allowed);
    }

    [Fact]
    public void Production_Forces_Read_Whitelist_Even_AllowWrite_True()
    {
        // 注意：ResolvedConfigBuilder 已对生产环境兜底 AllowWrite=false，
        // 这里直接构造 allowWrite=false 模拟兜底后场景，验证 SqlGuard 行为。
        var db = BuildResolvedDatabase(DatabaseType.SqlServer, allowWrite: false, isProduction: true);
        Assert.False(_guard.Validate("INSERT INTO t (a) VALUES (1)", db).Allowed);
    }

    [Fact]
    public void WriteEnv_CTE_Insert_Reported_As_Write()
    {
        var db = BuildResolvedDatabase(DatabaseType.SqlServer, allowWrite: true);
        var r = _guard.Validate("WITH cte AS (SELECT 1 AS a) INSERT INTO t SELECT * FROM cte", db);
        Assert.True(r.Allowed);
        Assert.Equal(StatementKind.Write, r.Kind);
    }

    // ===== COMMENT ON：补表/列中文注释的合法运维语句（写池放行，只读/生产拒绝） =====

    [Fact]
    public void WriteEnv_Allows_CommentOn_ReportsWrite()
    {
        var db = BuildResolvedDatabase(DatabaseType.Oracle, allowWrite: true);
        var r = _guard.Validate("COMMENT ON TABLE PRINTER_DEVICE IS '网络打印机配置台账'", db);
        Assert.True(r.Allowed, $"expected allow: {r.Reason}");
        Assert.Equal(StatementKind.Write, r.Kind);

        var rc = _guard.Validate("COMMENT ON COLUMN ITEM.GLUE_LABEL_TEMPLATE_ID IS '胶水标签模板Id'", db);
        Assert.True(rc.Allowed, $"expected allow: {rc.Reason}");
    }

    [Fact]
    public void ReadOnlyEnv_Blocks_CommentOn()
    {
        var db = BuildResolvedDatabase(DatabaseType.Oracle, allowWrite: false);
        Assert.False(_guard.Validate("COMMENT ON TABLE t IS 'x'", db).Allowed);
    }

    [Fact]
    public void Production_Blocks_CommentOn()
    {
        // 生产环境兜底只读（ResolvedConfigBuilder 已强制 allowWrite=false），COMMENT 仍拒绝
        var db = BuildResolvedDatabase(DatabaseType.Oracle, allowWrite: false, isProduction: true);
        Assert.False(_guard.Validate("COMMENT ON COLUMN t.c IS 'x'", db).Allowed);
    }

    // ===== 黑名单只看字面量和注释之外的代码 =====

    [Theory]
    [InlineData("SELECT counter_name FROM sys.dm_os_performance_counters WHERE counter_name = 'Memory grant cache hit ratio'")]
    [InlineData("SELECT name FROM t WHERE remark = 'backup done'")]
    [InlineData("SELECT 'a--b'")]
    [InlineData("SELECT '/* it is data */'")]
    [InlineData("SELECT 1 -- DROP TABLE t")]
    public void ReadOnly_SqlServer_LiteralAndCommentContent_NotBlocked(string sql)
    {
        var r = _guard.Validate(sql, Db(DatabaseType.SqlServer));
        Assert.True(r.Allowed, r.Reason);
    }

    [Theory]
    [InlineData("SELECT text FROM dba_source WHERE text LIKE 'DROP%'")]
    [InlineData("SELECT text FROM dba_source WHERE text LIKE 'ALTER%'")]
    [InlineData("SELECT name FROM t WHERE remark LIKE '%MERGE%'")]
    [InlineData("SELECT name FROM t WHERE remark LIKE '%AUDIT%'")]
    [InlineData("SELECT name FROM t WHERE name LIKE '%INSERT%T_DEMO%'")]
    public void ReadOnly_Oracle_LiteralContent_NotBlocked(string sql)
    {
        var r = _guard.Validate(sql, Db(DatabaseType.Oracle));
        Assert.True(r.Allowed, r.Reason);
    }

    [Theory]
    [InlineData("SELECT 'a--b'; DROP TABLE t_demo")]
    [InlineData("SELECT '/*'; DROP TABLE t_demo -- */")]
    [InlineData("EXEC xp_readerrorlog 0, 1, N'a--b'; DROP TABLE t")]
    [InlineData("DBCC OPENTRAN; DROP TABLE t_demo")]
    [InlineData("DBCC CHECKDB('mydb'); SHUTDOWN")]
    public void ReadOnly_CommentMarkerInLiteral_CannotHideLaterStatement(string sql)
    {
        var r = _guard.Validate(sql, Db(DatabaseType.SqlServer));
        Assert.False(r.Allowed);
        Assert.Equal("SQL_BLOCKED", r.ErrorCode);
        Assert.Contains("SQL 包含被阻止的关键字", r.Reason);
    }

    [Fact]
    public void Blacklist_SingleHit_MessageUnchanged()
    {
        var r = _guard.Validate("SELECT 1; DROP TABLE t", Db(DatabaseType.SqlServer));
        Assert.Equal("SQL 包含被阻止的关键字: DROP", r.Reason);
    }

    [Fact]
    public void Blacklist_ReportsAllHits_InOrderOfAppearance()
    {
        var r = _guard.Validate("SELECT x FROM t; GRANT SELECT ON t TO u; KILL 5", Db(DatabaseType.SqlServer));
        Assert.False(r.Allowed);
        Assert.Equal("SQL 包含被阻止的关键字: GRANT、KILL", r.Reason);
    }

    [Fact]
    public void Blacklist_KeywordInsideQuotedIdentifier_StillBlocked()
    {
        // 带引号的标识符是代码不是数据：按名字匹配的阻止关键字（如过程名）写成 [x]、"x" 之后照样拦，与改前一致
        var r = _guard.Validate("SELECT [sp_executesql] FROM t", Db(DatabaseType.SqlServer));
        Assert.False(r.Allowed);
        // 消息里的关键字按配置里的写法显示；测试的辅助方法把关键字转成了大写
        Assert.Equal("SQL 包含被阻止的关键字: SP_EXECUTESQL", r.Reason);
    }

    [Theory]
    [InlineData("INSERT INTO log(msg) VALUES ('backup done')")]
    [InlineData("UPDATE t SET remark = 'truncate later'")]
    [InlineData("DELETE FROM t WHERE remark = 'kill'")]
    public void WriteEnv_LiteralContent_NotBlocked(string sql)
    {
        var r = _guard.Validate(sql, BuildResolvedDatabase(DatabaseType.SqlServer, allowWrite: true));
        Assert.True(r.Allowed, r.Reason);
        Assert.Equal(StatementKind.Write, r.Kind);
    }

    [Fact]
    public void WriteEnv_CteWriteDetection_IgnoresLiteral()
    {
        // 以前字面量里的 UPDATE 让这条读语句被判成写（连带 offset 被拒）
        var r = _guard.Validate("WITH c AS (SELECT 'UPDATE' AS x) SELECT * FROM c",
            BuildResolvedDatabase(DatabaseType.SqlServer, allowWrite: true));
        Assert.True(r.Allowed, r.Reason);
        Assert.Equal(StatementKind.Read, r.Kind);
    }

    [Theory]
    [InlineData("SELECT 'INSERT' AS a INTO newt")]
    [InlineData("SELECT 'a;b' AS x INTO newt")]
    public void WriteEnv_SelectInto_CannotHideBehindLiteral(string sql)
    {
        // 以前字面量里的字样让 SELECT INTO 的匹配落空而放行
        var r = _guard.Validate(sql, BuildResolvedDatabase(DatabaseType.SqlServer, allowWrite: true));
        Assert.False(r.Allowed);
        Assert.Equal("SQL 包含被阻止的关键字: SELECT INTO", r.Reason);
    }

    [Theory]
    [InlineData(DatabaseType.SqlServer, false, "SELECT * FROM OPENQUERY(lnk, 'DROP TABLE t')")]
    [InlineData(DatabaseType.SqlServer, true, "INSERT INTO t EXEC ('DROP TABLE u')")]
    [InlineData(DatabaseType.SqlServer, true, "SELECT 1; EXEC('GRANT SELECT ON t TO u')")]
    [InlineData(DatabaseType.PostgreSql, false, "SELECT 1; DO $$ BEGIN EXECUTE 'DROP TABLE t'; END $$")]
    [InlineData(DatabaseType.PostgreSql, false, "SELECT dblink_exec('host=localhost', 'DROP TABLE t')")]                  // dblink_exec 把字符串交给别处执行
    [InlineData(DatabaseType.PostgreSql, true, "CREATE FUNCTION f() RETURNS void AS $$ BEGIN DROP TABLE t; END $$ LANGUAGE plpgsql")] // 函数体是字符串字面量，被调用时才执行
    [InlineData(DatabaseType.MySql, true, "SELECT 1; PREPARE p FROM 'GRANT ALL ON db.* TO u'")]
    [InlineData(DatabaseType.Oracle, false, "SELECT DBMS_XMLGEN.GETXML('GRANT DBA TO u') FROM dual")]
    [InlineData(DatabaseType.Oracle, false, "SELECT DBMS_XMLSAVE.SAVE('GRANT DBA TO u') FROM dual")]                     // DBMS_ 开头的包一律算，不逐个列举
    [InlineData(DatabaseType.PostgreSql, false, "SELECT \"dblink_exec\"('host=localhost', 'DROP TABLE t')")]   // 带引号的标识符：在掩码文本里看不见这个名字（2026-12-10 补）
    [InlineData(DatabaseType.Oracle, false, "SELECT \"SYS\".\"DBMS_XMLGEN\".\"GETXML\"('GRANT DBA TO u') FROM dual")] // 同上
    [InlineData(DatabaseType.PostgreSql, false, "SELECT pg_execute_server_program('DROP TABLE t', true)")]   // 把字符串交给操作系统执行（复审后补）
    [InlineData(DatabaseType.PostgreSql, false, "SELECT cron.schedule('job', 'DROP TABLE t')")]              // pg_cron：把字符串留到以后当 SQL 执行（复审后补）
    [InlineData(DatabaseType.PostgreSql, false, "SELECT cron.schedule_in_database('job', '*/1 * * * *', 'db', 'DROP TABLE t')")]
    [InlineData(DatabaseType.MySql, false, "SELECT sys_exec('DROP TABLE t')")]                               // lib_mysqludf_sys 的用户自定义函数（复审后补）
    [InlineData(DatabaseType.MySql, false, "SELECT sys_eval('DROP TABLE t')")]
    public void PassthroughConstruct_LiteralContentIsScanned(DatabaseType type, bool allowWrite, string sql)
    {
        // 把字符串交给别处执行的构造：字面量可能就是代码，要参与黑名单匹配
        var r = _guard.Validate(sql, BuildResolvedDatabase(type, allowWrite));
        Assert.False(r.Allowed, $"{type}: {r.Reason}");
        Assert.Equal("SQL_BLOCKED", r.ErrorCode);
    }

    [Fact]
    public void PassthroughConstruct_WriteEnvDeleteInsideExec_StillAllowed()
    {
        // DELETE 在写环境本来就允许；写环境语句中间的 EXEC 不单独校验（已确认的非目标）
        var r = _guard.Validate("INSERT INTO t EXEC ('DELETE FROM u')",
            BuildResolvedDatabase(DatabaseType.SqlServer, allowWrite: true));
        Assert.True(r.Allowed, r.Reason);
        Assert.Equal(StatementKind.Write, r.Kind);
    }

    [Theory]
    [InlineData("SELECT 'abc DROP")]
    [InlineData("SELECT 1 /* DROP TABLE t")]
    [InlineData("SELECT 1 -- DROP TABLE t\n; SELECT 'abc")]
    public void IncompleteSql_FallsBackToRawText_BlockedWithNote(string sql)
    {
        var r = _guard.Validate(sql, Db(DatabaseType.SqlServer));
        Assert.False(r.Allowed);
        Assert.Equal(
            "SQL 包含被阻止的关键字: DROP（SQL 里有扫描器拿不准的写法：未闭合的字符串或注释、字符串里带反斜杠、注释的结束位置不确定等，已按原文整段检查，注释和字符串里的字样同样会被拦）",
            r.Reason);
    }

    [Fact]
    public void IncompleteSql_NoKeywordInRawText_Allowed()
    {
        var r = _guard.Validate("SELECT 'abc", Db(DatabaseType.SqlServer));
        Assert.True(r.Allowed, r.Reason);
    }

    [Theory]
    [InlineData("-- x\rSELECT 1\nSET @a = 1")]
    [InlineData("/*!99999 SELECT '*/ SET @a = 1 -- '")]
    public void IncompleteSql_StatementStartsInsideUncertainConstruct_NotWhitelisted(string sql)
    {
        // 扫描不完整时首关键字按原文取。这两条在 MySQL 里首条语句都是 SET：前一条的注释到换行才结束（比扫描器抹掉的长），
        // 后一条整段可执行注释被丢弃——掩码文本里的 SELECT 其实在注释里，不能拿来当首关键字；原文的首个标记过不了白名单
        var r = _guard.Validate(sql, Db(DatabaseType.MySql));
        Assert.False(r.Allowed);
    }

    [Theory]
    [InlineData(DatabaseType.MySql, "SELECT 'a--b'; DROP TABLE t_demo; SELECT '")]
    [InlineData(DatabaseType.MySql, "SELECT 'a\\'b'; DROP TABLE t_demo; -- x'")]
    [InlineData(DatabaseType.PostgreSql, "SELECT $$a--b$$; DROP TABLE t_demo")]
    [InlineData(DatabaseType.PostgreSql, "SELECT $$it's fine$$; DROP TABLE t_demo; --'")]
    [InlineData(DatabaseType.PostgreSql, "SELECT E'a\\'b'; DROP TABLE t_demo; -- x'")]
    [InlineData(DatabaseType.Oracle, "SELECT q'[a'b]' FROM dual; DROP TABLE t_demo; --'")]
    [InlineData(DatabaseType.Oracle, "SELECT nq'[a'b]' FROM dual; DROP TABLE t_demo; --'")]   // 国家字符的替代引号：当成普通单引号就会错位
    [InlineData(DatabaseType.PostgreSql, "SELECT 1 AS a1$$ ; DROP TABLE t_demo; SELECT 2 AS b$$")]   // a1$$ 是标识符：当成 dollar-quoting 起点会把中间的 DROP 抹进「字符串」（2026-12-10 补）
    [InlineData(DatabaseType.PostgreSql, "SELECT 1x$$ ; DROP TABLE t_demo; SELECT 2x$$")]               // 数值后面直接跟 $：扫描器判不完整，按原文检查（2026-12-10 补）
    [InlineData(DatabaseType.PostgreSql, "SELECT $×$a'$×$; DROP TABLE t_demo; SELECT $×$'$×$")]         // tag 含非 ASCII 字符（2026-12-10 补）
    [InlineData(DatabaseType.PostgreSql, "SELECT $1$tag$'x$tag$ ; DROP TABLE t_demo -- '")]   // 参数占位符后面紧跟 dollar-quoting：判不完整，按原文检查（2026-12-10 复审后补）
    public void DialectQuoting_CannotHideLaterStatement(DatabaseType type, string sql)
    {
        var r = _guard.Validate(sql, Db(type));
        Assert.False(r.Allowed, $"{type}: {r.Reason}");
        Assert.Contains("SQL 包含被阻止的关键字: DROP", r.Reason);
    }

    [Theory]
    [InlineData(DatabaseType.MySql, "SELECT 1 /* a /* b */ ; DROP TABLE t --x */")]   // 不能以注释开头：首句为空会被首关键字白名单先拒，消息里就没有黑名单关键字
    [InlineData(DatabaseType.MySql, "SELECT 1 --1; DROP TABLE t")]
    [InlineData(DatabaseType.MySql, "SELECT /*! DROP TABLE t */ 1")]
    [InlineData(DatabaseType.SqlServer, "SELECT 1 -- x\u2028; DROP TABLE t")]
    [InlineData(DatabaseType.MySql, "SELECT 1 /*!99999 #*/ ; DROP TABLE t")]   // 带版本号的可执行注释：另一种读法下整段是注释、在第一个 */ 就结束，扫描器判不完整（2026-12-10 复审后补）
    [InlineData(DatabaseType.MySql, "SELECT 1 /*!99999 '*/ ; DROP TABLE t -- '")]
    [InlineData(DatabaseType.Oracle, "SELECT 1 /* a /* b */ ' */ ; DROP TABLE t -- '")]   // Oracle 块注释按不嵌套扫；内容里又出现 /* 时拿不准（是否嵌套没有源码级依据），判不完整（2026-12-10 复审后补）
    public void DialectCommentRules_CannotHideLaterStatement(DatabaseType type, string sql)
    {
        var r = _guard.Validate(sql, Db(type));
        Assert.False(r.Allowed, $"{type}: {r.Reason}");
        Assert.Contains("SQL 包含被阻止的关键字: DROP", r.Reason);
    }

    [Theory]
    [InlineData(DatabaseType.SqlServer, "SELECT 1 -- c\u0085'x'\n; DROP TABLE t_demo -- '")]   // 注释比服务器结束得早，后面的引号开出幻影字符串：扫描器判不完整，按原文检查（2026-12-10 补）
    [InlineData(DatabaseType.Oracle, "SELECT 1 -- c\r'x'\n; DROP TABLE t_demo -- '")]
    [InlineData(DatabaseType.PostgreSql, "SELECT 1 -- c\u2028'x'\n; DROP TABLE t_demo -- '")]
    [InlineData(DatabaseType.MySql, "SELECT 1 --\u0001'x'\n; DROP TABLE t_demo -- '")]
    [InlineData(DatabaseType.MySql, "SELECT 1 --\u00A0'x'\n; DROP TABLE t_demo -- '")]   // -- 后面的字符算不算空白取决于连接字符集：同样判不完整
    public void LineCommentEndsBeforeServer_CannotHideLaterStatement(DatabaseType type, string sql)
    {
        var r = _guard.Validate(sql, Db(type));
        Assert.False(r.Allowed, $"{type}: {r.Reason}");
        Assert.Contains("SQL 包含被阻止的关键字: DROP", r.Reason);
    }

    [Fact]
    public void IncompleteSql_MySqlBackslashInLiteral_AloneAllowed()
    {
        var r = _guard.Validate("SELECT 'a\\'b'", Db(DatabaseType.MySql));
        Assert.True(r.Allowed, r.Reason);
    }

    [Theory]
    [InlineData("/*!99999 SELECT 1 */ SET GLOBAL max_connections = 1000")]
    [InlineData("/* c */ /*!99999 SELECT 1 */ SET @a = 1")]
    [InlineData("/*!99999 -- x\nSELECT 1 */ SET @a = 1")]
    [InlineData("/*!999999 SELECT 1 */ SET @a = 1")]
    [InlineData("  /*!50000 SELECT 1 */ SET @a = 1")]
    [InlineData("/*!99999 /* c */ SELECT 1 */ SET @a = 1")]
    [InlineData("/* 例：/*!40000 SET NAMES utf8 */ SELECT 1")]   // 标记写在更前面的普通注释里也拒：少见的误拒，方向保守
    public void MySql_StatementStartingWithVersionedExecComment_NotWhitelisted(string sql)
    {
        // 带版本号的可执行注释有两种读法：版本号不大于服务器版本时内容是代码；更大时整段是注释、被丢弃。
        // 掩码文本把注释内容当代码留下来，首关键字会读成注释里的 SELECT；服务器版本较低时真正的第一条语句在注释之后。
        // 所以第一个非空白字符之前有这种注释就拒绝（守卫读不到服务器版本）
        var r = _guard.Validate(sql, Db(DatabaseType.MySql));
        Assert.False(r.Allowed, r.Reason);
        Assert.Equal("不允许的语句类型: 以带版本号的可执行注释开头（/*!50000 … */ 这类写法；服务器版本较低时整段是注释，注释后面的语句才是第一条）。去掉这段注释再试", r.Reason);
    }

    [Theory]
    [InlineData("SELECT 1; DR/*!99999 x */OP TABLE t")]
    [InlineData("SELECT 1; DE/*!99999 x */LETE FROM t2")]
    [InlineData("SELECT 1; DR/*!50000 x */OP TABLE t")]
    [InlineData("SELECT 1; DR/*!99999*/OP TABLE t")]       // 注释里没有内容：不用删，只看两侧的字符
    [InlineData("SELECT 1; DR/*!99999 */OP TABLE t")]
    [InlineData("SELECT 'a/*!99999 x */b' AS a")]          // 标记写在字符串里也拒：少见的误拒，方向保守
    public void MySql_VersionedExecCommentJoinsTokens_Denied(string sql)
    {
        // 注释被丢弃后前后两段拼成一个关键字：DR x OP 拼回 DROP，代码文本里看不见
        var r = _guard.Validate(sql, Db(DatabaseType.MySql));
        Assert.False(r.Allowed, r.Reason);
        Assert.Equal("不允许的写法: 带版本号的可执行注释紧贴着前后的字符（如 DR/*!99999 x */OP）。服务器版本较低时整段注释被丢弃，前后会拼成一个关键字。去掉这段注释，或改成普通注释（/* … */）", r.Reason);
    }

    [Theory]
    [InlineData(true, "DROP /*!99999 a /*b*/ c */ TABLE t")]
    [InlineData(false, "SELECT 1; LOAD /*!99999 a /*b*/ c */ DATA INFILE '/etc/passwd' INTO TABLE t")]
    public void MySql_VersionedExecCommentNestedComment_Denied(bool allowWrite, string sql)
    {
        // 注释内容里还有一段注释：服务器丢弃时按嵌套配对，结束位置和按原文找第一个 */ 不一样
        var r = _guard.Validate(sql, BuildResolvedDatabase(DatabaseType.MySql, allowWrite));
        Assert.False(r.Allowed, r.Reason);
        Assert.Equal("不允许的写法: 带版本号的可执行注释里还有一段注释（/* … */）。服务器版本较低时整段被丢弃，它和哪一段配对、到哪里结束，与这里按原文找的不一致。去掉里面那段注释，或都改成普通注释", r.Reason);
    }

    [Theory]
    [InlineData(true, "DROP /*!99999 x */ TABLE t", "DROP TABLE")]
    [InlineData(true, "DROP /*!99999 x */TABLE t", "DROP TABLE")]
    [InlineData(true, "DROP/*!99999 x */ TABLE t", "DROP TABLE")]
    [InlineData(true, "DROP /*!99999 x */ DATABASE mydb", "DROP DATABASE")]
    [InlineData(true, "ALTER TABLE t DROP /*!99999 x */ COLUMN c", "DROP COLUMN")]
    [InlineData(true, "CREATE /*!99999 x */ USER eve IDENTIFIED BY 'pw'", "CREATE USER")]
    [InlineData(true, "SELECT 1; SET /*!99999 x */ GLOBAL max_connections = 1000", "SET GLOBAL")]
    [InlineData(true, "SELECT 1; DROP /*!99999 'x */ TABLE t", "DROP TABLE")]            // 扫描不完整、按原文检查的那条路径
    [InlineData(false, "SELECT 1; LOAD /*!99999 x */ DATA INFILE '/etc/passwd' INTO TABLE t", "LOAD DATA")]
    public void MySql_VersionedExecCommentDiscardedReading_Blocked(bool allowWrite, string sql, string keyword)
    {
        // 丢掉注释内容之后，原本隔开的两个词变得相邻，拼出多词关键字（DROP x TABLE 拼回 DROP TABLE）：
        // 按丢弃之后的文本再检查一遍，拒绝原因后面带说明
        var r = _guard.Validate(sql, BuildResolvedDatabase(DatabaseType.MySql, allowWrite));
        Assert.False(r.Allowed, r.Reason);
        Assert.StartsWith("SQL 包含被阻止的关键字: ", r.Reason);
        Assert.Contains(keyword, r.Reason);
        Assert.EndsWith("（MySQL 的带版本号的可执行注释在服务器版本较低时会被整段丢弃；这是按丢弃之后的文本检查的结果）", r.Reason);
    }

    [Theory]
    [InlineData("CREATE TABLE t (a int) /*!50503 PARTITION BY HASH(a) PARTITIONS 2 */")]
    [InlineData("UPDATE t /*!40000 LOW_PRIORITY */ SET a = 1")]
    [InlineData("DELETE FROM t /*!40000 QUICK */ WHERE a = 1")]
    public void WriteEnv_MySql_VersionedExecCommentWithContent_StillAllowed(string sql)
    {
        // 丢弃之后的文本仍是普通的写语句：按丢弃之后的文本检查的那一遍不会误拦
        var r = _guard.Validate(sql, BuildResolvedDatabase(DatabaseType.MySql, allowWrite: true));
        Assert.True(r.Allowed, r.Reason);
    }

    [Theory]
    [InlineData("SELECT 1 /*!99999 , 2 */")]
    [InlineData("SELECT /*!40000 SQL_NO_CACHE */ * FROM t")]
    [InlineData("SELECT/*!40000 SQL_NO_CACHE */ * FROM t")]
    [InlineData("SELECT/*!40000 SQL_NO_CACHE */* FROM t")]
    [InlineData("SELECT 1 /*!99999 , 2 */;")]
    [InlineData("SELECT 1 /*!99999 , 2 */ + 1")]
    [InlineData("SELECT '/*!99999 x */' AS a")]
    [InlineData("SELECT 1 /*!99999 'DROP TABLE t' */")]
    public void MySql_VersionedExecCommentNotFirst_StillAllowed(string sql)
    {
        // 首关键字在注释之前、注释两侧不紧贴标识符字符：注释被丢弃与否，首条语句都是 SELECT，也拼不出新的关键字
        var r = _guard.Validate(sql, Db(DatabaseType.MySql));
        Assert.True(r.Allowed, r.Reason);
    }

    [Fact]
    public void WriteEnv_MySql_StatementStartingWithVersionedExecComment_StillNotWhitelisted()
    {
        // 写环境同理：掩码文本读成 SELECT，服务器版本较低时执行的是注释后面的 EXECUTE
        var r = _guard.Validate("/*!99999 SELECT 1 */ EXECUTE stmt",
            BuildResolvedDatabase(DatabaseType.MySql, allowWrite: true));
        Assert.False(r.Allowed, r.Reason);
    }

    [Fact]
    public void WriteEnv_MySql_VersionedExecCommentSplittingKeyword_StillDenied()
    {
        // 写环境同理：首条语句是 INSERT，拼回去的第二条是 DROP
        var r = _guard.Validate("INSERT INTO t (a) VALUES (1); DR/*!99999 x */OP TABLE t",
            BuildResolvedDatabase(DatabaseType.MySql, allowWrite: true));
        Assert.False(r.Allowed, r.Reason);
        Assert.Equal("不允许的写法: 带版本号的可执行注释紧贴着前后的字符（如 DR/*!99999 x */OP）。服务器版本较低时整段注释被丢弃，前后会拼成一个关键字。去掉这段注释，或改成普通注释（/* … */）", r.Reason);
    }

    [Fact]
    public void MySql_OnlyVersionedExecComment_ParseError()
    {
        // 整条 SQL 只有一段没有内容的注释：与普通注释一样按「去注释后为空」报语法错误，不按被阻止报
        // （有内容的注释不算空：内容是代码，首关键字就是内容里的第一个词，照旧按「不允许的语句类型」拒）
        var r = _guard.Validate("/*!99999*/", Db(DatabaseType.MySql));
        Assert.False(r.Allowed);
        Assert.Equal("SQL_PARSE_ERROR", r.ErrorCode);
    }

    [Fact]
    public void WriteEnv_OrdinaryCommentInsideKeyword_StillBlockedWithoutNote()
    {
        // 对照：普通注释没有两种读法，拒绝消息是原来的那一句，不带说明
        var r = _guard.Validate("DROP /* x */ TABLE t", BuildResolvedDatabase(DatabaseType.MySql, allowWrite: true));
        Assert.False(r.Allowed);
        Assert.Equal("SQL 包含被阻止的关键字: DROP TABLE", r.Reason);
    }

    [Theory]
    [InlineData("SELECT 1; /*!99999 x */*!99999 y */ DROP TABLE t", false)]            // 第二段的 /* 与第一段的收尾 */ 重叠
    [InlineData("SELECT 1; /*!99999 a */*!99999 b */*!99999 c */ DROP TABLE t", false)]
    [InlineData("SELECT 1 /*!99999 a */*!99999 b */", true)]
    public void MySql_VersionedExecCommentOverlappingMarkers_NoException(string sql, bool allowed)
    {
        // 第二段的 /* 与第一段的收尾 */ 重叠：删掉第一段后不能再把它当成新的一段（否则删除长度为负、守卫抛异常）
        var r = _guard.Validate(sql, Db(DatabaseType.MySql));
        Assert.Equal(allowed, r.Allowed);
    }

    [Fact]
    public void WriteEnv_MySql_DiscardedReadingIncomplete_SingleNote()
    {
        // 第二遍的文本自己也扫描不完整（未闭合的字符串）：原因里只有「按原文整段检查」那一条说明，不叠加丢弃读法的说明
        var r = _guard.Validate("DROP /*!99999 x */ TABLE t 'unterminated", BuildResolvedDatabase(DatabaseType.MySql, allowWrite: true));
        Assert.False(r.Allowed);
        Assert.StartsWith("SQL 包含被阻止的关键字: DROP TABLE", r.Reason);
        Assert.EndsWith("（SQL 里有扫描器拿不准的写法：未闭合的字符串或注释、字符串里带反斜杠、注释的结束位置不确定等，已按原文整段检查，注释和字符串里的字样同样会被拦）", r.Reason);
    }

    [Fact]
    public void Dbcc_SubcommandInQuotedIdentifier_DeniedWithReadableMessage()
    {
        // 子命令写成方括号名时，掩码文本里这一段是空白；拒绝消息不能只剩一个冒号
        var r = _guard.Validate("DBCC [SHRINKDATABASE](mydb, 10)", Db(DatabaseType.SqlServer));
        Assert.False(r.Allowed);
        Assert.Equal("不允许的 DBCC 子命令: 缺失，或写成了带引号的标识符 / 方括号名（仅允许只读诊断子命令）", r.Reason);
    }

    // ===== 只读环境的过程调用白名单 =====

    [Theory]
    [InlineData("sp_columns")]
    [InlineData("sp_databases")]
    [InlineData("sp_enum_errorlogs")]
    [InlineData("sp_help")]
    [InlineData("sp_helpdb")]
    [InlineData("sp_helpfile")]
    [InlineData("sp_helptext")]
    [InlineData("sp_pkeys")]
    [InlineData("sp_readerrorlog")]
    [InlineData("sp_spaceused")]
    [InlineData("sp_tables")]
    [InlineData("sp_who")]
    [InlineData("sp_who2")]
    [InlineData("xp_enum_errorlogs")]
    [InlineData("xp_readerrorlog")]
    public void ReadOnly_SqlServer_BuiltInDiagnosticProc_Allowed(string proc)
    {
        var r = _guard.Validate($"EXEC {proc}", Db(DatabaseType.SqlServer));
        Assert.True(r.Allowed, r.Reason);
    }

    [Theory]
    [InlineData("exec XP_READERRORLOG 0, 1, N'x'")]
    [InlineData("EXECUTE master.dbo.xp_readerrorlog 0, 1, N'x'")]
    [InlineData("EXEC dbo.sp_help 't'")]
    [InlineData("EXEC master..sp_help")]
    [InlineData("EXEC xp_readerrorlog 0, 1, N'BACKUP'")]
    [InlineData("EXEC xp_readerrorlog 0, 1, N'EXEC xp_regread'")]
    [InlineData("EXEC xp_readerrorlog 0, 1, N'x'; EXEC sp_who")]
    [InlineData("SELECT 1; EXEC xp_readerrorlog 0, 1, N'x'")]
    [InlineData("SELECT 'EXEC xp_regread' AS x")]
    [InlineData("SELECT 1 -- EXEC xp_regread\n, 2")]
    public void ReadOnly_SqlServer_WhitelistedProcCallForms_Allowed(string sql)
    {
        var r = _guard.Validate(sql, Db(DatabaseType.SqlServer));
        Assert.True(r.Allowed, r.Reason);
    }

    [Theory]
    [InlineData("EXEC xp_regread @rootkey = N'HKLM', @key = N'x'", "XP_REGREAD")]
    [InlineData("EXEC master.dbo.xp_regread @rootkey = N'HKLM', @key = N'x'", "MASTER.DBO.XP_REGREAD")]
    [InlineData("EXEC xp_regenumkeys N'HKLM', N'x'", "XP_REGENUMKEYS")]
    [InlineData("EXEC xp_dirtree N'C:\\'", "XP_DIRTREE")]
    [InlineData("EXEC xp_instance_regread N'HKLM', N'x', N'y'", "XP_INSTANCE_REGREAD")]
    [InlineData("EXEC xp_cmdshell 'dir'", "XP_CMDSHELL")]
    [InlineData("EXEC mydb.dbo.usp_read_data", "MYDB.DBO.USP_READ_DATA")]
    [InlineData("EXEC lnk.master..xp_readerrorlog", "LNK.MASTER..XP_READERRORLOG")]
    public void ReadOnly_SqlServer_ProcNotWhitelisted_Blocked(string sql, string shownName)
    {
        // 拒绝消息里的目标名取自主文本（已转大写），所以是大写
        var r = _guard.Validate(sql, Db(DatabaseType.SqlServer));
        Assert.False(r.Allowed);
        Assert.Equal("SQL_BLOCKED", r.ErrorCode);
        Assert.StartsWith($"只读环境不允许执行: {shownName}。只读环境只开放内置的只读诊断过程: ", r.Reason);
        Assert.Contains("sp_columns", r.Reason);
        Assert.Contains("xp_readerrorlog", r.Reason);
        Assert.Equal(15, r.Reason[(r.Reason.IndexOf(ListPrefix, StringComparison.Ordinal) + ListPrefix.Length)..].Split(", ").Length);
    }

    [Theory]
    [InlineData("EXEC ('SELECT 1')")]
    [InlineData("EXEC (N'SELECT 1')")]
    [InlineData("EXEC @sql")]
    [InlineData("EXEC @r = xp_readerrorlog")]
    [InlineData("EXEC [xp_readerrorlog]")]
    [InlineData("EXEC AS USER = 'x'")]
    [InlineData("EXECUTE AS LOGIN = 'x'")]
    [InlineData("SELECT 1; EXEC('SELECT 1'); SELECT 'a--b'; DROP TABLE t_demo")]
    public void ReadOnly_SqlServer_DynamicSqlOrVariable_Blocked(string sql)
    {
        var r = _guard.Validate(sql, Db(DatabaseType.SqlServer));
        Assert.False(r.Allowed);
        Assert.Equal("SQL_BLOCKED", r.ErrorCode);
        Assert.StartsWith("只读环境不允许执行动态 SQL 或变量（EXEC 后须直接跟过程名）。", r.Reason);
    }

    [Theory]
    [InlineData("EXEC xp_readerrorlog AS LOGIN = 'sa'")]
    [InlineData("EXEC xp_readerrorlog WITH EXECUTE AS 'dbo'")]
    [InlineData("EXEC sp_help AS OWNER")]
    public void ReadOnly_SqlServer_ExecuteAsClause_Blocked(string sql)
    {
        var r = _guard.Validate(sql, Db(DatabaseType.SqlServer));
        Assert.False(r.Allowed);
        Assert.StartsWith("只读环境不允许在过程调用里切换执行身份: ", r.Reason);
    }

    [Fact]
    public void ReadOnly_SqlServer_SecondProcNotWhitelisted_Blocked()
    {
        // 只看首句第一个 EXEC 的话，这条里的 xp_regread 会被放过
        var r = _guard.Validate(
            "EXEC xp_readerrorlog 0, 1, N'x'; EXEC master.dbo.xp_regread @rootkey = N'HKLM', @key = N'x'",
            Db(DatabaseType.SqlServer));
        Assert.False(r.Allowed);
        Assert.StartsWith("只读环境不允许执行: MASTER.DBO.XP_REGREAD。", r.Reason);
    }

    [Theory]
    [InlineData(DatabaseType.Oracle, "EXEC my_pkg.my_proc", "MY_PKG.MY_PROC")]
    [InlineData(DatabaseType.Oracle, "CALL my_pkg.my_proc()", "MY_PKG.MY_PROC")]
    [InlineData(DatabaseType.MySql, "CALL my_proc()", "MY_PROC")]
    [InlineData(DatabaseType.PostgreSql, "CALL my_proc()", "MY_PROC")]
    [InlineData(DatabaseType.PostgreSql, "SELECT 1; EXECUTE stmt", "STMT")]
    public void ReadOnly_OtherDialects_ProcedureCall_Blocked(DatabaseType type, string sql, string shownName)
    {
        var r = _guard.Validate(sql, Db(type));
        Assert.False(r.Allowed);
        Assert.Equal("SQL_BLOCKED", r.ErrorCode);
        Assert.Equal($"只读环境不允许执行过程: {shownName}。{type} 只读环境不开放过程调用，请改用查询语句", r.Reason);
    }

    [Fact]
    public void ReadOnly_PostgreSql_ColumnNamedExec_NotTreatedAsProcedureCall()
    {
        var r = _guard.Validate("SELECT exec FROM t", Db(DatabaseType.PostgreSql));
        Assert.True(r.Allowed, r.Reason);
    }

    [Fact]
    public void ReadOnly_Oracle_ColumnNamedExec_TreatedAsProcedureCall()
    {
        // 有意的过度拒绝：EXEC 在 Oracle / MySQL 里不是保留字，可以有同名列。校验只看关键字，一律拒绝；
        // 消息里显示的目标名是关键字后面那一段（这里是 FROM）。要查这种列，写成带引号的标识符（掩码文本里已抹掉）
        var r = _guard.Validate("SELECT exec FROM t", Db(DatabaseType.Oracle));
        Assert.False(r.Allowed);
        Assert.Equal("只读环境不允许执行过程: FROM。Oracle 只读环境不开放过程调用，请改用查询语句", r.Reason);

        r = _guard.Validate("SELECT \"exec\" FROM t", Db(DatabaseType.Oracle));
        Assert.True(r.Allowed, r.Reason);
    }

    [Fact]
    public void WriteEnv_MidStatementProcCall_StillAllowed_PolicyUnchanged()
    {
        // 已确认的非目标：写环境语句中间的过程调用不单独校验（设计文档第 9 节第 8 条）。
        // 这条用例把现状钉住；用户若决定收口，改的就是它。
        var r = _guard.Validate("INSERT INTO t EXEC my_proc",
            BuildResolvedDatabase(DatabaseType.SqlServer, allowWrite: true));
        Assert.True(r.Allowed, r.Reason);
        Assert.Equal(StatementKind.Write, r.Kind);
    }

    [Theory]
    [InlineData("EXEC sp_help;2", "SP_HELP;2")]
    [InlineData("EXEC sp_help ;2", "SP_HELP;2")]
    [InlineData("EXEC sp_help; 2", "SP_HELP;2")]
    [InlineData("EXEC sp_help/* x */;2", "SP_HELP;2")]                 // 目标名与 ; 之间隔一段注释：对服务器来说与空白一样
    [InlineData("EXEC sp_help 'x';2", "SP_HELP;2")]                    // 不是合法的过程组写法，但下一条语句以数字开头同样是语法错误，一并拒绝
    [InlineData("EXEC master.dbo.sp_help;2", "MASTER.DBO.SP_HELP;2")]
    [InlineData("EXEC xp_readerrorlog;2", "XP_READERRORLOG;2")]
    [InlineData("SELECT 1; EXEC sp_help;2", "SP_HELP;2")]
    [InlineData("EXEC sp_help;2 AS LOGIN = 'sa'", "SP_HELP;2")]
    public void ReadOnly_SqlServer_ProcedureGroupMember_Blocked(string sql, string shownName)
    {
        // 过程组：EXEC proc;2 的 ;2 是模块名的一部分（同名过程的另一个成员，里面可以是任何代码），不是语句分隔符。
        // 写环境能建出这种成员（CREATE PROCEDURE sp_help;2 AS …），只读环境不能放行
        var r = _guard.Validate(sql, Db(DatabaseType.SqlServer));
        Assert.False(r.Allowed);
        Assert.Equal("SQL_BLOCKED", r.ErrorCode);
        Assert.StartsWith($"只读环境不允许执行过程组的成员: {shownName}（", r.Reason);
    }

    [Theory]
    [InlineData("EXEC sp_help;")]
    [InlineData("EXEC sp_help; EXEC sp_who")]
    [InlineData("EXEC sp_help; SELECT 1")]
    [InlineData("EXEC sp_help 'x'; EXEC sp_who 2")]
    [InlineData("EXEC xp_readerrorlog 0, 1, 2")]
    public void ReadOnly_SqlServer_SemicolonNotFollowedByNumber_StillAllowed(string sql)
    {
        // ; 后面不是数字：是语句分隔符，照常放行；参数里的数字不受影响
        var r = _guard.Validate(sql, Db(DatabaseType.SqlServer));
        Assert.True(r.Allowed, r.Reason);
    }

    [Theory]
    [InlineData("sp_help;2", "SP_HELP;2")]
    [InlineData("sp_help ;2", "SP_HELP;2")]
    [InlineData("sp_help/* x */;2", "SP_HELP;2")]
    [InlineData("sp_helptext;2", "SP_HELPTEXT;2")]
    [InlineData("sp_spaceused;2", "SP_SPACEUSED;2")]
    public void ReadOnly_SqlServer_BareProcNameProcedureGroup_Blocked(string sql, string shownName)
    {
        // 批的首条语句可以省略 EXEC、直接写过程名（首关键字白名单里有 sp_help 等 6 个）：
        // 这条路径没有 EXEC 关键字、走不到逐处校验，过程组写法要单独拦
        var r = _guard.Validate(sql, Db(DatabaseType.SqlServer));
        Assert.False(r.Allowed);
        Assert.Equal("SQL_BLOCKED", r.ErrorCode);
        Assert.StartsWith($"只读环境不允许执行过程组的成员: {shownName}（", r.Reason);
    }

    [Theory]
    [InlineData("sp_help AT lnk")]
    [InlineData("sp_help AS LOGIN = 'sa'")]
    public void ReadOnly_SqlServer_BareProcNameClause_Blocked(string sql)
    {
        // 省略 EXEC 的写法同样不许切换执行身份、转到链接服务器
        var r = _guard.Validate(sql, Db(DatabaseType.SqlServer));
        Assert.False(r.Allowed);
        Assert.Equal("SQL_BLOCKED", r.ErrorCode);
    }

    [Theory]
    [InlineData("sp_help")]
    [InlineData("sp_help 't'")]
    [InlineData("sp_columns 't'")]
    [InlineData("sp_help; SELECT 1")]
    public void ReadOnly_SqlServer_BareProcName_StillAllowed(string sql)
    {
        var r = _guard.Validate(sql, Db(DatabaseType.SqlServer));
        Assert.True(r.Allowed, r.Reason);
    }

    [Theory]
    [InlineData("EXEC xp_readerrorlog AT lnk", "XP_READERRORLOG")]
    [InlineData("EXEC sp_help AT DATA_SOURCE ds", "SP_HELP")]
    [InlineData("EXEC xp_readerrorlog 0, 1 AT lnk", "XP_READERRORLOG")]
    [InlineData("EXEC sp_help; EXEC sp_who AT lnk", "SP_WHO")]
    public void ReadOnly_SqlServer_AtLinkedServerClause_Blocked(string sql, string shownName)
    {
        // 现行 T-SQL 语法里 AT 链接服务器只跟在带括号的动态 SQL 后面；这里按防御处理，
        // 免得白名单里的过程被转到别的服务器上执行（旧版本引擎上这种写法的合法性没有核实）
        var r = _guard.Validate(sql, Db(DatabaseType.SqlServer));
        Assert.False(r.Allowed);
        Assert.Equal("SQL_BLOCKED", r.ErrorCode);
        Assert.StartsWith($"只读环境不允许在链接服务器上执行过程调用: {shownName}。只读环境只开放内置的只读诊断过程: ", r.Reason);
    }

    [Theory]
    [InlineData(DatabaseType.SqlServer, "SELECT 'EXEC xp_regread")]
    [InlineData(DatabaseType.SqlServer, "SELECT 1 /* EXEC xp_regread")]
    [InlineData(DatabaseType.SqlServer, "EXEC sp_help 'x AS OWNER")]
    [InlineData(DatabaseType.MySql, "SELECT 'a\\b'; CALL p()")]
    [InlineData(DatabaseType.PostgreSql, "SELECT 1; DO $$ BEGIN CALL p(); END")]
    public void ReadOnly_IncompleteScan_ProcCallDenial_EndsWithRawScanNote(DatabaseType type, string sql)
    {
        // 扫描不完整时按原文匹配，关键字可能只是字面量、注释里的字样：拒绝原因末尾带「已按原文整段检查」的说明，与黑名单的拒绝原因一致
        var r = _guard.Validate(sql, Db(type));
        Assert.False(r.Allowed);
        Assert.EndsWith("（SQL 里有扫描器拿不准的写法：未闭合的字符串或注释、字符串里带反斜杠、注释的结束位置不确定等，已按原文整段检查，注释和字符串里的字样同样会被拦）", r.Reason);
    }

    [Theory]
    [InlineData(DatabaseType.MySql, "SELECT 1; CALL", "MySql")]
    [InlineData(DatabaseType.PostgreSql, "SELECT 1; EXECUTE", "PostgreSql")]
    public void ReadOnly_OtherDialects_KeywordWithoutTarget_ReadableMessage(DatabaseType type, string sql, string typeName)
    {
        // 关键字后面没有过程名（语句到此结束）：消息里不留一个空的目标名
        var r = _guard.Validate(sql, Db(type));
        Assert.False(r.Allowed);
        Assert.Equal($"只读环境不允许出现过程调用关键字（关键字后面没有过程名）。{typeName} 只读环境不开放过程调用，请改用查询语句", r.Reason);
    }

    [Fact]
    public void ReadOnly_PostgreSql_ColumnNamedCallOrExecute_TreatedAsProcedureCall()
    {
        // 有意的过度拒绝：CALL / EXECUTE 在 PostgreSQL 里不是保留字，可以有同名列。校验只看关键字，一律拒绝；写成带引号的标识符即可
        var r = _guard.Validate("SELECT call FROM t", Db(DatabaseType.PostgreSql));
        Assert.False(r.Allowed);
        Assert.Equal("只读环境不允许执行过程: FROM。PostgreSql 只读环境不开放过程调用，请改用查询语句", r.Reason);

        r = _guard.Validate("SELECT execute FROM t", Db(DatabaseType.PostgreSql));
        Assert.False(r.Allowed);

        r = _guard.Validate("SELECT \"call\", \"execute\" FROM t", Db(DatabaseType.PostgreSql));
        Assert.True(r.Allowed, r.Reason);
    }

    [Fact]
    public void SqlServer_BareCallableFirstKeywords_AreReadOnlyDiagnosticProcs()
    {
        // 批的首条语句可以省略 EXEC 直接写过程名。首关键字白名单里能这样用的名字必须都在只读诊断过程里：
        // 否则那个名字走不到过程调用校验（没有 EXEC 关键字），过程组写法、切换执行身份、AT 子句都查不到
        string[] fixedKeywords = { "SELECT", "WITH", "EXEC", "EXECUTE", "DBCC" };
        var bareCallable = SqlGuard.SqlServerFirstKeywords.Where(keyword => !fixedKeywords.Contains(keyword)).ToList();

        Assert.NotEmpty(bareCallable);   // 一个都没有的话，下面这条断言就是空转
        Assert.All(bareCallable, keyword => Assert.True(SqlGuard.IsSqlServerReadOnlyProc(keyword), keyword));
    }

    [Fact]
    public void ReadOnly_SqlServer_LongNamesInDenial_AreShortened()
    {
        // SQL 没有长度上限：拒绝消息里的过程名、过程组号、首关键字最多显示 60 个字符，超出用省略号结尾
        string shownName = ("USP_" + new string('A', 300))[..59] + "…";
        var r = _guard.Validate("EXEC usp_" + new string('a', 300), Db(DatabaseType.SqlServer));
        Assert.False(r.Allowed);
        Assert.StartsWith("只读环境不允许执行: " + shownName + "。", r.Reason);

        string shownGroup = ("SP_HELP;" + new string('2', 300))[..59] + "…";
        r = _guard.Validate("EXEC sp_help;" + new string('2', 300), Db(DatabaseType.SqlServer));
        Assert.StartsWith("只读环境不允许执行过程组的成员: " + shownGroup + "（", r.Reason);
        r = _guard.Validate("sp_help;" + new string('2', 300), Db(DatabaseType.SqlServer));
        Assert.StartsWith("只读环境不允许执行过程组的成员: " + shownGroup + "（", r.Reason);

        // 首关键字白名单的拒绝消息里也显示首关键字（既有的写法，一并加上限）
        r = _guard.Validate(new string('x', 3000), Db(DatabaseType.SqlServer));
        Assert.StartsWith("不允许的语句类型: " + new string('X', 59) + "…（数据库类型 SqlServer ", r.Reason);
        Assert.True(r.Reason.Length < 200, $"消息长度 {r.Reason.Length}");
    }

    [Fact]
    public void IncompleteScan_FirstKeywordDenial_EndsWithRawScanNote()
    {
        // 扫描不完整时首关键字取自原文：语句以注释开头时首关键字会是注释的起始符。
        // 原因末尾带「已按原文整段检查」的说明，与黑名单、过程调用的拒绝原因一致
        var r = _guard.Validate("/* c */ SELECT 'unterminated", Db(DatabaseType.SqlServer));
        Assert.False(r.Allowed);
        Assert.StartsWith("不允许的语句类型: ", r.Reason);
        Assert.EndsWith("（SQL 里有扫描器拿不准的写法：未闭合的字符串或注释、字符串里带反斜杠、注释的结束位置不确定等，已按原文整段检查，注释和字符串里的字样同样会被拦）", r.Reason);
    }

    [Fact]
    public void ReadOnly_SqlServer_ManyProcCallsInOneStatement_ReturnsQuickly()
    {
        // 一句话里有很多处调用时，每一处各自向后扫到分号、各做一次「切换执行身份」的匹配会是平方级
        //（守卫对每条 SQL 都跑，SQL 没有长度上限）。同一句里的多处调用共用一份结论。
        // 时限定得宽：改前 20,000 处约 6 秒，改后在十几毫秒量级
        string sql = string.Concat(Enumerable.Repeat("EXEC xp_readerrorlog ", 20_000));
        var sw = System.Diagnostics.Stopwatch.StartNew();

        var r = _guard.Validate(sql, Db(DatabaseType.SqlServer));

        Assert.True(r.Allowed, r.Reason);
        Assert.True(sw.ElapsedMilliseconds < 2000, $"耗时 {sw.ElapsedMilliseconds}ms");
    }

    // ───────── 终审修复：扫描不完整时，在原文上按「注释当空白」补查 ─────────

    private const string RawScanNoteText = "（SQL 里有扫描器拿不准的写法：未闭合的字符串或注释、字符串里带反斜杠、注释的结束位置不确定等，已按原文整段检查，注释和字符串里的字样同样会被拦）";

    [Theory]
    [InlineData(DatabaseType.MySql, true, "UPDATE t SET a = 'a\\b'; DROP/* c */TABLE t_demo", "DROP TABLE")]
    [InlineData(DatabaseType.MySql, true, "UPDATE t SET a = 'a\\b'; DROP -- c\nTABLE t_demo", "DROP TABLE")]
    [InlineData(DatabaseType.MySql, true, "UPDATE t SET a='a\\b'; DROP /*! TABLE */ t_demo", "DROP TABLE")]
    [InlineData(DatabaseType.MySql, true, "UPDATE t SET a = 'a\\b'; DROP /*!50000 TABLE */ t_demo", "DROP TABLE")]
    [InlineData(DatabaseType.MySql, true, "UPDATE t SET a = 'a\\b'; DROP # c\nTABLE t_demo", "DROP TABLE")]
    [InlineData(DatabaseType.MySql, true, "UPDATE t SET a = 'a\\b'; DROP --\tc\nTABLE t_demo", "DROP TABLE")]
    // 注释符在字符串里：不能先把注释抹掉再找（那样同一行后面的真代码会跟着被抹掉），只能从一个词的后面就地往后跳
    [InlineData(DatabaseType.MySql, true, "SELECT 'a--b\\b'; DROP/* c */TABLE t_demo", "DROP TABLE")]
    [InlineData(DatabaseType.MySql, true, "UPDATE t SET a = 'a\\b'; CREATE/* c */USER u", "CREATE USER")]
    [InlineData(DatabaseType.MySql, false, "SELECT 'a\\b'; LOAD/* c */DATA INFILE '/etc/passwd' INTO TABLE t", "LOAD DATA")]
    [InlineData(DatabaseType.MySql, false, "SELECT 'a\\b'; LOAD -- c\nDATA INFILE '/etc/passwd' INTO TABLE t", "LOAD DATA")]
    [InlineData(DatabaseType.PostgreSql, true, "INSERT INTO t VALUES ('a\\b'); DROP/* c */TABLE t_demo", "DROP TABLE")]
    // PostgreSQL、SQL Server 的块注释嵌套：外层注释里还有一对 /* */ 时，按不嵌套读会停在外层注释中间
    [InlineData(DatabaseType.PostgreSql, true, "INSERT INTO t VALUES ('a\\b'); DROP /* x /* y */ z' */ TABLE t_demo", "DROP TABLE")]
    [InlineData(DatabaseType.PostgreSql, true, "INSERT INTO t VALUES ('a\\b'); DROP -- c\r\nTABLE t_demo", "DROP TABLE")]
    [InlineData(DatabaseType.PostgreSql, true, "INSERT INTO t VALUES ('a\\b'); REFRESH/* c */MATERIALIZED/* c */VIEW v", "REFRESH MATERIALIZED VIEW")]
    [InlineData(DatabaseType.PostgreSql, false, "SELECT 'a\\b'; REFRESH/* c */MATERIALIZED VIEW v", "REFRESH MATERIALIZED VIEW")]
    [InlineData(DatabaseType.PostgreSql, false, "SELECT 'a\\b'; REFRESH /* a /* b */ c */ MATERIALIZED VIEW v", "REFRESH MATERIALIZED VIEW")]
    [InlineData(DatabaseType.Oracle, true, "UPDATE t SET a = 1 /* a /* b */; DROP/* c */TABLE t_demo", "DROP TABLE")]
    // Oracle 嵌不嵌套、单独的 \r 结不结束行注释都没有依据：四种读法都要查到
    [InlineData(DatabaseType.Oracle, true, "UPDATE t SET a = 1 /* a /* b */; DROP /* x /* y */ z' */ TABLE t_demo", "DROP TABLE")]
    [InlineData(DatabaseType.Oracle, true, "UPDATE t SET a = 1 /* a /* b */; DROP -- c\rTABLE t_demo", "DROP TABLE")]
    [InlineData(DatabaseType.Oracle, true, "UPDATE t SET a = 1 /* a /* b */; ALTER/* c */SYSTEM CHECKPOINT", "ALTER SYSTEM")]
    [InlineData(DatabaseType.SqlServer, true, "UPDATE t SET a = 1 -- c\r; DROP/* c */TABLE t_demo", "DROP TABLE")]
    [InlineData(DatabaseType.SqlServer, true, "UPDATE t SET a = 1 -- c\u2028\n; DROP /* x /* y */ z' */ TABLE t_demo", "DROP TABLE")]
    // 单独的 \r 结不结束行注释没有依据：按「不结束」读，注释要越过 \r 一直到 \n
    [InlineData(DatabaseType.SqlServer, true, "UPDATE t SET a = 1 -- c\u2028\n; DROP -- c\r'junk'\nTABLE t_demo", "DROP TABLE")]
    // MySQL 的 -- 后面是不换行空格：算不算注释取决于连接字符集。按「算注释」读，TABLE 在注释后面、与 DROP 只隔着空白和注释
    [InlineData(DatabaseType.MySql, true, "UPDATE t SET a = 'a\\b'; DROP --\u00A0c\nTABLE t_demo", "DROP TABLE")]
    // 第一个 DROP 在字符串里，它后面的 -- 只是字符串里的字样：同一行后面真正的 DROP 必须照样查到，不能因为看过前一个就跳过
    [InlineData(DatabaseType.SqlServer, true, "UPDATE t SET a = 1 -- c\r; SELECT 'x DROP -- y' , 1; DROP/* c */TABLE t_demo", "DROP TABLE")]
    [InlineData(DatabaseType.SqlServer, true, "UPDATE t SET a = 1 -- c\r; SELECT 'x DROP -- y' , 1; ALTER/* c */DATABASE mydb SET SINGLE_USER", "ALTER DATABASE")]
    [InlineData(DatabaseType.SqlServer, true, "UPDATE t SET a = 1 -- c\u2028\n; ALTER/* c */DATABASE mydb SET SINGLE_USER", "ALTER DATABASE")]
    [InlineData(DatabaseType.SqlServer, true, "UPDATE t SET a = 1 -- c\u2028\n; PURGE/* c */BINARY/* c */LOGS", "PURGE BINARY LOGS")]
    public void IncompleteScan_KeywordSplitByComment_Blocked(DatabaseType type, bool allowWrite, string sql, string keyword)
    {
        // 扫描不完整时黑名单按原文检查，注释原样留着。服务器把注释当空白：DROP/* c */TABLE 就是 DROP TABLE，
        // 在原文上按 \s+ 却对不上（改前正则去注释之后能拦，是 B 组引入的回归）。原文上没命中的多词关键字再按「注释当空白」找一遍
        var r = _guard.Validate(sql, BuildResolvedDatabase(type, allowWrite));

        Assert.False(r.Allowed, sql);
        Assert.StartsWith("SQL 包含被阻止的关键字: " + keyword, r.Reason);
        Assert.EndsWith(RawScanNoteText, r.Reason);
    }

    [Fact]
    public void IncompleteScan_KeywordSplitByComment_SecondPass_Blocked()
    {
        // 带版本号的可执行注释按「整段被丢弃」读：DROP 与 /* c */ 之间的可执行注释没了，剩下 DROP /* c */ TABLE。
        // 第二遍的文本自己也扫描不完整（'a\b'），原因里带「按原文整段检查」的说明；原因里已有这句说明时不再叠加括号里的那种说明
        var r = _guard.Validate("UPDATE t SET a='a\\b'; DROP /*!99999 x */ /* c */ TABLE t_demo", BuildResolvedDatabase(DatabaseType.MySql, true));

        Assert.Equal("SQL 包含被阻止的关键字: DROP TABLE" + RawScanNoteText, r.Reason);
    }

    [Theory]
    [InlineData(DatabaseType.MySql, true, "UPDATE t SET a = 1 /* todo: drop the old table later */ WHERE path = 'C:\\x'")]
    [InlineData(DatabaseType.MySql, true, "UPDATE t SET a = 'a\\b' -- set a\nWHERE id = 1")]
    // 注释里的 TABLE 不算与 DROP 相邻（服务器读成 DROP x，是语法错误）
    [InlineData(DatabaseType.MySql, true, "UPDATE t SET a = 'a\\b'; DROP /* TABLE */ x")]
    [InlineData(DatabaseType.SqlServer, true, "UPDATE t SET a = 1 -- c\u2028\n; DROP /* TABLE */ x")]
    [InlineData(DatabaseType.MySql, false, "SELECT a /* note: path */ FROM t WHERE path = 'C:\\x'")]
    [InlineData(DatabaseType.Oracle, true, "UPDATE t SET a = 1 /* a /* b */ WHERE id = 1")]
    // PostgreSQL 的块注释嵌套：REFRESH 整个在一没闭合的注释里，服务器读成只有前面一句（没闭合的注释本身会报错）
    [InlineData(DatabaseType.PostgreSql, false, "SELECT 'a\\b'; REFRESH /* a /* b */ MATERIALIZED VIEW v")]
    public void IncompleteScan_CommentSupplement_OnlyWordsSeparatedByWhitespaceOrCommentCount(DatabaseType type, bool allowWrite, string sql)
    {
        // 补查找的是「相邻两词之间只隔着空白或注释」。注释里的词与别的词隔着的不是空白和注释时不算，正常的 SQL 照常放行
        var r = _guard.Validate(sql, BuildResolvedDatabase(type, allowWrite));

        Assert.True(r.Allowed, r.Reason);
    }

    [Theory]
    [InlineData(DatabaseType.SqlServer, "UPDATE t SET a = 1 -- c\u2028\n; SELECT 1 /* ; */ INTO t_new")]
    [InlineData(DatabaseType.SqlServer, "UPDATE t SET a = 1 -- c\u2028\n; SELECT a /* ; */ , b INTO t_new FROM t")]
    [InlineData(DatabaseType.SqlServer, "UPDATE t SET a = 1 -- c\u2028\n; SELECT a /* INSERT */ , b INTO t_new FROM t")]
    [InlineData(DatabaseType.SqlServer, "UPDATE t SET a = 1 -- c\r; SELECT 'a/*;*/b' , c INTO t_new FROM t")]
    // 字符串、带引号的标识符里的分号和写动词也不是代码。改前原文路径上不认字符串，这几种写法能绕过 SELECT INTO
    [InlineData(DatabaseType.SqlServer, "UPDATE t SET a = 1 -- c\u2028\n; SELECT 'a;b' , c INTO t_new FROM t")]
    [InlineData(DatabaseType.SqlServer, "UPDATE t SET a = 1 -- c\u2028\n; SELECT 'INSERT' , c INTO t_new FROM t")]
    [InlineData(DatabaseType.SqlServer, "UPDATE t SET a = 1 -- c\u2028\n; SELECT [INSERT] , c INTO t_new FROM t")]
    [InlineData(DatabaseType.PostgreSql, "INSERT INTO t VALUES ('a\\b'); SELECT $$INSERT;$$ , c INTO t_new")]
    // 反斜杠算转义（MySQL 默认）：\' 不结束字符串；不算转义的读法下 b 是代码，也不隔断
    [InlineData(DatabaseType.MySql, "UPDATE t SET a = 'C:\\x'; SELECT 'it\\'s' , c INTO OUTFILE '/tmp/f'")]
    // 一条 SQL 里混着两种字符串。PostgreSQL 默认设置（standard_conforming_strings on）下 E'…' 一定转义、'…' 不转义；
    // MySQL 开 ANSI_QUOTES 时双引号是标识符、反斜杠不转义，'…' 照常转义。读法要一种读法对应服务器的一种设置：
    // 只按「全算 / 全不算转义」读，这两种写法两种读法都会把字符串里的分号当成真的
    [InlineData(DatabaseType.PostgreSql, "INSERT INTO t VALUES ('a\\b'); SELECT E'a\\';x' , 'b\\' , 'y;z' INTO t_new")]
    [InlineData(DatabaseType.MySql, "UPDATE t SET a = 'C:\\x'; SELECT \"a\\\" , \"p;q\" , 'c\\'' , 'y;z' INTO OUTFILE '/tmp/f'")]
    public void IncompleteScan_SelectInto_SemicolonOrWriteVerbInsideCommentOrLiteral_IsNotABreak(DatabaseType type, string sql)
    {
        // SELECT INTO 的判定是「SELECT 之后、同一句里、中间没有别的写动词，就遇到了 INTO」。原文路径上注释、字符串原样留着，
        // 里面的分号和写动词被当成了隔断。它们在注释、字符串里时不该隔断（服务器读成 SELECT 1 INTO t_new，会建表）
        var r = _guard.Validate(sql, BuildResolvedDatabase(type, true));

        Assert.False(r.Allowed, sql);
        Assert.Equal("SQL 包含被阻止的关键字: SELECT INTO" + RawScanNoteText, r.Reason);
    }

    [Theory]
    [InlineData(DatabaseType.SqlServer, "UPDATE t SET a = 1 -- c\u2028\n; SELECT a /* ; */ FROM t")]
    // 分号、写动词是真代码时照常隔断：后面一条 INSERT 里的 INTO 不会算成 SELECT INTO
    [InlineData(DatabaseType.SqlServer, "UPDATE t SET a = 1 -- c\u2028\n; SELECT a FROM t; INSERT INTO t VALUES (1)")]
    [InlineData(DatabaseType.SqlServer, "UPDATE t SET a = 1 -- c\u2028\n; SELECT 'a' INSERT INTO t VALUES (1)")]
    public void IncompleteScan_SelectInto_RealBreakOrNoInto_StillNotMatched(DatabaseType type, string sql)
    {
        var r = _guard.Validate(sql, BuildResolvedDatabase(type, true));

        Assert.True(r.Allowed, r.Reason);
    }

    [Fact]
    public void IncompleteScan_CustomMultiWordKeywordSplitByComment_Blocked()
    {
        // 配置里自定义的多词关键字与内置的同理
        var db = BuildResolvedDatabase(DatabaseType.MySql, true)
            with { DisabledKeywords = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "TRUNCATE TABLE" } };

        var r = _guard.Validate("UPDATE t SET a = 'a\\b'; TRUNCATE/* c */TABLE t_demo", db);

        Assert.False(r.Allowed);
        Assert.Equal("SQL 包含被阻止的关键字: TRUNCATE TABLE" + RawScanNoteText, r.Reason);
    }

    [Fact]
    public void IncompleteScan_SupplementHits_AreOrderedByTheirPlaceInTheSql()
    {
        // 原文上的补查是在没归一空白的原文上找的，命中的位置要换算到空白归一后的文本里：拒绝消息里的关键字仍按在 SQL 里的先后排。
        // 不换算的话，这一条里 SELECT INTO 的位置（原文下标）比排在它后面的 DROP TABLE（归一后的下标）还大，先后就反了
        string sql = "UPDATE t SET a = 1 -- c\u2028\n; " + new string(' ', 200) + "SELECT a /* ; */ INTO t_new; DROP TABLE t";

        var r = _guard.Validate(sql, BuildResolvedDatabase(DatabaseType.SqlServer, true));

        Assert.Equal("SQL 包含被阻止的关键字: SELECT INTO、DROP TABLE" + RawScanNoteText, r.Reason);
    }

    [Theory]
    [InlineData("EXEC sp_help -- c\r;2")]
    [InlineData("sp_help -- c\r;2")]
    // 行注释里有 U+2028：服务器不把它当换行，注释到 \n 才结束，;2 紧跟在后面——不取决于单独的 \r 结不结束行注释
    [InlineData("EXEC sp_help --\u2028c\n;2")]
    [InlineData("sp_help --\u2028c\n;2")]
    // 字符串里的 --：不能先把注释抹掉再找（那样第二处调用会被当成注释抹掉）
    [InlineData("EXEC sp_help 'a--b'; EXEC sp_help -- c\r;2")]
    [InlineData("EXEC sp_who -- c\r; EXEC sp_help /* c */;2")]
    public void ReadOnly_SqlServer_IncompleteScan_ProcedureGroupAfterComment_Blocked(string sql)
    {
        // 扫描不完整时过程调用校验看的是空白归一后的原文，注释原样留着：过程名与 ;2 之间隔着注释时对不上过程组。
        // 再对转成大写的原文（行注释到哪里结束还在）按每种读法查一遍
        var r = _guard.Validate(sql, Db(DatabaseType.SqlServer));

        Assert.False(r.Allowed, sql);
        Assert.StartsWith("只读环境不允许执行过程组的成员: SP_HELP;2（", r.Reason);
        Assert.EndsWith(RawScanNoteText, r.Reason);
    }

    [Fact]
    public void ReadOnly_SqlServer_IncompleteScan_CommentAfterProc_NoGroup_StillAllowed()
    {
        var r = _guard.Validate("EXEC sp_help 't' -- c\r; SELECT 1", Db(DatabaseType.SqlServer));

        Assert.True(r.Allowed, r.Reason);
    }

    [Theory]
    [InlineData("SELECT query_to_xml('DROP TABLE t_demo', true, true, '')")]
    [InlineData("SELECT query_to_xmlschema('DROP TABLE t_demo', true, true, '')")]
    [InlineData("SELECT query_to_xml_and_xmlschema('DROP TABLE t_demo', true, true, '')")]
    [InlineData("SELECT pg_catalog.query_to_xml('DROP TABLE t_demo', true, true, '')")]
    [InlineData("SELECT \"query_to_xml\"('DROP TABLE t_demo', true, true, '')")]
    [InlineData("SELECT pg_background_launch('DROP TABLE t_demo')")]
    [InlineData("SELECT pg_background_exec(1, 'DROP TABLE t_demo')")]
    public void PassthroughConstruct_PostgreSql_XmlQueryFunctions_LiteralIsScanned(string sql)
    {
        // PostgreSQL 自带的 SQL/XML 映射函数执行参数里的查询文本，不需要扩展、没有额外权限要求：
        // 改前不在名单里，只读环境一条普通 SELECT 就能让服务器执行任意 SQL
        var r = _guard.Validate(sql, Db(DatabaseType.PostgreSql));

        Assert.False(r.Allowed, sql);
        Assert.Equal("SQL 包含被阻止的关键字: DROP", r.Reason);
    }

    [Theory]
    [InlineData("SELECT cron . schedule('job', 'DROP TABLE t_demo')")]
    [InlineData("SELECT cron .schedule('job', 'DROP TABLE t_demo')")]
    [InlineData("SELECT cron. schedule('job', 'DROP TABLE t_demo')")]
    [InlineData("SELECT \"cron\".\"schedule\"('job', 'DROP TABLE t_demo')")]
    public void PassthroughConstruct_CronSchedule_WhitespaceAroundDot_LiteralIsScanned(string sql)
    {
        // pg_cron 的 cron.schedule：点号两侧的空白、引号不影响它是什么函数
        var r = _guard.Validate(sql, Db(DatabaseType.PostgreSql));

        Assert.False(r.Allowed, sql);
        Assert.Equal("SQL 包含被阻止的关键字: DROP", r.Reason);
    }

    [Fact]
    public void LongNamesInDenial_ClauseAndDbccMessages_AreShortened()
    {
        // SQL 没有长度上限：切换执行身份、AT 子句两条消息里的过程名，以及 DBCC 子命令名，也最多显示 60 个字符
        string shown = new string('A', 59) + "…";

        var r = _guard.Validate("EXEC " + new string('a', 300) + ".sp_help EXECUTE AS LOGIN = 'x'", Db(DatabaseType.SqlServer));
        Assert.StartsWith("只读环境不允许在过程调用里切换执行身份: " + shown + "。", r.Reason);
        Assert.True(r.Reason.Length < 400, $"消息长度 {r.Reason.Length}");

        r = _guard.Validate("EXEC " + new string('a', 300) + ".sp_help AT LinkedServer", Db(DatabaseType.SqlServer));
        Assert.StartsWith("只读环境不允许在链接服务器上执行过程调用: " + shown + "。", r.Reason);
        Assert.True(r.Reason.Length < 400, $"消息长度 {r.Reason.Length}");

        r = _guard.Validate("DBCC " + new string('x', 300) + "(mydb)", Db(DatabaseType.SqlServer));
        Assert.StartsWith("不允许的 DBCC 子命令: " + new string('X', 59) + "…（仅允许只读诊断子命令）", r.Reason);
        Assert.True(r.Reason.Length < 200, $"消息长度 {r.Reason.Length}");
    }

    [Fact]
    public void SelectInto_ManySubqueries_ReturnsQuickly()
    {
        // SELECT INTO 的判定原先是「每遇到一个 SELECT 就向后扫到 INTO 或分号」的正则，子查询很多时是平方级：
        // 6400 层（172KB、12,800 个 SELECT）实测 59 秒，而且「一次报出全部命中」之后，已经有别的关键字命中的 SQL 也要把它跑完。
        // 守卫不观察取消、也不在并发闸门之内，这段时间取消不了、限不了流。换成线性判定
        string nested = string.Concat(Enumerable.Repeat("SELECT (SELECT c FROM t) + ", 6400)) + "1";
        var sw = System.Diagnostics.Stopwatch.StartNew();

        var denied = _guard.Validate("DROP TABLE t; " + nested, BuildResolvedDatabase(DatabaseType.SqlServer, true));
        var allowed = _guard.Validate(nested, BuildResolvedDatabase(DatabaseType.SqlServer, true));

        sw.Stop();
        Assert.Equal("SQL 包含被阻止的关键字: DROP TABLE", denied.Reason);
        Assert.True(allowed.Allowed, allowed.Reason);
        Assert.True(sw.ElapsedMilliseconds < 3000, $"耗时 {sw.ElapsedMilliseconds}ms");
    }

    [Fact]
    public void IncompleteScan_CommentSupplement_IsLinear()
    {
        // 扫描不完整不需要刻意构造（字符串里一个反斜杠就够），补查对每条这样的 SQL 都会跑，而 SQL 没有长度上限：
        // 很多处短语的第一个词、一长串注释、Oracle 的四种读法、没闭合的大注释、很多个带反斜杠的字符串，都要在线性时间内返回
        var cases = new (DatabaseType Type, string Sql)[]
        {
            (DatabaseType.SqlServer, "UPDATE t SET a = 1 -- c\u2028\n; " + string.Concat(Enumerable.Repeat("DROP/*a*/", 50_000)) + " x"),
            (DatabaseType.SqlServer, "UPDATE t SET a = 1 -- c\u2028\n; DROP " + string.Concat(Enumerable.Repeat("/*a*/", 50_000))),
            (DatabaseType.Oracle, "INSERT INTO t VALUES ('a\\b'); " + string.Concat(Enumerable.Repeat("DROP -- c\r", 30_000)) + "TABLE t_demo"),
            (DatabaseType.SqlServer, "UPDATE t SET a = 1 -- c\u2028\n; SELECT " + string.Concat(Enumerable.Repeat("/* a ", 20_000)) + " x INTO t"),
            (DatabaseType.Oracle, "INSERT INTO t VALUES ('a\\b'); SELECT " + string.Concat(Enumerable.Repeat("/* a ", 20_000)) + " x INTO t"),
            (DatabaseType.MySql, "UPDATE t SET a = 'C:\\x'; SELECT " + string.Concat(Enumerable.Repeat("'it\\'s', ", 20_000)) + " c INTO OUTFILE '/tmp/f'"),
            (DatabaseType.PostgreSql, "INSERT INTO t VALUES ('a\\b'); SELECT " + string.Concat(Enumerable.Repeat("$$x$$, ", 20_000)) + " c INTO t_new"),
            // 字符串里套着很多层块注释，每一层里都有一个 DROP：每一次出现都查，查的是算好的表
            (DatabaseType.SqlServer, "UPDATE t SET a = 1 -- c\u2028\n; SELECT '"
                + string.Concat(Enumerable.Repeat("DROP /*", 10_000)) + string.Concat(Enumerable.Repeat(" */", 10_000)) + "' x"),
        };

        foreach (var (type, sql) in cases)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            _guard.Validate(sql, BuildResolvedDatabase(type, true));
            sw.Stop();
            Assert.True(sw.ElapsedMilliseconds < 2000, $"{sw.ElapsedMilliseconds}ms，{sql.Length} 个字符: [{sql[..60]}…]");
        }
    }

    // ───────── 终审修复：SELECT INTO 的线性判定与短语匹配，拿被取代的正则、拿穷举做对照 ─────────

    private static readonly Regex FormerSelectIntoPattern = new(
        @"\bSELECT\b(?:(?!\b(?:INSERT|UPDATE|DELETE|MERGE|REPLACE|CREATE|ALTER|DROP)\b)[^;])*?\bINTO\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static string RandomText(Random random, string[] alphabet, int maxParts)
    {
        var parts = new string[random.Next(1, maxParts + 1)];
        for (int k = 0; k < parts.Length; k++)
        {
            parts[k] = alphabet[random.Next(alphabet.Length)];
        }

        return string.Concat(parts).ToUpperInvariant();
    }

    [Fact]
    public void SelectInto_LinearDecision_AgreesWithFormerRegex()
    {
        // 没有注释的文本上，线性判定与原正则必须同真同假：拿原正则在一批固定写法和随机输入上对照。
        // 单词字符的判断（IsWordChar）是照着正则的 \w 写的：增补平面的字母（代理对）、罗马数字这类「字母数字」都不是 \w，两边要一致
        string[] fixedCases =
        {
            "SELECT * INTO newt FROM t", "SELECT a, b INTO t2 FROM t1", "INSERT INTO t VALUES (1)", "SELECT * FROM inserted",
            "SELECT 1", "SELECT '; ' INTO t", "SELECT (SELECT c FROM t) AS x", "XSELECT INTO", "SELECT INTOX", "1SELECT INTO",
            "SELECT é INTO", "SELECT\u0301 INTO", "@SELECT INTO", "_SELECT INTO", "WITH x AS (SELECT 1) SELECT * INTO y FROM x",
            "SELECT a FROM t; SELECT b INTO c FROM t", "DROP TABLE t; SELECT 1 INTO x", "SELECT REPLACE(a, 'x', 'y') INTO z FROM t",
            "SELECT 'INSERT' a, b INTO t", "SELECT COMMENT INTO t", "SELECT a INSERT INTO t", "SELECT INTO;SELECT INTO",
            "SELECT\U00010300 INTO", "SELECTⅧ INTO", "SELECT a INSERT\U00010300 INTO t", "SELECT a INSERTⅧ INTO t", "SELECT‿INTO",
        };
        string[] alphabet =
        {
            "SELECT", "INTO", "INSERT", "UPDATE", "DELETE", "MERGE", "REPLACE", "CREATE", "ALTER", "DROP", "X", ";", " ", "(", ")",
            ",", "1", "@", "_", "\t", "SELECTX", "XSELECT", "INTO1", "INT", "select", "into", "É", "\u0301", "\U00010300", "Ⅷ", "‿",
        };
        Random random = new(20261210);

        foreach (string sql in fixedCases)
        {
            Check(sql.ToUpperInvariant());
        }

        for (int round = 0; round < 30_000; round++)
        {
            Check(RandomText(random, alphabet, 13));
        }

        static void Check(string text)
        {
            bool expected = FormerSelectIntoPattern.IsMatch(text);
            bool actual = SqlGuard.ContainsSelectInto(text, null) >= 0;
            Assert.True(expected == actual, $"正则 {expected}，线性判定 {actual}: [{text}]");
        }
    }

    [Fact]
    public void SelectInto_RawPath_FindsWhatAnyLexicalReadingShows()
    {
        // 原文路径上的判定：按某一种读法把注释、字符串换成空白之后跑原正则能找到的 SELECT INTO，线性判定必须也能找到——
        // 读法里总有一种是服务器实际的那种。它还会找到被别的读法抹掉的那种，所以是单向包含，不是相等
        string[] alphabet = { "SELECT", "INTO", "INSERT", ";", " ", "/*", "*/", "--", "\r", "\n", "#", "'", "\"", "\\", "x", "DROP" };
        Random random = new(20261211);

        foreach (DatabaseType type in new[] { DatabaseType.SqlServer, DatabaseType.Oracle, DatabaseType.PostgreSql, DatabaseType.MySql })
        {
            for (int round = 0; round < 8_000; round++)
            {
                string text = RandomText(random, alphabet, 13);
                foreach (LexicalReading reading in SqlTextMasker.LexicalReadings(type))
                {
                    string blanked = SqlTextMasker.StripCommentsAndLiterals(text, type, reading);
                    bool shown = FormerSelectIntoPattern.IsMatch(blanked);
                    bool found = SqlGuard.ContainsSelectInto(text, blanked) >= 0;
                    Assert.True(!shown || found, $"按读法 {reading} 有、线性判定没找到: [{text}]");
                }
            }
        }
    }

    /// <summary>穷举版的「是不是全是空白和注释」：逐字符递归，不看性能，只用来说明应当得到什么结果。</summary>
    private static bool GapOracle(string text, int from, int to, DatabaseType type, CommentReading reading)
    {
        if (from == to)
        {
            return true;
        }

        if (from > to)
        {
            return false;
        }

        if (char.IsWhiteSpace(text[from]))
        {
            return GapOracle(text, from + 1, to, type, reading);
        }

        int end = SqlTextMasker.CommentEnd(text, from, type, reading);
        return end > from && end <= to && GapOracle(text, end, to, type, reading);
    }

    private static bool PhraseOracle(string text, string[] words, int next, int from, DatabaseType type, CommentReading reading) =>
        next == words.Length || Regex.Matches(text, $@"\b{words[next]}\b", RegexOptions.CultureInvariant).Any(m =>
            m.Index >= from && GapOracle(text, from, m.Index, type, reading)
            && PhraseOracle(text, words, next + 1, m.Index + words[next].Length, type, reading));

    private static bool PhraseOracle(string text, string[] words, DatabaseType type, CommentReading reading) =>
        Regex.Matches(text, $@"\b{words[0]}\b", RegexOptions.CultureInvariant).Any(m =>
            PhraseOracle(text, words, 1, m.Index + words[0].Length, type, reading));

    [Fact]
    public void ContainsPhrase_AgreesWithExhaustiveSearch()
    {
        // 短语匹配是「第一个词的每一次出现都看：从它后面就地往后跳过空白和注释，下一个词在不在那儿」，跳到哪儿查的是一次算好的表。
        // 结果必须与穷举完全相同：任意两处出现之间逐字符递归地判断「是不是全是空白和注释」，每个词、每种读法、每个方言都对得上
        string[][] alphabets =
        {
            new[] { "DROP", "TABLE", "/*", "*/", "--", "#", "\r", "\n", " ", "x", "'", "\"", ".", "!", "DROPX", "XDROP", "TABLE1" },
            new[] { "A", "B", "/*", "*/", "--", "\r", "\n", " ", "x" },
        };
        string[][] phrases = { new[] { "DROP", "TABLE" }, new[] { "DROP", "DROP", "TABLE" }, new[] { "A", "B", "A" }, new[] { "A", "A" } };
        Random random = new(20261212);
        int checkedReadings = 0;

        foreach (DatabaseType type in new[] { DatabaseType.SqlServer, DatabaseType.Oracle, DatabaseType.PostgreSql, DatabaseType.MySql })
        {
            for (int round = 0; round < 4_000; round++)
            {
                string text = RandomText(random, alphabets[round % 2], 13);
                foreach (string[] words in phrases)
                {
                    foreach (CommentReading reading in SqlTextMasker.Readings(type))
                    {
                        bool expected = PhraseOracle(text, words, type, reading);
                        bool actual = SqlGuard.ContainsPhrase(text, words, SqlTextMasker.CommentSkipTable(text, type, reading)) >= 0;
                        Assert.True(expected == actual, $"穷举 {expected}，实现 {actual}（{type}，{reading}）: [{text}]");
                        checkedReadings++;
                    }
                }
            }
        }

        Assert.True(checkedReadings > 100_000, $"只对照了 {checkedReadings} 次");   // 随机输入没覆盖到读法的话，上面的断言就是空转
    }
}
