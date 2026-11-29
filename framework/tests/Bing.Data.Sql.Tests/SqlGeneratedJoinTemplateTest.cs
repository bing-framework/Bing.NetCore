using System.ComponentModel.DataAnnotations.Schema;
using Bing.Data.Enums;
using Bing.Data.Sql.Builders;
using Bing.Data.Sql.Builders.Conditions;
using Bing.Data.Sql.Builders.Core;
using Bing.Data.Sql.Builders.Params;
using Bing.Data.Sql.Metadata;
using Moq;

namespace Bing.Data.Sql.Tests;

/// <summary>开启的单连接结构缓存和绑定时序合同。</summary>
public sealed class SqlGeneratedJoinTemplateTest
{
    private static readonly Type[] Types = { typeof(Owner) };
    private static readonly string[] Names = { "o" };
    private static readonly SqlGeneratedColumn Id = new(0, "Id", null, typeof(int));

    private static SqlGeneratedQueryTemplate Template(Action onBind = null) => new(new[]
    {
        new SqlGeneratedQueryTemplate.Operation((query, args) =>
        {
            onBind?.Invoke();
            SqlGeneratedQueryBridge.Compare(query, false, Types, Names, null, Id, null, Operator.Equal, args[0]);
        }, args => args[0], _ => Operator.Equal, 0)
    });

    private static SqlLambdaQuery Joined(SqlBuilderServices services, SqlGeneratedQueryTemplate template, int value,
        bool left = false, string rightAlias = "i", string rightMember = "OwnerId", ISqlBuilder builder = null,
        string schema = null)
    {
        var query = SqlQueryRuntimeFactory.CreateLambdaQuery(new Mock<ISqlQueryPlanExecutor>().Object,
            builder ?? new SqliteBuilder(services)).From<Owner>("o");
        SqlGeneratedQueryBridge.Join(query, left, typeof(Owner), typeof(Item), "o", "i", "Id", rightMember,
            new SqlJoinOptions { LeftAlias = "o", RightAlias = rightAlias, Schema = schema });
        SqlGeneratedQueryTemplate.Apply(query, template, 0, new object[] { value });
        return query;
    }

    private static string Expected(string join = "Join", string alias = "i", string member = "OwnerId") =>
        $"Select * \r\nFrom `JoinOwners` As `o` \r\n{join} `JoinItems` As `{alias}` On `o`.`Id`=`{alias}`.`{member}` \r\nWhere `o`.`Id`=@_p_0";

    /// <summary>每个请求绑定一次，右表别名、连接类型和 On 成员分别隔离结构。</summary>
    [Fact]
    public void JoinedShape_BindsEveryRequest_AndSeparatesJoinIdentity()
    {
        var bindings = 0;
        var template = Template(() => bindings++);
        var services = SqlBuilderServices.CreateDefault();
        var cold = Joined(services, template, 2);
        var hot = Joined(services, template, 3);
        Assert.NotNull(cold.GeneratedCore.TemplateState);
        Assert.NotNull(hot.GeneratedCore.TemplateState);
        Assert.True(cold.GeneratedCore.TemplateState.IsCurrent);
        Assert.True(hot.GeneratedCore.TemplateState.IsCurrent);
        Assert.Equal(Expected(), cold.ToSql());
        Assert.Same(cold.ToSql(), hot.ToSql());
        Assert.Equal(2, bindings);
        Assert.Equal(1, template.CompiledShapeCount);
        Assert.True(hot.GeneratedCore.TemplateState.TryPrepare(typeof(void), out var snapshot, out _));
        Assert.Equal(3, Assert.Single(snapshot.Parameters).Value);

        Assert.Equal(Expected(alias: "other"), Joined(services, template, 4, rightAlias: "other").ToSql());
        Assert.Equal(Expected("Left Join"), Joined(services, template, 5, left: true).ToSql());
        Assert.Equal(Expected(member: "OtherOwnerId"), Joined(services, template, 6, rightMember: "OtherOwnerId").ToSql());
        Assert.Equal(4, template.CompiledShapeCount);
        Assert.Equal(5, bindings);
    }

