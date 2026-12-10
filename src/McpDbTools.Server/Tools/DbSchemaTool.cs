using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using McpDbTools.Server.Audit;
using McpDbTools.Server.Configuration;
using McpDbTools.Server.Database;
using ModelContextProtocol.Server;

namespace McpDbTools.Server.Tools;

/// <summary>
/// db_schema 元数据探索工具：两级按需加载（与 db_list 哲学一致）+ 模糊搜索。
/// 不传 table 返回表清单（schema/表名/注释/估算行数）；传 table 标识符返回该表列/索引/外键三段（可选 sample 采样）；
/// table 含 % 为表名模糊搜索（% 通配、_ 字面）；column 参数按列名（可含 %）反查含该列的表。
/// 单表模式：Oracle 先解析归属（查不到再按同义词试一跳），查不到返回 TABLE_NOT_FOUND 并附相近表；
/// 归属有歧义或经同义词解析时，在所有段之后追加说明行（每条一行）。
/// text 返回：头部状态行（含总耗时）+ 每段 "# 段名 (行数) 耗时" + 表头 + TSV（与 db_query 同一编码）。
/// </summary>
[McpServerToolType]
public sealed class DbSchemaTool
{
    private static readonly Regex TableIdentifierPattern = new(
        @"^[A-Za-z][A-Za-z0-9_$#]*(\.[A-Za-z][A-Za-z0-9_$#]*)?$", RegexOptions.Compiled);

    // 模糊搜索模式值字符白名单（% 通配、_ 字面）：拒绝引号/空白/点，杜绝拼接与 schema 歧义
    private static readonly Regex LikePatternPattern = new(@"^[A-Za-z0-9_$#%]+$", RegexOptions.Compiled);

    private readonly ConfigStore _configStore;
    private readonly DatabaseProviderFactory _providerFactory;
    private readonly AuditLogger _audit;
    private readonly IQueryConcurrencyLimiter _limiter;

    public DbSchemaTool(ConfigStore configStore, DatabaseProviderFactory providerFactory, AuditLogger audit, IQueryConcurrencyLimiter limiter)
    {
        _configStore = configStore;
        _providerFactory = providerFactory;
        _audit = audit;
        _limiter = limiter;
    }

