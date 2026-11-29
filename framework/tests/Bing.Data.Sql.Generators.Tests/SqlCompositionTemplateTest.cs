using Bing.Data.Sql;
using Bing.Data.Sql.Builders;
using Microsoft.Data.Sqlite;
using System.Reflection;
using Xunit;

namespace Bing.Data.Sql.Generators.Tests;

public sealed partial class SqlQueryGeneratorTest
{
    /// <summary>返回给调用方的查询仍可修改，CTE 保留运行时组合及当前参数。</summary>
    [Fact]
    public void AutomaticComposition_EscapingCte_ShouldFallbackWithCurrentValues()
    {
        const string source = """
            using Bing.Data.Sql;
            using Bing.Data.Sql.Builders;
            public static class CteConsumer {
                public static SqlFluentQuery Create(ISqlQueryPlanExecutor executor, int inner, int outer) =>
                    SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                        .Select("s.Id").From("selected", "s").Where("s.Id", outer, Bing.Operator.GreaterEqual)
                        .With("selected", SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                            .Select("s.Id").From("items", "s").Where("s.Id", inner, Bing.Operator.GreaterEqual));
            }
            """;
        var result = RunGenerator(source);
        AssertNoCompilationErrors(result);
        Assert.DoesNotContain("SqlGeneratedCompositionTemplate", result.GeneratedSource, StringComparison.Ordinal);
        var create = LoadGeneratedAssembly(result).GetType("CteConsumer")!.GetMethod("Create")!;
        var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CapturingPlanExecutor>();
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE items (Id INTEGER); INSERT INTO items VALUES (1), (2), (3), (4);";
        command.ExecuteNonQuery();
        foreach (var (inner, outer, expected) in new[] { (2, 3, new long[] { 3, 4 }), (4, 1, new long[] { 4 }) })
        {
            var query = (SqlFluentQuery)create.Invoke(null, new object[] { executor, inner, outer })!;
            command.CommandText = query.ToSql();
            Assert.Equal("With Recursive `selected` \r\nAs (Select `s`.`Id` \r\nFrom `items` As `s` \r\nWhere `s`.`Id`>=@_p_1)\r\nSelect `s`.`Id` \r\nFrom `selected` As `s` \r\nWhere `s`.`Id`>=@_p_0", command.CommandText);
            command.Parameters.Clear();
            var core = typeof(SqlFluentQuery).GetField("_query", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(query)!;
            var getBuilder = core.GetType().GetMethod("GetBuilder", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)!;
            var builder = (ISqlBuilder)getBuilder.Invoke(core, null)!;
            Assert.Equal(new[] { ("@_p_0", (object)outer), ("@_p_1", (object)inner) },
                builder.GetParams().Select(parameter => (parameter.Key, parameter.Value)).ToArray());
            foreach (var parameter in builder.GetParams()) command.Parameters.AddWithValue(parameter.Key, parameter.Value);
            using var reader = command.ExecuteReader();
            var actual = new List<long>();
            while (reader.Read()) actual.Add(reader.GetInt64(0));
            Assert.Equal(expected, actual);
        }
    }
}