    /// <summary>右表聚合投影和排序回退原路径，避免热缓存错用根表校验。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void JoinedShape_WhenRightAggregateIsRequested_UsesBridgeWithoutStaleValidation(bool aggregateInOrder)
    {
        var services = SqlBuilderServices.CreateDefault();
        var template = new SqlGeneratedQueryTemplate(new[]
        {
            new SqlGeneratedQueryTemplate.Operation((q, args) =>
                SqlGeneratedQueryBridge.Compare(q, false, Types, Names, null, Id, null, Operator.Equal, args[0]),
                args => args[0], _ => Operator.Equal, 0),
            new SqlGeneratedQueryTemplate.Operation((q, _) => SqlGeneratedQueryBridge.Project(q, aggregateInOrder ? "OrderBy" : "Select",
                new[] { typeof(Owner), typeof(Item) }, new[] { "o", "i" }, null,
                new[] { new SqlGeneratedColumn(1, "OwnerId", aggregateInOrder ? null : "Total", typeof(long), SqlAggregateFunction.Count) }))
        });
        SqlLambdaQuery Query(int value)
        {
            var query = SqlQueryRuntimeFactory.CreateLambdaQuery(new Mock<ISqlQueryPlanExecutor>().Object,
                new SqliteBuilder(services)).From<Owner>("o");
            SqlGeneratedQueryBridge.Join(query, false, typeof(Owner), typeof(Item), "o", "i", "Id", "OwnerId", "i", null);
            SqlGeneratedQueryTemplate.Apply(query, template, 0, new object[] { value });
            SqlGeneratedQueryTemplate.Apply(query, template, 1, Array.Empty<object>());
            return query;
        }
        var expected = aggregateInOrder
            ? "Select * \r\nFrom `JoinOwners` As `o` \r\nJoin `JoinItems` As `i` On `o`.`Id`=`i`.`OwnerId` \r\nWhere `o`.`Id`=@_p_0 \r\nOrder By Count(`i`.`OwnerId`)"
            : "Select Count(`i`.`OwnerId`) As `Total` \r\nFrom `JoinOwners` As `o` \r\nJoin `JoinItems` As `i` On `o`.`Id`=`i`.`OwnerId` \r\nWhere `o`.`Id`=@_p_0";
        var first = Query(2);
        Assert.Equal(expected, first.ToSql());
        Assert.Equal(expected, Query(3).ToSql());
        Assert.Equal(expected, first.ToSql());
        Assert.Equal(0, template.CompiledShapeCount);
    }

    /// <summary>验证多个 Provider 的完整 SQL 与当前值。</summary>
    [Theory]
    [InlineData("sqlite", "`", "`")]
    [InlineData("mysql", "`", "`")]
    [InlineData("postgresql", "\"", "\"")]
    [InlineData("sqlserver", "[", "]")]
    public void JoinedShape_ProviderSqlAndCurrentValues(string provider, string open, string close)
    {
        var services = SqlBuilderServices.CreateDefault();
        var template = Template();
        ISqlBuilder Builder() => provider switch
        {
            "mysql" => new MySqlBuilder(services),
            "postgresql" => new PostgreSqlBuilder(services),
            "sqlserver" => new SqlServerBuilder(services),
            _ => new SqliteBuilder(services)
        };
        string Q(string name) => open + name + close;
        var sql = $"Select * \r\nFrom {Q("JoinOwners")} As {Q("o")} \r\nJoin {Q("JoinItems")} As {Q("i")} On {Q("o")}.{Q("Id")}={Q("i")}.{Q("OwnerId")} \r\nWhere {Q("o")}.{Q("Id")}=@_p_0";
        var cold = Joined(services, template, 2, builder: Builder());
        var hot = Joined(services, template, 3, builder: Builder());
        Assert.Equal(sql, cold.ToSql());
        Assert.Same(cold.ToSql(), hot.ToSql());
        Assert.True(hot.GeneratedCore.TemplateState.TryPrepare(typeof(void), out var snapshot, out _));
        Assert.Equal(3, Assert.Single(snapshot.Parameters).Value);
        Assert.Equal(1, template.CompiledShapeCount);
    }

    /// <summary>持有的连接项追加无参数条件后，不能复用先前的 SQL。</summary>
    [Fact]
    public void JoinedShape_WhenRetainedOnChanges_DiscardsSnapshot()
    {
        var services = SqlBuilderServices.CreateDefault();
        var template = Template();
        var builder = new SqliteBuilder(services);
        var query = Joined(services, template, 3, builder: builder);
        var join = ((ISqlQueryClauseAccessor)builder).JoinClause.Find(typeof(Item));
        Assert.NotNull(join);
        Assert.Equal(Expected(), query.ToSql());
        Assert.Equal(1, template.CompiledShapeCount);
        join.On(new SqlCondition("`i`.`OwnerId`>0"));
        Assert.Equal("Select * \r\nFrom `JoinOwners` As `o` \r\nJoin `JoinItems` As `i` On `o`.`Id`=`i`.`OwnerId` And `i`.`OwnerId`>0 \r\nWhere `o`.`Id`=@_p_0", query.ToSql());
        Assert.Equal(1, template.CompiledShapeCount);
        Assert.Equal(3, Assert.Single(((IAdvancedParameterManager)builder.ParameterManager).GetSqlParams()).Value.Value);
    }

