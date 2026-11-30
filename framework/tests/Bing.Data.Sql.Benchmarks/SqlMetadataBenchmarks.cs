using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading.Tasks;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Running;
using Bing.Data.Enums;
using Bing.Data.Sql.Builders;
using Bing.Data.Sql.Builders.Core;
using Bing.Data.Sql.Builders.Params;
using Bing.Data.Sql.Configs;
using Bing.Data.Sql.Metadata;

namespace Bing.Data.Sql.Benchmarks;

/// <summary>
/// SQL 元数据与结构化表引用性能基线。
/// </summary>
[MemoryDiagnoser]
[SimpleJob(launchCount: 3, warmupCount: 6, iterationCount: 15, id: "FormalHost")]
public class SqlMetadataBenchmarks
{
    /// <summary>
    /// 容量已满时用于测量未准入映射解析的解析器。
    /// </summary>
    private DefaultEntityMappingResolver _boundedMappingResolver;

    /// <summary>
    /// 容量已满时用于测量 LRU 淘汰映射解析的解析器。
    /// </summary>
    private DefaultEntityMappingResolver _lruMappingResolver;

    /// <summary>
    /// 基础映射解析基准使用的解析器。
    /// </summary>
    private DefaultEntityMappingResolver _mappingResolver;

    /// <summary>
    /// 版本化映射快照基准使用的解析器。
    /// </summary>
    private VersionedEntityMappingResolver _versionedMappingResolver;

    /// <summary>
    /// 当前参数规模下的实体映射配置。
    /// </summary>
    private EntityMappingOptions[] _mappingConfigurations;

    /// <summary>
    /// 物理对象名称格式化器。
    /// </summary>
    private readonly DefaultSqlObjectNameFormatter _formatter = new();

    /// <summary>
    /// 元数据基准使用的 SQL 方言。
    /// </summary>
    private readonly BenchmarkDialect _dialect = new();

    /// <summary>
    /// 元数据解析基准使用的数据库上下文。
    /// </summary>
    private readonly DatabaseContext _databaseContext = new()
    {
        DbKey = "benchmark",
        DataSource = new SqlDataSourceDescriptor { DatabaseType = DatabaseType.SqlServer }
    };
    /// <summary>
    /// 容量已满时未准入映射使用的数据库上下文。
    /// </summary>
    private readonly DatabaseContext _boundedMappingContext = new()
    {
        DbKey = "benchmark",
        MappingProfile = "uncached",
        DataSource = new SqlDataSourceDescriptor { DatabaseType = DatabaseType.SqlServer }
    };
    /// <summary>
    /// LRU 基线中已缓存的数据库上下文。
    /// </summary>
    private readonly DatabaseContext _lruCachedMappingContext = new()
    {
        DbKey = "benchmark",
        MappingProfile = "cached",
        DataSource = new SqlDataSourceDescriptor { DatabaseType = DatabaseType.SqlServer }
    };
    /// <summary>
    /// LRU 基线中用于触发淘汰的数据库上下文。
    /// </summary>
    private readonly DatabaseContext _lruEvictingMappingContext = new()
    {
        DbKey = "benchmark",
        MappingProfile = "evicting",
        DataSource = new SqlDataSourceDescriptor { DatabaseType = DatabaseType.SqlServer }
    };

    /// <summary>
    /// 指示当前迭代是否使用触发 LRU 淘汰的上下文。
    /// </summary>
    private bool _useLruEvictingContext;

    /// <summary>
    /// SQL Server 格式化基准使用的表引用。
    /// </summary>
    private readonly SqlTableReference _reference = new()
    {
        Database = "benchmark",
        Schema = "dbo",
        TableName = "orders",
        Alias = "o"
    };

    /// <summary>
    /// MySQL 格式化基准使用的表引用。
    /// </summary>
    private readonly SqlTableReference _mySqlReference = new()
    {
        Schema = "benchmark",
        TableName = "orders",
        Alias = "o"
    };

    /// <summary>
    /// 元数据基准使用的 SQL Builder。
    /// </summary>
    private BenchmarkBuilder _builder;

    /// <summary>
    /// 获取或设置映射配置规模。
    /// </summary>
    [Params(1, 10, 100)]
    public int MappingConfigurationCount { get; set; }

    /// <summary>
    /// 初始化 Builder 基线状态。
    /// </summary>
    [GlobalSetup]
    public void Setup()
    {
        _mappingConfigurations = Enumerable.Range(0, MappingConfigurationCount)
            .Select(index => new EntityMappingOptions
            {
                EntityType = typeof(BenchmarkEntity),
                MappingProfile = $"profile-{index}",
                TableName = $"orders_{index}"
            }).ToArray();
        var metadataOptions = new SqlMetadataOptions();
        foreach (var mapping in _mappingConfigurations)
            metadataOptions.EntityMappings.Add(mapping);
        _mappingResolver = new DefaultEntityMappingResolver(options: metadataOptions);
        _versionedMappingResolver = new VersionedEntityMappingResolver(options: metadataOptions);
        _databaseContext.MappingProfile = $"profile-{MappingConfigurationCount - 1}";
        var boundedOptions = new SqlMetadataOptions { EntityMappingCacheCapacity = 1 };
        boundedOptions.EntityMappings.Add(new EntityMappingOptions
        {
            EntityType = typeof(BenchmarkEntity),
            MappingProfile = "cached",
            TableName = "orders_cached"
        });
        boundedOptions.EntityMappings.Add(new EntityMappingOptions
        {
            EntityType = typeof(BenchmarkEntity),
            MappingProfile = "uncached",
            TableName = "orders_uncached"
        });
        _boundedMappingResolver = new DefaultEntityMappingResolver(options: boundedOptions);
        _boundedMappingResolver.Resolve(typeof(BenchmarkEntity), new DatabaseContext
        {
            DbKey = "benchmark",
            MappingProfile = "cached",
            DataSource = new SqlDataSourceDescriptor { DatabaseType = DatabaseType.SqlServer }
        });
        var lruOptions = new SqlMetadataOptions
        {
            EntityMappingCacheCapacity = 1,
            EntityMappingCacheEvictionPolicy = EntityMappingCacheEvictionPolicy.LeastRecentlyUsed
        };
        lruOptions.EntityMappings.Add(new EntityMappingOptions
        {
            EntityType = typeof(BenchmarkEntity),
            MappingProfile = "cached",
            TableName = "orders_cached"
        });
        lruOptions.EntityMappings.Add(new EntityMappingOptions
        {
            EntityType = typeof(BenchmarkEntity),
            MappingProfile = "evicting",
            TableName = "orders_evicting"
        });
        _lruMappingResolver = new DefaultEntityMappingResolver(options: lruOptions);
        _lruMappingResolver.Resolve(typeof(BenchmarkEntity), _lruCachedMappingContext);
        _useLruEvictingContext = true;
        _builder = new BenchmarkBuilder();
        _builder.FromClause.From(_reference);
    }

