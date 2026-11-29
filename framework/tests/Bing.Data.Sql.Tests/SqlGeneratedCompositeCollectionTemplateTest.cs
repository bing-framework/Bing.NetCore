using System.Collections;
using System.ComponentModel.DataAnnotations.Schema;
using System.Runtime.CompilerServices;
using Bing.Data.Sql.Builders;
using Bing.Data.Sql.Builders.Core;
using Bing.Data.Sql.Builders.Params;
using Bing.Data.Sql.Configs;
using Bing.Data.Sql.Metadata;
using Moq;

namespace Bing.Data.Sql.Tests;

/// <summary>复合集合模板的结构缓存、原子绑定及请求隔离合同。</summary>
public sealed class SqlGeneratedCompositeCollectionTemplateTest
{
    private static readonly Type[] Types = { typeof(Row) };
    private static readonly string[] Names = { "r" };
    private static readonly SqlGeneratedColumn Id = new(0, nameof(Row.Id), null, typeof(int));
    private static readonly SqlGeneratedColumn Group = new(0, nameof(Row.GroupId), null, typeof(int?));
    private static readonly SqlGeneratedColumn Name = new(0, nameof(Row.Name), null, typeof(string));

    private static SqlGeneratedQueryTemplate Template(bool scalarFirst = false, Action valuesRead = null)
    {
        var collection = SqlGeneratedPredicate.CompareParameter(Group, Operator.In, 0);
        var scalar = SqlGeneratedPredicate.CompareParameter(Name, Operator.Equal, 1);
        var predicate = scalarFirst ? SqlGeneratedPredicate.Or(scalar, collection) : SqlGeneratedPredicate.And(collection, scalar);
        return new SqlGeneratedQueryTemplate(new[]
        {
            new SqlGeneratedQueryTemplate.Operation((q, a, values) =>
            {
                if ((bool)a[0]) SqlGeneratedQueryBridge.WherePredicate(q, Types, Names, new[] { (string)a[2] }, predicate, values);
            }, a =>
            {
                valuesRead?.Invoke();
                var tuple = ((IEnumerable<int?> ids, string name))a[1];
                return new object[] { tuple.ids, tuple.name };
            }, _ => scalarFirst ? Operator.Equal : Operator.In, 1, 0,
                scalarFirst ? new[] { Operator.Equal, Operator.In } : new[] { Operator.In, Operator.Equal }, true),
            new SqlGeneratedQueryTemplate.Operation((q, a) =>
                SqlGeneratedQueryBridge.Project(q, "Select", Types, Names, new[] { (string)a[0] }, new[] { Id }))
        }, true);
    }

    private static SqlLambdaQuery Query(SqlGeneratedQueryTemplate template, SqlBuilderServices services,
        bool enabled, IEnumerable<int?> ids, string name, string alias = "r", SqliteBuilder builder = null)
    {
        var query = SqlQueryRuntimeFactory.CreateLambdaQuery(new Mock<ISqlQueryPlanExecutor>().Object,
            builder ?? new SqliteBuilder(services)).From<Row>(alias);
        SqlGeneratedQueryTemplate.Apply(query, template, 0, new object[] { enabled, (ids, name), alias });
        SqlGeneratedQueryTemplate.Apply(query, template, 1, new object[] { alias });
        return query;
    }

    private static object[] Values(SqlLambdaQuery query) =>
        ((IAdvancedParameterManager)((SqlBuilderBase)query.GeneratedCore.ReadBuilder).ParameterManager)
            .GetSqlParams().Values.Select(parameter => parameter.Value).ToArray();

