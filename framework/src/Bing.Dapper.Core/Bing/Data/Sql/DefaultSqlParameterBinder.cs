using Bing.Data.Sql.Builders;
using Bing.Data.Sql.Builders.Params;
using Bing.Data.Sql.Configs;
using Bing.Data.Sql.Metadata;
using Bing.Data.Enums;
using System.Reflection;

namespace Bing.Data.Sql;

/// <summary>
/// 默认 Sql 参数绑定器
/// </summary>
internal sealed class DefaultSqlParameterBinder : IDapperParameterBinder
{
    private readonly IEntityModelMetadataProvider _models;
    /// <summary>
    /// 实体映射解析器
    /// </summary>
    private readonly IEntityMappingResolver _entityMappingResolver;

    /// <summary>
    /// 数据库上下文访问器
    /// </summary>
    private readonly IDatabaseContextAccessor _databaseContextAccessor;

    /// <summary>
    /// Sql 参数工厂
    /// </summary>
    private readonly ISqlParameterFactory _sqlParameterFactory;

    /// <summary>
    /// Sql 元数据配置
    /// </summary>
    private readonly SqlMetadataOptions _options;

    /// <summary>
    /// SQL 数据库上下文解析器
    /// </summary>
    private readonly ISqlDatabaseContextResolver _databaseContextResolver;

    /// <summary>
    /// SQL 参数解析器
    /// </summary>
    private readonly ISqlParameterResolver _parameterResolver;

    /// <summary>
    /// 数据库参数定制器集合
    /// </summary>
    private readonly IReadOnlyCollection<ISqlDbParameterCustomizer> _dbParameterCustomizers;

    /// <summary>
    /// 初始化一个 <see cref="DefaultSqlParameterBinder"/> 类型的实例。
    /// </summary>
    /// <param name="entityMappingResolver">实体映射解析器</param>
    /// <param name="databaseContextAccessor">数据库上下文访问器</param>
    /// <param name="sqlParameterFactory">Sql 参数工厂</param>
    /// <param name="options">Sql 元数据配置</param>
    /// <param name="databaseContextResolver">SQL 数据库上下文解析器</param>
    /// <param name="parameterResolver">SQL 参数解析器</param>
    /// <param name="dbParameterCustomizers">数据库参数定制器集合</param>
    /// <param name="models">生成式模型提供程序。</param>
    public DefaultSqlParameterBinder(IEntityMappingResolver entityMappingResolver = null,
        IDatabaseContextAccessor databaseContextAccessor = null,
        ISqlParameterFactory sqlParameterFactory = null, SqlMetadataOptions options = null,
        ISqlDatabaseContextResolver databaseContextResolver = null, ISqlParameterResolver parameterResolver = null,
        IEnumerable<ISqlDbParameterCustomizer> dbParameterCustomizers = null,
        IEntityModelMetadataProvider models = null)
    {
        _models = models ?? new GeneratedEntityModelMetadataProvider();
        _options = options ?? new SqlMetadataOptions();
        _databaseContextAccessor = databaseContextAccessor;
        _databaseContextResolver = databaseContextResolver ?? new DefaultSqlDatabaseContextResolver(databaseContextAccessor,
            _options);
        var mappingModels = _models is CompositeEntityModelMetadataProvider
            ? _models
            : new CompositeEntityModelMetadataProvider(new[] { _models },
                _options.ExecutionMode == SqlExecutionMode.GeneratedOnly);
        _entityMappingResolver = entityMappingResolver ?? new DefaultEntityMappingResolver(
            databaseContextAccessor: databaseContextAccessor, options: _options,
            entityModelMetadataProvider: mappingModels);
        _sqlParameterFactory = sqlParameterFactory ?? new DefaultSqlParameterFactory(
            new DefaultFieldValueConverterSelector(null, _options), databaseContextAccessor, _options);
        _parameterResolver = parameterResolver ?? SqlParameterRuntimeBridge.CreateDefaultResolver();
        _dbParameterCustomizers = dbParameterCustomizers?.Where(t => t != null).ToList() ??
                      new List<ISqlDbParameterCustomizer>();
    }

    /// <inheritdoc />
    public object Bind(ISqlBuilder builder) => Bind(builder, null);

    /// <inheritdoc />
    public object Bind(ISqlBuilder builder, SqlOptions options)
        => Bind(builder, options, null);

    /// <inheritdoc />
    public object Bind(ISqlBuilder builder, SqlOptions options, SqlParameterBindingContext context)
    {
        if (builder == null)
            return null;
        var parameters = GetSqlParams(builder, options, context);
        if (parameters.Count > 0)
            return CreateParameters(parameters);
        return builder.GetParams().Count == 0 ? null : builder.GetParams();
    }

    /// <inheritdoc />
    public object Bind(object parameter) => Bind(parameter, null);

