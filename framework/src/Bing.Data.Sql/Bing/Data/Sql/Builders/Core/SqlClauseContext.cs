using Bing.Data;
using Bing.Data.Sql.Builders.Params;
using Bing.Data.Sql.Configs;
using Bing.Data.Sql.Metadata;

namespace Bing.Data.Sql.Builders.Core;

/// <summary>
/// Builder 子句共享的可替换参数状态引用。
/// </summary>
internal sealed class ParameterManagerState
{
    /// <summary>
    /// 获取或设置当前参数管理器。
    /// </summary>
    public IParameterManager Current { get; set; }
}

/// <summary>
/// SQL 子句运行上下文。
/// </summary>
/// <remarks>
/// 上下文描述子句绑定到某个 Builder 时使用的运行服务，不保存 Select、Join、Where、分页或其他查询状态。
/// </remarks>
public sealed record SqlClauseContext
{
    /// <summary>
    /// 获取当前 SQL Builder。
    /// </summary>
    public ISqlBuilder Builder { get; }

    /// <summary>
    /// 获取SQL 提供程序。
    /// </summary>
    public ISqlProvider Provider { get; }

    /// <summary>
    /// 获取SQL 方言。
    /// </summary>
    public IDialect Dialect => Provider.Dialect;

    /// <summary>
    /// 获取当前实体解析器。
    /// </summary>
    public IEntityResolver EntityResolver { get; }

    /// <summary>
    /// 获取当前实体别名注册器。
    /// </summary>
    public IEntityAliasRegister AliasRegister { get; }

    /// <summary>
    /// 获取当前参数管理器。
    /// </summary>
    public IParameterManager ParameterManager => _parameterManagerState.Current;

    /// <summary>
    /// 当前 Builder 共享的参数状态引用。
    /// </summary>
    private readonly ParameterManagerState _parameterManagerState;

    /// <summary>
    /// 获取Builder 生命周期内固定的执行上下文。
    /// </summary>
    public SqlBuilderExecutionContext ExecutionContext { get; }

    /// <summary>
    /// 获取SQL Builder 共享服务集合。
    /// </summary>
    public SqlBuilderServices Services { get; }

    /// <summary>
    /// 获取当前 Builder 固定的自动别名策略。
    /// </summary>
    internal bool AutoGenerateTableAlias { get; }

    /// <summary>
    /// 获取当前子句上下文对应的不可变别名策略。
    /// </summary>
    internal SqlAliasPolicy AliasPolicy => AutoGenerateTableAlias
        ? SqlAliasPolicy.Automatic
        : SqlAliasPolicy.ExplicitOnly;

    /// <summary>
    /// 初始化一个 <see cref="SqlClauseContext"/> 类型的实例。
    /// </summary>
    /// <param name="builder">当前 SQL Builder。</param>
    /// <param name="provider">SQL 提供程序。</param>
    /// <param name="entityResolver">当前实体解析器。</param>
    /// <param name="aliasRegister">当前实体别名注册器。</param>
    /// <param name="parameterManager">当前参数管理器。</param>
    /// <param name="executionContext">固定执行上下文。</param>
    /// <param name="services">SQL Builder 共享服务集合。</param>
    internal SqlClauseContext(ISqlBuilder builder, ISqlProvider provider, IEntityResolver entityResolver,
        IEntityAliasRegister aliasRegister, IParameterManager parameterManager,
        SqlBuilderExecutionContext executionContext, SqlBuilderServices services)
        : this(builder, provider, entityResolver, aliasRegister, new ParameterManagerState { Current = parameterManager },
            executionContext, services)
    {
    }

    /// <summary>
    /// 初始化一个 <see cref="SqlClauseContext"/> 类型的实例。
    /// </summary>
    /// <param name="builder">当前 SQL Builder。</param>
    /// <param name="provider">SQL 提供程序。</param>
    /// <param name="entityResolver">当前实体解析器。</param>
    /// <param name="aliasRegister">当前实体别名注册器。</param>
    /// <param name="parameterManagerState">共享参数状态引用。</param>
    /// <param name="executionContext">固定执行上下文。</param>
    /// <param name="services">SQL Builder 共享服务集合。</param>
    internal SqlClauseContext(ISqlBuilder builder, ISqlProvider provider, IEntityResolver entityResolver,
        IEntityAliasRegister aliasRegister, ParameterManagerState parameterManagerState,
        SqlBuilderExecutionContext executionContext, SqlBuilderServices services)
    {
        Builder = builder ?? throw new ArgumentNullException(nameof(builder));
        Provider = provider ?? throw new ArgumentNullException(nameof(provider));
        EntityResolver = entityResolver ?? throw new ArgumentNullException(nameof(entityResolver));
        AliasRegister = aliasRegister ?? throw new ArgumentNullException(nameof(aliasRegister));
        _parameterManagerState = parameterManagerState ?? throw new ArgumentNullException(nameof(parameterManagerState));
        if (_parameterManagerState.Current == null)
            throw new ArgumentNullException(nameof(parameterManagerState));
        ExecutionContext = executionContext ?? throw new ArgumentNullException(nameof(executionContext));
        Services = services ?? throw new ArgumentNullException(nameof(services));
        AutoGenerateTableAlias = builder is SqlBuilderBase sqlBuilder
            ? sqlBuilder.AutoGenerateTableAlias : services.Options?.AutoGenerateTableAlias ?? true;
    }

    /// <summary>
    /// 在修改查询 Clause 前验证统一 Builder 的操作状态。
    /// </summary>
    /// <param name="action">当前查询行为。</param>
    internal void UseOperation(SqlOperationAction action) =>
        (Builder as ISqlOperationStateManager)?.UseOperation(action);

    /// <summary>使依赖当前子句结构的生成模板失效。</summary>
    internal void MarkGeneratedTemplateChanged() => (Builder as SqlBuilderBase)?.MarkGeneratedTemplateChanged();

    /// <summary>
    /// 验证查询操作不会与当前 Builder 状态冲突，但不提交状态转换。
    /// </summary>
    /// <param name="action">当前查询行为。</param>
    internal void ValidateOperation(SqlOperationAction action) =>
        (Builder as ISqlOperationStateManager)?.ValidateOperation(action);

}
