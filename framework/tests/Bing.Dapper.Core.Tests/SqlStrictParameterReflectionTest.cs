using Bing.Data.Sql;
using Bing.Data.Sql.Configs;
using Bing.Data.Sql.Metadata;
using Xunit;

namespace Bing.Dapper.Core.Tests;

[CollectionDefinition("Strict parameter reflection switch", DisableParallelization = true)]
public sealed class StrictParameterReflectionCollection { }

/// <summary>
/// 检查严格生成模式的参数绑定是否拒绝兼容反射路径。
/// </summary>
[Collection("Strict parameter reflection switch")]
public sealed class SqlStrictParameterReflectionTest
{
    /// <summary>
    /// Dapper 动态参数在严格生成模式下不能作为静态参数源。
    /// </summary>
    [Fact]
    public void Bind_WhenGeneratedOnly_ShouldRejectDapperDynamicParameters()
    {
        var binder = CreateBinder(SqlExecutionMode.GeneratedOnly);
        var parameters = new global::Dapper.DynamicParameters();
        parameters.Add("Value", "input");

        Assert.Throws<NotSupportedException>(() => binder.Bind(parameters));
    }

    /// <summary>
    /// 兼容模式仍将 Dapper 动态参数交给既有输出参数访问器。
    /// </summary>
    [Fact]
    public void Bind_WhenCompatible_ShouldPreserveDapperDynamicParameters()
    {
        var binder = CreateBinder(SqlExecutionMode.Compatible);
        var parameters = new global::Dapper.DynamicParameters();
        parameters.Add("Value", "input");

        Assert.IsType<DynamicParametersOutputAccessor>(binder.Bind(parameters));
    }

    /// <summary>
    /// 严格生成模式在解析参数映射前拒绝普通对象源。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Map_WhenGeneratedOnly_ShouldRejectObjectBeforeReadingIt(bool diagnostics)
    {
        var binder = CreateBinder(SqlExecutionMode.GeneratedOnly);
        var source = new ReadProbe();
        var map = new SqlParameterMap<Row>().UseSource(source).Map("Value", row => row.Value);

        if (diagnostics)
            Assert.Throws<NotSupportedException>(() => binder.GetSqlParams(map, null));
        else
            Assert.Throws<NotSupportedException>(() => binder.Bind(map));
        Assert.Equal(0, source.ReadCount);
    }

    /// <summary>
    /// 严格生成模式仍可绑定带生成元数据的字典参数映射。
    /// </summary>
    [Fact]
    public void Map_WhenGeneratedOnly_ShouldBindDictionaryValues()
    {
        var binder = CreateBinder(SqlExecutionMode.GeneratedOnly);
        var map = new SqlParameterMap<Row>()
            .UseSource(new Dictionary<string, object> { ["Value"] = "dictionary" })
            .Map("Value", row => row.Value);

        var bound = Assert.IsAssignableFrom<IDapperParameterSet>(binder.Bind(map));
        var parameter = Assert.Single(bound.Parameters);
        Assert.Equal("Value", parameter.Name);
        Assert.Equal("dictionary", parameter.Value);
    }

    /// <summary>
    /// 已登记的对象源通过生成读取器取值，参数快照不依赖反射。
    /// </summary>
    [Fact]
    public void Map_WhenGeneratedOnly_ShouldReadRegisteredObjectWithGeneratedGetter()
    {
        var binder = CreateBinder(SqlExecutionMode.GeneratedOnly);
        var source = new Row { Value = "first" };
        var map = new SqlParameterMap<Row>().UseSource(source).Map("Value", row => row.Value);

        var bound = Assert.IsAssignableFrom<IDapperParameterSet>(binder.Bind(map));
        Assert.Equal("first", Assert.Single(bound.Parameters).Value);
        Assert.Equal(3, source.GeneratedReads);
        source.Value = "second";
        var next = Assert.IsAssignableFrom<IDapperParameterSet>(binder.Bind(map));
        Assert.Equal("second", Assert.Single(next.Parameters).Value);
        Assert.Equal("first", Assert.Single(bound.Parameters).Value);
        Assert.Equal(6, source.GeneratedReads);
    }

    /// <summary>宿主关闭反射回退时，已登记对象仍可通过生成读取器绑定。</summary>
    [Theory]
    [InlineData(SqlExecutionMode.Compatible)]
    [InlineData(SqlExecutionMode.GeneratedOnly)]
    public void Map_WhenHostDisablesFallback_ShouldReadRegisteredObjectWithGeneratedGetter(SqlExecutionMode mode)
    {
        const string switchName = "Bing.Data.Sql.ReflectionFallbackEnabled";
        var previous = !AppContext.TryGetSwitch(switchName, out var enabled) || enabled;
        try
        {
            AppContext.SetSwitch(switchName, false);
            var binder = CreateBinder(mode);
            var source = new Row { Value = "generated" };
            var map = new SqlParameterMap<Row>().UseSource(source).Map("Value", row => row.Value);

            var bound = Assert.IsAssignableFrom<IDapperParameterSet>(binder.Bind(map));
            Assert.Equal("generated", Assert.Single(bound.Parameters).Value);
            Assert.Equal(3, source.GeneratedReads);
        }
        finally
        {
            AppContext.SetSwitch(switchName, previous);
        }
    }

