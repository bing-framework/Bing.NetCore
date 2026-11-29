using System.Collections;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Bing.Data.Sql.Builders;
using Bing.Data.Sql.Builders.Clauses;
using Bing.Data.Sql.Builders.Core;
using Bing.Data.Sql.Builders.Internal;
using Bing.Data.Sql.Builders.Params;
using Bing.Data.Sql.Metadata;
using Bing.Data.Enums;

namespace Bing.Data.Sql;

/// <summary>完整 fluent 调用点的生成结构；调用方继续使用普通查询 API。</summary>
/// <remarks>仅供生成代码使用。缓存有界且不保存请求值、查询对象或执行资源。</remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class SqlGeneratedQueryTemplate
{
    /// <summary>编译期识别的单个操作。静态委托复用现有生成桥接和 Provider 规则。</summary>
    public sealed class Operation
    {
        private readonly Action<SqlLambdaQuery, object[]> _replay;
        private readonly Action<SqlLambdaQuery, object[], object> _indexedReplay;

        /// <summary>创建生成操作，值槽和条件槽指向本次调用的参数数组。</summary>
        public Operation(Action<SqlLambdaQuery, object[]> replay, Func<object[], object> value = null,
            Func<object[], Operator> comparison = null, int valueArgument = -1, int conditionArgument = -1)
            : this(replay, value, comparison, valueArgument, conditionArgument, null) { }

        /// <summary>创建带逐个比较运算符的生成操作。</summary>
        public Operation(Action<SqlLambdaQuery, object[]> replay, Func<object[], object> value,
            Func<object[], Operator> comparison, int valueArgument, int conditionArgument, Operator[] comparisons)
        {
            _replay = replay ?? throw new ArgumentNullException(nameof(replay));
            Value = value;
            Comparison = comparison;
            ValueArgument = valueArgument;
            ConditionArgument = conditionArgument;
            Comparisons = comparisons == null ? null : (Operator[])comparisons.Clone();
        }

        /// <summary>创建使用独立值槽的生成操作；值只求值一次并传给原桥接。</summary>
        public Operation(Action<SqlLambdaQuery, object[], object> replay, Func<object[], object> values,
            Func<object[], Operator> comparison, int valueArgument, int conditionArgument, Operator[] comparisons)
            : this(replay, values, comparison, valueArgument, conditionArgument, comparisons, false) { }

        /// <summary>创建包含一个集合槽的独立值操作，按已绑定参数数量区分结构。</summary>
        public Operation(Action<SqlLambdaQuery, object[], object> replay, Func<object[], object> values,
            Func<object[], Operator> comparison, int valueArgument, int conditionArgument, Operator[] comparisons,
            bool collectionShape)
        {
            _indexedReplay = replay ?? throw new ArgumentNullException(nameof(replay));
            Value = values ?? throw new ArgumentNullException(nameof(values));
            Comparison = comparison;
            ValueArgument = valueArgument;
            ConditionArgument = conditionArgument;
            Comparisons = comparisons == null ? null : (Operator[])comparisons.Clone();
            CollectionShape = collectionShape;
        }

        /// <summary>Records the parameter count for each collection predicate binding.</summary>
        public Operation(Action<SqlLambdaQuery, object[], object> replay, Func<object[], object> values,
            Func<object[], Operator> comparison, int valueArgument, int conditionArgument, Operator[] comparisons,
            bool collectionShape, int collectionOccurrences)
            : this(replay, values, comparison, valueArgument, conditionArgument, comparisons, collectionShape)
        {
            CollectionOccurrences = collectionOccurrences;
        }

        internal bool IndexedValues => _indexedReplay != null;
        internal bool CollectionShape { get; }
        internal int CollectionOccurrences { get; }
        internal void Replay(SqlLambdaQuery source, object[] arguments) =>
            ReplayBound(source, arguments, IndexedValues && Enabled(arguments) ? Value(arguments) : null);
        internal void ReplayBound(SqlLambdaQuery source, object[] arguments, object values)
        {
            if (IndexedValues) _indexedReplay(source, arguments, values);
            else _replay(source, arguments);
        }
        internal Func<object[], object> Value { get; }
        internal Func<object[], Operator> Comparison { get; }
        internal int ValueArgument { get; }
        internal int ConditionArgument { get; }
        internal Operator[] Comparisons { get; }
        internal bool Enabled(object[] arguments) => ConditionArgument < 0 || (bool)arguments[ConditionArgument];
    }

    // Request values remain private to this binding; only the resulting counts form a cache key.
    internal sealed class CollectionValues
    {
        internal CollectionValues(object[] values, int count) => (Values, Counts) = (values, new int[count]);
        internal object[] Values { get; }
        internal int[] Counts { get; }
        internal int Next { get; set; }
    }

    private readonly Operation[] _operations;
    private readonly bool _replacesDefaultProjection;
    private long _compiledShapeCount;
    // 服务包按 Query 创建；按共享映射快照分桶，弱键避免静态调用点延长宿主生命周期。
    private readonly ConditionalWeakTable<IEntityMappingResolver, SqlQueryShapeCache<ShapeKey, CompiledShape>> _caches = new();

    /// <summary>创建完整调用点模板；不预先展开可选条件的组合。</summary>
    public SqlGeneratedQueryTemplate(Operation[] operations, bool replacesDefaultProjection = false)
    {
        _operations = (Operation[])(operations ?? throw new ArgumentNullException(nameof(operations))).Clone();
        _replacesDefaultProjection = replacesDefaultProjection;
    }

    /// <summary>已成功渲染的结构次数，用于验证缓存命中和淘汰。</summary>
    internal long CompiledShapeCount => System.Threading.Interlocked.Read(ref _compiledShapeCount);

    /// <summary>记录当前请求的操作和值；不能缓存的 Builder 继续执行原桥接。</summary>
    public static SqlLambdaQuery Apply(SqlLambdaQuery source, SqlGeneratedQueryTemplate template, int operationIndex, object[] arguments)
    {
        if (source == null) throw new ArgumentNullException(nameof(source));
        if (template == null) throw new ArgumentNullException(nameof(template));
        var core = source.GeneratedCore;
        if (core.TemplateBindingActive)
        {
            core.NoteTemplateBindingReentry();
            template._operations[operationIndex].Replay(source, arguments);
            return source;
        }
        var state = core.TemplateState;
        if (state != null && !state.IsCurrent)
        {
            core.MaterializeTemplate();
            state = null;
        }
        if (operationIndex == 0 && state == null && core.GetBuilder() is SqlBuilderBase builder &&
            builder.CanCacheGeneratedTemplate(template._replacesDefaultProjection))
            core.TemplateState = state = new State(source, template, builder);
        if (state != null && ReferenceEquals(state.Template, template) && state.Count == operationIndex)
            state.Add(arguments);
        else
        {
            core.MaterializeTemplate();
            template._operations[operationIndex].Replay(source, arguments);
        }
        return source;
    }

    private sealed record ShapeKey(ISqlProvider Provider, DatabaseType DatabaseType, ISqlPaginationRenderer Pagination,
        EntityMappingMetadata Mapping, SqlTableReference Table,
        string SourceAlias, bool AutomaticAliases, Type ResultType, string Arguments,
        SqlGeneratedJoinIdentity Join, EntityMappingMetadata JoinMapping);

    private sealed class CompiledShape
    {
        internal SqlBuilderExecutionSnapshot Snapshot { get; init; }
        internal Dictionary<string, int>[] Ordinals { get; init; }
        internal Type AggregateSourceType { get; init; }
        internal string[] AggregateSourceMembers { get; init; }
        internal SqlProjectionColumn[] AggregateResultColumns { get; init; }
    }

    /// <summary>每次查询独占参数和值；缓存只接收去除这些值后的结构。</summary>
    internal sealed class State
    {
        private readonly SqlLambdaQuery _boundQuery;
        private readonly SqlBuilderBase _builder;
        private JoinClause _joinClause;
        private readonly SqlGeneratedJoinIdentity _joinIdentity;
        private ICondition _joinCondition;
        private readonly object[][] _arguments;
        private readonly object[] _values;
        private readonly Operator?[] _comparisons;
        private readonly int[] _parameterCounts;
        private long _builderVersion;
        private int _boundParameterCount;
        private SqlBuilderExecutionSnapshot _lastSnapshot;
        private ParameterManager _lastParameterStorage;
        private long _lastParameterVersion;
        private Type _lastResultType;
        private Dictionary<string, int>[] _lastOrdinals;
        private CompiledShape _lastShape;
        private EntityMappingMetadata _lastRootMapping;
        private EntityMappingMetadata _lastJoinMapping;

        internal State(SqlLambdaQuery query, SqlGeneratedQueryTemplate template, SqlBuilderBase builder)
        {
            _boundQuery = query;
            Template = template;
            _builder = builder;
            if (builder.TryGetGeneratedTemplateJoin(out var join, out var identity, out var condition))
            {
                _joinClause = join;
                _joinIdentity = identity;
                _joinCondition = condition;
            }
            _builderVersion = builder.GeneratedTemplateVersion;
            _boundParameterCount = builder.ParameterManager.Count;
            _arguments = new object[template._operations.Length][];
            _values = new object[_arguments.Length];
            _comparisons = new Operator?[_arguments.Length];
            _parameterCounts = new int[_arguments.Length];
        }

        internal SqlGeneratedQueryTemplate Template { get; }
        internal int Count { get; private set; }
        internal bool IsCurrent => ReferenceEquals(_boundQuery.GeneratedCore.TemplateBuilder, _builder) &&
            _builder.GeneratedTemplateVersion == _builderVersion && _builder.ParameterManager.Count == _boundParameterCount &&
            (_joinClause == null || _builder.GeneratedTemplateJoinIsCurrent(_joinClause, _joinCondition));

        internal void Add(object[] arguments)
        {
            var index = Count;
            var operation = Template._operations[index];
            if (operation.Enabled(arguments) && operation.Value != null)
            {
                var comparison = operation.Comparison(arguments);
                var value = operation.Value(arguments);
                _values[index] = operation.CollectionOccurrences > 0
                    ? new CollectionValues((object[])value, operation.CollectionOccurrences)
                    : value;
                _comparisons[index] = comparison;
            }
            var before = _builder.ParameterManager.Count;
            var versionBefore = _builder.GeneratedTemplateVersion;
            var core = _boundQuery.GeneratedCore;
            core.TemplateState = null;
            core.BeginTemplateBinding();
            try
            {
                operation.ReplayBound(_boundQuery, arguments, _values[index]);
            }
            finally
            {
                var reentered = core.EndTemplateBinding();
                _builderVersion = _builder.GeneratedTemplateVersion;
                _boundParameterCount = _builder.ParameterManager.Count;
                // 一次生成操作最多应提交一次结构变更；额外变更可能来自转换器对原 Builder 的重入。
                if (!reentered && _builderVersion - versionBefore <= 1 && core.TemplateState == null &&
                    ReferenceEquals(core.TemplateBuilder, _builder))
                {
                    // 读取来源时原子检查点可能克隆 Join；只在结构完全相同时更新被观察的条件对象。
                    if (_joinClause != null && _builder.TryGetGeneratedTemplateJoin(out var join, out var identity, out var condition) &&
                        Equals(_joinIdentity, identity))
                    {
                        _joinClause = join;
                        _joinCondition = condition;
                    }
                    core.TemplateState = this;
                }
            }
            _parameterCounts[index] = _builder.ParameterManager.Count - before;
            _arguments[index] = arguments;
            Count++;
        }

        internal ISqlBuilder BoundBuilder => _builder;

        private ParameterManager ParameterStorage => _builder.ParameterManager is ParameterManager storage
            ? storage
            : (ParameterManager)((ParameterLimitManagerBase)_builder.ParameterManager).GetStorage(out _, out _);

        internal bool TryPrepare(Type resultType, out SqlBuilderExecutionSnapshot snapshot, out Dictionary<string, int>[] ordinals)
        {
            snapshot = null;
            ordinals = null;
            if (Count != _arguments.Length || !IsCurrent) return false;
            // 多来源聚合需要分别校验来源；当前受限连接模板只接受非聚合形状。
            if (_joinIdentity != null &&
                ((_builder.ExistingSelectClause?.HasAggregate ?? false) ||
                 (_builder.ExistingOrderByClause?.LogicalColumns.Any(column => column.Function.HasValue) ?? false)))
                return false;
            var context = _builder.QueryClauseContext;
            var source = ((FromClause)((ISqlQueryClauseAccessor)_builder).FromClause).Sources.Single();
            var rootMapping = _joinIdentity == null ? null :
                context.Services.EntityMappingResolver.Resolve(source.EntityType, context.ExecutionContext.DatabaseContext);
            var joinMapping = _joinIdentity == null ? null :
                context.Services.EntityMappingResolver.Resolve(_joinIdentity.EntityType, context.ExecutionContext.DatabaseContext);
            if (_lastSnapshot != null && _lastResultType == resultType &&
                (_joinIdentity == null || ReferenceEquals(_lastRootMapping, rootMapping)) &&
                ReferenceEquals(_lastJoinMapping, joinMapping))
            {
                // 能力提供器可以动态变化，复用同一查询的快照也须重新校验表引用。
                _builder.ValidateTableReference(source.Reference);
                if (_joinIdentity != null) _builder.ValidateTableReference(_joinIdentity.Reference);
                ValidateAggregates(_lastShape, resultType);
                // 原 Builder 的参数可被替换；内容未变时继续复用同一快照。
                var storage = ParameterStorage;
                if (!ReferenceEquals(storage, _lastParameterStorage) || storage.Version != _lastParameterVersion)
                {
                    _lastSnapshot = _lastSnapshot.WithParameters(((IAdvancedParameterManager)_builder.ParameterManager).GetSqlParams().Values);
                    _lastParameterStorage = storage;
                    _lastParameterVersion = storage.Version;
                }
                snapshot = _lastSnapshot;
                ordinals = _lastOrdinals;
                return true;
            }
            // Contains 对集合沿用兼容语义，不把未知的集合类型反射判断放进模板热路径。
            if (_comparisons.Where((comparison, index) => comparison == Operator.Contains &&
                _values[index] is IEnumerable and not string and not byte[]).Any()) return false;
            var mapping = rootMapping ?? context.Services.EntityMappingResolver.Resolve(source.EntityType, context.ExecutionContext.DatabaseContext);
            var key = new ShapeKey(context.Provider, _builder.ResolveProviderDatabaseType(), _builder.FrozenPaginationRenderer,
                mapping, source.Reference, source.Alias,
                context.AutoGenerateTableAlias, resultType, ArgumentShape(), _joinIdentity, joinMapping);
            // 默认验证器也可注入不同能力档案，当前查询仍须执行表引用校验。
            _builder.ValidateTableReference(source.Reference);
            if (_joinIdentity != null) _builder.ValidateTableReference(_joinIdentity.Reference);
            var cache = Template._caches.GetValue(context.Services.EntityMappingResolver,
                static _ => new SqlQueryShapeCache<ShapeKey, CompiledShape>(256));
            SqlBuilderExecutionSnapshot coldSnapshot = null;
            var shape = cache.GetOrAdd(key, () => Compile(resultType, out coldSnapshot));
            if (coldSnapshot != null) snapshot = coldSnapshot;
            else
            {
                ValidateAggregates(shape, resultType);
                // 使用当前请求的参数工厂和上下文完成转换与限额检查，不复用首个请求的 Provider 值。
                var current = (SqlBuilderBase)BoundBuilder;
                snapshot = shape.Snapshot.WithParameters(((IAdvancedParameterManager)current.ParameterManager).GetSqlParams().Values);
            }
            ordinals = shape.Ordinals;
            _lastResultType = resultType;
            _lastSnapshot = snapshot;
            _lastParameterStorage = ParameterStorage;
            _lastParameterVersion = _lastParameterStorage.Version;
            _lastOrdinals = ordinals;
            _lastShape = shape;
            _lastRootMapping = mapping;
            _lastJoinMapping = joinMapping;
            return true;
        }

        private void ValidateAggregates(CompiledShape shape, Type resultType)
        {
            if (shape.AggregateSourceMembers == null && shape.AggregateResultColumns == null) return;
            var provider = _builder.QueryClauseContext.Services.EntityModelMetadataProvider;
            if (shape.AggregateSourceMembers != null)
                foreach (var member in shape.AggregateSourceMembers)
                    SqlProjectionColumn.ValidateAggregateSource(provider, shape.AggregateSourceType, member);
            if (shape.AggregateResultColumns != null)
                SelectClause.ValidateAggregateResult(resultType, shape.AggregateResultColumns, provider);
        }

        private string ArgumentShape()
        {
            var shape = new StringBuilder();
            for (var index = 0; index < Count; index++)
            {
                var operation = Template._operations[index];
                var arguments = _arguments[index];
                if (!operation.Enabled(arguments)) { shape.Append("off;"); continue; }
                shape.Append("on;");
                for (var slot = 0; slot < arguments.Length; slot++)
                {
                    if (slot == operation.ValueArgument) continue;
                    var value = Convert.ToString(arguments[slot], CultureInfo.InvariantCulture);
                    shape.Append(value?.Length ?? -1).Append(':').Append(value).Append(';');
                }
                if (operation.IndexedValues)
                {
                    // 不保存请求值；每个独立槽的空值状态都会改变参数布局。
                    var collections = _values[index] as CollectionValues;
                    foreach (var item in collections?.Values ?? (object[])_values[index])
                        shape.Append(item == null ? -1 : -2).Append(';');
                    // Record each IN occurrence: equal totals do not imply equal SQL shapes.
                    if (collections != null)
                        foreach (var count in collections.Counts) shape.Append(count).Append(';');
                    else if (operation.CollectionShape) shape.Append(_parameterCounts[index]).Append(';');
                }
                else
                    shape.Append(_comparisons[index] is Operator.In or Operator.NotIn ? _parameterCounts[index] :
                        _values[index] == null ? -1 : -2).Append(';');
            }
            return shape.ToString();
        }

        private CompiledShape Compile(Type resultType, out SqlBuilderExecutionSnapshot boundSnapshot)
        {
            var builder = (SqlBuilderBase)BoundBuilder;
            var select = (SelectClause)((ISqlQueryClauseAccessor)builder).SelectClause;
            select.ValidateStructure();
            var aggregateMembers = new HashSet<string>(StringComparer.Ordinal);
            void CollectAggregates(IEnumerable<SqlProjectionColumn> columns)
            {
                foreach (var column in columns)
                    if (column.Function.HasValue && column.MemberName != null) aggregateMembers.Add(column.MemberName);
            }
            if (builder.ExistingSelectClause is { ProjectionMode: SqlProjectionMode.Explicit } projection)
                CollectAggregates(projection.ProjectionLayout());
            if (builder.ExistingOrderByClause is { } order) CollectAggregates(order.LogicalColumns);
            Dictionary<string, int>[] ordinals = null;
            SqlProjectionColumn[] aggregateResults = null;
            if (resultType != typeof(void))
            {
                select.ValidateResult(resultType, null, "Id");
                var layout = select.ProjectionLayout();
                if (!SqlFunctionProjectionParser.IsScalar(resultType) && layout.Any(column => column.Function.HasValue))
                    aggregateResults = layout.Where(column => column.Function.HasValue).ToArray();
                if (layout.Count == 0) layout = select.EntityColumns(((FromClause)((ISqlQueryClauseAccessor)builder).FromClause).Sources.Single(), false);
                var columns = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                for (var index = 0; index < layout.Count; index++)
                {
                    var column = layout[index].ToColumn(select.ProjectionContext);
                    columns.Add(column.ColumnAlias ?? column.Name, index);
                }
                ordinals = new[] { columns };
            }
            boundSnapshot = SqlBuilderRuntimeBridge.CreateExecutionSnapshot(builder);
            System.Threading.Interlocked.Increment(ref Template._compiledShapeCount);
            var slots = boundSnapshot.Parameters.ToArray();
            foreach (var slot in slots) { slot.Value = null; slot.OriginalValue = null; }
            return new CompiledShape
            {
                Snapshot = boundSnapshot.WithParameters(slots), Ordinals = ordinals,
                AggregateSourceType = aggregateMembers.Count == 0 ? null :
                    ((FromClause)((ISqlQueryClauseAccessor)builder).FromClause).Sources.Single().EntityType,
                AggregateSourceMembers = aggregateMembers.Count == 0 ? null : aggregateMembers.ToArray(), AggregateResultColumns = aggregateResults
            };
        }
    }
}
