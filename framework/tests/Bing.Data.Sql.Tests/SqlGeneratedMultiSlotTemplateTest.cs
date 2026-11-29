using System.ComponentModel.DataAnnotations.Schema;
using Bing.Data.Sql.Builders;
using Bing.Data.Sql.Builders.Core;
using Bing.Data.Sql.Builders.Params;
using Bing.Data.Sql.Configs;
using Bing.Data.Sql.Metadata;
using Moq;

namespace Bing.Data.Sql.Tests;

/// <summary>多值槽模板的结构身份、绑定时序与异常恢复合同。</summary>
public sealed class SqlGeneratedMultiSlotTemplateTest
{
    private static readonly Type[] Types = { typeof(Row) };
    private static readonly string[] Names = { "r" };
    private static readonly SqlGeneratedColumn Id = new(0, nameof(Row.Id), null, typeof(int));
    private static readonly SqlGeneratedColumn Name = new(0, nameof(Row.Name), null, typeof(string));
    private static readonly SqlGeneratedPredicate Predicate = SqlGeneratedPredicate.And(
        SqlGeneratedPredicate.CompareParameter(Id, Operator.GreaterEqual, 0),
        SqlGeneratedPredicate.CompareParameter(Name, Operator.Equal, 1));

    private static SqlGeneratedQueryTemplate Template(Action bound = null, Action valuesRead = null) => new(new[]
    {
        new SqlGeneratedQueryTemplate.Operation((q, a, values) =>
        {
            bound?.Invoke();
            if ((bool)a[0]) SqlGeneratedQueryBridge.WherePredicate(q, Types, Names, Names, Predicate, values);
        }, a =>
        {
            valuesRead?.Invoke();
            var tuple = ((int id, string name))a[1];
            return new object[] { tuple.id, tuple.name };
        }, _ => Operator.GreaterEqual, 1, 0, new[] { Operator.GreaterEqual, Operator.Equal }),
        new SqlGeneratedQueryTemplate.Operation((q, a) => SqlGeneratedQueryBridge.Project(q, "Select", Types, Names, Names, new[] { Id }))
    }, true);

    private static SqlLambdaQuery Query(SqlGeneratedQueryTemplate template, SqlBuilderServices services, bool enabled, int id, string name)
    {
        var query = SqlQueryRuntimeFactory.CreateLambdaQuery(new Mock<ISqlQueryPlanExecutor>().Object,
            new SqliteBuilder(services)).From<Row>("r");
        SqlGeneratedQueryTemplate.Apply(query, template, 0, new object[] { enabled, (id, name) });
        SqlGeneratedQueryTemplate.Apply(query, template, 1, Array.Empty<object>());
        return query;
    }

    /// <summary>冷热、空值和关闭形状分别统计结构编译，绑定只在调用点发生。</summary>
    [Fact]
    public void IndexedSlots_CompilePerNullShape_AndBindEachRequest()
    {
        var bound = 0;
        var reads = 0;
        var template = Template(() => bound++, () => reads++);
        var services = SqlBuilderServices.CreateDefault();
        var first = Query(template, services, true, 1, "one");
        var second = Query(template, services, true, 2, "two");
        var nullValue = Query(template, services, true, 3, null);
        var disabled = Query(template, services, false, 4, "unused");
        Assert.Equal(4, bound);
        Assert.Equal(3, reads);
        Assert.Equal(0, template.CompiledShapeCount);
        var sql = first.ToSql();
        Assert.Equal("Select `r`.`Id` \r\nFrom `MultiRows` As `r` \r\nWhere `r`.`Id`>=@_p_0 And `r`.`Name`=@_p_1", sql);
        Assert.Same(sql, second.ToSql());
        Assert.Equal("Select `r`.`Id` \r\nFrom `MultiRows` As `r` \r\nWhere `r`.`Id`>=@_p_0 And `r`.`Name` Is Null", nullValue.ToSql());
        Assert.Equal("Select `r`.`Id` \r\nFrom `MultiRows` As `r`", disabled.ToSql());
        Assert.Equal(3, template.CompiledShapeCount);
        Assert.Equal(4, bound);
        Assert.Equal(3, reads);
        var parameters = ((IAdvancedParameterManager)((SqlBuilderBase)second.GeneratedCore.ReadBuilder).ParameterManager).GetSqlParams();
        Assert.Equal(new object[] { 2, "two" }, parameters.Values.Select(x => x.Value));
    }