    /// <inheritdoc />
    public object Bind(object parameter, SqlOptions options)
        => Bind(parameter, options, null);

    /// <inheritdoc />
    public object Bind(object parameter, SqlOptions options, SqlParameterBindingContext context)
    {
        if (parameter == null)
            return null;
        if (SqlRuntimeFeatures.ReflectionFallbackEnabled && parameter is global::Dapper.DynamicParameters dynamicParameters)
        {
            if (_options.ExecutionMode == SqlExecutionMode.GeneratedOnly)
                throw new NotSupportedException("严格生成模式要求生成参数模型或结构化 SqlParam 参数。");
            return new DynamicParametersOutputAccessor(dynamicParameters);
        }
        if (SqlRuntimeFeatures.ReflectionFallbackEnabled && parameter is SqlMapper.IDynamicParameters)
            return parameter;
        if (parameter is ISqlParameterMap or IEnumerable<SqlParam>)
            return CreateParameters(GetSqlParams(parameter, options, context));
        if ((_options.ExecutionMode != SqlExecutionMode.Compatible || !SqlRuntimeFeatures.ReflectionFallbackEnabled) &&
            TryGetDictionaryParameters(parameter, options, out var dictionaryParameters))
            return CreateParameters(dictionaryParameters);
        if (TryGetGeneratedParameters(parameter, options, out var generated))
            return CreateParameters(generated);
        if (!SqlRuntimeFeatures.ReflectionFallbackEnabled || _options.ExecutionMode == SqlExecutionMode.GeneratedOnly)
            throw new NotSupportedException($"参数类型 {parameter.GetType().FullName} 没有生成的读取器，请注册 SqlParameters 模型。");
        return parameter;
    }

    /// <summary>发送命令前决定是否需要 Dapper 的列表展开，避免把不支持的容器送入静态执行。</summary>
    private object CreateParameters(IReadOnlyCollection<SqlParam> parameters)
    {
        var list = parameters.FirstOrDefault(NeedsListExpansion);
        if (list == null)
            return new StaticMetadataParameters(parameters, _dbParameterCustomizers);
        if (!SqlRuntimeFeatures.ReflectionFallbackEnabled || _options.ExecutionMode == SqlExecutionMode.GeneratedOnly)
            throw new NotSupportedException($"参数 '{list.Name}' 需要列表展开，严格生成模式暂不支持。请使用 Builder 的 In 参数或 Provider 原生数组。");
        if (parameters.Any(parameter => NeedsListExpansion(parameter) &&
                parameter.Direction is not (null or ParameterDirection.Input)))
            throw new NotSupportedException("列表展开仅支持输入参数。");
        return new MetadataDynamicParameters(parameters, _dbParameterCustomizers);
    }

    /// <summary>判断转换后的值；二进制和 PostgreSQL 原生集合始终是一个 Provider 参数。</summary>
    private static bool NeedsListExpansion(SqlParam parameter) =>
        parameter?.Value is System.Collections.IEnumerable and not string and not byte[] &&
        parameter.DatabaseType != DatabaseType.PgSql;

    /// <inheritdoc />
    public IReadOnlyCollection<SqlParam> GetSqlParams(ISqlBuilder builder, SqlOptions options)
        => GetSqlParams(builder, options, null);

    /// <inheritdoc />
    public IReadOnlyCollection<SqlParam> GetSqlParams(ISqlBuilder builder, SqlOptions options,
        SqlParameterBindingContext context)
    {
        if (builder is ISqlCommonPartAccessor accessor && accessor.ParameterManager is IAdvancedParameterManager advanced)
            return advanced.GetSqlParams().Values.Where(t => t != null).ToList();
        return new List<SqlParam>();
    }

    /// <inheritdoc />
    public IReadOnlyCollection<SqlParam> GetSqlParams(object parameter, SqlOptions options)
        => GetSqlParams(parameter, options, null);

    /// <inheritdoc />
    public IReadOnlyCollection<SqlParam> GetSqlParams(object parameter, SqlOptions options,
        SqlParameterBindingContext context)
    {
        if (parameter is ISqlParameterMap or IEnumerable<SqlParam>)
        {
            var databaseContext = GetDatabaseContext(options);
            if ((!SqlRuntimeFeatures.ReflectionFallbackEnabled || _options.ExecutionMode == SqlExecutionMode.GeneratedOnly) &&
                parameter is ISqlParameterMap map)
                parameter = SnapshotGeneratedMap(map, _models);
            var result = _parameterResolver.Resolve(CreateBindingContext(parameter, options, context,
                databaseContext));
            return result.Items.Select(t => CreateSqlParam(t, options, databaseContext))
                .Where(t => t != null).ToList();
        }
        if ((_options.ExecutionMode != SqlExecutionMode.Compatible || !SqlRuntimeFeatures.ReflectionFallbackEnabled) &&
            TryGetDictionaryParameters(parameter, options, out var dictionaryParameters))
            return dictionaryParameters;
        if (parameter != null && TryGetGeneratedParameters(parameter, options, out var generated))
            return generated;
        return new List<SqlParam>();
    }

