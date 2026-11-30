using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Bing.Data;
using Bing.Data.Sql;
using Bing.Data.Sql.Builders.Params;
using Bing.Data.Sql.Generated;
using Microsoft.Data.Sqlite;

[SqlModel(typeof(NativeNegatedGroupRow))]
internal static partial class GeneratedModels { }

[Table("NativeNotGroupRows")]
public sealed class NativeNegatedGroupRow
{
    [Key, DatabaseGenerated(DatabaseGeneratedOption.None)] public long Id { get; set; }
    public long? GroupId { get; set; }
    public long? OtherGroup { get; set; }
}

/// <summary>在严格生成模式下验证两组集合整体取反及 SQLite 三值逻辑。</summary>
internal static class NegatedGroupNativeSmoke
{
    internal static void Run(ISqlQueryFactory factory)
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using (var setup = connection.CreateCommand())
        {
            setup.CommandText = "CREATE TABLE NativeNotGroupRows(Id INTEGER, GroupId INTEGER, OtherGroup INTEGER);" +
                "INSERT INTO NativeNotGroupRows VALUES (1,1,2),(2,1,3),(3,2,2),(4,NULL,2),(5,2,NULL),(6,NULL,3);";
            setup.ExecuteNonQuery();
        }

        (SqlQueryPlan Plan, long[] Rows) Execute(bool or, bool enabled, long?[] ids, long?[] others)
        {
            using var root = factory.Create();
            var builder = ((ISqlQueryBuilderSource)root).CreateIndependentSqlBuilder();
            var executor = new FixedCtePlanExecutor(connection);
            var rows = or ? GroupedOr(executor, builder, ids, others) : GroupedAnd(executor, builder, enabled, ids, others);
            return (executor.Plan, rows.Select(row => row.Id).OrderBy(id => id).ToArray());
        }

        var prefix = $"Select `r`.`Id` {Environment.NewLine}From `NativeNotGroupRows` As `r`";
        var and = "Not (`r`.`GroupId` In (@_p_0) And `r`.`OtherGroup` In (@_p_1))";
        var or = "Not ((`r`.`GroupId` In (@_p_0) Or `r`.`OtherGroup` In (@_p_1)))";

        void Verify(string name, (SqlQueryPlan Plan, long[] Rows) result, string where, object[] values, long[] rows)
        {
            var expectedSql = prefix + (where == null ? "" : $" {Environment.NewLine}Where " + where);
            var parameters = ((IEnumerable<SqlParam>)result.Plan.Parameters).ToArray();
            if (result.Plan.CommandText != expectedSql || parameters.Length != values.Length ||
                parameters.Where((parameter, i) => parameter.Name != "@_p_" + i ||
                    !Equals(parameter.Value, values[i]) || parameter.Value?.GetType() != values[i]?.GetType()).Any() ||
                !result.Rows.SequenceEqual(rows))
                throw new InvalidOperationException("NEGATED_GROUP " + name + " SQL, parameters, or rows differ");
            Console.WriteLine("PASS NEGATED_GROUP " + name);
        }

        var andFirst = Execute(false, true, new long?[] { 1 }, new long?[] { 2 });
        var andCurrent = Execute(false, true, new long?[] { 2 }, new long?[] { 3 });
        Verify("AND", andFirst, and, new object[] { 1L, 2L }, new long[] { 2, 3, 5, 6 });
        Verify("AND CURRENT", andCurrent, and, new object[] { 2L, 3L }, new long[] { 1, 2, 3, 4 });
        var orFirst = Execute(true, true, new long?[] { 1 }, new long?[] { 2 });
        var orCurrent = Execute(true, true, new long?[] { 2 }, new long?[] { 3 });
        Verify("OR", orFirst, or, new object[] { 1L, 2L }, Array.Empty<long>());
        Verify("OR CURRENT", orCurrent, or, new object[] { 2L, 3L }, new long[] { 1 });
        if (!ReferenceEquals(andFirst.Plan.CommandText, andCurrent.Plan.CommandText) ||
            !ReferenceEquals(orFirst.Plan.CommandText, orCurrent.Plan.CommandText))
            throw new InvalidOperationException("NEGATED_GROUP same-shape template was not reused");

        foreach (var isOr in new[] { false, true })
        {
            var emptyWhere = isOr ? "Not ((1 = 0 Or `r`.`OtherGroup` In (@_p_0)))" :
                "Not (1 = 0 And `r`.`OtherGroup` In (@_p_0))";
            var nullItemWhere = isOr ? "Not ((`r`.`GroupId` In (@_p_0,@_p_1) Or `r`.`OtherGroup` In (@_p_2)))" :
                "Not (`r`.`GroupId` In (@_p_0,@_p_1) And `r`.`OtherGroup` In (@_p_2))";
            var emptyRows = isOr ? new long[] { 2, 6 } : new long[] { 1, 2, 3, 4, 5, 6 };
            var nullItemRows = isOr ? Array.Empty<long>() : new long[] { 2, 6 };
            var empty = Execute(isOr, true, Array.Empty<long?>(), new long?[] { 2 });
            var nullCollection = Execute(isOr, true, null, new long?[] { 2 });
            Verify("EMPTY_COLLECTION " + isOr, empty, emptyWhere, new object[] { 2L }, emptyRows);
            Verify("NULL_COLLECTION " + isOr, nullCollection, emptyWhere, new object[] { 2L }, emptyRows);
            Verify("NULL_ELEMENT " + isOr, Execute(isOr, true, new long?[] { 1, null }, new long?[] { 2 }),
                nullItemWhere, new object[] { 1L, null, 2L }, nullItemRows);
            if (ReferenceEquals(empty.Plan.CommandText, nullCollection.Plan.CommandText))
                throw new InvalidOperationException("NEGATED_GROUP empty and null collection shapes were conflated");
        }
        Verify("WHERE_IF_DISABLED", Execute(false, false, null, null), null,
            Array.Empty<object>(), new long[] { 1, 2, 3, 4, 5, 6 });
        Console.WriteLine("NEGATED_GROUP_TEMPLATE_NATIVE_PASS");
    }

    private static List<NativeNegatedGroupRow> GroupedAnd(ISqlQueryPlanExecutor executor, ISqlBuilder builder,
        bool enabled, IEnumerable<long?> ids, IEnumerable<long?> others) =>
        SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<NativeNegatedGroupRow>("r")
            .WhereIf<NativeNegatedGroupRow, (IEnumerable<long?> ids, IEnumerable<long?> others)>(enabled, (ids, others),
                (row, value) => !(value.ids.Contains(row.GroupId) && value.others.Contains(row.OtherGroup)), "r")
            .Select<NativeNegatedGroupRow>(row => row.Id, "r").ToList<NativeNegatedGroupRow>();

    private static List<NativeNegatedGroupRow> GroupedOr(ISqlQueryPlanExecutor executor, ISqlBuilder builder,
        IEnumerable<long?> ids, IEnumerable<long?> others) =>
        SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<NativeNegatedGroupRow>("r")
            .Where<NativeNegatedGroupRow, (IEnumerable<long?> ids, IEnumerable<long?> others)>((ids, others),
                (row, value) => !(value.ids.Contains(row.GroupId) || value.others.Contains(row.OtherGroup)), "r")
            .Select<NativeNegatedGroupRow>(row => row.Id, "r").ToList<NativeNegatedGroupRow>();
}
