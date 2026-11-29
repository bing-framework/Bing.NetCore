using Bing.Data.Sql;
using Bing.Data.Sql.Builders;
using Bing.Data.Sql.Builders.Core;
using Bing.Data.Sql.Builders.Params;
using Bing.Data.Sql.Metadata;
using Bing.Data;
using Microsoft.Data.Sqlite;
using System.Reflection;
using Xunit;

namespace Bing.Data.Sql.Generators.Tests;

public sealed partial class SqlQueryGeneratorTest
{
    /// <summary>左连接选项和聚合投影保留生成桥接语义。</summary>
    [Fact]
    public void OptionalLeftJoin_AggregateAndOptions_ShouldUseGeneratedBridge()
    {
        const string source = """
            using System.Collections.Generic;
            using Bing.Data.Sql;
            public sealed class AggregateOwner { public int Id { get; set; } }
            public sealed class AggregateItem { public int OwnerId { get; set; } }
            public sealed class AggregateResult { public long Count { get; set; } }
            public static class AggregateJoinConsumer {
                public static List<AggregateResult> Load(ISqlQueryPlanExecutor executor, ISqlBuilder builder, int value, SqlJoinOptions options) =>
                    SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<AggregateOwner>("o")
                        .LeftJoinIf<AggregateOwner, AggregateItem>(true, (owner, item) => owner.Id == item.OwnerId, options)
                        .Where<AggregateOwner, int>(owner => owner.Id, value, alias: "o")
                        .Select<AggregateOwner>(owner => new { Count = SqlFn.Count(owner.Id) }, "o").ToList<AggregateResult>();
            }
            """;
        var result = RunGenerator(source);
        AssertNoCompilationErrors(result);
        Assert.DoesNotContain("SqlGeneratedQueryTemplate.Apply(source, Template_", result.GeneratedSource);
        var method = LoadGeneratedAssembly(result).GetType("AggregateJoinConsumer")!.GetMethod("Load")!;
        var services = SqlBuilderServices.CreateDefault();
        SqlQueryPlan Execute(int value, SqlJoinOptions options)
        {
            var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CapturingPlanExecutor>();
            method.Invoke(null, new object[] { executor, new SqliteBuilder(services), value, options });
            return Assert.IsType<SqlQueryPlan>(((CapturingPlanExecutor)executor).Plan);
        }
        var options = new SqlJoinOptions { LeftAlias = "o", RightAlias = "i" };
        var first = Execute(3, options);
        var same = Execute(9, options);
        var other = Execute(3, new SqlJoinOptions { LeftAlias = "o", RightAlias = "j" });
        Assert.Equal("Select Count(`o`.`Id`) As `Count` \r\nFrom `AggregateOwner` As `o` \r\nLeft Join `AggregateItem` As `i` On `o`.`Id`=`i`.`OwnerId` \r\nWhere `o`.`Id`=@_p_0", first.CommandText);
        Assert.Equal("Select Count(`o`.`Id`) As `Count` \r\nFrom `AggregateOwner` As `o` \r\nLeft Join `AggregateItem` As `j` On `o`.`Id`=`j`.`OwnerId` \r\nWhere `o`.`Id`=@_p_0", other.CommandText);
        Assert.Equal(first.CommandText, same.CommandText);
        Assert.Equal(9, Assert.Single(Assert.IsType<SqlParam[]>(same.Parameters)).Value);
    }

