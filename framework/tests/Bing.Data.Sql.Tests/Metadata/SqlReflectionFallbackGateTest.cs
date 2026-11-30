using Bing.Data.Sql.Configs;
using Bing.Data.Sql.Metadata;
using Bing.Data.Sql.Tests.Mutations;

namespace Bing.Data.Sql.Tests.Metadata;

/// <summary>
/// 检查宿主开关及生成模式下的参数和旧描述符反射边界。
/// </summary>
[Collection(SqlMutationRuntimeFeatureCollection.Name)]
public sealed class SqlReflectionFallbackGateTest
{
    /// <summary>
    /// 关闭反射回退时，参数映射不得读取普通对象属性。
    /// </summary>
    [Fact]
    public void Map_WhenHostDisablesFallback_ShouldRejectObjectBeforeReadingIt()
    {
        WithFallback(false, () =>
        {
            var source = new ReadProbe();
            var map = new SqlParameterMap<Row>().UseSource(source).Map("Value", row => row.Value);

            Assert.Throws<NotSupportedException>(() => map.GetItems());
            Assert.Equal(0, source.ReadCount);
        });
    }

    /// <summary>
    /// 关闭反射回退时，显式值与字典值仍可用于参数映射。
    /// </summary>
    [Fact]
    public void Map_WhenHostDisablesFallback_ShouldKeepExplicitAndDictionaryValues()
    {
        WithFallback(false, () =>
        {
            var source = new ReadProbe();
            var explicitMap = new SqlParameterMap<Row>().UseSource(source).Add("Value", row => row.Value, null);
            var explicitItem = Assert.Single(explicitMap.GetItems());
            Assert.True(explicitItem.ValueResolved);
            Assert.Null(explicitItem.Value);
            Assert.Equal(0, source.ReadCount);

            var dictionaryMap = new SqlParameterMap<Row>()
                .UseSource(new Dictionary<string, object> { ["value"] = "dictionary" })
                .Map("Value", row => row.Value);
            var dictionaryItem = Assert.Single(dictionaryMap.GetItems());
            Assert.True(dictionaryItem.ValueResolved);
            Assert.Equal("dictionary", dictionaryItem.Value);
        });
    }

    /// <summary>
    /// 生成模式不得为旧描述符补查生成模型缺少的反射属性。
    /// </summary>
    [Fact]
    public void Descriptor_WhenGeneratedOnly_ShouldRejectMissingPropertyInfo()
    {
        WithFallback(true, () =>
        {
            var resolver = CreateResolver(CreateGeneratedModel(), SqlExecutionMode.GeneratedOnly);
            Assert.Throws<NotSupportedException>(() => resolver.GetDescriptor(typeof(Row)));
        });
    }

    /// <summary>
    /// 宿主关闭反射回退时，兼容模式也不得为旧描述符补查属性。
    /// </summary>
    [Fact]
    public void Descriptor_WhenHostDisablesFallback_ShouldRejectMissingPropertyInfo()
    {
        WithFallback(false, () =>
        {
            var resolver = CreateResolver(CreateGeneratedModel(), SqlExecutionMode.Compatible);
            Assert.Throws<NotSupportedException>(() => resolver.GetDescriptor(typeof(Row)));
        });
    }

    /// <summary>
    /// 严格模式保留已提供的属性描述，不重新查找成员。
    /// </summary>
    [Fact]
    public void Descriptor_WhenPropertyInfoAlreadyExists_ShouldReturnItInStrictMode()
    {
        var property = typeof(Row).GetProperty(nameof(Row.Value));
        var model = new EntityModelMetadata(typeof(Row), "rows", null,
            new[] { new EntityPropertyMetadata(property, isKey: true) });

        WithFallback(false, () =>
        {
            var resolver = CreateResolver(model, SqlExecutionMode.GeneratedOnly);
            var descriptor = resolver.GetDescriptor(typeof(Row));
            Assert.Same(property, Assert.Single(descriptor.Properties));
            Assert.Same(property, Assert.Single(descriptor.KeyProperties));
        });
    }

