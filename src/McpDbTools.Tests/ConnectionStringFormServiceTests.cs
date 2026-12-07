using McpDbTools.Server.Admin;
using McpDbTools.Server.Configuration;

namespace McpDbTools.Tests;

/// <summary>
/// 连接字符串表单服务：拆开（Parse）与拼回（Build）。全部使用虚构值，不连真实数据库。
/// 驱动行为的实测依据见 doc/20261206-设计文档-连接字符串表单弹窗.md 第 5 节。
/// </summary>
public class ConnectionStringFormServiceTests
{
    private readonly ConnectionStringFormService _service = new();

    private static DatabaseType[] AllTypes =>
        new[] { DatabaseType.SqlServer, DatabaseType.MySql, DatabaseType.PostgreSql, DatabaseType.Oracle };

    /// <summary>按 key1, value1, key2, value2… 组字典。</summary>
    private static Dictionary<string, string?> Map(params string[] keyValues)
    {
        var map = new Dictionary<string, string?>();
        for (int i = 0; i < keyValues.Length; i += 2)
        {
            map[keyValues[i]] = keyValues[i + 1];
        }
        return map;
    }

    /// <summary>others 转成 "关键字=值" 并排序（顺序不是约定）。</summary>
    private static string[] OtherText(ConnectionFormParseResponse response)
        => response.Others.Select(o => $"{o.Key}={o.Value}").OrderBy(text => text, StringComparer.Ordinal).ToArray();

    // ============ 字段定义与空表单 ============

