using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.Data.Sqlite;
using Bing.Data.Sql;
using Bing.Data.Sql.Builders;
using Bing.Data.Sql.Builders.Core;
using Bing.Data.Sql.Builders.Params;
using Xunit;

namespace Bing.Data.Sql.Generators.Tests;

public sealed partial class SqlQueryGeneratorTest
{
    private const string MultiCollectionSource = """
        using System.Collections.Generic;
        using System.Linq;
        using Bing.Data.Sql;
        public sealed class MultiCollectionRow
        {
            public int Id { get; set; }
            public int? GroupId { get; set; }
            public int? OtherGroup { get; set; }
            public string Name { get; set; }
        }
        public sealed class MultiJoinItem { public int RowId { get; set; } }
        public static class MultiCollectionConsumer
        {
            public static List<MultiCollectionRow> And(ISqlQueryPlanExecutor executor, ISqlBuilder builder,
                bool enabled, IEnumerable<int?> groups, IEnumerable<int?> others, string name) =>
                SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<MultiCollectionRow>("r")
                    .WhereIf<MultiCollectionRow, (IEnumerable<int?> groups, IEnumerable<int?> others, string name)>(
                        enabled, (groups, others, name),
                        (row, value) => value.groups.Contains(row.GroupId) && value.others.Contains(row.OtherGroup) && row.Name == value.name, "r")
                    .Select<MultiCollectionRow>(row => row.Id, "r").ToList<MultiCollectionRow>();
            public static List<MultiCollectionRow> Or(ISqlQueryPlanExecutor executor, ISqlBuilder builder,
                IEnumerable<int?> groups, IEnumerable<int?> others, string name) =>
                SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<MultiCollectionRow>("r")
                    .Where<MultiCollectionRow, (IEnumerable<int?> groups, IEnumerable<int?> others, string name)>(
                        (groups, others, name),
                        (row, value) => value.groups.Contains(row.GroupId) || (value.others.Contains(row.OtherGroup) && row.Name == value.name), "r")
                    .Select<MultiCollectionRow>(row => row.Id, "r").ToList<MultiCollectionRow>();
            public static List<MultiCollectionRow> Three(ISqlQueryPlanExecutor executor, ISqlBuilder builder,
                IEnumerable<int?> groups, IEnumerable<int?> others, IEnumerable<int> ids) =>
                SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<MultiCollectionRow>("r")
                    .Where<MultiCollectionRow, (IEnumerable<int?> groups, IEnumerable<int?> others, IEnumerable<int> ids)>(
                        (groups, others, ids),
                        (row, value) => value.groups.Contains(row.GroupId) && value.others.Contains(row.OtherGroup) && value.ids.Contains(row.Id), "r")
                    .Select<MultiCollectionRow>(row => row.Id, "r").ToList<MultiCollectionRow>();
            public static List<MultiCollectionRow> JoinWhere(ISqlQueryPlanExecutor executor, ISqlBuilder builder,
                bool join, bool enabled, IEnumerable<int?> groups, IEnumerable<int?> others, string name) =>
                SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<MultiCollectionRow>("r")
                    .JoinIf<MultiCollectionRow, MultiJoinItem>(join, (row, item) => row.Id == item.RowId,
                        new SqlJoinOptions { LeftAlias = "r", RightAlias = "i" })
                    .WhereIf<MultiCollectionRow, (IEnumerable<int?> groups, IEnumerable<int?> others, string name)>(
                        enabled, (groups, others, name),
                        (row, value) => value.groups.Contains(row.GroupId) && value.others.Contains(row.OtherGroup) && row.Name == value.name, "r")
                    .Select<MultiCollectionRow>(row => row.Id, "r").ToList<MultiCollectionRow>();
            public static List<MultiCollectionRow> Negated(ISqlQueryPlanExecutor executor, ISqlBuilder builder,
                IEnumerable<int?> groups, IEnumerable<int?> others) =>
                SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<MultiCollectionRow>("r")
                    .Where<MultiCollectionRow, (IEnumerable<int?> groups, IEnumerable<int?> others)>(
                        (groups, others),
                        (row, value) => !value.groups.Contains(row.GroupId) && value.others.Contains(row.OtherGroup), "r")
                    .Select<MultiCollectionRow>(row => row.Id, "r").ToList<MultiCollectionRow>();
            public static List<MultiCollectionRow> Repeated(ISqlQueryPlanExecutor executor, ISqlBuilder builder,
                IEnumerable<int?> groups, IEnumerable<int?> others) =>
                SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<MultiCollectionRow>("r")
                    .Where<MultiCollectionRow, (IEnumerable<int?> groups, IEnumerable<int?> others)>(
                        (groups, others),
                        (row, value) => (value.groups.Contains(row.GroupId) || value.others.Contains(row.OtherGroup)) && value.groups.Contains(row.OtherGroup), "r")
                    .Select<MultiCollectionRow>(row => row.Id, "r").ToList<MultiCollectionRow>();
        }
        """;

