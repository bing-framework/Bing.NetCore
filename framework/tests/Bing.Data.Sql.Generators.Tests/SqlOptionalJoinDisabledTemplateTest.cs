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
    /// <summary>关闭可选连接后的显式根投影可复用结构，开启时保留连接和实参时序。</summary>
    [Theory]
    [InlineData("JoinIf")]
    [InlineData("LeftJoinIf")]
    public void OptionalJoin_DisabledSuffixWithProjection_ReusesTemplate(string join)
    {
        var source = $$"""
            using System.Collections.Generic;
            using Bing.Data.Sql;
            using Bing.Data.Sql.Builders.Core;
            public sealed class ProjectedOwner { public int Id { get; set; } }
            public sealed class ProjectedItem { public int OwnerId { get; set; } }
            public static class ProjectedConsumer {
                public static int Evaluations;
                private static int Next(int value) { Evaluations++; return value; }
                private static string Alias(ISqlBuilder builder) =>
                    ((SqlBuilderBase)builder).ParameterManager.Count == 1 ? "o" : "missing";
                public static List<ProjectedOwner> Load(ISqlQueryPlanExecutor executor, ISqlBuilder builder, bool enabled, int value, string left) =>
                    SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<ProjectedOwner>("o")
                        .{{join}}<ProjectedOwner, ProjectedItem>(enabled, (o, i) => o.Id == i.OwnerId,
                            new SqlJoinOptions { LeftAlias = left, RightAlias = "i" })
                        .Where<ProjectedOwner, int>(o => o.Id, Next(value), alias: "o")
                        .Select<ProjectedOwner>(o => o.Id, Alias(builder)).ToList<ProjectedOwner>();
            }
            """;
        var result = RunGenerator(source);
        AssertNoCompilationErrors(result);
        Assert.Contains("SqlGeneratedQueryTemplate.Apply(source, Template_", result.GeneratedSource, StringComparison.Ordinal);
        var consumer = LoadGeneratedAssembly(result).GetType("ProjectedConsumer")!;
        var method = consumer.GetMethod("Load")!;
        var evaluations = consumer.GetField("Evaluations")!;
        var services = SqlBuilderServices.CreateDefault();
        SqlQueryPlan Execute(bool enabled, int value, string left = "o")
        {
            var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CapturingPlanExecutor>();
            method.Invoke(null, new object[] { executor, new SqliteBuilder(services), enabled, value, left });
            return Assert.IsType<SqlQueryPlan>(((CapturingPlanExecutor)executor).Plan);
        }
        var cold = Execute(false, 2, "invalid");
        var hot = Execute(false, 3, "invalid");
        Assert.Equal("Select `o`.`Id` \r\nFrom `ProjectedOwner` As `o` \r\nWhere `o`.`Id`=@_p_0", cold.CommandText);
        Assert.Same(cold.CommandText, hot.CommandText);
        Assert.Equal(3, Assert.Single(Assert.IsType<SqlParam[]>(hot.Parameters)).Value);
        var on = Execute(true, 3);
        Assert.Equal("Select `o`.`Id` \r\nFrom `ProjectedOwner` As `o` \r\n" +
            (join == "JoinIf" ? "Join" : "Left Join") + " `ProjectedItem` As `i` On `o`.`Id`=`i`.`OwnerId` \r\nWhere `o`.`Id`=@_p_0", on.CommandText);
        var before = (int)evaluations.GetValue(null)!;
        Assert.Throws<TargetInvocationException>(() => Execute(true, 4, "invalid"));
        Assert.Equal(before, evaluations.GetValue(null));

        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE ProjectedOwner (Id INTEGER); CREATE TABLE ProjectedItem (OwnerId INTEGER); INSERT INTO ProjectedOwner VALUES (2), (3); INSERT INTO ProjectedItem VALUES (3);";
        command.ExecuteNonQuery();
        foreach (var plan in new[] { hot, on })
        {
            command.CommandText = plan.CommandText;
            command.Parameters.Clear();
            foreach (var parameter in Assert.IsType<SqlParam[]>(plan.Parameters))
                command.Parameters.AddWithValue(parameter.Name, parameter.Value);
            Assert.Equal(3L, command.ExecuteScalar());
        }
    }

    /// <summary>关闭连接时复用单来源模板；开启连接仍在原调用点执行并回退。</summary>
    [Theory]
    [InlineData("JoinIf")]
    [InlineData("LeftJoinIf")]
    public void OptionalJoin_DisabledSuffix_ReusesTemplateAndEnabledPreservesOrder(string join)
    {
        var source = $$"""
            using System.Collections.Generic;
            using Bing.Data.Sql;
            public sealed class SuffixOwner { public int Id { get; set; } }
            public sealed class SuffixItem { public int OwnerId { get; set; } }
            public static class SuffixConsumer {
                public static int Evaluations;
                private static int Next(int value) { Evaluations++; return value; }
                public static List<SuffixOwner> Load(ISqlQueryPlanExecutor executor, ISqlBuilder builder, bool enabled, int value, string left) =>
                    SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<SuffixOwner>("o")
                        .{{join}}<SuffixOwner, SuffixItem>(enabled, (o, i) => o.Id == i.OwnerId,
                            new SqlJoinOptions { LeftAlias = left, RightAlias = "i" })
                        .Where<SuffixOwner, int>(o => o.Id, Next(value), alias: "o")
                        .ToList<SuffixOwner>();
            }
            """;
        var result = RunGenerator(source);
        AssertNoCompilationErrors(result);
        Assert.Contains("SqlGeneratedQueryTemplate.Apply(source, Template_", result.GeneratedSource, StringComparison.Ordinal);
        var consumer = LoadGeneratedAssembly(result).GetType("SuffixConsumer")!;
        var method = consumer.GetMethod("Load")!;
        var evaluations = consumer.GetField("Evaluations")!;
        var services = SqlBuilderServices.CreateDefault();
        SqlQueryPlan Execute(bool enabled, int value, string left = "o")
        {
            var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CapturingPlanExecutor>();
            method.Invoke(null, new object[] { executor, new SqliteBuilder(services), enabled, value, left });
            return Assert.IsType<SqlQueryPlan>(((CapturingPlanExecutor)executor).Plan);
        }
        var cold = Execute(false, 2, "invalid");
        var hot = Execute(false, 3, "invalid");
        Assert.Same(cold.CommandText, hot.CommandText);
        Assert.Equal("Select * \r\nFrom `SuffixOwner` As `o` \r\nWhere `o`.`Id`=@_p_0", hot.CommandText);
        Assert.Equal(3, Assert.Single(Assert.IsType<SqlParam[]>(hot.Parameters)).Value);
        Parallel.For(0, 32, value =>
        {
            var plan = Execute(false, value, "invalid");
            Assert.Same(cold.CommandText, plan.CommandText);
            Assert.Equal(value, Assert.Single(Assert.IsType<SqlParam[]>(plan.Parameters)).Value);
        });
        var enabled = Execute(true, 3);
        Assert.Equal("Select * \r\nFrom `SuffixOwner` As `o` \r\n" + (join == "JoinIf" ? "Join" : "Left Join") + " `SuffixItem` As `i` On `o`.`Id`=`i`.`OwnerId` \r\nWhere `o`.`Id`=@_p_0", enabled.CommandText);
        var before = (int)evaluations.GetValue(null)!;
        Assert.Throws<TargetInvocationException>(() => Execute(true, 4, "invalid"));
        Assert.Equal(before, evaluations.GetValue(null));
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE SuffixOwner (Id INTEGER); CREATE TABLE SuffixItem (OwnerId INTEGER); INSERT INTO SuffixOwner VALUES (2), (3); INSERT INTO SuffixItem VALUES (3);";
        command.ExecuteNonQuery();
        command.CommandText = hot.CommandText;
        command.Parameters.AddWithValue("@_p_0", 3);
        Assert.Equal(3L, command.ExecuteScalar());
        command.CommandText = enabled.CommandText;
        Assert.Equal(3L, command.ExecuteScalar());
    }
}
