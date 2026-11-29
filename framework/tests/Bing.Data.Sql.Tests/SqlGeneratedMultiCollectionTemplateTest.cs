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

public sealed class SqlGeneratedMultiCollectionTemplateTest
{
    private static readonly Type[] Types = { typeof(Row) };
    private static readonly string[] Names = { "r" };
    private static readonly SqlGeneratedColumn Id = new(0, nameof(Row.Id), null, typeof(int));
    private static readonly SqlGeneratedColumn Group = new(0, nameof(Row.GroupId), null, typeof(int?));
    private static readonly SqlGeneratedColumn Other = new(0, nameof(Row.OtherGroup), null, typeof(int?));
    private static readonly SqlGeneratedColumn Name = new(0, nameof(Row.Name), null, typeof(string));

    private static SqlGeneratedQueryTemplate Template(Action valuesRead = null, bool negateFirst = false)
    {
        var first = SqlGeneratedPredicate.CompareParameter(Group, Operator.In, 0);
        if (negateFirst) first = SqlGeneratedPredicate.Not(first);
        var second = SqlGeneratedPredicate.CompareParameter(Other, Operator.In, 1);
        var scalar = SqlGeneratedPredicate.CompareParameter(Name, Operator.Equal, 2);
        var predicate = SqlGeneratedPredicate.And(SqlGeneratedPredicate.And(first, second), scalar);
        return new SqlGeneratedQueryTemplate(new[]
        {
            new SqlGeneratedQueryTemplate.Operation((q, a, values) =>
            {
                if ((bool)a[0]) SqlGeneratedQueryBridge.WherePredicate(q, Types, Names, new[] { (string)a[2] }, predicate, values);
            }, a =>
            {
                valuesRead?.Invoke();
                var tuple = ((IEnumerable<int?> groups, IEnumerable<int?> others, string name))a[1];
                return new object[] { tuple.groups, tuple.others, tuple.name };
            }, _ => Operator.In, 1, 0, new[] { Operator.In, Operator.In, Operator.Equal }, true, 2),
            new SqlGeneratedQueryTemplate.Operation((q, a) =>
                SqlGeneratedQueryBridge.Project(q, "Select", Types, Names, new[] { (string)a[0] }, new[] { Id }))
        }, true);
    }

    private static SqlLambdaQuery Query(SqlGeneratedQueryTemplate template, SqlBuilderServices services,
        bool enabled, IEnumerable<int?> groups, IEnumerable<int?> others, string name, string alias = "r", SqliteBuilder builder = null)
    {
        var query = SqlQueryRuntimeFactory.CreateLambdaQuery(new Mock<ISqlQueryPlanExecutor>().Object,
            builder ?? new SqliteBuilder(services)).From<Row>(alias);
        SqlGeneratedQueryTemplate.Apply(query, template, 0, new object[] { enabled, (groups, others, name), alias });
        SqlGeneratedQueryTemplate.Apply(query, template, 1, new object[] { alias });
        return query;
    }

    private static SqlParam[] Parameters(SqlLambdaQuery query) =>
        ((IAdvancedParameterManager)((SqlBuilderBase)query.GeneratedCore.ReadBuilder).ParameterManager)
            .GetSqlParams().Values.ToArray();
    private static object[] Values(SqlLambdaQuery query) => Parameters(query).Select(parameter => parameter.Value).ToArray();

    [Fact]
    public void MultipleCollections_EqualTotalDifferentDistribution_CompileIndependently()
    {
        var template = Template();
        var services = SqlBuilderServices.CreateDefault();
        var first = Query(template, services, true, new int?[] { 1 }, new int?[] { 2, 3 }, "a");
        var warm = Query(template, services, true, new int?[] { 4 }, new int?[] { 5, 6 }, "b");
        var swapped = Query(template, services, true, new int?[] { 7, 8 }, new int?[] { 9 }, "c");
        var swappedWarm = Query(template, services, true, new int?[] { 10, 11 }, new int?[] { 12 }, "d");
        const string prefix = "Select `r`.`Id` \r\nFrom `MultiRows` As `r` \r\nWhere ";
        var firstSql = first.ToSql();
        var swappedSql = swapped.ToSql();
        Assert.Equal(prefix + "`r`.`GroupId` In (@_p_0) And `r`.`OtherGroup` In (@_p_1,@_p_2) And `r`.`Name`=@_p_3", firstSql);
        Assert.Equal(prefix + "`r`.`GroupId` In (@_p_0,@_p_1) And `r`.`OtherGroup` In (@_p_2) And `r`.`Name`=@_p_3", swappedSql);
        Assert.Same(firstSql, warm.ToSql());
        Assert.Same(swappedSql, swappedWarm.ToSql());
        Assert.Equal(new[] { "@_p_0", "@_p_1", "@_p_2", "@_p_3" }, Parameters(warm).Select(x => x.Name));
        Assert.Equal(new object[] { 4, 5, 6, "b" }, Values(warm));
        Assert.Equal(new[] { typeof(int), typeof(int), typeof(int), typeof(string) }, Parameters(warm).Select(x => x.Value.GetType()));
        Assert.Equal(2, template.CompiledShapeCount);
    }

