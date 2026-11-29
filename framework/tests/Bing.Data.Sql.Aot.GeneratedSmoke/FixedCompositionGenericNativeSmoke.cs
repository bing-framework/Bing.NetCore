using Bing.Data.Sql;
using Bing.Data.Sql.Builders;

/// <summary>使用生产执行器验证固定组合查询的 Native AOT 泛型结果映射。</summary>
internal static class FixedCompositionGenericNativeSmoke
{
    internal static void Run(ISqlQueryFactory queries)
    {
        using var query = queries.Create();
        var executor = (ISqlQueryPlanExecutor)query;
        foreach (var minimum in new[] { 1, 2 })
        {
            var expectedIds = minimum == 1 ? new[] { 1, 2 } : new[] { 2 };
            Check(CteInts(executor, minimum).OrderBy(value => value).SequenceEqual(expectedIds), "CTE int");
            Check(UnionInts(executor, minimum).OrderBy(value => value).SequenceEqual(expectedIds), "Union int");
            CheckRows(CteRows(executor, minimum), minimum, "CTE Row");
            CheckRows(UnionRows(executor, minimum), minimum, "Union Row");
        }
        Console.WriteLine("FIXED_COMPOSITION_GENERIC_NATIVE_PASS");
    }

    private static List<int> CteInts(ISqlQueryPlanExecutor executor, int minimum) =>
        SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
            .Select("s.Id").From("selected", "s").Where("s.Id", minimum, Bing.Operator.GreaterEqual)
            .With("selected", SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                .Select("s.Id").From("GeneratedRows", "s").Where("s.Id", minimum, Bing.Operator.GreaterEqual))
            .ToList<int>();

    private static List<Row> CteRows(ISqlQueryPlanExecutor executor, int minimum) =>
        SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
            .Select("s.Id,s.Name,s.Version").From("selected", "s").Where("s.Id", minimum, Bing.Operator.GreaterEqual)
            .With("selected", SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                .Select("s.Id,s.Name,s.Version").From("GeneratedRows", "s").Where("s.Id", minimum, Bing.Operator.GreaterEqual))
            .ToList<Row>();

    private static List<int> UnionInts(ISqlQueryPlanExecutor executor, int minimum) =>
        SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
            .Select("s.Id").From("GeneratedRows", "s").Where("s.Id", minimum, Bing.Operator.GreaterEqual)
            .Union(SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                .Select("s.Id").From("GeneratedRows", "s").Where("s.Id", minimum, Bing.Operator.GreaterEqual))
            .ToList<int>();

    private static List<Row> UnionRows(ISqlQueryPlanExecutor executor, int minimum) =>
        SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
            .Select("s.Id,s.Name,s.Version").From("GeneratedRows", "s").Where("s.Id", minimum, Bing.Operator.GreaterEqual)
            .Union(SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                .Select("s.Id,s.Name,s.Version").From("GeneratedRows", "s").Where("s.Id", minimum, Bing.Operator.GreaterEqual))
            .ToList<Row>();

    private static void CheckRows(List<Row> rows, int minimum, string description)
    {
        var ordered = rows.OrderBy(row => row.Id).ToArray();
        var validSecond = ordered.Length > 0 && ordered[^1].Id == 2 &&
            ordered[^1].Name == "second" && ordered[^1].Version == 1;
        var validFirst = minimum != 1 || ordered.Length == 2 && ordered[0].Id == 1 &&
            ordered[0].Name == "updated" && ordered[0].Version == 2;
        Check(ordered.Length == (minimum == 1 ? 2 : 1) && validFirst && validSecond, description);
    }

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException("固定组合泛型 Native 冒烟失败：" + description);
    }
}
