using McpDbTools.Server.Database;
using DatabaseType = McpDbTools.Server.Configuration.DatabaseType;
using static McpDbTools.Tests.TestSupport;

namespace McpDbTools.Tests;

/// <summary>
/// 环境探测语句组与解析测试：组名/顺序/必需性、各方言 SQL 关键片段，以及把各组首行结果
/// 解析为扁平字段的归一化规则（设计文档 5.1 / 7.2–7.5）。
/// </summary>
public class EnvironmentProbeDialectsTests
{
    // ───────── 语句组 ─────────

    [Fact]
    public void Groups_SqlServer_SingleRequiredCoreGroup()
    {
        ProbeGroup group = Assert.Single(EnvironmentProbeDialects.Groups(DatabaseType.SqlServer));
        Assert.Equal("core", group.Name);
        Assert.True(group.Required);
        string sql = Assert.Single(group.SqlVariants);
        Assert.Contains("is_read_committed_snapshot_on", sql);
        Assert.Contains("sys.dm_exec_sessions", sql);
    }

    [Fact]
    public void Groups_MySql_CoreRequired_IsoTwoVariants_GrantsOptional()
    {
        IReadOnlyList<ProbeGroup> groups = EnvironmentProbeDialects.Groups(DatabaseType.MySql);
        Assert.Equal(new[] { "core", "iso", "grants" }, groups.Select(g => g.Name));
        Assert.True(groups[0].Required);
        Assert.False(groups[1].Required);
        Assert.False(groups[2].Required);
        Assert.Single(groups[0].SqlVariants);
        Assert.Collection(
            groups[1].SqlVariants,
            variant => Assert.Contains("@@session.transaction_isolation", variant),
            variant => Assert.Contains("@@session.tx_isolation", variant));
        Assert.Single(groups[2].SqlVariants);
    }

    [Fact]
    public void Groups_Oracle_FourGroupsOnlyCoreRequired()
    {
        IReadOnlyList<ProbeGroup> groups = EnvironmentProbeDialects.Groups(DatabaseType.Oracle);
        Assert.Equal(new[] { "core", "role", "instance", "grants" }, groups.Select(g => g.Name));
        Assert.True(groups[0].Required);
        Assert.All(groups.Skip(1), group => Assert.False(group.Required));
    }

    [Fact]
    public void Groups_PostgreSql_SingleRequiredCoreGroup()
    {
        ProbeGroup group = Assert.Single(EnvironmentProbeDialects.Groups(DatabaseType.PostgreSql));
        Assert.Equal("core", group.Name);
        Assert.True(group.Required);
        string sql = Assert.Single(group.SqlVariants);
        Assert.Contains("pg_is_in_recovery()", sql);
        Assert.Contains("current_setting('transaction_isolation')", sql);
    }

