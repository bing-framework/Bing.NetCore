#nullable enable
using System.Collections;
using System.Reflection;
using Bing.Data.Sql;
using Bing.Data.Sql.Builders;
using Bing.Data.Sql.Builders.Params;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Bing.Data.Sql.Generators.Tests;

public sealed partial class SqlQueryGeneratorTest
{
    /// <summary>Builder 类型不匹配时，泛型路径仍由原执行器读取当前查询。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AutomaticComposition_GenericRuntimeFallback_UsesExecutor(bool dto)
    {
        var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CompositionResultExecutor>();
        var capture = (CompositionResultExecutor)executor;
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE items (Id INTEGER); INSERT INTO items VALUES (1), (2), (3);";
        command.ExecuteNonQuery();
        capture.Connection = connection;
        var template = new SqlGeneratedCompositionTemplate();
        string? first = null;
        foreach (var threshold in new[] { 2, 3 })
        {
            var query = SqlQueryRuntimeFactory.CreateQuery(executor, new DerivedCteSqliteBuilder())
                .Select("s.Id").From("selected", "s").Where("s.Id", threshold, Bing.Operator.GreaterEqual)
                .With("selected", SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                    .Select("s.Id").From("items", "s").Where("s.Id", 1, Bing.Operator.GreaterEqual));
            var rows = dto
                ? SqlGeneratedCompositionTemplate.ToList<CompositionFallbackRow>(query, template, typeof(SqliteBuilder)).Select(row => row.Id).ToArray()
                : SqlGeneratedCompositionTemplate.ToList<int>(query, template, typeof(SqliteBuilder)).ToArray();
            Assert.Equal(dto ? typeof(CompositionFallbackRow) : typeof(int), capture.ResultType);
            Assert.Equal(Enumerable.Range(threshold, 4 - threshold), rows);
            var plan = Assert.IsType<SqlQueryPlan>(capture.Plan);
            if (first == null) first = plan.CommandText;
            else Assert.NotSame(first, plan.CommandText);
        }
    }

    public sealed class CompositionFallbackRow { public int Id { get; set; } }

    /// <summary>组合查询缓存计划而不改变结果类型、执行器或每次请求的参数。</summary>
    [Theory]
    [InlineData("With", false)]
    [InlineData("With", true)]
    [InlineData("Union", false)]
    [InlineData("Union", true)]
    [InlineData("UnionAll", false)]
    [InlineData("UnionAll", true)]
    public void AutomaticComposition_ResultType_ReusesPlanAndPreservesResults(string operation, bool dto)
    {
        var type = dto ? "ResultRow" : "int";
        var from = operation == "With" ? "selected" : "items";
        var composition = operation == "With" ? "With(\"selected\", " : operation + "(";
        var source = $$"""
            using System.Collections.Generic;
            using Bing.Data.Sql;
            using Bing.Data.Sql.Builders;
            public sealed class ResultRow { public int Id { get; set; } }
            public static class ResultConsumer {
                public static List<{{type}}> Execute(ISqlQueryPlanExecutor executor, int outer, int inner) =>
                    SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                        .Select("s.Id").From("{{from}}", "s").Where("s.Id", outer, Bing.Operator.GreaterEqual)
                        .{{composition}}SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                            .Select("s.Id").From("items", "s").Where("s.Id", inner, Bing.Operator.GreaterEqual))
                        .ToList<{{type}}>();
            }
            """;
        var generated = RunGenerator(source);
        AssertNoCompilationErrors(generated);
        Assert.Contains("SqlGeneratedCompositionTemplate.ToList", generated.GeneratedSource, StringComparison.Ordinal);
        var assembly = LoadGeneratedAssembly(generated);
        var resultType = dto ? assembly.GetType("ResultRow")! : typeof(int);
        var execute = assembly.GetType("ResultConsumer")!.GetMethod("Execute")!;
        var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CompositionResultExecutor>();
        var capture = (CompositionResultExecutor)executor;
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE items (Id INTEGER); INSERT INTO items VALUES (1), (2), (3), (4);";
        command.ExecuteNonQuery();
        capture.Connection = connection;
        string? cold = null;
        foreach (var (outer, inner) in new[] { (2, 3), (4, 1) })
        {
            var rows = (IList)execute.Invoke(null, new object[] { executor, outer, inner })!;
            Assert.Equal(resultType, capture.ResultType);
            var plan = Assert.IsType<SqlQueryPlan>(capture.Plan);
            var expectedSql = operation == "With"
                ? "With Recursive `selected` \r\nAs (Select `s`.`Id` \r\nFrom `items` As `s` \r\nWhere `s`.`Id`>=@_p_1)\r\nSelect `s`.`Id` \r\nFrom `selected` As `s` \r\nWhere `s`.`Id`>=@_p_0"
                : "Select `s`.`Id` \r\nFrom `items` As `s` \r\nWhere `s`.`Id`>=@_p_0 \r\n" + (operation == "UnionAll" ? "Union All" : "Union") + " \r\nSelect `s`.`Id` \r\nFrom `items` As `s` \r\nWhere `s`.`Id`>=@_p_1";
            Assert.Equal(expectedSql, plan.CommandText);
            Assert.Equal(new[] { ("@_p_0", (object)outer), ("@_p_1", (object)inner) },
                Assert.IsAssignableFrom<IEnumerable<SqlParam>>(plan.Parameters).Select(p => (p.Name, p.Value)).ToArray());
            var left = Enumerable.Range(outer, 5 - outer);
            var right = Enumerable.Range(inner, 5 - inner);
            var expected = operation == "With" ? left.Intersect(right) : operation == "Union" ? left.Union(right) : left.Concat(right);
            var actual = rows.Cast<object>().Select(row => dto ? (int)resultType.GetProperty("Id")!.GetValue(row)! : (int)row);
            Assert.Equal(expected.OrderBy(x => x), actual.OrderBy(x => x));
            if (cold == null) cold = plan.CommandText;
            else Assert.Same(cold, plan.CommandText);
        }
    }

