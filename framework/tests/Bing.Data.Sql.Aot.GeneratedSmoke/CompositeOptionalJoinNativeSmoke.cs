using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Bing;
using Bing.Data;
using Bing.Data.Sql;
using Bing.Data.Sql.Generated;

[SqlModel(typeof(NativeJoinRow))]
internal static partial class GeneratedModels { }

[Table("NativeJoinRows")]
public sealed class NativeJoinRow
{
    [Key, DatabaseGenerated(DatabaseGeneratedOption.None)]
    public long Id { get; set; }
}

/// <summary>使用真实 SQLite 和严格生成模式验证复合值模板及可选连接桥接。</summary>
internal static class CompositeOptionalJoinNativeSmoke
{
    internal static void Run(ISqlQueryFactory queries, ISqlExecutorFactory executors)
    {
        using (var writer = executors.Create())
            writer.ExecuteSql("CREATE TABLE NativeJoinRows(Id INTEGER PRIMARY KEY); INSERT INTO NativeJoinRows VALUES(2);");

        var prefix = $"Select `r`.`Id` {Environment.NewLine}From `GeneratedRows` As `r`";
        var predicate = $" {Environment.NewLine}Where `r`.`Id`>=@_p_0 And (`r`.`Id`=@_p_1 Or `r`.`Id`>@_p_2)";
        var composite = CompositeSql(queries, true, 1);
        Require(composite == prefix + predicate, "composite full SQL");
        Require(ReferenceEquals(composite, CompositeSql(queries, true, 2)), "composite same shape reuse");
        Require(CompositeSql(queries, false, 2) == prefix, "composite disabled SQL");
        Require(CompositeRows(queries, true, 1).SequenceEqual(new long[] { 1, 2 }) &&
            CompositeRows(queries, true, 2).SequenceEqual(new long[] { 2 }) &&
            CompositeRows(queries, false, 2).SequenceEqual(new long[] { 1, 2 }), "composite current values");

        var join = $" {Environment.NewLine}Join `NativeJoinRows` As `j` On `r`.`Id`=`j`.`Id`";
        var filter = $" {Environment.NewLine}Where `r`.`Id`>=@_p_0";
        var joined = JoinSql(queries, true, 1);
        Require(joined == prefix + join + filter, "optional join enabled SQL");
        Require(joined == JoinSql(queries, true, 2), "optional join repeated SQL");
        Require(JoinSql(queries, false, 1) == prefix + filter, "optional join disabled SQL");
        Require(JoinRows(queries, true, 1).SequenceEqual(new long[] { 2 }) &&
            JoinRows(queries, true, 3).Length == 0 &&
            JoinRows(queries, false, 1).SequenceEqual(new long[] { 1, 2 }) &&
            JoinRows(queries, false, 2).SequenceEqual(new long[] { 2 }), "optional join toggle and current values");
        Console.WriteLine("COMPOSITE_OPTIONAL_JOIN_NATIVE_PASS");
    }

    private static string CompositeSql(ISqlQueryFactory factory, bool enabled, long value)
    {
        using var root = factory.Create();
        return root.From<Row>("r").WhereIf<Row, long>(enabled, value,
                (row, v) => row.Id >= v && (row.Id == v || row.Id > v), "r")
            .Select<Row>(row => row.Id, "r").ToSql();
    }

    private static long[] CompositeRows(ISqlQueryFactory factory, bool enabled, long value)
    {
        using var root = factory.Create();
        return root.From<Row>("r").WhereIf<Row, long>(enabled, value,
                (row, v) => row.Id >= v && (row.Id == v || row.Id > v), "r")
            .Select<Row>(row => row.Id, "r").ToList<Row>().Select(row => row.Id).OrderBy(id => id).ToArray();
    }

    private static string JoinSql(ISqlQueryFactory factory, bool enabled, long value)
    {
        using var root = factory.Create();
        return root.From<Row>("r").JoinIf<Row, NativeJoinRow>(enabled, (row, item) => row.Id == item.Id, "j")
            .Where<Row, long>(row => row.Id, value, "r", Operator.GreaterEqual)
            .Select<Row>(row => row.Id, "r").ToSql();
    }

    private static long[] JoinRows(ISqlQueryFactory factory, bool enabled, long value)
    {
        using var root = factory.Create();
        return root.From<Row>("r").JoinIf<Row, NativeJoinRow>(enabled, (row, item) => row.Id == item.Id, "j")
            .Where<Row, long>(row => row.Id, value, "r", Operator.GreaterEqual)
            .Select<Row>(row => row.Id, "r").ToList<Row>().Select(row => row.Id).OrderBy(id => id).ToArray();
    }

    private static void Require(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException(description);
        Console.WriteLine("PASS " + description);
    }
}