    /// <summary>集合长度、标量空值及开关决定结构，冷热点各自只绑定本次值。</summary>
    [Fact]
    public void CollectionSlots_CompilePerLengthNullAndEnabledShape()
    {
        var reads = 0;
        var template = Template(valuesRead: () => reads++);
        var services = SqlBuilderServices.CreateDefault();
        var first = Query(template, services, true, new int?[] { 1, 2 }, "a");
        var warm = Query(template, services, true, new int?[] { 3, 4 }, "b");
        var empty = Query(template, services, true, Array.Empty<int?>(), "a");
        var scalarNull = Query(template, services, true, new int?[] { 1, 2 }, null);
        var disabled = Query(template, services, false, null, null);
        Assert.Equal(4, reads);
        const string prefix = "Select `r`.`Id` \r\nFrom `CompositeRows` As `r`";
        var sql = first.ToSql();
        Assert.Equal(prefix + " \r\nWhere `r`.`GroupId` In (@_p_0,@_p_1) And `r`.`Name`=@_p_2", sql);
        Assert.Same(sql, warm.ToSql());
        Assert.Equal(prefix + " \r\nWhere 1 = 0 And `r`.`Name`=@_p_0", empty.ToSql());
        Assert.Equal(prefix + " \r\nWhere `r`.`GroupId` In (@_p_0,@_p_1) And `r`.`Name` Is Null", scalarNull.ToSql());
        Assert.Equal(prefix, disabled.ToSql());
        Assert.Equal(new object[] { 3, 4, "b" }, Values(warm));
        Assert.Equal(4, template.CompiledShapeCount);
        Assert.Equal(4, reads);
    }

    /// <summary>集合无论冷热都只枚举一次，原数组之后变化不会改写已绑定参数。</summary>
    [Fact]
    public void CollectionSlots_EnumerateOncePerBinding_AndKeepCurrentValues()
    {
        var template = Template();
        var services = SqlBuilderServices.CreateDefault();
        var firstSequence = new CountingSequence(new int?[] { 1, null, 1 });
        var secondSequence = new CountingSequence(new int?[] { 3, null, 3 });
        var first = Query(template, services, true, firstSequence, "a");
        var second = Query(template, services, true, secondSequence, "b");
        var sql = first.ToSql();
        Assert.Equal("Select `r`.`Id` \r\nFrom `CompositeRows` As `r` \r\nWhere `r`.`GroupId` In (@_p_0,@_p_1,@_p_2) And `r`.`Name`=@_p_3", sql);
        Assert.Same(sql, second.ToSql());
        Assert.Equal(new object[] { 1, null, 1, "a" }, Values(first));
        Assert.Equal(new object[] { 3, null, 3, "b" }, Values(second));
        Assert.Equal(1, firstSequence.Enumerations);
        Assert.Equal(1, secondSequence.Enumerations);
        Assert.Equal(1, template.CompiledShapeCount);
    }

    /// <summary>先绑定标量后集合枚举失败时，整个条件回滚并允许原查询重试。</summary>
    [Fact]
    public void CollectionSlots_EnumerationFailure_RollsBackEarlierScalarAndRetries()
    {
        var services = SqlBuilderServices.CreateDefault();
        var template = Template(scalarFirst: true);
        var builder = new SqliteBuilder(services);
        var query = SqlQueryRuntimeFactory.CreateLambdaQuery(new Mock<ISqlQueryPlanExecutor>().Object, builder).From<Row>("r");
        IEnumerable<int?> Failing()
        {
            yield return 2;
            throw new InvalidOperationException("enumeration failed");
        }
        var error = Assert.Throws<InvalidOperationException>(() => SqlGeneratedQueryTemplate.Apply(query, template, 0,
            new object[] { true, ((IEnumerable<int?>)Failing(), "x"), "r" }));
        Assert.Equal("enumeration failed", error.Message);
        Assert.Equal(0, builder.ParameterManager.Count);
        Assert.Equal("Select * \r\nFrom `CompositeRows` As `r`", query.ToSql());
        SqlGeneratedQueryTemplate.Apply(query, template, 0, new object[] { true, ((IEnumerable<int?>)new int?[] { 2, 3 }, "b"), "r" });
        SqlGeneratedQueryTemplate.Apply(query, template, 1, new object[] { "r" });
        Assert.Equal("Select `r`.`Id` \r\nFrom `CompositeRows` As `r` \r\nWhere (`r`.`Name`=@_p_0 Or `r`.`GroupId` In (@_p_1,@_p_2))", query.ToSql());
        Assert.Equal(new object[] { "b", 2, 3 }, Values(query));
    }

