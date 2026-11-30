#nullable enable
using System.Collections;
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
    [Theory]
    [InlineData("JoinIf", false)]
    [InlineData("JoinIf", true)]
    [InlineData("LeftJoinIf", false)]
    [InlineData("LeftJoinIf", true)]
    public void OptionalJoin_OptionalSingleValueFilter_ReusesEachShapeAndReadsCurrentSqliteRows(string join, bool projection)
    {
        var select = projection ? ".Select<JoinOwner>(o => o.Id, SelectAlias(builder, filter))" : "";
        var source = $$"""
            using System;
            using System.Collections.Generic;
            using Bing.Data.Sql;
            using Bing.Data.Sql.Builders.Core;
            public sealed class JoinOwner { public int Id { get; set; } }
            public sealed class JoinItem { public int OwnerId { get; set; } }
            public static class OptionalJoinFilterConsumer {
                private static string SelectAlias(ISqlBuilder builder, bool filter) =>
                    ((SqlBuilderBase)builder).ParameterManager.Count == (filter ? 1 : 0) ? "o" : "missing";
                public static List<JoinOwner> Load(ISqlQueryPlanExecutor executor, ISqlBuilder builder,
                    bool join, bool filter, int value, string left, string right, Func<int, int> next) =>
                    SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<JoinOwner>("o")
                        .{{join}}<JoinOwner, JoinItem>(join, (o, i) => o.Id == i.OwnerId,
                            new SqlJoinOptions { LeftAlias = left, RightAlias = right })
                        .WhereIf<JoinOwner, int>(filter, next(value), (o, v) => o.Id >= v, "o")
                        {{select}}.ToList<JoinOwner>();
            }
            """;
        var generated = RunGenerator(source);
        AssertNoCompilationErrors(generated);
        var method = LoadGeneratedAssembly(generated).GetType("OptionalJoinFilterConsumer")!.GetMethod("Load")!;
        var services = SqlBuilderServices.CreateDefault();
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using (var setup = connection.CreateCommand())
        {
            setup.CommandText = "CREATE TABLE JoinOwner (Id INTEGER); CREATE TABLE JoinItem (OwnerId INTEGER); " +
                "CREATE TABLE AlternateJoinItem (OwnerId INTEGER); INSERT INTO JoinOwner VALUES (2), (3); " +
                "INSERT INTO JoinItem VALUES (3); INSERT INTO AlternateJoinItem VALUES (2);";
            setup.ExecuteNonQuery();
        }
        var calls = 0;
        (SqlQueryPlan Plan, int[] Rows, SqliteBuilder Builder) Run(bool joinOn, bool filter, int value,
            string left = "o", string right = "i", SqlBuilderServices? requestServices = null, Action? later = null)
        {
            var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, SqliteReadingPlanExecutor>();
            var reader = (SqliteReadingPlanExecutor)executor;
            reader.Connection = connection;
            var builder = new SqliteBuilder(requestServices ?? services);
            Func<int, int> next = input => { calls++; later?.Invoke(); return input; };
            var rows = (IEnumerable)method.Invoke(null, new object[] { executor, builder, joinOn, filter, value, left, right, next })!;
            return (Assert.IsType<SqlQueryPlan>(reader.Plan), rows.Cast<object>()
                .Select(row => (int)row.GetType().GetProperty("Id")!.GetValue(row)!).ToArray(), builder);
        }
        var first = Run(true, true, 3);
        var hot = Run(true, true, 2);
        Assert.Same(first.Plan.CommandText, hot.Plan.CommandText);
        Assert.Contains("SqlGeneratedQueryTemplate.Apply(source, Template_", generated.GeneratedSource, StringComparison.Ordinal);

        var onNoFilter = Run(true, false, 100);
        var onNoFilterAgain = Run(true, false, 200);
        var offFilter = Run(false, true, 2, left: "missing");
        var offFilterAgain = Run(false, true, 3, left: "missing");
        var offNoFilter = Run(false, false, 100, left: "missing");
        var offNoFilterAgain = Run(false, false, 200, left: "missing");
        Assert.Same(onNoFilter.Plan.CommandText, onNoFilterAgain.Plan.CommandText);
        Assert.Same(offFilter.Plan.CommandText, offFilterAgain.Plan.CommandText);
        Assert.Same(offNoFilter.Plan.CommandText, offNoFilterAgain.Plan.CommandText);
        Assert.NotSame(first.Plan.CommandText, onNoFilter.Plan.CommandText);
        Assert.NotSame(first.Plan.CommandText, offFilter.Plan.CommandText);
        Assert.NotSame(offFilter.Plan.CommandText, offNoFilter.Plan.CommandText);
        var selectSql = projection ? "Select `o`.`Id`" : "Select *";
        var joinSql = join == "JoinIf" ? "Join" : "Left Join";
        var nl = Environment.NewLine;
        string Sql(string? alias, bool filter) => $"{selectSql} {nl}From `JoinOwner` As `o`" +
            (alias == null ? "" : $" {nl}{joinSql} `JoinItem` As `{alias}` On `o`.`Id`=`{alias}`.`OwnerId`") +
            (filter ? $" {nl}Where `o`.`Id`>=@_p_0" : "");
        Assert.Equal(Sql("i", true), first.Plan.CommandText);
        Assert.Equal(Sql("i", false), onNoFilter.Plan.CommandText);
        Assert.Equal(Sql(null, true), offFilter.Plan.CommandText);
        Assert.Equal(Sql(null, false), offNoFilter.Plan.CommandText);
        Assert.Equal(Sql("i", true), first.Builder.ToSql());
        Assert.Equal(Sql("i", true), first.Builder.ToSql());
        var parameter = Assert.Single(Assert.IsType<SqlParam[]>(hot.Plan.Parameters));
        Assert.Equal("@_p_0", parameter.Name);
        Assert.Equal(2, Assert.IsType<int>(parameter.Value));
        Assert.Equal(3, Assert.IsType<int>(Assert.Single(Assert.IsType<SqlParam[]>(first.Plan.Parameters)).Value));
        Assert.Empty(Assert.IsType<SqlParam[]>(onNoFilter.Plan.Parameters));
        Assert.Empty(Assert.IsType<SqlParam[]>(offNoFilter.Plan.Parameters));
        Assert.Equal(new[] { 3 }, first.Rows);
        Assert.Equal(join == "JoinIf" ? new[] { 3 } : new[] { 2, 3 }, hot.Rows);
        Assert.Equal(join == "JoinIf" ? new[] { 3 } : new[] { 2, 3 }, onNoFilter.Rows);
        Assert.Equal(new[] { 2, 3 }, offFilter.Rows);
        Assert.Equal(new[] { 2, 3 }, offNoFilter.Rows);
        Assert.Equal(8, calls);

        var otherAlias = Run(true, true, 3, right: "j");
        Assert.Equal(Sql("j", true), otherAlias.Plan.CommandText);
        Assert.Same(otherAlias.Plan.CommandText, Run(true, true, 2, right: "j").Plan.CommandText);
        var automaticAlias = Run(true, true, 3, right: null!);
        Assert.Equal(Sql("i", true), automaticAlias.Plan.CommandText);
        var beforeFailure = calls;
        var error = Assert.Throws<TargetInvocationException>(() => Run(true, false, 3, left: "missing"));
        Assert.NotNull(error.InnerException);
        Assert.Equal(beforeFailure, calls);

        var resolver = new OptionalJoinMappingResolver(services.EntityMappingResolver);
        var mapped = new SqlBuilderServices(entityMappingResolver: resolver);
        var firstMapping = Run(true, true, 2, requestServices: mapped);
        resolver.Alternate = true;
        var changedMapping = Run(true, true, 2, requestServices: mapped);
        Assert.Equal(Sql("i", true).Replace("`JoinItem`", "`AlternateJoinItem`"), changedMapping.Plan.CommandText);
        Assert.Equal(join == "JoinIf" ? new[] { 2 } : new[] { 2, 3 }, changedMapping.Rows);
        Assert.NotSame(firstMapping.Plan.CommandText, changedMapping.Plan.CommandText);
        resolver.Alternate = false;
        Assert.Same(firstMapping.Plan.CommandText, Run(true, true, 3, requestServices: mapped).Plan.CommandText);

        resolver.Alternate = false;
        var beforeSwitch = Run(true, false, 2, requestServices: mapped, later: () => resolver.Alternate = true);
        resolver.Alternate = false;
        var beforeSwitchAgain = Run(true, false, 3, requestServices: mapped, later: () => resolver.Alternate = true);
        Assert.Equal(Sql("i", false), beforeSwitch.Plan.CommandText);
        Assert.Same(beforeSwitch.Plan.CommandText, beforeSwitchAgain.Plan.CommandText);
        Assert.Equal(join == "JoinIf" ? new[] { 3 } : new[] { 2, 3 }, beforeSwitch.Rows);
        var afterSwitch = Run(true, false, 2, requestServices: mapped);
        Assert.Equal(Sql("i", false).Replace("`JoinItem`", "`AlternateJoinItem`"), afterSwitch.Plan.CommandText);
        Assert.Equal(join == "JoinIf" ? new[] { 2 } : new[] { 2, 3 }, afterSwitch.Rows);

        var failureBuilder = new SqliteBuilder(services);
        var failureExecutor = DispatchProxy.Create<ISqlQueryPlanExecutor, CapturingPlanExecutor>();
        Func<int, int> fail = _ => throw new InvalidOperationException("value failure");
        var argumentError = Assert.Throws<TargetInvocationException>(() => method.Invoke(null,
            new object[] { failureExecutor, failureBuilder, true, false, 3, "o", "i", fail }));
        Assert.Equal("value failure", argumentError.InnerException!.Message);
        Assert.Equal($"Select * {nl}From `JoinOwner` As `o` {nl}{joinSql} `JoinItem` As `i` On `o`.`Id`=`i`.`OwnerId`",
            failureBuilder.ToSql());
        Assert.Same(first.Plan.CommandText, Run(true, true, 2).Plan.CommandText);
    }

    [Fact]
    public void OptionalJoin_OptionalNullableFilter_SeparatesNullNonNullAndDisabledShapes()
    {
        const string source = """
            using System.Collections.Generic;
            using Bing.Data.Sql;
            public sealed class NullOwner { public int Id { get; set; } public string Name { get; set; } }
            public sealed class NullItem { public int OwnerId { get; set; } }
            public static class NullableJoinFilterConsumer {
                public static List<NullOwner> Load(ISqlQueryPlanExecutor executor, ISqlBuilder builder, bool filter, string name) =>
                    SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<NullOwner>("o")
                        .LeftJoinIf<NullOwner, NullItem>(true, (o, i) => o.Id == i.OwnerId, "i")
                        .WhereIf<NullOwner, string>(filter, name, (o, value) => o.Name == value, "o")
                        .Select<NullOwner>(o => o.Id, "o").ToList<NullOwner>();
            }
            """;
        var generated = RunGenerator(source);
        AssertNoCompilationErrors(generated);
        var method = LoadGeneratedAssembly(generated).GetType("NullableJoinFilterConsumer")!.GetMethod("Load")!;
        var services = SqlBuilderServices.CreateDefault();
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using (var setup = connection.CreateCommand())
        {
            setup.CommandText = "CREATE TABLE NullOwner (Id INTEGER, Name TEXT); CREATE TABLE NullItem (OwnerId INTEGER); " +
                "INSERT INTO NullOwner VALUES (1, NULL), (2, 'alice'), (3, 'bob'); INSERT INTO NullItem VALUES (2);";
            setup.ExecuteNonQuery();
        }
        (SqlQueryPlan Plan, int[] Rows) Run(bool filter, string? name)
        {
            var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, SqliteReadingPlanExecutor>();
            var reader = (SqliteReadingPlanExecutor)executor;
            reader.Connection = connection;
            var rows = (IEnumerable)method.Invoke(null, new object?[] { executor, new SqliteBuilder(services), filter, name })!;
            return (Assert.IsType<SqlQueryPlan>(reader.Plan), rows.Cast<object>()
                .Select(row => (int)row.GetType().GetProperty("Id")!.GetValue(row)!).ToArray());
        }
        var nullCold = Run(true, null);
        var nullHot = Run(true, null);
        var alice = Run(true, "alice");
        var bob = Run(true, "bob");
        var disabled = Run(false, null);
        var disabledAgain = Run(false, "alice");
        var prefix = $"Select `o`.`Id` {Environment.NewLine}From `NullOwner` As `o`" +
            $" {Environment.NewLine}Left Join `NullItem` As `i` On `o`.`Id`=`i`.`OwnerId`";
        Assert.Equal(prefix + $" {Environment.NewLine}Where `o`.`Name` Is Null", nullCold.Plan.CommandText);
        Assert.Equal(prefix + $" {Environment.NewLine}Where `o`.`Name`=@_p_0", alice.Plan.CommandText);
        Assert.Equal(prefix, disabled.Plan.CommandText);
        Assert.Same(nullCold.Plan.CommandText, nullHot.Plan.CommandText);
        Assert.Same(alice.Plan.CommandText, bob.Plan.CommandText);
        Assert.Same(disabled.Plan.CommandText, disabledAgain.Plan.CommandText);
        Assert.NotSame(nullCold.Plan.CommandText, alice.Plan.CommandText);
        Assert.NotSame(nullCold.Plan.CommandText, disabled.Plan.CommandText);
        Assert.Empty(Assert.IsType<SqlParam[]>(nullCold.Plan.Parameters));
        Assert.Empty(Assert.IsType<SqlParam[]>(disabled.Plan.Parameters));
        var parameter = Assert.Single(Assert.IsType<SqlParam[]>(bob.Plan.Parameters));
        Assert.Equal("@_p_0", parameter.Name);
        Assert.Equal("bob", Assert.IsType<string>(parameter.Value));
        Assert.Equal(new[] { 1 }, nullCold.Rows);
        Assert.Equal(new[] { 2 }, alice.Rows);
        Assert.Equal(new[] { 3 }, bob.Rows);
        Assert.Equal(new[] { 1, 2, 3 }, disabled.Rows);
    }

    [Fact]
    public void OptionalJoin_OptionalReversedComparison_UsesReversedOperatorAndCurrentValue()
    {
        const string source = """
            using System.Collections.Generic;
            using Bing.Data.Sql;
            public sealed class ReverseOwner { public int Id { get; set; } }
            public sealed class ReverseItem { public int OwnerId { get; set; } }
            public static class ReverseJoinFilterConsumer {
                public static List<ReverseOwner> Load(ISqlQueryPlanExecutor executor, ISqlBuilder builder, int value) =>
                    SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<ReverseOwner>("o")
                        .JoinIf<ReverseOwner, ReverseItem>(true, (o, i) => o.Id == i.OwnerId, "i")
                        .WhereIf<ReverseOwner, int>(predicate: (o, v) => v < o.Id, alias: "o", value: value, condition: true)
                        .Select<ReverseOwner>(o => o.Id, "o").ToList<ReverseOwner>();
            }
            """;
        var generated = RunGenerator(source);
        AssertNoCompilationErrors(generated);
        var method = LoadGeneratedAssembly(generated).GetType("ReverseJoinFilterConsumer")!.GetMethod("Load")!;
        var services = SqlBuilderServices.CreateDefault();
        SqlQueryPlan Run(int value)
        {
            var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CapturingPlanExecutor>();
            method.Invoke(null, new object[] { executor, new SqliteBuilder(services), value });
            return Assert.IsType<SqlQueryPlan>(((CapturingPlanExecutor)executor).Plan);
        }
        var first = Run(2);
        var second = Run(3);
        Assert.Equal($"Select `o`.`Id` {Environment.NewLine}From `ReverseOwner` As `o`" +
            $" {Environment.NewLine}Join `ReverseItem` As `i` On `o`.`Id`=`i`.`OwnerId`" +
            $" {Environment.NewLine}Where `o`.`Id`>@_p_0", first.CommandText);
        Assert.Same(first.CommandText, second.CommandText);
        Assert.Equal(3, Assert.IsType<int>(Assert.Single(Assert.IsType<SqlParam[]>(second.Parameters)).Value));
    }

    [Fact]
    public void OptionalJoin_OptionalFilter_InvalidAliasAndValueEvaluationMatchBridge()
    {
        const string source = """
            using System;
            using System.Collections.Generic;
            using Bing.Data.Sql;
            public sealed class AliasOwner { public int Id { get; set; } }
            public sealed class AliasItem { public int OwnerId { get; set; } }
            public static class AliasJoinFilterConsumer {
                public static List<AliasOwner> Template(ISqlQueryPlanExecutor executor, ISqlBuilder builder,
                    bool filter, string alias, Func<int> value) =>
                    SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<AliasOwner>("o")
                        .LeftJoinIf<AliasOwner, AliasItem>(true, (o, i) => o.Id == i.OwnerId, "i")
                        .WhereIf<AliasOwner, int>(filter, value(), (o, v) => o.Id == v, alias)
                        .Select<AliasOwner>(o => o.Id, "o").ToList<AliasOwner>();
                public static List<AliasOwner> Bridge(ISqlQueryPlanExecutor executor, ISqlBuilder builder,
                    bool filter, string alias, Func<int> value) {
                    var query = SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<AliasOwner>("o");
                    return query.LeftJoinIf<AliasOwner, AliasItem>(true, (o, i) => o.Id == i.OwnerId, "i")
                        .WhereIf<AliasOwner, int>(filter, value(), (o, v) => o.Id == v, alias)
                        .Select<AliasOwner>(o => o.Id, "o").ToList<AliasOwner>();
                }
            }
            """;
        var generated = RunGenerator(source);
        AssertNoCompilationErrors(generated);
        var consumer = LoadGeneratedAssembly(generated).GetType("AliasJoinFilterConsumer")!;
        var services = SqlBuilderServices.CreateDefault();
        (SqlQueryPlan? Plan, Exception? Error, int Calls) Run(string method, bool filter, string alias)
        {
            var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CapturingPlanExecutor>();
            var calls = 0;
            try
            {
                consumer.GetMethod(method)!.Invoke(null, new object[] { executor, new SqliteBuilder(services),
                    filter, alias, (Func<int>)(() => { calls++; return 2; }) });
                return (Assert.IsType<SqlQueryPlan>(((CapturingPlanExecutor)executor).Plan), null, calls);
            }
            catch (TargetInvocationException error) { return (null, error.InnerException, calls); }
        }
        var disabled = Run("Template", false, "missing");
        var bridgeDisabled = Run("Bridge", false, "missing");
        var prefix = $"Select `o`.`Id` {Environment.NewLine}From `AliasOwner` As `o`" +
            $" {Environment.NewLine}Left Join `AliasItem` As `i` On `o`.`Id`=`i`.`OwnerId`";
        Assert.Equal(prefix, disabled.Plan!.CommandText);
        Assert.Equal(prefix, bridgeDisabled.Plan!.CommandText);
        Assert.Equal(1, disabled.Calls);
        Assert.Equal(1, bridgeDisabled.Calls);
        Assert.Same(disabled.Plan.CommandText, Run("Template", false, "missing").Plan!.CommandText);
        var enabled = Run("Template", true, "o");
        Assert.Equal(prefix + $" {Environment.NewLine}Where `o`.`Id`=@_p_0", enabled.Plan!.CommandText);
        var expectedError = Run("Bridge", true, "missing");
        var actualError = Run("Template", true, "missing");
        Assert.NotNull(expectedError.Error);
        Assert.Equal(expectedError.Error!.GetType(), actualError.Error?.GetType());
        Assert.Equal(expectedError.Error.Message, actualError.Error?.Message);
        Assert.Equal(expectedError.Calls, actualError.Calls);
        Assert.Equal(1, actualError.Calls);
        Assert.Same(enabled.Plan.CommandText, Run("Template", true, "o").Plan!.CommandText);
    }

    [Fact]
    public void OptionalJoin_StaticPredicateFilter_RemainsOnBridgePath()
    {
        const string source = """
            using System;
            using System.Collections.Generic;
            using System.Linq.Expressions;
            using Bing.Data.Sql;
            public sealed class StaticOwner { public int Id { get; set; } }
            public sealed class StaticItem { public int OwnerId { get; set; } }
            public static class StaticJoinFilterConsumer {
                private static readonly Expression<Func<StaticOwner, int, bool>> Predicate = (o, value) => o.Id == value;
                public static List<StaticOwner> Load(ISqlQueryPlanExecutor executor, ISqlBuilder builder, bool filter, int value) =>
                    SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<StaticOwner>("o")
                        .JoinIf<StaticOwner, StaticItem>(true, (o, i) => o.Id == i.OwnerId, "i")
                        .WhereIf<StaticOwner, int>(filter, value, Predicate, "o")
                        .Select<StaticOwner>(o => o.Id, "o").ToList<StaticOwner>();
            }
            """;
        var generated = RunGenerator(source);
        AssertNoCompilationErrors(generated);
        Assert.DoesNotContain("SqlGeneratedQueryTemplate.Apply(source, Template_", generated.GeneratedSource, StringComparison.Ordinal);
        var method = LoadGeneratedAssembly(generated).GetType("StaticJoinFilterConsumer")!.GetMethod("Load")!;
        var services = SqlBuilderServices.CreateDefault();
        SqlQueryPlan Run(bool filter)
        {
            var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CapturingPlanExecutor>();
            method.Invoke(null, new object[] { executor, new SqliteBuilder(services), filter, 3 });
            return Assert.IsType<SqlQueryPlan>(((CapturingPlanExecutor)executor).Plan);
        }
        var prefix = $"Select `o`.`Id` {Environment.NewLine}From `StaticOwner` As `o`" +
            $" {Environment.NewLine}Join `StaticItem` As `i` On `o`.`Id`=`i`.`OwnerId`";
        var enabled = Run(true);
        var disabled = Run(false);
        Assert.Equal(prefix + $" {Environment.NewLine}Where `o`.`Id`=@_p_0", enabled.CommandText);
        Assert.Equal(prefix, disabled.CommandText);
        Assert.Equal(3, Assert.IsType<int>(Assert.Single(Assert.IsType<SqlParam[]>(enabled.Parameters)).Value));
        Assert.Empty(Assert.IsType<SqlParam[]>(disabled.Parameters));
    }
}