    /// <summary>
    /// 列出数据库元数据。project=项目名(必填)；environment 可选(缺省用项目 defaultEnvironment)；
    /// table 可选——不传返回表清单(schema/表名/注释/行数)，传标识符返回该表列/索引/外键三段，含 % 为表名模糊搜索(%通配、_字面)；
    /// column 可选——按列名(可含%)反查含该列的表，与 table/sample 互斥；
    /// sample 可选(>0 时附 SELECT * 采样前 N 行,需配合 table 精确标识符)。
    /// text 返回：首行状态行（含总耗时），每段 "# 段名 (行数) 耗时" + 列名行 + TSV 数据(\N=NULL)。
    /// </summary>
    [McpServerTool(Name = "db_schema")]
    [Description("查看数据库结构：表清单、某表的列/索引/外键、按列名反查表。查表结构用它，不必手写 information_schema 等系统视图查询。")]
    public async Task<string> GetSchema(
        [Description("项目名，用 db_list 查")] string project,
        [Description("环境名，缺省用项目默认环境")] string? environment = null,
        [Description("表名，可带 用户.表 前缀；不传返回表清单，含 % 为模糊搜表名")] string? table = null,
        [Description("列名，可含 %；返回含该列的表")] string? column = null,
        [Description("采样行数，附带该表前 N 行数据，需传精确的 table")] int? sample = null,
        CancellationToken cancellationToken = default)
    {
        // 审计耗时：覆盖分流后全部执行路径（元数据段 + 采样），工具层统一计时
        var sw = Stopwatch.StartNew();

        // 1/2. 解析项目与环境（与 db_query 同一矩阵）
        ResolvedConfig config = _configStore.GetResolved();
        if (!config.Projects.TryGetValue(project, out ResolvedProject? proj))
        {
            return QueryResult.Fail(project, "Unknown", $"项目不存在: {project}", "PROJECT_NOT_FOUND", environment: environment).Serialize();
        }
        string env = string.IsNullOrWhiteSpace(environment) ? (proj.DefaultEnvironment ?? string.Empty) : environment;
        if (string.IsNullOrWhiteSpace(env))
        {
            string available = string.Join(", ", proj.Environments.Keys);
            return QueryResult.Fail(project, "Unknown", $"未指定环境，且项目 {project} 未配置 defaultEnvironment。可用环境: {available}", "ENVIRONMENT_REQUIRED", environment: environment).Serialize();
        }
        if (!proj.Environments.TryGetValue(env, out ResolvedDatabase? db))
        {
            string available = string.Join(", ", proj.Environments.Keys);
            return QueryResult.Fail(project, "Unknown", $"环境不存在: {env}。项目 {project} 可用环境: {available}", "ENVIRONMENT_NOT_FOUND", environment: env).Serialize();
        }

        // 3. 参数校验与模式分流：column 反查 / table 模糊 / table 详情 / 表清单。
        //    模糊模式值字符白名单（拒绝引号/空白/点）+ 值一律参数化；sample 需 table 精确标识符（采样拼接表名无法参数化）
        bool hasColumn = !string.IsNullOrWhiteSpace(column);
        bool hasTable = !string.IsNullOrWhiteSpace(table);
        bool tableFuzzy = hasTable && table!.Contains('%');

        if (hasColumn && hasTable)
        {
            return QueryResult.Fail(project, db.Type.ToString(), "column 与 table 参数互斥：反查列名用 column，查表结构用 table。", "PARAMETER_ERROR", environment: env).Serialize();
        }
        if (hasColumn && !LikePatternPattern.IsMatch(column!))
        {
            return QueryResult.Fail(project, db.Type.ToString(), $"column 参数含非法字符（仅支持字母/数字/下划线/$/#/%）: {column}", "PARAMETER_ERROR", environment: env).Serialize();
        }
        if (hasColumn && sample is > 0)
        {
            return QueryResult.Fail(project, db.Type.ToString(), "column 反查不支持 sample。", "PARAMETER_ERROR", environment: env).Serialize();
        }
        if (tableFuzzy)
        {
            if (sample is > 0)
            {
                return QueryResult.Fail(project, db.Type.ToString(), "table 模糊搜索不支持 sample（采样需精确表名）。", "PARAMETER_ERROR", environment: env).Serialize();
            }
            if (!LikePatternPattern.IsMatch(table!))
            {
                return QueryResult.Fail(project, db.Type.ToString(), $"table 模糊模式含非法字符（仅支持字母/数字/下划线/$/#/%）: {table}", "PARAMETER_ERROR", environment: env).Serialize();
            }
        }
        else if (hasTable && !TableIdentifierPattern.IsMatch(table!))
        {
            return QueryResult.Fail(project, db.Type.ToString(), $"table 参数不是合法标识符（仅支持字母/数字/下划线/$/#，可带 schema 前缀）: {table}", "PARAMETER_ERROR", environment: env).Serialize();
        }
        // PostgreSQL 带前缀在参数校验阶段拒绝：与 TABLE_NOT_FOUND 区分开（不是表不存在，是不支持这种写法）。
        // 必须带 hasTable 前置条件：查表清单时 table 为 null，参数校验段没有 try/catch
        if (hasTable && db.Type == DatabaseType.PostgreSql && table!.Contains('.'))
        {
            return QueryResult.Fail(project, db.Type.ToString(), "PostgreSQL 暂不支持带 schema 前缀的表名，请只传表名", "PARAMETER_ERROR", environment: env).Serialize();
        }
        int sampleRows = (sample is > 0) ? sample.Value : 0;
        if (sampleRows > 0 && !hasTable)
        {
            return QueryResult.Fail(project, db.Type.ToString(), "sample 参数需配合 table 使用。", "PARAMETER_ERROR", environment: env).Serialize();
        }

        // 4/5. 执行元数据查询（同一并发闸门），按模式分流
        IDatabaseProvider provider = _providerFactory.Get(db.Type);
        string header;
        string auditLabel;
        List<SchemaSection> sections;
        SchemaSection? sampleSection = null;
        List<string> notes = new(); // 说明行（归属歧义、同义词解析）：拼在所有段之后，每条一行

        if (hasColumn)
        {
            string raw = column!.Trim();
            bool columnFuzzy = raw.Contains('%');
            string searchSql = SchemaDialects.ColumnSearchSql(db.Type, exact: !columnFuzzy);
            string searchValue = columnFuzzy ? SchemaDialects.EscapeLikePattern(raw) : raw;
            QueryResult r = await RunSearchAsync(provider, project, env, db, searchSql, searchValue, $"db_schema:column:{raw}", sw, cancellationToken);
            if (!r.Success)
            {
                return r.Serialize();
            }
            header = $"column={raw}";
            auditLabel = $"db_schema:column:{raw}";
            sections = new List<SchemaSection> { new("matches", r) };
        }
        else if (tableFuzzy)
        {
            string searchSql = SchemaDialects.TablesLikeSql(db.Type);
            QueryResult r = await RunSearchAsync(provider, project, env, db, searchSql, SchemaDialects.EscapeLikePattern(table!), $"db_schema:{table}", sw, cancellationToken);
            if (!r.Success)
            {
                return r.Serialize();
            }
            header = $"tables~{table}";
            auditLabel = $"db_schema:{table}";
            sections = new List<SchemaSection> { new("tables", r) };
        }
        else
        {
            IReadOnlyList<SchemaSection> loaded;
            // 归属解析的结果要在 try 之外拼采样语句：变量声明在 try 之前，解析本身仍在 try 内
            SchemaTarget? target = hasTable ? SchemaTarget.Parse(table!) : null;
            string? owner = null;
            string? tableForSections = hasTable ? table : null; // SQL Server 原样传入：三段模板原生支持 schema 前缀
            bool viaSynonym = false; // 经同义词解析出真实表：采样语句用入参原样（同义词名本身能被 SQL 解析）
            // 归属解析处理的是数据库行数据，与 provider 调用放在同一个 try 里：非预期异常同样记审计后返回失败，不逃逸到 SDK 层。
            // RunSearchAsync 自带 try/catch（限流 / 取消 / 异常都已兜成 FAIL 结果并记审计），这里的 catch 不会重复处理它们
            try
            {
                // 单表模式先确定归属（使用审计 T5 / T3）：Oracle 查这个名字在哪些用户下并选一个（查不到再按同义词试一跳），
                // MySQL 带前缀时取前缀里的库名；SQL Server 原样传入（三段模板原生支持 schema 前缀）。
                // 查不到直接返回 TABLE_NOT_FOUND（使用审计 T8），不执行三段查询与采样。
                if (target is not null && db.Type == DatabaseType.Oracle)
                {
                    // 带用户的三段模板按表名等值匹配：表名用去掉前缀的部分
                    tableForSections = target.Table;
                    QueryResult owners = await RunSearchAsync(provider, project, env, db, SchemaDialects.OracleTableOwnersSql,
                        target.Table, $"db_schema:{table} 归属", sw, cancellationToken, auditSuccess: true);
                    if (!owners.Success)
                    {
                        return owners.Serialize(); // 归属查询失败（连接、超时等）原样返回
                    }
                    owner = SchemaTarget.PickOwner(owners.Rows, target.Owner);

                    SchemaTarget? redirected = null;
                    if (owner is null && target.Owner is null)
                    {
                        // 查不到且不带前缀：按同义词再试一跳（带前缀的名字不做同义词解析）
                        QueryResult synonyms = await RunSearchAsync(provider, project, env, db, SchemaDialects.OracleSynonymSql,
                            target.Table, $"db_schema:{table} 同义词", sw, cancellationToken, auditSuccess: true);
                        if (!synonyms.Success)
                        {
                            return synonyms.Serialize();
                        }
                        redirected = SchemaTarget.FromSynonymRows(synonyms.Rows);
                        if (redirected is not null)
                        {
                            QueryResult redirectedOwners = await RunSearchAsync(provider, project, env, db, SchemaDialects.OracleTableOwnersSql,
                                redirected.Table, $"db_schema:{redirected.Owner}.{redirected.Table} 归属", sw, cancellationToken, auditSuccess: true);
                            if (!redirectedOwners.Success)
                            {
                                return redirectedOwners.Serialize();
                            }
                            owner = SchemaTarget.PickOwner(redirectedOwners.Rows, redirected.Owner);
                        }
                    }

                    if (owner is null)
                    {
                        return await TableNotFoundAsync(provider, project, env, db, table!, sw, cancellationToken);
                    }

                    if (redirected is not null)
                    {
                        // 三段查被指向的表；状态行与审计仍用入参原样
                        tableForSections = redirected.Table;
                        viaSynonym = true;
                        notes.Add($"提示: {table} 是同义词，已按 {redirected.Owner}.{redirected.Table} 查询");
                    }
                    else if (SchemaTarget.NeedsAmbiguityNote(owners.Rows, target.Owner))
                    {
                        notes.Add(FormatAmbiguityNote(table!, owners.Rows, owner));
                    }
                }
                else if (target is not null && db.Type == DatabaseType.MySql)
                {
                    // 一个连接对应一个库，没有歧义：不做归属查询、不加说明行。带前缀时按前缀里的库名查，
                    // 带库的模板用 TABLE_NAME = @table 等值匹配，所以表名用去掉前缀的部分
                    owner = target.Owner;
                    tableForSections = target.Table;
                }

                {
                    await using IAsyncDisposable slot = await _limiter.AcquireAsync(project, env, db, cancellationToken);
                    loaded = await provider.GetSchemaAsync(project, db, tableForSections, owner, cancellationToken);
                }

                // provider 报查不到（列段 0 行，TABLE_NOT_FOUND）时走统一的「查不到」返回：文案换成入参原样并附相近表。
                // 上面先用独立块释放并发闸门：限流器不可重入，拿着闸门去查相近表会在 maxConcurrency = 1 的环境里等满排队超时
                if (loaded.Count == 1 && !loaded[0].Result.Success && loaded[0].Result.ErrorCode == "TABLE_NOT_FOUND")
                {
                    return await TableNotFoundAsync(provider, project, env, db, table!, sw, cancellationToken);
                }
            }
            catch (QueryRateLimitedException ex)
            {
                _audit.Log(MakeEntry(project, env, db.Type.ToString(), $"db_schema:{table ?? "(清单)"}", 0, sw.ElapsedMilliseconds, false, ex.Message));
                return QueryResult.Fail(project, db.Type.ToString(), ex.Message, "RATE_LIMITED", environment: env).Serialize();
            }
            catch (OperationCanceledException)
            {
                _audit.Log(MakeEntry(project, env, db.Type.ToString(), $"db_schema:{table ?? "(清单)"}", 0, sw.ElapsedMilliseconds, false, "查询被取消（客户端超时或中断）"));
                return QueryResult.Fail(project, db.Type.ToString(), "查询被取消", "QUERY_CANCELED", environment: env).Serialize();
            }
            catch (Exception ex)
            {
                // 非 DbException 逃逸异常（provider 仅包装 DbException/TimeoutException；归属解析拿到不合约定的行数据也走这里）：
                // 记审计后返回失败，防止单查询异常逃逸不记审计或崩到 SDK 层（与 DbQueryTool 阶段 3 同模式）
                _audit.Log(MakeEntry(project, env, db.Type.ToString(), $"db_schema:{table ?? "(清单)"}", 0, sw.ElapsedMilliseconds, false, $"未处理异常: {ex.GetType().Name}: {ex.Message}"));
                return QueryResult.Fail(project, db.Type.ToString(), $"未处理异常: {ex.Message}", "QUERY_UNHANDLED", environment: env).Serialize();
            }

            // 段失败短路透传；TABLE_NOT_FOUND 已在 try 内走统一的「查不到」返回，其余错误码照旧透传
            if (loaded.Count == 1 && !loaded[0].Result.Success)
            {
                _audit.Log(MakeEntry(project, env, db.Type.ToString(), $"db_schema:{table ?? "(清单)"}", 0, sw.ElapsedMilliseconds, false, loaded[0].Result.Error));
                return loaded[0].Result.Serialize();
            }
            sections = new List<SchemaSection>(loaded);
            header = hasTable ? $"table={table}" : "tables";
            auditLabel = $"db_schema:{table ?? "(清单)"}";

            // sample 采样（表名已过标识符校验；内部生成语句不进 SqlGuard 校验路径）。
            // 采样语句服务端限行（使用审计 T7）：行数与执行上限同取 cappedRows，服务端不会多返回行把采样段标成 truncated
            if (sampleRows > 0)
            {
                // 表名取法：入参带前缀 / 同义词名 / 其余方言用入参原样（均已过标识符校验）；
                // Oracle 不带前缀且经归属解析时用「归属用户.表名」，否则采样会落到登录账号的默认 schema 下找不到表
                string sampleTable = table!;
                bool skipSample = false;
                if (db.Type == DatabaseType.Oracle && target?.Owner is null && !viaSynonym)
                {
                    // IsPlainIdentifier 只看点号后的末段：采样语句不经 SqlGuard，用户名整串带点号会把它前面那段不受校验地拼进语句
                    if (owner is not null && !owner.Contains('.') && QueryErrorAssist.IsPlainIdentifier(owner))
                    {
                        sampleTable = $"{owner}.{tableForSections}";
                    }
                    else
                    {
                        skipSample = true;
                        notes.Add("提示: 未采样：所属用户名不是常规标识符");
                    }
                }

                if (!skipSample)
                {
                    int cappedRows = Math.Min(sampleRows, db.MaxRows);
                    // NOLOCK / WITH 任一被该环境禁用就不加提示：采样语句不经 SqlGuard，只能由工具自己尊重关键字设置
                    bool noLock = db.Type == DatabaseType.SqlServer
                        && !db.DisabledKeywords.Contains("NOLOCK")
                        && !db.DisabledKeywords.Contains("WITH");
                    QueryResult sampleResult;
                    try
                    {
                        await using IAsyncDisposable slot = await _limiter.AcquireAsync(project, env, db, cancellationToken);
                        sampleResult = await provider.ExecuteQueryAsync(project, db,
                            SampleSqlBuilder.Build(db.Type, sampleTable, cappedRows, noLock), cappedRows, cancellationToken);
                    }
                    catch (QueryRateLimitedException ex)
                    {
                        // 限流落在采样阶段时列 / 索引 / 外键已经取到，后果与采样失败相同：包成失败的采样结果，落到下面同一个降级分支
                        sampleResult = QueryResult.Fail(project, db.Type.ToString(), ex.Message, "RATE_LIMITED", environment: env);
                    }
                    catch (OperationCanceledException)
                    {
                        // 客户端在采样阶段取消：与三段块的处理一致（客户端已经放弃，返回 OK + 三段没有意义）。
                        // provider 只在外部取消时抛这个异常（内部超时已被包成失败结果），所以这里接到的就是客户端取消
                        _audit.Log(MakeEntry(project, env, db.Type.ToString(), $"db_schema:{table} sample", 0, sw.ElapsedMilliseconds, false, "查询被取消（客户端超时或中断）"));
                        return QueryResult.Fail(project, db.Type.ToString(), "查询被取消", "QUERY_CANCELED", environment: env).Serialize();
                    }
                    if (sampleResult.Success)
                    {
                        sampleSection = new SchemaSection("sample", sampleResult);
                    }
                    else
                    {
                        // 采样失败（含限流）不影响结构信息：记失败审计，提示拼在所有段之后（不整单 FAIL）
                        _audit.Log(MakeEntry(project, env, db.Type.ToString(), $"db_schema:{table} sample", 0, sw.ElapsedMilliseconds, false, sampleResult.Error));
                        notes.Add($"提示: 采样失败: {sampleResult.Error}");
                    }
                }
            }
        }

        // 7. 审计 + 组装返回（text：头部状态行（含总耗时）+ 每段 "# 段名 (行数) 耗时" + 表头 + TSV，段体复用 QueryResult 同一编码）
        // 成功路径与 db_query 一致落 result_json（多段 sections 格式），Admin 详情可见查询结果
        List<SchemaSection> allSections = sampleSection is null ? sections : sections.Append(sampleSection).ToList();
        int totalRows = allSections.Sum(s => s.Result.RowCount);
        _audit.Log(MakeEntry(project, env, db.Type.ToString(), auditLabel, totalRows, sw.ElapsedMilliseconds, true, null,
            resultJson: AuditLogger.SerializeSections(allSections)));

        var sb = new StringBuilder();
        sb.Append("OK ").Append(header)
            .Append(" @").Append(project).Append('/').Append(env)
            .Append(" (").Append(db.Type.ToString().ToLowerInvariant()).Append(')')
            .Append(' ').Append(QueryResult.FormatElapsed(sw.ElapsedMilliseconds)); // 工具层总耗时（含排队、采样）
        foreach (SchemaSection section in allSections)
        {
            sb.Append("\n# ").Append(section.Name).Append(" (").Append(section.Result.RowCount).Append(')')
                .Append(' ').Append(QueryResult.FormatElapsed(section.Result.ExecutionTimeMs)); // 该段查询自己的耗时
            if (section.Result.Truncated) sb.Append(" [truncated]");
            section.Result.AppendTextBody(sb);
        }
        // 说明行拼在所有段之后（含 sample 段），每条一行；位置与 db_query 的慢查询提示相同，不影响「段以 "# 段名 (行数)" 起始」的解析
        foreach (string note in notes)
        {
            sb.Append('\n').Append(note);
        }
        return sb.ToString();
    }