    /// <summary>后续标量转换器重入并失败时回滚集合参数，成功重试按原顺序转换。</summary>
    [Fact]
    public void CollectionSlots_ConverterFailureAndReentry_RollBackAndRetry()
    {
        SqlLambdaQuery query = null;
        var events = new List<string>();
        var fail = true;
        var selector = new Mock<IFieldValueConverterSelector>();
        selector.Setup(x => x.ConvertToProvider(It.IsAny<object>(), It.IsAny<ColumnMappingMetadata>(), It.IsAny<DatabaseContext>()))
            .Returns((object value, ColumnMappingMetadata column, DatabaseContext context) =>
            {
                events.Add(column.PropertyName);
                if (column.PropertyName == nameof(Row.Name) && fail)
                {
                    _ = query.Clone().ToSql();
                    throw new InvalidOperationException("conversion failed");
                }
                return value is int number ? number + 100 : value + "!";
            });
        var services = new SqlBuilderServices(parameterFactory: new DefaultSqlParameterFactory(selector.Object));
        var template = Template();
        var builder = new SqliteBuilder(services);
        query = SqlQueryRuntimeFactory.CreateLambdaQuery(new Mock<ISqlQueryPlanExecutor>().Object, builder).From<Row>("r");
        var error = Assert.Throws<InvalidOperationException>(() => SqlGeneratedQueryTemplate.Apply(query, template, 0,
            new object[] { true, ((IEnumerable<int?>)new int?[] { 1, 2 }, "a"), "r" }));
        Assert.Equal("conversion failed", error.Message);
        Assert.Equal(new[] { "GroupId", "GroupId", "GroupId", "GroupId", "Name" }, events);
        Assert.Equal(0, builder.ParameterManager.Count);
        Assert.Equal("Select * \r\nFrom `CompositeRows` As `r`", query.ToSql());
        fail = false;
        events.Clear();
        SqlGeneratedQueryTemplate.Apply(query, template, 0, new object[] { true, ((IEnumerable<int?>)new int?[] { 3, 4 }, "b"), "r" });
        SqlGeneratedQueryTemplate.Apply(query, template, 1, new object[] { "r" });
        Assert.Equal(new[] { "GroupId", "GroupId", "GroupId", "GroupId", "Name" }, events);
        Assert.Equal("Select `r`.`Id` \r\nFrom `CompositeRows` As `r` \r\nWhere `r`.`GroupId` In (@_p_0,@_p_1) And `r`.`Name`=@_p_2", query.ToSql());
        Assert.Equal(new object[] { 103, 104, "b!" }, Values(query));
    }

    /// <summary>映射切换应产生新 SQL，恢复原映射后可命中原结构。</summary>
    [Fact]
    public void CollectionSlots_MappingVersion_IsolatesAndRestoresShape()
    {
        var original = SqlBuilderServices.CreateDefault().EntityMappingResolver.Resolve(typeof(Row), null);
        var columns = original.Columns.ToDictionary(pair => pair.Key, pair => pair.Value);
        columns[nameof(Row.GroupId)] = new ColumnMappingMetadata { PropertyName = nameof(Row.GroupId), ColumnName = "group_id",
            Column = new ColumnIdentifier("group_id"), ClrType = typeof(int?) };
        var mapped = new EntityMappingMetadata { EntityType = typeof(Row), Model = original.Model,
            Table = original.Table with { TableName = "CompositeRows_B" }, Columns = columns };
        var current = original;
        var resolver = new Mock<IEntityMappingResolver>();
        resolver.Setup(value => value.Resolve(typeof(Row), It.IsAny<DatabaseContext>())).Returns(() => current);
        var services = new SqlBuilderServices(entityMappingResolver: resolver.Object);
        var template = Template();
        var first = Query(template, services, true, new int?[] { 1 }, "a").ToSql();
        Assert.Equal("Select `r`.`Id` \r\nFrom `CompositeRows` As `r` \r\nWhere `r`.`GroupId` In (@_p_0) And `r`.`Name`=@_p_1", first);
        current = mapped;
        Assert.Equal("Select `r`.`Id` \r\nFrom `CompositeRows_B` As `r` \r\nWhere `r`.`group_id` In (@_p_0) And `r`.`Name`=@_p_1",
            Query(template, services, true, new int?[] { 2 }, "b").ToSql());
        current = original;
        Assert.Same(first, Query(template, services, true, new int?[] { 3 }, "c").ToSql());
        Assert.Equal(2, template.CompiledShapeCount);
    }

