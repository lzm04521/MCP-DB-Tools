using McpDbTools.Server.Database;
using DatabaseType = McpDbTools.Server.Configuration.DatabaseType;

namespace McpDbTools.Tests;

/// <summary>
/// 四方言元数据 SQL 模板测试：段结构、权威表源、参数化过滤（防模板误改退化）。
/// </summary>
public class SchemaDialectsTests
{
    public static readonly DatabaseType[] AllTypes =
        { DatabaseType.SqlServer, DatabaseType.MySql, DatabaseType.Oracle, DatabaseType.PostgreSql };

    public static TheoryData<DatabaseType> AllTypesData()
    {
        var data = new TheoryData<DatabaseType>();
        foreach (DatabaseType type in AllTypes) data.Add(type);
        return data;
    }

    [Theory]
    [MemberData(nameof(AllTypesData))]
    public void Tables_SingleTemplate_QueriesCatalog(DatabaseType type)
    {
        var templates = SchemaDialects.Tables(type);
        SchemaSectionTemplate t = Assert.Single(templates);
        Assert.Equal("tables", t.Name);
        Assert.False(t.HasTableParam);
        Assert.Contains(TablesSourceFor(type), t.Sql); // 各方言权威表源，防误改
    }

    [Theory]
    [MemberData(nameof(AllTypesData))]
    public void TableDetail_ThreeSections_AllParameterized(DatabaseType type)
    {
        var templates = SchemaDialects.TableDetail(type);
        Assert.Equal(new[] { "columns", "indexes", "foreignKeys" }, templates.Select(t => t.Name));
        Assert.All(templates, t => Assert.True(t.HasTableParam));
        Assert.All(templates, t => Assert.Contains(SchemaDialects.TableParamName, t.Sql));
    }

    [Theory]
    [MemberData(nameof(AllTypesData))]
    public void Templates_ContainNoStringInterpolationOfTable(DatabaseType type)
    {
        // 模板均为固定文本：不含表名字面量拼接痕迹（参数化由执行层经 @table 注入）
        Assert.All(SchemaDialects.Tables(type), t => Assert.DoesNotContain("{table}", t.Sql));
        Assert.All(SchemaDialects.TableDetail(type), t => Assert.DoesNotContain("{table}", t.Sql));
    }

    // ───────── 模糊搜索模板（doc/20260901 P2）：LIKE + ESCAPE '!' + 参数化，防误改退化 ─────────