    /// <summary>外部传入的兼容组合提供器不能绕过当前解析器的严格门控。</summary>
    [Theory]
    [InlineData(true, SqlExecutionMode.GeneratedOnly)]
    [InlineData(false, SqlExecutionMode.Compatible)]
    public void Descriptor_WhenStrictWithCompatibleComposite_ShouldRejectUnregisteredModel(bool enabled,
        SqlExecutionMode mode)
    {
        CompositeEntityModelMetadataProvider provider = null;
        WithFallback(true, () => provider = new CompositeEntityModelMetadataProvider());
        WithFallback(enabled, () =>
        {
            var resolver = new DefaultEntityMappingResolver(provider, options: new SqlMetadataOptions
                { ExecutionMode = mode });
            Assert.Throws<NotSupportedException>(() => resolver.GetDescriptor(typeof(UnregisteredRow)));
        });
    }

    /// <summary>兼容组合中的显式注册模型仍可用于严格描述符。</summary>
    [Fact]
    public void Descriptor_WhenStrictWithCompatibleComposite_ShouldKeepRegisteredModel()
    {
        var property = typeof(Row).GetProperty(nameof(Row.Value));
        var model = new EntityModelMetadata(typeof(Row), "rows", null,
            new[] { new EntityPropertyMetadata(property, isKey: true) });
        WithFallback(true, () =>
        {
            var provider = new CompositeEntityModelMetadataProvider(new[]
            {
                new RegisteredEntityModelMetadataProvider(model)
            });
            var resolver = new DefaultEntityMappingResolver(provider, options: new SqlMetadataOptions
                { ExecutionMode = SqlExecutionMode.GeneratedOnly });
            Assert.Same(property, Assert.Single(resolver.GetDescriptor(typeof(Row)).Properties));
        });
    }

    /// <summary>正常映射入口同样不能缓存兼容组合中的反射回退。</summary>
    [Fact]
    public void Resolve_WhenStrictWithCompatibleComposite_ShouldRejectUnregisteredOnEachAttempt()
    {
        WithFallback(true, () =>
        {
            var provider = new CompositeEntityModelMetadataProvider();
            var resolver = new DefaultEntityMappingResolver(provider, options: new SqlMetadataOptions
                { ExecutionMode = SqlExecutionMode.GeneratedOnly });
            Assert.Throws<NotSupportedException>(() => resolver.Resolve(typeof(UnregisteredRow), null));
            Assert.Throws<NotSupportedException>(() => resolver.Resolve(typeof(UnregisteredRow), null));
        });
    }

    /// <summary>明确登记的静态模型仍可命中原有映射缓存。</summary>
    [Fact]
    public void Resolve_WhenStrictWithCompatibleComposite_ShouldCacheRegisteredModel()
    {
        WithFallback(true, () =>
        {
            var model = CreateGeneratedModel();
            var provider = new CompositeEntityModelMetadataProvider(new[]
            {
                new RegisteredEntityModelMetadataProvider(model)
            });
            var resolver = new DefaultEntityMappingResolver(provider, options: new SqlMetadataOptions
                { ExecutionMode = SqlExecutionMode.GeneratedOnly });
            Assert.Same(resolver.Resolve(typeof(Row), null), resolver.Resolve(typeof(Row), null));
        });
    }

    /// <summary>同一解析器的暖缓存与新解析器在关闭反射回退后应一致拒绝未登记模型。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Resolve_WhenHostFallbackDisabledAfterWarmup_ShouldRejectUnregisteredWarmAndCold(bool suppliedComposite)
    {
        WithFallback(true, () =>
        {
            var resolver = suppliedComposite
                ? new DefaultEntityMappingResolver(new CompositeEntityModelMetadataProvider())
                : new DefaultEntityMappingResolver();
            var mapping = resolver.Resolve(typeof(UnregisteredRow), null);
            Assert.Equal(1, resolver.MappingCacheCount);

            WithFallback(false, () =>
            {
                var coldResolver = new DefaultEntityMappingResolver();
                Assert.Throws<NotSupportedException>(() => coldResolver.Resolve(typeof(UnregisteredRow), null));
                Assert.Equal(0, coldResolver.MappingCacheCount);
                Assert.Throws<NotSupportedException>(() => resolver.GetDescriptor(typeof(UnregisteredRow)));
                Assert.Throws<NotSupportedException>(() => resolver.Resolve(typeof(UnregisteredRow), null));
                Assert.Equal(1, resolver.MappingCacheCount);
            });

            Assert.Same(mapping, resolver.Resolve(typeof(UnregisteredRow), null));
        });
    }

