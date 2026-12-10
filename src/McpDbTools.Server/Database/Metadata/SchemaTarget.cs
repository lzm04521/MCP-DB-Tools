namespace McpDbTools.Server.Database;

/// <summary>
/// 表的归属目标（使用审计 T5 / T3）：「用户.表」的解析结果，以及归属查询 / 同义词查询结果的纯函数解析。
/// 只做字符串与行数据判定，不持有连接，便于单测。
/// </summary>
public sealed record SchemaTarget(string? Owner, string Table)
{
    /// <summary>表不存在或当前账号无权查看的提示文案；表名按用户写法回显。</summary>
    public static string NotFoundMessage(string table) => $"表 {table} 不存在或当前账号无权查看";

    /// <summary>拆「用户.表」；没有点号时 Owner 为 null。</summary>
    public static SchemaTarget Parse(string table)
    {
        int dot = table.IndexOf('.');
        return dot < 0 ? new SchemaTarget(null, table) : new SchemaTarget(table[..dot], table[(dot + 1)..]);
    }

    /// <summary>
    /// 从归属查询结果（列序 schema_name, column_count, is_current）里选用户。
    /// <para>explicitOwner 非空白（空白等同没传）：返回与之忽略大小写匹配的字典写法，没有返回 null。</para>
    /// <para>explicitOwner 为空白：当前 schema 优先，否则列数最多，再按用户名序；没有行返回 null。</para>
    /// </summary>
    public static string? PickOwner(IReadOnlyList<object?[]> ownerRows, string? explicitOwner)
    {
        if (ownerRows.Count == 0)
        {
            return null;
        }
        if (!string.IsNullOrWhiteSpace(explicitOwner))
        {
            foreach (object?[] row in ownerRows)
            {
                string? name = row[0]?.ToString();
                if (string.Equals(name, explicitOwner, StringComparison.OrdinalIgnoreCase))
                {
                    return name;
                }
            }
            return null;
        }
        return SelectRow(ownerRows)[0]?.ToString();
    }

    /// <summary>
    /// 不带前缀、归属查询返回多行、且选中的不是当前 schema → true（替用户做了选择，需要说明行）。
    /// explicitOwner 非空白（空白等同没传）或行数 ≤ 1 时没有歧义，返回 false。
    /// </summary>
    public static bool NeedsAmbiguityNote(IReadOnlyList<object?[]> ownerRows, string? explicitOwner)
    {
        if (!string.IsNullOrWhiteSpace(explicitOwner) || ownerRows.Count <= 1)
        {
            return false;
        }
        object?[] chosen = SelectRow(ownerRows);
        return Convert.ToInt64(chosen[2]) == 0;
    }

    /// <summary>
    /// 从同义词查询结果（列序 synonym_owner, schema_name, table_name, db_link）里取第一条 db_link 为空的行；
    /// 没有返回 null（指向 dblink 的同义词不用于元数据查询）。
    /// </summary>
    public static SchemaTarget? FromSynonymRows(IReadOnlyList<object?[]> synonymRows)
    {
        foreach (object?[] row in synonymRows)
        {
            if (row[3] is not (null or DBNull))
            {
                continue;
            }
            // table_name 为空串仅用于满足非可空的 Table 类型，不是业务默认值（同义词行必有 table_name）
            return new SchemaTarget(row[1]?.ToString(), row[2]?.ToString() ?? string.Empty);
        }
        return null;
    }

    /// <summary>
    /// 按「当前 schema 优先、列数最多、用户名序」选出归属行。
    /// 键与优先级与归属查询的 ORDER BY 相同，但用户名序用 Ordinal、Oracle 用库排序规则，字符序可以不同——
    /// 实际选谁只由本方法决定。
    /// </summary>
    private static object?[] SelectRow(IReadOnlyList<object?[]> ownerRows) => ownerRows
        .OrderByDescending(row => Convert.ToInt64(row[2]))   // is_current
        .ThenByDescending(row => Convert.ToInt64(row[1]))    // column_count
        .ThenBy(row => row[0]?.ToString(), StringComparer.Ordinal)
        .First();
}
