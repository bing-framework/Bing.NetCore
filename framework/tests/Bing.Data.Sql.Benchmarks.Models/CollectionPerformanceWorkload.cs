using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations.Schema;
using System.Linq;
using System.Linq.Expressions;
using Bing.Data.Sql.Builders;

namespace Bing.Data.Sql.Benchmarks.Models;

/// <summary>集合查询基准使用的实体。</summary>
[Table("CollectionPerformanceRows")]
public sealed class CollectionPerformanceRow
{
    /// <summary>实体编号。</summary>
    public int Id { get; set; }
}

/// <summary>由源生成器处理的显式集合调用点。</summary>
public static class CollectionPerformanceWorkload
{
    /// <summary>创建查询、绑定集合并调用列表终结方法。</summary>
    public static List<CollectionPerformanceRow> Execute(ISqlQueryPlanExecutor executor, ISqlBuilder builder, int[] values) =>
        SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<CollectionPerformanceRow>("r")
            .WhereIf<CollectionPerformanceRow, int[]>(true, values, (row, ids) => ids.Contains(row.Id), "r")
            .Select<CollectionPerformanceRow>(row => row.Id, "r").ToList<CollectionPerformanceRow>();

    /// <summary>通过参数接收表达式，使用现有运行时解析路径。</summary>
    public static List<CollectionPerformanceRow> ExecuteRuntime(ISqlQueryPlanExecutor executor, ISqlBuilder builder,
        int[] values, Expression<Func<CollectionPerformanceRow, int[], bool>> predicate) =>
        SqlQueryRuntimeFactory.CreateLambdaQuery(executor, builder).From<CollectionPerformanceRow>("r")
            .WhereIf<CollectionPerformanceRow, int[]>(true, values, predicate, "r")
            .Select<CollectionPerformanceRow>(row => row.Id, "r").ToList<CollectionPerformanceRow>();
}