    /// <summary>超过 256 个形状会淘汰旧项，重新访问后再次命中。</summary>
    [Fact]
    public void CollectionSlots_CacheIsBoundedAndRecompilesEvictedShape()
    {
        var services = SqlBuilderServices.CreateDefault();
        var template = Template();
        var first = Query(template, services, true, new int?[] { 1 }, "a", "r0").ToSql();
        for (var i = 1; i <= 260; i++)
            _ = Query(template, services, true, new int?[] { i }, "a", "r" + i).ToSql();
        Assert.Equal(261, template.CompiledShapeCount);
        var revisited = Query(template, services, true, new int?[] { 9 }, "b", "r0").ToSql();
        Assert.Equal(first, revisited);
        Assert.NotSame(first, revisited);
        Assert.Equal(262, template.CompiledShapeCount);
        Assert.Same(revisited, Query(template, services, true, new int?[] { 7 }, "c", "r0").ToSql());
        Assert.Equal(262, template.CompiledShapeCount);
    }

    /// <summary>并发命中共享结构时，各请求的集合和标量参数互不干扰。</summary>
    [Fact]
    public void CollectionSlots_ConcurrentRequests_KeepIndependentParameters()
    {
        var services = SqlBuilderServices.CreateDefault();
        var template = Template();
        var sql = Query(template, services, true, new int?[] { 0, 1 }, "n0").ToSql();
        Parallel.For(0, 32, i =>
        {
            var query = Query(template, services, true, new int?[] { i, i + 1 }, "n" + i);
            Assert.Same(sql, query.ToSql());
            Assert.Equal(new object[] { i, i + 1, "n" + i }, Values(query));
        });
        Assert.Equal(1, template.CompiledShapeCount);
    }

    /// <summary>共享缓存不应延长原始请求集合的生命周期。</summary>
    [Fact]
    public void CollectionSlots_CacheDoesNotRetainRequestCollection()
    {
        var services = SqlBuilderServices.CreateDefault();
        var template = Template();
        var reference = CreateRequestCollection(template, services);
        for (var i = 0; i < 3 && reference.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        Assert.False(reference.IsAlive);
        Assert.Equal(1, template.CompiledShapeCount);
        GC.KeepAlive(template);
        GC.KeepAlive(services);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference CreateRequestCollection(SqlGeneratedQueryTemplate template, SqlBuilderServices services)
    {
        var values = new int?[] { 8, 9 };
        var query = Query(template, services, true, values, "a");
        _ = query.ToSql();
        return new WeakReference(values);
    }

    private sealed class CountingSequence : IEnumerable<int?>
    {
        private readonly int?[] _items;
        public CountingSequence(int?[] items) => _items = items;
        public int Enumerations { get; private set; }
        public IEnumerator<int?> GetEnumerator()
        {
            Enumerations++;
            return ((IEnumerable<int?>)_items).GetEnumerator();
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Table("CompositeRows")]
    public sealed class Row { public int Id { get; set; } public int? GroupId { get; set; } public string Name { get; set; } }
}
