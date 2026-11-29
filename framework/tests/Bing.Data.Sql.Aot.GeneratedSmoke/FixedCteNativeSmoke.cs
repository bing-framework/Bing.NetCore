using Bing.Data.Sql;
using Bing.Data.Sql.Builders;
using Bing.Data.Sql.Builders.Params;
using Microsoft.Data.Sqlite;

/// <summary>实现完成后补充的 Native AOT 固定 CTE 回归冒烟。</summary>
internal static class FixedCteNativeSmoke
{
    internal static void Run()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "CREATE TABLE items (Id INTEGER); INSERT INTO items VALUES (1), (2), (3), (4);";
            command.ExecuteNonQuery();
        }
        var executor = new FixedCtePlanExecutor(connection);
        string sharedSql = null, separateSql = null;
        foreach (var (inner, outer, expected) in new[]
        {
            (2, 2, new long[] { 2, 3, 4 }), (4, 4, new long[] { 4 }),
            (2, 3, new long[] { 3, 4 }), (4, 1, new long[] { 4 })
        })
        {
            var rows = Execute(executor, inner, outer);
            var plan = executor.Plan;
            var shared = inner == outer;
            var expectedSql = "With Recursive `selected` \r\nAs (Select `s`.`Id` \r\nFrom `items` As `s` \r\nWhere `s`.`Id`>=" +
                (shared ? "@_p_0" : "@_p_1") + ")\r\nSelect `s`.`Id` \r\nFrom `selected` As `s` \r\nWhere `s`.`Id`>=@_p_0";
            Check(plan.CommandText == expectedSql, "完整 SQL");
            var parameters = ((IEnumerable<SqlParam>)plan.Parameters).ToArray();
            Check(parameters.Length == (shared ? 1 : 2) && parameters[0].Name == "@_p_0" &&
                Equals(parameters[0].Value, outer) && (shared ||
                parameters[1].Name == "@_p_1" && Equals(parameters[1].Value, inner)), "当前参数");
            Check(rows.SequenceEqual(expected), "SQLite 查询结果");
            ref var cached = ref (shared ? ref sharedSql : ref separateSql);
            if (cached == null) cached = plan.CommandText;
            else Check(ReferenceEquals(cached, plan.CommandText), "生成拦截器热路径结构复用");
        }
        Check(!ReferenceEquals(sharedSql, separateSql), "不同参数布局");
        Console.WriteLine("FIXED_CTE_TEMPLATE_NATIVE_PASS");
    }

    private static List<long> Execute(ISqlQueryPlanExecutor executor, int inner, int outer) =>
        SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
            .Select("s.Id").From("selected", "s").Where("s.Id", outer, Bing.Operator.GreaterEqual)
            .With("selected", SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                .Select("s.Id").From("items", "s").Where("s.Id", inner, Bing.Operator.GreaterEqual))
            .ToList<long>();

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException("固定 CTE Native 冒烟失败：" + description);
    }
}