    /// <summary>多次连接、右侧投影及默认投影不进入单连接模板。</summary>
    [Fact]
    public void OptionalJoin_UnsupportedShapes_ShouldUseGeneratedBridge()
    {
        const string source = """
            using Bing.Data.Sql;
            public sealed class FallbackOwner { public int Id { get; set; } }
            public sealed class FallbackItem { public int OwnerId { get; set; } }
            public sealed class FallbackTag { public int OwnerId { get; set; } }
            public static class FallbackJoinConsumer {
                public static string Multiple(ISqlQueryPlanExecutor executor, ISqlBuilder builder, int value) =>
                    SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<FallbackOwner>("o")
                        .JoinIf<FallbackOwner, FallbackItem>(true, (o, i) => o.Id == i.OwnerId, "i")
                        .JoinIf<FallbackOwner, FallbackTag>(true, (o, t) => o.Id == t.OwnerId, "t")
                        .Where<FallbackOwner, int>(o => o.Id, value, alias: "o")
                        .Select<FallbackOwner>(o => o.Id, "o").ToSql();
                public static string RightProjection(ISqlQueryPlanExecutor executor, ISqlBuilder builder, int value) =>
                    SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<FallbackOwner>("o")
                        .JoinIf<FallbackOwner, FallbackItem>(true, (o, i) => o.Id == i.OwnerId, "i")
                        .Where<FallbackOwner, int>(o => o.Id, value, alias: "o")
                        .Select<FallbackItem>(i => i.OwnerId, "i").ToSql();
                public static string DefaultProjection(ISqlQueryPlanExecutor executor, ISqlBuilder builder, int value) =>
                    SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<FallbackOwner>("o")
                        .JoinIf<FallbackOwner, FallbackItem>(true, (o, i) => o.Id == i.OwnerId, "i")
                        .Where<FallbackOwner, int>(o => o.Id, value, alias: "o")
                        .Select<FallbackOwner>(o => o.Id, "o").SelectAll().ToSql();
            }
            """;
        var result = RunGenerator(source);
        AssertNoCompilationErrors(result);
        Assert.DoesNotContain("SqlGeneratedQueryTemplate.Apply(source, Template_", result.GeneratedSource);
        Assert.Contains("SqlGeneratedQueryBridge.Join", result.GeneratedSource);
    }

    /// <summary>可选连接关闭时不引入右侧来源，开启时保留别名并绑定当前参数。</summary>
    [Fact]
    public void OptionalJoin_ShouldRespectConditionAndAlias()
    {
        const string source = """
            using System.Collections.Generic;
            using Bing.Data.Sql;
            public sealed class JoinOwner { public int Id { get; set; } }
            public sealed class JoinItem { public int OwnerId { get; set; } }
            public static class OptionalJoinConsumer {
                public static List<JoinOwner> Load(ISqlQueryPlanExecutor executor, ISqlBuilder builder, bool enabled, int id, string alias) =>
                    SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<JoinOwner>("o")
                        .JoinIf<JoinOwner, JoinItem>(enabled, (owner, item) => owner.Id == item.OwnerId, alias)
                        .WhereIf<JoinOwner, int>(true, id, (owner, value) => owner.Id >= value && owner.Id == value, "o")
                        .Select<JoinOwner>(owner => owner.Id, "o").ToList<JoinOwner>();
            }
            """;
        var options = new TestAnalyzerConfigOptionsProvider(new Dictionary<string, string>
            { ["build_property.BingSqlAotStrict"] = "true" });
        var result = RunGenerator(source, analyzerConfigOptionsProvider: options);
        AssertNoCompilationErrors(result);
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Id is "BINGSQLG001" or "BINGSQLG002");
        Assert.DoesNotContain("SqlGeneratedQueryTemplate.Apply(source, Template_", result.GeneratedSource);
        var consumer = LoadGeneratedAssembly(result).GetType("OptionalJoinConsumer")!;
        var services = SqlBuilderServices.CreateDefault();
        SqlQueryPlan Execute(bool enabled, int id, string alias = "i", SqlBuilderServices requestServices = null)
        {
            var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CapturingPlanExecutor>();
            consumer.GetMethod("Load")!.Invoke(null, new object[] { executor, new SqliteBuilder(requestServices ?? services), enabled, id, alias });
            return Assert.IsType<SqlQueryPlan>(((CapturingPlanExecutor)executor).Plan);
        }
        var off = Execute(false, 2);
        var on = Execute(true, 3);
        var again = Execute(true, 7);
        Assert.Equal("Select `o`.`Id` \r\nFrom `JoinOwner` As `o` \r\nWhere `o`.`Id`>=@_p_0 And `o`.`Id`=@_p_1", off.CommandText);
        Assert.Equal("Select `o`.`Id` \r\nFrom `JoinOwner` As `o` \r\nJoin `JoinItem` As `i` On `o`.`Id`=`i`.`OwnerId` \r\nWhere `o`.`Id`>=@_p_0 And `o`.`Id`=@_p_1", on.CommandText);
        Assert.Equal(new object[] { 2, 2 }, Assert.IsType<SqlParam[]>(off.Parameters).Select(p => p.Value));
        Assert.Equal(new object[] { 3, 3 }, Assert.IsType<SqlParam[]>(on.Parameters).Select(p => p.Value));
        Assert.Equal(on.CommandText, again.CommandText);
        Assert.Equal(new object[] { 7, 7 }, Assert.IsType<SqlParam[]>(again.Parameters).Select(p => p.Value));
        var otherAlias = Execute(true, 3, "other");
        Assert.Equal("Select `o`.`Id` \r\nFrom `JoinOwner` As `o` \r\nJoin `JoinItem` As `other` On `o`.`Id`=`other`.`OwnerId` \r\nWhere `o`.`Id`>=@_p_0 And `o`.`Id`=@_p_1", otherAlias.CommandText);
        var automaticAlias = Execute(true, 3, null);
        Assert.Equal("Select `o`.`Id` \r\nFrom `JoinOwner` As `o` \r\nJoin `JoinItem` As `item` On `o`.`Id`=`item`.`OwnerId` \r\nWhere `o`.`Id`>=@_p_0 And `o`.`Id`=@_p_1", automaticAlias.CommandText);
        Assert.Equal(automaticAlias.CommandText, Execute(true, 4, null).CommandText);
        Assert.Equal(on.CommandText, Execute(true, 9).CommandText);
        Parallel.For(0, 32, value =>
        {
            var plan = Execute(true, value);
            Assert.Equal(on.CommandText, plan.CommandText);
            Assert.Equal(new object[] { value, value }, Assert.IsType<SqlParam[]>(plan.Parameters).Select(p => p.Value));
        });

        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE JoinOwner (Id INTEGER); CREATE TABLE JoinItem (OwnerId INTEGER); INSERT INTO JoinOwner VALUES (2), (3); INSERT INTO JoinItem VALUES (3);";
        command.ExecuteNonQuery();
        command.CommandText = on.CommandText;
        foreach (var parameter in Assert.IsType<SqlParam[]>(on.Parameters))
            command.Parameters.AddWithValue(parameter.Name, parameter.Value);
        Assert.Equal(3L, command.ExecuteScalar());

