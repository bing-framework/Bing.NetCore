using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Collections.Immutable;
using Bing.Data.Sql;
using Bing.Data.Sql.Builders;
using Bing.Data.Sql.Builders.Core;
using Bing.Data.Sql.Builders.Params;
using Microsoft.Data.Sqlite;
using Microsoft.CodeAnalysis;
using Xunit;

namespace Bing.Data.Sql.Generators.Tests;

public sealed partial class SqlQueryGeneratorTest
{
    private const string CompositeCollectionSource = """
        using System.Collections.Generic;
        using System.Linq;
        using Bing.Data.Sql;
        public sealed class CompositeCollectionRow
        {
            public int Id { get; set; }
            public int? GroupId { get; set; }
            public int? OtherGroup { get; set; }
            public string Name { get; set; }
        }
        public static class CompositeCollectionConsumer
        {
            public static List<CompositeCollectionRow> And(ISqlQueryPlanExecutor executor, ISqlBuilder builder,
                bool enabled, IEnumerable<int?> ids, string name) =>
                SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<CompositeCollectionRow>("r")
                    .WhereIf<CompositeCollectionRow, (IEnumerable<int?> ids, string name)>(enabled, (ids, name),
                        (row, value) => value.ids.Contains(row.GroupId) && row.Name == value.name, "r")
                    .Select<CompositeCollectionRow>(row => row.Id, "r").ToList<CompositeCollectionRow>();
            public static List<CompositeCollectionRow> Or(ISqlQueryPlanExecutor executor, ISqlBuilder builder,
                List<int?> ids, string name) =>
                SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<CompositeCollectionRow>("r")
                    .Where<CompositeCollectionRow, (string name, List<int?> ids)>((name, ids),
                        (row, value) => row.Name == value.name || value.ids.Contains(row.GroupId), "r")
                    .Select<CompositeCollectionRow>(row => row.Id, "r").ToList<CompositeCollectionRow>();
            public static List<CompositeCollectionRow> Twice(ISqlQueryPlanExecutor executor, ISqlBuilder builder,
                int?[] ids, string name) =>
                SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<CompositeCollectionRow>("r")
                    .Where<CompositeCollectionRow, (int?[] ids, string name)>((ids, name),
                        (row, value) => (value.ids.Contains(row.GroupId) || value.ids.Contains(row.OtherGroup)) && row.Name == value.name, "r")
                    .Select<CompositeCollectionRow>(row => row.Id, "r").ToList<CompositeCollectionRow>();
            public static List<CompositeCollectionRow> Array(ISqlQueryPlanExecutor executor, ISqlBuilder builder,
                int?[] ids, string name) =>
                SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<CompositeCollectionRow>("r")
                    .Where<CompositeCollectionRow, (int?[] ids, string name)>((ids, name),
                        (row, value) => value.ids.Contains(row.GroupId) && row.Name == value.name, "r")
                    .Select<CompositeCollectionRow>(row => row.Id, "r").ToList<CompositeCollectionRow>();
            public static List<CompositeCollectionRow> Negated(ISqlQueryPlanExecutor executor, ISqlBuilder builder,
                int?[] ids, string name) =>
                SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<CompositeCollectionRow>("r")
                    .Where<CompositeCollectionRow, (int?[] ids, string name)>((ids, name),
                        (row, value) => !value.ids.Contains(row.GroupId) && row.Name == value.name, "r")
                    .Select<CompositeCollectionRow>(row => row.Id, "r").ToList<CompositeCollectionRow>();
        }
        """;

