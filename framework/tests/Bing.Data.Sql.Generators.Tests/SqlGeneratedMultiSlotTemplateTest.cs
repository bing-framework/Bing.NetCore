using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Collections.Immutable;
using Bing.Data.Sql;
using Bing.Data.Sql.Builders;
using Bing.Data.Sql.Builders.Core;
using Bing.Data.Sql.Builders.Params;
using Bing.Data.Sql.Metadata;
using Bing.Data.Sql.Configs;
using Microsoft.Data.Sqlite;
using Microsoft.CodeAnalysis;
using Moq;
using Xunit;

namespace Bing.Data.Sql.Generators.Tests;

public sealed partial class SqlQueryGeneratorTest
{
    private const string MultiSlotSource = """
        using System.Collections.Generic;
        using System;
        using System.Linq.Expressions;
        using Bing.Data.Sql;
        public sealed class MultiSlotRow
        {
            public int Id { get; set; }
            public string Name { get; set; }
            public string Alias { get; set; }
            public long LongId { get; set; }
            public int? Optional { get; set; }
        }
        public static class MultiSlotConsumer
        {
            public static readonly Expression<Func<MultiSlotRow, (int minimum, string name), bool>> Shared =
                (row, value) => row.Id >= value.minimum && row.Name == value.name;
            public static List<MultiSlotRow> Load(ISqlQueryPlanExecutor executor, ISqlBuilder builder,
                bool enabled, int minimum, string name, string alias, string tableAlias) =>
                SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<MultiSlotRow>(tableAlias)
                    .WhereIf<MultiSlotRow, (int minimum, string name, string alias)>(enabled, (minimum, name, alias),
                        (row, value) => row.Id >= value.minimum && !(row.Name != value.name || row.Alias == value.alias), tableAlias)
                    .Select<MultiSlotRow>(row => row.Id, tableAlias).ToList<MultiSlotRow>();
            public static List<MultiSlotRow> Required(ISqlQueryPlanExecutor executor, ISqlBuilder builder, int id, int? optional) =>
                SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<MultiSlotRow>("r")
                    .Where<MultiSlotRow, (int id, int? optional)>((id, optional),
                        (row, value) => row.LongId >= value.id && row.Optional == value.optional && row.Id == value.id, "r")
                    .Select<MultiSlotRow>(row => row.Id, "r").ToList<MultiSlotRow>();
            public static List<MultiSlotRow> Cached(ISqlQueryPlanExecutor executor, ISqlBuilder builder, bool enabled, int minimum, string name) =>
                SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<MultiSlotRow>("r")
                    .WhereIf<MultiSlotRow, (int minimum, string name)>(enabled, (minimum, name), Shared, "r")
                    .Select<MultiSlotRow>(row => row.Id, "r").ToList<MultiSlotRow>();
            public static List<MultiSlotRow> Unsupported(ISqlQueryPlanExecutor executor, ISqlBuilder builder, int minimum, string text) =>
                SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<MultiSlotRow>("r")
                    .WhereIf<MultiSlotRow, (int minimum, string text)>(true, (minimum, text),
                        (row, value) => row.Id >= value.minimum && row.Name.Contains(value.text), "r")
                    .Select<MultiSlotRow>(row => row.Id, "r").ToList<MultiSlotRow>();
            private static T Mark<T>(List<string> events, string name, T value) { events.Add(name); return value; }
            public static List<MultiSlotRow> Timed(ISqlQueryPlanExecutor executor, ISqlBuilder builder, List<string> events, bool enabled) =>
                SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<MultiSlotRow>("r")
                    .WhereIf<MultiSlotRow, (int minimum, string name, string alias)>(Mark(events, "condition", enabled),
                        (Mark(events, "minimum", 1), Mark(events, "name", "alice"), Mark(events, "alias", "blocked")),
                        (row, value) => row.Id >= value.minimum && !(row.Name != value.name || row.Alias == value.alias),
                        Mark(events, "where-alias", "r"))
                    .Select<MultiSlotRow>(row => row.Id, Mark(events, "select-alias", "r")).ToList<MultiSlotRow>();
        }
        """;

