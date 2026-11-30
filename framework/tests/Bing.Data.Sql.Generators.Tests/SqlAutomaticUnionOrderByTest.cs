#nullable enable
using System.Reflection;
using Bing.Data.Sql;
using Bing.Data.Sql.Builders;
using Bing.Data.Sql.Builders.Params;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Bing.Data.Sql.Generators.Tests;

public sealed partial class SqlQueryGeneratorTest
{
    /// <summary>组合结果排序复用共享及独立参数布局，并按当前值执行 SQLite。</summary>
    [Theory]
    [InlineData("Union")]
    [InlineData("UnionAll")]
    public void AutomaticUnion_Ordered_ReusesCurrentLayoutsAndExecutesSqlite(string operation)
    {
        var source = $$"""
            using System.Collections.Generic;
            using Bing.Data.Sql;
            using Bing.Data.Sql.Builders;
            public static class OrderedUnionConsumer {
                public static readonly List<string> Events = new();
                private static int Record(string name, int value) { Events.Add(name); return value; }
                public static List<long> Execute(ISqlQueryPlanExecutor executor, int left, int right) =>
                    SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                        .Select("s.Id").From("items", "s").Where("s.Id", Record("left", left), Bing.Operator.GreaterEqual)
                        .{{operation}}(SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                            .Select("s.Id").From("items", "s").Where("s.Id", Record("right", right), Bing.Operator.GreaterEqual))
                        .OrderBy("Id Desc").ToList<long>();
            }
            """;
        var result = RunGenerator(source);
        AssertNoCompilationErrors(result);
        var consumer = LoadGeneratedAssembly(result).GetType("OrderedUnionConsumer")!;
        var execute = consumer.GetMethod("Execute")!;
        var events = (List<string>)consumer.GetField("Events")!.GetValue(null)!;
        var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CtePlanExecutor>();
        var capture = (CtePlanExecutor)executor;
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE items (Id INTEGER); INSERT INTO items VALUES (1), (2), (3), (4);";
        command.ExecuteNonQuery();
        var sqlByLayout = new Dictionary<bool, string>();
        foreach (var (left, right) in new[] { (2, 2), (4, 4), (2, 3), (4, 1) })
        {
            events.Clear();
            execute.Invoke(null, new object[] { executor, left, right });
            Assert.Equal(new[] { "left", "right" }, events);
            var plan = Assert.IsType<SqlQueryPlan>(capture.Plan);
            var shared = left == right;
            var rightName = shared ? "@_p_0" : "@_p_1";
            var op = operation == "Union" ? "Union" : "Union All";
            var nl = Environment.NewLine;
            Assert.Equal("Select `s`.`Id` " + nl + "From `items` As `s` " + nl +
                "Where `s`.`Id`>=@_p_0 " + nl + op + " " + nl +
                "Select `s`.`Id` " + nl + "From `items` As `s` " + nl +
                "Where `s`.`Id`>=" + rightName + " " + nl + "Order By `Id` Desc", plan.CommandText);
            var parameters = Assert.IsAssignableFrom<IEnumerable<SqlParam>>(plan.Parameters).ToArray();
            Assert.Equal(shared ? new[] { ("@_p_0", left) } : new[] { ("@_p_0", left), ("@_p_1", right) },
                parameters.Select(p => (p.Name, Assert.IsType<int>(p.Value))).ToArray());
            command.CommandText = plan.CommandText;
            command.Parameters.Clear();
            foreach (var parameter in parameters) command.Parameters.AddWithValue(parameter.Name, parameter.Value);
            using var reader = command.ExecuteReader();
            var rows = new List<long>();
            while (reader.Read()) rows.Add(reader.GetInt64(0));
            var leftRows = Enumerable.Range(left, 5 - left).Select(x => (long)x);
            var rightRows = Enumerable.Range(right, 5 - right).Select(x => (long)x);
            var expected = operation == "Union" ? leftRows.Union(rightRows) : leftRows.Concat(rightRows);
            Assert.Equal(expected.OrderByDescending(x => x), rows);
            if (sqlByLayout.TryGetValue(shared, out var previous)) Assert.Same(previous, plan.CommandText);
            else sqlByLayout.Add(shared, plan.CommandText);
        }
        Assert.NotSame(sqlByLayout[true], sqlByLayout[false]);
        Assert.Contains("SqlGeneratedCompositionTemplate.ToList", result.GeneratedSource, StringComparison.Ordinal);
    }
    /// <summary>同一个排序组合查询在重复渲染和计划复用后仍保留完整 SQL 与参数。</summary>
    [Fact]
    public void AutomaticUnion_Ordered_RepeatedRenderingPreservesSqlAndParameters()
    {
        var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CtePlanExecutor>();
        var capture = (CtePlanExecutor)executor;
        var query = SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
            .Select("s.Id").From("items", "s").Where("s.Id", 2, Bing.Operator.GreaterEqual)
            .UnionAll(SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                .Select("s.Id").From("items", "s").Where("s.Id", 3, Bing.Operator.GreaterEqual))
            .OrderBy("Id Desc");
        var nl = Environment.NewLine;
        var expected = "Select `s`.`Id` " + nl + "From `items` As `s` " + nl +
            "Where `s`.`Id`>=@_p_0 " + nl + "Union All " + nl +
            "Select `s`.`Id` " + nl + "From `items` As `s` " + nl +
            "Where `s`.`Id`>=@_p_1 " + nl + "Order By `Id` Desc";
        var template = new SqlGeneratedCompositionTemplate();
        Assert.Equal(expected, query.ToSql());
        SqlGeneratedCompositionTemplate.ToList<long>(query, template, typeof(SqliteBuilder));
        var first = Assert.IsType<SqlQueryPlan>(capture.Plan);
        Assert.Equal(expected, first.CommandText);
        Assert.Equal(expected, query.ToSql());
        SqlGeneratedCompositionTemplate.ToList<long>(query, template, typeof(SqliteBuilder));
        var second = Assert.IsType<SqlQueryPlan>(capture.Plan);
        Assert.Same(first.CommandText, second.CommandText);
        Assert.Equal(expected, query.ToSql());
        foreach (var plan in new[] { first, second })
            Assert.Equal(new[] { ("@_p_0", 2), ("@_p_1", 3) },
                Assert.IsAssignableFrom<IEnumerable<SqlParam>>(plan.Parameters)
                    .Select(p => (p.Name, Assert.IsType<int>(p.Value))).ToArray());
    }