    /// <summary>
    /// 测量实体映射缓存命中性能。
    /// </summary>
    /// <returns>实体映射元数据。</returns>
    [Benchmark]
    public EntityMappingMetadata ResolveMappingCacheHit() =>
        _mappingResolver.Resolve(typeof(BenchmarkEntity), _databaseContext);

    /// <summary>
    /// 测量未命中实例缓存时的实体映射解析性能。
    /// </summary>
    /// <returns>实体映射元数据。</returns>
    [Benchmark]
    public EntityMappingMetadata ResolveMappingCold()
    {
        _mappingConfigurations = Enumerable.Range(0, MappingConfigurationCount)
            .Select(index => new EntityMappingOptions
            {
                EntityType = typeof(BenchmarkEntity),
                MappingProfile = $"profile-{index}",
                TableName = $"orders_{index}"
            }).ToArray();
        var metadataOptions = new SqlMetadataOptions();
        foreach (var mapping in _mappingConfigurations)
            metadataOptions.EntityMappings.Add(mapping);
        return new DefaultEntityMappingResolver(options: metadataOptions).Resolve(typeof(BenchmarkEntity),
            _databaseContext);
    }

    /// <summary>
    /// 测量有界缓存已满时不准入新最终映射的解析性能。
    /// </summary>
    /// <returns>未缓存但与当前路由匹配的实体映射元数据。</returns>
    [Benchmark]
    public EntityMappingMetadata ResolveMappingWhenBoundedCacheIsFull() =>
        _boundedMappingResolver.Resolve(typeof(BenchmarkEntity), _boundedMappingContext);

    /// <summary>
    /// 测量有界 LRU 缓存交替路由时的淘汰及新映射准入成本。
    /// </summary>
    /// <returns>当前路由对应的最终映射元数据。</returns>
    [Benchmark]
    public EntityMappingMetadata ResolveMappingWhenLruCacheEvicts()
    {
        var context = _useLruEvictingContext ? _lruEvictingMappingContext : _lruCachedMappingContext;
        _useLruEvictingContext = !_useLruEvictingContext;
        return _lruMappingResolver.Resolve(typeof(BenchmarkEntity), context);
    }

    /// <summary>
    /// 测量完整映射配置快照的发布成本。
    /// </summary>
    /// <returns>新发布的映射版本号。</returns>
    [Benchmark]
    public long PublishMappingSnapshot() =>
        _versionedMappingResolver.PublishMappings(_mappingConfigurations);

    /// <summary>
    /// 测量多个独立路由并发首次解析的总成本。
    /// </summary>
    [Benchmark]
    public void ResolveDistinctMappingsConcurrently()
    {
        var options = new SqlMetadataOptions();
        foreach (var mapping in _mappingConfigurations)
            options.EntityMappings.Add(mapping);
        var resolver = new DefaultEntityMappingResolver(options: options);
        Parallel.For(0, MappingConfigurationCount, index =>
            resolver.Resolve(typeof(BenchmarkEntity), new DatabaseContext
            {
                DbKey = "benchmark",
                MappingProfile = $"profile-{index}",
                DataSource = new SqlDataSourceDescriptor { DatabaseType = DatabaseType.SqlServer }
            }));
    }
    /// <summary>
    /// 测量结构化表对象名称格式化性能。
    /// </summary>
    /// <returns>格式化后的 SQL 对象名称。</returns>
    [Benchmark]
    public string FormatStructuredTableReference() =>
        _formatter.Format(_reference, _dialect, DatabaseType.SqlServer);

    /// <summary>
    /// 测量 MySQL 结构化表对象名称格式化性能。
    /// </summary>
    /// <returns>格式化后的 SQL 对象名称。</returns>
    [Benchmark]
    public string FormatMySqlStructuredTableReference() =>
        _formatter.Format(_mySqlReference, _dialect, DatabaseType.MySql);

    /// <summary>
    /// 测量仅包含结构化 From 的重复渲染性能。
    /// </summary>
    /// <returns>渲染后的 From SQL。</returns>
    [Benchmark]
    public string RenderStructuredFrom() => _builder.FromClause.ToSql();

    /// <summary>
    /// 测量包含结构化 From 与 Join 的渲染性能。
    /// </summary>
    /// <returns>渲染后的 From 和 Join SQL。</returns>
    [Benchmark]
    public string RenderStructuredFromAndJoin()
    {
        var builder = new BenchmarkBuilder();
        builder.FromClause.From(_reference);
        builder.JoinClause.Join(new SqlTableReference
        {
            Database = "benchmark",
            Schema = "dbo",
            TableName = "customers",
            Alias = "c"
        });
        return $"{builder.FromClause.ToSql()} {builder.JoinClause.ToSql()}";
    }

    /// <summary>
    /// 测量包含结构化 From 的 Builder 克隆性能。
    /// </summary>
    /// <returns>克隆后的 SQL Builder。</returns>
    [Benchmark]
    public ISqlBuilder CloneBuilder() => _builder.Clone();

    /// <summary>
    /// 映射元数据基准使用的实体模型。
    /// </summary>
    private sealed class BenchmarkEntity
    {
        /// <summary>
        /// 获取或设置实体标识。
        /// </summary>
        public int Id { get; set; }
    }

    /// <summary>
    /// 为元数据基准构造 SQL 的测试 Builder。
    /// </summary>
    private sealed class BenchmarkBuilder : SqlBuilderBase
    {
        /// <summary>
        /// 初始化一个 <see cref="BenchmarkBuilder"/> 类型的实例。
        /// </summary>
        /// <param name="parameterManager">用于管理 SQL 参数的实例。</param>
        public BenchmarkBuilder(IParameterManager parameterManager = null)
            : base(BenchmarkSqlProvider.Instance, SqlBuilderServices.CreateDefault(), parameterManager)
        {
        }

        /// <inheritdoc />
        protected override SqlBuilderBase CreateBuilder(IParameterManager parameterManager) =>
            new BenchmarkBuilder(parameterManager);
    }

    /// <summary>
    /// 为元数据基准配置 SQL Server 风格的 Provider。
    /// </summary>
    private sealed class BenchmarkSqlProvider : ISqlProvider
    {
        /// <summary>
        /// 获取共享的基准 Provider 实例。
        /// </summary>
        public static BenchmarkSqlProvider Instance { get; } = new();

        /// <inheritdoc />
        public string Key => "benchmark.sqlserver";

        /// <inheritdoc />
        public DatabaseType DatabaseType => DatabaseType.SqlServer;

        /// <inheritdoc />
        public IDialect Dialect { get; } = new BenchmarkDialect();

        /// <inheritdoc />
        public ISqlClauseFactory ClauseFactory { get; } = new DefaultSqlClauseFactory();

        /// <inheritdoc />
        public ISqlTableReferenceParser TableReferenceParser => DefaultSqlTableReferenceParser.Instance;

