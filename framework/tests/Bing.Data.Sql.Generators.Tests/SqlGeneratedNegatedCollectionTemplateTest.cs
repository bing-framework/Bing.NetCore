using System.Collections;
using System.Reflection;
using Bing.Data.Sql;
using Bing.Data.Sql.Builders;
using Bing.Data.Sql.Builders.Core;
using Bing.Data.Sql.Builders.Params;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Bing.Data.Sql.Generators.Tests;

public sealed partial class SqlQueryGeneratorTest
{
    private const string NegatedCollectionSource = """
        using System.Collections.Generic;
        using System.Linq;
        using Bing.Data.Sql;
        public sealed class NegatedRow
        {
            public int Id { get; set; }
            public int? GroupId { get; set; }
            public int? OtherGroup { get; set; }
            public string Name { get; set; }
        }
        public static class NegatedConsumer
        {
            public static List<NegatedRow> Single(ISqlQueryPlanExecutor executor, ISqlBuilder builder,
                bool enabled, IEnumerable<int?> ids, int unused) =>
                SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<NegatedRow>("r")
                    .WhereIf<NegatedRow, (IEnumerable<int?> ids, int unused)>(enabled, (ids, unused),
                        (row, value) => !value.ids.Contains(row.GroupId), "r")
                    .Select<NegatedRow>(row => row.Id, "r").ToList<NegatedRow>();
            public static List<NegatedRow> SingleScalar(ISqlQueryPlanExecutor executor, ISqlBuilder builder,
                IEnumerable<int?> ids, string name) =>
                SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<NegatedRow>("r")
                    .Where<NegatedRow, (IEnumerable<int?> ids, string name)>((ids, name),
                        (row, value) => !value.ids.Contains(row.GroupId) && row.Name == value.name, "r")
                    .Select<NegatedRow>(row => row.Id, "r").ToList<NegatedRow>();
            public static List<NegatedRow> Double(ISqlQueryPlanExecutor executor, ISqlBuilder builder,
                IEnumerable<int?> ids, int unused) =>
                SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<NegatedRow>("r")
                    .Where<NegatedRow, (IEnumerable<int?> ids, int unused)>((ids, unused),
                        (row, value) => !!value.ids.Contains(row.GroupId), "r")
                    .Select<NegatedRow>(row => row.Id, "r").ToList<NegatedRow>();
            public static List<NegatedRow> Mixed(ISqlQueryPlanExecutor executor, ISqlBuilder builder,
                IEnumerable<int?> ids, IEnumerable<int?> others, string name) =>
                SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<NegatedRow>("r")
                    .Where<NegatedRow, (IEnumerable<int?> ids, IEnumerable<int?> others, string name)>((ids, others, name),
                        (row, value) => (!value.ids.Contains(row.GroupId) || !value.others.Contains(row.OtherGroup)) && row.Name == value.name, "r")
                    .Select<NegatedRow>(row => row.Id, "r").ToList<NegatedRow>();
            public static List<NegatedRow> Repeated(ISqlQueryPlanExecutor executor, ISqlBuilder builder,
                IEnumerable<int?> ids, IEnumerable<int?> others) =>
                SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<NegatedRow>("r")
                    .Where<NegatedRow, (IEnumerable<int?> ids, IEnumerable<int?> others)>((ids, others),
                        (row, value) => (!value.ids.Contains(row.GroupId) || value.others.Contains(row.OtherGroup)) && !value.ids.Contains(row.OtherGroup), "r")
                    .Select<NegatedRow>(row => row.Id, "r").ToList<NegatedRow>();
            public static List<NegatedRow> UnsupportedCollection(ISqlQueryPlanExecutor executor, ISqlBuilder builder,
                IReadOnlyList<int?> ids, string name) =>
                SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<NegatedRow>("r")
                    .Where<NegatedRow, (IReadOnlyList<int?> ids, string name)>((ids, name),
                        (row, value) => !value.ids.Contains(row.GroupId) && row.Name == value.name, "r")
                    .Select<NegatedRow>(row => row.Id, "r").ToList<NegatedRow>();
            public static List<NegatedRow> ListCollection(ISqlQueryPlanExecutor executor, ISqlBuilder builder,
                List<int?> ids, string name) =>
                SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<NegatedRow>("r")
                    .Where<NegatedRow, (List<int?> ids, string name)>((ids, name),
                        (row, value) => !value.ids.Contains(row.GroupId) && row.Name == value.name, "r")
                    .Select<NegatedRow>(row => row.Id, "r").ToList<NegatedRow>();
            public static List<NegatedRow> ScalarNot(ISqlQueryPlanExecutor executor, ISqlBuilder builder,
                IEnumerable<int?> ids, string name) =>
                SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<NegatedRow>("r")
                    .Where<NegatedRow, (IEnumerable<int?> ids, string name)>((ids, name),
                        (row, value) => !value.ids.Contains(row.GroupId) && !(row.Name == value.name), "r")
                    .Select<NegatedRow>(row => row.Id, "r").ToList<NegatedRow>();
            public static List<NegatedRow> GroupedNot(ISqlQueryPlanExecutor executor, ISqlBuilder builder,
                IEnumerable<int?> ids, IEnumerable<int?> others) =>
                SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<NegatedRow>("r")
                    .Where<NegatedRow, (IEnumerable<int?> ids, IEnumerable<int?> others)>((ids, others),
                        (row, value) => !(value.ids.Contains(row.GroupId) && value.others.Contains(row.OtherGroup)), "r")
                    .Select<NegatedRow>(row => row.Id, "r").ToList<NegatedRow>();
        }
        """;