    /// <summary>右表列映射改变后，即使复用同一查询，也必须按当前映射重新编译。</summary>
    [Fact]
    public void JoinedShape_WhenRightColumnMappingChanges_RecompilesAndRestores()
    {
        var defaults = SqlBuilderServices.CreateDefault().EntityMappingResolver;
        var original = defaults.Resolve(typeof(Item), null);
        var columns = original.Columns.ToDictionary(pair => pair.Key, pair => pair.Value);
        columns[nameof(Item.OwnerId)] = new ColumnMappingMetadata { PropertyName = nameof(Item.OwnerId),
            ColumnName = "owner_key", Column = new ColumnIdentifier("owner_key"), ClrType = typeof(int) };
        var mapped = new EntityMappingMetadata { EntityType = typeof(Item), Model = original.Model,
            Table = original.Table, Columns = columns };
        var current = original;
        var resolver = new Mock<IEntityMappingResolver>();
        resolver.Setup(value => value.Resolve(It.IsAny<Type>(), It.IsAny<DatabaseContext>()))
            .Returns((Type type, DatabaseContext context) => type == typeof(Item) ? current : defaults.Resolve(type, context));
        var services = new SqlBuilderServices(entityMappingResolver: resolver.Object);
        var template = Template();
        var query = Joined(services, template, 2);
        var first = query.ToSql();
        Assert.Equal(Expected(), first);
        current = mapped;
        Assert.Equal(Expected(member: "owner_key"), query.ToSql());
        Assert.Equal(2, template.CompiledShapeCount);
        Assert.Equal(Expected(member: "owner_key"), Joined(services, template, 3).ToSql());
        Assert.Equal(2, template.CompiledShapeCount);
        current = original;
        Assert.Same(first, query.ToSql());
        Assert.Equal(2, template.CompiledShapeCount);
    }

    /// <summary>同一查询的根表列映射改变时，On 和 Where 均使用当前映射。</summary>
    [Fact]
    public void JoinedShape_WhenRootColumnMappingChanges_RecompilesAndRestores()
    {
        var defaults = SqlBuilderServices.CreateDefault().EntityMappingResolver;
        var original = defaults.Resolve(typeof(Owner), null);
        var columns = original.Columns.ToDictionary(pair => pair.Key, pair => pair.Value);
        columns[nameof(Owner.Id)] = new ColumnMappingMetadata { PropertyName = nameof(Owner.Id),
            ColumnName = "owner_key", Column = new ColumnIdentifier("owner_key"), ClrType = typeof(int) };
        var mapped = new EntityMappingMetadata { EntityType = typeof(Owner), Model = original.Model,
            Table = original.Table, Columns = columns };
        var current = original;
        var resolver = new Mock<IEntityMappingResolver>();
        resolver.Setup(value => value.Resolve(It.IsAny<Type>(), It.IsAny<DatabaseContext>()))
            .Returns((Type type, DatabaseContext context) => type == typeof(Owner) ? current : defaults.Resolve(type, context));
        var services = new SqlBuilderServices(entityMappingResolver: resolver.Object);
        var template = Template();
        var query = Joined(services, template, 2);
        var first = query.ToSql();
        Assert.Equal(Expected(), first);
        current = mapped;
        Assert.Equal(Expected().Replace("`o`.`Id`", "`o`.`owner_key`"), query.ToSql());
        Assert.Equal(2, template.CompiledShapeCount);
        current = original;
        Assert.Same(first, query.ToSql());
        Assert.Equal(2, template.CompiledShapeCount);
    }