    [Fact]
    public void MultipleCollections_NullEmptyDuplicatesAndDisabled_AreIsolated()
    {
        var reads = 0;
        var template = Template(() => reads++);
        var services = SqlBuilderServices.CreateDefault();
        var first = Query(template, services, true, new int?[] { 1, null, 1 }, new int?[] { 2, 2 }, "a");
        var warm = Query(template, services, true, new int?[] { 3, null, 3 }, new int?[] { 4, 4 }, "b");
        var empty = Query(template, services, true, Array.Empty<int?>(), new int?[] { 2 }, "a");
        var nulls = Query(template, services, true, null, new int?[] { 2 }, "a");
        var otherEmpty = Query(template, services, true, new int?[] { 1 }, Array.Empty<int?>(), "a");
        var disabled = Query(template, services, false, new ThrowingSequence(), new ThrowingSequence(), "never");
        const string prefix = "Select `r`.`Id` \r\nFrom `MultiRows` As `r`";
        Assert.Equal(prefix + " \r\nWhere `r`.`GroupId` In (@_p_0,@_p_1,@_p_2) And `r`.`OtherGroup` In (@_p_3,@_p_4) And `r`.`Name`=@_p_5", first.ToSql());
        Assert.Same(first.ToSql(), warm.ToSql());
        Assert.Equal(new object[] { 3, null, 3, 4, 4, "b" }, Values(warm));
        Assert.Equal(prefix + " \r\nWhere 1 = 0 And `r`.`OtherGroup` In (@_p_0) And `r`.`Name`=@_p_1", empty.ToSql());
        Assert.Equal(empty.ToSql(), nulls.ToSql());
        Assert.NotSame(empty.ToSql(), nulls.ToSql());
        Assert.Equal(prefix + " \r\nWhere `r`.`GroupId` In (@_p_0) And 1 = 0 And `r`.`Name`=@_p_1", otherEmpty.ToSql());
        Assert.Equal(prefix, disabled.ToSql());
        Assert.Empty(Parameters(disabled));
        Assert.Equal(5, reads);
        Assert.Equal(5, template.CompiledShapeCount);
    }

    [Fact]
    public void MultipleCollections_SecondEnumerationFailure_RollsBackAndCanRetry()
    {
        var template = Template();
        var services = SqlBuilderServices.CreateDefault();
        var builder = new SqliteBuilder(services);
        var query = SqlQueryRuntimeFactory.CreateLambdaQuery(new Mock<ISqlQueryPlanExecutor>().Object, builder).From<Row>("r");
        IEnumerable<int?> Fail()
        {
            yield return 2;
            throw new InvalidOperationException("second enumeration failed");
        }
        var error = Assert.Throws<InvalidOperationException>(() => SqlGeneratedQueryTemplate.Apply(query, template, 0,
            new object[] { true, ((IEnumerable<int?>)new int?[] { 1 }, (IEnumerable<int?>)Fail(), "a"), "r" }));
        Assert.Equal("second enumeration failed", error.Message);
        Assert.Equal(0, builder.ParameterManager.Count);
        Assert.Equal("Select * \r\nFrom `MultiRows` As `r`", query.ToSql());
        SqlGeneratedQueryTemplate.Apply(query, template, 0,
            new object[] { true, ((IEnumerable<int?>)new int?[] { 3 }, (IEnumerable<int?>)new int?[] { 4, 5 }, "b"), "r" });
        SqlGeneratedQueryTemplate.Apply(query, template, 1, new object[] { "r" });
        Assert.Equal("Select `r`.`Id` \r\nFrom `MultiRows` As `r` \r\nWhere `r`.`GroupId` In (@_p_0) And `r`.`OtherGroup` In (@_p_1,@_p_2) And `r`.`Name`=@_p_3", query.ToSql());
        Assert.Equal(new object[] { 3, 4, 5, "b" }, Values(query));
    }

