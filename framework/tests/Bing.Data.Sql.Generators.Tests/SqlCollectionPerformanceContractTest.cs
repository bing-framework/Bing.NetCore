using System.Reflection;
using System.Linq.Expressions;
using Bing.Data.Sql.Benchmarks.Models;
using Bing.Data.Sql.Builders;
using Bing.Data.Sql.Builders.Core;
using Bing.Data.Sql.Builders.Params;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Bing.Data.Sql.Generators.Tests;

public sealed partial class SqlQueryGeneratorTest
{
    /// <summary>作为参数传入的表达式必须保留运行时谓词处理。</summary>
    [Fact]
    public void CollectionPerformanceWorkload_DynamicPredicate_IsNotIntercepted()
    {
        const string source = """
            using System;
            using System.Linq.Expressions;
            using Bing.Data.Sql;
            public sealed class Row { public int Id { get; set; } }
            public static class Consumer {
                public static object Run(ISqlQueryPlanExecutor executor, ISqlBuilder builder, int[] values,
                    Expression<Func<Row, int[], bool>> predicate) =>
                    SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<Row>("r")
                        .WhereIf<Row, int[]>(true, values, predicate, "r")
                        .Select<Row>(row => row.Id, "r").ToList<Row>();
            }
            """;
        var result = RunGenerator(source);
        AssertNoCompilationErrors(result);
        Assert.DoesNotContain("SqlGeneratedQueryTemplate.Apply", result.GeneratedSource, StringComparison.Ordinal);
        Assert.DoesNotContain("SqlGeneratedQueryBridge.OptionalCompare", result.GeneratedSource, StringComparison.Ordinal);
        Assert.DoesNotContain("SqlGeneratedQueryBridge.WherePredicate", result.GeneratedSource, StringComparison.Ordinal);
    }

    /// <summary>基准调用点必须输出完整 SQL、当前参数及真实 SQLite 结果。</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(10)]
    [InlineData(100)]
    public void CollectionPerformanceWorkload_ProducesCurrentPlanAndSqliteResults(int length)
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE CollectionPerformanceRows (Id INTEGER);" +
                              "WITH RECURSIVE n(x) AS (VALUES(1) UNION ALL SELECT x+1 FROM n WHERE x<200) INSERT INTO CollectionPerformanceRows SELECT x FROM n;";
        command.ExecuteNonQuery();
        string previousSql = null;
        var services = SqlBuilderServices.CreateDefault();
        foreach (var start in new[] { 1, 51 })
        {
            var values = Enumerable.Range(start, length).ToArray();
            var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CapturingPlanExecutor>();
            CollectionPerformanceWorkload.Execute(executor, new SqliteBuilder(services), values);
            var plan = Assert.IsType<SqlQueryPlan>(((CapturingPlanExecutor)executor).Plan);
            var expected = "Select `r`.`Id` \r\nFrom `CollectionPerformanceRows` As `r` \r\nWhere " +
                (length == 0 ? "1 = 0" : "`r`.`Id` In (" + string.Join(",", Enumerable.Range(0, length).Select(i => "@_p_" + i)) + ")");
            Assert.Equal(expected, plan.CommandText);
            if (previousSql != null) Assert.Same(previousSql, plan.CommandText);
            previousSql = plan.CommandText;
            var parameters = Assert.IsType<SqlParam[]>(plan.Parameters);
            Assert.Equal(values.Cast<object>(), parameters.Select(p => p.Value));
            Assert.Equal(Enumerable.Range(0, length).Select(i => "@_p_" + i), parameters.Select(p => p.Name));
            command.CommandText = plan.CommandText;
            command.Parameters.Clear();
            foreach (var parameter in parameters) command.Parameters.AddWithValue(parameter.Name, parameter.Value);
            using var reader = command.ExecuteReader();
            var result = new List<int>();
            while (reader.Read()) result.Add(reader.GetInt32(0));
            Assert.Equal(values, result);
        }
    }

    /// <summary>运行时表达式和自动模板应对相同输入输出相同计划与 SQLite 结果。</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(10)]
    [InlineData(100)]
    public void CollectionPerformanceWorkload_RuntimeAndTemplate_HaveEquivalentSqlParametersAndResults(int length)
    {
        Expression<Func<CollectionPerformanceRow, int[], bool>> predicate = (row, ids) => ids.Contains(row.Id);
        var services = SqlBuilderServices.CreateDefault();
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE CollectionPerformanceRows (Id INTEGER);" +
            "WITH RECURSIVE n(x) AS (VALUES(1) UNION ALL SELECT x+1 FROM n WHERE x<200) INSERT INTO CollectionPerformanceRows SELECT x FROM n;";
        command.ExecuteNonQuery();
        foreach (var start in new[] { 1, 51 })
        {
            var values = Enumerable.Range(start, length).ToArray();
            var generated = DispatchProxy.Create<ISqlQueryPlanExecutor, CapturingPlanExecutor>();
            var runtime = DispatchProxy.Create<ISqlQueryPlanExecutor, CapturingPlanExecutor>();
            CollectionPerformanceWorkload.Execute(generated, new SqliteBuilder(services), values);
            CollectionPerformanceWorkload.ExecuteRuntime(runtime, new SqliteBuilder(services), values, predicate);
            var left = Assert.IsType<SqlQueryPlan>(((CapturingPlanExecutor)generated).Plan);
            var right = Assert.IsType<SqlQueryPlan>(((CapturingPlanExecutor)runtime).Plan);
            var expected = "Select `r`.`Id` \r\nFrom `CollectionPerformanceRows` As `r` \r\nWhere " +
                (length == 0 ? "1 = 0" : "`r`.`Id` In (" + string.Join(",", Enumerable.Range(0, length).Select(i => "@_p_" + i)) + ")");
            Assert.Equal(expected, left.CommandText);
            Assert.Equal(expected, right.CommandText);
            foreach (var plan in new[] { left, right })
            {
                var parameters = Assert.IsType<SqlParam[]>(plan.Parameters);
                Assert.Equal(values.Cast<object>(), parameters.Select(p => p.Value));
                Assert.Equal(Enumerable.Range(0, length).Select(i => "@_p_" + i), parameters.Select(p => p.Name));
                command.CommandText = plan.CommandText;
                command.Parameters.Clear();
                foreach (var parameter in parameters) command.Parameters.AddWithValue(parameter.Name, parameter.Value);
                using var reader = command.ExecuteReader();
                var actual = new List<int>();
                while (reader.Read()) actual.Add(reader.GetInt32(0));
                Assert.Equal(values, actual);
            }
        }
    }
}