    private static readonly Lazy<GeneratedExplicitValueFixture> MultiSlotFixture = new(() =>
    {
        var options = new TestAnalyzerConfigOptionsProvider(new Dictionary<string, string>
            { [StrictAotProperty] = "true" });
        var result = RunGenerator(MultiSlotSource, analyzerConfigOptionsProvider: options);
        AssertNoCompilationErrors(result);
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Id is "BINGSQLG001" or "BINGSQLG002");
        return new GeneratedExplicitValueFixture(LoadGeneratedAssembly(result), result.GeneratedSource);
    });

    private static SqlQueryPlan ExecuteMultiSlot(string methodName, SqlBuilderServices services, params object[] values)
    {
        var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CapturingPlanExecutor>();
        var arguments = new object[] { executor, new SqliteBuilder(services) }.Concat(values).ToArray();
        MultiSlotFixture.Value.Assembly.GetType("MultiSlotConsumer")!.GetMethod(methodName)!.Invoke(null, arguments);
        return Assert.IsType<SqlQueryPlan>(((CapturingPlanExecutor)executor).Plan);
    }

    /// <summary>不同槽位参与组合时应复用结构，同时按顺序绑定本次值。</summary>
    [Fact]
    public void MultiSlotTemplate_UsesCurrentValuesAndReusesMatchingShape()
    {
        var result = RunGenerator(MultiSlotSource);
        AssertNoCompilationErrors(result);
        Assert.Contains("SqlGeneratedQueryTemplate.Apply(source, Template_", result.GeneratedSource, StringComparison.Ordinal);
        var method = LoadGeneratedAssembly(result).GetType("MultiSlotConsumer")!.GetMethod("Load")!;
        var services = SqlBuilderServices.CreateDefault();
        SqlQueryPlan Execute(int minimum, string name, string alias)
        {
            var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CapturingPlanExecutor>();
            method.Invoke(null, new object[] { executor, new SqliteBuilder(services), true, minimum, name, alias, "r" });
            return Assert.IsType<SqlQueryPlan>(((CapturingPlanExecutor)executor).Plan);
        }
        var cold = Execute(1, "alice", "blocked");
        var warm = Execute(2, "bob", "bob");
        Assert.Equal("Select `r`.`Id` \r\nFrom `MultiSlotRow` As `r` \r\nWhere `r`.`Id`>=@_p_0 And Not ((`r`.`Name`<>@_p_1 Or `r`.`Alias`=@_p_2))", cold.CommandText);
        Assert.Same(cold.CommandText, warm.CommandText);
        Assert.Equal(new object[] { 1, "alice", "blocked" }, Assert.IsType<SqlParam[]>(cold.Parameters).Select(p => p.Value));
        Assert.Equal(new object[] { 2, "bob", "bob" }, Assert.IsType<SqlParam[]>(warm.Parameters).Select(p => p.Value));
    }

    /// <summary>每个空值槽都决定结构，关闭条件仍不绑定，并在 SQLite 执行各形状。</summary>
    [Fact]
    public void MultiSlotTemplate_NullPatternsAndDisabledShape_ExecuteInSqlite()
    {
        var services = SqlBuilderServices.CreateDefault();
        SqlQueryPlan Run(bool enabled, int min, string name, string alias) =>
            ExecuteMultiSlot("Load", services, enabled, min, name, alias, "r");
        var all = Run(true, 1, "alice", "blocked");
        var nameNull = Run(true, 1, null, "blocked");
        var aliasNull = Run(true, 1, "alice", null);
        var bothNull = Run(true, 1, null, null);
        var off = Run(false, 99, "ignored", "ignored");
        const string prefix = "Select `r`.`Id` \r\nFrom `MultiSlotRow` As `r`";
        Assert.Equal(prefix + " \r\nWhere `r`.`Id`>=@_p_0 And Not ((`r`.`Name`<>@_p_1 Or `r`.`Alias`=@_p_2))", all.CommandText);
        Assert.Equal(prefix + " \r\nWhere `r`.`Id`>=@_p_0 And Not ((`r`.`Name` Is Not Null Or `r`.`Alias`=@_p_2))", nameNull.CommandText);
        Assert.Equal(prefix + " \r\nWhere `r`.`Id`>=@_p_0 And Not ((`r`.`Name`<>@_p_1 Or `r`.`Alias` Is Null))", aliasNull.CommandText);
        Assert.Equal(prefix + " \r\nWhere `r`.`Id`>=@_p_0 And Not ((`r`.`Name` Is Not Null Or `r`.`Alias` Is Null))", bothNull.CommandText);
        Assert.Equal(prefix, off.CommandText);
        Assert.Same(nameNull.CommandText, Run(true, 2, null, "other").CommandText);
        Assert.Same(aliasNull.CommandText, Run(true, 2, "bob", null).CommandText);
        Assert.Same(bothNull.CommandText, Run(true, 2, null, null).CommandText);
        Assert.NotSame(nameNull.CommandText, aliasNull.CommandText);
        Assert.Equal(new object[] { 1, "blocked" }, Assert.IsType<SqlParam[]>(nameNull.Parameters).Select(p => p.Value));
        Assert.Equal(new object[] { 1, "alice" }, Assert.IsType<SqlParam[]>(aliasNull.Parameters).Select(p => p.Value));
        Assert.Equal(new object[] { 1 }, Assert.IsType<SqlParam[]>(bothNull.Parameters).Select(p => p.Value));
        Assert.Empty(Assert.IsType<SqlParam[]>(off.Parameters));

        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE MultiSlotRow (Id INTEGER, Name TEXT, Alias TEXT); INSERT INTO MultiSlotRow VALUES (1, 'alice', 'ok'), (2, 'bob', 'blocked'), (3, NULL, 'ok'), (4, 'alice', NULL), (5, NULL, NULL);";
        command.ExecuteNonQuery();
        foreach (var (plan, expected) in new[] { (all, new[] { 1 }), (nameNull, new[] { 3 }), (aliasNull, new[] { 1 }), (bothNull, new[] { 3 }), (off, new[] { 1, 2, 3, 4, 5 }) })
        {
            command.CommandText = plan.CommandText;
            command.Parameters.Clear();
            foreach (var parameter in Assert.IsType<SqlParam[]>(plan.Parameters))
                command.Parameters.AddWithValue(parameter.Name, parameter.Value ?? DBNull.Value);
            using var reader = command.ExecuteReader();
            var ids = new List<int>();
            while (reader.Read()) ids.Add(reader.GetInt32(0));
            Assert.Equal(expected, ids);
        }
    }

    /// <summary>普通 Where、重复槽位、可空字段和数值提升均使用当前参数类型。</summary>
    [Fact]
    public void MultiSlotTemplate_RequiredWithPromotionAndNullableValue_PreservesSlotOrder()
    {
        var services = SqlBuilderServices.CreateDefault();
        var first = ExecuteMultiSlot("Required", services, 7, (int?)3);
        var warm = ExecuteMultiSlot("Required", services, 9, (int?)4);
        var nullValue = ExecuteMultiSlot("Required", services, 10, null);
        Assert.Equal("Select `r`.`Id` \r\nFrom `MultiSlotRow` As `r` \r\nWhere `r`.`LongId`>=@_p_0 And `r`.`Optional`=@_p_1 And `r`.`Id`=@_p_2", first.CommandText);
        Assert.Equal("Select `r`.`Id` \r\nFrom `MultiSlotRow` As `r` \r\nWhere `r`.`LongId`>=@_p_0 And `r`.`Optional` Is Null And `r`.`Id`=@_p_2", nullValue.CommandText);
        Assert.Same(first.CommandText, warm.CommandText);
        var parameters = Assert.IsType<SqlParam[]>(warm.Parameters);
        Assert.Equal(9L, Assert.IsType<long>(parameters[0].Value));
        Assert.Equal(4, Assert.IsType<int>(parameters[1].Value));
        Assert.Equal(9, Assert.IsType<int>(parameters[2].Value));
    }

    /// <summary>静态只读表达式沿用同一值槽绑定和关闭条件合同。</summary>
    [Fact]
    public void MultiSlotTemplate_CachedPredicate_BindsCurrentTuple()
    {
        var services = SqlBuilderServices.CreateDefault();
        var first = ExecuteMultiSlot("Cached", services, true, 1, "a");
        var hot = ExecuteMultiSlot("Cached", services, true, 2, "b");
        var off = ExecuteMultiSlot("Cached", services, false, 9, "unused");
        Assert.Equal("Select `r`.`Id` \r\nFrom `MultiSlotRow` As `r` \r\nWhere `r`.`Id`>=@_p_0 And `r`.`Name`=@_p_1", first.CommandText);
        Assert.Same(first.CommandText, hot.CommandText);
        Assert.Equal(new object[] { 2, "b" }, Assert.IsType<SqlParam[]>(hot.Parameters).Select(p => p.Value));
        Assert.Equal("Select `r`.`Id` \r\nFrom `MultiSlotRow` As `r`", off.CommandText);
        Assert.Empty(Assert.IsType<SqlParam[]>(off.Parameters));
    }

    /// <summary>别名、并发请求及相等但独立的值槽不会互相污染。</summary>
    [Fact]
    public void MultiSlotTemplate_AliasAndConcurrentRequests_AreIsolated()
    {
        var services = SqlBuilderServices.CreateDefault();
        var first = ExecuteMultiSlot("Load", services, true, 1, "same", "same", "r");
        var other = ExecuteMultiSlot("Load", services, true, 2, "x", "y", "x");
        Assert.Equal("Select `x`.`Id` \r\nFrom `MultiSlotRow` As `x` \r\nWhere `x`.`Id`>=@_p_0 And Not ((`x`.`Name`<>@_p_1 Or `x`.`Alias`=@_p_2))", other.CommandText);
        Assert.Same(first.CommandText, ExecuteMultiSlot("Load", services, true, 3, "n", "a", "r").CommandText);
        Parallel.For(0, 32, i =>
        {
            var plan = ExecuteMultiSlot("Load", services, true, i, "n" + i, "a" + i, "r");
            Assert.Same(first.CommandText, plan.CommandText);
            Assert.Equal(new object[] { i, "n" + i, "a" + i }, Assert.IsType<SqlParam[]>(plan.Parameters).Select(p => p.Value));
        });
    }

    /// <summary>不受支持的字符串 Contains 组合继续走既有桥接，仍返回完整正确 SQL。</summary>
    [Fact]
    public void MultiSlotTemplate_UnsupportedContains_FallsBackToBridge()
    {
        var source = MultiSlotFixture.Value.GeneratedSource;
        Assert.Contains("SqlGeneratedPredicate.CompareParameter", source, StringComparison.Ordinal);
        var services = SqlBuilderServices.CreateDefault();
        var first = ExecuteMultiSlot("Unsupported", services, 2, "al");
        var second = ExecuteMultiSlot("Unsupported", services, 5, "bo");
        Assert.Equal("Select `r`.`Id` \r\nFrom `MultiSlotRow` As `r` \r\nWhere `r`.`Id`>=@_p_0 And `r`.`Name` Like @_p_1", first.CommandText);
        Assert.Equal(first.CommandText, second.CommandText);
        Assert.NotSame(first.CommandText, second.CommandText);
        Assert.Equal(new object[] { 5, "%bo%" }, Assert.IsType<SqlParam[]>(second.Parameters).Select(p => p.Value));
    }

    /// <summary>所有实参在绑定前求值，转换逐列执行且发生在后续调用实参之前。</summary>
    [Fact]
    public void MultiSlotTemplate_ArgumentAndConverterTiming_MatchesCallOrder()
    {
        var events = new List<string>();
        var selector = new Mock<IFieldValueConverterSelector>();
        selector.Setup(x => x.ConvertToProvider(It.IsAny<object>(), It.IsAny<ColumnMappingMetadata>(), It.IsAny<DatabaseContext>()))
            .Returns((object value, ColumnMappingMetadata column, DatabaseContext context) => { events.Add("convert-" + column.PropertyName); return value; });
        var services = new SqlBuilderServices(parameterFactory: new DefaultSqlParameterFactory(selector.Object));
        var enabled = ExecuteMultiSlot("Timed", services, events, true);
        Assert.Equal(new[] { "condition", "minimum", "name", "alias", "where-alias", "convert-Id", "convert-Name", "convert-Alias", "select-alias" }, events);
        Assert.Equal("Select `r`.`Id` \r\nFrom `MultiSlotRow` As `r` \r\nWhere `r`.`Id`>=@_p_0 And Not ((`r`.`Name`<>@_p_1 Or `r`.`Alias`=@_p_2))", enabled.CommandText);
        events.Clear();
        var disabled = ExecuteMultiSlot("Timed", services, events, false);
        Assert.Equal(new[] { "condition", "minimum", "name", "alias", "where-alias", "select-alias" }, events);
        Assert.Equal("Select `r`.`Id` \r\nFrom `MultiSlotRow` As `r`", disabled.CommandText);
    }

    /// <summary>旧运行库缺少多槽构造器时仍生成可编译的普通桥接。</summary>
    [Fact]
    public void MultiSlotTemplate_OldRuntimeWithoutIndexedConstructor_UsesBridge()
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
                    metadata.GetString(metadata.GetParameter(parameter).Name) == "values") &&
                    !method.GetParameters().Any(parameter => metadata.GetString(metadata.GetParameter(parameter).Name) == "collectionShape");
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
        var result = RunGenerator(MultiSlotSource, metadataReferences: references);
        AssertNoCompilationErrors(result);
        Assert.Contains("SqlGeneratedQueryBridge.WherePredicate", result.GeneratedSource, StringComparison.Ordinal);
        Assert.DoesNotContain("SqlGeneratedQueryTemplate.Apply(source, Template_", result.GeneratedSource, StringComparison.Ordinal);
    }

    /// <summary>已支持的单连接后跟多值条件时，连接和空值形状分别隔离并执行实际 SQL。</summary>
    [Theory]
    [InlineData("JoinIf")]
    [InlineData("LeftJoinIf")]
    public void MultiSlotTemplate_OptionalJoin_ComposesIndependentShapes(string join)
    {
        var source = $$"""
            using System.Collections.Generic;
            using Bing.Data.Sql;
            public sealed class MultiOwner { public int Id { get; set; } public string Name { get; set; } }
            public sealed class MultiItem { public int OwnerId { get; set; } }
            public static class MultiJoinConsumer {
                public static List<MultiOwner> Load(ISqlQueryPlanExecutor executor, ISqlBuilder builder,
                    bool enabled, int minimum, string name) =>
                    SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<MultiOwner>("o")
                        .{{join}}<MultiOwner, MultiItem>(enabled, (o, i) => o.Id == i.OwnerId,
                            new SqlJoinOptions { LeftAlias = "o", RightAlias = "i" })
                        .Where<MultiOwner, (int minimum, string name)>((minimum, name),
                            (o, value) => o.Id >= value.minimum && o.Name == value.name, "o")
                        .Select<MultiOwner>(o => o.Id, "o").ToList<MultiOwner>();
            }
            """;
        var generated = RunGenerator(source);
        AssertNoCompilationErrors(generated);
        Assert.Contains("SqlGeneratedQueryTemplate.Apply(source, Template_", generated.GeneratedSource, StringComparison.Ordinal);
        var method = LoadGeneratedAssembly(generated).GetType("MultiJoinConsumer")!.GetMethod("Load")!;
        var services = SqlBuilderServices.CreateDefault();
        SqlQueryPlan Run(bool enabled, int minimum, string name)
        {
            var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CapturingPlanExecutor>();
            method.Invoke(null, new object[] { executor, new SqliteBuilder(services), enabled, minimum, name });
            return Assert.IsType<SqlQueryPlan>(((CapturingPlanExecutor)executor).Plan);
        }
        var enabled = Run(true, 1, "alice");
        var warm = Run(true, 2, "bob");
        var nullName = Run(true, 1, null);
        var disabled = Run(false, 1, "alice");
        var joinSql = join == "JoinIf" ? "Join" : "Left Join";
        const string prefix = "Select `o`.`Id` \r\nFrom `MultiOwner` As `o`";
        var joined = $" \r\n{joinSql} `MultiItem` As `i` On `o`.`Id`=`i`.`OwnerId`";
        Assert.Equal(prefix + joined + " \r\nWhere `o`.`Id`>=@_p_0 And `o`.`Name`=@_p_1", enabled.CommandText);
        Assert.Same(enabled.CommandText, warm.CommandText);
        Assert.Equal(prefix + joined + " \r\nWhere `o`.`Id`>=@_p_0 And `o`.`Name` Is Null", nullName.CommandText);
        Assert.Equal(prefix + " \r\nWhere `o`.`Id`>=@_p_0 And `o`.`Name`=@_p_1", disabled.CommandText);
        Assert.NotSame(enabled.CommandText, nullName.CommandText);
        Assert.NotSame(enabled.CommandText, disabled.CommandText);
        Assert.Equal(new object[] { 2, "bob" }, Assert.IsType<SqlParam[]>(warm.Parameters).Select(parameter => parameter.Value));

        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE MultiOwner (Id INTEGER, Name TEXT); CREATE TABLE MultiItem (OwnerId INTEGER); " +
            "INSERT INTO MultiOwner VALUES (1, 'alice'), (2, 'bob'), (3, NULL); INSERT INTO MultiItem VALUES (1), (3);";
        command.ExecuteNonQuery();
        int[] Rows(SqlQueryPlan plan)
        {
            command.CommandText = plan.CommandText;
            command.Parameters.Clear();
            foreach (var parameter in Assert.IsType<SqlParam[]>(plan.Parameters))
                command.Parameters.AddWithValue(parameter.Name, parameter.Value ?? DBNull.Value);
            using var reader = command.ExecuteReader();
            var rows = new List<int>();
            while (reader.Read()) rows.Add(reader.GetInt32(0));
            return rows.ToArray();
        }
        Assert.Equal(new[] { 1 }, Rows(enabled));
        Assert.Equal(join == "JoinIf" ? Array.Empty<int>() : new[] { 2 }, Rows(warm));
        Assert.Equal(new[] { 3 }, Rows(nullName));
        Assert.Equal(new[] { 1 }, Rows(disabled));
    }
}