    // 元数据必须来自显式登记且包含可用的静态读取器；不触发组合提供器的反射回退。
    internal static EntityModelMetadata GetGeneratedMapModel(ISqlParameterMap map, IEntityModelMetadataProvider models)
    {
        if (map is not ISqlParameterMapSourceOverride || map.Source == null || models == null)
            return null;
        var sourceType = map.Source.GetType();
        var model = models is CompositeEntityModelMetadataProvider composite
            ? composite.GetRegisteredMetadata(sourceType)
            : models.GetMetadata(sourceType);
        return model?.EntityType == sourceType &&
               model.Properties.Values.All(member => member.IsIgnored || !member.CanRead || member.GeneratedGetter != null)
            ? model : null;
    }

    internal static ISqlParameterMap SnapshotGeneratedMap(ISqlParameterMap map, IEntityModelMetadataProvider models)
    {
        var source = map.Source;
        if (source == null || source is IReadOnlyDictionary<string, object> || source is IDictionary<string, object>)
            return map;
        var model = GetGeneratedMapModel(map, models);
        if (model == null)
            throw new NotSupportedException("严格生成模式的参数映射要求字典参数源或已登记的生成读取器。");
        return new GeneratedMapSnapshot((ISqlParameterMapSourceOverride)map, source, model);
    }

    private sealed class GeneratedMapSnapshot : ISqlParameterMap
    {
        private readonly ISqlParameterMapSourceOverride _map;
        private readonly object _source;
        private readonly EntityModelMetadata _model;

        public GeneratedMapSnapshot(ISqlParameterMapSourceOverride map, object source, EntityModelMetadata model)
        {
            _map = map;
            _source = source;
            _model = model;
        }

        public object Source
        {
            get
            {
                var values = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                foreach (var member in _model.Properties.Values)
                    if (!member.IsIgnored && member.CanRead)
                        values.Add(member.PropertyName, member.GeneratedGetter(_source));
                return values;
            }
        }

        public IReadOnlyCollection<SqlParameterMapItem> GetItems()
        {
            var items = _map.GetItems(null);
            foreach (var item in items)
            {
                if (item.HasExplicitValue)
                    continue;
                var member = FindReadableMember(item.Name) ?? FindReadableMember(item.PropertyName);
                if (member == null)
                    continue;
                if (member.GeneratedGetter == null)
                    throw new NotSupportedException("严格生成模式的参数映射要求已登记的生成读取器。");
                item.Value = member.GeneratedGetter(_source);
                item.ValueResolved = true;
            }
            return items;
        }

        private EntityPropertyMetadata FindReadableMember(string name) =>
            !string.IsNullOrWhiteSpace(name) && _model.Properties.TryGetValue(name, out var member) && member.CanRead
                ? member : null;
    }

    /// <summary>已知字典容器直接枚举参数，无需实体属性扫描。</summary>
    private bool TryGetDictionaryParameters(object source, SqlOptions options, out IReadOnlyCollection<SqlParam> parameters)
    {
        switch (source)
        {
            case IReadOnlyDictionary<string, object> dictionary:
                parameters = BindDictionaryParameters(dictionary, dictionary.Count, options);
                return true;
            case IDictionary<string, object> dictionary:
                parameters = BindDictionaryParameters(dictionary, dictionary.Count, options);
                return true;
            default:
                parameters = null;
                return false;
        }
    }

    private IReadOnlyCollection<SqlParam> BindDictionaryParameters(
        IEnumerable<KeyValuePair<string, object>> values, int count, SqlOptions options)
    {
        if (count == 0)
            return Array.Empty<SqlParam>();

        var databaseContext = GetDatabaseContext(options);
        var parameters = new SqlParam[count];
        var index = 0;
        foreach (var item in values)
        {
            parameters[index++] = _sqlParameterFactory.Create(item.Key, item.Value, null,
                databaseContext, source: SqlParameterSource.RawSql);
        }

        return parameters;
    }