    [Fact]
    public void MultipleCollections_SecondConverterFailureAndReentry_RollBackAndCanRetry()
    {
        SqlLambdaQuery query = null;
        var events = new List<string>();
        var fail = true;
        var selector = new Mock<IFieldValueConverterSelector>();
        selector.Setup(x => x.ConvertToProvider(It.IsAny<object>(), It.IsAny<ColumnMappingMetadata>(), It.IsAny<DatabaseContext>()))
            .Returns((object value, ColumnMappingMetadata column, DatabaseContext context) =>
            {
                events.Add(column.PropertyName);
                if (column.PropertyName == nameof(Row.OtherGroup) && fail)
                {
                    _ = query.Clone().ToSql();
                    throw new InvalidOperationException("second conversion failed");
                }
                return value is int number ? number + 100 : value + "!";
            });
        var services = new SqlBuilderServices(parameterFactory: new DefaultSqlParameterFactory(selector.Object));
        var template = Template();
        var builder = new SqliteBuilder(services);
        query = SqlQueryRuntimeFactory.CreateLambdaQuery(new Mock<ISqlQueryPlanExecutor>().Object, builder).From<Row>("r");
        var error = Assert.Throws<InvalidOperationException>(() => SqlGeneratedQueryTemplate.Apply(query, template, 0,
            new object[] { true, ((IEnumerable<int?>)new int?[] { 1 }, (IEnumerable<int?>)new int?[] { 2 }, "a"), "r" }));
        Assert.Equal("second conversion failed", error.Message);
        Assert.Equal(new[] { "GroupId", "GroupId", "OtherGroup" }, events);
        Assert.Equal(0, builder.ParameterManager.Count);
        Assert.Equal("Select * \r\nFrom `MultiRows` As `r`", query.ToSql());
        fail = false;
        events.Clear();
        SqlGeneratedQueryTemplate.Apply(query, template, 0,
            new object[] { true, ((IEnumerable<int?>)new int?[] { 3 }, (IEnumerable<int?>)new int?[] { 4 }, "b"), "r" });
        SqlGeneratedQueryTemplate.Apply(query, template, 1, new object[] { "r" });
        Assert.Equal(new[] { "GroupId", "GroupId", "OtherGroup", "OtherGroup", "Name" }, events);
        Assert.Equal("Select `r`.`Id` \r\nFrom `MultiRows` As `r` \r\nWhere `r`.`GroupId` In (@_p_0) And `r`.`OtherGroup` In (@_p_1) And `r`.`Name`=@_p_2", query.ToSql());
        Assert.Equal(new object[] { 103, 104, "b!" }, Values(query));
    }

    [Fact]
    public void MultipleCollections_MappingVersion_IsolatesAndRestoresShape()
    {
        var original = SqlBuilderServices.CreateDefault().EntityMappingResolver.Resolve(typeof(Row), null);
        var columns = original.Columns.ToDictionary(pair => pair.Key, pair => pair.Value);
        columns[nameof(Row.OtherGroup)] = new ColumnMappingMetadata { PropertyName = nameof(Row.OtherGroup), ColumnName = "other_id",
            Column = new ColumnIdentifier("other_id"), ClrType = typeof(int?) };
        var mapped = new EntityMappingMetadata { EntityType = typeof(Row), Model = original.Model,
            Table = original.Table with { TableName = "MultiRows_B" }, Columns = columns };
        var current = original;
        var resolver = new Mock<IEntityMappingResolver>();
        resolver.Setup(value => value.Resolve(typeof(Row), It.IsAny<DatabaseContext>())).Returns(() => current);
        var services = new SqlBuilderServices(entityMappingResolver: resolver.Object);
        var template = Template();
        var first = Query(template, services, true, new int?[] { 1 }, new int?[] { 2 }, "a").ToSql();
        Assert.Equal("Select `r`.`Id` \r\nFrom `MultiRows` As `r` \r\nWhere `r`.`GroupId` In (@_p_0) And `r`.`OtherGroup` In (@_p_1) And `r`.`Name`=@_p_2", first);
        current = mapped;
        Assert.Equal("Select `r`.`Id` \r\nFrom `MultiRows_B` As `r` \r\nWhere `r`.`GroupId` In (@_p_0) And `r`.`other_id` In (@_p_1) And `r`.`Name`=@_p_2",
            Query(template, services, true, new int?[] { 3 }, new int?[] { 4 }, "b").ToSql());
        current = original;
        Assert.Same(first, Query(template, services, true, new int?[] { 5 }, new int?[] { 6 }, "c").ToSql());
        Assert.Equal(2, template.CompiledShapeCount);
    }

