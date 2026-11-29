#nullable enable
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
    /// <summary>取反的同值组合保持逻辑分组并在热缓存使用当前值。</summary>
    [Fact]
    public void NegatedCompoundValue_ReusesTemplateWithCurrentParameters()
    {
        const string source = """
            using System.Collections.Generic;
            using Bing.Data.Sql;
            public sealed class NegatedRow { public int Id { get; set; } }
            public static class NegatedConsumer {
                public static List<NegatedRow> Load(ISqlQueryPlanExecutor executor, ISqlBuilder builder, int value) =>
                    SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<NegatedRow>("r")
                        .WhereIf<NegatedRow, int>(true, value, (r, v) => !(r.Id < v || r.Id > v), "r")
                        .Select<NegatedRow>(r => r.Id, "r").ToList<NegatedRow>();
            }
            """;
        var result = RunGenerator(source);
        AssertNoCompilationErrors(result);
        Assert.Contains("SqlGeneratedPredicate.Not(", result.GeneratedSource, StringComparison.Ordinal);
        Assert.Contains("SqlGeneratedQueryTemplate.Apply(source, Template_", result.GeneratedSource, StringComparison.Ordinal);
        var method = LoadGeneratedAssembly(result).GetType("NegatedConsumer")!.GetMethod("Load")!;
        var services = SqlBuilderServices.CreateDefault();
        string? first = null;
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE NegatedRow (Id INTEGER); INSERT INTO NegatedRow VALUES (1), (2), (3);";
        command.ExecuteNonQuery();
        foreach (var value in new[] { 2, 3 })
        {
            var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CapturingPlanExecutor>();
            method.Invoke(null, new object[] { executor, new SqliteBuilder(services), value });
            var plan = Assert.IsType<SqlQueryPlan>(((CapturingPlanExecutor)executor).Plan);
            Assert.Equal("Select `r`.`Id` \r\nFrom `NegatedRow` As `r` \r\nWhere Not ((`r`.`Id`<@_p_0 Or `r`.`Id`>@_p_1))", plan.CommandText);
            Assert.Equal(new object[] { value, value }, Assert.IsType<SqlParam[]>(plan.Parameters).Select(p => p.Value));
            if (first == null) first = plan.CommandText;
            else Assert.Same(first, plan.CommandText);
            command.CommandText = plan.CommandText;
            command.Parameters.Clear();
            foreach (var parameter in Assert.IsType<SqlParam[]>(plan.Parameters)) command.Parameters.AddWithValue(parameter.Name, parameter.Value);
            Assert.Equal((long)value, command.ExecuteScalar());
        }
    }
}