    [Theory]
    [InlineData(DatabaseType.SqlServer, 1)]
    [InlineData(DatabaseType.MySql, 4)]
    [InlineData(DatabaseType.Oracle, 4)]
    [InlineData(DatabaseType.PostgreSql, 1)]
    public void Groups_SqlSafetyInvariants(DatabaseType type, int expectedVariants)
    {
        // 设计文档第 9 节的硬约束：程序内常量、普通 SELECT、无锁提示、无 SET、无 DML/DDL、无多语句（B9）
        IReadOnlyList<ProbeGroup> groups = EnvironmentProbeDialects.Groups(type);
        Assert.Equal(expectedVariants, groups.Sum(group => group.SqlVariants.Count));

        foreach (string sql in groups.SelectMany(group => group.SqlVariants))
        {
            string trimmed = sql.Trim();
            Assert.StartsWith("SELECT", trimmed, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("NOLOCK", trimmed, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("WITH (", trimmed, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotMatch(@"(?i)\bSET\b", trimmed);
            Assert.DoesNotMatch(
                @"(?i)\b(INSERT|UPDATE|DELETE|MERGE|DROP|ALTER|CREATE|TRUNCATE|GRANT|REVOKE)\b", trimmed);
            Assert.DoesNotContain(';', trimmed);
        }
    }

    // ───────── SQL Server ─────────

    [Fact]
    public void Parse_SqlServer_OnSensitiveSysadmin()
    {
        QueryResult core = Result(
            new[] { "ver", "rcsi", "snap", "ro", "coll", "iso", "dbowner", "sysadmin", "tz" },
            "13.0.1601.5", true, "ON", false, "Chinese_PRC_CI_AS", (short)2, (int)1, (int)1, "+08:00");

        IReadOnlyDictionary<string, string> facts = EnvironmentProbeDialects.Parse(
            DatabaseType.SqlServer, Succeeded(("core", core)));

        AssertFacts(
            FactsOf(
                ("ver", "13.0.1601.5"),
                ("iso", "READ_COMMITTED"),
                ("rcsi", "on"),
                ("snapshot", "on"),
                ("ro", "n"),
                ("priv", "sysadmin"),
                ("cs", "n"),
                ("tz", "+08:00")),
            facts);
    }

    [Fact]
    public void Parse_SqlServer_OffSensitiveNormal()
    {
        QueryResult core = Result(
            new[] { "ver", "rcsi", "snap", "ro", "coll", "iso", "dbowner", "sysadmin", "tz" },
            "13.0.1601.5", false, "OFF", true, "Latin1_General_BIN2", (short)1, 0, 0, "+08:00");

        IReadOnlyDictionary<string, string> facts = EnvironmentProbeDialects.Parse(
            DatabaseType.SqlServer, Succeeded(("core", core)));

        AssertFacts(
            FactsOf(
                ("ver", "13.0.1601.5"),
                ("iso", "READ_UNCOMMITTED"),
                ("rcsi", "off"),
                ("snapshot", "off"),
                ("ro", "y"),
                ("priv", "normal"),
                ("cs", "y"),
                ("tz", "+08:00")),
            facts);
    }

    [Fact]
    public void Parse_SqlServer_NullCells_AreOmitted()
    {
        QueryResult core = Result(
            new[] { "ver", "rcsi", "snap", "ro", "coll", "iso", "dbowner", "sysadmin", "tz" },
            "13.0.1601.5", true, "ON", false, null, (short)2, 1, 1, null);

        IReadOnlyDictionary<string, string> facts = EnvironmentProbeDialects.Parse(
            DatabaseType.SqlServer, Succeeded(("core", core)));

        Assert.DoesNotContain("tz", facts.Keys);
        Assert.DoesNotContain("cs", facts.Keys);
        AssertFacts(
            FactsOf(
                ("ver", "13.0.1601.5"),
                ("iso", "READ_COMMITTED"),
                ("rcsi", "on"),
                ("snapshot", "on"),
                ("ro", "n"),
                ("priv", "sysadmin")),
            facts);
    }

    // ───────── MySQL ─────────

    [Fact]
    public void Parse_MySql_ReadCommitted_WithoutGrants()
    {
        QueryResult core = Result(
            new[] { "ver", "ro", "autocommit", "mode", "lctn", "coll", "tz" },
            "8.0.28", 0L, 1L, "ERROR_FOR_DIVISION_BY_ZERO", 1, "utf8mb4_0900_ai_ci", new TimeSpan(8, 0, 0));
        QueryResult iso = Result(new[] { "iso" }, "READ-COMMITTED");

        IReadOnlyDictionary<string, string> facts = EnvironmentProbeDialects.Parse(
            DatabaseType.MySql, Succeeded(("core", core), ("iso", iso)));

        AssertFacts(
            FactsOf(
                ("ver", "8.0.28"),
                ("iso", "READ_COMMITTED"),
                ("autocommit", "1"),
                ("mode", "ERROR_FOR_DIVISION_BY_ZERO"),
                ("tblCase", "ci"),
                ("ro", "n"),
                ("cs", "n"),
                ("tz", "+08:00")),
            facts);
        // grants 组未成功（不在 succeeded 里）：priv 省略
        Assert.DoesNotContain("priv", facts.Keys);
    }

    [Fact]
    public void Parse_MySql_SuperGrant_IsSysadmin()
    {
        QueryResult core = Result(
            new[] { "ver", "ro", "autocommit", "mode", "lctn", "coll", "tz" },
            "8.0.28", 0L, 1L, "", 1, "utf8mb4_0900_ai_ci", new TimeSpan(8, 0, 0));
        QueryResult grants = Result(new[] { "priv" }, "SUPER");

        IReadOnlyDictionary<string, string> facts = EnvironmentProbeDialects.Parse(
            DatabaseType.MySql, Succeeded(("core", core), ("grants", grants)));

        Assert.Equal("sysadmin", facts["priv"]);
    }

    [Fact]
    public void Parse_MySql_GrantsSucceededWithoutRows_IsNormal()
    {
        // 设计文档 7.7 / 11.2：M3 原样语句在实测的 MySQL 环境返回 0 行，期望 priv=normal
        QueryResult core = Result(
            new[] { "ver", "ro", "autocommit", "mode", "lctn", "coll", "tz" },
            "8.0.28", 0L, 1L, "", 1, "utf8mb4_0900_ai_ci", new TimeSpan(8, 0, 0));
        QueryResult grants = Result(new[] { "priv" });

        IReadOnlyDictionary<string, string> facts = EnvironmentProbeDialects.Parse(
            DatabaseType.MySql, Succeeded(("core", core), ("grants", grants)));

        Assert.Equal("normal", facts["priv"]);
    }

    [Fact]
    public void Parse_MySql_NegativeTz_AndSensitiveCollation()
    {
        QueryResult core = Result(
            new[] { "ver", "ro", "autocommit", "mode", "lctn", "coll", "tz" },
            "5.7.44", 1L, 1L, "", 0, "utf8mb4_bin", new TimeSpan(-5, 0, 0));

        IReadOnlyDictionary<string, string> facts = EnvironmentProbeDialects.Parse(
            DatabaseType.MySql, Succeeded(("core", core)));

        Assert.Equal("-05:00", facts["tz"]);
        Assert.Equal("cs", facts["tblCase"]);
        Assert.Equal("y", facts["cs"]);
        Assert.Equal("y", facts["ro"]);
    }

    [Theory]
    [InlineData(0L, "n")]
    [InlineData(1L, "y")]
    [InlineData("ON", "y")]
    [InlineData("OFF", "n")]
    public void Parse_MySql_ReadOnly_AcceptsNumericAndText(object ro, string expected)
    {
        QueryResult core = Result(
            new[] { "ver", "ro", "autocommit", "mode", "lctn", "coll", "tz" },
            "8.0.28", ro, 1L, "", 1, "utf8mb4_0900_ai_ci", new TimeSpan(8, 0, 0));

        IReadOnlyDictionary<string, string> facts = EnvironmentProbeDialects.Parse(
            DatabaseType.MySql, Succeeded(("core", core)));

        Assert.Equal(expected, facts["ro"]);
    }

    // ───────── Oracle ─────────

    [Fact]
    public void Parse_Oracle_StandbyShape()
    {
        QueryResult core = Result(
            new[] { "current_schema", "session_user", "is_dba", "utc_offset_hours" },
            "APP_SCHEMA", "APP_SCHEMA", "FALSE", 8m);
        QueryResult role = Result(new[] { "db_role" }, "PHYSICAL STANDBY");
        QueryResult instance = Result(new[] { "ver", "open_mode" }, "19.0.0.0.0", "READ ONLY");
        QueryResult grants = Result(
            new[] { "charset", "dba_role", "any_table_privs" }, "AL32UTF8", 1m, 12m);

        IReadOnlyDictionary<string, string> facts = EnvironmentProbeDialects.Parse(
            DatabaseType.Oracle,
            Succeeded(("core", core), ("role", role), ("instance", instance), ("grants", grants)));

        AssertFacts(
            FactsOf(
                ("ver", "19.0.0.0.0"),
                ("iso", "READ_COMMITTED"),
                ("dbRole", "PHYSICAL_STANDBY"),
                ("schema", "APP_SCHEMA"),
                ("charset", "AL32UTF8"),
                ("ro", "y"),
                ("priv", "dba"),
                ("cs", "y"),
                ("tz", "+08:00")),
            facts);
    }

    [Fact]
    public void Parse_Oracle_UppercaseColumnNames_AreMatchedIgnoringCase()
    {
        // Oracle 真库对未加引号的别名统一返回大写列名：列名匹配必须不区分大小写（B5）
        QueryResult core = Result(
            new[] { "CURRENT_SCHEMA", "SESSION_USER", "ISDBA", "UTC_OFFSET_HOURS" },
            "APP_SCHEMA", "APP_SCHEMA", "FALSE", 8m);
        QueryResult role = Result(new[] { "DB_ROLE" }, "PHYSICAL STANDBY");
        QueryResult instance = Result(new[] { "VER", "OPEN_MODE" }, "19.0.0.0.0", "READ ONLY");
        QueryResult grants = Result(
            new[] { "CHARSET", "DBA_ROLE", "ANY_TABLE_PRIVS" }, "AL32UTF8", 1m, 12m);

        IReadOnlyDictionary<string, string> facts = EnvironmentProbeDialects.Parse(
            DatabaseType.Oracle,
            Succeeded(("core", core), ("role", role), ("instance", instance), ("grants", grants)));

        AssertFacts(
            FactsOf(
                ("ver", "19.0.0.0.0"),
                ("iso", "READ_COMMITTED"),
                ("dbRole", "PHYSICAL_STANDBY"),
                ("schema", "APP_SCHEMA"),
                ("charset", "AL32UTF8"),
                ("ro", "y"),
                ("priv", "dba"),
                ("cs", "y"),
                ("tz", "+08:00")),
            facts);
    }

    [Fact]
    public void Parse_Oracle_CoreOnly_OmitsPrivAndExtras()
    {
        QueryResult core = Result(
            new[] { "current_schema", "session_user", "is_dba", "utc_offset_hours" },
            "APP_SCHEMA", "APP_SCHEMA", "FALSE", 8m);

        IReadOnlyDictionary<string, string> facts = EnvironmentProbeDialects.Parse(
            DatabaseType.Oracle, Succeeded(("core", core)));

        // 仅常量与 core 提供的字段；不出现 priv、dbRole、ver、ro、charset
        AssertFacts(
            FactsOf(
                ("iso", "READ_COMMITTED"),
                ("schema", "APP_SCHEMA"),
                ("cs", "y"),
                ("tz", "+08:00")),
            facts);
    }

    [Fact]
    public void Parse_Oracle_IsDbaTrueWithoutGrants_IsDba()
    {
        QueryResult core = Result(
            new[] { "current_schema", "session_user", "is_dba", "utc_offset_hours" },
            "APP_SCHEMA", "APP_SCHEMA", "TRUE", 8m);

        IReadOnlyDictionary<string, string> facts = EnvironmentProbeDialects.Parse(
            DatabaseType.Oracle, Succeeded(("core", core)));

        Assert.Equal("dba", facts["priv"]);
    }

    [Fact]
    public void Parse_Oracle_FractionalTz()
    {
        QueryResult plus = Result(
            new[] { "current_schema", "session_user", "is_dba", "utc_offset_hours" },
            "APP_SCHEMA", "APP_SCHEMA", "FALSE", 5.5m);
        QueryResult minus = Result(
            new[] { "current_schema", "session_user", "is_dba", "utc_offset_hours" },
            "APP_SCHEMA", "APP_SCHEMA", "FALSE", -3m);

        Assert.Equal(
            "+05:30",
            EnvironmentProbeDialects.Parse(DatabaseType.Oracle, Succeeded(("core", plus)))["tz"]);
        Assert.Equal(
            "-03:00",
            EnvironmentProbeDialects.Parse(DatabaseType.Oracle, Succeeded(("core", minus)))["tz"]);
    }

    [Fact]
    public void Parse_Oracle_ReadWriteLogicalStandby_IsNotReadOnly()
    {
        QueryResult core = Result(
            new[] { "current_schema", "session_user", "is_dba", "utc_offset_hours" },
            "APP_SCHEMA", "APP_SCHEMA", "FALSE", 8m);
        QueryResult role = Result(new[] { "db_role" }, "SNAPSHOT STANDBY");
        QueryResult instance = Result(new[] { "ver", "open_mode" }, "19.0.0.0.0", "READ WRITE");

        IReadOnlyDictionary<string, string> facts = EnvironmentProbeDialects.Parse(
            DatabaseType.Oracle,
            Succeeded(("core", core), ("role", role), ("instance", instance)));

        // 逻辑/快照备库以读写方式打开：按 5.1"库或会话是否只读"给 n，READ WRITE 优先于 STANDBY 兜底
        Assert.Equal("n", facts["ro"]);
        Assert.Equal("SNAPSHOT_STANDBY", facts["dbRole"]);
    }

    [Fact]
    public void Parse_Oracle_MountedStandby_IsReadOnly()
    {
        QueryResult core = Result(
            new[] { "current_schema", "session_user", "is_dba", "utc_offset_hours" },
            "APP_SCHEMA", "APP_SCHEMA", "FALSE", 8m);
        QueryResult role = Result(new[] { "db_role" }, "PHYSICAL STANDBY");
        QueryResult instance = Result(new[] { "ver", "open_mode" }, "19.0.0.0.0", "MOUNTED");

        IReadOnlyDictionary<string, string> facts = EnvironmentProbeDialects.Parse(
            DatabaseType.Oracle,
            Succeeded(("core", core), ("role", role), ("instance", instance)));

        // MOUNTED 等值匹配不上 READ ONLY / READ WRITE，由 dbRole 含 STANDBY 兜底为只读
        Assert.Equal("y", facts["ro"]);
    }

    // ───────── PostgreSQL ─────────

    [Fact]
    public void Parse_PostgreSql_PrimaryShape()
    {
        QueryResult core = Result(
            new[]
            {
                "ver", "iso", "session_ro", "default_ro", "in_recovery",
                "stmt_timeout", "lock_timeout", "superuser", "tz_seconds"
            },
            "14.5", "read committed", "off", "off", false, "0", "0", true, 28800);

        IReadOnlyDictionary<string, string> facts = EnvironmentProbeDialects.Parse(
            DatabaseType.PostgreSql, Succeeded(("core", core)));

        AssertFacts(
            FactsOf(
                ("ver", "14.5"),
                ("iso", "READ_COMMITTED"),
                ("inRecovery", "f"),
                ("stmtTimeout", "0"),
                ("lockTimeout", "0"),
                ("ro", "n"),
                ("priv", "sysadmin"),
                ("cs", "y"),
                ("tz", "+08:00")),
            facts);
    }

    [Fact]
    public void Parse_PostgreSql_ReadOnlyReplica()
    {
        QueryResult core = Result(
            new[]
            {
                "ver", "iso", "session_ro", "default_ro", "in_recovery",
                "stmt_timeout", "lock_timeout", "superuser", "tz_seconds"
            },
            "14.5", "read committed", "on", "off", true, "0", "0", false, 28800);

        IReadOnlyDictionary<string, string> facts = EnvironmentProbeDialects.Parse(
            DatabaseType.PostgreSql, Succeeded(("core", core)));

        Assert.Equal("y", facts["ro"]);
        Assert.Equal("t", facts["inRecovery"]);
        Assert.Equal("normal", facts["priv"]);
    }

    [Fact]
    public void Parse_PostgreSql_ServerVersionWithBuildSuffix_KeepsFirstToken()
    {
        // Debian / Homebrew 构建的 server_version 形如 "16.4 (Debian 16.4-1.pgdg120+1)"：只取第一个空白之前的部分
        QueryResult core = Result(
            new[]
            {
                "ver", "iso", "session_ro", "default_ro", "in_recovery",
                "stmt_timeout", "lock_timeout", "superuser", "tz_seconds"
            },
            "14.5 (Debian 14.5-1.pgdg120+1)", "read committed", "off", "off", false, "0", "0", true, 28800);

        IReadOnlyDictionary<string, string> facts = EnvironmentProbeDialects.Parse(
            DatabaseType.PostgreSql, Succeeded(("core", core)));

        Assert.Equal("14.5", facts["ver"]);
    }

    // ───────── 辅助 ─────────

    private static QueryResult Result(string[] columns, params object?[] row)
        => row.Length == 0 ? OkNoRows(columns) : Ok(columns, row);

    private static IReadOnlyDictionary<string, QueryResult> Succeeded(
        params (string Name, QueryResult Result)[] groups)
    {
        var results = new Dictionary<string, QueryResult>(StringComparer.Ordinal);
        foreach ((string name, QueryResult result) in groups)
        {
            results[name] = result;
        }
        return results;
    }

    private static IReadOnlyDictionary<string, string> FactsOf(params (string Key, string Value)[] pairs)
    {
        var facts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach ((string key, string value) in pairs)
        {
            facts[key] = value;
        }
        return facts;
    }

    /// <summary>断言键集合、插入顺序（设计文档 5.1 的顺序）与逐项值。</summary>
    private static void AssertFacts(
        IReadOnlyDictionary<string, string> expected,
        IReadOnlyDictionary<string, string> actual)
    {
        Assert.Equal(expected.Keys, actual.Keys);
        foreach (string key in expected.Keys)
        {
            Assert.Equal(expected[key], actual[key]);
        }
    }
}
