using System.Reflection;
using Bing.Data.Sql;
using Bing.Data.Sql.Builders;
using Bing.Data.Sql.Builders.Core;
using Bing.Data.Sql.Builders.Params;
using Bing.Data.Sql.Configs;
using Bing.Data.Sql.Metadata;
using Microsoft.Data.Sqlite;
using Moq;
using Xunit;

namespace Bing.Data.Sql.Generators.Tests;

public sealed partial class SqlQueryGeneratorTest
{
    /// <summary>转换器重入克隆查询后，最终过滤条件及真实 SQLite 结果仍然完整。</summary>
    [Fact]
    public void Template_ReentrantClone_PreservesWhereAndSqliteResults()
    {
        SqlLambdaQuery query = null;
        var entered = false;
        var calls = 0;
        var selector = new Mock<IFieldValueConverterSelector>();
        selector.Setup(x => x.ConvertToProvider(It.IsAny<object>(), It.IsAny<ColumnMappingMetadata>(), It.IsAny<DatabaseContext>()))
            .Returns((object value, ColumnMappingMetadata _, DatabaseContext _) =>
            {
                calls++;
                if (!entered)
                {
                    entered = true;
                    Assert.Equal("Select * \r\nFrom `ReentrySqliteRow` As `r`", query.Clone().ToSql());
                }
                return value;
            });
        var services = new SqlBuilderServices(parameterFactory: new DefaultSqlParameterFactory(selector.Object));
        var types = new[] { typeof(ReentrySqliteRow) };
        var names = new[] { "r" };
        var id = new SqlGeneratedColumn(0, nameof(ReentrySqliteRow.Id), null, typeof(int));
        var template = new SqlGeneratedQueryTemplate(new[]
        {
            new SqlGeneratedQueryTemplate.Operation((q, a) => SqlGeneratedQueryBridge.Compare(q, false,
                types, names, null, id, null, Bing.Operator.Equal, a[0]), a => a[0], _ => Bing.Operator.Equal, 0),
            new SqlGeneratedQueryTemplate.Operation((q, _) => SqlGeneratedQueryBridge.Project(q, "Select", types, names, null, new[] { id }))
        }, true);
        var builder = new SqliteBuilder(services);
        var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CapturingPlanExecutor>();
        query = SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<ReentrySqliteRow>("r");
        SqlGeneratedQueryTemplate.Apply(query, template, 0, new object[] { 2 });
        SqlGeneratedQueryTemplate.Apply(query, template, 1, Array.Empty<object>());
        var sql = query.ToSql();
        Assert.Equal("Select `r`.`Id` \r\nFrom `ReentrySqliteRow` As `r` \r\nWhere `r`.`Id`=@_p_0", sql);
        Assert.Equal(1, calls);

        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE ReentrySqliteRow (Id INTEGER); INSERT INTO ReentrySqliteRow VALUES (1), (2), (3);";
        command.ExecuteNonQuery();
        command.CommandText = sql;
        foreach (var parameter in ((IAdvancedParameterManager)builder.ParameterManager).GetSqlParams().Values)
            command.Parameters.AddWithValue(parameter.Name, parameter.Value);
        using var reader = command.ExecuteReader();
        var values = new List<long>();
        while (reader.Read()) values.Add(reader.GetInt64(0));
        Assert.Equal(new long[] { 2 }, values);
    }

    private sealed class ReentrySqliteRow { public int Id { get; set; } }