    /// <summary>动态及具名排序、重复排序和 CTE 排序保留原桥接入口。</summary>
    [Fact]
    public void AutomaticUnion_DynamicOrNamedOrderAndOtherShapes_RemainBridge()
    {
        const string source = """
            using System.Collections.Generic;
            using Bing.Data.Sql;
            using Bing.Data.Sql.Builders;
            public static class FallbackOrderedUnionConsumer {
                public static List<long> Dynamic(ISqlQueryPlanExecutor executor, int left, int right, string order) =>
                    SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                        .Select("s.Id").From("items", "s").Where("s.Id", left, Bing.Operator.GreaterEqual)
                        .UnionAll(SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                            .Select("s.Id").From("items", "s").Where("s.Id", right, Bing.Operator.GreaterEqual))
                        .OrderBy(order).ToList<long>();
                public static List<long> Named(ISqlQueryPlanExecutor executor, int left, int right) =>
                    SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                        .Select("s.Id").From("items", "s").Where("s.Id", left, Bing.Operator.GreaterEqual)
                        .Union(SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                            .Select("s.Id").From("items", "s").Where("s.Id", right, Bing.Operator.GreaterEqual))
                        .OrderBy(order: "Id Desc").ToList<long>();
                public static List<long> Twice(ISqlQueryPlanExecutor executor, int left, int right) =>
                    SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                        .Select("s.Id").From("items", "s").Where("s.Id", left, Bing.Operator.GreaterEqual)
                        .Union(SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                            .Select("s.Id").From("items", "s").Where("s.Id", right, Bing.Operator.GreaterEqual))
                        .OrderBy("Id").OrderBy("Id Desc").ToList<long>();
                public static List<long> Cte(ISqlQueryPlanExecutor executor, int left, int right) =>
                    SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                        .Select("s.Id").From("selected", "s").Where("s.Id", left, Bing.Operator.GreaterEqual)
                        .With("selected", SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                            .Select("s.Id").From("items", "s").Where("s.Id", right, Bing.Operator.GreaterEqual))
                        .OrderBy("Id").ToList<long>();
            }
            """;
        var result = RunGenerator(source);
        AssertNoCompilationErrors(result);
        Assert.DoesNotContain("SqlGeneratedCompositionTemplate.ToList", result.GeneratedSource, StringComparison.Ordinal);
        var consumer = LoadGeneratedAssembly(result).GetType("FallbackOrderedUnionConsumer")!;
        var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CtePlanExecutor>();
        var capture = (CtePlanExecutor)executor;
        var nl = Environment.NewLine;
        string? previous = null;
        foreach (var (left, right, order, suffix) in new[] { (2, 3, "Id", "`Id`"), (4, 1, "Id Desc", "`Id` Desc") })
        {
            consumer.GetMethod("Dynamic")!.Invoke(null, new object[] { executor, left, right, order });
            var plan = Assert.IsType<SqlQueryPlan>(capture.Plan);
            Assert.Equal("Select `s`.`Id` " + nl + "From `items` As `s` " + nl +
                "Where `s`.`Id`>=@_p_0 " + nl + "Union All " + nl +
                "Select `s`.`Id` " + nl + "From `items` As `s` " + nl +
                "Where `s`.`Id`>=@_p_1 " + nl + "Order By " + suffix, plan.CommandText);
            Assert.Equal(new[] { ("@_p_0", left), ("@_p_1", right) },
                Assert.IsAssignableFrom<IEnumerable<SqlParam>>(plan.Parameters)
                    .Select(p => (p.Name, Assert.IsType<int>(p.Value))).ToArray());
            if (previous != null) Assert.NotSame(previous, plan.CommandText);
            previous = plan.CommandText;
        }
        consumer.GetMethod("Named")!.Invoke(null, new object[] { executor, 2, 3 });
        var named = Assert.IsType<SqlQueryPlan>(capture.Plan);
        Assert.Equal("Select `s`.`Id` " + nl + "From `items` As `s` " + nl +
            "Where `s`.`Id`>=@_p_0 " + nl + "Union " + nl +
            "Select `s`.`Id` " + nl + "From `items` As `s` " + nl +
            "Where `s`.`Id`>=@_p_1 " + nl + "Order By `Id` Desc", named.CommandText);
    }

