#nullable enable
using Bing.Data.Sql;
using Bing.Data.Sql.Builders;
using Bing.Data.Sql.Builders.Params;
using Microsoft.Data.Sqlite;
using System.Reflection;
using Xunit;

namespace Bing.Data.Sql.Generators.Tests;

public sealed partial class SqlQueryGeneratorTest
{
    /// <summary>默认等值条件的 CTE 与 Union 复用布局，且执行顺序和实际结果一致。</summary>
    [Theory]
    [InlineData("With")]
    [InlineData("Union")]
    [InlineData("UnionAll")]
    public void AutomaticComposition_DefaultEquality_ReusesLayoutsAndExecutesSqlite(string composition)
    {
        var rootTable = composition == "With" ? "selected" : "items";
        var branch = "SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())" +
            ".Select(\"s.Id\").From(\"items\", \"s\").Where(\"s.Id\", Record(\"inner\", inner))";
        var combine = composition == "With" ? ".With(\"selected\", " + branch + ")" : "." + composition + "(" + branch + ")";
        var source = $$"""
            using System.Collections.Generic;
            using Bing.Data.Sql;
            using Bing.Data.Sql.Builders;
            public static class DefaultEqualityConsumer {
                public static readonly List<string> Events = new();
                private static int Record(string name, int value) { Events.Add(name); return value; }
                public static List<long> Execute(ISqlQueryPlanExecutor executor, int outer, int inner) =>
                    SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                        .Select("s.Id").From("{{rootTable}}", "s").Where("s.Id", Record("outer", outer))
                        {{combine}}.ToList<long>();
            }
            """;
        var result = RunGenerator(source);
        AssertNoCompilationErrors(result);
        Assert.Contains("SqlGeneratedCompositionTemplate.ToList", result.GeneratedSource, StringComparison.Ordinal);
        var consumer = LoadGeneratedAssembly(result).GetType("DefaultEqualityConsumer")!;
        var execute = consumer.GetMethod("Execute")!;
        var events = (List<string>)consumer.GetField("Events")!.GetValue(null)!;
        var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CtePlanExecutor>();
        var capture = (CtePlanExecutor)executor;
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE items (Id INTEGER); INSERT INTO items VALUES (1), (2), (3);";
        command.ExecuteNonQuery();
        var sqlByLayout = new Dictionary<bool, string>();
        foreach (var (outer, inner) in new[] { (2, 2), (3, 3), (2, 3), (3, 2) })
        {
            events.Clear();
            execute.Invoke(null, new object[] { executor, outer, inner });
            Assert.Equal(new[] { "outer", "inner" }, events);
            var plan = Assert.IsType<SqlQueryPlan>(capture.Plan);
            var shared = outer == inner;
            var innerName = shared ? "@_p_0" : "@_p_1";
            var branchSql = "Select `s`.`Id` \r\nFrom `items` As `s` \r\nWhere `s`.`Id`=" + innerName;
            var expectedSql = composition == "With"
                ? "With Recursive `selected` \r\nAs (" + branchSql + ")\r\nSelect `s`.`Id` \r\nFrom `selected` As `s` \r\nWhere `s`.`Id`=@_p_0"
                : "Select `s`.`Id` \r\nFrom `items` As `s` \r\nWhere `s`.`Id`=@_p_0 \r\n" +
                    (composition == "Union" ? "Union" : "Union All") + " \r\n" + branchSql;
            Assert.Equal(expectedSql, plan.CommandText);
            if (sqlByLayout.TryGetValue(shared, out var previous)) Assert.Same(previous, plan.CommandText);
            else sqlByLayout.Add(shared, plan.CommandText);
            var parameters = Assert.IsAssignableFrom<IEnumerable<SqlParam>>(plan.Parameters).ToArray();
            Assert.Equal(shared ? new object[] { outer } : new object[] { outer, inner }, parameters.Select(p => p.Value));
            command.CommandText = plan.CommandText;
            command.Parameters.Clear();
            foreach (var parameter in parameters) command.Parameters.AddWithValue(parameter.Name, parameter.Value);
            using var reader = command.ExecuteReader();
            var rows = new List<long>();
            while (reader.Read()) rows.Add(reader.GetInt64(0));
            IEnumerable<long> expected = composition == "With" ? (shared ? new long[] { outer } : Array.Empty<long>()) :
                composition == "Union" ? new long[] { outer, inner }.Distinct().OrderBy(x => x) :
                    new long[] { outer, inner }.OrderBy(x => x);
            Assert.Equal(expected, rows.OrderBy(x => x));
        }
    }

