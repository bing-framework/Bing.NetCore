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
    /// <summary>固定双分支应按参数布局复用真实结构，并保持 Union 的去重语义。</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void AutomaticUnion_FreshQueries_ReusesStructureAndCurrentParameters(bool all, bool equal)
    {
        var operation = all ? "UnionAll" : "Union";
        var source = $$"""
            using Bing.Data.Sql;
            using Bing.Data.Sql.Builders;
            public static class UnionConsumer {
                public static System.Collections.Generic.List<long> Execute(ISqlQueryPlanExecutor executor, int left, int right) =>
                    SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                        .Select("s.Id").From("items", "s").Where("s.Id", left, Bing.Operator.GreaterEqual)
                        .{{operation}}(SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                            .Select("s.Id").From("items", "s").Where("s.Id", right, Bing.Operator.GreaterEqual)
                            .OrderBy("s.Id"))
                        .ToList<long>();
            }
            """;
        var result = RunGenerator(source);
        AssertNoCompilationErrors(result);
        var assembly = LoadGeneratedAssembly(result);
        var execute = assembly.GetType("UnionConsumer")!.GetMethod("Execute")!;
        var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CtePlanExecutor>();
        var capture = (CtePlanExecutor)executor;
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE items (Id INTEGER); INSERT INTO items VALUES (1), (2), (3), (4);";
        command.ExecuteNonQuery();
        string? cold = null;
        var requests = equal ? new[] { (2, 2), (4, 4) } : new[] { (2, 3), (4, 1) };
        foreach (var (left, right) in requests)
        {
            execute.Invoke(null, new object[] { executor, left, right });
            var plan = Assert.IsType<SqlQueryPlan>(capture.Plan);
            var rightName = equal ? "@_p_0" : "@_p_1";
            var sqlOperation = all ? "Union All" : "Union";
            Assert.Equal("Select `s`.`Id` \r\nFrom `items` As `s` \r\nWhere `s`.`Id`>=@_p_0 \r\n" + sqlOperation +
                " \r\nSelect `s`.`Id` \r\nFrom `items` As `s` \r\nWhere `s`.`Id`>=" + rightName, plan.CommandText);
            var parameters = Assert.IsAssignableFrom<IEnumerable<SqlParam>>(plan.Parameters).ToArray();
            Assert.Equal(equal ? new[] { ("@_p_0", (object)left) } : new[] { ("@_p_0", (object)left), ("@_p_1", (object)right) },
                parameters.Select(parameter => (parameter.Name, parameter.Value)).ToArray());
            command.CommandText = plan.CommandText;
            command.Parameters.Clear();
            foreach (var parameter in parameters) command.Parameters.AddWithValue(parameter.Name, parameter.Value);
            using var reader = command.ExecuteReader();
            var rows = new List<long>();
            while (reader.Read()) rows.Add(reader.GetInt64(0));
            var leftRows = Enumerable.Range(left, 5 - left).Select(value => (long)value);
            var rightRows = Enumerable.Range(right, 5 - right).Select(value => (long)value);
            var expected = all ? leftRows.Concat(rightRows).OrderBy(value => value) : leftRows.Union(rightRows).OrderBy(value => value);
            Assert.Equal(expected, rows.OrderBy(value => value));
            if (cold == null) cold = plan.CommandText;
            else Assert.Same(cold, plan.CommandText);
        }
        Assert.Contains("SqlGeneratedCompositionTemplate.ToList", result.GeneratedSource, StringComparison.Ordinal);
    }

    /// <summary>同一调用点切换参数布局时分别缓存结构，之后回到原布局应命中。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AutomaticUnion_ChangingParameterLayout_UsesDistinctShapes(bool all)
    {
        var operation = all ? "UnionAll" : "Union";
        var source = $$"""
            using Bing.Data.Sql;
            using Bing.Data.Sql.Builders;
            public static class LayoutUnionConsumer {
                public static System.Collections.Generic.List<long> Execute(ISqlQueryPlanExecutor executor, int left, int right) =>
                    SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                        .Select("s.Id").From("items", "s").Where("s.Id", left, Bing.Operator.GreaterEqual)
                        .{{operation}}(SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                            .Select("s.Id").From("items", "s").Where("s.Id", right, Bing.Operator.GreaterEqual))
                        .ToList<long>();
            }
            """;
        var result = RunGenerator(source);
        AssertNoCompilationErrors(result);
        Assert.Contains("SqlGeneratedCompositionTemplate.ToList", result.GeneratedSource, StringComparison.Ordinal);
        var assembly = LoadGeneratedAssembly(result);
        var execute = assembly.GetType("LayoutUnionConsumer")!.GetMethod("Execute")!;
        var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CtePlanExecutor>();
        var capture = (CtePlanExecutor)executor;
        var sql = new List<string>();
        foreach (var (left, right, count) in new[] { (2, 2, 1), (2, 3, 2), (4, 4, 1), (4, 1, 2) })
        {
            execute.Invoke(null, new object[] { executor, left, right });
            var plan = Assert.IsType<SqlQueryPlan>(capture.Plan);
            var parameters = Assert.IsAssignableFrom<IEnumerable<SqlParam>>(plan.Parameters).ToArray();
            Assert.Equal(count, parameters.Length);
            Assert.Equal(left, parameters[0].Value);
            if (count == 2) Assert.Equal(right, parameters[1].Value);
            sql.Add(plan.CommandText);
        }
        Assert.NotSame(sql[0], sql[1]);
        Assert.Same(sql[0], sql[2]);
        Assert.Same(sql[1], sql[3]);
    }

    /// <summary>其他方言和外部持有的分支保留原路径，注册后修改不影响副本。</summary>
    [Fact]
    public void AutomaticUnion_UnknownBranchAndOtherProvider_FallBackAndClone()
    {
        const string source = """
            using Bing.Data.Sql;
            using Bing.Data.Sql.Builders;
            public static class FallbackUnionConsumer {
                public static System.Collections.Generic.List<long> External(ISqlQueryPlanExecutor executor, SqlFluentQuery branch) =>
                    SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder()).Select("s.Id").From("items", "s")
                        .Union(branch).ToList<long>();
                public static System.Collections.Generic.List<long> Other(ISqlQueryPlanExecutor executor) =>
                    SqlQueryRuntimeFactory.CreateQuery(executor, new PostgreSqlBuilder()).Select("s.Id").From("items", "s")
                        .Union(SqlQueryRuntimeFactory.CreateQuery(executor, new PostgreSqlBuilder()).Select("s.Id").From("items", "s"))
                        .ToList<long>();
                public static string Clone(ISqlQueryPlanExecutor executor) {
                    var branch = SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder()).Select("s.Id").From("items", "s")
                        .Where("s.Id", 2).OrderBy("s.Id");
                    var root = SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder()).Select("s.Id").From("items", "s");
                    root.Union(branch);
                    branch.Where("s.Id", 99);
                    return root.ToSql();
                }
            }
            """;
        var result = RunGenerator(source);
        AssertNoCompilationErrors(result);
        Assert.DoesNotContain("SqlGeneratedCompositionTemplate", result.GeneratedSource, StringComparison.Ordinal);
        var consumer = LoadGeneratedAssembly(result).GetType("FallbackUnionConsumer")!;
        var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CtePlanExecutor>();
        Assert.Equal("Select `s`.`Id` \r\nFrom `items` As `s` \r\nUnion \r\nSelect `s`.`Id` \r\nFrom `items` As `s` \r\nWhere `s`.`Id`=@_p_0",
            consumer.GetMethod("Clone")!.Invoke(null, new object[] { executor }));
    }

    /// <summary>未知分支按原顺序求值并克隆，失败时不执行后续参数。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AutomaticUnion_CustomBranch_PreservesCloneAndEvaluationOrder(bool fail)
    {
        const string source = """
            using System;
            using System.Collections.Generic;
            using Bing.Data.Sql;
            using Bing.Data.Sql.Builders;
            public sealed class UnionLoggingBuilder : SqliteBuilder {
                public static readonly List<string> Events = new();
                public static bool Fail;
                public override ISqlBuilder Clone() {
                    Events.Add("clone");
                    if (Fail) throw new InvalidOperationException("clone failed");
                    return base.Clone();
                }
                public static int Value(string name, int value) { Events.Add(name); return value; }
            }
            public static class OrderedUnionConsumer {
                public static List<long> Execute(ISqlQueryPlanExecutor executor) =>
                    SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                        .Select("s.Id").From("items", "s").Where("s.Id", UnionLoggingBuilder.Value("left", 1))
                        .Union(SqlQueryRuntimeFactory.CreateQuery(executor, new UnionLoggingBuilder())
                            .Select("s.Id").From("items", "s").Where("s.Id", UnionLoggingBuilder.Value("right", 2)))
                        .Where("s.Id", UnionLoggingBuilder.Value("after", 3)).ToList<long>();
            }
            """;
        var result = RunGenerator(source);
        AssertNoCompilationErrors(result);
        Assert.DoesNotContain("SqlGeneratedCompositionTemplate", result.GeneratedSource, StringComparison.Ordinal);
        var assembly = LoadGeneratedAssembly(result);
        var builder = assembly.GetType("UnionLoggingBuilder")!;
        builder.GetField("Fail")!.SetValue(null, fail);
        var events = (List<string>)builder.GetField("Events")!.GetValue(null)!;
        var execute = assembly.GetType("OrderedUnionConsumer")!.GetMethod("Execute")!;
        var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CtePlanExecutor>();
        if (fail)
        {
            var exception = Assert.Throws<TargetInvocationException>(() => execute.Invoke(null, new object[] { executor }));
            Assert.Equal("clone failed", Assert.IsType<InvalidOperationException>(exception.InnerException).Message);
            Assert.Equal(new[] { "left", "right", "clone" }, events);
            return;
        }
        execute.Invoke(null, new object[] { executor });
        Assert.Equal(new[] { "left", "right", "clone", "after" }, events);
    }

    /// <summary>多个未知分支中后一个克隆失败时，不得提前提交前一个分支。</summary>
    [Fact]
    public void AutomaticUnion_FailingLaterClone_DoesNotPartiallyCommit()
    {
        var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CtePlanExecutor>();
        var root = SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder()).Select("s.Id").From("items", "s");
        var first = new SqliteBuilder();
        first.Select("s.Id").From("items", "s");
        var second = new ThrowingUnionBuilder();
        second.Select("s.Id").From("items", "s");
        var before = root.ToSql();
        var exception = Assert.Throws<InvalidOperationException>(() => root.Union(new ISqlBuilder[] { first, second }));
        Assert.Equal("clone failed", exception.Message);
        Assert.Equal("Select `s`.`Id` \r\nFrom `items` As `s`", before);
        Assert.Equal(before, root.ToSql());
    }

    private sealed class ThrowingUnionBuilder : SqliteBuilder
    {
        public override ISqlBuilder Clone() => throw new InvalidOperationException("clone failed");
    }
}