    private static readonly Lazy<Assembly> NegatedFixture = new(() =>
    {
        var options = new TestAnalyzerConfigOptionsProvider(new Dictionary<string, string> { [StrictAotProperty] = "true" });
        var result = RunGenerator(NegatedCollectionSource, analyzerConfigOptionsProvider: options);
        AssertNoCompilationErrors(result);
        Assert.DoesNotContain(result.Diagnostics, d => d.Id is "BINGSQLG001" or "BINGSQLG002");
        return LoadGeneratedAssembly(result);
    });

    private static SqlQueryPlan NegatedPlan(string method, SqlBuilderServices services, params object[] values)
    {
        var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CapturingPlanExecutor>();
        var args = new object[] { executor, new SqliteBuilder(services) }.Concat(values).ToArray();
        NegatedFixture.Value.GetType("NegatedConsumer")!.GetMethod(method)!.Invoke(null, args);
        return Assert.IsType<SqlQueryPlan>(((CapturingPlanExecutor)executor).Plan);
    }

    [Fact]
    public void NegatedCollection_SingleAndDouble_ReuseAndPreserveBridgeSql()
    {
        var services = SqlBuilderServices.CreateDefault();
        var first = NegatedPlan("Single", services, true, new int?[] { 1, 1, null }, 0);
        var warm = NegatedPlan("Single", services, true, new int?[] { 2, 2, null }, 0);
        const string prefix = "Select `r`.`Id` \r\nFrom `NegatedRow` As `r`";
        Assert.Equal(prefix + " \r\nWhere Not (`r`.`GroupId` In (@_p_0,@_p_1,@_p_2))", first.CommandText);
        Assert.Equal(new[] { "@_p_0", "@_p_1", "@_p_2" }, Assert.IsType<SqlParam[]>(warm.Parameters).Select(p => p.Name));
        Assert.Equal(new object[] { 2, 2, null }, Assert.IsType<SqlParam[]>(warm.Parameters).Select(p => p.Value));
        Assert.Equal(new[] { typeof(int), typeof(int), null }, Assert.IsType<SqlParam[]>(warm.Parameters).Select(p => p.Value?.GetType()));
        Assert.Same(first.CommandText, warm.CommandText);
        var empty = NegatedPlan("Single", services, true, Array.Empty<int?>(), 0);
        var nulls = NegatedPlan("Single", services, true, null, 0);
        Assert.Equal(prefix + " \r\nWhere Not (1 = 0)", empty.CommandText);
        Assert.Equal(empty.CommandText, nulls.CommandText);
        Assert.NotSame(empty.CommandText, nulls.CommandText);
        var twice = NegatedPlan("Double", services, new int?[] { 3 }, 0);
        var twiceWarm = NegatedPlan("Double", services, new int?[] { 4 }, 0);
        Assert.Equal(prefix + " \r\nWhere Not (Not (`r`.`GroupId` In (@_p_0)))", twice.CommandText);
        Assert.Equal(new object[] { 4 }, Assert.IsType<SqlParam[]>(twiceWarm.Parameters).Select(p => p.Value));
        Assert.Same(twice.CommandText, twiceWarm.CommandText);
    }

