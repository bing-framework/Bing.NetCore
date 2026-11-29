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
    /// <summary>字符串复合条件按空值与非空值分离形状，每次绑定当前值。</summary>
    [Fact]
    public void CompositeTemplate_WhenStringValueChanges_ReusesMatchingNullShape()
    {
        const string source = """
            using System.Collections.Generic;
            using Bing.Data.Sql;
            public sealed class TextCompositeRow { public int Id { get; set; } public string Name { get; set; } public string Alias { get; set; } }
            public static class TextCompositeConsumer {
                public static List<TextCompositeRow> Load(ISqlQueryPlanExecutor executor, ISqlBuilder builder, bool enabled, string value) =>
                    SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<TextCompositeRow>("r")
                        .WhereIf<TextCompositeRow, string>(enabled, value, (row, v) => row.Name == v || row.Alias == v, "r")
                        .Select<TextCompositeRow>(row => row.Id, "r").ToList<TextCompositeRow>();
            }
            """;
        var result = RunGenerator(source);
        AssertNoCompilationErrors(result);
        Assert.Equal(2, CountOccurrences(result.GeneratedSource, "SqlGeneratedQueryTemplate.Apply(source, Template_"));
        var consumer = LoadGeneratedAssembly(result).GetType("TextCompositeConsumer")!;
        var services = SqlBuilderServices.CreateDefault();
        SqlQueryPlan Execute(bool enabled, string value)
        {
            var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CapturingPlanExecutor>();
            consumer.GetMethod("Load")!.Invoke(null, new object[] { executor, new SqliteBuilder(services), enabled, value });
            return Assert.IsType<SqlQueryPlan>(((CapturingPlanExecutor)executor).Plan);
        }
        var nullCold = Execute(true, null);
        var textCold = Execute(true, "alice");
        var nullHot = Execute(true, null);
        var textHot = Execute(true, "bob");
        var disabled = Execute(false, "unused");
        Assert.Equal("Select `r`.`Id` \r\nFrom `TextCompositeRow` As `r` \r\nWhere (`r`.`Name` Is Null Or `r`.`Alias` Is Null)", nullCold.CommandText);
        Assert.Equal("Select `r`.`Id` \r\nFrom `TextCompositeRow` As `r` \r\nWhere (`r`.`Name`=@_p_0 Or `r`.`Alias`=@_p_1)", textCold.CommandText);
        Assert.Equal("Select `r`.`Id` \r\nFrom `TextCompositeRow` As `r`", disabled.CommandText);
        Assert.Same(nullCold.CommandText, nullHot.CommandText);
        Assert.Same(textCold.CommandText, textHot.CommandText);
        Assert.Empty(Assert.IsType<SqlParam[]>(nullHot.Parameters));
        Assert.Equal(new object[] { "bob", "bob" }, Assert.IsType<SqlParam[]>(textHot.Parameters).Select(p => p.Value));

        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE TextCompositeRow (Id INTEGER, Name TEXT, Alias TEXT); INSERT INTO TextCompositeRow VALUES (1, NULL, 'a'), (2, 'alice', 'b'), (3, 'c', 'bob');";
        command.ExecuteNonQuery();
        foreach (var (plan, expected) in new[] { (nullHot, 1L), (textCold, 2L), (textHot, 3L) })
        {
            command.CommandText = plan.CommandText;
            command.Parameters.Clear();
            foreach (var parameter in Assert.IsType<SqlParam[]>(plan.Parameters))
                command.Parameters.AddWithValue(parameter.Name, parameter.Value);
            Assert.Equal(expected, command.ExecuteScalar());
        }
    }

    /// <summary>复合显式值条件应复用模板，但每个参数位置使用本次请求的值。</summary>
    [Fact]
    public void CompositeTemplate_WhenValueIsRepeated_ShouldBindEveryOccurrence()
    {
        const string source = """
            using System.Collections.Generic;
            using Bing.Data.Sql;
            public sealed class CompositeRow { public int Id { get; set; } public int ParentId { get; set; } }
            public static class CompositeConsumer {
                public static List<CompositeRow> Load(ISqlQueryPlanExecutor executor, ISqlBuilder builder, bool enabled, int value) =>
                    SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<CompositeRow>("r")
                        .WhereIf<CompositeRow, int>(enabled, value, (row, v) => row.Id >= v && (row.ParentId == v || row.Id == v), "r")
                        .Select<CompositeRow>(row => row.Id, "r").ToList<CompositeRow>();
            }
            """;
        var options = new TestAnalyzerConfigOptionsProvider(new Dictionary<string, string>
            { ["build_property.BingSqlAotStrict"] = "true" });
        var result = RunGenerator(source, analyzerConfigOptionsProvider: options);
        AssertNoCompilationErrors(result);
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Id is "BINGSQLG001" or "BINGSQLG002");
        Assert.Equal(2, CountOccurrences(result.GeneratedSource, "SqlGeneratedQueryTemplate.Apply(source, Template_"));
        var consumer = LoadGeneratedAssembly(result).GetType("CompositeConsumer")!;
        var services = SqlBuilderServices.CreateDefault();
        SqlQueryPlan Execute(bool enabled, int value)
        {
            var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CapturingPlanExecutor>();
            consumer.GetMethod("Load")!.Invoke(null, new object[] { executor, new SqliteBuilder(services), enabled, value });
            return Assert.IsType<SqlQueryPlan>(((CapturingPlanExecutor)executor).Plan);
        }

        var first = Execute(true, 3);
        var second = Execute(true, 11);
        Assert.Equal("Select `r`.`Id` \r\nFrom `CompositeRow` As `r` \r\nWhere `r`.`Id`>=@_p_0 And (`r`.`ParentId`=@_p_1 Or `r`.`Id`=@_p_2)", first.CommandText);
        Assert.Same(first.CommandText, second.CommandText);
        Assert.Equal(new object[] { 3, 3, 3 }, Assert.IsType<SqlParam[]>(first.Parameters).Select(p => p.Value));
        Assert.Equal(new object[] { 11, 11, 11 }, Assert.IsType<SqlParam[]>(second.Parameters).Select(p => p.Value));
        Assert.Empty(Assert.IsType<SqlParam[]>(Execute(false, 42).Parameters));
        Parallel.For(0, 32, value =>
        {
            var plan = Execute(true, value);
            Assert.Same(first.CommandText, plan.CommandText);
            Assert.Equal(new object[] { value, value, value }, Assert.IsType<SqlParam[]>(plan.Parameters).Select(p => p.Value));
        });

        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE CompositeRow (Id INTEGER, ParentId INTEGER); INSERT INTO CompositeRow VALUES (1, 3), (3, 0), (4, 3), (11, 11);";
        command.ExecuteNonQuery();
        command.CommandText = first.CommandText;
        foreach (var parameter in Assert.IsType<SqlParam[]>(first.Parameters))
            command.Parameters.AddWithValue(parameter.Name, parameter.Value);
        using var reader = command.ExecuteReader();
        var ids = new List<int>();
        while (reader.Read()) ids.Add(reader.GetInt32(0));
        Assert.Equal(new[] { 3, 4 }, ids);
    }
}