    /// <summary>已命中的连接右表仍按当前数据库能力重新验证。</summary>
    [Fact]
    public void JoinedShape_WhenRightTableCapabilitiesChange_ValidatesOnEveryUse()
    {
        var capabilities = new SqlObjectNameCapabilities { SupportsSchema = true, MaximumNameParts = 2 };
        var provider = new Mock<ISqlObjectNameCapabilityProvider>();
        provider.Setup(value => value.GetCapabilities(It.IsAny<DatabaseType?>())).Returns(() => capabilities);
        var services = new SqlBuilderServices(tableReferenceValidator: new DefaultSqlTableReferenceValidator(provider.Object));
        var template = Template();
        var first = Joined(services, template, 2, builder: new SqlServerBuilder(services), schema: "sales");
        var second = Joined(services, template, 3, builder: new SqlServerBuilder(services), schema: "sales");
        var sql = first.ToSql();
        Assert.Equal("Select * \r\nFrom [JoinOwners] As [o] \r\nJoin [sales].[JoinItems] As [i] On [o].[Id]=[i].[OwnerId] \r\nWhere [o].[Id]=@_p_0", sql);
        Assert.Same(sql, second.ToSql());
        capabilities = new SqlObjectNameCapabilities { MaximumNameParts = 1 };
        Assert.Throws<NotSupportedException>(() => first.ToSql());
        Assert.Throws<NotSupportedException>(() => second.ToSql());
        Assert.Throws<NotSupportedException>(() => Joined(services, template, 4, builder: new SqlServerBuilder(services), schema: "sales").ToSql());
        capabilities = new SqlObjectNameCapabilities { SupportsSchema = true, MaximumNameParts = 2 };
        Assert.Same(sql, first.ToSql());
        Assert.Equal(1, template.CompiledShapeCount);
    }

    /// <summary>复合 On 条件仍通过现有桥接路径，不进入单等值连接缓存。</summary>
    [Fact]
    public void JoinedShape_WhenOnIsCompound_UsesBridge()
    {
        var services = SqlBuilderServices.CreateDefault();
        var template = Template();
        var builder = new SqliteBuilder(services);
        var query = SqlQueryRuntimeFactory.CreateLambdaQuery(new Mock<ISqlQueryPlanExecutor>().Object, builder).From<Owner>("o");
        SqlGeneratedQueryBridge.Join(query, false, typeof(Owner), typeof(Item), "o", "i", "Id", "OwnerId", "i", null);
        ((ISqlQueryClauseAccessor)builder).JoinClause.Find(typeof(Item)).On(new SqlCondition("`i`.`OwnerId`>0"));
        SqlGeneratedQueryTemplate.Apply(query, template, 0, new object[] { 3 });
        Assert.Null(query.GeneratedCore.TemplateState);
        Assert.Equal("Select * \r\nFrom `JoinOwners` As `o` \r\nJoin `JoinItems` As `i` On `o`.`Id`=`i`.`OwnerId` And `i`.`OwnerId`>0 \r\nWhere `o`.`Id`=@_p_0", query.ToSql());
        Assert.Equal(0, template.CompiledShapeCount);
    }

    /// <summary>右表预过滤在绑定前拒绝模板，在缓存后使已持有的结构失效。</summary>
    [Fact]
    public void JoinedShape_WhenRightSourceIsFiltered_UsesBridgeAndInvalidatesSnapshot()
    {
        var services = SqlBuilderServices.CreateDefault();
        var template = Template();
        var builder = new SqliteBuilder(services);
        var query = Joined(services, template, 3, builder: builder);
        Assert.Equal(Expected(), query.ToSql());
        ((JoinItem)((ISqlQueryClauseAccessor)builder).JoinClause.Find(typeof(Item)))
            .AddSourceFilter(new SqlCondition("`i`.`OwnerId`>0"));
        const string filteredSql = "Select * \r\nFrom `JoinOwners` As `o` \r\nJoin (Select * From `JoinItems` As `i` Where `i`.`OwnerId`>0) As `i` On `o`.`Id`=`i`.`OwnerId` \r\nWhere `o`.`Id`=@_p_0";
        Assert.Equal(filteredSql, query.ToSql());
        Assert.Equal(3, Assert.Single(((IAdvancedParameterManager)builder.ParameterManager).GetSqlParams()).Value.Value);

        var otherBuilder = new SqliteBuilder(services);
        var other = SqlQueryRuntimeFactory.CreateLambdaQuery(new Mock<ISqlQueryPlanExecutor>().Object, otherBuilder)
            .From<Owner>("o");
        SqlGeneratedQueryBridge.Join(other, false, typeof(Owner), typeof(Item), "o", "i", "Id", "OwnerId", "i", null);
        ((JoinItem)((ISqlQueryClauseAccessor)otherBuilder).JoinClause.Find(typeof(Item)))
            .AddSourceFilter(new SqlCondition("`i`.`OwnerId`>0"));
        SqlGeneratedQueryTemplate.Apply(other, template, 0, new object[] { 4 });
        Assert.Null(other.GeneratedCore.TemplateState);
        Assert.Equal(filteredSql, other.ToSql());
        Assert.Equal(4, Assert.Single(((IAdvancedParameterManager)otherBuilder.ParameterManager).GetSqlParams()).Value.Value);
        Assert.Equal(1, template.CompiledShapeCount);
    }