    /// <summary>生成代码无法引用的结果类型必须保留原调用并能编译。</summary>
    [Theory]
    [InlineData("open")]
    [InlineData("private")]
    [InlineData("file")]
    [InlineData("private-container")]
    public void AutomaticComposition_InaccessibleResultType_CompilesWithoutInterception(string kind)
    {
        var declaration = kind switch
        {
            "private" => "private sealed class Hidden { }",
            "file" => "",
            "private-container" => "private sealed class Container { public sealed class Hidden { } }",
            _ => ""
        };
        var type = kind switch { "open" => "T", "private-container" => "Container.Hidden", _ => "Hidden" };
        var source = $$"""
            using System.Collections.Generic;
            using Bing.Data.Sql;
            using Bing.Data.Sql.Builders;
            {{(kind == "file" ? "file sealed class Hidden { }" : "")}}
            {{(kind == "file" ? "file" : "public")}} static class InaccessibleConsumer {
                {{declaration}}
                private static List<{{type}}> Execute{{(kind == "open" ? "<T>" : "")}}(ISqlQueryPlanExecutor executor, int a, int b) =>
                    SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                        .Select("s.Id").From("items", "s").Where("s.Id", a, Bing.Operator.GreaterEqual)
                        .Union(SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                            .Select("s.Id").From("items", "s").Where("s.Id", b, Bing.Operator.GreaterEqual))
                        .ToList<{{type}}>();
            }
            """;
        var generated = RunGenerator(source);
        AssertNoCompilationErrors(generated);
        Assert.DoesNotContain("SqlGeneratedCompositionTemplate", generated.GeneratedSource, StringComparison.Ordinal);
    }

    /// <summary>结果类型扩展不能放宽方言、参数类型和独占分支限制。</summary>
    [Theory]
    [InlineData("provider")]
    [InlineData("parameter")]
    [InlineData("branch")]
    public void AutomaticComposition_ResultType_DoesNotExpandQueryBoundary(string kind)
    {
        var builder = kind == "provider" ? "PostgreSqlBuilder" : "SqliteBuilder";
        var parameter = kind == "parameter" ? "long" : "int";
        var branch = kind == "branch" ? "branch" : $$"""SqlQueryRuntimeFactory.CreateQuery(executor, new {{builder}}()).Select("s.Id").From("items", "s").Where("s.Id", b, Bing.Operator.GreaterEqual)""";
        var source = $$"""
            using System.Collections.Generic;
            using Bing.Data.Sql;
            using Bing.Data.Sql.Builders;
            public static class BoundaryConsumer {
                public static List<int> Execute(ISqlQueryPlanExecutor executor, {{parameter}} a, {{parameter}} b, SqlFluentQuery branch) =>
                    SqlQueryRuntimeFactory.CreateQuery(executor, new {{builder}}())
                        .Select("s.Id").From("items", "s").Where("s.Id", a, Bing.Operator.GreaterEqual)
                        .Union({{branch}}).ToList<int>();
            }
            """;
        var generated = RunGenerator(source);
        AssertNoCompilationErrors(generated);
        Assert.DoesNotContain("SqlGeneratedCompositionTemplate", generated.GeneratedSource, StringComparison.Ordinal);
    }

    public class CompositionResultExecutor : DispatchProxy
    {
        internal SqliteConnection Connection { get; set; } = null!;
        internal SqlQueryPlan? Plan { get; private set; }
        internal Type? ResultType { get; private set; }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.Name != "ToList" || args?[0] is not SqlQueryPlan plan) throw new NotSupportedException(method?.Name);
            Plan = plan;
            ResultType = method.GetGenericArguments()[0];
            var rows = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(ResultType))!;
            using var command = Connection.CreateCommand();
            command.CommandText = plan.CommandText;
            foreach (var parameter in Assert.IsAssignableFrom<IEnumerable<SqlParam>>(plan.Parameters))
                command.Parameters.AddWithValue(parameter.Name, parameter.Value);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var value = reader.GetInt32(0);
                if (ResultType == typeof(int)) rows.Add(value);
                else
                {
                    var row = Activator.CreateInstance(ResultType)!;
                    ResultType.GetProperty("Id")!.SetValue(row, value);
                    rows.Add(row);
                }
            }
            return rows;
        }
    }
}