        /// <inheritdoc />
        public ISqlPaginationRenderer PaginationRenderer { get; } = new BenchmarkPaginationRenderer();

        /// <inheritdoc />
        public IParameterManagerFactory ParameterManagerFactory => DefaultParameterManagerFactory.Instance;

        /// <inheritdoc />
        public IParamLiteralsResolver ParamLiteralsResolver { get; } = new ParamLiteralsResolver();
    }

    /// <summary>
    /// 输出 SQL Server 分页子句的基准实现。
    /// </summary>
    private sealed class BenchmarkPaginationRenderer : ISqlPaginationRenderer
    {
        /// <inheritdoc />
        public string Render(string offsetParameterName, string limitParameterName) =>
            $"Offset {offsetParameterName} Rows Fetch Next {limitParameterName} Rows Only";
    }

    /// <summary>
    /// 使用 SQL Server 标识符规则的元数据基准方言。
    /// </summary>
    private sealed class BenchmarkDialect : DialectBase
    {
        /// <inheritdoc />
        public override char OpeningIdentifier => '[';

        /// <inheritdoc />
        public override char ClosingIdentifier => ']';

        /// <inheritdoc />
        public override string GetPrefix() => "@";
    }
}

/// <summary>
/// 参数管理器快照性能基线。
/// </summary>
[MemoryDiagnoser]
[SimpleJob(launchCount: 3, warmupCount: 6, iterationCount: 15, id: "FormalHost")]
public class ParameterManagerSnapshotBenchmarks
{
    /// <summary>
    /// 用于快照测试的参数管理器。
    /// </summary>
    private ParameterManager _parameterManager;

    /// <summary>
    /// 获取或设置参数集合规模。
    /// </summary>
    [Params(10, 100, 1000)]
    public int ParameterCount { get; set; }

    /// <summary>
    /// 初始化指定规模的增强参数集合。
    /// </summary>
    [GlobalSetup]
    public void Setup()
    {
        _parameterManager = new ParameterManager(new SnapshotBenchmarkDialect());
        for (var index = 0; index < ParameterCount; index++)
        {
            _parameterManager.Add(new SqlParam($"value_{index}", index, DbType.Int32)
            {
                OriginalValue = index,
                MetadataLevel = SqlParameterMetadataLevel.Full,
                Source = SqlParameterSource.Manual,
                StorageKind = ColumnStorageKind.Number
            });
        }
    }

    /// <summary>
    /// 测量基础参数值快照。
    /// </summary>
    /// <returns>独立的参数值快照。</returns>
    [Benchmark]
    public IReadOnlyDictionary<string, object> GetParamsSnapshot() => _parameterManager.GetParams();

    /// <summary>
    /// 测量用于数据库执行的参数值快照。
    /// </summary>
    /// <returns>独立的执行参数值快照。</returns>
    [Benchmark]
    public IReadOnlyDictionary<string, object> ExportValuesSnapshot() => _parameterManager.ExportValues();

    /// <summary>
    /// 测量包含独立 SqlParam 容器复制的增强参数快照。
    /// </summary>
    /// <returns>独立的增强参数元数据快照。</returns>
    [Benchmark]
    public IReadOnlyDictionary<string, SqlParam> GetSqlParamsSnapshot() => _parameterManager.GetSqlParams();

    /// <summary>
    /// 参数快照基准使用的 SQL 方言。
    /// </summary>
    private sealed class SnapshotBenchmarkDialect : DialectBase
    {
        /// <inheritdoc />
        public override char OpeningIdentifier => '[';

        /// <inheritdoc />
        public override char ClosingIdentifier => ']';

        /// <inheritdoc />
        public override string GetPrefix() => "@";
    }
}