    private static readonly Lazy<(Assembly Assembly, string Source)> CompositeCollectionFixture = new(() =>
    {
        var options = new TestAnalyzerConfigOptionsProvider(new Dictionary<string, string> { [StrictAotProperty] = "true" });
        var result = RunGenerator(CompositeCollectionSource, analyzerConfigOptionsProvider: options);
        AssertNoCompilationErrors(result);
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Id is "BINGSQLG001" or "BINGSQLG002");
        return (LoadGeneratedAssembly(result), result.GeneratedSource);
    });

    private static SqlQueryPlan CompositeCollectionPlan(string method, SqlBuilderServices services, params object[] values)
    {
        var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CapturingPlanExecutor>();
        var arguments = new object[] { executor, new SqliteBuilder(services) }.Concat(values).ToArray();
        CompositeCollectionFixture.Value.Assembly.GetType("CompositeCollectionConsumer")!.GetMethod(method)!.Invoke(null, arguments);
        return Assert.IsType<SqlQueryPlan>(((CapturingPlanExecutor)executor).Plan);
    }

    /// <summary>集合与独立标量组合时确实生成模板，并按本次请求绑定参数。</summary>
    [Fact]
    public void CompositeCollectionTemplate_And_UsesTemplateAndCurrentValues()
    {
        var result = RunGenerator(CompositeCollectionSource);
        AssertNoCompilationErrors(result);
        Assert.Equal(10, CountOccurrences(result.GeneratedSource, "SqlGeneratedQueryTemplate.Apply(source, Template_"));
        var method = LoadGeneratedAssembly(result).GetType("CompositeCollectionConsumer")!.GetMethod("And")!;
        var services = SqlBuilderServices.CreateDefault();
        SqlQueryPlan Run(int?[] ids, string name)
        {
            var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CapturingPlanExecutor>();
            method.Invoke(null, new object[] { executor, new SqliteBuilder(services), true, ids, name });
            return Assert.IsType<SqlQueryPlan>(((CapturingPlanExecutor)executor).Plan);
        }
        var cold = Run(new int?[] { 1, 2 }, "alice");
        var warm = Run(new int?[] { 2, 3 }, "bob");
        Assert.Equal("Select `r`.`Id` \r\nFrom `CompositeCollectionRow` As `r` \r\nWhere `r`.`GroupId` In (@_p_0,@_p_1) And `r`.`Name`=@_p_2", cold.CommandText);
        Assert.Same(cold.CommandText, warm.CommandText);
        Assert.Equal(new object[] { 2, 3, "bob" }, Assert.IsType<SqlParam[]>(warm.Parameters).Select(parameter => parameter.Value));
    }

    /// <summary>空集合、空元素、不同长度及关闭条件均保留桥接 SQL 和参数合同。</summary>
    [Fact]
    public void CompositeCollectionTemplate_ShapesAndRepeatedCollection_AreIsolated()
    {
        var services = SqlBuilderServices.CreateDefault();
        SqlQueryPlan Run(bool enabled, IEnumerable<int?> ids, string name) =>
            CompositeCollectionPlan("And", services, enabled, ids, name);
        var values = new int?[] { 1, null, 1 };
        var first = Run(true, values, "alice");
        values[0] = 3;
        var warm = Run(true, values, "bob");
        var empty = Run(true, Array.Empty<int?>(), "alice");
        var nullCollection = Run(true, null, "alice");
        var single = Run(true, new int?[] { 2 }, null);
        var disabled = Run(false, null, null);
        const string prefix = "Select `r`.`Id` \r\nFrom `CompositeCollectionRow` As `r`";
        Assert.Equal(prefix + " \r\nWhere `r`.`GroupId` In (@_p_0,@_p_1,@_p_2) And `r`.`Name`=@_p_3", first.CommandText);
        Assert.Same(first.CommandText, warm.CommandText);
        Assert.Equal(new object[] { 1, null, 1, "alice" }, Assert.IsType<SqlParam[]>(first.Parameters).Select(x => x.Value));
        Assert.Equal(new object[] { 3, null, 1, "bob" }, Assert.IsType<SqlParam[]>(warm.Parameters).Select(x => x.Value));
        Assert.Equal(prefix + " \r\nWhere 1 = 0 And `r`.`Name`=@_p_0", empty.CommandText);
        Assert.Equal(empty.CommandText, nullCollection.CommandText);
        Assert.Equal(prefix + " \r\nWhere `r`.`GroupId` In (@_p_0) And `r`.`Name` Is Null", single.CommandText);
        Assert.Equal(prefix, disabled.CommandText);
        Assert.Empty(Assert.IsType<SqlParam[]>(disabled.Parameters));
        Assert.NotSame(first.CommandText, single.CommandText);
    }

    /// <summary>标量在 OR 左侧时，null 消耗的参数编号与集合绑定顺序保持不变。</summary>
    [Fact]
    public void CompositeCollectionTemplate_Or_ScalarNullAndCollectionLengths()
    {
        var services = SqlBuilderServices.CreateDefault();
        SqlQueryPlan Run(List<int?> ids, string name) => CompositeCollectionPlan("Or", services, ids, name);
        var first = Run(new List<int?> { 1, 2 }, "alice");
        var warm = Run(new List<int?> { 2, null }, "bob");
        var nullName = Run(new List<int?> { 2, 3 }, null);
        var sameCount = Run(new List<int?> { 2 }, "alice");
        var empty = Run(new List<int?>(), "alice");
        const string prefix = "Select `r`.`Id` \r\nFrom `CompositeCollectionRow` As `r`";
        Assert.Equal(prefix + " \r\nWhere (`r`.`Name`=@_p_0 Or `r`.`GroupId` In (@_p_1,@_p_2))", first.CommandText);
        Assert.Same(first.CommandText, warm.CommandText);
        Assert.Equal(new object[] { "bob", 2, null }, Assert.IsType<SqlParam[]>(warm.Parameters).Select(x => x.Value));
        Assert.Equal(prefix + " \r\nWhere (`r`.`Name` Is Null Or `r`.`GroupId` In (@_p_1,@_p_2))", nullName.CommandText);
        Assert.Equal(prefix + " \r\nWhere (`r`.`Name`=@_p_0 Or `r`.`GroupId` In (@_p_1))", sameCount.CommandText);
        Assert.Equal(Assert.IsType<SqlParam[]>(sameCount.Parameters).Length, Assert.IsType<SqlParam[]>(nullName.Parameters).Length);
        Assert.Equal(prefix + " \r\nWhere (`r`.`Name`=@_p_0 Or 1 = 0)", empty.CommandText);
        Assert.NotSame(first.CommandText, nullName.CommandText);
    }

    /// <summary>数组槽与接口及列表槽使用同一结构合同。</summary>
    [Fact]
    public void CompositeCollectionTemplate_Array_UsesCurrentValues()
    {
        var services = SqlBuilderServices.CreateDefault();
        var first = CompositeCollectionPlan("Array", services, new int?[] { 1, 2 }, "alice");
        var warm = CompositeCollectionPlan("Array", services, new int?[] { 3, 4 }, "bob");
        Assert.Equal("Select `r`.`Id` \r\nFrom `CompositeCollectionRow` As `r` \r\nWhere `r`.`GroupId` In (@_p_0,@_p_1) And `r`.`Name`=@_p_2", first.CommandText);
        Assert.Same(first.CommandText, warm.CommandText);
        Assert.Equal(new object[] { 3, 4, "bob" }, Assert.IsType<SqlParam[]>(warm.Parameters).Select(x => x.Value));
    }

    /// <summary>旧运行库缺少集合形状协议时继续生成普通桥接。</summary>
    [Fact]
    public void CompositeCollectionTemplate_OldRuntimeWithoutCollectionProtocol_UsesBridge()
    {
        var runtimePath = typeof(SqlGeneratedQueryTemplate).Assembly.Location;
        var image = File.ReadAllBytes(runtimePath);
        using (var pe = new PEReader(new MemoryStream(image)))
        {
            var metadata = pe.GetMetadataReader();
            var operation = metadata.TypeDefinitions.Select(metadata.GetTypeDefinition).Single(type =>
                metadata.GetString(type.Name) == "Operation" && !type.GetDeclaringType().IsNil &&
                metadata.GetString(metadata.GetTypeDefinition(type.GetDeclaringType()).Name) == "SqlGeneratedQueryTemplate");
            var constructors = operation.GetMethods().Where(handle =>
            {
                var method = metadata.GetMethodDefinition(handle);
                return metadata.GetString(method.Name) == ".ctor" && method.GetParameters().Any(parameter =>
                    metadata.GetString(metadata.GetParameter(parameter).Name) == "collectionShape");
            }).ToArray();
            Assert.Equal(2, constructors.Length);
            foreach (var constructor in constructors)
            {
                var offset = pe.PEHeaders.MetadataStartOffset + metadata.GetTableMetadataOffset(TableIndex.MethodDef) +
                    (MetadataTokens.GetRowNumber(constructor) - 1) * metadata.GetTableRowSize(TableIndex.MethodDef) + 6;
                var flags = (ushort)(image[offset] | image[offset + 1] << 8);
                flags = (ushort)((flags & ~(ushort)MethodAttributes.MemberAccessMask) | (ushort)MethodAttributes.Private);
                image[offset] = (byte)flags;
                image[offset + 1] = (byte)(flags >> 8);
            }
        }
        var references = CreateMetadataReferences().Select(reference => reference is PortableExecutableReference file &&
            string.Equals(file.FilePath, runtimePath, StringComparison.OrdinalIgnoreCase)
                ? MetadataReference.CreateFromImage(image).WithProperties(reference.Properties)
                : reference).ToImmutableArray();
        var result = RunGenerator(CompositeCollectionSource, metadataReferences: references);
        AssertNoCompilationErrors(result);
        Assert.Contains("SqlGeneratedQueryBridge.WherePredicate", result.GeneratedSource, StringComparison.Ordinal);
        Assert.DoesNotContain("SqlGeneratedQueryTemplate.Apply(source, Template_", result.GeneratedSource, StringComparison.Ordinal);
    }

    /// <summary>Repeated collection occurrences bind independent parameters and reuse their shape.</summary>
    [Fact]
    public void CompositeCollectionTemplate_TwoContains_ReusesShapeWithIndependentParameters()
    {
        var services = SqlBuilderServices.CreateDefault();
        var values = new int?[] { 1, 2 };
        var first = CompositeCollectionPlan("Twice", services, values, "alice");
        var second = CompositeCollectionPlan("Twice", services, values, "bob");
        Assert.Equal("Select `r`.`Id` \r\nFrom `CompositeCollectionRow` As `r` \r\nWhere (`r`.`GroupId` In (@_p_0,@_p_1) Or `r`.`OtherGroup` In (@_p_2,@_p_3)) And `r`.`Name`=@_p_4", first.CommandText);
        Assert.Equal(first.CommandText, second.CommandText);
        Assert.Same(first.CommandText, second.CommandText);
        Assert.Equal(new object[] { 1, 2, 1, 2, "bob" }, Assert.IsType<SqlParam[]>(second.Parameters).Select(x => x.Value));
    }

    /// <summary>集合取反沿用桥接 SQL 和当前参数，同时复用模板。</summary>
    [Fact]
    public void CompositeCollectionTemplate_NegatedContains_UsesTemplate()
    {
        var services = SqlBuilderServices.CreateDefault();
        var first = CompositeCollectionPlan("Negated", services, new int?[] { 1, 2 }, "alice");
        var second = CompositeCollectionPlan("Negated", services, new int?[] { 2, 3 }, "bob");
        Assert.Equal("Select `r`.`Id` \r\nFrom `CompositeCollectionRow` As `r` \r\nWhere Not (`r`.`GroupId` In (@_p_0,@_p_1)) And `r`.`Name`=@_p_2", first.CommandText);
        Assert.Equal(first.CommandText, second.CommandText);
        Assert.Same(first.CommandText, second.CommandText);
        Assert.Equal(new object[] { 2, 3, "bob" }, Assert.IsType<SqlParam[]>(second.Parameters).Select(x => x.Value));
    }

    /// <summary>生成计划在 SQLite 上执行 AND、OR、空集合及数据库 null 的实际语义。</summary>
    [Fact]
    public void CompositeCollectionTemplate_ExecutesCurrentValuesInSqlite()
    {
        var services = SqlBuilderServices.CreateDefault();
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE CompositeCollectionRow (Id INTEGER, GroupId INTEGER, OtherGroup INTEGER, Name TEXT); " +
            "INSERT INTO CompositeCollectionRow VALUES (1, 1, 2, 'alice'), (2, 2, 1, 'bob'), (3, NULL, 1, NULL), (4, 3, 1, 'alice');";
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
        Assert.Equal(new[] { 1, 4 }, Rows(CompositeCollectionPlan("And", services, true, new int?[] { 1, 3, null }, "alice")));
        Assert.Equal(new[] { 2 }, Rows(CompositeCollectionPlan("And", services, true, new int?[] { 2 }, "bob")));
        Assert.Empty(Rows(CompositeCollectionPlan("And", services, true, Array.Empty<int?>(), "alice")));
        Assert.Equal(new[] { 1, 2, 4 }, Rows(CompositeCollectionPlan("Or", services, new List<int?> { 2, null }, "alice")));
        Assert.Equal(new[] { 1, 2, 3, 4 }, Rows(CompositeCollectionPlan("And", services, false, null, null)));
    }
}