    [Fact]
    public void NegatedCollection_OneCollectionAndScalar_ReuseAndBindCurrentValues()
    {
        var services = SqlBuilderServices.CreateDefault();
        var first = NegatedPlan("SingleScalar", services, new int?[] { 1, 2 }, "a");
        var warm = NegatedPlan("SingleScalar", services, new int?[] { 3, 4 }, "b");
        Assert.Equal("Select `r`.`Id` \r\nFrom `NegatedRow` As `r` \r\nWhere Not (`r`.`GroupId` In (@_p_0,@_p_1)) And `r`.`Name`=@_p_2", first.CommandText);
        Assert.Equal(new object[] { 3, 4, "b" }, Assert.IsType<SqlParam[]>(warm.Parameters).Select(p => p.Value));
        Assert.Equal(new[] { typeof(int), typeof(int), typeof(string) }, Assert.IsType<SqlParam[]>(warm.Parameters).Select(p => p.Value.GetType()));
        Assert.Same(first.CommandText, warm.CommandText);
    }

    [Fact]
    public void NegatedCollection_MixedEqualTotalAndCurrentValues_AreSeparated()
    {
        var services = SqlBuilderServices.CreateDefault();
        var first = NegatedPlan("Mixed", services, new int?[] { 1 }, new int?[] { 2, 3 }, "a");
        var warm = NegatedPlan("Mixed", services, new int?[] { 4 }, new int?[] { 5, 6 }, "b");
        var swapped = NegatedPlan("Mixed", services, new int?[] { 4, 5 }, new int?[] { 6 }, "c");
        var swappedWarm = NegatedPlan("Mixed", services, new int?[] { 7, 8 }, new int?[] { 9 }, "d");
        const string prefix = "Select `r`.`Id` \r\nFrom `NegatedRow` As `r` \r\nWhere ";
        Assert.Equal(prefix + "(Not (`r`.`GroupId` In (@_p_0)) Or Not (`r`.`OtherGroup` In (@_p_1,@_p_2))) And `r`.`Name`=@_p_3", first.CommandText);
        Assert.Equal(prefix + "(Not (`r`.`GroupId` In (@_p_0,@_p_1)) Or Not (`r`.`OtherGroup` In (@_p_2))) And `r`.`Name`=@_p_3", swapped.CommandText);
        Assert.Equal(new object[] { 4, 5, 6, "b" }, Assert.IsType<SqlParam[]>(warm.Parameters).Select(p => p.Value));
        Assert.Equal(new[] { typeof(int), typeof(int), typeof(int), typeof(string) }, Assert.IsType<SqlParam[]>(warm.Parameters).Select(p => p.Value.GetType()));
        Assert.Same(first.CommandText, warm.CommandText);
        Assert.NotSame(first.CommandText, swapped.CommandText);
        Assert.Same(swapped.CommandText, swappedWarm.CommandText);
    }

