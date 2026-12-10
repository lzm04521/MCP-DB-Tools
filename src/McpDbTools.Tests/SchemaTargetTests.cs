using McpDbTools.Server.Database;   // 文件在 Metadata/ 下，但命名空间是 McpDbTools.Server.Database（本仓库文件夹不等于命名空间）

namespace McpDbTools.Tests;

/// <summary>
/// 表的归属解析纯函数测试（使用审计 T5 / T3）：拆前缀、从归属查询结果里选用户、判断是否需要说明行、同义词指向。
/// </summary>
public class SchemaTargetTests
{
    [Fact]
    public void Parse_SplitsOwnerAndTable_NoDotMeansNoOwner()
    {
        Assert.Equal(new SchemaTarget(null, "WO"), SchemaTarget.Parse("WO"));
        Assert.Equal(new SchemaTarget("APP_A", "WO"), SchemaTarget.Parse("APP_A.WO"));
    }

    [Fact]
    public void PickOwner_NoExplicitOwner_PrefersCurrentSchema_RegardlessOfRowOrder()
    {
        var rows = new List<object?[]>
        {
            new object?[] { "APP_A", 107L, 0L },
            new object?[] { "UAT_A", 30L, 1L },
            new object?[] { "UAT_B", 107L, 0L },
        };
        Assert.Equal("UAT_A", SchemaTarget.PickOwner(rows, explicitOwner: null));
    }

    [Fact]
    public void PickOwner_NoExplicitOwner_NoCurrentSchema_PicksMostColumns_ThenNameOrder()
    {
        var rows = new List<object?[]>
        {
            new object?[] { "UAT_B", 105L, 0L },
            new object?[] { "UAT_A", 107L, 0L },
            new object?[] { "APP_A", 107L, 0L },
        };
        Assert.Equal("APP_A", SchemaTarget.PickOwner(rows, explicitOwner: null)); // 列数相同按用户名序
    }

    [Fact]
    public void PickOwner_ExplicitOwner_MatchesIgnoringCase_ReturnsNullWhenAbsent()
    {
        var rows = new List<object?[]>
        {
            new object?[] { "APP_A", 107L, 0L },
            new object?[] { "UAT_A", 105L, 0L },
        };
        Assert.Equal("APP_A", SchemaTarget.PickOwner(rows, explicitOwner: "app_a")); // 返回字典里的写法
        Assert.Null(SchemaTarget.PickOwner(rows, explicitOwner: "NOPE"));
    }

    [Fact]
    public void PickOwner_NoRows_ReturnsNull()
        => Assert.Null(SchemaTarget.PickOwner(new List<object?[]>(), explicitOwner: null));

    [Fact]
    public void PickOwner_NumericCells_ReadLongOrDecimal()
    {
        // Oracle 的 NUMBER 读出来是 decimal；三种取值方式结果一致
        var asLong = new List<object?[]> { new object?[] { "A", 107L, 0L }, new object?[] { "B", 30L, 1L } };
        var asDecimal = new List<object?[]> { new object?[] { "A", 107m, 0m }, new object?[] { "B", 30m, 1m } };
        var asInt = new List<object?[]> { new object?[] { "A", 107, 0 }, new object?[] { "B", 30, 1 } };
        Assert.Equal("B", SchemaTarget.PickOwner(asLong, null));
        Assert.Equal("B", SchemaTarget.PickOwner(asDecimal, null));
        Assert.Equal("B", SchemaTarget.PickOwner(asInt, null));
    }

    [Theory]
    [InlineData(2, 0, true)]    // 重名且选中的不是当前 schema：替用户做了选择，要说明
    [InlineData(2, 1, false)]   // 重名但当前 schema 有：与不带前缀的 SQL 查到的是同一张表，不说明
    [InlineData(1, 0, false)]   // 只有一个用户：没有歧义
    public void NeedsAmbiguityNote_OnlyWhenMultipleOwnersAndChosenIsNotCurrent(int owners, int chosenIsCurrent, bool expected)
    {
        var rows = new List<object?[]>();
        for (int i = 0; i < owners; i++)
        {
            rows.Add(new object?[] { $"S{i}", 10L, i == 0 ? (long)chosenIsCurrent : 0L });
        }
        Assert.Equal(expected, SchemaTarget.NeedsAmbiguityNote(rows, explicitOwner: null));
    }

    [Fact]
    public void NeedsAmbiguityNote_ExplicitOwner_NeverNotes()
    {
        var rows = new List<object?[]>
        {
            new object?[] { "APP_A", 10L, 0L },
            new object?[] { "UAT_A", 10L, 0L },
        };
        Assert.False(SchemaTarget.NeedsAmbiguityNote(rows, explicitOwner: "UAT_A"));
    }

    [Fact]
    public void EmptyExplicitOwner_TreatedAsNotProvided_SameAsNull()
    {
        // 空白等同没传：两个用户都不是当前 schema 时，"" 与 null 选出同一个用户，都需说明行
        var rows = new List<object?[]>
        {
            new object?[] { "APP_A", 107L, 0L },
            new object?[] { "UAT_A", 30L, 0L },
        };
        Assert.Equal(SchemaTarget.PickOwner(rows, explicitOwner: null), SchemaTarget.PickOwner(rows, explicitOwner: ""));
        Assert.True(SchemaTarget.NeedsAmbiguityNote(rows, explicitOwner: ""));
        Assert.True(SchemaTarget.NeedsAmbiguityNote(rows, explicitOwner: null));
    }

    [Fact]
    public void FromSynonymRows_TakesFirstRowWithoutDbLink()
    {
        var rows = new List<object?[]>
        {
            new object?[] { "PUBLIC", "SYS", "V_$SESSION", null },
        };
        Assert.Equal(new SchemaTarget("SYS", "V_$SESSION"), SchemaTarget.FromSynonymRows(rows));
    }

    [Fact]
    public void FromSynonymRows_OnlyDbLinkRows_ReturnsNull()
        => Assert.Null(SchemaTarget.FromSynonymRows(new List<object?[]> { new object?[] { "PUBLIC", "REMOTE", "T", "DBLINK" } }));

    [Fact]
    public void FromSynonymRows_DbLinkDBNull_TreatedAsEmpty()
    {
        // 基类读取时已把 DBNull 转成 null；此用例覆盖纯函数直接收到 DBNull 的防御分支
        var rows = new List<object?[]> { new object?[] { "PUBLIC", "SYS", "V_$SESSION", DBNull.Value } };
        Assert.Equal(new SchemaTarget("SYS", "V_$SESSION"), SchemaTarget.FromSynonymRows(rows));
    }

    [Fact]
    public void FromSynonymRows_NoRows_ReturnsNull()
        => Assert.Null(SchemaTarget.FromSynonymRows(new List<object?[]>()));

    [Fact]
    public void NotFoundMessage_NamesTheTableAsWritten()
        => Assert.Equal("表 APP_A.WO 不存在或当前账号无权查看", SchemaTarget.NotFoundMessage("APP_A.WO"));
}