    /// <summary>运行时必须精确匹配调用点的 Builder 类型；派生类型和其他 Provider 均回退。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AutomaticCte_RuntimeBuilderTypeMismatch_FallsBack(bool derived)
    {
        var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CtePlanExecutor>();
        var capture = (CtePlanExecutor)executor;
        var template = new SqlGeneratedCompositionTemplate();
        string? first = null;
        foreach (var value in new[] { 2, 3 })
        {
            ISqlBuilder root = derived ? new DerivedCteSqliteBuilder() : new PostgreSqlBuilder();
            var query = SqlQueryRuntimeFactory.CreateQuery(executor, root)
                .Select("s.Id").From("selected", "s").Where("s.Id", value, Bing.Operator.GreaterEqual)
                .With("selected", SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                    .Select("s.Id").From("items", "s").Where("s.Id", value, Bing.Operator.GreaterEqual));
            SqlGeneratedCompositionTemplate.ToList(query, template, typeof(SqliteBuilder));
            var plan = Assert.IsType<SqlQueryPlan>(capture.Plan);
            Assert.Equal(value, Assert.Single(Assert.IsAssignableFrom<IEnumerable<SqlParam>>(plan.Parameters)).Value);
            if (first == null) first = plan.CommandText;
            else Assert.NotSame(first, plan.CommandText);
        }
    }

    private sealed class DerivedCteSqliteBuilder : SqliteBuilder { }

    /// <summary>普通 Fluent 固定 CTE 应生成并真正复用结构，同时绑定每次的独立参数。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AutomaticCte_FreshQueries_ReusesStructureWithCurrentValues(bool equalValues)
    {
        const string source = """
            using Bing.Data.Sql;
            using Bing.Data.Sql.Builders;
            public static class CteConsumer {
                public static System.Collections.Generic.List<long> Execute(ISqlQueryPlanExecutor executor, int inner, int outer) =>
                    SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                        .Select("s.Id").From("selected", "s").Where("s.Id", outer, Bing.Operator.GreaterEqual)
                        .With("selected", SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                            .Select("s.Id").From("items", "s").Where("s.Id", inner, Bing.Operator.GreaterEqual))
                        .ToList<long>();
            }
            """;
        var result = RunGenerator(source);
        AssertNoCompilationErrors(result);
        Assert.Contains("typeof(global::Bing.Data.Sql.Builders.SqliteBuilder)", result.GeneratedSource, StringComparison.Ordinal);
        var assembly = LoadGeneratedAssembly(result);
        var execute = assembly.GetType("CteConsumer")!.GetMethod("Execute")!;
        var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CtePlanExecutor>();
        var capture = (CtePlanExecutor)executor;
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE items (Id INTEGER); INSERT INTO items VALUES (1), (2), (3), (4);";
        command.ExecuteNonQuery();
        string? coldSql = null;
        string? hotSql = null;
        var requests = equalValues
            ? new[] { (2, 2, new long[] { 2, 3, 4 }), (4, 4, new long[] { 4 }) }
            : new[] { (2, 3, new long[] { 3, 4 }), (4, 1, new long[] { 4 }) };
        foreach (var (inner, outer, expected) in requests)
        {
            execute.Invoke(null, new object[] { executor, inner, outer });
            var plan = Assert.IsType<SqlQueryPlan>(capture.Plan);
            if (coldSql == null) coldSql = plan.CommandText;
            else hotSql = plan.CommandText;
            command.CommandText = plan.CommandText;
            var innerName = equalValues ? "@_p_0" : "@_p_1";
            Assert.Equal("With Recursive `selected` \r\nAs (Select `s`.`Id` \r\nFrom `items` As `s` \r\nWhere `s`.`Id`>=" + innerName + ")\r\nSelect `s`.`Id` \r\nFrom `selected` As `s` \r\nWhere `s`.`Id`>=@_p_0", command.CommandText);
            command.Parameters.Clear();
            var parameters = Assert.IsAssignableFrom<IEnumerable<SqlParam>>(plan.Parameters).ToArray();
            var expectedParameters = equalValues ? new[] { ("@_p_0", (object)outer) }
                : new[] { ("@_p_0", (object)outer), ("@_p_1", (object)inner) };
            Assert.Equal(expectedParameters,
                parameters.Select(parameter => (parameter.Name, parameter.Value)).ToArray());
            foreach (var parameter in parameters) command.Parameters.AddWithValue(parameter.Name, parameter.Value);
            using var reader = command.ExecuteReader();
            var actual = new List<long>();
            while (reader.Read()) actual.Add(reader.GetInt64(0));
            Assert.Equal(expected, actual);
            reader.Close();
            var countPlan = SqlBuilderRuntimeBridge.CreateCountPlan(plan);
            command.CommandText = countPlan.CommandText;
            command.Parameters.Clear();
            foreach (var parameter in Assert.IsAssignableFrom<IEnumerable<SqlParam>>(countPlan.Parameters))
                command.Parameters.AddWithValue(parameter.Name, parameter.Value);
            Assert.Equal((long)expected.Length, command.ExecuteScalar());
        }
        Assert.Same(coldSql, hotSql);
        Assert.Contains("SqlGeneratedCompositionTemplate", result.GeneratedSource, StringComparison.Ordinal);
    }