    [Fact]
    public void MultipleCollections_CacheIsBoundedAndRecompilesEvictedShape()
    {
        var services = SqlBuilderServices.CreateDefault();
        var template = Template();
        var first = Query(template, services, true, new int?[] { 1 }, new int?[] { 2 }, "a", "r0").ToSql();
        for (var i = 1; i <= 260; i++)
            _ = Query(template, services, true, new int?[] { i }, new int?[] { i + 1 }, "a", "r" + i).ToSql();
        Assert.Equal(261, template.CompiledShapeCount);
        var revisited = Query(template, services, true, new int?[] { 8 }, new int?[] { 9 }, "b", "r0").ToSql();
        Assert.Equal(first, revisited);
        Assert.NotSame(first, revisited);
        Assert.Same(revisited, Query(template, services, true, new int?[] { 6 }, new int?[] { 7 }, "c", "r0").ToSql());
        Assert.Equal(262, template.CompiledShapeCount);
    }

    [Fact]
    public void MultipleCollections_ConcurrentRequests_KeepValuesSeparate()
    {
        var services = SqlBuilderServices.CreateDefault();
        var template = Template();
        var sql = Query(template, services, true, new int?[] { 0 }, new int?[] { 1, 2 }, "n0").ToSql();
        Parallel.For(0, 32, i =>
        {
            var query = Query(template, services, true, new int?[] { i }, new int?[] { i + 1, i + 2 }, "n" + i);
            Assert.Same(sql, query.ToSql());
            Assert.Equal(new object[] { i, i + 1, i + 2, "n" + i }, Values(query));
        });
        Assert.Equal(1, template.CompiledShapeCount);
    }