    [Theory]
    [InlineData(DatabaseType.SqlServer, "server,port,instance,database,auth,user,password,encrypt,trustCert")]
    [InlineData(DatabaseType.MySql, "server,port,database,user,password,sslMode,allowPublicKeyRetrieval")]
    [InlineData(DatabaseType.PostgreSql, "host,port,database,user,password,sslMode")]
    [InlineData(DatabaseType.Oracle, "dataSource,user,password")]
    public void Parse_EmptyString_ReturnsFieldDefinitionsAndBlankValues(DatabaseType type, string expectedKeys)
    {
        ConnectionFormParseResponse result = _service.Parse(type, "");

        string[] keys = expectedKeys.Split(',');
        Assert.Equal(type, result.DatabaseType);
        Assert.Null(result.ParseError);
        Assert.Equal(keys, result.Fields.Select(f => f.Key));
        Assert.Equal(keys, result.Values.Keys);
        Assert.All(result.Values.Values, value => Assert.Equal("", value));
        Assert.Empty(result.Others);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void Parse_BlankConnectionString_ReturnsBlankForm(string? raw)
    {
        ConnectionFormParseResponse result = _service.Parse(DatabaseType.MySql, raw);

        Assert.Null(result.ParseError);
        Assert.All(result.Values.Values, value => Assert.Equal("", value));
        Assert.Empty(result.Others);
    }

    [Fact]
    public void Fields_KeysAreUnique_LabelsNotBlank_ControlsValid()
    {
        foreach (DatabaseType type in AllTypes)
        {
            IReadOnlyList<ConnectionFormField> fields = ConnectionFormFields.For(type);

            Assert.Equal(fields.Count, fields.Select(f => f.Key).Distinct().Count());
            Assert.All(fields, field => Assert.False(string.IsNullOrWhiteSpace(field.Label)));
            Assert.All(fields, field => Assert.Contains(field.Control, new[] { "text", "password", "number", "select" }));
            Assert.All(fields.Where(f => f.Control == "select"), field => Assert.NotEmpty(field.Options!));
        }
    }

    [Fact]
    public void Fields_Selects_StartWithBlankDefault_ExceptAuth()
    {
        foreach (DatabaseType type in AllTypes)
        {
            foreach (ConnectionFormField field in ConnectionFormFields.For(type).Where(f => f.Control == "select" && f.Key != "auth"))
            {
                Assert.Equal("", field.Options![0].Value);
                Assert.Equal("默认（不写）", field.Options[0].Label);
            }
        }
    }

    // ============ 解析：MySQL / PostgreSQL / Oracle ============

    [Fact]
    public void Parse_MySql_SynonymsMapToFields_OthersKeepCanonicalSpelling()
    {
        ConnectionFormParseResponse result = _service.Parse(DatabaseType.MySql,
            "Server=10.0.0.9;Port=3307;Database=mes;Uid=mes_ro;Pwd=secret;SslMode=None;AllowPublicKeyRetrieval=true;CharSet=utf8mb4;Maximum Pool Size=50");

        Assert.Null(result.ParseError);
        Assert.Equal(Map("server", "10.0.0.9", "port", "3307", "database", "mes", "user", "mes_ro", "password", "secret",
            "sslMode", "None", "allowPublicKeyRetrieval", "true"), result.Values);
        Assert.Equal(new[] { "Character Set=utf8mb4", "Maximum Pool Size=50" }, OtherText(result));
    }

    [Fact]
    public void Parse_MySql_SslModeUnwritten_StaysBlank()
    {
        ConnectionFormParseResponse result = _service.Parse(DatabaseType.MySql, "Server=h;Database=d;User ID=u;Password=p");

        Assert.Equal("", result.Values["sslMode"]);
        Assert.Empty(result.Others);
    }

    [Fact]
    public void Parse_MySql_InvalidPort_ReportsParseError()
    {
        ConnectionFormParseResponse result = _service.Parse(DatabaseType.MySql, "Server=h;Port=abc");

        Assert.False(string.IsNullOrWhiteSpace(result.ParseError));
        Assert.All(result.Values.Values, value => Assert.Equal("", value));
    }

    [Fact]
    public void Parse_PostgreSql_SynonymsMapToFields()
    {
        ConnectionFormParseResponse result = _service.Parse(DatabaseType.PostgreSql,
            "Host=10.0.0.10;Port=5433;Database=mes;Username=mes_ro;Password=secret;SslMode=Prefer;Trust Server Certificate=true;Search Path=mes,public");

        Assert.Null(result.ParseError);
        Assert.Equal(Map("host", "10.0.0.10", "port", "5433", "database", "mes", "user", "mes_ro", "password", "secret",
            "sslMode", "Prefer"), result.Values);
        Assert.Equal(new[] { "Search Path=mes,public", "Trust Server Certificate=True" }, OtherText(result));
    }

    [Fact]
    public void Parse_PostgreSql_InitialCatalog_IsNotAKeyword()
    {
        Assert.Contains("initial catalog", _service.Parse(DatabaseType.PostgreSql, "Host=h;Initial Catalog=d").ParseError);
    }

    [Theory]
    [InlineData("orcl")]
    [InlineData("//10.0.0.11:1521/orclpdb1")]
    [InlineData("10.0.0.11:1521/orclpdb1")]
    [InlineData("(DESCRIPTION=(ADDRESS=(PROTOCOL=TCP)(HOST=10.0.0.11)(PORT=1521))(CONNECT_DATA=(SERVICE_NAME=orcl)))")]
    public void Parse_Oracle_DataSourceKeptWhole(string dataSource)
    {
        ConnectionFormParseResponse result = _service.Parse(DatabaseType.Oracle, $"Data Source={dataSource};User Id=mes_ro;Password=secret");

        Assert.Null(result.ParseError);
        Assert.Equal(Map("dataSource", dataSource, "user", "mes_ro", "password", "secret"), result.Values);
        Assert.Empty(result.Others);
    }

    [Fact]
    public void Parse_Oracle_OthersUseUppercaseKeys_ExplicitDefaultValuesKept()
    {
        ConnectionFormParseResponse result = _service.Parse(DatabaseType.Oracle,
            "Data Source=orcl;User Id=u;Password=p;Persist Security Info=False;Pooling=False");

        Assert.Equal(new[] { "PERSIST SECURITY INFO=False", "POOLING=False" }, OtherText(result));
    }

    // ============ 解析：密码与失败路径 ============

    [Theory]
    [InlineData(DatabaseType.SqlServer, "Server=h;User ID=u;Password=\"p@;ss\"\"x\"")]
    [InlineData(DatabaseType.MySql, "Server=h;User ID=u;Password=\"p@;ss\"\"x\"")]
    [InlineData(DatabaseType.PostgreSql, "Host=h;Username=u;Password=\"p@;ss\"\"x\"")]
    [InlineData(DatabaseType.Oracle, "Data Source=orcl;User Id=u;Password=\"p@;ss\"\"x\"")]
    public void Parse_QuotedPasswordWithSpecialCharacters_IsUnquoted(DatabaseType type, string raw)
    {
        Assert.Equal("p@;ss\"x", _service.Parse(type, raw).Values["password"]);
    }

    [Theory]
    [InlineData(DatabaseType.SqlServer)]
    [InlineData(DatabaseType.MySql)]
    [InlineData(DatabaseType.PostgreSql)]
    [InlineData(DatabaseType.Oracle)]
    public void Parse_MalformedString_ReportsParseError_WithoutThrowing(DatabaseType type)
    {
        ConnectionFormParseResponse result = _service.Parse(type, "foo");

        Assert.False(string.IsNullOrWhiteSpace(result.ParseError));
        Assert.NotEmpty(result.Fields);
        Assert.All(result.Values.Values, value => Assert.Equal("", value));
        Assert.Empty(result.Others);
    }

    [Theory]
    [InlineData(DatabaseType.SqlServer, "Server=h;Unknown Keyword=x", "unknown keyword")]
    [InlineData(DatabaseType.MySql, "Server=h;UnknownOption=x", "unknownoption")]
    [InlineData(DatabaseType.PostgreSql, "Host=h;UnknownOption=x", "unknownoption")]
    [InlineData(DatabaseType.Oracle, "Data Source=orcl;UnknownAttr=x", "unknownattr")]
    public void Parse_UnknownKeyword_ParseErrorNamesTheKeyword(DatabaseType type, string raw, string keyword)
    {
        // 驱动报错里关键字的大小写不固定（SQL Server 会转小写、Oracle 转大写），按忽略大小写比对
        Assert.Contains(keyword, _service.Parse(type, raw).ParseError, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(DatabaseType.SqlServer)]
    [InlineData(DatabaseType.MySql)]
    [InlineData(DatabaseType.PostgreSql)]
    [InlineData(DatabaseType.Oracle)]
    public void Parse_BraceWrappedPassword_ReportsParseError(DatabaseType type)
    {
        string raw = type switch
        {
            DatabaseType.SqlServer => "Server=h;Password={p@;ss}",
            DatabaseType.MySql => "Server=h;Password={p@;ss}",
            DatabaseType.PostgreSql => "Host=h;Password={p@;ss}",
            _ => "Data Source=orcl;Password={p@;ss}"
        };

        Assert.False(string.IsNullOrWhiteSpace(_service.Parse(type, raw).ParseError));
    }

    // ============ SQL Server：Data Source 拆分与拼回 ============

    [Theory]
    [InlineData("h", "h", "", "")]
    [InlineData("10.0.0.8,1433", "10.0.0.8", "1433", "")]
    [InlineData("host\\INST1433", "host", "", "INST1433")]
    [InlineData("host\\INST1433,1434", "host", "1434", "INST1433")]
    public void SqlServerDataSource_Split_HostInstancePort(string input, string server, string port, string instance)
    {
        Assert.Equal((server, port, instance), SqlServerDataSource.Split(input));
    }

    [Theory]
    [InlineData("tcp:10.0.0.8,1433")]
    [InlineData("np:\\\\host\\pipe\\sql\\query")]
    [InlineData("lpc:h")]
    [InlineData("via:h")]
    [InlineData("(localdb)\\MSSQLLocalDB")]
    [InlineData("(local)")]
    [InlineData("[::1]")]
    [InlineData("h,abc")]
    public void SqlServerDataSource_Split_OpaqueForms_AreNotSplit(string input)
    {
        Assert.Equal((input, "", ""), SqlServerDataSource.Split(input));
    }

    [Theory]
    [InlineData("h")]
    [InlineData("10.0.0.8,1433")]
    [InlineData("host\\INST1433")]
    [InlineData("host\\INST1433,1434")]
    public void SqlServerDataSource_Format_RoundTripsSplit(string input)
    {
        (string server, string port, string instance) = SqlServerDataSource.Split(input);

        Assert.Equal(input, SqlServerDataSource.Format(server, port, instance));
    }

    [Theory]
    [InlineData("tcp:10.0.0.8,1433")]
    [InlineData("(localdb)\\MSSQLLocalDB")]
    public void SqlServerDataSource_Format_OpaqueServerIsReturnedAsIs(string input)
    {
        Assert.Equal(input, SqlServerDataSource.Format(input, "", ""));
    }

    [Fact]
    public void SqlServerDataSource_Format_CombinesInstanceAndPort()
    {
        Assert.Equal("h\\INST,1433", SqlServerDataSource.Format("h", "1433", "INST"));
        Assert.Equal("h\\INST", SqlServerDataSource.Format("h", "", "INST"));
        Assert.Equal("h,1433", SqlServerDataSource.Format("h", "1433", ""));
    }

    // ============ 解析：SQL Server ============

    [Fact]
    public void Parse_SqlServer_SynonymsMapToFields_DataSourceSplit()
    {
        ConnectionFormParseResponse result = _service.Parse(DatabaseType.SqlServer,
            "Server=10.0.0.8,1433;Database=MES_PROD;User Id=mes_ro;Password=secret;Encrypt=False;TrustServerCertificate=True;Application Name=mes-web");

        Assert.Null(result.ParseError);
        Assert.Equal(Map("server", "10.0.0.8", "port", "1433", "instance", "", "database", "MES_PROD", "auth", "sql",
            "user", "mes_ro", "password", "secret", "encrypt", "false", "trustCert", "true"), result.Values);
        Assert.Equal(new[] { "Application Name=mes-web" }, OtherText(result));
    }

    [Fact]
    public void Parse_SqlServer_OpaqueDataSource_KeptWhole()
    {
        ConnectionFormParseResponse result = _service.Parse(DatabaseType.SqlServer, "Server=tcp:h,1433;Database=d");

        Assert.Equal("tcp:h,1433", result.Values["server"]);
        Assert.Equal("", result.Values["port"]);
        Assert.Equal("", result.Values["instance"]);
    }

    [Theory]
    [InlineData("Server=h;Database=d", "sql")]
    [InlineData("Server=h;Database=d;Integrated Security=False", "sql")]
    [InlineData("Server=h;Database=d;Integrated Security=SSPI", "windows")]
    [InlineData("Server=h;Database=d;Trusted_Connection=yes", "windows")]
    public void Parse_SqlServer_AuthMode(string raw, string expectedAuth)
    {
        Assert.Equal(expectedAuth, _service.Parse(DatabaseType.SqlServer, raw).Values["auth"]);
    }

    [Theory]
    [InlineData("Encrypt=True", "true")]
    [InlineData("Encrypt=Mandatory", "true")]
    [InlineData("Encrypt=False", "false")]
    [InlineData("Encrypt=Optional", "false")]
    [InlineData("Encrypt=No", "false")]
    [InlineData("Encrypt=Strict", "strict")]
    [InlineData("Encrypt=strict", "strict")]
    public void Parse_SqlServer_EncryptValues(string fragment, string expected)
    {
        Assert.Equal(expected, _service.Parse(DatabaseType.SqlServer, $"Server=h;{fragment}").Values["encrypt"]);
    }

    [Fact]
    public void Parse_SqlServer_UnwrittenEncryptAndTrustCertStayBlank_ExplicitDefaultTrustCertIsFalse()
    {
        ConnectionFormParseResponse blank = _service.Parse(DatabaseType.SqlServer, "Server=h;Database=d");
        Assert.Equal("", blank.Values["encrypt"]);
        Assert.Equal("", blank.Values["trustCert"]);

        ConnectionFormParseResponse explicitDefault = _service.Parse(DatabaseType.SqlServer, "Server=h;TrustServerCertificate=False");
        Assert.Equal("false", explicitDefault.Values["trustCert"]);
    }

    [Fact]
    public void Parse_SqlServer_ExplicitDefaultOthers_AreKept()
    {
        ConnectionFormParseResponse result = _service.Parse(DatabaseType.SqlServer, "Server=h;Pooling=True;Max Pool Size=100");

        Assert.Equal(new[] { "Max Pool Size=100", "Pooling=True" }, OtherText(result));
    }

    [Fact]
    public void Parse_SqlServer_InvalidEncryptValue_ReportsParseError()
    {
        Assert.False(string.IsNullOrWhiteSpace(_service.Parse(DatabaseType.SqlServer, "Server=h;Encrypt=abc").ParseError));
    }

    // ============ 拼回 ============

    private static string HostKey(DatabaseType type)
        => type == DatabaseType.PostgreSql ? "host" : type == DatabaseType.Oracle ? "dataSource" : "server";

    [Theory]
    [InlineData(DatabaseType.SqlServer)]
    [InlineData(DatabaseType.MySql)]
    [InlineData(DatabaseType.PostgreSql)]
    [InlineData(DatabaseType.Oracle)]
    public void Build_EmptyForm_ReturnsEmptyString(DatabaseType type)
    {
        Assert.Equal("", _service.Build(type, new Dictionary<string, string?>(), null));
    }

    [Fact]
    public void Build_MissingValuesAndOthers_TreatedAsEmpty()
    {
        Assert.Equal("", _service.Build(DatabaseType.MySql, null, null));
    }

    [Fact]
    public void Build_SqlServer_FullForm()
    {
        string built = _service.Build(DatabaseType.SqlServer, Map(
            "server", "10.0.0.8", "port", "1433", "database", "MES_PROD", "auth", "sql",
            "user", "mes_ro", "password", "secret", "encrypt", "false", "trustCert", "true"), null);

        Assert.Equal("Data Source=10.0.0.8,1433;Initial Catalog=MES_PROD;User ID=mes_ro;Password=secret;Encrypt=False;Trust Server Certificate=True", built);
    }

    [Fact]
    public void Build_SqlServer_WindowsAuth_OmitsUserAndPassword()
    {
        string built = _service.Build(DatabaseType.SqlServer,
            Map("server", "h", "database", "d", "auth", "windows", "user", "u", "password", "p"), null);

        Assert.Equal("Data Source=h;Initial Catalog=d;Integrated Security=True", built);
    }

    [Theory]
    [InlineData("", "Data Source=h")]
    [InlineData("true", "Data Source=h;Encrypt=True")]
    [InlineData("false", "Data Source=h;Encrypt=False")]
    [InlineData("strict", "Data Source=h;Encrypt=Strict")]
    public void Build_SqlServer_EncryptOptions(string encrypt, string expected)
    {
        Assert.Equal(expected, _service.Build(DatabaseType.SqlServer, Map("server", "h", "encrypt", encrypt), null));
    }

    [Fact]
    public void Build_SqlServer_InstanceAndPortAreCombined_OpaqueServerKept()
    {
        Assert.Equal("Data Source=h\\INST,1433",
            _service.Build(DatabaseType.SqlServer, Map("server", "h", "port", "1433", "instance", "INST"), null));
        Assert.Equal("Data Source=tcp:h,1433",
            _service.Build(DatabaseType.SqlServer, Map("server", "tcp:h,1433"), null));
    }

    [Fact]
    public void Build_MySql_FullForm()
    {
        string built = _service.Build(DatabaseType.MySql, Map(
            "server", "10.0.0.9", "port", "3307", "database", "mes", "user", "mes_ro", "password", "secret",
            "sslMode", "None", "allowPublicKeyRetrieval", "true"), null);

        Assert.Equal("Server=10.0.0.9;Port=3307;User ID=mes_ro;Password=secret;Database=mes;SSL Mode=None;Allow Public Key Retrieval=True", built);
    }

    [Fact]
    public void Build_PostgreSql_FullForm()
    {
        string built = _service.Build(DatabaseType.PostgreSql, Map(
            "host", "10.0.0.10", "port", "5433", "database", "mes", "user", "mes_ro", "password", "secret", "sslMode", "Prefer"), null);

        Assert.Equal("Host=10.0.0.10;Port=5433;Database=mes;Username=mes_ro;Password=secret;SSL Mode=Prefer", built);
    }

    [Fact]
    public void Build_Oracle_FullForm()
    {
        string built = _service.Build(DatabaseType.Oracle, Map("dataSource", "orcl", "user", "mes_ro", "password", "secret"), null);

        ConnectionFormParseResponse reparsed = _service.Parse(DatabaseType.Oracle, built);
        Assert.Equal(Map("dataSource", "orcl", "user", "mes_ro", "password", "secret"), reparsed.Values);
        Assert.Empty(reparsed.Others);
    }

    [Fact]
    public void Build_ClearedFields_RemoveKeyword_NoEmptyValues()
    {
        Assert.Equal("User ID=u",
            _service.Build(DatabaseType.MySql, Map("server", "", "port", "", "database", "", "user", "u", "password", ""), null));
        Assert.Equal("USER ID=u",
            _service.Build(DatabaseType.Oracle, Map("dataSource", "", "user", "u", "password", ""), null));
    }

    [Fact]
    public void Build_Others_AreWritten_AndFieldsOverrideSameKeyword()
    {
        string built = _service.Build(DatabaseType.MySql, Map("server", "h"), new List<ConnectionFormOther>
        {
            new() { Key = "Server", Value = "other-host" },
            new() { Key = "Character Set", Value = "utf8mb4" }
        });

        Assert.Equal("Server=h;Character Set=utf8mb4", built);
    }

    [Fact]
    public void Build_Others_DuplicateKeyword_LastWins()
    {
        string built = _service.Build(DatabaseType.MySql, new Dictionary<string, string?>(), new List<ConnectionFormOther>
        {
            new() { Key = "Maximum Pool Size", Value = "10" },
            new() { Key = "Maximum Pool Size", Value = "20" }
        });

        Assert.Equal("Maximum Pool Size=20", built);
    }

    [Fact]
    public void Build_Others_BlankKeyword_ThrowsClearError()
    {
        ArgumentException error = Assert.Throws<ArgumentException>(() =>
            _service.Build(DatabaseType.MySql, new Dictionary<string, string?>(),
                new List<ConnectionFormOther> { new() { Key = "  ", Value = "x" } }));

        Assert.Contains("关键字", error.Message);
    }

    [Theory]
    [InlineData(DatabaseType.SqlServer, "Nope")]
    [InlineData(DatabaseType.MySql, "Nope")]
    [InlineData(DatabaseType.PostgreSql, "Nope")]
    [InlineData(DatabaseType.Oracle, "NOPE")]
    public void Build_Others_UnsupportedKeyword_ExceptionPropagatesWithDriverMessage(DatabaseType type, string keyword)
    {
        Exception error = Assert.ThrowsAny<Exception>(() =>
            _service.Build(type, new Dictionary<string, string?>(),
                new List<ConnectionFormOther> { new() { Key = keyword, Value = "x" } }));

        Assert.Contains(keyword, error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Build_FieldOrOtherInvalidValue_ExceptionPropagates()
    {
        Assert.ThrowsAny<Exception>(() => _service.Build(DatabaseType.PostgreSql, Map("port", "abc"), null));
        Assert.ThrowsAny<Exception>(() => _service.Build(DatabaseType.PostgreSql, null,
            new List<ConnectionFormOther> { new() { Key = "Port", Value = "abc" } }));
    }

    [Fact]
    public void Build_NonPasswordFieldsAreTrimmed_PasswordKeptVerbatim()
    {
        string built = _service.Build(DatabaseType.MySql,
            Map("server", " h ", "port", " 3307 ", "user", " u ", "password", " p w "), null);

        Assert.Equal("Server=h;Port=3307;User ID=u;Password=\" p w \"", built);
    }

    [Theory]
    [InlineData("p@;ss\"x")]
    [InlineData("p'q")]
    [InlineData(" p w ")]
    [InlineData("a;b=c")]
    public void Build_PasswordWithSpecialCharacters_RoundTrips(string password)
    {
        foreach (DatabaseType type in AllTypes)
        {
            string built = _service.Build(type, Map(HostKey(type), "h", "user", "u", "password", password), null);

            Assert.Equal(password, _service.Parse(type, built).Values["password"]);
        }
    }

    [Theory]
    [InlineData(DatabaseType.MySql, "sslMode", "None")]
    [InlineData(DatabaseType.MySql, "sslMode", "Preferred")]
    [InlineData(DatabaseType.MySql, "sslMode", "Required")]
    [InlineData(DatabaseType.MySql, "sslMode", "VerifyCA")]
    [InlineData(DatabaseType.MySql, "sslMode", "VerifyFull")]
    [InlineData(DatabaseType.MySql, "allowPublicKeyRetrieval", "true")]
    [InlineData(DatabaseType.MySql, "allowPublicKeyRetrieval", "false")]
    [InlineData(DatabaseType.PostgreSql, "sslMode", "Disable")]
    [InlineData(DatabaseType.PostgreSql, "sslMode", "Allow")]
    [InlineData(DatabaseType.PostgreSql, "sslMode", "Prefer")]
    [InlineData(DatabaseType.PostgreSql, "sslMode", "Require")]
    [InlineData(DatabaseType.PostgreSql, "sslMode", "VerifyCA")]
    [InlineData(DatabaseType.PostgreSql, "sslMode", "VerifyFull")]
    [InlineData(DatabaseType.SqlServer, "encrypt", "true")]
    [InlineData(DatabaseType.SqlServer, "encrypt", "false")]
    [InlineData(DatabaseType.SqlServer, "encrypt", "strict")]
    [InlineData(DatabaseType.SqlServer, "trustCert", "true")]
    [InlineData(DatabaseType.SqlServer, "trustCert", "false")]
    [InlineData(DatabaseType.SqlServer, "auth", "windows")]
    public void Build_EverySelectOption_RoundTrips(DatabaseType type, string key, string optionValue)
    {
        string built = _service.Build(type, Map(HostKey(type), "h", key, optionValue), null);

        Assert.Equal(optionValue, _service.Parse(type, built).Values[key]);
    }

    [Theory]
    [InlineData(DatabaseType.SqlServer, "Server=10.0.0.8,1433;Database=MES_PROD;User Id=mes_ro;Password=secret;Encrypt=False;TrustServerCertificate=True;Application Name=mes-web")]
    [InlineData(DatabaseType.MySql, "Server=10.0.0.9;Port=3307;Database=mes;Uid=mes_ro;Pwd=secret;SslMode=None;AllowPublicKeyRetrieval=true;CharSet=utf8mb4")]
    [InlineData(DatabaseType.PostgreSql, "Host=10.0.0.10;Port=5433;Database=mes;Username=mes_ro;Password=secret;SslMode=Prefer;Search Path=mes,public")]
    [InlineData(DatabaseType.Oracle, "Data Source=orcl;User Id=mes_ro;Password=secret;Persist Security Info=False")]
    public void Build_ThenParse_IsStable(DatabaseType type, string raw)
    {
        ConnectionFormParseResponse first = _service.Parse(type, raw);
        string built = _service.Build(type, first.Values, first.Others);
        ConnectionFormParseResponse second = _service.Parse(type, built);

        Assert.Equal(first.Values, second.Values);
        Assert.Equal(OtherText(first), OtherText(second));
    }

    [Fact]
    public void Build_ExplicitDefaultOthers_ArePreserved()
    {
        ConnectionFormParseResponse parsed = _service.Parse(DatabaseType.SqlServer, "Server=h;Pooling=True");

        Assert.Contains("Pooling=True", _service.Build(DatabaseType.SqlServer, parsed.Values, parsed.Others));
    }

    [Fact]
    public void Build_SqlServer_PortAndInstanceAreTrimmed()
    {
        // 服务器 / 端口 / 实例名拼进 Data Source 之前各自去首尾空白（设计 6.5：除密码外的字段都去空白）
        string built = _service.Build(DatabaseType.SqlServer,
            Map("server", " h ", "port", " 1433 ", "instance", " INST "), null);

        Assert.Equal("Data Source=h\\INST,1433", built);
    }
}