    /// <summary>两个参数表达式按原组合顺序求值，异常时不调用执行器。</summary>
    [Theory]
    [InlineData("left")]
    [InlineData("right")]
    public void AutomaticUnion_Ordered_ParameterExceptionsPreserveEvaluationOrder(string failure)
    {
        const string source = """
            using System;
            using System.Collections.Generic;
            using Bing.Data.Sql;
            using Bing.Data.Sql.Builders;
            public static class ThrowingOrderedUnionConsumer {
                public static readonly List<string> Events = new();
                public static string Failure = "";
                private static int Value(string name, int value) {
                    Events.Add(name);
                    if (Failure == name) throw new InvalidOperationException(name);
                    return value;
                }
                public static List<long> Execute(ISqlQueryPlanExecutor executor) =>
                    SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                        .Select("s.Id").From("items", "s").Where("s.Id", Value("left", 2), Bing.Operator.GreaterEqual)
                        .UnionAll(SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                            .Select("s.Id").From("items", "s").Where("s.Id", Value("right", 3), Bing.Operator.GreaterEqual))
                        .OrderBy("Id Desc").ToList<long>();
            }
            """;
        var result = RunGenerator(source);
        AssertNoCompilationErrors(result);
        Assert.Contains("SqlGeneratedCompositionTemplate.ToList", result.GeneratedSource, StringComparison.Ordinal);
        var consumer = LoadGeneratedAssembly(result).GetType("ThrowingOrderedUnionConsumer")!;
        consumer.GetField("Failure")!.SetValue(null, failure);
        var events = (List<string>)consumer.GetField("Events")!.GetValue(null)!;
        var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CtePlanExecutor>();
        var exception = Assert.Throws<TargetInvocationException>(() => consumer.GetMethod("Execute")!.Invoke(null, new object[] { executor }));
        Assert.Equal(failure, Assert.IsType<InvalidOperationException>(exception.InnerException).Message);
        Assert.Equal(failure == "left" ? new[] { "left" } : new[] { "left", "right" }, events);
        Assert.Null(((CtePlanExecutor)executor).Plan);
    }

