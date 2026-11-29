#nullable enable
using System.Reflection;
using Bing.Data.Sql;
using Bing.Data.Sql.Builders.Params;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Bing.Data.Sql.Generators.Tests;

public sealed partial class SqlQueryGeneratorTest
{
    /// <summary>单参数表名在组合模板冷热调用中保持 SQL、参数和查询结果。</summary>
    [Theory]
    [InlineData("With")]
    [InlineData("Union")]
    [InlineData("UnionAll")]
    public void AutomaticComposition_SingleArgumentFrom_ReusesCurrentValues(string operation)
    {
        var outerTable = operation == "With" ? "selected" : "items";
        var composition = operation == "With" ? "With(\"selected\", " : operation + "(";
        var source = $$"""
            using Bing.Data.Sql;
            using Bing.Data.Sql.Builders;
            public static class SingleFromConsumer {
                public static System.Collections.Generic.List<long> Execute(ISqlQueryPlanExecutor executor, int outer, int inner) =>
                    SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                        .Select("Id").From("{{outerTable}}").Where("Id", outer, Bing.Operator.GreaterEqual)
                        .{{composition}}SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                            .Select("Id").From("items").Where("Id", inner, Bing.Operator.GreaterEqual))
                        .ToList<long>();
            }
            """;
        var generated = RunGenerator(source);
        AssertNoCompilationErrors(generated);
        Assert.Contains("SqlGeneratedCompositionTemplate.ToList", generated.GeneratedSource, StringComparison.Ordinal);
        var execute = LoadGeneratedAssembly(generated).GetType("SingleFromConsumer")!.GetMethod("Execute")!;
        var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CtePlanExecutor>();
        var capture = (CtePlanExecutor)executor;
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE items (Id INTEGER); INSERT INTO items VALUES (1), (2), (3), (4);";
        command.ExecuteNonQuery();
        string? first = null;
        foreach (var (outer, inner) in new[] { (2, 3), (4, 1) })
        {
            execute.Invoke(null, new object[] { executor, outer, inner });
            var plan = Assert.IsType<SqlQueryPlan>(capture.Plan);
            var expectedSql = operation == "With"
                ? "With Recursive `selected` \r\nAs (Select `Id` \r\nFrom `items` \r\nWhere `Id`>=@_p_1)\r\nSelect `Id` \r\nFrom `selected` \r\nWhere `Id`>=@_p_0"
                : "Select `Id` \r\nFrom `items` \r\nWhere `Id`>=@_p_0 \r\n" + (operation == "UnionAll" ? "Union All" : "Union") + " \r\nSelect `Id` \r\nFrom `items` \r\nWhere `Id`>=@_p_1";
            Assert.Equal(expectedSql, plan.CommandText);
            var parameters = Assert.IsAssignableFrom<IEnumerable<SqlParam>>(plan.Parameters).ToArray();
            Assert.Equal(new[] { ("@_p_0", (object)outer), ("@_p_1", (object)inner) }, parameters.Select(p => (p.Name, p.Value)).ToArray());
            if (first == null) first = plan.CommandText;
            else Assert.Same(first, plan.CommandText);
            command.CommandText = plan.CommandText;
            command.Parameters.Clear();
            foreach (var parameter in parameters) command.Parameters.AddWithValue(parameter.Name, parameter.Value);
            using var reader = command.ExecuteReader();
            var actual = new List<long>();
            while (reader.Read()) actual.Add(reader.GetInt64(0));
            var left = Enumerable.Range(outer, 5 - outer).Select(x => (long)x);
            var right = Enumerable.Range(inner, 5 - inner).Select(x => (long)x);
            var expected = operation == "With" ? left.Intersect(right) : operation == "Union" ? left.Union(right) : left.Concat(right);
            Assert.Equal(expected.OrderBy(x => x), actual.OrderBy(x => x));
        }
    }
}