/// <summary>
/// 启动 SQL 基准程序并选择要运行的基准集合。
/// </summary>
internal static class Program
{
    /// <summary>
    /// 根据命令行参数运行基准测试。
    /// </summary>
    /// <param name="args">传递给基准程序的命令行参数。</param>
    private static void Main(string[] args)
    {
        if (args.Length == 5 && args[0] == "--collection-cold" && args[3] == "--output")
        {
            Environment.ExitCode = SqlCollectionPerformanceBenchmarks.RunCold(args[1], int.Parse(args[2]), args[4]);
            return;
        }
        if (args.Contains("--collection-performance-probe", StringComparer.OrdinalIgnoreCase))
        {
            var index = Array.IndexOf(args, "--output");
            if (index < 0 || index + 1 >= args.Length) throw new ArgumentException("--output <json-path> is required.");
            Environment.ExitCode = SqlCollectionPerformanceBenchmarks.RunProbe(args[index + 1]);
            return;
        }
        if (args.Length > 0 && args[0] == "--capacity-probe")
        {
            Environment.ExitCode = SqlCapacityProbe.RunAsync(args).GetAwaiter().GetResult();
            return;
        }
        if (args.Length > 0 && args[0] is "--mixed-capacity-probe" or "--mixed-stage-probe")
        {
            Environment.ExitCode = SqlMixedCapacityProbe.RunAsync(args).GetAwaiter().GetResult();
            return;
        }
        if (args.Contains("--generated-many-predicates-probe", StringComparer.OrdinalIgnoreCase))
        {
            var index = Array.IndexOf(args, "--output");
            if (index < 0 || index + 1 >= args.Length) throw new ArgumentException("--output <json-path> is required.");
            Environment.ExitCode = SqlGeneratedManyPredicatesProbe.Run(args[index + 1]);
            return;
        }
        if (args.Contains("--generated-join-template-probe", StringComparer.OrdinalIgnoreCase))
        {
            var index = Array.IndexOf(args, "--output");
            if (index < 0 || index + 1 >= args.Length) throw new ArgumentException("--output <json-path> is required.");
            Environment.ExitCode = SqlGeneratedJoinTemplateBenchmarks.RunProbe(args[index + 1]);
            return;
        }
        if (args.Contains("--generated-join-whereif-template-probe", StringComparer.OrdinalIgnoreCase))
        {
            var index = Array.IndexOf(args, "--output");
            if (index < 0 || index + 1 >= args.Length) throw new ArgumentException("--output <json-path> is required.");
            Environment.ExitCode = SqlGeneratedJoinTemplateBenchmarks.RunOptionalWhereIfProbe(args[index + 1]);
            return;
        }
        if (args.Contains("--generated-negated-group-template-probe", StringComparer.OrdinalIgnoreCase))
        {
            var index = Array.IndexOf(args, "--output");
            if (index < 0 || index + 1 >= args.Length) throw new ArgumentException("--output <json-path> is required.");
            Environment.ExitCode = SqlGeneratedCompositeCollectionTemplateBenchmarks.RunNegatedGroupProbe(args[index + 1]);
            return;
        }
        if (args.Contains("--generated-composite-collection-template-probe", StringComparer.OrdinalIgnoreCase))
        {
            var index = Array.IndexOf(args, "--output");
            if (index < 0 || index + 1 >= args.Length) throw new ArgumentException("--output <json-path> is required.");
            Environment.ExitCode = SqlGeneratedCompositeCollectionTemplateBenchmarks.RunProbe(args[index + 1]);
            return;
        }
        if (args.Contains("--generated-multislot-template-probe", StringComparer.OrdinalIgnoreCase))
        {
            var index = Array.IndexOf(args, "--output");
            if (index < 0 || index + 1 >= args.Length) throw new ArgumentException("--output <json-path> is required.");
            Environment.ExitCode = SqlGeneratedMultiSlotTemplateBenchmarks.RunProbe(args[index + 1]);
            return;
        }
        if (args.Contains("--generated-query-template-probe", StringComparer.OrdinalIgnoreCase))
        {
            var index = Array.IndexOf(args, "--output");
            if (index < 0 || index + 1 >= args.Length) throw new ArgumentException("--output <json-path> is required.");
            Environment.ExitCode = SqlGeneratedQueryTemplateBenchmarks.RunAllocationProbe(args[index + 1]);
            return;
        }
        if (args.Contains("--excluded-template-probe", StringComparer.OrdinalIgnoreCase))
        {
            var index = Array.IndexOf(args, "--output");
            if (index < 0 || index + 1 >= args.Length) throw new ArgumentException("--output <json-path> is required.");
            Environment.ExitCode = SqlCachedPredicateBenchmarks.RunExcludedProbe(args[index + 1]);
            return;
        }
        if (args.Contains("--cached-predicate-probe", StringComparer.OrdinalIgnoreCase))
        {
            var index = Array.IndexOf(args, "--output");
            if (index < 0 || index + 1 >= args.Length) throw new ArgumentException("--output <json-path> is required.");
            Environment.ExitCode = SqlCachedPredicateBenchmarks.RunAllocationProbe(args[index + 1]);
            return;
        }
        if (args.Contains("--generated-key-insert-probe", StringComparer.OrdinalIgnoreCase))
        {
            var index = Array.IndexOf(args, "--output");
            if (index < 0 || index + 1 >= args.Length) throw new ArgumentException("--output <json-path> is required.");
            Environment.ExitCode = SqlGeneratedKeyInsertBenchmarks.RunAllocationProbe(args[index + 1]);
            return;
        }
        if (args.Contains("--generated-mutation-probe", StringComparer.OrdinalIgnoreCase))
        {
            var index = Array.IndexOf(args, "--output");
            if (index < 0 || index + 1 >= args.Length) throw new ArgumentException("--output <json-path> is required.");
            Environment.ExitCode = SqlGeneratedMutationBenchmarks.RunAllocationProbe(args[index + 1]);
            return;
        }
        if (args.Contains("--generated-mutation-columns-probe", StringComparer.OrdinalIgnoreCase))
        {
            var index = Array.IndexOf(args, "--output");
            if (index < 0 || index + 1 >= args.Length) throw new ArgumentException("--output <json-path> is required.");
            Environment.ExitCode = SqlGeneratedMutationColumnsBenchmarks.RunAllocationProbe(args[index + 1]);
            return;
        }
        if (args.Contains("--generated-mutation-rows-probe", StringComparer.OrdinalIgnoreCase))
        {
            var index = Array.IndexOf(args, "--output");
            if (index < 0 || index + 1 >= args.Length) throw new ArgumentException("--output <json-path> is required.");
            Environment.ExitCode = SqlGeneratedMutationRowsBenchmarks.RunAllocationProbe(args[index + 1]);
            return;
        }
        if (args.Contains("--query-retention-probe", StringComparer.OrdinalIgnoreCase))
        {
            var index = Array.IndexOf(args, "--output");
            if (index < 0 || index + 1 >= args.Length) throw new ArgumentException("--output <json-path> is required.");
            Environment.ExitCode = SqlQueryRetentionProbe.Run(args[index + 1]);
            return;
        }
        if (args.Contains("--query-plan-freeze-probe", StringComparer.OrdinalIgnoreCase))
        {
            var index = Array.FindIndex(args, argument =>
                string.Equals(argument, "--output", StringComparison.OrdinalIgnoreCase));
            if (index < 0 || index + 1 >= args.Length)
                throw new ArgumentException("--query-plan-freeze-probe requires --output <json-path>.");
            Environment.ExitCode = SqlQueryPlanReuseBenchmarks.RunAllocationProbe(args[index + 1]);
            return;
        }
        if (args.Contains("--query-template-ir-probe", StringComparer.OrdinalIgnoreCase))
        {
            var index = Array.FindIndex(args, argument =>
                string.Equals(argument, "--output", StringComparison.OrdinalIgnoreCase));
            if (index < 0 || index + 1 >= args.Length)
                throw new ArgumentException("--query-template-ir-probe requires --output <json-path>.");
            Environment.ExitCode = SqlQueryTemplateIrBenchmarks.RunAllocationProbe(args[index + 1]);
            return;
        }
        if (args.Contains("--returning-projection-probe", StringComparer.OrdinalIgnoreCase))
        {
            var outputIndex = Array.FindIndex(args, argument =>
                string.Equals(argument, "--output", StringComparison.OrdinalIgnoreCase));
            if (outputIndex < 0 || outputIndex + 1 >= args.Length)
                throw new ArgumentException("--returning-projection-probe requires --output <json-path>.");
            Environment.ExitCode = SqlReturningProjectionProbe.Run(args[outputIndex + 1]);
            return;
        }
        if (args.Contains("--generated-allocation-probe", StringComparer.OrdinalIgnoreCase))
        {
            var index = Array.IndexOf(args, "--output");
            if (index < 0 || index + 1 >= args.Length) throw new ArgumentException("--output <json-path> is required.");
            Environment.ExitCode = SqlGeneratedAllocationProbe.Run(args[index + 1]);
            return;
        }
        if (args.Contains("--generated-runtime-probe", StringComparer.OrdinalIgnoreCase))
        {
            var index = Array.IndexOf(args, "--output");
            if (index < 0 || index + 1 >= args.Length) throw new ArgumentException("--output <json-path> is required.");
            Environment.ExitCode = SqlGeneratedRuntimeProbe.Run(args[index + 1]);
            return;
        }
        if (args.Contains("--generated-width-probe", StringComparer.OrdinalIgnoreCase))
        {
            var outputIndex = Array.FindIndex(args, argument =>
                string.Equals(argument, "--output", StringComparison.OrdinalIgnoreCase));
            var identityIndex = Array.FindIndex(args, argument =>
                string.Equals(argument, "--identity-output", StringComparison.OrdinalIgnoreCase));
            if (outputIndex < 0 || outputIndex + 1 >= args.Length)
                throw new ArgumentException("--generated-width-probe requires --output <json-path>.");
            if (identityIndex < 0 || identityIndex + 1 >= args.Length)
                throw new ArgumentException("--generated-width-probe requires --identity-output <json-path>.");
            Environment.ExitCode = SqlGeneratedWidthProbe.Run(args[outputIndex + 1], args[identityIndex + 1]);
            return;
        }
        if (args.Contains("--ordered-union-template-probe", StringComparer.OrdinalIgnoreCase))
        {
            var index = Array.IndexOf(args, "--output");
            if (index < 0 || index + 1 >= args.Length) throw new ArgumentException("--output <json-path> is required.");
            Environment.ExitCode = SqlBuilderStateProbe.RunOrderedUnionTemplateProbe(args[index + 1]);
            return;
        }
        if (args.Contains("--builder-state-probe", StringComparer.OrdinalIgnoreCase))
        {
            var index = Array.IndexOf(args, "--output");
            if (index < 0 || index + 1 >= args.Length) throw new ArgumentException("--output <json-path> is required.");
            Environment.ExitCode = SqlBuilderStateProbe.Run(args[index + 1]);
            return;
        }
        if (args.Length == 3 && args[0] == "--planning-hot-path-probe" && args[1] == "--output")
        {
            Environment.ExitCode = SqlPlanningHotPathBenchmarks.Run(args[2]);
            return;
        }
        if (args.Contains("--column-clone-probe", StringComparer.OrdinalIgnoreCase))
        {
            var index = Array.FindIndex(args, argument =>
                string.Equals(argument, "--output", StringComparison.OrdinalIgnoreCase));
            if (index < 0 || index + 1 >= args.Length)
                throw new ArgumentException("--column-clone-probe requires --output <json-path>.");
            Environment.ExitCode = SqlColumnCloneAllocationProbe.Run(args[index + 1]);
            return;
        }
        if (args.Contains("--uow-probe", StringComparer.OrdinalIgnoreCase))
        {
            var outputOption = Array.FindIndex(args, argument =>
                string.Equals(argument, "--output", StringComparison.OrdinalIgnoreCase));
            if (outputOption < 0 || outputOption + 1 >= args.Length)
                throw new ArgumentException("--uow-probe requires --output <json-path>.");
            Environment.ExitCode = SqlUnitOfWorkProbe.Run(args[outputOption + 1]);
            return;
        }
        if (args.Contains("--ci-smoke", StringComparer.OrdinalIgnoreCase))
        {
            var benchmarkArgs = args
                .Where(argument => string.Equals(argument, "--ci-smoke", StringComparison.OrdinalIgnoreCase) == false)
                .ToArray();
            BenchmarkSwitcher.FromTypes(new[] { typeof(SqlCiSmokeBenchmarks) }).Run(benchmarkArgs);
            return;
        }
        if (args.Contains("--e2e-smoke", StringComparer.OrdinalIgnoreCase))
        {
            var benchmarkArgs = args
                .Where(argument => string.Equals(argument, "--e2e-smoke", StringComparison.OrdinalIgnoreCase) == false)
                .ToArray();
            BenchmarkSwitcher.FromTypes(new[] { typeof(SqliteDapperE2ESmokeBenchmarks) }).Run(benchmarkArgs);
            return;
        }
        BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);
    }
}