    [Fact]
    public void MultipleCollections_CacheDoesNotRetainRequestCollections()
    {
        var services = SqlBuilderServices.CreateDefault();
        var template = Template();
        var references = CreateRequestCollections(template, services);
        for (var i = 0; i < 3 && references.Any(x => x.IsAlive); i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        Assert.All(references, reference => Assert.False(reference.IsAlive));
        Assert.Equal(1, template.CompiledShapeCount);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] CreateRequestCollections(SqlGeneratedQueryTemplate template, SqlBuilderServices services)
    {
        var first = new List<int?> { 1, 2 };
        var second = new List<int?> { 3, 4 };
        _ = Query(template, services, true, first, second, "a").ToSql();
        return new[] { new WeakReference(first), new WeakReference(second) };
    }

    [Fact]
    public void NegatedCollection_BridgeParity_NullEmptyDuplicatesAndCurrentValues()
    {
        var services = SqlBuilderServices.CreateDefault();
        var template = Template(negateFirst: true);
        SqlLambdaQuery Bridge(IEnumerable<int?> groups, IEnumerable<int?> others, string name)
        {
            var query = SqlQueryRuntimeFactory.CreateLambdaQuery(new Mock<ISqlQueryPlanExecutor>().Object,
                new SqliteBuilder(services)).From<Row>("r");
            var predicate = SqlGeneratedPredicate.And(SqlGeneratedPredicate.And(
                SqlGeneratedPredicate.Not(SqlGeneratedPredicate.CompareParameter(Group, Operator.In, 0)),
                SqlGeneratedPredicate.CompareParameter(Other, Operator.In, 1)),
                SqlGeneratedPredicate.CompareParameter(Name, Operator.Equal, 2));
            SqlGeneratedQueryBridge.WherePredicate(query, Types, Names, Names, predicate, new object[] { groups, others, name });
            SqlGeneratedQueryBridge.Project(query, "Select", Types, Names, Names, new[] { Id });
            return query;
        }
        var cases = new (IEnumerable<int?> groups, IEnumerable<int?> others, string name)[]
        {
            (new int?[] { 1, null, 1 }, new int?[] { 2, 2 }, "a"),
            (new int?[] { 3, null, 3 }, new int?[] { 4, 4 }, "b"),
            (Array.Empty<int?>(), new int?[] { 2 }, "a"),
            (null, new int?[] { 2 }, "a"),
            (new int?[] { 1 }, Array.Empty<int?>(), null)
        };
        var sql = new List<string>();
        foreach (var input in cases)
        {
            var generated = Query(template, services, true, input.groups, input.others, input.name);
            var bridge = Bridge(input.groups, input.others, input.name);
            sql.Add(generated.ToSql());
            Assert.Equal(bridge.ToSql(), generated.ToSql());
            Assert.Equal(Parameters(bridge).Select(p => (p.Name, p.Value, p.Value?.GetType())),
                Parameters(generated).Select(p => (p.Name, p.Value, p.Value?.GetType())));
        }
        const string prefix = "Select `r`.`Id` \r\nFrom `MultiRows` As `r` \r\nWhere ";
        Assert.Equal(prefix + "Not (`r`.`GroupId` In (@_p_0,@_p_1,@_p_2)) And `r`.`OtherGroup` In (@_p_3,@_p_4) And `r`.`Name`=@_p_5", sql[0]);
        Assert.Equal(prefix + "Not (1 = 0) And `r`.`OtherGroup` In (@_p_0) And `r`.`Name`=@_p_1", sql[2]);
        Assert.Equal(prefix + "Not (`r`.`GroupId` In (@_p_0)) And 1 = 0 And `r`.`Name` Is Null", sql[4]);
        Assert.Same(sql[0], sql[1]);
        Assert.Equal(sql[2], sql[3]);
        Assert.NotSame(sql[2], sql[3]);
        Assert.Equal(4, template.CompiledShapeCount);
    }

    [Fact]
    public void NegatedCollection_EnumerationAndConversionFailures_RollBackAndRetry()
    {
        var failConvert = true;
        var selector = new Mock<IFieldValueConverterSelector>();
        selector.Setup(x => x.ConvertToProvider(It.IsAny<object>(), It.IsAny<ColumnMappingMetadata>(), It.IsAny<DatabaseContext>()))
            .Returns((object value, ColumnMappingMetadata column, DatabaseContext context) =>
            {
                if (failConvert && column.PropertyName == nameof(Row.OtherGroup))
                    throw new InvalidOperationException("conversion failure");
                return value;
            });
        var services = new SqlBuilderServices(parameterFactory: new DefaultSqlParameterFactory(selector.Object));
        var template = Template(negateFirst: true);
        var builder = new SqliteBuilder(services);
        var query = SqlQueryRuntimeFactory.CreateLambdaQuery(new Mock<ISqlQueryPlanExecutor>().Object, builder).From<Row>("r");
        IEnumerable<int?> FailEnumeration()
        {
            yield return 2;
            throw new InvalidOperationException("enumeration failure");
        }
        var enumeration = Assert.Throws<InvalidOperationException>(() => SqlGeneratedQueryTemplate.Apply(query, template, 0,
            new object[] { true, ((IEnumerable<int?>)new int?[] { 1 }, (IEnumerable<int?>)FailEnumeration(), "a"), "r" }));
        Assert.Equal("enumeration failure", enumeration.Message);
        Assert.Equal(0, builder.ParameterManager.Count);
        Assert.Equal("Select * \r\nFrom `MultiRows` As `r`", query.ToSql());
        var conversion = Assert.Throws<InvalidOperationException>(() => SqlGeneratedQueryTemplate.Apply(query, template, 0,
            new object[] { true, ((IEnumerable<int?>)new int?[] { 1 }, (IEnumerable<int?>)new int?[] { 2 }, "a"), "r" }));
        Assert.Equal("conversion failure", conversion.Message);
        Assert.Equal(0, builder.ParameterManager.Count);
        Assert.Equal("Select * \r\nFrom `MultiRows` As `r`", query.ToSql());
        failConvert = false;
        SqlGeneratedQueryTemplate.Apply(query, template, 0,
            new object[] { true, ((IEnumerable<int?>)new int?[] { 3 }, (IEnumerable<int?>)new int?[] { 4 }, "b"), "r" });
        SqlGeneratedQueryTemplate.Apply(query, template, 1, new object[] { "r" });
        Assert.Equal("Select `r`.`Id` \r\nFrom `MultiRows` As `r` \r\nWhere Not (`r`.`GroupId` In (@_p_0)) And `r`.`OtherGroup` In (@_p_1) And `r`.`Name`=@_p_2", query.ToSql());
        Assert.Equal(new object[] { 3, 4, "b" }, Values(query));
    }

    [Fact]
    public void NegatedCollection_MappingVersion_IsolatesAndRestoresSql()
    {
        var original = SqlBuilderServices.CreateDefault().EntityMappingResolver.Resolve(typeof(Row), null);
        var columns = original.Columns.ToDictionary(pair => pair.Key, pair => pair.Value);
        columns[nameof(Row.GroupId)] = new ColumnMappingMetadata { PropertyName = nameof(Row.GroupId), ColumnName = "group_id",
            Column = new ColumnIdentifier("group_id"), ClrType = typeof(int?) };
        var mapped = new EntityMappingMetadata { EntityType = typeof(Row), Model = original.Model,
            Table = original.Table with { TableName = "MultiRows_B" }, Columns = columns };
        var current = original;
        var resolver = new Mock<IEntityMappingResolver>();
        resolver.Setup(value => value.Resolve(typeof(Row), It.IsAny<DatabaseContext>())).Returns(() => current);
        var services = new SqlBuilderServices(entityMappingResolver: resolver.Object);
        var template = Template(negateFirst: true);
        var first = Query(template, services, true, new int?[] { 1 }, new int?[] { 2 }, "a").ToSql();
        Assert.Equal("Select `r`.`Id` \r\nFrom `MultiRows` As `r` \r\nWhere Not (`r`.`GroupId` In (@_p_0)) And `r`.`OtherGroup` In (@_p_1) And `r`.`Name`=@_p_2", first);
        current = mapped;
        Assert.Equal("Select `r`.`Id` \r\nFrom `MultiRows_B` As `r` \r\nWhere Not (`r`.`group_id` In (@_p_0)) And `r`.`OtherGroup` In (@_p_1) And `r`.`Name`=@_p_2",
            Query(template, services, true, new int?[] { 3 }, new int?[] { 4 }, "b").ToSql());
        current = original;
        Assert.Same(first, Query(template, services, true, new int?[] { 5 }, new int?[] { 6 }, "c").ToSql());
        Assert.Equal(2, template.CompiledShapeCount);
    }

    [Fact]
    public void NegatedCollection_ConcurrentRequestsAndCacheEviction_KeepValuesSeparate()
    {
        var services = SqlBuilderServices.CreateDefault();
        var template = Template(negateFirst: true);
        var sql = Query(template, services, true, new int?[] { 0 }, new int?[] { 1, 2 }, "n0").ToSql();
        Assert.Equal("Select `r`.`Id` \r\nFrom `MultiRows` As `r` \r\nWhere Not (`r`.`GroupId` In (@_p_0)) And `r`.`OtherGroup` In (@_p_1,@_p_2) And `r`.`Name`=@_p_3", sql);
        Parallel.For(0, 32, i =>
        {
            var query = Query(template, services, true, new int?[] { i }, new int?[] { i + 1, i + 2 }, "n" + i);
            Assert.Same(sql, query.ToSql());
            Assert.Equal(new object[] { i, i + 1, i + 2, "n" + i }, Values(query));
        });
        Assert.Equal(1, template.CompiledShapeCount);
        for (var i = 0; i < 260; i++)
            _ = Query(template, services, true, new int?[] { i }, new int?[] { 1, 2 }, "a", "x" + i).ToSql();
        var revisited = Query(template, services, true, new int?[] { 3 }, new int?[] { 4, 5 }, "b").ToSql();
        Assert.Equal(sql, revisited);
        Assert.NotSame(sql, revisited);
        Assert.Equal(262, template.CompiledShapeCount);
    }

    private sealed class ThrowingSequence : IEnumerable<int?>
    {
        public IEnumerator<int?> GetEnumerator() => throw new InvalidOperationException("must not enumerate");
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Table("MultiRows")]
    private sealed class Row
    {
        public int Id { get; set; }
        public int? GroupId { get; set; }
        public int? OtherGroup { get; set; }
        public string Name { get; set; }
    }
}