    /// <summary>带显式逻辑键的片段不属于首版静态分支，应保留原有参数隔离。</summary>
    [Fact]
    public void AutomaticCte_ExplicitLogicalKey_FallsBackWithoutMergingEqualValues()
    {
        const string source = """
            using Bing.Data.Sql;
            using Bing.Data.Sql.Builders;
            using Bing.Data.Sql.Builders.Params;
            public static class KeyedCteConsumer {
                public static System.Collections.Generic.List<long> Execute(ISqlQueryPlanExecutor executor, int value) =>
                    SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                        .Select("s.Id").From("selected", "s").Where("s.Id", value, Bing.Operator.GreaterEqual)
                        .With("selected", new SqlQueryFragment("select @_p_0 as Id", new[] { new SqlParam("_p_0", value) })
                            .WithParameterKey("_p_0", new SqlParameterKey("cte", "id")))
                        .ToList<long>();
            }
            """;
        var result = RunGenerator(source);
        AssertNoCompilationErrors(result);
        Assert.DoesNotContain("SqlGeneratedCompositionTemplate", result.GeneratedSource, StringComparison.Ordinal);
        var execute = LoadGeneratedAssembly(result).GetType("KeyedCteConsumer")!.GetMethod("Execute")!;
        var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CtePlanExecutor>();
        execute.Invoke(null, new object[] { executor, 7 });
        var plan = Assert.IsType<SqlQueryPlan>(((CtePlanExecutor)executor).Plan);
        Assert.Equal("With Recursive `selected` \r\nAs (select @_p_1 as Id)\r\nSelect `s`.`Id` \r\nFrom `selected` As `s` \r\nWhere `s`.`Id`>=@_p_0", plan.CommandText);
        var parameters = Assert.IsAssignableFrom<IEnumerable<SqlParam>>(plan.Parameters).ToArray();
        Assert.Equal(new[] { ("@_p_0", (object)7), ("@_p_1", (object)7) },
            parameters.Select(parameter => (parameter.Name, parameter.Value)).ToArray());
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = plan.CommandText;
        foreach (var parameter in parameters) command.Parameters.AddWithValue(parameter.Name, parameter.Value);
        Assert.Equal(7L, command.ExecuteScalar());
    }