/// <summary>
/// MySQL 表名解析性能基线。
/// </summary>
[MemoryDiagnoser]
[SimpleJob(launchCount: 3, warmupCount: 6, iterationCount: 15, id: "FormalHost")]
public class MySqlTableNameParserBenchmarks
{
    /// <summary>
    /// 测量简单物理表名解析。
    /// </summary>
    /// <returns>解析出的物理表名。</returns>
    [Benchmark]
    public string ParseSimpleTable() => MySqlTableNameParser.Parse("orders").TableName;

    /// <summary>
    /// 测量带点物理表名解析。
    /// </summary>
    /// <returns>解析出的物理表名。</returns>
    [Benchmark]
    public string ParseDottedPhysicalTable() => MySqlTableNameParser.Parse("Merchants.Company").TableName;

    /// <summary>
    /// 测量反引号带点物理表名解析。
    /// </summary>
    /// <returns>解析出的物理表名。</returns>
    [Benchmark]
    public string ParseQuotedDottedPhysicalTable() => MySqlTableNameParser.Parse("`Merchants.Company`").TableName;

    /// <summary>
    /// 测量限定带点物理表名解析。
    /// </summary>
    /// <returns>解析出的物理表名。</returns>
    [Benchmark]
    public string ParseQualifiedDottedPhysicalTable() =>
        MySqlTableNameParser.Parse("`archive_db`.`Merchants.Company`").TableName;

    /// <summary>
    /// 测量包含别名的限定表名解析。
    /// </summary>
    /// <returns>解析出的表别名。</returns>
    [Benchmark]
    public string ParseQualifiedTableWithAlias() =>
        MySqlTableNameParser.Parse("`archive_db`.`Merchants.Company` As merchant").Alias;
}

/// <summary>
/// MySQL Builder 真实 Provider 渲染性能基线。
/// </summary>
[MemoryDiagnoser]
[SimpleJob(launchCount: 3, warmupCount: 6, iterationCount: 15, id: "FormalHost")]
public class MySqlBuilderBenchmarks
{
    /// <summary>
    /// 简单表查询 Builder。
    /// </summary>
    private MySqlBuilder _simpleBuilder;

    /// <summary>
    /// 带点号物理表名查询 Builder。
    /// </summary>
    private MySqlBuilder _dottedTableBuilder;

    /// <summary>
    /// 带数据库限定的点号物理表名查询 Builder。
    /// </summary>
    private MySqlBuilder _qualifiedTableBuilder;

    /// <summary>
    /// Join、参数和分页组合查询 Builder。
    /// </summary>
    private MySqlBuilder _complexBuilder;

    /// <summary>
    /// 初始化稳定的 MySQL Builder 状态。
    /// </summary>
    [GlobalSetup]
    public void Setup()
    {
        _simpleBuilder = new MySqlBuilder().Select("o.Id").From("orders", "o") as MySqlBuilder;
        _dottedTableBuilder = new MySqlBuilder().Select("c.CompanyId,c.Name")
            .From("Merchants.Company", "c") as MySqlBuilder;
        _qualifiedTableBuilder = new MySqlBuilder().Select("c.CompanyId,c.Name")
            .From("`archive_db`.`Merchants.Company`", "c") as MySqlBuilder;
        _complexBuilder = CreateComplexBuilder();
    }

    /// <summary>
    /// 测量简单表 SQL 渲染。
    /// </summary>
    /// <returns>生成的 SQL 文本。</returns>
    [Benchmark]
    public string RenderSimpleTable() => _simpleBuilder.ToSql();

    /// <summary>
    /// 测量带点物理表 SQL 渲染。
    /// </summary>
    /// <returns>生成的 SQL 文本。</returns>
    [Benchmark]
    public string RenderDottedPhysicalTable() => _dottedTableBuilder.ToSql();