    [Fact]
    public void NegatedCollection_RepeatedAndDisabled_EnumerateOnlyAtEachEnabledOccurrence()
    {
        var services = SqlBuilderServices.CreateDefault();
        var events = new List<string>();
        var ids = new AlternatingMultiSequence("ids", events, new int?[] { 1 }, new int?[] { 2, 3 });
        var others = new AlternatingMultiSequence("others", events, new int?[] { 4 });
        var first = NegatedPlan("Repeated", services, ids, others);
        Assert.Equal(new[] { "ids", "others", "ids" }, events);
        Assert.Equal("Select `r`.`Id` \r\nFrom `NegatedRow` As `r` \r\nWhere (Not (`r`.`GroupId` In (@_p_0)) Or `r`.`OtherGroup` In (@_p_1)) And Not (`r`.`OtherGroup` In (@_p_2,@_p_3))", first.CommandText);
        Assert.Equal(new object[] { 1, 4, 2, 3 }, Assert.IsType<SqlParam[]>(first.Parameters).Select(p => p.Value));
        events.Clear();
        var warm = NegatedPlan("Repeated", services,
            new AlternatingMultiSequence("ids", events, new int?[] { 5 }, new int?[] { 6, 7 }),
            new AlternatingMultiSequence("others", events, new int?[] { 8 }));
        Assert.Equal(new[] { "ids", "others", "ids" }, events);
        Assert.Equal(new object[] { 5, 8, 6, 7 }, Assert.IsType<SqlParam[]>(warm.Parameters).Select(p => p.Value));
        Assert.Same(first.CommandText, warm.CommandText);
        events.Clear();
        var disabled = NegatedPlan("Single", services, false, new AlternatingMultiSequence("off", events), 0);
        Assert.Empty(events);
        Assert.Empty(Assert.IsType<SqlParam[]>(disabled.Parameters));
        Assert.Equal("Select `r`.`Id` \r\nFrom `NegatedRow` As `r`", disabled.CommandText);
    }

    [Fact]
    public void NegatedCollection_ListUsesTemplate_UnsupportedReadOnlyListUsesBridge()
    {
        var services = SqlBuilderServices.CreateDefault();
        var first = NegatedPlan("ListCollection", services, new List<int?> { 1 }, "a");
        var warm = NegatedPlan("ListCollection", services, new List<int?> { 2 }, "b");
        var fallback = NegatedPlan("UnsupportedCollection", services, new int?[] { 1 }, "a");
        var fallbackAgain = NegatedPlan("UnsupportedCollection", services, new int?[] { 2 }, "b");
        const string sql = "Select `r`.`Id` \r\nFrom `NegatedRow` As `r` \r\nWhere Not (`r`.`GroupId` In (@_p_0)) And `r`.`Name`=@_p_1";
        Assert.Equal(sql, first.CommandText);
        Assert.Equal(sql, fallback.CommandText);
        Assert.Same(first.CommandText, warm.CommandText);
        Assert.NotSame(fallback.CommandText, fallbackAgain.CommandText);
        Assert.Equal(new object[] { 2, "b" }, Assert.IsType<SqlParam[]>(fallbackAgain.Parameters).Select(p => p.Value));
    }

    [Fact]
    public void NegatedCollection_ScalarNotMixed_RemainsBridgeFallback()
    {
        var services = SqlBuilderServices.CreateDefault();
        var first = NegatedPlan("ScalarNot", services, new int?[] { 1 }, "a");
        var warm = NegatedPlan("ScalarNot", services, new int?[] { 2 }, "b");
        Assert.Equal("Select `r`.`Id` \r\nFrom `NegatedRow` As `r` \r\nWhere Not (`r`.`GroupId` In (@_p_0)) And Not (`r`.`Name`=@_p_1)", first.CommandText);
        Assert.Equal(first.CommandText, warm.CommandText);
        Assert.NotSame(first.CommandText, warm.CommandText);
        Assert.Equal(new object[] { 2, "b" }, Assert.IsType<SqlParam[]>(warm.Parameters).Select(p => p.Value));
    }