    /// <summary>通过最终映射和生成访问器读取命名参数，转换只在参数工厂中执行一次。</summary>
    private bool TryGetGeneratedParameters(object source, SqlOptions options, out IReadOnlyCollection<SqlParam> parameters)
    {
        parameters = null;
        var sourceType = source.GetType();
        var model = _models is CompositeEntityModelMetadataProvider composite
            ? composite.GetRegisteredMetadata(sourceType)
            : _models.GetMetadata(sourceType);
        if (model == null || model.Properties.Values.Any(member => !member.IsIgnored && member.CanRead && member.GeneratedGetter == null))
            return false;
        // Compatible 模式仍允许已登记类型享有生成参数访问，未登记对象交给现有 Dapper 路径。
        EntityMappingMetadata mapping;
        var databaseContext = GetDatabaseContext(options);
        var modelType = model.EntityType;
        try { mapping = _entityMappingResolver.Resolve(modelType, databaseContext); }
        catch (NotSupportedException) when (_options.ExecutionMode != SqlExecutionMode.GeneratedOnly) { return false; }
        var mappedProperties = mapping.Model?.Properties.Values;
        if (mappedProperties == null)
            return false;

        var count = 0;
        foreach (var member in mappedProperties)
        {
            if (!member.IsIgnored && member.CanRead)
            {
                if (member.GeneratedGetter == null)
                    return false;
                count++;
            }
        }

        var generated = new SqlParam[count];
        var index = 0;
        foreach (var member in mappedProperties)
        {
            if (!member.IsIgnored && member.CanRead)
            {
                generated[index++] = _sqlParameterFactory.Create(member.PropertyName,
                    member.GeneratedGetter(source), mapping.Columns[member.PropertyName], databaseContext, modelType,
                    SqlParameterSource.RawSql);
            }
        }

        parameters = generated;
        return true;
    }

    /// <summary>
    /// 创建包含当前执行信息的参数绑定上下文
    /// </summary>
    /// <param name="parameter">参数对象</param>
    /// <param name="options">Sql 配置</param>
    /// <param name="context">调用方提供的执行上下文</param>
    /// <param name="databaseContext">当前绑定使用的数据库上下文。</param>
    /// <returns>参数绑定上下文</returns>
    private SqlParameterBindingContext CreateBindingContext(object parameter, SqlOptions options,
        SqlParameterBindingContext context, DatabaseContext databaseContext)
    {
        return new SqlParameterBindingContext
        {
            Sql = context?.Sql,
            DbKey = context?.DbKey ?? databaseContext?.DataSource?.Key ?? databaseContext?.DbKey,
            DatabaseType = context?.DatabaseType ?? databaseContext?.DataSource?.DatabaseType ??
                           options?.DatabaseType ?? default,
            EntityType = context?.EntityType ?? (parameter as ISqlParameterMap)?.GetItems().FirstOrDefault()?.EntityType,
            Source = parameter
        };
    }

    /// <summary>
    /// 绑定参数映射
    /// </summary>
    /// <param name="map">参数映射</param>
    /// <returns>Dapper 可识别的参数对象</returns>
    private object Bind(ISqlParameterMap map) => Bind(map, null);

    /// <summary>
    /// 绑定参数映射
    /// </summary>
    /// <param name="map">参数映射</param>
    /// <param name="options">Sql 配置</param>
    /// <returns>Dapper 可识别的参数对象</returns>
    private object Bind(ISqlParameterMap map, SqlOptions options)
    {
        if (map == null)
            return null;
        return CreateParameters(GetSqlParams(map, options));
    }

    /// <summary>
    /// 创建增强 SQL 参数。
    /// </summary>
    /// <param name="item">参数映射项</param>
    /// <returns>Sql 参数</returns>
    private SqlParam CreateSqlParam(SqlParameterMapItem item) => CreateSqlParam(item, null);

    /// <summary>
    /// 创建增强 SQL 参数。
    /// </summary>
    /// <param name="item">参数映射项</param>
    /// <param name="options">Sql 配置</param>
    /// <returns>Sql 参数</returns>
    private SqlParam CreateSqlParam(SqlParameterMapItem item, SqlOptions options)
        => CreateSqlParam(item, options, GetDatabaseContext(options));

    /// <summary>
    /// 创建增强 SQL 参数，并复用当前绑定已经解析的数据库上下文。
    /// </summary>
    /// <param name="item">参数映射项。</param>
    /// <param name="options">Sql 配置。</param>
    /// <param name="databaseContext">当前绑定使用的数据库上下文。</param>
    /// <returns>增强 SQL 参数。</returns>
    private SqlParam CreateSqlParam(SqlParameterMapItem item, SqlOptions options,
        DatabaseContext databaseContext)
    {
        if (item == null)
            return null;
        if (item.ValueResolved == false && item.HasExplicitValue == false)
        {
            return new SqlParam(item.Name, item.Value)
            {
                EntityType = item.EntityType,
                PropertyName = item.PropertyName,
                Source = SqlParameterSource.RawSql,
                MetadataLevel = SqlParameterMetadataLevel.Weak
            };
        }
        var column = ResolveColumnMetadata(item.EntityType, item.PropertyName, options, databaseContext);
        return _sqlParameterFactory.Create(item.Name, item.Value, column, databaseContext, item.EntityType,
            SqlParameterSource.RawSql);
    }

