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
            CheckSql(plan.CommandText, shared, Environment.NewLine);
            var otherNewline = Environment.NewLine == "\n" ? "\r\n" : "\n";
            CheckSql(plan.CommandText.Replace(Environment.NewLine, otherNewline), shared, otherNewline);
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

    private static void CheckSql(string actualSql, bool shared, string newline)
    {
        var expectedSql = $"With Recursive `selected` {newline}As (Select `s`.`Id` {newline}" +
            $"From `items` As `s` {newline}Where `s`.`Id`>=" +
            (shared ? "@_p_0" : "@_p_1") + $"){newline}Select `s`.`Id` {newline}" +
            $"From `selected` As `s` {newline}Where `s`.`Id`>=@_p_0";
        if (actualSql != expectedSql)
            throw new InvalidOperationException("固定 CTE Native 冒烟失败：完整 SQL; expected=" + Visible(expectedSql) + "; actual=" + Visible(actualSql));
    }

    private static string Visible(string sql) => sql.Replace("\r", "\\r").Replace("\n", "\\n");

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