    /// <summary>无显式别名的固定来源也可按组合结果升序复用。</summary>
    [Theory]
    [InlineData("Union")]
    [InlineData("UnionAll")]
    public void AutomaticUnion_Ordered_UnaliasedFrom_ReusesCurrentValues(string operation)
    {
        var source = $$"""
            using System.Collections.Generic;
            using Bing.Data.Sql;
            using Bing.Data.Sql.Builders;
            public static class UnaliasedOrderedUnionConsumer {
                public static List<long> Execute(ISqlQueryPlanExecutor executor, int left, int right) =>
                    SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                        .Select("Id").From("items").Where("Id", left, Bing.Operator.GreaterEqual)
                        .{{operation}}(SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                            .Select("Id").From("items").Where("Id", right, Bing.Operator.GreaterEqual))
                        .OrderBy("Id").ToList<long>();
            }
            """;
        var result = RunGenerator(source);
        AssertNoCompilationErrors(result);
        Assert.Contains("SqlGeneratedCompositionTemplate.ToList", result.GeneratedSource, StringComparison.Ordinal);
        var execute = LoadGeneratedAssembly(result).GetType("UnaliasedOrderedUnionConsumer")!.GetMethod("Execute")!;
        var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CtePlanExecutor>();
        var capture = (CtePlanExecutor)executor;
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE items (Id INTEGER); INSERT INTO items VALUES (1), (2), (3), (4);";
        command.ExecuteNonQuery();
        string? previous = null;
        foreach (var (left, right) in new[] { (1, 2), (2, 3) })
        {
            execute.Invoke(null, new object[] { executor, left, right });
            var plan = Assert.IsType<SqlQueryPlan>(capture.Plan);
            var nl = Environment.NewLine;
            Assert.Equal("Select `Id` " + nl + "From `items` " + nl + "Where `Id`>=@_p_0 " + nl +
                (operation == "Union" ? "Union" : "Union All") + " " + nl +
                "Select `Id` " + nl + "From `items` " + nl + "Where `Id`>=@_p_1 " + nl +
                "Order By `Id`", plan.CommandText);
            var parameters = Assert.IsAssignableFrom<IEnumerable<SqlParam>>(plan.Parameters).ToArray();
            Assert.Equal(new[] { ("@_p_0", left), ("@_p_1", right) },
                parameters.Select(p => (p.Name, Assert.IsType<int>(p.Value))).ToArray());
            command.CommandText = plan.CommandText;
            command.Parameters.Clear();
            foreach (var parameter in parameters) command.Parameters.AddWithValue(parameter.Name, parameter.Value);
            using var reader = command.ExecuteReader();
            var rows = new List<long>();
            while (reader.Read()) rows.Add(reader.GetInt64(0));
            var leftRows = Enumerable.Range(left, 5 - left).Select(value => (long)value);
            var rightRows = Enumerable.Range(right, 5 - right).Select(value => (long)value);
            var expected = operation == "Union" ? leftRows.Union(rightRows) : leftRows.Concat(rightRows);
            Assert.Equal(expected.OrderBy(value => value), rows);
            if (previous != null) Assert.Same(previous, plan.CommandText);
            previous = plan.CommandText;
        }
    }

}