    /// <summary>后续实参应观察传入 Builder 已完成的条件绑定。</summary>
    [Fact]
    public void Template_WhereBinding_IsVisibleOnOriginalBuilder()
    {
        const string source = """
            using Bing.Data.Sql;
            using Bing.Data.Sql.Builders.Core;
            public sealed class VisibleRow { public int Id { get; set; } }
            public static class VisibleConsumer {
                public static string Run(ISqlQueryPlanExecutor executor, ISqlBuilder builder) =>
                    SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<VisibleRow>("r")
                        .Where<VisibleRow, int>(r => r.Id, 2, alias: "r")
                        .Select<VisibleRow>(r => r.Id, ((SqlBuilderBase)builder).ParameterManager.GetParams().Count == 1 ? "r" : "missing").ToSql();
            }
            """;
        var result = RunGenerator(source);
        AssertNoCompilationErrors(result);
        var method = LoadGeneratedAssembly(result).GetType("VisibleConsumer")!.GetMethod("Run")!;
        var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CapturingPlanExecutor>();
        var sql = method.Invoke(null, new object[] { executor, new SqliteBuilder(SqlBuilderServices.CreateDefault()) });
        Assert.Equal("Select `r`.`Id` \r\nFrom `VisibleRow` As `r` \r\nWhere `r`.`Id`=@_p_0", sql);
    }