    /// <summary>同一调用点的参数布局变化分别缓存，并保持参数表达式的调用顺序。</summary>
    [Fact]
    public void AutomaticCte_ChangingParameterLayout_UsesDistinctShapesAndPreservesOrder()
    {
        const string source = """
            using System.Collections.Generic;
            using Bing.Data.Sql;
            using Bing.Data.Sql.Builders;
            public static class LayoutCteConsumer {
                public static readonly List<string> Events = new();
                static int Record(string name, int value) { Events.Add(name); return value; }
                public static List<long> Execute(ISqlQueryPlanExecutor executor, int inner, int outer) =>
                    SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                        .Select("s.Id").From("selected", "s").Where("s.Id", Record("outer", outer), Bing.Operator.GreaterEqual)
                        .With("selected", SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                            .Select("s.Id").From("items", "s").Where("s.Id", Record("inner", inner), Bing.Operator.GreaterEqual))
                        .ToList<long>();
            }
            """;
        var result = RunGenerator(source);
        AssertNoCompilationErrors(result);
        Assert.Contains("SqlGeneratedCompositionTemplate.ToList", result.GeneratedSource, StringComparison.Ordinal);
        var assembly = LoadGeneratedAssembly(result);
        var consumer = assembly.GetType("LayoutCteConsumer")!;
        var execute = consumer.GetMethod("Execute")!;
        var events = (List<string>)consumer.GetField("Events")!.GetValue(null)!;
        var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CtePlanExecutor>();
        var capture = (CtePlanExecutor)executor;
        var sql = new List<string>();
        foreach (var (inner, outer, count) in new[] { (2, 2, 1), (2, 3, 2), (4, 4, 1), (4, 1, 2) })
        {
            events.Clear();
            execute.Invoke(null, new object[] { executor, inner, outer });
            Assert.Equal(new[] { "outer", "inner" }, events);
            var plan = Assert.IsType<SqlQueryPlan>(capture.Plan);
            var parameters = Assert.IsAssignableFrom<IEnumerable<SqlParam>>(plan.Parameters).ToArray();
            Assert.Equal(count, parameters.Length);
            Assert.Equal(outer, parameters[0].Value);
            if (count == 2) Assert.Equal(inner, parameters[1].Value);
            sql.Add(plan.CommandText);
        }
        Assert.NotSame(sql[0], sql[1]);
        Assert.Same(sql[0], sql[2]);
        Assert.Same(sql[1], sql[3]);
        var calls = assembly.GetType("Bing.Data.Sql.Generated.QueryCalls")!;
        var descriptor = calls.GetFields(BindingFlags.NonPublic | BindingFlags.Static)
            .Single(field => field.FieldType.Name == "SqlGeneratedCompositionTemplate").GetValue(null)!;
        var shapes = (System.Collections.IEnumerable)descriptor.GetType()
            .GetField("_shapes", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(descriptor)!;
        var snapshots = shapes.Cast<object>().Select(entry =>
            (SqlBuilderExecutionSnapshot)entry.GetType().GetProperty("Value")!.GetValue(entry)!).ToArray();
        Assert.Equal(2, snapshots.Length);
        Assert.All(snapshots.SelectMany(snapshot => snapshot.Parameters), parameter =>
        {
            Assert.Null(parameter.Value);
            Assert.Null(parameter.OriginalValue);
        });
    }

    /// <summary>不同请求并发命中时，每个计划只包含自己的参数。</summary>
    [Fact]
    public void AutomaticCte_ConcurrentRequests_KeepTheirOwnValues()
    {
        const string source = """
            using Bing.Data.Sql;
            using Bing.Data.Sql.Builders;
            public static class ParallelCteConsumer {
                public static System.Collections.Generic.List<long> Execute(ISqlQueryPlanExecutor executor, int inner, int outer) =>
                    SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                        .Select("s.Id").From("selected", "s").Where("s.Id", outer, Bing.Operator.GreaterEqual)
                        .With("selected", SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                            .Select("s.Id").From("items", "s").Where("s.Id", inner, Bing.Operator.GreaterEqual))
                        .ToList<long>();
            }
            """;
        var result = RunGenerator(source);
        AssertNoCompilationErrors(result);
        Assert.Contains("SqlGeneratedCompositionTemplate.ToList", result.GeneratedSource, StringComparison.Ordinal);
        var execute = LoadGeneratedAssembly(result).GetType("ParallelCteConsumer")!.GetMethod("Execute")!;
        Parallel.For(0, 32, index =>
        {
            var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CtePlanExecutor>();
            execute.Invoke(null, new object[] { executor, index + 100, index });
            var plan = Assert.IsType<SqlQueryPlan>(((CtePlanExecutor)executor).Plan);
            var parameters = Assert.IsAssignableFrom<IEnumerable<SqlParam>>(plan.Parameters).ToArray();
            Assert.Equal(new object[] { index, index + 100 }, parameters.Select(parameter => parameter.Value));
        });
    }

    /// <summary>自定义分支回退时，With 当场克隆，失败时不会求值后续参数。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AutomaticCte_CustomBuilder_ClonesAtWithBeforeLaterArguments(bool fail)
    {
        const string source = """
            using System;
            using System.Collections.Generic;
            using Bing.Data.Sql;
            using Bing.Data.Sql.Builders;
            public sealed class LoggingBuilder : SqliteBuilder {
                public static readonly List<string> Events = new();
                public static bool Fail;
                public override ISqlBuilder Clone() {
                    Events.Add("clone");
                    if (Fail) throw new InvalidOperationException("clone failed");
                    return base.Clone();
                }
                public static int Value(string name, int value) { Events.Add(name); return value; }
            }
            public static class CloneCteConsumer {
                public static List<long> Execute(ISqlQueryPlanExecutor executor) =>
                    SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                        .Select("s.Id").From("selected", "s")
                        .With("selected", SqlQueryRuntimeFactory.CreateQuery(executor, new LoggingBuilder())
                            .Select("s.Id").From("items", "s").Where("s.Id", LoggingBuilder.Value("inner", 2), Bing.Operator.GreaterEqual))
                        .Where("s.Id", LoggingBuilder.Value("after", 3), Bing.Operator.GreaterEqual)
                        .ToList<long>();
            }
            """;
        var result = RunGenerator(source);
        AssertNoCompilationErrors(result);
        Assert.DoesNotContain("SqlGeneratedCompositionTemplate", result.GeneratedSource, StringComparison.Ordinal);
        var assembly = LoadGeneratedAssembly(result);
        var builder = assembly.GetType("LoggingBuilder")!;
        builder.GetField("Fail")!.SetValue(null, fail);
        var events = (List<string>)builder.GetField("Events")!.GetValue(null)!;
        var execute = assembly.GetType("CloneCteConsumer")!.GetMethod("Execute")!;
        var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CtePlanExecutor>();
        if (fail)
        {
            var exception = Assert.Throws<TargetInvocationException>(() => execute.Invoke(null, new object[] { executor }));
            Assert.Equal("clone failed", Assert.IsType<InvalidOperationException>(exception.InnerException).Message);
            Assert.Equal(new[] { "inner", "clone" }, events);
            return;
        }
        execute.Invoke(null, new object[] { executor });
        Assert.Equal(new[] { "inner", "clone", "after" }, events);
        var plan = Assert.IsType<SqlQueryPlan>(((CtePlanExecutor)executor).Plan);
        Assert.Equal("With Recursive `selected` \r\nAs (Select `s`.`Id` \r\nFrom `items` As `s` \r\nWhere `s`.`Id`>=@_p_1)\r\nSelect `s`.`Id` \r\nFrom `selected` As `s` \r\nWhere `s`.`Id`>=@_p_0", plan.CommandText);
    }

    /// <summary>其他 Provider 和使用命名参数的查询保留原路径。</summary>
    [Fact]
    public void AutomaticCte_UnsupportedProviderAndNamedArguments_FallBack()
    {
        const string source = """
            using Bing.Data.Sql;
            using Bing.Data.Sql.Builders;
            public static class UnsupportedCteConsumer {
                public static System.Collections.Generic.List<long> OtherProvider(ISqlQueryPlanExecutor executor, int value) =>
                    SqlQueryRuntimeFactory.CreateQuery(executor, new PostgreSqlBuilder())
                        .Select("s.Id").From("selected", "s").Where("s.Id", value, Bing.Operator.GreaterEqual)
                        .With("selected", SqlQueryRuntimeFactory.CreateQuery(executor, new PostgreSqlBuilder())
                            .Select("s.Id").From("items", "s").Where("s.Id", value, Bing.Operator.GreaterEqual))
                        .ToList<long>();
                public static System.Collections.Generic.List<long> Named(ISqlQueryPlanExecutor executor, int value) =>
                    SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                        .Select("s.Id").From("selected", "s").Where(column: "s.Id", value: value, @operator: Bing.Operator.GreaterEqual)
                        .With("selected", SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                            .Select("s.Id").From("items", "s").Where("s.Id", value, Bing.Operator.GreaterEqual))
                        .ToList<long>();
            }
            """;
        var result = RunGenerator(source);
        AssertNoCompilationErrors(result);
        Assert.DoesNotContain("SqlGeneratedCompositionTemplate", result.GeneratedSource, StringComparison.Ordinal);
    }

    public class CtePlanExecutor : DispatchProxy
    {
        internal SqlQueryPlan? Plan { get; private set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name != "ToList" || args?[0] is not SqlQueryPlan plan)
                throw new NotSupportedException(targetMethod?.Name);
            Plan = plan;
            return Activator.CreateInstance(targetMethod.ReturnType);
        }
    }
}