    /// <summary>转换器成功重入时保留嵌套修改，且不缓存旧结构。</summary>
    [Fact]
    public void JoinedShape_WhenBindingReenters_PreservesNestedMutation()
    {
        SqlLambdaQuery query = null;
        var entered = false;
        var selector = new Mock<IFieldValueConverterSelector>();
        selector.Setup(x => x.ConvertToProvider(It.IsAny<object>(), It.IsAny<ColumnMappingMetadata>(), It.IsAny<DatabaseContext>()))
            .Returns((object value, ColumnMappingMetadata _, DatabaseContext _) =>
            {
                if (!entered)
                {
                    entered = true;
                    SqlGeneratedQueryBridge.Compare(query, false, Types, Names, null, Id, null, Operator.Greater, 1);
                    _ = query.Clone().ToSql();
                }
                return value;
            });
        var services = new SqlBuilderServices(parameterFactory: new DefaultSqlParameterFactory(selector.Object));
        var builder = new SqliteBuilder(services);
        var template = Template();
        query = SqlQueryRuntimeFactory.CreateLambdaQuery(new Mock<ISqlQueryPlanExecutor>().Object, builder).From<Owner>("o");
        SqlGeneratedQueryBridge.Join(query, false, typeof(Owner), typeof(Item), "o", "i", "Id", "OwnerId", "i", null);
        SqlGeneratedQueryTemplate.Apply(query, template, 0, new object[] { 2 });
        Assert.True(entered);
        Assert.Equal("Select * \r\nFrom `JoinOwners` As `o` \r\nJoin `JoinItems` As `i` On `o`.`Id`=`i`.`OwnerId` \r\nWhere `o`.`Id`>@_p_1 And `o`.`Id`=@_p_0", query.ToSql());
        Assert.Equal(new object[] { 1, 2 }, ((IAdvancedParameterManager)builder.ParameterManager).GetSqlParams().Values.Select(p => p.Value));
        Assert.Equal(0, template.CompiledShapeCount);
    }

    /// <summary>连接已经绑定时，重入克隆和嵌套失败仍回滚参数并允许重试。</summary>
    [Fact]
    public void JoinedShape_WhenNestedBindingFails_RollsBackAndRetries()
    {
        SqlLambdaQuery query = null;
        var fail = true;
        var entered = false;
        var templateBindingObserved = false;
        var selector = new Mock<IFieldValueConverterSelector>();
        selector.Setup(x => x.ConvertToProvider(It.IsAny<object>(), It.IsAny<ColumnMappingMetadata>(), It.IsAny<DatabaseContext>()))
            .Returns((object value, ColumnMappingMetadata _, DatabaseContext _) =>
            {
                templateBindingObserved |= query.GeneratedCore.TemplateBindingActive;
                if (fail && !entered)
                {
                    entered = true;
                    SqlGeneratedQueryBridge.Compare(query, false, Types, Names, null, Id, null, Operator.Greater, 1);
                    _ = query.Clone().ToSql();
                    throw new InvalidOperationException("conversion failed");
                }
                return value;
            });
        var services = new SqlBuilderServices(parameterFactory: new DefaultSqlParameterFactory(selector.Object));
        var builder = new SqliteBuilder(services);
        var template = Template();
        query = SqlQueryRuntimeFactory.CreateLambdaQuery(new Mock<ISqlQueryPlanExecutor>().Object, builder).From<Owner>("o");
        SqlGeneratedQueryBridge.Join(query, false, typeof(Owner), typeof(Item), "o", "i", "Id", "OwnerId", "i", null);
        var error = Assert.Throws<InvalidOperationException>(() => SqlGeneratedQueryTemplate.Apply(query, template, 0, new object[] { 2 }));
        Assert.Equal("conversion failed", error.Message);
        Assert.True(templateBindingObserved);
        Assert.Equal("Select * \r\nFrom `JoinOwners` As `o` \r\nJoin `JoinItems` As `i` On `o`.`Id`=`i`.`OwnerId`", query.ToSql());
        Assert.Equal(0, builder.ParameterManager.Count);
        fail = false;
        SqlGeneratedQueryTemplate.Apply(query, template, 0, new object[] { 2 });
        Assert.Equal(Expected(), query.ToSql());
        Assert.Equal(2, Assert.Single(((IAdvancedParameterManager)builder.ParameterManager).GetSqlParams()).Value.Value);
    }

    [Table("JoinOwners")]
    private sealed class Owner { public int Id { get; set; } }

    [Table("JoinItems")]
    private sealed class Item { public int OwnerId { get; set; } public int OtherOwnerId { get; set; } }
}