    private static readonly Lazy<(Assembly Assembly, string Source)> MultiCollectionFixture = new(() =>
    {
        var options = new TestAnalyzerConfigOptionsProvider(new Dictionary<string, string> { [StrictAotProperty] = "true" });
        var result = RunGenerator(MultiCollectionSource, analyzerConfigOptionsProvider: options);
        AssertNoCompilationErrors(result);
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Id is "BINGSQLG001" or "BINGSQLG002");
        return (LoadGeneratedAssembly(result), result.GeneratedSource);
    });

    private static SqlQueryPlan MultiCollectionPlan(string method, SqlBuilderServices services, params object[] values)
    {
        var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CapturingPlanExecutor>();
        var arguments = new object[] { executor, new SqliteBuilder(services) }.Concat(values).ToArray();
        MultiCollectionFixture.Value.Assembly.GetType("MultiCollectionConsumer")!.GetMethod(method)!.Invoke(null, arguments);
        return Assert.IsType<SqlQueryPlan>(((CapturingPlanExecutor)executor).Plan);
    }

    [Fact]
    public void MultiCollectionTemplate_IndependentLengthsWithEqualTotal_AreIsolatedAndReused()
    {
        var services = SqlBuilderServices.CreateDefault();
        SqlQueryPlan Run(int?[] groups, int?[] others, string name) =>
            MultiCollectionPlan("And", services, true, groups, others, name);
        var first = Run(new int?[] { 1 }, new int?[] { 2, 3 }, "alice");
        var warm = Run(new int?[] { 4 }, new int?[] { 5, 6 }, "bob");
        var swapped = Run(new int?[] { 4, 5 }, new int?[] { 6 }, "carol");
        var swappedWarm = Run(new int?[] { 7, 8 }, new int?[] { 9 }, "dave");
        const string prefix = "Select `r`.`Id` \r\nFrom `MultiCollectionRow` As `r` \r\nWhere ";
        Assert.Equal(prefix + "`r`.`GroupId` In (@_p_0) And `r`.`OtherGroup` In (@_p_1,@_p_2) And `r`.`Name`=@_p_3", first.CommandText);
        Assert.Equal(prefix + "`r`.`GroupId` In (@_p_0,@_p_1) And `r`.`OtherGroup` In (@_p_2) And `r`.`Name`=@_p_3", swapped.CommandText);
        Assert.Equal(new[] { "@_p_0", "@_p_1", "@_p_2", "@_p_3" }, Assert.IsType<SqlParam[]>(warm.Parameters).Select(x => x.Name));
        Assert.Equal(new object[] { 4, 5, 6, "bob" }, Assert.IsType<SqlParam[]>(warm.Parameters).Select(x => x.Value));
        Assert.Equal(new[] { typeof(int), typeof(int), typeof(int), typeof(string) }, Assert.IsType<SqlParam[]>(warm.Parameters).Select(x => x.Value.GetType()));
        Assert.NotSame(first.CommandText, swapped.CommandText);
        Assert.Same(first.CommandText, warm.CommandText);
        Assert.Same(swapped.CommandText, swappedWarm.CommandText);
    }

    [Fact]
    public void MultiCollectionTemplate_ThreeIndependentCollections_ReuseTheirShape()
    {
        var services = SqlBuilderServices.CreateDefault();
        var first = MultiCollectionPlan("Three", services, new int?[] { 1 }, new int?[] { 2, 3 }, new[] { 4, 5, 6 });
        var warm = MultiCollectionPlan("Three", services, new int?[] { 7 }, new int?[] { 8, 9 }, new[] { 10, 11, 12 });
        Assert.Equal("Select `r`.`Id` \r\nFrom `MultiCollectionRow` As `r` \r\nWhere `r`.`GroupId` In (@_p_0) And `r`.`OtherGroup` In (@_p_1,@_p_2) And `r`.`Id` In (@_p_3,@_p_4,@_p_5)", first.CommandText);
        Assert.Equal(new object[] { 7, 8, 9, 10, 11, 12 }, Assert.IsType<SqlParam[]>(warm.Parameters).Select(x => x.Value));
        Assert.Same(first.CommandText, warm.CommandText);
    }

    [Fact]
    public void MultiCollectionTemplate_RepeatedSlot_EnumeratesAtEachOccurrenceInOrder()
    {
        var services = SqlBuilderServices.CreateDefault();
        var events = new List<string>();
        var groups = new AlternatingMultiSequence("groups", events, new int?[] { 1 }, new int?[] { 2, 3 });
        var others = new AlternatingMultiSequence("others", events, new int?[] { 4 });
        var first = MultiCollectionPlan("Repeated", services, groups, others);
        Assert.Equal(new[] { "groups", "others", "groups" }, events);
        Assert.Equal("Select `r`.`Id` \r\nFrom `MultiCollectionRow` As `r` \r\nWhere (`r`.`GroupId` In (@_p_0) Or `r`.`OtherGroup` In (@_p_1)) And `r`.`OtherGroup` In (@_p_2,@_p_3)", first.CommandText);
        Assert.Equal(new object[] { 1, 4, 2, 3 }, Assert.IsType<SqlParam[]>(first.Parameters).Select(x => x.Value));
        events.Clear();
        var warm = MultiCollectionPlan("Repeated", services,
            new AlternatingMultiSequence("groups", events, new int?[] { 5 }, new int?[] { 6, 7 }),
            new AlternatingMultiSequence("others", events, new int?[] { 8 }));
        Assert.Equal(new[] { "groups", "others", "groups" }, events);
        Assert.Equal(new object[] { 5, 8, 6, 7 }, Assert.IsType<SqlParam[]>(warm.Parameters).Select(x => x.Value));
        Assert.Same(first.CommandText, warm.CommandText);
        events.Clear();
        var swapped = MultiCollectionPlan("Repeated", services,
            new AlternatingMultiSequence("groups", events, new int?[] { 5, 6 }, new int?[] { 7 }),
            new AlternatingMultiSequence("others", events, new int?[] { 8 }));
        Assert.Equal(new[] { "groups", "others", "groups" }, events);
        Assert.Equal("Select `r`.`Id` \r\nFrom `MultiCollectionRow` As `r` \r\nWhere (`r`.`GroupId` In (@_p_0,@_p_1) Or `r`.`OtherGroup` In (@_p_2)) And `r`.`OtherGroup` In (@_p_3)", swapped.CommandText);
        Assert.Equal(new object[] { 5, 6, 8, 7 }, Assert.IsType<SqlParam[]>(swapped.Parameters).Select(x => x.Value));
        Assert.NotSame(first.CommandText, swapped.CommandText);
    }

    [Fact]
    public void MultiCollectionTemplate_OrAndDisabled_PreserveBridgeSemantics()
    {
        var services = SqlBuilderServices.CreateDefault();
        var first = MultiCollectionPlan("Or", services, new int?[] { 1 }, new int?[] { 2, 3 }, "alice");
        var warm = MultiCollectionPlan("Or", services, new int?[] { 4 }, new int?[] { 5, 6 }, "bob");
        Assert.Equal("Select `r`.`Id` \r\nFrom `MultiCollectionRow` As `r` \r\nWhere (`r`.`GroupId` In (@_p_0) Or `r`.`OtherGroup` In (@_p_1,@_p_2) And `r`.`Name`=@_p_3)", first.CommandText);
        Assert.Equal(new object[] { 4, 5, 6, "bob" }, Assert.IsType<SqlParam[]>(warm.Parameters).Select(x => x.Value));
        Assert.Same(first.CommandText, warm.CommandText);
        var events = new List<string>();
        var disabled = MultiCollectionPlan("And", services, false,
            new AlternatingMultiSequence("a", events), new AlternatingMultiSequence("b", events), null);
        Assert.Empty(events);
        Assert.Empty(Assert.IsType<SqlParam[]>(disabled.Parameters));
        Assert.Equal("Select `r`.`Id` \r\nFrom `MultiCollectionRow` As `r`", disabled.CommandText);
    }

    [Fact]
    public void MultiCollectionTemplate_NegatedContains_UsesTemplate()
    {
        var services = SqlBuilderServices.CreateDefault();
        var first = MultiCollectionPlan("Negated", services, new int?[] { 1 }, new int?[] { 2 });
        var next = MultiCollectionPlan("Negated", services, new int?[] { 3 }, new int?[] { 4 });
        Assert.Equal("Select `r`.`Id` \r\nFrom `MultiCollectionRow` As `r` \r\nWhere Not (`r`.`GroupId` In (@_p_0)) And `r`.`OtherGroup` In (@_p_1)", first.CommandText);
        Assert.Equal(first.CommandText, next.CommandText);
        Assert.Same(first.CommandText, next.CommandText);
        Assert.Equal(new object[] { 3, 4 }, Assert.IsType<SqlParam[]>(next.Parameters).Select(x => x.Value));
    }

    [Fact]
    public void MultiCollectionTemplate_OldRuntimeWithoutMultiProtocol_UsesBridge()
    {
        var runtimePath = typeof(SqlGeneratedQueryTemplate).Assembly.Location;
        var image = File.ReadAllBytes(runtimePath);
        using (var pe = new PEReader(new MemoryStream(image)))
        {
            var metadata = pe.GetMetadataReader();
            var operation = metadata.TypeDefinitions.Select(metadata.GetTypeDefinition).Single(type =>
                metadata.GetString(type.Name) == "Operation" && !type.GetDeclaringType().IsNil &&
                metadata.GetString(metadata.GetTypeDefinition(type.GetDeclaringType()).Name) == "SqlGeneratedQueryTemplate");
            var constructor = operation.GetMethods().Single(handle =>
            {
                var method = metadata.GetMethodDefinition(handle);
                return metadata.GetString(method.Name) == ".ctor" && method.GetParameters().Any(parameter =>
                    metadata.GetString(metadata.GetParameter(parameter).Name) == "collectionOccurrences");
            });
            var offset = pe.PEHeaders.MetadataStartOffset + metadata.GetTableMetadataOffset(TableIndex.MethodDef) +
                (MetadataTokens.GetRowNumber(constructor) - 1) * metadata.GetTableRowSize(TableIndex.MethodDef) + 6;
            var flags = (ushort)(image[offset] | image[offset + 1] << 8);
            flags = (ushort)((flags & ~(ushort)MethodAttributes.MemberAccessMask) | (ushort)MethodAttributes.Private);
            image[offset] = (byte)flags;
            image[offset + 1] = (byte)(flags >> 8);
        }
        var references = CreateMetadataReferences().Select(reference => reference is PortableExecutableReference file &&
            string.Equals(file.FilePath, runtimePath, StringComparison.OrdinalIgnoreCase)
                ? MetadataReference.CreateFromImage(image).WithProperties(reference.Properties)
                : reference).ToImmutableArray();
        var result = RunGenerator(MultiCollectionSource, metadataReferences: references);
        AssertNoCompilationErrors(result);
        Assert.Contains("SqlGeneratedQueryBridge.WherePredicate", result.GeneratedSource, StringComparison.Ordinal);
        Assert.DoesNotContain("SqlGeneratedQueryTemplate.Apply(source, Template_", result.GeneratedSource, StringComparison.Ordinal);
    }

    [Fact]
    public void MultiCollectionTemplate_SameEnumerableInDifferentSlots_EnumeratesForEachOccurrence()
    {
        var services = SqlBuilderServices.CreateDefault();
        var events = new List<string>();
        var shared = new AlternatingMultiSequence("shared", events, new int?[] { 1 }, new int?[] { 2, 3 });
        var first = MultiCollectionPlan("And", services, true, shared, shared, "a");
        Assert.Equal(new[] { "shared", "shared" }, events);
        Assert.Equal("Select `r`.`Id` \r\nFrom `MultiCollectionRow` As `r` \r\nWhere `r`.`GroupId` In (@_p_0) And `r`.`OtherGroup` In (@_p_1,@_p_2) And `r`.`Name`=@_p_3", first.CommandText);
        Assert.Equal(new object[] { 1, 2, 3, "a" }, Assert.IsType<SqlParam[]>(first.Parameters).Select(x => x.Value));
        events.Clear();
        var other = new AlternatingMultiSequence("shared", events, new int?[] { 4 }, new int?[] { 5, 6 });
        var warm = MultiCollectionPlan("And", services, true, other, other, "b");
        Assert.Equal(new[] { "shared", "shared" }, events);
        Assert.Same(first.CommandText, warm.CommandText);
        Assert.Equal(new object[] { 4, 5, 6, "b" }, Assert.IsType<SqlParam[]>(warm.Parameters).Select(x => x.Value));
    }

    [Fact]
    public void MultiCollectionTemplate_GeneratedPlans_ExecuteCurrentRowsInSqlite()
    {
        var services = SqlBuilderServices.CreateDefault();
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE MultiCollectionRow (Id INTEGER, GroupId INTEGER, OtherGroup INTEGER, Name TEXT); " +
            "INSERT INTO MultiCollectionRow VALUES (1, 1, 2, 'alice'), (2, 2, 1, 'bob'), (3, NULL, 1, NULL), (4, 3, 1, 'alice');";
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
        Assert.Equal(new[] { 1 }, Rows(MultiCollectionPlan("And", services, true, new int?[] { 1 }, new int?[] { 1, 2 }, "alice")));
        Assert.Equal(new[] { 2 }, Rows(MultiCollectionPlan("And", services, true, new int?[] { 2 }, new int?[] { 1, 2 }, "bob")));
        Assert.Equal(new[] { 4 }, Rows(MultiCollectionPlan("And", services, true, new int?[] { 1, 3 }, new int?[] { 1 }, "alice")));
        Assert.Empty(Rows(MultiCollectionPlan("And", services, true, Array.Empty<int?>(), new int?[] { 1 }, "alice")));
        Assert.Equal(new[] { 1, 2, 3, 4 }, Rows(MultiCollectionPlan("And", services, false, null, null, null)));
        Assert.Equal(new[] { 1, 2, 4 }, Rows(MultiCollectionPlan("Or", services, new int?[] { 1, 2 }, new int?[] { 1 }, "alice")));
    }

    [Fact]
    public void MultiCollectionTemplate_SingleJoinWhereIf_UsesBridgeForEnabledAndDisabledShapes()
    {
        var services = SqlBuilderServices.CreateDefault();
        SqlQueryPlan Run(bool join, int? group, int? other, string name) =>
            MultiCollectionPlan("JoinWhere", services, join, true, new int?[] { group }, new int?[] { other }, name);
        var joined = Run(true, 1, 2, "a");
        var joinedWarm = Run(true, 3, 4, "b");
        var off = Run(false, 1, 2, "a");
        var offWarm = Run(false, 3, 4, "b");
        const string prefix = "Select `r`.`Id` \r\nFrom `MultiCollectionRow` As `r`";
        const string where = " \r\nWhere `r`.`GroupId` In (@_p_0) And `r`.`OtherGroup` In (@_p_1) And `r`.`Name`=@_p_2";
        Assert.Equal(prefix + " \r\nJoin `MultiJoinItem` As `i` On `r`.`Id`=`i`.`RowId`" + where, joined.CommandText);
        Assert.Equal(prefix + where, off.CommandText);
        Assert.Equal(joined.CommandText, joinedWarm.CommandText);
        Assert.Equal(off.CommandText, offWarm.CommandText);
        Assert.NotSame(joined.CommandText, joinedWarm.CommandText);
        Assert.NotSame(off.CommandText, offWarm.CommandText);
        Assert.Equal(new object[] { 3, 4, "b" }, Assert.IsType<SqlParam[]>(joinedWarm.Parameters).Select(x => x.Value));
        Assert.Equal(new object[] { 3, 4, "b" }, Assert.IsType<SqlParam[]>(offWarm.Parameters).Select(x => x.Value));
    }

    private sealed class AlternatingMultiSequence : IEnumerable<int?>
    {
        private readonly string _name;
        private readonly List<string> _events;
        private readonly int?[][] _values;
        private int _next;
        public AlternatingMultiSequence(string name, List<string> events, params int?[][] values) =>
            (_name, _events, _values) = (name, events, values);
        public IEnumerator<int?> GetEnumerator()
        {
            _events.Add(_name);
            return ((IEnumerable<int?>)_values[_next++]).GetEnumerator();
        }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