    /// <summary>
    /// 「查不到」的统一返回（使用审计 T8）：不执行三段查询与采样。文案里的表名按用户写法回显；
    /// 相近表用点号后那一段做模糊搜索（不带用户 / schema 限定，四种方言一致），查询经 <see cref="RunSearchAsync"/>，
    /// 限流 / 取消 / 异常的审计约定相同，查询失败时只返回前半句。最后记一条失败审计。
    /// </summary>
    private async Task<string> TableNotFoundAsync(
        IDatabaseProvider provider, string project, string env, ResolvedDatabase db, string table, Stopwatch sw, CancellationToken ct)
    {
        string message = SchemaTarget.NotFoundMessage(table);
        QueryResult search = await RunSearchAsync(provider, project, env, db, SchemaDialects.TablesLikeSql(db.Type),
            $"%{SchemaDialects.EscapeLikePattern(SchemaTarget.Parse(table).Table)}%", $"db_schema:{table} 相近表", sw, ct, auditSuccess: true);
        if (search.Success)
        {
            // TablesLikeSql 列序：schema_name, table_name, ...——候选取表名去重（同表名多 schema 只展示一次）
            List<string> candidates = search.Rows
                .Select(row => row.Length > 1 ? row[1]?.ToString() : null)
                .Where(s => !string.IsNullOrEmpty(s))
                .Select(s => s!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            message += "。" + QueryErrorAssist.FormatTableAssist(candidates);
        }

        _audit.Log(MakeEntry(project, env, db.Type.ToString(), $"db_schema:{table}", 0, sw.ElapsedMilliseconds, false, message));
        return QueryResult.Fail(project, db.Type.ToString(), message, "TABLE_NOT_FOUND", environment: env).Serialize();
    }

    /// <summary>歧义说明行（使用审计 T5）：不带前缀、多个用户重名且当前 schema 下没有时，说明替用户选了谁、怎么指定用户。</summary>
    private static string FormatAmbiguityNote(string table, IReadOnlyList<object?[]> ownerRows, string chosenOwner)
    {
        // 排序与去重用 Ordinal，与 SchemaTarget 选用户的比较器相同：文案里的先后与「并列时取用户名排序靠前的」一致
        List<string> owners = ownerRows
            .Select(row => row[0]?.ToString())
            .Where(name => !string.IsNullOrEmpty(name))
            .Select(name => name!)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();
        const int maxListed = 4;
        string listed = owners.Count > maxListed
            ? $"{string.Join("、", owners.Take(maxListed))} 等 {owners.Count} 个"
            : string.Join("、", owners);
        return $"提示: 表 {table} 在多个用户下存在（{listed}），当前账号默认 schema 下没有，已显示 {chosenOwner}（列数最多，并列时取用户名排序靠前的）；要查指定用户请写 用户名.表名";
    }

    /// <summary>
    /// 单条元数据搜索查询：同一并发闸门。失败一律记审计（限流 / 取消 / 异常同样记审计并兜成 FAIL 结果），失败结果由调用方透传。
    /// <para>
    /// 成功是否记审计由 <paramref name="auditSuccess"/> 决定：Oracle 单表模式的内部字典查询（归属 / 同义词 / 被指向表的归属、
    /// 查不到后的相近表）传 true——它们的结果只用于后续解析和提示文案，不进调用方记录的结果审计，不记就无从统计次数与耗时；
    /// 模糊搜表名与列名反查保持 false——它们的结果由调用方的总审计（带 result_json）记录，再记就重复了。
    /// 成功审计 rowCount 取结果行数、耗时与失败审计一样取工具层计时（与总审计同一口径），不记 result_json。
    /// </para>
    /// </summary>
    private async Task<QueryResult> RunSearchAsync(
        IDatabaseProvider provider, string project, string env, ResolvedDatabase db,
        string sql, string value, string auditLabel, Stopwatch sw, CancellationToken ct, bool auditSuccess = false)
    {
        try
        {
            await using IAsyncDisposable slot = await _limiter.AcquireAsync(project, env, db, ct);
            QueryResult r = await provider.ExecuteSchemaQueryAsync(project, db, sql, value, ct);
            if (!r.Success)
            {
                _audit.Log(MakeEntry(project, env, db.Type.ToString(), auditLabel, 0, sw.ElapsedMilliseconds, false, r.Error));
            }
            else if (auditSuccess)
            {
                _audit.Log(MakeEntry(project, env, db.Type.ToString(), auditLabel, r.RowCount, sw.ElapsedMilliseconds, true, null));
            }
            return r;
        }
        catch (QueryRateLimitedException ex)
        {
            _audit.Log(MakeEntry(project, env, db.Type.ToString(), auditLabel, 0, sw.ElapsedMilliseconds, false, ex.Message));
            return QueryResult.Fail(project, db.Type.ToString(), ex.Message, "RATE_LIMITED", environment: env);
        }
        catch (OperationCanceledException)
        {
            _audit.Log(MakeEntry(project, env, db.Type.ToString(), auditLabel, 0, sw.ElapsedMilliseconds, false, "查询被取消（客户端超时或中断）"));
            return QueryResult.Fail(project, db.Type.ToString(), "查询被取消", "QUERY_CANCELED", environment: env);
        }
        catch (Exception ex)
        {
            _audit.Log(MakeEntry(project, env, db.Type.ToString(), auditLabel, 0, sw.ElapsedMilliseconds, false, $"未处理异常: {ex.GetType().Name}: {ex.Message}"));
            return QueryResult.Fail(project, db.Type.ToString(), $"未处理异常: {ex.Message}", "QUERY_UNHANDLED", environment: env);
        }
    }

    private static AuditEntry MakeEntry(string project, string environment, string dbType, string sql, int rowCount, long elapsedMs, bool success, string? error, string? resultJson = null) => new()
    {
        Time = AuditLogger.NowUtcIso(),
        Project = project,
        Environment = environment,
        DatabaseType = dbType,
        Sql = sql,
        RowCount = rowCount,
        ElapsedMs = elapsedMs,
        Success = success,
        Error = success ? null : error,
        ResultJson = resultJson
    };
}