    /// <summary>集合条件每次沿用桥接的转换次数和当前请求参数。</summary>
    [Fact]
    public void Template_CollectionConversion_IsConsistentAcrossRequests()
    {
        const string source = """
            using System.Collections.Generic;
            using System.Linq;
            using Bing.Data.Sql;
            public sealed class CollectionRow { public int Id { get; set; } }
            public static class CollectionConsumer {
                public static List<CollectionRow> Run(ISqlQueryPlanExecutor executor, ISqlBuilder builder, int[] ids) =>
                    SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<CollectionRow>("r")
                        .WhereIf<CollectionRow, int[]>(true, ids, (r, values) => values.Contains(r.Id), "r")
                        .Select<CollectionRow>(r => r.Id, "r").ToList<CollectionRow>();
            }
            """;
        var result = RunGenerator(source);
        AssertNoCompilationErrors(result);
        var method = LoadGeneratedAssembly(result).GetType("CollectionConsumer")!.GetMethod("Run")!;
        var resolver = SqlBuilderServices.CreateDefault().EntityMappingResolver;
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE CollectionRow (Id INTEGER); INSERT INTO CollectionRow VALUES (2), (3), (4);";
        command.ExecuteNonQuery();
        string firstSql = null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var calls = 0;
            var selector = new Mock<IFieldValueConverterSelector>();
            selector.Setup(x => x.ConvertToProvider(It.IsAny<object>(), It.IsAny<ColumnMappingMetadata>(), It.IsAny<DatabaseContext>()))
                .Returns((object value, ColumnMappingMetadata _, DatabaseContext _) => value is int number ? number + ++calls : value);
            var services = new SqlBuilderServices(entityMappingResolver: resolver, parameterFactory: new DefaultSqlParameterFactory(selector.Object));
            var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CapturingPlanExecutor>();
            method.Invoke(null, new object[] { executor, new SqliteBuilder(services), new[] { 2 } });
            var plan = Assert.IsType<SqlQueryPlan>(((CapturingPlanExecutor)executor).Plan);
            Assert.Equal("Select `r`.`Id` \r\nFrom `CollectionRow` As `r` \r\nWhere `r`.`Id` In (@_p_0)", plan.CommandText);
            if (firstSql == null) firstSql = plan.CommandText;
            else Assert.Same(firstSql, plan.CommandText);
            var parameter = Assert.Single(Assert.IsType<SqlParam[]>(plan.Parameters));
            Assert.Equal(2, calls);
            Assert.Equal(4, parameter.Value);
            Assert.Equal(2, parameter.OriginalValue);
            command.CommandText = plan.CommandText;
            command.Parameters.Clear();
            command.Parameters.AddWithValue(parameter.Name, parameter.Value);
            Assert.Equal(4L, command.ExecuteScalar());
        }
    }

    /// <summary>前置投影先绑定，后续实参的异常不能覆盖其来源错误。</summary>
    [Fact]
    public void Template_PrefixProjectionFailure_PrecedesWhereArgument()
    {
        const string source = """
            using System;
            using Bing.Data.Sql;
            public sealed class PrefixRow { public int Id { get; set; } }
            public static class PrefixConsumer {
                public static int Calls;
                static int Next() { Calls++; throw new InvalidOperationException("later-value"); }
                public static string Run(ISqlQueryPlanExecutor executor, ISqlBuilder builder) =>
                    SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<PrefixRow>("r")
                        .Select<PrefixRow>(r => r.Id, "missing")
                        .Where<PrefixRow, int>(r => r.Id, Next(), alias: "r").ToSql();
            }
            """;
        var result = RunGenerator(source);
        AssertNoCompilationErrors(result);
        var consumer = LoadGeneratedAssembly(result).GetType("PrefixConsumer")!;
        var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CapturingPlanExecutor>();
        var error = Assert.Throws<TargetInvocationException>(() => consumer.GetMethod("Run")!.Invoke(null,
            new object[] { executor, new SqliteBuilder(SqlBuilderServices.CreateDefault()) }));
        Assert.NotEqual("later-value", error.InnerException!.Message);
        Assert.Equal(0, consumer.GetField("Calls")!.GetValue(null));
    }

    /// <summary>来源绑定错误优先于非法 IN 值的校验。</summary>
    [Fact]
    public void Template_InvalidAlias_PrecedesInvalidCollectionValue()
    {
        const string source = """
            using Bing.Data.Sql;
            public sealed class InvalidInRow { public int Id { get; set; } }
            public static class InvalidInConsumer {
                public static string Run(ISqlQueryPlanExecutor executor, ISqlBuilder builder) =>
                    SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<InvalidInRow>("r")
                        .Where<InvalidInRow, int>(r => r.Id, 3, alias: "missing", @operator: Bing.Operator.In).ToSql();
            }
            """;
        var result = RunGenerator(source);
        AssertNoCompilationErrors(result);
        var consumer = LoadGeneratedAssembly(result).GetType("InvalidInConsumer")!;
        var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CapturingPlanExecutor>();
        var error = Assert.Throws<TargetInvocationException>(() => consumer.GetMethod("Run")!.Invoke(null,
            new object[] { executor, new SqliteBuilder(SqlBuilderServices.CreateDefault()) }));
        Assert.IsType<InvalidOperationException>(error.InnerException);
    }

    /// <summary>后续参数改变转换器状态时，已绑定的值与 SQLite 结果保持不变。</summary>
    [Theory]
    [InlineData("JoinIf")]
    [InlineData("LeftJoinIf")]
    [InlineData("Not")]
    [InlineData("Simple")]
    [InlineData("SimpleMid")]
    public void Template_WhereConversion_PrecedesLaterArgument(string shape)
    {
        var expression = shape == "Not"
            ? ".WhereIf<TimingRow, int>(true, 2, (r, v) => !(r.Id < v || r.Id > v), \"r\").Select<TimingRow>(r => r.Id, Alias(change))"
            : shape == "SimpleMid" ? ".Where<TimingRow, int>(r => r.Id, 2, alias: \"r\").Select<TimingRow>(r => r.Id, Alias(change))"
            : shape == "Simple" ? ".Where<TimingRow, int>(r => r.Id, 2, alias: \"r\")"
            : $".{shape}<TimingRow, TimingChild>(false, (r, c) => r.Id == c.OwnerId, \"c\").Where<TimingRow, int>(r => r.Id, 2, alias: \"r\")";
        var timeout = shape is "Not" or "SimpleMid" ? "null" : "Timeout(change)";
        var source = $$"""
            using System;
            using System.Collections.Generic;
            using Bing.Data.Sql;
            public sealed class TimingRow { public int Id { get; set; } }
            public sealed class TimingChild { public int OwnerId { get; set; } }
            public static class TimingConversionConsumer {
                static int? Timeout(Action change) { change(); return null; }
                static string Alias(Action change) { change(); return "r"; }
                public static List<TimingRow> Run(ISqlQueryPlanExecutor executor, ISqlBuilder builder, Action change) =>
                    SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<TimingRow>("r")
                    {{expression}}.ToList<TimingRow>({{timeout}});
            }
            """;
        var result = RunGenerator(source);
        AssertNoCompilationErrors(result);
        var method = LoadGeneratedAssembly(result).GetType("TimingConversionConsumer")!.GetMethod("Run")!;
        var offset = 0;
        var selector = new Mock<IFieldValueConverterSelector>();
        selector.Setup(x => x.ConvertToProvider(It.IsAny<object>(), It.IsAny<ColumnMappingMetadata>(), It.IsAny<DatabaseContext>()))
            .Returns((object value, ColumnMappingMetadata _, DatabaseContext _) => (int)value + offset);
        var services = new SqlBuilderServices(parameterFactory: new DefaultSqlParameterFactory(selector.Object));
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE TimingRow (Id INTEGER); INSERT INTO TimingRow VALUES (2), (12);";
        command.ExecuteNonQuery();
        for (var attempt = 0; attempt < 2; attempt++)
        {
            offset = 0;
            var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CapturingPlanExecutor>();
            method.Invoke(null, new object[] { executor, new SqliteBuilder(services), (Action)(() => offset = 10) });
            var plan = Assert.IsType<SqlQueryPlan>(((CapturingPlanExecutor)executor).Plan);
            Assert.Equal(shape == "Not"
                ? "Select `r`.`Id` \r\nFrom `TimingRow` As `r` \r\nWhere Not ((`r`.`Id`<@_p_0 Or `r`.`Id`>@_p_1))"
                : shape == "SimpleMid" ? "Select `r`.`Id` \r\nFrom `TimingRow` As `r` \r\nWhere `r`.`Id`=@_p_0"
                : "Select * \r\nFrom `TimingRow` As `r` \r\nWhere `r`.`Id`=@_p_0", plan.CommandText);
            var parameters = Assert.IsType<SqlParam[]>(plan.Parameters);
            Assert.Equal(shape == "Not" ? 2 : 1, parameters.Length);
            command.CommandText = plan.CommandText;
            command.Parameters.Clear();
            for (var i = 0; i < parameters.Length; i++)
            {
                Assert.Equal("@_p_" + i, parameters[i].Name);
                Assert.Equal(2, parameters[i].Value);
                Assert.Equal(2, parameters[i].OriginalValue);
                command.Parameters.AddWithValue(parameters[i].Name, parameters[i].Value);
            }
            Assert.Equal(2L, command.ExecuteScalar());
            Assert.Equal(10, offset);
        }
    }

    /// <summary>条件绑定失败时，后续终结参数不得先执行。</summary>
    [Theory]
    [InlineData("JoinIf")]
    [InlineData("LeftJoinIf")]
    [InlineData("Not")]
    [InlineData("Simple")]
    public void Template_WhereFailure_PrecedesTerminalArgument(string shape)
    {
        var expression = shape == "Not"
            ? ".WhereIf<TimingRow, int>(true, 2, (r, v) => !(r.Id < v || r.Id > v), \"missing\").Select<TimingRow>(r => r.Id, \"r\")"
            : shape == "Simple" ? ".Where<TimingRow, int>(r => r.Id, 2, alias: \"missing\")"
            : $".{shape}<TimingRow, TimingChild>(false, (r, c) => r.Id == c.OwnerId, \"c\").Where<TimingRow, int>(r => r.Id, 2, alias: \"missing\")";
        var source = $$"""
            using System;
            using System.Collections.Generic;
            using Bing.Data.Sql;
            public sealed class TimingRow { public int Id { get; set; } }
            public sealed class TimingChild { public int OwnerId { get; set; } }
            public static class TimingFailureConsumer {
                public static int Calls;
                static int? Timeout() { Calls++; throw new InvalidOperationException("timeout-failure"); }
                public static List<TimingRow> Run(ISqlQueryPlanExecutor executor, ISqlBuilder builder) =>
                    SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<TimingRow>("r")
                    {{expression}}.ToList<TimingRow>(Timeout());
            }
            """;
        var result = RunGenerator(source);
        AssertNoCompilationErrors(result);
        var consumer = LoadGeneratedAssembly(result).GetType("TimingFailureConsumer")!;
        var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CapturingPlanExecutor>();
        for (var i = 0; i < 2; i++)
        {
            var error = Assert.Throws<TargetInvocationException>(() => consumer.GetMethod("Run")!.Invoke(null,
                new object[] { executor, new SqliteBuilder(SqlBuilderServices.CreateDefault()) }));
            Assert.NotEqual("timeout-failure", error.InnerException!.Message);
            Assert.Equal(0, consumer.GetField("Calls")!.GetValue(null));
        }
    }

    /// <summary>完整链与分步生成桥接必须在相同的调用点抛错并求值后续参数。</summary>
    [Theory]
    [InlineData("JoinIf", false, false)]
    [InlineData("JoinIf", false, true)]
    [InlineData("JoinIf", true, false)]
    [InlineData("JoinIf", true, true)]
    [InlineData("LeftJoinIf", false, false)]
    [InlineData("LeftJoinIf", false, true)]
    [InlineData("LeftJoinIf", true, false)]
    [InlineData("LeftJoinIf", true, true)]
    public void OptionalJoin_InvalidLeftAlias_MatchesBridgeEvaluationOrder(string joinMethod, bool enabled, bool warm)
    {
        var source = $$"""
            using System;
            using Bing.Data.Sql;
            public sealed class TimingOwner { public int Id { get; set; } }
            public sealed class TimingItem { public int OwnerId { get; set; } }
            public static class TimingConsumer {
                public static string Template(ISqlQueryPlanExecutor executor, ISqlBuilder builder, bool enabled, SqlJoinOptions options, Func<int> next) =>
                    SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<TimingOwner>("o")
                        .{{joinMethod}}<TimingOwner, TimingItem>(enabled, (o, i) => o.Id == i.OwnerId, options)
                        .Where<TimingOwner, int>(o => o.Id, next(), alias: "o")
                        .Select<TimingOwner>(o => o.Id, "o").ToSql();
                public static string Bridge(ISqlQueryPlanExecutor executor, ISqlBuilder builder, bool enabled, SqlJoinOptions options, Func<int> next) {
                    var query = SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<TimingOwner>("o");
                    return query.{{joinMethod}}<TimingOwner, TimingItem>(enabled, (o, i) => o.Id == i.OwnerId, options)
                        .Where<TimingOwner, int>(o => o.Id, next(), alias: "o")
                        .Select<TimingOwner>(o => o.Id, "o").ToSql();
                }
            }
            """;
        var generated = RunGenerator(source);
        AssertNoCompilationErrors(generated);
        Assert.DoesNotContain("SqlGeneratedQueryTemplate.Apply(source, Template_", generated.GeneratedSource);
        Assert.Contains("SqlGeneratedQueryBridge.Join", generated.GeneratedSource);
        var consumer = LoadGeneratedAssembly(generated).GetType("TimingConsumer")!;
        var services = SqlBuilderServices.CreateDefault();
        (string Sql, Exception Error, int Calls) Invoke(string method, bool condition, string leftAlias)
        {
            var calls = 0;
            var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CapturingPlanExecutor>();
            try
            {
                var sql = (string)consumer.GetMethod(method)!.Invoke(null, new object[] {
                    executor, new SqliteBuilder(services), condition,
                    new SqlJoinOptions { LeftAlias = leftAlias, RightAlias = "i" },
                    (Func<int>)(() => { calls++; return 7; }) })!;
                return (sql, null, calls);
            }
            catch (TargetInvocationException error) { return (null, error.InnerException, calls); }
        }

        if (warm) Assert.Null(Invoke("Template", true, "o").Error);
        var expected = Invoke("Bridge", enabled, "missing");
        var actual = Invoke("Template", enabled, "missing");
        Assert.Equal(expected.Error?.GetType(), actual.Error?.GetType());
        Assert.Equal(expected.Error?.Message, actual.Error?.Message);
        Assert.Equal(expected.Calls, actual.Calls);
        Assert.Equal(expected.Sql, actual.Sql);
        Assert.Equal(enabled ? 0 : 1, expected.Calls);
        if (enabled) Assert.NotNull(expected.Error);
        else Assert.Null(expected.Error);
    }

    /// <summary>后续参数切换映射时，连接使用调用时已解析的表。</summary>
    [Theory]
    [InlineData("JoinIf", "Join")]
    [InlineData("LeftJoinIf", "Left Join")]
    public void OptionalJoin_MappingIsResolvedBeforeLaterArgument(string methodName, string joinSql)
    {
        var source = $$"""
            using System;
            using Bing.Data.Sql;
            public sealed class JoinOwner { public int Id { get; set; } }
            public sealed class JoinItem { public int OwnerId { get; set; } }
            public static class MappingTimingConsumer {
                static int Next(Action change) { change(); return 3; }
                public static string Run(ISqlQueryPlanExecutor executor, ISqlBuilder builder, Action change) =>
                    SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<JoinOwner>("o")
                        .{{methodName}}<JoinOwner, JoinItem>(true, (o, i) => o.Id == i.OwnerId, "i")
                        .Where<JoinOwner, int>(Next(change), (o, v) => o.Id >= v, "o")
                        .Select<JoinOwner>(o => o.Id, "o").ToSql();
            }
            """;
        var generated = RunGenerator(source);
        AssertNoCompilationErrors(generated);
        Assert.DoesNotContain("SqlGeneratedQueryTemplate.Apply(source, Template_", generated.GeneratedSource);
        Assert.Contains("SqlGeneratedQueryBridge.Join", generated.GeneratedSource);
        var method = LoadGeneratedAssembly(generated).GetType("MappingTimingConsumer")!.GetMethod("Run")!;
        var defaults = SqlBuilderServices.CreateDefault();
        var resolver = new OptionalJoinMappingResolver(defaults.EntityMappingResolver);
        var services = new SqlBuilderServices(entityMappingResolver: resolver);
        var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CapturingPlanExecutor>();
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE JoinOwner (Id INTEGER); CREATE TABLE JoinItem (OwnerId INTEGER); CREATE TABLE AlternateJoinItem (OwnerId INTEGER); INSERT INTO JoinOwner VALUES (3), (4); INSERT INTO JoinItem VALUES (3); INSERT INTO AlternateJoinItem VALUES (4);";
        command.ExecuteNonQuery();
        for (var attempt = 0; attempt < 2; attempt++)
        {
            resolver.Alternate = false;
            var sql = (string)method.Invoke(null, new object[] { executor, new SqliteBuilder(services),
                (Action)(() => resolver.Alternate = true) })!;
            Assert.Equal($"Select `o`.`Id` \r\nFrom `JoinOwner` As `o` \r\n{joinSql} `JoinItem` As `i` On `o`.`Id`=`i`.`OwnerId` \r\nWhere `o`.`Id`>=@_p_0", sql);
            command.CommandText = sql;
            command.Parameters.Clear();
            command.Parameters.AddWithValue("@_p_0", 3);
            using var reader = command.ExecuteReader();
            Assert.True(reader.Read());
            Assert.Equal(3L, reader.GetInt64(0));
            if (methodName == "JoinIf") Assert.False(reader.Read());
        }
    }
}
