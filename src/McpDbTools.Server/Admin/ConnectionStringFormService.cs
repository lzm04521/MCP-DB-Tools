using System.Data.Common;
using McpDbTools.Server.Configuration;
using Microsoft.Data.SqlClient;
using MySqlConnector;
using Npgsql;
using Oracle.ManagedDataAccess.Client;

namespace McpDbTools.Server.Admin;

/// <summary>
/// 连接字符串表单服务：按数据库类型把连接串拆成表单字段（Parse），或把表单字段拼回连接串（Build）。
/// 拆开与拼回都用各驱动自带的连接串构造器，只做格式转换：不校验连不连得上、不落盘。
/// 无状态，注册为单例。
/// </summary>
public sealed class ConnectionStringFormService
{
    /// <summary>显式写出的一项参数：LowerKey 用于匹配字段，Key 是构造器给出的规范写法。</summary>
    private sealed record Parameter(string LowerKey, string Key, string Value);

    /// <summary>
    /// 把连接串拆成表单。原文为空或全空白 → 空白表单；
    /// 解析失败（未知关键字、格式错误、值非法）→ ParseError 为驱动原始消息，Values 全空、Others 为空，不抛。
    /// </summary>
    public ConnectionFormParseResponse Parse(DatabaseType type, string? connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return BlankForm(type);
        }

        List<Parameter> parameters;
        try
        {
            parameters = SplitCanonical(CreateBuilder(type, connectionString));
        }
        catch (Exception ex)
        {
            // 驱动的原始消息原样返回，不改写
            return BlankForm(type, ex.Message);
        }

        ConnectionFormParseResponse response = BlankForm(type);
        switch (type)
        {
            case DatabaseType.SqlServer:
                ReadSqlServer(parameters, response.Values, response.Others);
                break;
            case DatabaseType.MySql:
                ReadMySql(parameters, response.Values, response.Others);
                break;
            case DatabaseType.PostgreSql:
                ReadPostgreSql(parameters, response.Values, response.Others);
                break;
            case DatabaseType.Oracle:
                ReadOracle(parameters, response.Values, response.Others);
                break;
            default:
                throw new NotSupportedException($"不支持的数据库类型: {type}");
        }

