using System.Collections.Concurrent;
using System.ComponentModel;
using Bing.Data.Sql.Builders;
using Bing.Data.Sql.Builders.Core;
using Bing.Data.Sql.Builders.Params;

namespace Bing.Data.Sql;

/// <summary>仅供生成器使用的固定 CTE 结构缓存。</summary>
/// <remarks>每个调用点独立持有至多两种参数布局，缓存不包含请求参数值。</remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class SqlGeneratedCompositionTemplate
{
    private readonly ConcurrentDictionary<bool, SqlBuilderExecutionSnapshot> _shapes = new();

    /// <summary>执行已由生成器严格识别的 SQLite 查询，无法证明布局时走原查询路径。</summary>
    public static List<long> ToList(SqlFluentQuery source, SqlGeneratedCompositionTemplate template)
    {
        if (source == null) throw new ArgumentNullException(nameof(source));
        if (template == null) throw new ArgumentNullException(nameof(template));
        return source.ToList<long>();
    }

    /// <summary>使用调用点提供的默认 Builder 类型安全地执行固定组合查询。</summary>
    public static List<long> ToList(SqlFluentQuery source, SqlGeneratedCompositionTemplate template, Type builderType)
        => ToList<long>(source, template, builderType);

    /// <summary>使用原执行器按结果类型执行可复用的固定组合查询。</summary>
    public static List<TResult> ToList<TResult>(SqlFluentQuery source, SqlGeneratedCompositionTemplate template, Type builderType)
    {
        if (source == null) throw new ArgumentNullException(nameof(source));
        if (template == null) throw new ArgumentNullException(nameof(template));
        if (builderType == null) throw new ArgumentNullException(nameof(builderType));
        var core = source.GeneratedCore;
        if (!TryParameters(core.ReadBuilder, builderType, out var outer, out var inner, out var shared))
            return source.ToList<TResult>();

        if (template._shapes.TryGetValue(shared, out var shape) && Compatible(shape, outer, inner, shared))
        {
            var parameters = shared
                ? new[] { SqlParameterSnapshot.CloneSqlParameter(outer) }
                : new[] { SqlParameterSnapshot.CloneSqlParameter(outer), SqlParameterSnapshot.CloneSqlParameter(inner, "@_p_1") };
            var plan = core.GetGeneratedCompositionPlan(shape.WithParameters(parameters));
            return core.Executor.ToList<TResult>(plan, null);
        }

        var cold = core.GetPlan();
        var snapshot = cold.ExecutionSnapshot;
        if (snapshot != null && Compatible(snapshot, outer, inner, shared))
        {
            var slots = snapshot.Parameters.ToArray();
            foreach (var slot in slots) { slot.Value = null; slot.OriginalValue = null; }
            template._shapes.TryAdd(shared, snapshot.WithParameters(slots));
        }
        return core.Executor.ToList<TResult>(cold, null);
    }

    private static bool TryParameters(ISqlBuilder builder, Type builderType, out SqlParam outer, out SqlParam inner, out bool shared)
    {
        outer = inner = null;
        shared = false;
        if (builder?.GetType() != builderType || builder is not SqlBuilderBase root || root.RequiresRenderSnapshot ||
            root.HasFragmentParameterKeys) return false;
        BuilderItem item;
        if (root.CteItems.Count == 1 && root.UnionItems.Count == 0)
            item = root.CteItems[0];
        else if (root.CteItems.Count == 0 && root.UnionItems.Count == 1 &&
            (root.UnionItems[0].Name == "Union" || root.UnionItems[0].Name == "Union All"))
            item = root.UnionItems[0];
        else return false;
        if (item.Fragment != null || item.Builder?.GetType() != builderType ||
            item.Builder is not SqlBuilderBase child || child.RequiresRenderSnapshot ||
            child.HasFragmentParameterKeys || child.CteItems.Count != 0 || child.UnionItems.Count != 0 ||
            !Parameter(root, out outer) || !Parameter(child, out inner)) return false;
        if (!SqlQueryShapeTemplate.HasSameContract(outer, inner)) return false;
        shared = SqlQueryShapeTemplate.ValuesEqual(outer.Value, inner.Value) &&
            SqlQueryShapeTemplate.HasSameConversionState(outer, inner);
        return true;
    }

    private static bool Parameter(SqlBuilderBase builder, out SqlParam parameter)
    {
        parameter = null;
        if (builder is not ISqlCommonPartAccessor { ParameterManager: IAdvancedParameterManager manager }) return false;
        var values = manager.GetSqlParams();
        if (values.Count != 1 || !values.TryGetValue("@_p_0", out parameter) || parameter.Value is not int ||
            parameter.OriginalValue != null && parameter.OriginalValue is not int) return false;
        return true;
    }

    private static bool Compatible(SqlBuilderExecutionSnapshot snapshot, SqlParam outer, SqlParam inner, bool shared)
    {
        var slots = snapshot.Parameters.ToArray();
        return slots.Length == (shared ? 1 : 2) && slots[0].Name == "@_p_0" &&
            SqlQueryShapeTemplate.HasSameContract(slots[0], outer) &&
            (shared || slots[1].Name == "@_p_1" && SqlQueryShapeTemplate.HasSameContract(slots[1], inner));
    }

}