        var resolver = new OptionalJoinMappingResolver(services.EntityMappingResolver);
        var mappedServices = new SqlBuilderServices(entityMappingResolver: resolver);
        var firstMapping = Execute(true, 3, requestServices: mappedServices);
        resolver.Alternate = true;
        var secondMapping = Execute(true, 7, requestServices: mappedServices);
        Assert.Equal("Select `o`.`Id` \r\nFrom `JoinOwner` As `o` \r\nJoin `AlternateJoinItem` As `i` On `o`.`Id`=`i`.`OwnerId` \r\nWhere `o`.`Id`>=@_p_0 And `o`.`Id`=@_p_1", secondMapping.CommandText);
        Assert.Equal(new object[] { 7, 7 }, Assert.IsType<SqlParam[]>(secondMapping.Parameters).Select(p => p.Value));
        resolver.Alternate = false;
        Assert.Equal(firstMapping.CommandText, Execute(true, 9, requestServices: mappedServices).CommandText);
    }

    private sealed class OptionalJoinMappingResolver(IEntityMappingResolver inner) : IEntityMappingResolver
    {
        private EntityMappingMetadata _alternate;
        internal bool Alternate { get; set; }
        public EntityDescriptor GetDescriptor(Type entityType) => inner.GetDescriptor(entityType);
        public EntityMappingMetadata Resolve(Type entityType, DatabaseContext databaseContext)
        {
            var mapping = inner.Resolve(entityType, databaseContext);
            if (!Alternate || entityType.Name != "JoinItem") return mapping;
            return _alternate ??= new EntityMappingMetadata
            {
                EntityType = mapping.EntityType, Model = mapping.Model, MappingProfile = mapping.MappingProfile,
                Table = mapping.Table with { TableName = "AlternateJoinItem" }, TableRouteKey = mapping.TableRouteKey,
                Columns = mapping.Columns
            };
        }
    }
}