        return response;
    }

    /// <summary>
    /// 把表单拼回连接串，返回构造器的规范输出。
    /// 先写其他参数、再按字段顺序写字段（同名字段覆盖其他参数）；字段为空时移除关键字，不写空值。
    /// 驱动拒绝（关键字不支持、值非法）时异常原样向上抛，由端点转成错误响应。
    /// </summary>
    public string Build(DatabaseType type, IReadOnlyDictionary<string, string?>? values, IReadOnlyList<ConnectionFormOther>? others)
    {
        // 空关键字不交给驱动：驱动对它报的原因很晦涩
        if (others != null && others.Any(other => string.IsNullOrWhiteSpace(other.Key)))
        {
            throw new ArgumentException("其他参数里有关键字为空，请填写或删除该行。");
        }

        DbConnectionStringBuilder typed = CreateBuilder(type, null);
        if (others != null)
        {
            foreach (ConnectionFormOther other in others)
            {
                typed[other.Key.Trim()] = other.Value ?? string.Empty;
            }
        }

        switch (type)
        {
            case DatabaseType.SqlServer:
                WriteSqlServerFields(typed, values);
                break;
            case DatabaseType.MySql:
                WriteMySqlFields(typed, values);
                break;
            case DatabaseType.PostgreSql:
                WritePostgreSqlFields(typed, values);
                break;
            case DatabaseType.Oracle:
                WriteOracleFields(typed, values);
                break;
            default:
                throw new NotSupportedException($"不支持的数据库类型: {type}");
        }

        return typed.ConnectionString;
    }

    private static ConnectionFormParseResponse BlankForm(DatabaseType type, string? parseError = null)
    {
        IReadOnlyList<ConnectionFormField> fields = ConnectionFormFields.For(type);
        return new ConnectionFormParseResponse
        {
            DatabaseType = type,
            Fields = fields.ToList(),
            Values = fields.ToDictionary(field => field.Key, _ => (string?)string.Empty),
            Others = new List<ConnectionFormOther>(),
            ParseError = parseError
        };
    }

    private static DbConnectionStringBuilder CreateBuilder(DatabaseType type, string? connectionString)
    {
        // null（拼回时新建空构造器）统一成空串：MySqlConnector 的构造函数参数不接受 null
        string raw = connectionString ?? string.Empty;
        return type switch
        {
            DatabaseType.SqlServer => new SqlConnectionStringBuilder(raw),
            DatabaseType.MySql => new MySqlConnectionStringBuilder(raw),
            DatabaseType.Oracle => new OracleConnectionStringBuilder(raw),
            DatabaseType.PostgreSql => new NpgsqlConnectionStringBuilder(raw),
            _ => throw new NotSupportedException($"不支持的数据库类型: {type}")
        };
    }

    /// <summary>
    /// 取出显式写出的全部参数。类型化构造器的规范输出只含显式写出的关键字（含值等于驱动默认值的），
    /// 把它交给通用构造器重新拆开即得每项的字符串值（引号已去掉）。
    /// 通用构造器只认小写关键字，规范大小写从类型化构造器的 Keys 取；取不到时用小写原样。
    /// </summary>
    private static List<Parameter> SplitCanonical(DbConnectionStringBuilder typed)
    {
        var generic = new DbConnectionStringBuilder { ConnectionString = typed.ConnectionString };
        var canonicalSpelling = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string key in typed.Keys)
        {
            canonicalSpelling[key.ToLowerInvariant()] = key;
        }

        var parameters = new List<Parameter>(generic.Count);
        foreach (string lowerKey in generic.Keys)
        {
            string value = generic[lowerKey]?.ToString() ?? string.Empty;
            parameters.Add(new Parameter(lowerKey, canonicalSpelling.GetValueOrDefault(lowerKey, lowerKey), value));
        }

        return parameters;
    }

    private static void ReadSqlServer(List<Parameter> parameters, Dictionary<string, string?> values, List<ConnectionFormOther> others)
    {
        // 认证方式总有值：没写 Integrated Security 或写成假，都按账号密码
        values["auth"] = "sql";
        foreach (Parameter parameter in parameters)
        {
            switch (parameter.LowerKey)
            {
                case "data source":
                    (string server, string port, string instance) = SqlServerDataSource.Split(parameter.Value);
                    values["server"] = server;
                    values["port"] = port;
                    values["instance"] = instance;
                    break;
                case "initial catalog":
                    values["database"] = parameter.Value;
                    break;
                case "integrated security":
                    values["auth"] = bool.TryParse(parameter.Value, out bool integrated) && integrated ? "windows" : "sql";
                    break;
                case "user id":
                    values["user"] = parameter.Value;
                    break;
                case "password":
                    values["password"] = parameter.Value;
                    break;
                case "encrypt":
                    // Strict 是驱动的独立取值，三态表示不了，单独保留
                    values["encrypt"] = string.Equals(parameter.Value, "Strict", StringComparison.OrdinalIgnoreCase)
                        ? "strict"
                        : ToTriState(parameter.Value);
                    break;
                case "trust server certificate":
                    values["trustCert"] = ToTriState(parameter.Value);
                    break;
                default:
                    AddOther(others, parameter);
                    break;
            }
        }
    }

    private static void ReadMySql(List<Parameter> parameters, Dictionary<string, string?> values, List<ConnectionFormOther> others)
    {
        foreach (Parameter parameter in parameters)
        {
            switch (parameter.LowerKey)
            {
                case "server":
                    values["server"] = parameter.Value;
                    break;
                case "port":
                    values["port"] = parameter.Value;
                    break;
                case "database":
                    values["database"] = parameter.Value;
                    break;
                case "user id":
                    values["user"] = parameter.Value;
                    break;
                case "password":
                    values["password"] = parameter.Value;
                    break;
                case "ssl mode":
                    values["sslMode"] = parameter.Value;
                    break;
                case "allow public key retrieval":
                    values["allowPublicKeyRetrieval"] = ToTriState(parameter.Value);
                    break;
                default:
                    AddOther(others, parameter);
                    break;
            }
        }
    }

    private static void ReadPostgreSql(List<Parameter> parameters, Dictionary<string, string?> values, List<ConnectionFormOther> others)
    {
        foreach (Parameter parameter in parameters)
        {
            switch (parameter.LowerKey)
            {
                case "host":
                    values["host"] = parameter.Value;
                    break;
                case "port":
                    values["port"] = parameter.Value;
                    break;
                case "database":
                    values["database"] = parameter.Value;
                    break;
                case "username":
                    values["user"] = parameter.Value;
                    break;
                case "password":
                    values["password"] = parameter.Value;
                    break;
                case "ssl mode":
                    values["sslMode"] = parameter.Value;
                    break;
                default:
                    AddOther(others, parameter);
                    break;
            }
        }
    }

    private static void ReadOracle(List<Parameter> parameters, Dictionary<string, string?> values, List<ConnectionFormOther> others)
    {
        foreach (Parameter parameter in parameters)
        {
            switch (parameter.LowerKey)
            {
                case "data source":
                    values["dataSource"] = parameter.Value;
                    break;
                case "user id":
                    values["user"] = parameter.Value;
                    break;
                case "password":
                    values["password"] = parameter.Value;
                    break;
                default:
                    AddOther(others, parameter);
                    break;
            }
        }
    }

    private static void WriteSqlServerFields(DbConnectionStringBuilder builder, IReadOnlyDictionary<string, string?>? values)
    {
        // 端口和实例名都为空时服务器原样作为 Data Source，保证没拆的形式（tcp:、LocalDB 等）原样往返；
        // 三项各自去首尾空白后再拼（设计：除密码外的字段都去空白）
        WriteTextField(builder, "Data Source", SqlServerDataSource.Format(
            FieldValue(values, "server").Trim(), FieldValue(values, "port").Trim(), FieldValue(values, "instance").Trim()));
        WriteTextField(builder, "Initial Catalog", FieldValue(values, "database"));

        // Windows 身份验证不带账号密码；账号密码认证不写 Integrated Security
        //（原文显式写的 False 属于驱动默认值，重新生成时被省略，语义不变）
        if (FieldValue(values, "auth") == "windows")
        {
            builder["Integrated Security"] = true;
            builder.Remove("User ID");
            builder.Remove("Password");
        }
        else
        {
            builder.Remove("Integrated Security");
            WriteTextField(builder, "User ID", FieldValue(values, "user"));
            WriteTextField(builder, "Password", FieldValue(values, "password"), isPassword: true);
        }

        switch (FieldValue(values, "encrypt"))
        {
            case "true":
                builder["Encrypt"] = true;
                break;
            case "false":
                builder["Encrypt"] = false;
                break;
            case "strict":
                builder["Encrypt"] = "Strict";
                break;
            default:
                builder.Remove("Encrypt");
                break;
        }

        WriteTriStateField(builder, "Trust Server Certificate", FieldValue(values, "trustCert"));
    }

    private static void WriteMySqlFields(DbConnectionStringBuilder builder, IReadOnlyDictionary<string, string?>? values)
    {
        WriteTextField(builder, "Server", FieldValue(values, "server"));
        WriteTextField(builder, "Port", FieldValue(values, "port"));
        WriteTextField(builder, "Database", FieldValue(values, "database"));
        WriteTextField(builder, "User ID", FieldValue(values, "user"));
        WriteTextField(builder, "Password", FieldValue(values, "password"), isPassword: true);
        WriteTextField(builder, "SSL Mode", FieldValue(values, "sslMode"));
        WriteTriStateField(builder, "Allow Public Key Retrieval", FieldValue(values, "allowPublicKeyRetrieval"));
    }

    private static void WritePostgreSqlFields(DbConnectionStringBuilder builder, IReadOnlyDictionary<string, string?>? values)
    {
        WriteTextField(builder, "Host", FieldValue(values, "host"));
        WriteTextField(builder, "Port", FieldValue(values, "port"));
        WriteTextField(builder, "Database", FieldValue(values, "database"));
        WriteTextField(builder, "Username", FieldValue(values, "user"));
        WriteTextField(builder, "Password", FieldValue(values, "password"), isPassword: true);
        WriteTextField(builder, "SSL Mode", FieldValue(values, "sslMode"));
    }

    private static void WriteOracleFields(DbConnectionStringBuilder builder, IReadOnlyDictionary<string, string?>? values)
    {
        WriteTextField(builder, "DATA SOURCE", FieldValue(values, "dataSource"));
        WriteTextField(builder, "USER ID", FieldValue(values, "user"));
        WriteTextField(builder, "PASSWORD", FieldValue(values, "password"), isPassword: true);
    }

    /// <summary>取字段值：values 为 null、没有该 key 或值为 null 时当空串。</summary>
    private static string FieldValue(IReadOnlyDictionary<string, string?>? values, string key)
        => values?.GetValueOrDefault(key) ?? string.Empty;

    /// <summary>
    /// 写一个文本字段：为空则移除关键字（回到驱动默认，输出里省略），否则写入。
    /// 密码原样写入，其余字段先去掉首尾空白。
    /// </summary>
    private static void WriteTextField(DbConnectionStringBuilder builder, string keyword, string value, bool isPassword = false)
    {
        string text = isPassword ? value : value.Trim();
        if (text.Length == 0)
        {
            builder.Remove(keyword);
            return;
        }

        builder[keyword] = text;
    }

    /// <summary>写一个三态字段："true" / "false" 写成布尔值，其余（含空串）移除关键字。</summary>
    private static void WriteTriStateField(DbConnectionStringBuilder builder, string keyword, string value)
    {
        switch (value)
        {
            case "true":
                builder[keyword] = true;
                break;
            case "false":
                builder[keyword] = false;
                break;
            default:
                builder.Remove(keyword);
                break;
        }
    }

    /// <summary>布尔取值归一成 "true" / "false"（构造器的规范输出是 True / False），其余原样。</summary>
    private static string ToTriState(string value)
        => bool.TryParse(value, out bool flag) ? (flag ? "true" : "false") : value;

    private static void AddOther(List<ConnectionFormOther> others, Parameter parameter)
        => others.Add(new ConnectionFormOther { Key = parameter.Key, Value = parameter.Value });
}