    /// <summary>
    /// 创建增强 SQL 参数。
    /// </summary>
    /// <param name="item">参数绑定项</param>
    /// <param name="options">Sql 配置</param>
    /// <returns>增强 Sql 参数</returns>
    private SqlParam CreateSqlParam(SqlParameterBindingItem item, SqlOptions options)
        => CreateSqlParam(item, options, GetDatabaseContext(options));

    /// <summary>
    /// 创建绑定项参数，并复用当前绑定已经解析的数据库上下文。
    /// </summary>
    /// <param name="item">参数绑定项。</param>
    /// <param name="options">Sql 配置。</param>
    /// <param name="databaseContext">当前绑定使用的数据库上下文。</param>
    /// <returns>增强 SQL 参数。</returns>
    private SqlParam CreateSqlParam(SqlParameterBindingItem item, SqlOptions options,
        DatabaseContext databaseContext)
    {
        if (item == null)
            return null;
        var metadata = item.Metadata;
        // Builder/实体命令已经通过字段工厂转换；命令绑定只配置真实 DbParameter。
        if (metadata?.IsProviderValue == true)
            return metadata;
        var parameterName = metadata != null &&
                    metadata.Source is not (SqlParameterSource.Unknown or SqlParameterSource.RawSql) &&
                            string.IsNullOrWhiteSpace(metadata.Name) == false
            ? metadata.Name
            : item.Name;
        var column = ResolveColumnMetadata(metadata?.EntityType, metadata?.PropertyName, options, databaseContext);
        var converted = _sqlParameterFactory.Create(parameterName, item.Value, column, databaseContext,
            metadata?.EntityType, metadata?.Source ?? SqlParameterSource.RawSql);
        return new SqlParam(parameterName, converted.Value, metadata?.DbType ?? converted.DbType,
            metadata?.Direction ?? converted.Direction, metadata?.Size ?? converted.Size,
            metadata?.Precision ?? converted.Precision, metadata?.Scale ?? converted.Scale)
        {
            OriginalValue = item.OriginalValue,
            IsProviderValue = converted.IsProviderValue,
            EntityType = metadata?.EntityType ?? converted.EntityType,
            PropertyName = metadata?.PropertyName ?? converted.PropertyName,
            ColumnName = metadata?.ColumnName ?? converted.ColumnName,
            DatabaseType = metadata?.DatabaseType ?? converted.DatabaseType,
            ProviderTypeName = metadata?.ProviderTypeName ?? converted.ProviderTypeName,
            Source = metadata?.Source ?? converted.Source,
            MetadataLevel = metadata?.MetadataLevel > converted.MetadataLevel
                ? metadata.MetadataLevel
                : converted.MetadataLevel,
            StorageKind = metadata?.StorageKind ?? converted.StorageKind,
            ConverterKind = metadata?.ConverterKind ?? converted.ConverterKind,
            CustomConverterName = metadata?.CustomConverterName ?? converted.CustomConverterName
        };
    }

    /// <summary>
    /// 解析列映射元数据
    /// </summary>
    /// <param name="entityType">实体类型</param>
    /// <param name="propertyOrColumnName">属性名或列名</param>
    /// <returns>列映射元数据</returns>
    private ColumnMappingMetadata ResolveColumnMetadata(Type entityType, string propertyOrColumnName) =>
        ResolveColumnMetadata(entityType, propertyOrColumnName, null);

    /// <summary>
    /// 解析列映射元数据
    /// </summary>
    /// <param name="entityType">实体类型</param>
    /// <param name="propertyOrColumnName">属性名或列名</param>
    /// <param name="options">Sql 配置</param>
    /// <returns>列映射元数据</returns>
    private ColumnMappingMetadata ResolveColumnMetadata(Type entityType, string propertyOrColumnName,
        SqlOptions options)
        => ResolveColumnMetadata(entityType, propertyOrColumnName, options, GetDatabaseContext(options));