    /// <summary>
    /// 测量限定带点物理表 SQL 渲染。
    /// </summary>
    /// <returns>生成的 SQL 文本。</returns>
    [Benchmark]
    public string RenderQualifiedDottedPhysicalTable() => _qualifiedTableBuilder.ToSql();

    /// <summary>
    /// 测量复杂 Join、参数和分页 SQL 渲染。
    /// </summary>
    /// <returns>生成的 SQL 文本。</returns>
    [Benchmark]
    public string RenderComplexQuery() => _complexBuilder.ToSql();

    /// <summary>
    /// 测量复杂 Builder 克隆。
    /// </summary>
    /// <returns>克隆的 SQL Builder。</returns>
    [Benchmark]
    public ISqlBuilder CloneComplexBuilder() => _complexBuilder.Clone();

    /// <summary>
    /// 创建复杂 MySQL Builder。
    /// </summary>
    /// <returns>配置完成的 MySQL Builder。</returns>
    private static MySqlBuilder CreateComplexBuilder()
    {
        var builder = new MySqlBuilder();
        builder.Select("c.CompanyId,c.Name,m.Name As MerchantName")
            .From("Merchants.Company", "c")
            .LeftJoin("`archive_db`.`Merchants.Merchant`", "m")
            .AppendOn("m.MerchantId=c.MerchantId")
            .Where("c.Enabled", true)
            .OrderBy("c.CompanyId")
            .Skip(10)
            .Take(20);
        return builder;
    }
}

/// <summary>
/// MySQL Builder 重复渲染性能基线。
/// </summary>
[MemoryDiagnoser]
[SimpleJob(launchCount: 3, warmupCount: 6, iterationCount: 15, id: "FormalHost")]
public class MySqlRepeatedRenderBenchmarks
{
    /// <summary>
    /// 用于重复 SQL 渲染的 MySQL Builder。
    /// </summary>
    private MySqlBuilder _builder;

    /// <summary>
    /// 初始化重复渲染使用的复杂 Builder。
    /// </summary>
    [GlobalSetup]
    public void Setup()
    {
        _builder = new MySqlBuilder();
        _builder.Select("c.CompanyId,c.Name,m.Name As MerchantName")
            .From("Merchants.Company", "c")
            .LeftJoin("`archive_db`.`Merchants.Merchant`", "m")
            .AppendOn("m.MerchantId=c.MerchantId")
            .Where("c.Enabled", true)
            .OrderBy("c.CompanyId")
            .Skip(10)
            .Take(20);
    }

    /// <summary>
    /// 测量单次重复渲染。
    /// </summary>
    /// <returns>生成的 SQL 文本。</returns>
    [Benchmark]
    public string RenderOnce() => _builder.ToSql();

    /// <summary>
    /// 测量十次重复渲染。
    /// </summary>
    /// <returns>生成的 SQL 文本。</returns>
    [Benchmark]
    public string RenderTenTimes() => Render(10);

    /// <summary>
    /// 测量一百次重复渲染。
    /// </summary>
    /// <returns>生成的 SQL 文本。</returns>
    [Benchmark]
    public string RenderOneHundredTimes() => Render(100);

    /// <summary>
    /// 执行固定次数的 SQL 渲染。
    /// </summary>
    /// <param name="count">重复渲染次数。</param>
    /// <returns>生成的 SQL 文本。</returns>
    private string Render(int count)
    {
        string sql = null;
        for (var index = 0; index < count; index++)
            sql = _builder.ToSql();
        return sql;
    }
}

/// <summary>
/// MySQL 原始 Append 构建性能基线。
/// </summary>
[MemoryDiagnoser]
[SimpleJob(launchCount: 3, warmupCount: 6, iterationCount: 15, id: "FormalHost")]
public class MySqlAppendBenchmarks
{
    /// <summary>
    /// 测量一个原始 Join 片段的构建和渲染。
    /// </summary>
    /// <returns>生成的 SQL 文本。</returns>
    [Benchmark]
    public string BuildOneRawJoin() => BuildRawJoins(1);

    /// <summary>
    /// 测量五个原始 Join 片段的构建和渲染。
    /// </summary>
    /// <returns>生成的 SQL 文本。</returns>
    [Benchmark]
    public string BuildFiveRawJoins() => BuildRawJoins(5);

    /// <summary>
    /// 测量二十个原始 Join 片段的构建和渲染。
    /// </summary>
    /// <returns>生成的 SQL 文本。</returns>
    [Benchmark]
    public string BuildTwentyRawJoins() => BuildRawJoins(20);

    /// <summary>
    /// 构造指定数量的原始 Join 片段。
    /// </summary>
    /// <param name="count">要构建的原始 Join 数量。</param>
    /// <returns>生成的 SQL 文本。</returns>
    private static string BuildRawJoins(int count)
    {
        var builder = new MySqlBuilder();
        builder.AppendSelect("c.CompanyId").AppendFrom("`Merchants.Company` As `c`");
        for (var index = 0; index < count; index++)
        {
            builder.AppendLeftJoin($"`archive_db`.`Merchants.Merchant` As `m{index}`");
            builder.AppendOn($"m{index}.MerchantId=c.MerchantId");
        }
        return builder.ToSql();
    }
}

/// <summary>
/// MySQL Builder 构建性能基线。
/// </summary>
[MemoryDiagnoser]
[SimpleJob(launchCount: 3, warmupCount: 6, iterationCount: 15, id: "FormalHost")]
public class MySqlBuilderConstructionBenchmarks
{
    /// <summary>
    /// 测量仅 From 的 Builder 构建与渲染。
    /// </summary>
    /// <returns>生成的 SQL 文本。</returns>
    [Benchmark]
    public string BuildFromOnly() => CreateBuilder(0, 0, false).ToSql();

    /// <summary>
    /// 测量一个结构化 Join 的 Builder 构建与渲染。
    /// </summary>
    /// <returns>生成的 SQL 文本。</returns>
    [Benchmark]
    public string BuildOneStructuredJoin() => CreateBuilder(1, 0, false).ToSql();

    /// <summary>
    /// 测量五个结构化 Join 的 Builder 构建与渲染。
    /// </summary>
    /// <returns>生成的 SQL 文本。</returns>
    [Benchmark]
    public string BuildFiveStructuredJoins() => CreateBuilder(5, 0, false).ToSql();

    /// <summary>
    /// 测量二十个结构化 Join 的 Builder 构建与渲染。
    /// </summary>
    /// <returns>生成的 SQL 文本。</returns>
    [Benchmark]
    public string BuildTwentyStructuredJoins() => CreateBuilder(20, 0, false).ToSql();

    /// <summary>
    /// 测量包含十个参数的 Builder 构建与渲染。
    /// </summary>
    /// <returns>生成的 SQL 文本。</returns>
    [Benchmark]
    public string BuildWithTenParameters() => CreateBuilder(1, 10, false).ToSql();