    /// <summary>直接注入的空提供器触发约定回退后，暖缓存也必须遵守宿主开关。</summary>
    [Fact]
    public void Resolve_WhenHostFallbackDisabledAfterWarmup_ShouldRejectUnregisteredCustomProvider()
    {
        WithFallback(true, () =>
        {
            var provider = new MissingModelProvider();
            var resolver = new DefaultEntityMappingResolver(provider);
            var mapping = resolver.Resolve(typeof(UnregisteredRow), null);
            WithFallback(false, () =>
            {
                Assert.Throws<NotSupportedException>(() =>
                    new DefaultEntityMappingResolver(provider).Resolve(typeof(UnregisteredRow), null));
                Assert.Throws<NotSupportedException>(() => resolver.Resolve(typeof(UnregisteredRow), null));
            });
            Assert.Same(mapping, resolver.Resolve(typeof(UnregisteredRow), null));
        });
    }

    /// <summary>冷路径拒绝后恢复反射回退，同一实例应能重试且正常缓存。</summary>
    [Fact]
    public void Resolve_WhenHostFallbackReenabledAfterColdRejection_ShouldRetryWithoutCachePoisoning()
    {
        WithFallback(true, () =>
        {
            var resolver = new DefaultEntityMappingResolver(new CompositeEntityModelMetadataProvider());
            WithFallback(false, () =>
            {
                Assert.Throws<NotSupportedException>(() => resolver.Resolve(typeof(UnregisteredRow), null));
                Assert.Throws<NotSupportedException>(() => resolver.Resolve(typeof(UnregisteredRow), null));
                Assert.Equal(0, resolver.MappingCacheCount);
            });

            var mapping = resolver.Resolve(typeof(UnregisteredRow), null);
            Assert.NotNull(mapping);
            Assert.Same(mapping, resolver.Resolve(typeof(UnregisteredRow), null));
            Assert.Equal(1, resolver.MappingCacheCount);
        });
    }

    /// <summary>已登记模型在宿主切换前后继续复用同一最终映射。</summary>
    [Fact]
    public void Resolve_WhenHostFallbackDisabledAfterWarmup_ShouldReuseRegisteredMapping()
    {
        WithFallback(true, () =>
        {
            var provider = new CompositeEntityModelMetadataProvider(new[]
            {
                new RegisteredEntityModelMetadataProvider(CreateGeneratedModel())
            });
            var resolver = new DefaultEntityMappingResolver(provider);
            var mapping = resolver.Resolve(typeof(Row), null);

            WithFallback(false, () => Assert.Same(mapping, resolver.Resolve(typeof(Row), null)));
            Assert.Same(mapping, resolver.Resolve(typeof(Row), null));
            Assert.Equal(1, resolver.MappingCacheCount);
        });
    }

    /// <summary>首次严格解析已登记模型只读取一次元数据，保留冷路径的提供器调用时序。</summary>
    [Fact]
    public void Resolve_WhenHostFallbackDisabledOnColdCache_ShouldLoadRegisteredMetadataOnce()
    {
        WithFallback(false, () =>
        {
            var provider = new CountingModelProvider(CreateGeneratedModel());
            var resolver = new DefaultEntityMappingResolver(new CompositeEntityModelMetadataProvider(new[] { provider }));
            var mapping = resolver.Resolve(typeof(Row), null);
            Assert.Equal(1, provider.Calls);
            Assert.Same(mapping, resolver.Resolve(typeof(Row), null));
            Assert.Equal(2, provider.Calls);
        });
    }

    /// <summary>宿主关闭回退后并发命中仍复用映射，并为每次解析检查模型准入。</summary>
    [Fact]
    public void Resolve_WhenHostFallbackDisabledAndRegisteredConcurrently_ShouldReuseMapping()
    {
        WithFallback(true, () =>
        {
            var provider = new CountingModelProvider(CreateGeneratedModel());
            var resolver = new DefaultEntityMappingResolver(new CompositeEntityModelMetadataProvider(new[] { provider }));
            var mapping = resolver.Resolve(typeof(Row), null);
            var callsBefore = provider.Calls;
            WithFallback(false, () =>
            {
                var mappings = new EntityMappingMetadata[32];
                Parallel.For(0, mappings.Length, i => mappings[i] = resolver.Resolve(typeof(Row), null));
                Assert.All(mappings, item => Assert.Same(mapping, item));
                Assert.Equal(callsBefore + mappings.Length, provider.Calls);
                Assert.Equal(1, resolver.MappingCacheCount);
            });
        });
    }