    /// <summary>
    /// 使用已解析的数据库上下文查找列映射，避免同一次绑定重复解析上下文。
    /// </summary>
    /// <param name="entityType">实体类型。</param>
    /// <param name="propertyOrColumnName">属性名或列名。</param>
    /// <param name="options">Sql 配置。</param>
    /// <param name="databaseContext">当前绑定使用的数据库上下文。</param>
    /// <returns>匹配的列映射。</returns>
    private ColumnMappingMetadata ResolveColumnMetadata(Type entityType, string propertyOrColumnName,
        SqlOptions options, DatabaseContext databaseContext)
    {
        if (entityType == null || string.IsNullOrWhiteSpace(propertyOrColumnName))
            return null;
        var mapping = _entityMappingResolver.Resolve(entityType, databaseContext);
        if (mapping?.Columns == null || mapping.Columns.Count == 0)
            return null;
        if (mapping.Columns.TryGetValue(propertyOrColumnName, out var column))
            return column;
        return mapping.Columns.Values.FirstOrDefault(t =>
            string.Equals(t.PropertyName, propertyOrColumnName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(t.ColumnName, propertyOrColumnName, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 获取数据库上下文
    /// </summary>
    /// <returns>数据库上下文</returns>
    private DatabaseContext GetDatabaseContext() =>
        GetDatabaseContext(null);

    /// <summary>
    /// 获取数据库上下文
    /// </summary>
    /// <param name="options">Sql 配置</param>
    /// <returns>数据库上下文</returns>
    private DatabaseContext GetDatabaseContext(SqlOptions options) =>
        _databaseContextResolver?.Resolve(options) ?? options.GetDatabaseContext() ?? _databaseContextAccessor?.Current ??
        _options.DefaultDatabaseContext;

    /// <summary>
    /// 元数据参数对象
    /// </summary>
    private class MetadataDynamicParameters : SqlMapper.IDynamicParameters, ISqlOutputParameterAccessor,
        ISqlOutputParameterSnapshotProvider, IDapperParameterSet
    {
        /// <summary>
        /// 参数集合
        /// </summary>
        private readonly IReadOnlyCollection<SqlParam> _parameters;

        /// <summary>
        /// 数据库参数定制器集合
        /// </summary>
        private readonly IReadOnlyCollection<ISqlDbParameterCustomizer> _customizers;

        /// <summary>
        /// 实际创建的数据库参数
        /// </summary>
        private readonly IDictionary<string, IDbDataParameter> _dbParameters =
            new Dictionary<string, IDbDataParameter>(StringComparer.OrdinalIgnoreCase);

        /// <inheritdoc />
        public IReadOnlyCollection<SqlParam> Parameters => _parameters;

        /// <summary>
        /// 初始化一个 <see cref="MetadataDynamicParameters"/> 类型的实例。
        /// </summary>
        /// <param name="parameters">参数集合</param>
        /// <param name="customizers">数据库参数定制器集合</param>
        public MetadataDynamicParameters(IEnumerable<SqlParam> parameters,
            IReadOnlyCollection<ISqlDbParameterCustomizer> customizers = null)
        {
            _parameters = parameters?.Where(t => t != null).ToList() ?? new List<SqlParam>();
            _customizers = customizers ?? Array.Empty<ISqlDbParameterCustomizer>();
        }

        /// <inheritdoc />
        public void AddParameters(IDbCommand command, SqlMapper.Identity identity)
            => BindTo(command);

        /// <inheritdoc />
        public void BindTo(IDbCommand command)
        {
            if (command == null)
                return;
            foreach (var parameter in _parameters)
            {
                if (SqlRuntimeFeatures.ReflectionFallbackEnabled && NeedsListExpansion(parameter))
                {
                    SqlDynamicCommandRunner.BindList(command, NormalizeName(parameter.Name), parameter.Value);
                    continue;
                }
                var dbParameter = AddParameter(command, parameter, _customizers);
                _dbParameters[NormalizeName(parameter.Name)] = dbParameter;
            }
        }

        /// <summary>
        /// 添加参数
        /// </summary>
        /// <param name="command">命令对象</param>
        /// <param name="parameter">Sql 参数</param>
        /// <param name="customizers">数据库参数定制器集合</param>
        /// <returns>已添加到命令对象的数据库参数。</returns>
        private static IDbDataParameter AddParameter(IDbCommand command, SqlParam parameter,
            IEnumerable<ISqlDbParameterCustomizer> customizers)
        {
            var dbParameter = command.CreateParameter();
            dbParameter.ParameterName = parameter.Name;
            dbParameter.Value = parameter.Value ?? DBNull.Value;
            if (parameter.DbType.HasValue)
                dbParameter.DbType = parameter.DbType.Value;
            if (parameter.Direction.HasValue)
                dbParameter.Direction = parameter.Direction.Value;
            if (parameter.Size.HasValue)
                dbParameter.Size = parameter.Size.Value;
            if (parameter.Precision.HasValue)
                dbParameter.Precision = parameter.Precision.Value;
            if (parameter.Scale.HasValue)
                dbParameter.Scale = parameter.Scale.Value;
            var customizer = customizers?.FirstOrDefault(t => t is not ISqlTypeHandlerParameterAdapter &&
                t.CanHandle(parameter.DatabaseType ?? default));
            customizer?.Configure(dbParameter, parameter);
            if (customizers != null)
                foreach (var adapter in customizers.Where(t => t is ISqlTypeHandlerParameterAdapter &&
                             t.CanHandle(parameter.DatabaseType ?? default)))
                    adapter.Configure(dbParameter, parameter);
            command.Parameters.Add(dbParameter);
            return dbParameter;
        }

        /// <inheritdoc />
        public object GetValue(string name)
        {
            if (TryGetOutputParameter(name, out var parameter) == false)
                throw new KeyNotFoundException($"未找到输出参数 '{name}'。");
            return parameter.Value == DBNull.Value ? null : parameter.Value;
        }

        /// <inheritdoc />
        public T GetValue<T>(string name)
        {
            if (TryGetOutputParameter(name, out var parameter) == false)
                throw new KeyNotFoundException($"未找到输出参数 '{name}'。");
            var rawValue = parameter.Value == DBNull.Value ? null : parameter.Value;
            if (rawValue == null)
            {
                if (SqlOutputParameterValueConverter.IsNullableType<T>())
                    return default;
                throw new InvalidOperationException($"输出参数 '{name}' 的值为数据库 NULL，无法转换为非空类型 {typeof(T).FullName}。");
            }
            if (SqlOutputParameterValueConverter.TryConvert(rawValue, out T value))
                return value;
            throw new InvalidCastException($"输出参数 '{name}' 无法转换为 {typeof(T).FullName}。");
        }

        /// <inheritdoc />
        public bool TryGetValue<T>(string name, out T value)
        {
            if (TryGetOutputParameter(name, out var parameter) == false)
            {
                value = default;
                return false;
            }
            var rawValue = parameter.Value == DBNull.Value ? null : parameter.Value;
            if (rawValue == null)
            {
                value = default;
                return SqlOutputParameterValueConverter.IsNullableType<T>();
            }
            return SqlOutputParameterValueConverter.TryConvert(rawValue, out value);
        }

        /// <inheritdoc />
        public ISqlOutputParameterAccessor CreateSnapshot() => new SqlOutputParameterSnapshot(_dbParameters
            .Where(item => item.Value.Direction is ParameterDirection.Output or ParameterDirection.InputOutput or
                           ParameterDirection.ReturnValue)
            .Select(item => new KeyValuePair<string, object>(item.Key,
                item.Value.Value == DBNull.Value ? null : item.Value.Value)));

        /// <summary>
        /// 查找实际创建的输出数据库参数。
        /// </summary>
        /// <param name="name">参数名称。</param>
        /// <param name="parameter">命中的输出数据库参数。</param>
        /// <returns>参数存在且其方向属于输出方向时返回 <see langword="true"/>。</returns>
        private bool TryGetOutputParameter(string name, out IDbDataParameter parameter)
        {
            if (_dbParameters.TryGetValue(NormalizeName(name), out parameter) == false)
                return false;
            return parameter.Direction is ParameterDirection.Output or ParameterDirection.InputOutput or
                ParameterDirection.ReturnValue;
        }

        /// <summary>
        /// 规范化参数名称
        /// </summary>
        /// <param name="name">参数名称</param>
        /// <returns>标准参数名称</returns>
        private static string NormalizeName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return string.Empty;
            name = name.Trim();
            return name[0] is '@' or ':' or '?' ? name.Substring(1) : name;
        }
    }

    /// <summary>只有能力检查通过的单值参数集合才声明可供静态命令使用。</summary>
    private sealed class StaticMetadataParameters : MetadataDynamicParameters, ISqlStaticParameterSource
    {
        internal StaticMetadataParameters(IEnumerable<SqlParam> parameters,
            IReadOnlyCollection<ISqlDbParameterCustomizer> customizers) : base(parameters, customizers) { }
    }
}

/// <summary>
/// 原生 Dapper 参数集合的输出参数访问器。
/// </summary>
/// <remarks>
/// 该适配器只在过程执行期间临时持有 <see cref="global::Dapper.DynamicParameters"/>；
/// <see cref="SqlProcedureResult{TResult}"/> 构造时会立即将其转换为独立值快照。
/// </remarks>
internal sealed class DynamicParametersOutputAccessor : SqlMapper.IDynamicParameters, ISqlOutputParameterAccessor,
    ISqlOutputParameterSnapshotProvider
{
    /// <summary>
    /// Dapper 原生参数字典字段。
    /// </summary>
    /// <remarks>
    /// Dapper 2.1.28 未公开参数方向枚举 API；框架使用锁定版本的内部元数据，
    /// 以便在创建连接和命令前完成输出参数能力校验。
    /// </remarks>
    private static readonly FieldInfo ParametersField = typeof(global::Dapper.DynamicParameters).GetField("parameters",
        BindingFlags.Instance | BindingFlags.NonPublic);

    /// <summary>
    /// Dapper 原生参数项方向属性。
    /// </summary>
    private static readonly PropertyInfo ParameterDirectionProperty = ParametersField?.FieldType.GetGenericArguments()
        .LastOrDefault()?.GetProperty("ParameterDirection", BindingFlags.Instance | BindingFlags.Public);

    /// <summary>
    /// 原生 Dapper 参数集合。
    /// </summary>
    private readonly global::Dapper.DynamicParameters _parameters;

    /// <summary>
    /// 本次执行实际创建的输出数据库参数。
    /// </summary>
    private readonly IDictionary<string, IDbDataParameter> _outputParameters =
        new Dictionary<string, IDbDataParameter>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 当前过程是否允许输出参数。
    /// </summary>
    private bool _supportsOutputParameters = true;

    /// <summary>
    /// 输出参数关闭时的失败原因。
    /// </summary>
    private SqlCapabilityFailureReason _outputParametersFailureReason =
        SqlCapabilityFailureReason.ProviderImplementationGap;

    /// <summary>
    /// 输出参数校验使用的 Provider Key。
    /// </summary>
    private string _providerKey;

    /// <summary>
    /// 初始化一个 <see cref="DynamicParametersOutputAccessor"/> 类型的实例。
    /// </summary>
    /// <param name="parameters">当前执行使用的参数集合。</param>
    public DynamicParametersOutputAccessor(global::Dapper.DynamicParameters parameters) =>
        _parameters = parameters ?? throw new ArgumentNullException(nameof(parameters));

    /// <summary>
    /// 检查原生 Dapper 参数集合是否声明输出方向。
    /// </summary>
    /// <param name="parameters">原生 Dapper 参数集合。</param>
    /// <returns>存在 Output、InputOutput 或 ReturnValue 参数时返回 <see langword="true"/>。</returns>
    /// <exception cref="InvalidOperationException">当前 Dapper 版本不再提供所需的参数方向元数据时抛出。</exception>
    internal static bool HasOutputParameters(global::Dapper.DynamicParameters parameters)
    {
        if (parameters == null)
            return false;
        if (ParametersField == null || ParameterDirectionProperty == null)
            throw new InvalidOperationException("当前 Dapper 版本未提供原生参数方向元数据，无法安全校验存储过程输出参数。");
        if (ParametersField.GetValue(parameters) is not System.Collections.IEnumerable parameterEntries)
            throw new InvalidOperationException("无法读取原生 Dapper 参数集合，无法安全校验存储过程输出参数。");
        foreach (var entry in parameterEntries)
        {
            var parameter = entry?.GetType().GetProperty("Value", BindingFlags.Instance | BindingFlags.Public)
                ?.GetValue(entry);
            if (ParameterDirectionProperty.GetValue(parameter) is ParameterDirection direction &&
                direction is ParameterDirection.Output or ParameterDirection.InputOutput or ParameterDirection.ReturnValue)
                return true;
        }
        return false;
    }

    /// <summary>
    /// 配置当前过程的输出参数能力。
    /// </summary>
    /// <param name="supportsOutputParameters">是否允许输出参数。</param>
    /// <param name="failureReason">输出参数关闭时的失败原因。</param>
    /// <param name="providerKey">当前 Provider Key。</param>
    internal void SetOutputParametersSupported(bool supportsOutputParameters,
        SqlCapabilityFailureReason failureReason, string providerKey)
    {
        _supportsOutputParameters = supportsOutputParameters;
        _outputParametersFailureReason = failureReason;
        _providerKey = providerKey;
    }

    /// <inheritdoc />
    public void AddParameters(IDbCommand command, SqlMapper.Identity identity)
    {
        ((SqlMapper.IDynamicParameters)_parameters).AddParameters(command, identity);
        _outputParameters.Clear();
        if (command?.Parameters == null)
            return;
        foreach (IDataParameter parameter in command.Parameters)
        {
            if (parameter is IDbDataParameter dbParameter && dbParameter.Direction is ParameterDirection.Output or
                    ParameterDirection.InputOutput or ParameterDirection.ReturnValue)
                _outputParameters[NormalizeName(dbParameter.ParameterName)] = dbParameter;
        }
        if (_supportsOutputParameters == false && _outputParameters.Count > 0)
            throw SqlCapabilityFailure.Create(_outputParametersFailureReason, "OutputParameters", _providerKey,
                "当前 Provider 不支持存储过程输出参数。");
    }

    /// <inheritdoc />
    public object GetValue(string name) => CreateSnapshot().GetValue(name);

    /// <inheritdoc />
    public T GetValue<T>(string name) => CreateSnapshot().GetValue<T>(name);

    /// <inheritdoc />
    public bool TryGetValue<T>(string name, out T value) => CreateSnapshot().TryGetValue(name, out value);

    /// <inheritdoc />
    public ISqlOutputParameterAccessor CreateSnapshot() => new SqlOutputParameterSnapshot(_outputParameters.Select(item =>
        new KeyValuePair<string, object>(item.Key, item.Value.Value == DBNull.Value ? null : item.Value.Value)));

    /// <summary>
    /// 规范化 Provider 参数名称。
    /// </summary>
    /// <param name="name">原始参数名称。</param>
    /// <returns>不含参数前缀的参数名称。</returns>
    private static string NormalizeName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return string.Empty;
        name = name.Trim();
        return name[0] is '@' or ':' or '?' ? name.Substring(1) : name;
    }
}