    /// <summary>
    /// 测量包含五十个参数的 Builder 构建与渲染。
    /// </summary>
    /// <returns>生成的 SQL 文本。</returns>
    [Benchmark]
    public string BuildWithFiftyParameters() => CreateBuilder(1, 50, false).ToSql();

    /// <summary>
    /// 测量原始与结构化 Join 混合的 Builder 构建与渲染。
    /// </summary>
    /// <returns>生成的 SQL 文本。</returns>
    [Benchmark]
    public string BuildMixedRawAndStructuredJoins() => CreateBuilder(5, 10, true).ToSql();

    /// <summary>
    /// 创建指定规模的 MySQL Builder。
    /// </summary>
    /// <param name="includeRawJoin">是否在偶数索引的连接中使用原始 Join。</param>
    /// <param name="joinCount">要创建的 Join 数量。</param>
    /// <param name="parameterCount">要添加的参数数量。</param>
    /// <returns>配置完成的 MySQL Builder。</returns>
    private static MySqlBuilder CreateBuilder(int joinCount, int parameterCount, bool includeRawJoin)
    {
        var builder = new MySqlBuilder();
        builder.Select("c.CompanyId,c.Name").From("Merchants.Company", "c");
        for (var index = 0; index < joinCount; index++)
        {
            if (includeRawJoin && index % 2 == 0)
            {
                builder.AppendLeftJoin($"`archive_db`.`Merchants.Merchant` As `r{index}`");
                builder.AppendOn($"r{index}.MerchantId=c.MerchantId");
                continue;
            }
            builder.LeftJoin("`archive_db`.`Merchants.Merchant`", $"m{index}")
                .AppendOn($"m{index}.MerchantId=c.MerchantId");
        }
        for (var index = 0; index < parameterCount; index++)
            builder.Where($"c.Parameter{index}", index);
        return builder;
    }
}

/// <summary>
/// MySQL Builder Clone 性能基线。
/// </summary>
[MemoryDiagnoser]
[SimpleJob(launchCount: 3, warmupCount: 6, iterationCount: 15, id: "FormalHost")]
public class MySqlBuilderCloneBenchmarks
{
    /// <summary>
    /// 仅包含 From 子句的 Builder。
    /// </summary>
    private MySqlBuilder _fromOnlyBuilder;

    /// <summary>
    /// 包含一个 Join 的 Builder。
    /// </summary>
    private MySqlBuilder _oneJoinBuilder;

    /// <summary>
    /// 包含五个 Join 的 Builder。
    /// </summary>
    private MySqlBuilder _fiveJoinBuilder;

    /// <summary>
    /// 包含二十个 Join 的 Builder。
    /// </summary>
    private MySqlBuilder _twentyJoinBuilder;

    /// <summary>
    /// 包含十个参数的 Builder。
    /// </summary>
    private MySqlBuilder _tenParameterBuilder;

    /// <summary>
    /// 包含五十个参数的 Builder。
    /// </summary>
    private MySqlBuilder _fiftyParameterBuilder;

    /// <summary>
    /// 同时包含 Join、参数和聚合的 Builder。
    /// </summary>
    private MySqlBuilder _mixedBuilder;

    /// <summary>
    /// 包含十个聚合项的 Builder。
    /// </summary>
    private MySqlBuilder _tenAggregateBuilder;

    /// <summary>
    /// 初始化 Clone 使用的稳定 Builder 状态。
    /// </summary>
    [GlobalSetup]
    public void Setup()
    {
        _fromOnlyBuilder = CreateBuilder(0, 0, false);
        _oneJoinBuilder = CreateBuilder(1, 0, false);
        _fiveJoinBuilder = CreateBuilder(5, 0, false);
        _twentyJoinBuilder = CreateBuilder(20, 0, false);
        _tenParameterBuilder = CreateBuilder(1, 10, false);
        _fiftyParameterBuilder = CreateBuilder(1, 50, false);
        _mixedBuilder = CreateBuilder(5, 10, true);
        _tenAggregateBuilder = CreateAggregateBuilder();
    }

    /// <summary>
    /// 测量空 Builder 的 New 生命周期成本。
    /// </summary>
    /// <returns>独立的空 Builder。</returns>
    [Benchmark]
    public ISqlBuilder NewEmptyBuilder() => new MySqlBuilder().New();

    /// <summary>
    /// 测量包含五十个参数时 Builder 的 New 生命周期成本。
    /// </summary>
    /// <returns>保留共享服务且不继承参数的独立 Builder。</returns>
    [Benchmark]
    public ISqlBuilder NewBuilderWithFiftyParameters() => _fiftyParameterBuilder.New();

    /// <summary>
    /// 测量仅 From Builder Clone。
    /// </summary>
    /// <returns>克隆的 SQL Builder。</returns>
    [Benchmark]
    public ISqlBuilder CloneFromOnly() => _fromOnlyBuilder.Clone();

    /// <summary>
    /// 测量一个 Join Builder Clone。
    /// </summary>
    /// <returns>克隆的 SQL Builder。</returns>
    [Benchmark]
    public ISqlBuilder CloneOneJoin() => _oneJoinBuilder.Clone();

    /// <summary>
    /// 测量五个 Join Builder Clone。
    /// </summary>
    /// <returns>克隆的 SQL Builder。</returns>
    [Benchmark]
    public ISqlBuilder CloneFiveJoins() => _fiveJoinBuilder.Clone();

    /// <summary>
    /// 测量二十个 Join Builder Clone。
    /// </summary>
    /// <returns>克隆的 SQL Builder。</returns>
    [Benchmark]
    public ISqlBuilder CloneTwentyJoins() => _twentyJoinBuilder.Clone();

    /// <summary>
    /// 测量十个参数 Builder Clone。
    /// </summary>
    /// <returns>克隆的 SQL Builder。</returns>
    [Benchmark]
    public ISqlBuilder CloneWithTenParameters() => _tenParameterBuilder.Clone();

    /// <summary>
    /// 测量五十个参数 Builder Clone。
    /// </summary>
    /// <returns>克隆的 SQL Builder。</returns>
    [Benchmark]
    public ISqlBuilder CloneWithFiftyParameters() => _fiftyParameterBuilder.Clone();

    /// <summary>
    /// 测量原始与结构化 Join 混合 Builder Clone。
    /// </summary>
    /// <returns>克隆的 SQL Builder。</returns>
    [Benchmark]
    public ISqlBuilder CloneMixedRawAndStructuredJoins() => _mixedBuilder.Clone();

    /// <summary>
    /// 测量十个结构化聚合列的 Builder Clone。
    /// </summary>
    /// <returns>独立的 SQL Builder。</returns>
    [Benchmark]
    public ISqlBuilder CloneTenAggregates() => _tenAggregateBuilder.Clone();