    /// <summary>固定生成模式并发解析已登记模型时仍只加载一次元数据。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Resolve_WhenGeneratedOnlyAndConcurrent_ShouldLoadRegisteredMetadataOnce(bool hostFallback)
    {
        WithFallback(hostFallback, () =>
        {
            var provider = new CountingModelProvider(CreateGeneratedModel());
            var composite = new CompositeEntityModelMetadataProvider(new[] { provider });
            var resolver = new DefaultEntityMappingResolver(composite, options: new SqlMetadataOptions
                { ExecutionMode = SqlExecutionMode.GeneratedOnly });
            var mappings = new EntityMappingMetadata[32];
            Parallel.For(0, mappings.Length, i => mappings[i] = resolver.Resolve(typeof(Row), null));

            Assert.All(mappings, mapping => Assert.Same(mappings[0], mapping));
            Assert.Equal(1, provider.Calls);
        });
    }

    /// <summary>宿主关闭回退时仍应保留派生解析器提供模型的扩展点。</summary>
    [Fact]
    public void Resolve_WhenHostFallbackDisabled_ShouldRespectOverriddenModelProvider()
    {
        WithFallback(true, () =>
        {
            var resolver = new StaticModelResolver();
            var mapping = resolver.Resolve(typeof(Row), null);
            WithFallback(false, () => Assert.Same(mapping, resolver.Resolve(typeof(Row), null)));
        });
    }

    /// <summary>
    /// 现有参数源解析器应在宿主关闭回退时保留字典并拒绝普通对象。
    /// </summary>
    [Fact]
    public void SourceResolver_WhenHostDisablesFallback_ShouldOnlyReadStructuredSource()
    {
        WithFallback(false, () =>
        {
            var resolver = new DefaultSqlParameterSourceResolver();
            var source = new ReadProbe();
            Assert.Throws<NotSupportedException>(() => resolver.TryResolve(source, "Value", out _));
            Assert.Equal(0, source.ReadCount);
            Assert.True(resolver.TryResolve(new Dictionary<string, object> { ["value"] = 7 }, "@Value", out var value));
            Assert.Equal(7, value);
        });
    }

    private static EntityModelMetadata CreateGeneratedModel() => new(typeof(Row), "rows", null,
        new[] { EntityPropertyMetadata.CreateGenerated(nameof(Row.Value), typeof(string), true, true, isKey: true) });

    private static DefaultEntityMappingResolver CreateResolver(EntityModelMetadata model, SqlExecutionMode mode) =>
        new(new RegisteredEntityModelMetadataProvider(model), options: new SqlMetadataOptions { ExecutionMode = mode });

    private static void WithFallback(bool enabled, Action action)
    {
        var hadValue = AppContext.TryGetSwitch(SqlRuntimeFeatures.ReflectionFallbackSwitch, out var previous);
        AppContext.SetSwitch(SqlRuntimeFeatures.ReflectionFallbackSwitch, enabled);
        try { action(); }
        finally { AppContext.SetSwitch(SqlRuntimeFeatures.ReflectionFallbackSwitch, hadValue ? previous : true); }
    }

    private sealed class MissingModelProvider : IEntityModelMetadataProvider
    {
        public EntityModelMetadata GetMetadata(Type entityType) => null;
        public EntityModelMetadata GetMetadata<TEntity>() => null;
    }

    private sealed class CountingModelProvider : IEntityModelMetadataProvider
    {
        private readonly EntityModelMetadata _model;
        private int _calls;
        public CountingModelProvider(EntityModelMetadata model) => _model = model;
        public int Calls => System.Threading.Volatile.Read(ref _calls);
        public EntityModelMetadata GetMetadata(Type entityType)
        {
            System.Threading.Interlocked.Increment(ref _calls);
            return entityType == _model.EntityType ? _model : null;
        }
        public EntityModelMetadata GetMetadata<TEntity>() => GetMetadata(typeof(TEntity));
    }

    private sealed class StaticModelResolver : DefaultEntityMappingResolver
    {
        protected override EntityModelMetadata GetModelMetadata(Type entityType) => CreateGeneratedModel();
    }

    private sealed class Row { public string Value { get; set; } }

    private sealed class UnregisteredRow { public int Value { get; set; } }

    private sealed class ReadProbe
    {
        public int ReadCount { get; private set; }
        public string Value { get { ReadCount++; return "source"; } }
    }
}