    [Theory]
    [MemberData(nameof(AllTypesData))]
    public void TablesLikeSql_AllDialects_ParameterizedLikeWithEscape(DatabaseType type)
    {
        string sql = SchemaDialects.TablesLikeSql(type);
        Assert.Contains(TablesSourceFor(type), sql); // 与表清单同一权威表源
        Assert.Contains(SchemaDialects.TableParamName, sql);
        Assert.Contains("LIKE", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ESCAPE '!'", sql);
    }

    [Theory]
    [MemberData(nameof(AllTypesData))]
    public void TablesLikeSql_DictionaryCaseNormalization(DatabaseType type)
    {
        // Oracle/PG 字典区分大小写，模式值在 SQL 内 UPPER/LOWER 归一；其余方言原生不敏感不动
        string sql = SchemaDialects.TablesLikeSql(type);
        if (type == DatabaseType.Oracle) Assert.Contains("UPPER(@table)", sql);
        else if (type == DatabaseType.PostgreSql) Assert.Contains("LOWER(@table)", sql);
        else Assert.DoesNotContain("UPPER(@table)", sql);
    }

    [Theory]
    [MemberData(nameof(AllTypesData))]
    public void ColumnSearchSql_Exact_EqualsParam_NoLike(DatabaseType type)
    {
        string sql = SchemaDialects.ColumnSearchSql(type, exact: true);
        // 精确匹配形态：Oracle/PG 在 SQL 内做大小写归一
        string equals = type switch
        {
            DatabaseType.Oracle => "= UPPER(@table)",
            DatabaseType.PostgreSql => "= LOWER(@table)",
            _ => "= @table"
        };
        Assert.Contains(equals, sql);
        Assert.DoesNotContain("LIKE", sql, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [MemberData(nameof(AllTypesData))]
    public void ColumnSearchSql_Fuzzy_LikeWithEscape(DatabaseType type)
    {
        string sql = SchemaDialects.ColumnSearchSql(type, exact: false);
        Assert.Contains("LIKE", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ESCAPE '!'", sql);
        Assert.Contains(SchemaDialects.TableParamName, sql);
    }

    [Theory]
    [InlineData("AB_C", "AB!_C")]
    [InlineData("A!B", "A!!B")]
    [InlineData("A!_B", "A!!!_B")] // 先转义 ! 再转义 _，避免自嵌套
    [InlineData("AUD%", "AUD%")]   // % 保留为通配符
    public void EscapeLikePattern_UnderscoreAndBangEscaped_PercentKept(string input, string expected)
    {
        Assert.Equal(expected, SchemaDialects.EscapeLikePattern(input));
    }

    [Fact]
    public void ColumnsSql_Oracle_LimitsOwner_CurrentSchemaFirst()
    {
        // 同表名多 schema 时 all_tab_columns 只按表名过滤会返回跨 schema 列并集（重复列名）；
        // 限定 owner：当前 schema 优先，无命中回退列数最多的 owner（11g 兼容，ROWNUM 而非 FETCH FIRST）
        string sql = SchemaDialects.ColumnsSql(DatabaseType.Oracle);
        Assert.Contains("SYS_CONTEXT('USERENV','CURRENT_SCHEMA')", sql);
        Assert.Contains("ROWNUM", sql);
        Assert.Contains("UPPER(@table)", sql);
    }

    [Theory]
    [InlineData(DatabaseType.SqlServer)]
    [InlineData(DatabaseType.MySql)]
    [InlineData(DatabaseType.PostgreSql)]
    public void ColumnsSql_NonOracle_NoOwnerSubquery(DatabaseType type)
    {
        // 三方言各自已限定作用域（OBJECT_ID / DATABASE() / current_schema()），不应引入 Oracle 的 owner 子查询
        string sql = SchemaDialects.ColumnsSql(type);
        Assert.DoesNotContain("SYS_CONTEXT", sql);
        Assert.DoesNotContain("ROWNUM", sql);
    }

    // ───────── 带用户的模板（使用审计 T5 / T3）：用户占位符在表占位符之前、各出现一次 ─────────

    [Theory]
    [InlineData(DatabaseType.Oracle)]
    [InlineData(DatabaseType.MySql)]
    public void TableDetailByOwner_ThreeSections_LockOwnerWithParameter(DatabaseType type)
    {
        var templates = SchemaDialects.TableDetailByOwner(type);
        Assert.Equal(new[] { "columns", "indexes", "foreignKeys" }, templates.Select(t => t.Name));
        Assert.All(templates, t => Assert.True(t.HasTableParam));
        Assert.All(templates, t => Assert.True(t.HasOwnerParam));
        Assert.All(templates, t => AssertOwnerBeforeTable(t.Sql));
        Assert.Equal(SchemaDialects.ColumnsByOwnerSql(type), templates[0].Sql);
    }

    [Fact]
    public void TableDetailByOwner_Oracle_UserPredicates()
    {
        var templates = SchemaDialects.TableDetailByOwner(DatabaseType.Oracle);
        Assert.Contains("c.owner = UPPER(@owner)", templates[0].Sql);
        Assert.Contains("i.table_owner = UPPER(@owner)", templates[1].Sql);
        Assert.Contains("ac.owner = UPPER(@owner)", templates[2].Sql);
        // 用户已定，列段不再内嵌「选用户」子查询
        Assert.DoesNotContain("SYS_CONTEXT", templates[0].Sql);
    }

    [Fact]
    public void TableDetailByOwner_MySql_SchemaEqualityInsteadOfDatabase()
    {
        var templates = SchemaDialects.TableDetailByOwner(DatabaseType.MySql);
        Assert.All(templates, t => Assert.Contains("TABLE_SCHEMA = @owner", t.Sql));
        Assert.All(templates, t => Assert.DoesNotContain("DATABASE()", t.Sql));
    }

    [Theory]
    [InlineData(DatabaseType.SqlServer)]   // SQL Server 的带前缀表名由现有模板原生支持，调用方永远传 owner = null
    [InlineData(DatabaseType.PostgreSql)]
    public void TableDetailByOwner_UnsupportedDialect_Throws(DatabaseType type)
        => Assert.Throws<NotSupportedException>(() => SchemaDialects.TableDetailByOwner(type));

    [Theory]
    [InlineData(DatabaseType.SqlServer)]
    [InlineData(DatabaseType.PostgreSql)]
    public void ColumnsByOwnerSql_UnsupportedDialect_Throws(DatabaseType type)
        => Assert.Throws<NotSupportedException>(() => SchemaDialects.ColumnsByOwnerSql(type));

    [Fact]
    public void TableDetail_ExistingTemplates_HaveNoOwnerParameter()
    {
        // Oracle 已切换到带用户的版本（见 TableDetail_Oracle_IsOwnerScoped_AsThoughResolved）；其余三方言的三段模板不带用户参数
        foreach (DatabaseType type in AllTypes.Where(type => type != DatabaseType.Oracle))
        {
            Assert.All(SchemaDialects.TableDetail(type), t => Assert.False(t.HasOwnerParam));
            Assert.All(SchemaDialects.TableDetail(type), t => Assert.DoesNotContain("@owner", t.Sql));
        }
    }

    [Fact]
    public void TableDetail_Oracle_IsOwnerScoped_AsThoughResolved()
    {
        var templates = SchemaDialects.TableDetail(DatabaseType.Oracle);
        Assert.All(templates, t => Assert.True(t.HasOwnerParam));
        Assert.Equal(
            SchemaDialects.TableDetailByOwner(DatabaseType.Oracle).Select(t => t.Sql),
            templates.Select(t => t.Sql));
    }

    // ───────── Oracle 归属查询与同义词查询（使用审计 T5 / T3） ─────────

    [Fact]
    public void OracleTableOwnersSql_GroupsByOwner_MarksCurrentSchema()
    {
        string sql = SchemaDialects.OracleTableOwnersSql;
        Assert.Contains("all_tab_columns", sql);
        Assert.Contains("c.table_name = UPPER(@table)", sql);
        Assert.Contains("SYS_CONTEXT('USERENV','CURRENT_SCHEMA')", sql);
        Assert.Contains("GROUP BY c.owner", sql);
        Assert.DoesNotContain("@owner", sql);
    }

    [Fact]
    public void OracleSynonymSql_LooksUpUserAndPublicSynonyms_ExcludesDbLink()
    {
        string sql = SchemaDialects.OracleSynonymSql;
        Assert.Contains("all_synonyms", sql);
        Assert.Contains("s.synonym_name = UPPER(@table)", sql);
        Assert.Contains("s.owner IN (USER, 'PUBLIC')", sql);
        Assert.Contains("s.db_link IS NULL", sql);
    }

    private static void AssertOwnerBeforeTable(string sql)
    {
        Assert.Equal(1, CountOccurrences(sql, SchemaDialects.OwnerParamName));
        Assert.Equal(1, CountOccurrences(sql, SchemaDialects.TableParamName));
        Assert.True(
            sql.IndexOf(SchemaDialects.OwnerParamName, StringComparison.Ordinal) < sql.IndexOf(SchemaDialects.TableParamName, StringComparison.Ordinal),
            sql);
    }

    private static int CountOccurrences(string text, string token)
    {
        int count = 0;
        for (int i = text.IndexOf(token, StringComparison.Ordinal); i >= 0; i = text.IndexOf(token, i + token.Length, StringComparison.Ordinal))
        {
            count++;
        }
        return count;
    }

    private static string TablesSourceFor(DatabaseType type) => type switch
    {
        DatabaseType.SqlServer => "sys.tables",
        DatabaseType.MySql => "information_schema.TABLES",
        DatabaseType.Oracle => "all_tables",
        DatabaseType.PostgreSql => "pg_catalog.pg_class",
        _ => throw new ArgumentOutOfRangeException(nameof(type)),
    };
}