    /// <summary>每次绑定都使用独立快照，并发请求互不覆盖。</summary>
    [Fact]
    public void Map_WhenGeneratedOnly_ShouldKeepConcurrentSnapshotsIndependent()
    {
        var binder = CreateBinder(SqlExecutionMode.GeneratedOnly);
        Parallel.For(0, 32, index =>
        {
            var value = index.ToString();
            var source = new Row { Value = value };
            var map = new SqlParameterMap<Row>().UseSource(source).Map("Value", row => row.Value);
            var bound = Assert.IsAssignableFrom<IDapperParameterSet>(binder.Bind(map));
            Assert.Equal(value, Assert.Single(bound.Parameters).Value);
            Assert.Equal(3, source.GeneratedReads);
        });
    }

    /// <summary>读取失败不得污染下次绑定。</summary>
    [Fact]
    public void Map_WhenGeneratedGetterThrows_ShouldLeaveNextBindingUsable()
    {
        var binder = CreateBinder(SqlExecutionMode.GeneratedOnly);
        var source = new Row { Value = "first", ThrowOnRead = true };
        var map = new SqlParameterMap<Row>().UseSource(source).Map("Value", row => row.Value);
        Assert.Throws<InvalidOperationException>(() => binder.Bind(map));

        source.ThrowOnRead = false;
        source.Value = "next";
        var bound = Assert.IsAssignableFrom<IDapperParameterSet>(binder.Bind(map));
        Assert.Equal("next", Assert.Single(bound.Parameters).Value);
    }

    /// <summary>生成读取器保持参数源提取及映射读取的既有先后次序。</summary>
    [Fact]
    public void Map_WhenGetterChanges_ShouldMatchCompatibleReadOrder()
    {
        var model = new EntityModelMetadata(typeof(SequenceRow), "rows", null, new[]
        {
            EntityPropertyMetadata.CreateGenerated(nameof(SequenceRow.Value), typeof(int), true, false,
                generatedGetter: source => ((SequenceRow)source).Value)
        });
        var models = new RegisteredEntityModelMetadataProvider(model);
        var compatible = new DefaultSqlParameterBinder(models: models,
            options: new SqlMetadataOptions { ExecutionMode = SqlExecutionMode.Compatible });
        var strict = new DefaultSqlParameterBinder(models: models,
            options: new SqlMetadataOptions { ExecutionMode = SqlExecutionMode.GeneratedOnly });
        var compatibleSource = new SequenceRow();
        var strictSource = new SequenceRow();
        var compatibleMap = new SqlParameterMap<SequenceRow>().UseSource(compatibleSource).Map("Value", row => row.Value);
        var strictMap = new SqlParameterMap<SequenceRow>().UseSource(strictSource).Map("Value", row => row.Value);

        var expected = Assert.Single(Assert.IsAssignableFrom<IDapperParameterSet>(compatible.Bind(compatibleMap)).Parameters);
        var actual = Assert.Single(Assert.IsAssignableFrom<IDapperParameterSet>(strict.Bind(strictMap)).Parameters);
        Assert.Equal(3, expected.Value);
        Assert.Equal(expected.Value, actual.Value);
        Assert.Equal(compatibleSource.Reads, strictSource.Reads);
    }

    private static DefaultSqlParameterBinder CreateBinder(SqlExecutionMode mode)
    {
        var model = new EntityModelMetadata(typeof(Row), "rows", null, new[]
        {
            EntityPropertyMetadata.CreateGenerated(nameof(Row.Value), typeof(string), true, true,
                generatedGetter: source => ((Row)source).ReadGeneratedValue())
        });
        return new DefaultSqlParameterBinder(models: new RegisteredEntityModelMetadataProvider(model),
            options: new SqlMetadataOptions { ExecutionMode = mode });
    }

    private sealed class Row
    {
        public string Value { get; set; }
        public int GeneratedReads { get; private set; }
        public bool ThrowOnRead { get; set; }
        public string ReadGeneratedValue()
        {
            GeneratedReads++;
            if (ThrowOnRead) throw new InvalidOperationException("generated getter failed");
            return Value;
        }
    }

    private sealed class ReadProbe
    {
        public int ReadCount { get; private set; }
        public string Value { get { ReadCount++; return "source"; } }
    }

    private sealed class SequenceRow
    {
        public int Reads;
        public int Value => ++Reads;
    }
}