    /// <summary>
    /// 创建指定规模的 MySQL Builder。
    /// </summary>
    /// <param name="includeRawJoin">是否在偶数索引的连接中使用原始 Join。</param>
    /// <param name="joinCount">要创建的 Join 数量。</param>
    /// <param name="parameterCount">要添加的参数数量。</param>
    /// <returns>配置完成的 MySQL Builder。</returns>
    private static MySqlBuilder CreateBuilder(int joinCount, int parameterCount, bool includeRawJoin)
    {
        var builder = new MySqlBuilder();
        builder.Select("c.CompanyId,c.Name").From("Merchants.Company", "c");
        for (var index = 0; index < joinCount; index++)
        {
            if (includeRawJoin && index % 2 == 0)
            {
                builder.AppendLeftJoin($"`archive_db`.`Merchants.Merchant` As `r{index}`");
                builder.AppendOn($"r{index}.MerchantId=c.MerchantId");
                continue;
            }
            builder.LeftJoin("`archive_db`.`Merchants.Merchant`", $"m{index}")
                .AppendOn($"m{index}.MerchantId=c.MerchantId");
        }
        for (var index = 0; index < parameterCount; index++)
            builder.Where($"c.Parameter{index}", index);
        return builder;
    }


    /// <summary>
    /// 创建包含十个结构化聚合列的 MySQL Builder。
    /// </summary>
    /// <returns>稳定的聚合 Builder。</returns>
    private static MySqlBuilder CreateAggregateBuilder()
    {
        var builder = new MySqlBuilder();
        builder.From("Merchants.Company", "c");
        for (var index = 0; index < 10; index++)
            builder.Aggregate(SqlAggregateFunction.Sum, $"c.Amount{index}", $"Total{index}", index % 2 == 0);
        return builder;
    }
}

/// <summary>
/// MySQL 调试 SQL 渲染性能基线。
/// </summary>
[MemoryDiagnoser]
[SimpleJob(launchCount: 3, warmupCount: 6, iterationCount: 15, id: "FormalHost")]
public class SqlDebugRenderingBenchmarks
{
    /// <summary>
    /// 调试 SQL 渲染基准使用的查询 Builder。
    /// </summary>
    private MySqlBuilder _builder;

    /// <summary>
    /// 预先生成的执行 SQL。
    /// </summary>
    private string _sql;

    /// <summary>
    /// 初始化带参数的稳定 Builder 状态。
    /// </summary>
    [GlobalSetup]
    public void Setup()
    {
        _builder = new MySqlBuilder();
        _builder.Select("c.CompanyId,c.Name")
            .From("Merchants.Company", "c")
            .Where("c.Enabled", true)
            .Where("c.Name", "benchmark")
            .Where("c.CreatedTime", new DateTime(2026, 7, 23, 10, 30, 0));
        _sql = _builder.ToSql();
    }

    /// <summary>
    /// 测量无参调试 SQL 渲染，包含一次额外 ToSql 调用。
    /// </summary>
    /// <returns>调试 SQL。</returns>
    [Benchmark(Baseline = true)]
    public string RenderDebugSqlWithSecondRender() => _builder.ToDebugSql();

    /// <summary>
    /// 测量复用已生成 SQL 的调试渲染。
    /// </summary>
    /// <returns>调试 SQL。</returns>
    [Benchmark]
    public string RenderDebugSqlWithExistingSql() => _builder.ToDebugSql(_sql);
}

/// <summary>
/// MySQL 大参数调试 SQL 渲染性能基线。
/// </summary>
[MemoryDiagnoser]
[SimpleJob(launchCount: 3, warmupCount: 6, iterationCount: 15, id: "FormalHost")]
public class SqlDebugRenderingLargeParameterBenchmarks
{
    /// <summary>
    /// 大参数调试 SQL 基准使用的查询 Builder。
    /// </summary>
    private MySqlBuilder _builder;

    /// <summary>
    /// 预先生成的执行 SQL。
    /// </summary>
    private string _sql;

    /// <summary>
    /// 获取或设置调试 SQL 中的参数数量。
    /// </summary>
    [Params(10, 50, 100)]
    public int ParameterCount { get; set; }

    /// <summary>
    /// 初始化含参数前缀关系的稳定 MySQL Builder 状态。
    /// </summary>
    [GlobalSetup]
    public void Setup()
    {
        _builder = new MySqlBuilder();
        _builder.Select("c.CompanyId,c.Name").From("Merchants.Company", "c");
        for (var index = 0; index < ParameterCount; index++)
            _builder.Where($"c.Parameter{index}", index);
        _sql = _builder.ToSql();
    }

    /// <summary>
    /// 测量无参调试 SQL 渲染，其中会再次生成执行 SQL。
    /// </summary>
    /// <returns>调试 SQL。</returns>
    [Benchmark(Baseline = true)]
    public string RenderDebugSqlWithSecondRender() => _builder.ToDebugSql();

    /// <summary>
    /// 测量复用已生成 SQL 的大参数调试 SQL 渲染。
    /// </summary>
    /// <returns>调试 SQL。</returns>
    [Benchmark]
    public string RenderDebugSqlWithExistingSql() => _builder.ToDebugSql(_sql);
}

/// <summary>
/// SQL 查询执行准备性能基线。
/// </summary>
[MemoryDiagnoser]
[SimpleJob(launchCount: 3, warmupCount: 6, iterationCount: 15, id: "FormalHost")]
public class SqlQueryExecutionPreparationBenchmarks
{
    /// <summary>
    /// 执行准备基准使用的 MySQL Builder。
    /// </summary>
    private MySqlBuilder _builder;

    /// <summary>
    /// 初始化执行准备使用的稳定 Builder 状态。
    /// </summary>
    [GlobalSetup]
    public void Setup()
    {
        _builder = new MySqlBuilder();
        _builder.Select("c.CompanyId,c.Name,m.Name As MerchantName")
            .From("Merchants.Company", "c")
            .LeftJoin("`archive_db`.`Merchants.Merchant`", "m")
            .AppendOn("m.MerchantId=c.MerchantId")
            .Where("c.Enabled", true)
            .Where("c.Name", "benchmark");
    }

    /// <summary>
    /// 测量 Trace 未启用时仅生成执行 SQL 的准备路径。
    /// </summary>
    /// <returns>执行 SQL。</returns>
    [Benchmark]
    public string PrepareWhenTraceIsDisabled() => _builder.ToSql();

    /// <summary>
    /// 测量旧执行准备路径：生成执行 SQL 后无参渲染调试 SQL。
    /// </summary>
    /// <returns>调试 SQL。</returns>
    [Benchmark(Baseline = true)]
    public string PrepareTraceWithSecondRender()
    {
        _builder.ToSql();
        return _builder.ToDebugSql();
    }

    /// <summary>
    /// 测量优化后的执行准备路径：复用已生成 SQL 渲染调试 SQL。
    /// </summary>
    /// <returns>调试 SQL。</returns>
    [Benchmark]
    public string PrepareTraceWithReusedSql()
    {
        var sql = _builder.ToSql();
        return _builder.ToDebugSql(sql);
    }
}
