using System.Collections;
using System.Reflection;
using Bing.Data.Sql;
using Bing.Data.Sql.Builders;
using Bing.Data.Sql.Builders.Core;
using Bing.Data.Sql.Builders.Params;
using Bing.Data.Sql.Configs;
using Bing.Data.Sql.Metadata;
using Microsoft.Data.Sqlite;
using Moq;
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
            public static List<NegatedRow> GroupedOr(ISqlQueryPlanExecutor executor, ISqlBuilder builder,
                IEnumerable<int?> ids, IEnumerable<int?> others) =>
                SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<NegatedRow>("r")
                    .Where<NegatedRow, (IEnumerable<int?> ids, IEnumerable<int?> others)>((ids, others),
                        (row, value) => !(value.ids.Contains(row.GroupId) || value.others.Contains(row.OtherGroup)), "r")
                    .Select<NegatedRow>(row => row.Id, "r").ToList<NegatedRow>();
            public static List<NegatedRow> GroupedAndBridge(ISqlQueryPlanExecutor executor, ISqlBuilder builder,
                IReadOnlyList<int?> ids, IReadOnlyList<int?> others) =>
                SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<NegatedRow>("r")
                    .Where<NegatedRow, (IReadOnlyList<int?> ids, IReadOnlyList<int?> others)>((ids, others),
                        (row, value) => !(value.ids.Contains(row.GroupId) && value.others.Contains(row.OtherGroup)), "r")
                    .Select<NegatedRow>(row => row.Id, "r").ToList<NegatedRow>();
            public static List<NegatedRow> GroupedOrBridge(ISqlQueryPlanExecutor executor, ISqlBuilder builder,
                IReadOnlyList<int?> ids, IReadOnlyList<int?> others) =>
                SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<NegatedRow>("r")
                    .Where<NegatedRow, (IReadOnlyList<int?> ids, IReadOnlyList<int?> others)>((ids, others),
                        (row, value) => !(value.ids.Contains(row.GroupId) || value.others.Contains(row.OtherGroup)), "r")
                    .Select<NegatedRow>(row => row.Id, "r").ToList<NegatedRow>();
            public static List<NegatedRow> GroupedIf(ISqlQueryPlanExecutor executor, ISqlBuilder builder,
                bool enabled, IEnumerable<int?> ids, IEnumerable<int?> others) =>
                SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<NegatedRow>("r")
                    .WhereIf<NegatedRow, (IEnumerable<int?> ids, IEnumerable<int?> others)>(enabled, (ids, others),
                        (row, value) => !(value.ids.Contains(row.GroupId) && value.others.Contains(row.OtherGroup)), "r")
                    .Select<NegatedRow>(row => row.Id, "r").ToList<NegatedRow>();
            public static List<NegatedRow> GroupedSame(ISqlQueryPlanExecutor executor, ISqlBuilder builder,
                IEnumerable<int?> ids, IEnumerable<int?> unused) =>
                SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<NegatedRow>("r")
                    .Where<NegatedRow, (IEnumerable<int?> ids, IEnumerable<int?> unused)>((ids, unused),
                        (row, value) => !(value.ids.Contains(row.GroupId) && value.ids.Contains(row.OtherGroup)), "r")
                    .Select<NegatedRow>(row => row.Id, "r").ToList<NegatedRow>();
            public static List<NegatedRow> GroupedAlias(ISqlQueryPlanExecutor executor, ISqlBuilder builder,
                string alias, IEnumerable<int?> ids, IEnumerable<int?> others) =>
                SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<NegatedRow>(alias)
                    .Where<NegatedRow, (IEnumerable<int?> ids, IEnumerable<int?> others)>((ids, others),
                        (row, value) => !(value.ids.Contains(row.GroupId) && value.others.Contains(row.OtherGroup)), alias)
                    .Select<NegatedRow>(row => row.Id, alias).ToList<NegatedRow>();
            public static List<NegatedRow> GroupedNested(ISqlQueryPlanExecutor executor, ISqlBuilder builder,
                IEnumerable<int?> ids, IEnumerable<int?> others) =>
                SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<NegatedRow>("r")
                    .Where<NegatedRow, (IEnumerable<int?> ids, IEnumerable<int?> others)>((ids, others),
                        (row, value) => !(value.ids.Contains(row.GroupId) && value.others.Contains(row.OtherGroup) && value.ids.Contains(row.GroupId)), "r")
                    .Select<NegatedRow>(row => row.Id, "r").ToList<NegatedRow>();
            public static List<NegatedRow> GroupedDouble(ISqlQueryPlanExecutor executor, ISqlBuilder builder,
                IEnumerable<int?> ids, IEnumerable<int?> others) =>
                SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<NegatedRow>("r")
                    .Where<NegatedRow, (IEnumerable<int?> ids, IEnumerable<int?> others)>((ids, others),
                        (row, value) => !!(value.ids.Contains(row.GroupId) && value.others.Contains(row.OtherGroup)), "r")
                    .Select<NegatedRow>(row => row.Id, "r").ToList<NegatedRow>();
            public static List<NegatedRow> GroupedScalar(ISqlQueryPlanExecutor executor, ISqlBuilder builder,
                IEnumerable<int?> ids, string name) =>
                SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<NegatedRow>("r")
                    .Where<NegatedRow, (IEnumerable<int?> ids, string name)>((ids, name),
                        (row, value) => !(value.ids.Contains(row.GroupId) && row.Name == value.name), "r")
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
    public void NegatedCollection_GroupedNot_ReusesBridgeSqlAsTemplate()
    {
        var services = SqlBuilderServices.CreateDefault();
        var first = NegatedPlan("GroupedNot", services, new int?[] { 1 }, new int?[] { 2 });
        var warm = NegatedPlan("GroupedNot", services, new int?[] { 3 }, new int?[] { 4 });
        Assert.Equal("Select `r`.`Id` \r\nFrom `NegatedRow` As `r` \r\nWhere Not (`r`.`GroupId` In (@_p_0) And `r`.`OtherGroup` In (@_p_1))", first.CommandText);
        Assert.Equal(first.CommandText, warm.CommandText);
        Assert.Same(first.CommandText, warm.CommandText);
        Assert.Equal(new object[] { 3, 4 }, Assert.IsType<SqlParam[]>(warm.Parameters).Select(p => p.Value));
    }

    [Fact]
    public void NegatedGroup_And_ReusesShapeWithCurrentValues()
    {
        var services = SqlBuilderServices.CreateDefault();
        var first = NegatedPlan("GroupedNot", services, new int?[] { 1, 1 }, new int?[] { 2 });
        var warm = NegatedPlan("GroupedNot", services, new int?[] { 3, 3 }, new int?[] { 4 });
        const string sql = "Select `r`.`Id` \r\nFrom `NegatedRow` As `r` \r\nWhere Not (`r`.`GroupId` In (@_p_0,@_p_1) And `r`.`OtherGroup` In (@_p_2))";
        Assert.Equal(sql, first.CommandText);
        Assert.Equal(sql, warm.CommandText);
        var parameters = Assert.IsType<SqlParam[]>(warm.Parameters);
        Assert.Equal(new[] { "@_p_0", "@_p_1", "@_p_2" }, parameters.Select(p => p.Name));
        Assert.Equal(new object[] { 3, 3, 4 }, parameters.Select(p => p.Value));
        Assert.Equal(new[] { typeof(int), typeof(int), typeof(int) }, parameters.Select(p => p.Value.GetType()));
        Assert.Same(first.CommandText, warm.CommandText);
    }

    [Fact]
    public void NegatedGroup_Or_SeparatesLengthsAndNullCollectionShapes()
    {
        var services = SqlBuilderServices.CreateDefault();
        var first = NegatedPlan("GroupedOr", services, new int?[] { 1 }, new int?[] { 2, 3 });
        var warm = NegatedPlan("GroupedOr", services, new int?[] { 4 }, new int?[] { 5, 6 });
        var swapped = NegatedPlan("GroupedOr", services, new int?[] { 4, 5 }, new int?[] { 6 });
        var swappedWarm = NegatedPlan("GroupedOr", services, new int?[] { 7, 8 }, new int?[] { 9 });
        var empty = NegatedPlan("GroupedOr", services, Array.Empty<int?>(), new int?[] { 1 });
        var nullCollection = NegatedPlan("GroupedOr", services, null, new int?[] { 1 });
        var nullItem = NegatedPlan("GroupedOr", services, new int?[] { null }, new int?[] { 1 });
        const string prefix = "Select `r`.`Id` \r\nFrom `NegatedRow` As `r` \r\nWhere ";
        Assert.Equal(prefix + "Not ((`r`.`GroupId` In (@_p_0) Or `r`.`OtherGroup` In (@_p_1,@_p_2)))", first.CommandText);
        Assert.Equal(prefix + "Not ((`r`.`GroupId` In (@_p_0,@_p_1) Or `r`.`OtherGroup` In (@_p_2)))", swapped.CommandText);
        Assert.Equal(prefix + "Not ((1 = 0 Or `r`.`OtherGroup` In (@_p_0)))", empty.CommandText);
        Assert.Equal(empty.CommandText, nullCollection.CommandText);
        Assert.NotSame(empty.CommandText, nullCollection.CommandText);
        Assert.Equal(prefix + "Not ((`r`.`GroupId` In (@_p_0) Or `r`.`OtherGroup` In (@_p_1)))", nullItem.CommandText);
        Assert.Equal(new object[] { 4, 5, 6 }, Assert.IsType<SqlParam[]>(warm.Parameters).Select(p => p.Value));
        Assert.Equal(new object[] { null, 1 }, Assert.IsType<SqlParam[]>(nullItem.Parameters).Select(p => p.Value));
        Assert.Same(first.CommandText, warm.CommandText);
        Assert.NotSame(first.CommandText, swapped.CommandText);
        Assert.Same(swapped.CommandText, swappedWarm.CommandText);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NegatedGroup_TemplateMatchesBridgeSqlAndOrderedParameters(bool or)
    {
        var services = SqlBuilderServices.CreateDefault();
        var method = or ? "GroupedOr" : "GroupedNot";
        var bridgeMethod = or ? "GroupedOrBridge" : "GroupedAndBridge";
        var cases = new (int?[] Ids, int?[] Others)[]
        {
            (new int?[] { 1, null, 1 }, new int?[] { 2, 2 }),
            (Array.Empty<int?>(), new int?[] { 2 }),
            (null, new int?[] { 2 })
        };
        var bodies = or
            ? new[] { "Not ((`r`.`GroupId` In (@_p_0,@_p_1,@_p_2) Or `r`.`OtherGroup` In (@_p_3,@_p_4)))", "Not ((1 = 0 Or `r`.`OtherGroup` In (@_p_0)))" }
            : new[] { "Not (`r`.`GroupId` In (@_p_0,@_p_1,@_p_2) And `r`.`OtherGroup` In (@_p_3,@_p_4))", "Not (1 = 0 And `r`.`OtherGroup` In (@_p_0))" };
        const string prefix = "Select `r`.`Id` \r\nFrom `NegatedRow` As `r` \r\nWhere ";
        for (var i = 0; i < cases.Length; i++)
        {
            var generated = NegatedPlan(method, services, cases[i].Ids, cases[i].Others);
            var bridge = NegatedPlan(bridgeMethod, services, cases[i].Ids, cases[i].Others);
            Assert.Equal(prefix + bodies[i == 0 ? 0 : 1], generated.CommandText);
            Assert.Equal(generated.CommandText, bridge.CommandText);
            Assert.Equal(Assert.IsType<SqlParam[]>(bridge.Parameters).Select(p => (p.Name, p.Value, p.Value?.GetType())),
                Assert.IsType<SqlParam[]>(generated.Parameters).Select(p => (p.Name, p.Value, p.Value?.GetType())));
        }
        var fallbackFirst = NegatedPlan(bridgeMethod, services, new int?[] { 1 }, new int?[] { 2 });
        var fallbackAgain = NegatedPlan(bridgeMethod, services, new int?[] { 3 }, new int?[] { 4 });
        Assert.NotSame(fallbackFirst.CommandText, fallbackAgain.CommandText);
    }

    [Fact]
    public void NegatedGroup_RepeatedSlotAndDisabled_KeepEnumerationOrder()
    {
        var services = SqlBuilderServices.CreateDefault();
        var events = new List<string>();
        var first = NegatedPlan("GroupedSame", services,
            new AlternatingMultiSequence("ids", events, new int?[] { 1 }, new int?[] { 2, 3 }),
            new AlternatingMultiSequence("unused", events));
        Assert.Equal(new[] { "ids", "ids" }, events);
        Assert.Equal("Select `r`.`Id` \r\nFrom `NegatedRow` As `r` \r\nWhere Not (`r`.`GroupId` In (@_p_0) And `r`.`OtherGroup` In (@_p_1,@_p_2))", first.CommandText);
        Assert.Equal(new object[] { 1, 2, 3 }, Assert.IsType<SqlParam[]>(first.Parameters).Select(p => p.Value));
        events.Clear();
        var warm = NegatedPlan("GroupedSame", services,
            new AlternatingMultiSequence("ids", events, new int?[] { 4 }, new int?[] { 5, 6 }),
            new AlternatingMultiSequence("unused", events));
        Assert.Equal(new[] { "ids", "ids" }, events);
        Assert.Equal(new object[] { 4, 5, 6 }, Assert.IsType<SqlParam[]>(warm.Parameters).Select(p => p.Value));
        Assert.Same(first.CommandText, warm.CommandText);
        events.Clear();
        var disabled = NegatedPlan("GroupedIf", services, false,
            new AlternatingMultiSequence("ids", events), new AlternatingMultiSequence("others", events));
        Assert.Empty(events);
        Assert.Empty(Assert.IsType<SqlParam[]>(disabled.Parameters));
        Assert.Equal("Select `r`.`Id` \r\nFrom `NegatedRow` As `r`", disabled.CommandText);
        var enabled = NegatedPlan("GroupedIf", services, true, new int?[] { 1 }, new int?[] { 2 });
        var enabledWarm = NegatedPlan("GroupedIf", services, true, new int?[] { 3 }, new int?[] { 4 });
        Assert.Equal("Select `r`.`Id` \r\nFrom `NegatedRow` As `r` \r\nWhere Not (`r`.`GroupId` In (@_p_0) And `r`.`OtherGroup` In (@_p_1))", enabled.CommandText);
        Assert.Same(enabled.CommandText, enabledWarm.CommandText);
    }

    [Fact]
    public void NegatedGroup_AliasAndRepeatedRender_UseCurrentBuilder()
    {
        var services = SqlBuilderServices.CreateDefault();
        var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CapturingPlanExecutor>();
        var builder = new SqliteBuilder(services);
        NegatedFixture.Value.GetType("NegatedConsumer")!.GetMethod("GroupedAlias")!.Invoke(null,
            new object[] { executor, builder, "x", new int?[] { 1 }, new int?[] { 2 } });
        var first = Assert.IsType<SqlQueryPlan>(((CapturingPlanExecutor)executor).Plan);
        const string sql = "Select `x`.`Id` \r\nFrom `NegatedRow` As `x` \r\nWhere Not (`x`.`GroupId` In (@_p_0) And `x`.`OtherGroup` In (@_p_1))";
        Assert.Equal(sql, first.CommandText);
        Assert.Equal(sql, builder.ToSql());
        Assert.Equal(sql, builder.ToSql());
        var warm = NegatedPlan("GroupedAlias", services, "x", new int?[] { 3 }, new int?[] { 4 });
        var other = NegatedPlan("GroupedAlias", services, "r", new int?[] { 3 }, new int?[] { 4 });
        var inferred = NegatedPlan("GroupedAlias", services, null, new int?[] { 3 }, new int?[] { 4 });
        Assert.Same(first.CommandText, warm.CommandText);
        Assert.NotSame(first.CommandText, other.CommandText);
        Assert.Equal(new object[] { 3, 4 }, Assert.IsType<SqlParam[]>(warm.Parameters).Select(p => p.Value));
        Assert.Equal("Select `r`.`Id` \r\nFrom `NegatedRow` As `r` \r\nWhere Not (`r`.`GroupId` In (@_p_0) And `r`.`OtherGroup` In (@_p_1))", other.CommandText);
        Assert.Equal("Select `row`.`Id` \r\nFrom `NegatedRow` As `row` \r\nWhere Not (`row`.`GroupId` In (@_p_0) And `row`.`OtherGroup` In (@_p_1))", inferred.CommandText);
    }

    [Fact]
    public void NegatedGroup_ComplexGroupAndScalarNot_StillUseBridge()
    {
        var services = SqlBuilderServices.CreateDefault();
        var nested = NegatedPlan("GroupedNested", services, new int?[] { 1 }, new int?[] { 2 });
        var nestedAgain = NegatedPlan("GroupedNested", services, new int?[] { 3 }, new int?[] { 4 });
        Assert.Equal("Select `r`.`Id` \r\nFrom `NegatedRow` As `r` \r\nWhere Not (`r`.`GroupId` In (@_p_0) And `r`.`OtherGroup` In (@_p_1) And `r`.`GroupId` In (@_p_2))", nested.CommandText);
        Assert.NotSame(nested.CommandText, nestedAgain.CommandText);
        var twice = NegatedPlan("GroupedDouble", services, new int?[] { 1 }, new int?[] { 2 });
        var twiceAgain = NegatedPlan("GroupedDouble", services, new int?[] { 3 }, new int?[] { 4 });
        Assert.Equal("Select `r`.`Id` \r\nFrom `NegatedRow` As `r` \r\nWhere Not (Not (`r`.`GroupId` In (@_p_0) And `r`.`OtherGroup` In (@_p_1)))", twice.CommandText);
        Assert.NotSame(twice.CommandText, twiceAgain.CommandText);
        var scalar = NegatedPlan("GroupedScalar", services, new int?[] { 1 }, "a");
        var scalarAgain = NegatedPlan("GroupedScalar", services, new int?[] { 2 }, "b");
        Assert.Equal("Select `r`.`Id` \r\nFrom `NegatedRow` As `r` \r\nWhere Not (`r`.`GroupId` In (@_p_0) And `r`.`Name`=@_p_1)", scalar.CommandText);
        Assert.NotSame(scalar.CommandText, scalarAgain.CommandText);
    }

    [Fact]
    public void NegatedGroup_EnumerationAndConversionFailures_RollBackInOrder()
    {
        var events = new List<string>();
        IEnumerable<int?> Fail()
        {
            events.Add("second");
            yield return 2;
            throw new InvalidOperationException("enumeration failed");
        }
        var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CapturingPlanExecutor>();
        var builder = new SqliteBuilder();
        var method = NegatedFixture.Value.GetType("NegatedConsumer")!.GetMethod("GroupedNot")!;
        var enumeration = Assert.Throws<TargetInvocationException>(() => method.Invoke(null, new object[]
            { executor, builder, new AlternatingMultiSequence("first", events, new int?[] { 1 }), Fail() }));
        Assert.Equal("enumeration failed", enumeration.InnerException!.Message);
        Assert.Equal(new[] { "first", "second" }, events);
        Assert.Equal(0, builder.ParameterManager.Count);
        Assert.Equal("Select * \r\nFrom `NegatedRow` As `r`", builder.ToSql());

        events.Clear();
        var fail = true;
        var selector = new Mock<IFieldValueConverterSelector>();
        selector.Setup(x => x.ConvertToProvider(It.IsAny<object>(), It.IsAny<ColumnMappingMetadata>(), It.IsAny<DatabaseContext>()))
            .Returns((object value, ColumnMappingMetadata column, DatabaseContext context) =>
            {
                events.Add(column.PropertyName);
                if (fail && column.PropertyName == "OtherGroup") throw new InvalidOperationException("conversion failed");
                return value is int number ? number + 100 : value;
            });
        var services = new SqlBuilderServices(parameterFactory: new DefaultSqlParameterFactory(selector.Object));
        var failedBuilder = new SqliteBuilder(services);
        var conversion = Assert.Throws<TargetInvocationException>(() => method.Invoke(null,
            new object[] { executor, failedBuilder, new int?[] { 1 }, new int?[] { 2 } }));
        Assert.Equal("conversion failed", conversion.InnerException!.Message);
        Assert.Equal(new[] { "GroupId", "GroupId", "OtherGroup" }, events);
        Assert.Equal(0, failedBuilder.ParameterManager.Count);
        Assert.Equal("Select * \r\nFrom `NegatedRow` As `r`", failedBuilder.ToSql());
        fail = false;
        events.Clear();
        var first = NegatedPlan("GroupedNot", services, new int?[] { 3 }, new int?[] { 4 });
        var warm = NegatedPlan("GroupedNot", services, new int?[] { 5 }, new int?[] { 6 });
        Assert.Equal(new[] { "GroupId", "GroupId", "OtherGroup", "OtherGroup", "GroupId", "GroupId", "OtherGroup", "OtherGroup" }, events);
        Assert.Equal("Select `r`.`Id` \r\nFrom `NegatedRow` As `r` \r\nWhere Not (`r`.`GroupId` In (@_p_0) And `r`.`OtherGroup` In (@_p_1))", first.CommandText);
        Assert.Same(first.CommandText, warm.CommandText);
        Assert.Equal(new object[] { 105, 106 }, Assert.IsType<SqlParam[]>(warm.Parameters).Select(p => p.Value));
    }

    [Fact]
    public void NegatedGroup_GeneratedPlans_ExecuteThreeValuedLogicInSqlite()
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
        var and = NegatedPlan("GroupedNot", services, new int?[] { 1 }, new int?[] { 2 });
        var andWarm = NegatedPlan("GroupedNot", services, new int?[] { 2 }, new int?[] { 1 });
        var or = NegatedPlan("GroupedOr", services, new int?[] { 1 }, new int?[] { 2 });
        var orWarm = NegatedPlan("GroupedOr", services, new int?[] { 3 }, new int?[] { 1 });
        var empty = NegatedPlan("GroupedNot", services, Array.Empty<int?>(), new int?[] { 1 });
        var nullItem = NegatedPlan("GroupedOr", services, new int?[] { 1, null }, new int?[] { 2 });
        Assert.Equal("Select `r`.`Id` \r\nFrom `NegatedRow` As `r` \r\nWhere Not (`r`.`GroupId` In (@_p_0) And `r`.`OtherGroup` In (@_p_1))", and.CommandText);
        Assert.Equal("Select `r`.`Id` \r\nFrom `NegatedRow` As `r` \r\nWhere Not ((`r`.`GroupId` In (@_p_0) Or `r`.`OtherGroup` In (@_p_1)))", or.CommandText);
        Assert.Equal("Select `r`.`Id` \r\nFrom `NegatedRow` As `r` \r\nWhere Not (1 = 0 And `r`.`OtherGroup` In (@_p_0))", empty.CommandText);
        Assert.Equal("Select `r`.`Id` \r\nFrom `NegatedRow` As `r` \r\nWhere Not ((`r`.`GroupId` In (@_p_0,@_p_1) Or `r`.`OtherGroup` In (@_p_2)))", nullItem.CommandText);
        Assert.Same(and.CommandText, andWarm.CommandText);
        Assert.Same(or.CommandText, orWarm.CommandText);
        Assert.Equal(new[] { 2, 3, 4 }, Rows(and));
        Assert.Equal(new[] { 1, 4 }, Rows(andWarm));
        Assert.Equal(new[] { 2, 4 }, Rows(or));
        Assert.Equal(new[] { 1 }, Rows(orWarm));
        Assert.Equal(new[] { 1, 2, 3, 4 }, Rows(empty));
        Assert.Empty(Rows(nullItem));
    }

    [Fact]
    public async Task NegatedGroup_ConcurrentRequests_ShareOnlyTheShape()
    {
        var services = SqlBuilderServices.CreateDefault();
        var baseline = NegatedPlan("GroupedNot", services, new int?[] { 1 }, new int?[] { 2 });
        var plans = await Task.WhenAll(Enumerable.Range(0, 16).Select(value => Task.Run(() =>
            NegatedPlan("GroupedNot", services, new int?[] { value }, new int?[] { value + 100 }))));
        for (var value = 0; value < plans.Length; value++)
        {
            Assert.Same(baseline.CommandText, plans[value].CommandText);
            Assert.Equal(new object[] { value, value + 100 }, Assert.IsType<SqlParam[]>(plans[value].Parameters).Select(p => p.Value));
        }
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