    /// <summary>第二槽转换器重入并失败时回滚所有绑定，重试保持顺序和转换值。</summary>
    [Fact]
    public void IndexedSlots_LaterConverterReentersAndFails_RollsBackAndRetries()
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
                    throw new InvalidOperationException("second slot failed");
                }
                return value is int number ? number + 10 : value + "!";
            });
        var services = new SqlBuilderServices(parameterFactory: new DefaultSqlParameterFactory(selector.Object));
        var template = Template();
        var builder = new SqliteBuilder(services);
        query = SqlQueryRuntimeFactory.CreateLambdaQuery(new Mock<ISqlQueryPlanExecutor>().Object, builder).From<Row>("r");
        var error = Assert.Throws<InvalidOperationException>(() =>
            SqlGeneratedQueryTemplate.Apply(query, template, 0, new object[] { true, (2, "two") }));
        Assert.Equal("second slot failed", error.Message);
        Assert.Equal(new[] { nameof(Row.Id), nameof(Row.Name) }, events);
        Assert.Equal("Select * \r\nFrom `MultiRows` As `r`", query.ToSql());
        Assert.Equal(0, builder.ParameterManager.Count);
        fail = false;
        events.Clear();
        SqlGeneratedQueryTemplate.Apply(query, template, 0, new object[] { true, (3, "three") });
        SqlGeneratedQueryTemplate.Apply(query, template, 1, Array.Empty<object>());
        Assert.Equal(new[] { nameof(Row.Id), nameof(Row.Name) }, events);
        Assert.Equal("Select `r`.`Id` \r\nFrom `MultiRows` As `r` \r\nWhere `r`.`Id`>=@_p_0 And `r`.`Name`=@_p_1", query.ToSql());
        var parameters = ((IAdvancedParameterManager)builder.ParameterManager).GetSqlParams();
        Assert.Equal(new object[] { 13, "three!" }, parameters.Values.Select(x => x.Value));
    }

    /// <summary>转换器嵌套绑定多槽时保留普通桥接的结构和值顺序。</summary>
    [Fact]
    public void IndexedSlots_ConverterAppliesNestedTemplate_MatchesBridge()
    {
        (string Sql, (string Name, object Value)[] Parameters) Run(bool useTemplate)
        {
            SqlLambdaQuery query = null;
            var entered = false;
            var template = Template();
            var selector = new Mock<IFieldValueConverterSelector>();
            selector.Setup(x => x.ConvertToProvider(It.IsAny<object>(), It.IsAny<ColumnMappingMetadata>(), It.IsAny<DatabaseContext>()))
                .Returns((object value, ColumnMappingMetadata column, DatabaseContext context) =>
                {
                    if (!entered)
                    {
                        entered = true;
                        if (useTemplate)
                            SqlGeneratedQueryTemplate.Apply(query, template, 0, new object[] { true, (1, "inside") });
                        else
                            SqlGeneratedQueryBridge.WherePredicate(query, Types, Names, Names, Predicate, new object[] { 1, "inside" });
                    }
                    return value;
                });
            var services = new SqlBuilderServices(parameterFactory: new DefaultSqlParameterFactory(selector.Object));
            var builder = new SqliteBuilder(services);
            query = SqlQueryRuntimeFactory.CreateLambdaQuery(new Mock<ISqlQueryPlanExecutor>().Object, builder).From<Row>("r");
            if (useTemplate)
            {
                SqlGeneratedQueryTemplate.Apply(query, template, 0, new object[] { true, (3, "outside") });
                SqlGeneratedQueryTemplate.Apply(query, template, 1, Array.Empty<object>());
            }
            else
            {
                SqlGeneratedQueryBridge.WherePredicate(query, Types, Names, Names, Predicate, new object[] { 3, "outside" });
                SqlGeneratedQueryBridge.Project(query, "Select", Types, Names, Names, new[] { Id });
            }
            var sql = query.ToSql();
            var parameters = ((IAdvancedParameterManager)builder.ParameterManager).GetSqlParams().Values
                .Select(parameter => (parameter.Name, parameter.Value)).ToArray();
            return (sql, parameters);
        }
        var bridge = Run(false);
        var generated = Run(true);
        Assert.Equal("Select `r`.`Id` \r\nFrom `MultiRows` As `r` \r\nWhere `r`.`Id`>=@_p_1 And `r`.`Name`=@_p_2 And `r`.`Id`>=@_p_0 And `r`.`Name`=@_p_3", bridge.Sql);
        Assert.Equal(bridge.Sql, generated.Sql);
        Assert.Equal(bridge.Parameters, generated.Parameters);
        Assert.Equal(new[] { ("@_p_1", (object)1), ("@_p_2", "inside"), ("@_p_0", 3), ("@_p_3", "outside") }, generated.Parameters);
    }

    /// <summary>同一解析器切换最终映射时重新编译，恢复原映射可再次命中。</summary>
    [Fact]
    public void IndexedSlots_MappingVersion_IsolatesAndRestoresShape()
    {
        var original = SqlBuilderServices.CreateDefault().EntityMappingResolver.Resolve(typeof(Row), null);
        var columns = original.Columns.ToDictionary(pair => pair.Key, pair => pair.Value);
        columns[nameof(Row.Name)] = new ColumnMappingMetadata { PropertyName = nameof(Row.Name), ColumnName = "row_name",
            Column = new ColumnIdentifier("row_name"), ClrType = typeof(string) };
        var mapped = new EntityMappingMetadata { EntityType = typeof(Row), Model = original.Model,
            Table = original.Table with { TableName = "MultiRows_B" }, Columns = columns };
        var current = original;
        var resolver = new Mock<IEntityMappingResolver>();
        resolver.Setup(value => value.Resolve(typeof(Row), It.IsAny<DatabaseContext>())).Returns(() => current);
        var services = new SqlBuilderServices(entityMappingResolver: resolver.Object);
        var template = Template();
        var first = Query(template, services, true, 1, "a").ToSql();
        Assert.Equal("Select `r`.`Id` \r\nFrom `MultiRows` As `r` \r\nWhere `r`.`Id`>=@_p_0 And `r`.`Name`=@_p_1", first);
        current = mapped;
        Assert.Equal("Select `r`.`Id` \r\nFrom `MultiRows_B` As `r` \r\nWhere `r`.`Id`>=@_p_0 And `r`.`row_name`=@_p_1",
            Query(template, services, true, 2, "b").ToSql());
        current = original;
        Assert.Same(first, Query(template, services, true, 3, "c").ToSql());
        Assert.Equal(2, template.CompiledShapeCount);
    }

    [Table("MultiRows")]
    public sealed class Row { public int Id { get; set; } public string Name { get; set; } }
}
