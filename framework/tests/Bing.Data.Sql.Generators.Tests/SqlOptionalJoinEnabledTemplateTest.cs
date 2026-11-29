#nullable enable
using System.Collections;
using System.Data.Common;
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
    /// <summary>开启和关闭的单连接分别缓存，并保留别名、绑定时序及 SQLite 实际结果。</summary>
    [Theory]
    [InlineData("JoinIf", false)]
    [InlineData("JoinIf", true)]
    [InlineData("LeftJoinIf", false)]
    [InlineData("LeftJoinIf", true)]
    public void OptionalJoin_EnabledTemplate_ReusesCurrentShapeAndExecutesSqlite(string join, bool projection)
    {
        var select = projection ? ".Select<JoinOwner>(o => o.Id, SelectAlias(builder))" : "";
        var source = $$"""
            using System;
            using System.Collections.Generic;
            using Bing.Data.Sql;
            using Bing.Data.Sql.Builders.Core;
            public sealed class JoinOwner { public int Id { get; set; } }
            public sealed class JoinItem { public int OwnerId { get; set; } }
            public static class EnabledJoinConsumer {
                private static string SelectAlias(ISqlBuilder builder) =>
                    ((SqlBuilderBase)builder).ParameterManager.Count == 1 ? "o" : "missing";
                public static List<JoinOwner> Load(ISqlQueryPlanExecutor executor, ISqlBuilder builder,
                    bool enabled, int value, string left, string right, Func<int, int> next) =>
                    SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<JoinOwner>("o")
                        .{{join}}<JoinOwner, JoinItem>(enabled, (o, i) => o.Id == i.OwnerId,
                            new SqlJoinOptions { LeftAlias = left, RightAlias = right })
                        .Where<JoinOwner, int>(o => o.Id, next(value), alias: "o")
                        {{select}}.ToList<JoinOwner>();
            }
            """;
        var options = new TestAnalyzerConfigOptionsProvider(new Dictionary<string, string>
            { ["build_property.BingSqlAotStrict"] = "true" });
        var result = RunGenerator(source, analyzerConfigOptionsProvider: options);
        AssertNoCompilationErrors(result);
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Id is "BINGSQLG001" or "BINGSQLG002");
        Assert.Contains("SqlGeneratedQueryTemplate.Apply(source, Template_", result.GeneratedSource, StringComparison.Ordinal);
        var method = LoadGeneratedAssembly(result).GetType("EnabledJoinConsumer")!.GetMethod("Load")!;
        var services = SqlBuilderServices.CreateDefault();
        var calls = 0;
        SqlQueryPlan Run(bool enabled, int value, string left = "o", string right = "i",
            SqlBuilderServices? currentServices = null, Action? later = null)
        {
            var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CapturingPlanExecutor>();
            Func<int, int> next = input => { calls++; later?.Invoke(); return input; };
            method.Invoke(null, new object[] { executor, new SqliteBuilder(currentServices ?? services),
                enabled, value, left, right, next });
            return Assert.IsType<SqlQueryPlan>(((CapturingPlanExecutor)executor).Plan);
        }

        var cold = Run(true, 3);
        var hot = Run(true, 2);
        var off = Run(false, 2, "missing");
        var offAgain = Run(false, 3, "missing");
        var again = Run(true, 3);
        var selectSql = projection ? "Select `o`.`Id`" : "Select *";
        var joinSql = join == "JoinIf" ? "Join" : "Left Join";
        string Sql(string? alias) => $"{selectSql} \r\nFrom `JoinOwner` As `o`" +
            (alias == null ? "" : $" \r\n{joinSql} `JoinItem` As `{alias}` On `o`.`Id`=`{alias}`.`OwnerId`") +
            " \r\nWhere `o`.`Id`=@_p_0";
        Assert.Equal(Sql("i"), cold.CommandText);
        Assert.Same(cold.CommandText, hot.CommandText);
        Assert.Same(cold.CommandText, again.CommandText);
        Assert.Equal(Sql(null), off.CommandText);
        Assert.Same(off.CommandText, offAgain.CommandText);
        Assert.NotSame(cold.CommandText, off.CommandText);
        Assert.Equal(3, Assert.Single(Assert.IsType<SqlParam[]>(cold.Parameters)).Value);
        Assert.Equal(2, Assert.Single(Assert.IsType<SqlParam[]>(hot.Parameters)).Value);
        var other = Run(true, 3, right: "j");
        Assert.Equal(Sql("j"), other.CommandText);
        Assert.Same(other.CommandText, Run(true, 2, right: "j").CommandText);
        var beforeFailure = calls;
        var error = Assert.Throws<TargetInvocationException>(() => Run(true, 3, left: "missing"));
        Assert.NotNull(error.InnerException);
        Assert.Equal(beforeFailure, calls);

        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE JoinOwner (Id INTEGER); CREATE TABLE JoinItem (OwnerId INTEGER); " +
            "INSERT INTO JoinOwner VALUES (2), (3); INSERT INTO JoinItem VALUES (3);";
        command.ExecuteNonQuery();
        long[] Rows(SqlQueryPlan plan)
        {
            command.CommandText = plan.CommandText;
            command.Parameters.Clear();
            foreach (var parameter in Assert.IsType<SqlParam[]>(plan.Parameters))
                command.Parameters.AddWithValue(parameter.Name, parameter.Value);
            using var reader = command.ExecuteReader();
            var rows = new List<long>();
            while (reader.Read()) rows.Add(reader.GetInt64(0));
            return rows.ToArray();
        }
        Assert.Equal(new long[] { 3 }, Rows(cold));
        Assert.Equal(new long[] { 2 }, Rows(off));
        Assert.Equal(join == "JoinIf" ? Array.Empty<long>() : new long[] { 2 }, Rows(hot));

        (string Sql, int[] Ids) GeneratedRows(bool enabled, int value)
        {
            var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, SqliteReadingPlanExecutor>();
            var reader = (SqliteReadingPlanExecutor)executor;
            reader.Connection = connection;
            var rows = (IEnumerable)method.Invoke(null, new object[] { executor, new SqliteBuilder(services),
                enabled, value, "o", "i", (Func<int, int>)(input => input) })!;
            var ids = rows.Cast<object>().Select(row => (int)row.GetType().GetProperty("Id")!.GetValue(row)!).ToArray();
            return (Assert.IsType<SqlQueryPlan>(reader.Plan).CommandText, ids);
        }
        var generatedCold = GeneratedRows(true, 3);
        var generatedHot = GeneratedRows(true, 2);
        Assert.Same(cold.CommandText, generatedCold.Sql);
        Assert.Same(generatedCold.Sql, generatedHot.Sql);
        Assert.Equal(new[] { 3 }, generatedCold.Ids);
        Assert.Equal(join == "JoinIf" ? Array.Empty<int>() : new[] { 2 }, generatedHot.Ids);
        Assert.Equal(new[] { 2 }, GeneratedRows(false, 2).Ids);

        var resolver = new OptionalJoinMappingResolver(services.EntityMappingResolver);
        var mapped = new SqlBuilderServices(entityMappingResolver: resolver);
        resolver.Alternate = false;
        var beforeSwitch = Run(true, 3, currentServices: mapped, later: () => resolver.Alternate = true);
        resolver.Alternate = false;
        var beforeSwitchAgain = Run(true, 2, currentServices: mapped, later: () => resolver.Alternate = true);
        Assert.Equal(Sql("i"), beforeSwitch.CommandText);
        Assert.Same(beforeSwitch.CommandText, beforeSwitchAgain.CommandText);
        var afterSwitch = Run(true, 3, currentServices: mapped);
        Assert.Equal(Sql("i").Replace("`JoinItem`", "`AlternateJoinItem`"), afterSwitch.CommandText);
        Assert.NotSame(beforeSwitch.CommandText, afterSwitch.CommandText);
    }

    /// <summary>同实体自连接依靠左右别名隔离形状，生成读取器返回真实 SQLite 行。</summary>
    [Fact]
    public void OptionalJoin_EnabledSelfJoin_SeparatesAliasesAndReadsSqlite()
    {
        const string source = """
            using System.Collections.Generic;
            using Bing.Data.Sql;
            public sealed class Node { public int Id { get; set; } public int? ParentId { get; set; } }
            public static class SelfJoinConsumer {
                public static List<Node> Load(ISqlQueryPlanExecutor executor, ISqlBuilder builder, bool enabled, int id) =>
                    SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<Node>("p")
                        .JoinIf<Node, Node>(enabled, (p, c) => p.Id == c.ParentId,
                            new SqlJoinOptions { LeftAlias = "p", RightAlias = "c" })
                        .Where<Node, int>(p => p.Id, id, alias: "p")
                        .Select<Node>(p => p.Id, "p").ToList<Node>();
            }
            """;
        var generated = RunGenerator(source);
        AssertNoCompilationErrors(generated);
        Assert.Contains("SqlGeneratedQueryTemplate.Apply(source, Template_", generated.GeneratedSource, StringComparison.Ordinal);
        var method = LoadGeneratedAssembly(generated).GetType("SelfJoinConsumer")!.GetMethod("Load")!;
        var services = SqlBuilderServices.CreateDefault();
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using (var setup = connection.CreateCommand())
        {
            setup.CommandText = "CREATE TABLE Node (Id INTEGER, ParentId INTEGER); " +
                "INSERT INTO Node VALUES (1, NULL), (2, 1), (3, 1);";
            setup.ExecuteNonQuery();
        }
        (string Sql, int[] Ids) Run(bool enabled, int id)
        {
            var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, SqliteReadingPlanExecutor>();
            var reader = (SqliteReadingPlanExecutor)executor;
            reader.Connection = connection;
            var rows = (IEnumerable)method.Invoke(null, new object[] { executor, new SqliteBuilder(services), enabled, id })!;
            return (Assert.IsType<SqlQueryPlan>(reader.Plan).CommandText,
                rows.Cast<object>().Select(row => (int)row.GetType().GetProperty("Id")!.GetValue(row)!).ToArray());
        }
        var first = Run(true, 1);
        var hot = Run(true, 2);
        var off = Run(false, 2);
        Assert.Equal("Select `p`.`Id` \r\nFrom `Node` As `p` \r\nJoin `Node` As `c` On `p`.`Id`=`c`.`ParentId` \r\nWhere `p`.`Id`=@_p_0", first.Sql);
        Assert.Equal("Select `p`.`Id` \r\nFrom `Node` As `p` \r\nWhere `p`.`Id`=@_p_0", off.Sql);
        Assert.Same(first.Sql, hot.Sql);
        Assert.NotSame(first.Sql, off.Sql);
        Assert.Equal(new[] { 1, 1 }, first.Ids);
        Assert.Empty(hot.Ids);
        Assert.Equal(new[] { 2 }, off.Ids);
    }

    public class SqliteReadingPlanExecutor : DispatchProxy, ISqlGeneratedPlanExecutor
    {
        internal SqliteConnection Connection { get; set; } = null!;
        internal SqlQueryPlan? Plan { get; private set; }

        protected override object Invoke(MethodInfo? targetMethod, object?[]? args) =>
            throw new NotSupportedException(targetMethod?.Name);

        public List<TResult> ToGeneratedList<TResult>(SqlQueryPlan plan, Func<DbDataReader, TResult> read, int? timeout)
        {
            Plan = plan;
            using var command = Connection.CreateCommand();
            command.CommandText = plan.CommandText;
            foreach (var parameter in (SqlParam[])plan.Parameters)
                command.Parameters.AddWithValue(parameter.Name, parameter.Value ?? DBNull.Value);
            using var reader = command.ExecuteReader();
            var rows = new List<TResult>();
            while (reader.Read()) rows.Add(read(reader));
            return rows;
        }

        public Task<List<TResult>> ToGeneratedListAsync<TResult>(SqlQueryPlan plan,
            Func<DbDataReader, TResult> read, int? timeout, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