    [Fact]
    public void NegatedCollection_GroupedNot_RemainsBridgeFallback()
    {
        var services = SqlBuilderServices.CreateDefault();
        var first = NegatedPlan("GroupedNot", services, new int?[] { 1 }, new int?[] { 2 });
        var warm = NegatedPlan("GroupedNot", services, new int?[] { 3 }, new int?[] { 4 });
        Assert.Equal("Select `r`.`Id` \r\nFrom `NegatedRow` As `r` \r\nWhere Not (`r`.`GroupId` In (@_p_0) And `r`.`OtherGroup` In (@_p_1))", first.CommandText);
        Assert.Equal(first.CommandText, warm.CommandText);
        Assert.NotSame(first.CommandText, warm.CommandText);
        Assert.Equal(new object[] { 3, 4 }, Assert.IsType<SqlParam[]>(warm.Parameters).Select(p => p.Value));
    }
    [Fact]
    public void NegatedCollection_GeneratedPlans_SqlitePreservesThreeValuedLogic()
    {
        var services = SqlBuilderServices.CreateDefault();
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE NegatedRow (Id INTEGER, GroupId INTEGER, OtherGroup INTEGER, Name TEXT); " +
            "INSERT INTO NegatedRow VALUES (1,1,2,'alice'), (2,2,1,'bob'), (3,NULL,1,NULL), (4,3,1,'alice');";
        command.ExecuteNonQuery();
        int[] Rows(SqlQueryPlan plan)
        {
            command.CommandText = plan.CommandText;
            command.Parameters.Clear();
            foreach (var parameter in Assert.IsType<SqlParam[]>(plan.Parameters))
                command.Parameters.AddWithValue(parameter.Name, parameter.Value ?? DBNull.Value);
            using var reader = command.ExecuteReader();
            var ids = new List<int>();
            while (reader.Read()) ids.Add(reader.GetInt32(0));
            return ids.ToArray();
        }
        var first = NegatedPlan("Single", services, true, new int?[] { 1 }, 0);
        var warm = NegatedPlan("Single", services, true, new int?[] { 2 }, 0);
        var empty = NegatedPlan("Single", services, true, Array.Empty<int?>(), 0);
        var nulls = NegatedPlan("Single", services, true, null, 0);
        var hasNull = NegatedPlan("Single", services, true, new int?[] { 1, null }, 0);
        var duplicates = NegatedPlan("Single", services, true, new int?[] { 1, 1 }, 0);
        var doubleNot = NegatedPlan("Double", services, new int?[] { 1 }, 0);
        var mixed = NegatedPlan("Mixed", services, new int?[] { 1, null }, new int?[] { 2 }, "alice");
        Assert.Equal("Select `r`.`Id` \r\nFrom `NegatedRow` As `r` \r\nWhere Not (`r`.`GroupId` In (@_p_0))", first.CommandText);
        Assert.Same(first.CommandText, warm.CommandText);
        Assert.Equal("Select `r`.`Id` \r\nFrom `NegatedRow` As `r` \r\nWhere Not (1 = 0)", empty.CommandText);
        Assert.Equal(empty.CommandText, nulls.CommandText);
        Assert.Equal("Select `r`.`Id` \r\nFrom `NegatedRow` As `r` \r\nWhere Not (`r`.`GroupId` In (@_p_0,@_p_1))", hasNull.CommandText);
        Assert.Equal("Select `r`.`Id` \r\nFrom `NegatedRow` As `r` \r\nWhere (Not (`r`.`GroupId` In (@_p_0,@_p_1)) Or Not (`r`.`OtherGroup` In (@_p_2))) And `r`.`Name`=@_p_3", mixed.CommandText);
        Assert.Equal(new[] { 2, 4 }, Rows(first));
        Assert.Equal(new[] { 1, 4 }, Rows(warm));
        Assert.Equal(new[] { 1, 2, 3, 4 }, Rows(empty));
        Assert.Equal(new[] { 1, 2, 3, 4 }, Rows(nulls));
        Assert.Empty(Rows(hasNull));
        Assert.Equal(new[] { 2, 4 }, Rows(duplicates));
        Assert.Equal(new[] { 1 }, Rows(doubleNot));
        Assert.Equal(new[] { 4 }, Rows(mixed));
    }

}
