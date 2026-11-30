using Bing.Data.Sql;
using Bing.Data.Sql.Builders;
using Bing.Data.Sql.Builders.Params;
using Microsoft.Data.Sqlite;

/// <summary>验证固定双分支集合查询在 Native AOT 下的参数绑定和结构复用。</summary>
internal static class FixedUnionNativeSmoke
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
        foreach (var all in new[] { false, true })
        {
            string sharedSql = null, separateSql = null;
            foreach (var (left, right) in new[] { (2, 2), (4, 4), (2, 3), (4, 1) })
            {
                var rows = all ? UnionAll(executor, left, right) : Union(executor, left, right);
                var plan = executor.Plan;
                var shared = left == right;
                var otherNewline = Environment.NewLine == "\n" ? "\r\n" : "\n";
                foreach (var newline in new[] { Environment.NewLine, otherNewline })
                {
                    var actualSql = newline == Environment.NewLine
                        ? plan.CommandText
                        : plan.CommandText.Replace(Environment.NewLine, newline);
                    var expectedSql = $"Select `s`.`Id` {newline}From `items` As `s` {newline}Where `s`.`Id`>=@_p_0 {newline}" +
                        (all ? "Union All" : "Union") + $" {newline}Select `s`.`Id` {newline}From `items` As `s` {newline}Where `s`.`Id`>=" +
                        (shared ? "@_p_0" : "@_p_1");
                    if (actualSql != expectedSql)
                        throw new InvalidOperationException("固定 Union Native 冒烟失败：完整 SQL; expected=" +
                            expectedSql.Replace("\r", "\\r").Replace("\n", "\\n") +
                            "; actual=" + actualSql.Replace("\r", "\\r").Replace("\n", "\\n"));
                }
                var parameters = ((IEnumerable<SqlParam>)plan.Parameters).ToArray();
                Check(parameters.Length == (shared ? 1 : 2) && Equals(parameters[0].Value, left) &&
                    (shared || Equals(parameters[1].Value, right)), "当前参数");
                var leftRows = Enumerable.Range(left, 5 - left).Select(value => (long)value);
                var rightRows = Enumerable.Range(right, 5 - right).Select(value => (long)value);
                var expected = all ? leftRows.Concat(rightRows) : leftRows.Union(rightRows);
                Check(rows.OrderBy(value => value).SequenceEqual(expected.OrderBy(value => value)), "SQLite 查询结果");
                ref var cached = ref (shared ? ref sharedSql : ref separateSql);
                if (cached == null) cached = plan.CommandText;
                else Check(ReferenceEquals(cached, plan.CommandText), "结构复用");
            }
            Check(!ReferenceEquals(sharedSql, separateSql), "不同参数布局");
        }
        Console.WriteLine("FIXED_UNION_TEMPLATE_NATIVE_PASS");
        RunOrdered(executor);
    }

    private static List<long> Union(ISqlQueryPlanExecutor executor, int left, int right) =>
        SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
            .Select("s.Id").From("items", "s").Where("s.Id", left, Bing.Operator.GreaterEqual)
            .Union(SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                .Select("s.Id").From("items", "s").Where("s.Id", right, Bing.Operator.GreaterEqual))
            .ToList<long>();

    private static List<long> UnionAll(ISqlQueryPlanExecutor executor, int left, int right) =>
        SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
            .Select("s.Id").From("items", "s").Where("s.Id", left, Bing.Operator.GreaterEqual)
            .UnionAll(SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                .Select("s.Id").From("items", "s").Where("s.Id", right, Bing.Operator.GreaterEqual))
            .ToList<long>();

    /// <summary>验证排序联合的生成终结路径及共享和独立参数布局。</summary>
    private static void RunOrdered(FixedCtePlanExecutor executor)
    {
        foreach (var all in new[] { false, true })
        {
            string sharedSql = null, separateSql = null;
            foreach (var (left, right) in new[] { (2, 2), (4, 4), (2, 3), (4, 1) })
            {
                var rows = all ? OrderedUnionAll(executor, left, right) : OrderedUnion(executor, left, right);
                var plan = executor.Plan;
                var shared = left == right;
                var nl = Environment.NewLine;
                var expectedSql = "Select `s`.`Id` " + nl + "From `items` As `s` " + nl +
                    "Where `s`.`Id`>=@_p_0 " + nl + (all ? "Union All" : "Union") + " " + nl +
                    "Select `s`.`Id` " + nl + "From `items` As `s` " + nl +
                    "Where `s`.`Id`>=" + (shared ? "@_p_0" : "@_p_1") + " " + nl + "Order By `Id` Desc";
                Check(plan.CommandText == expectedSql, "排序联合完整 SQL");
                var parameters = ((IEnumerable<SqlParam>)plan.Parameters).ToArray();
                Check(parameters.Length == (shared ? 1 : 2) && parameters[0].Name == "@_p_0" &&
                    parameters[0].Value is int first && first == left &&
                    (shared || parameters[1].Name == "@_p_1" && parameters[1].Value is int second && second == right),
                    "排序联合当前参数名称、类型和顺序");
                var leftRows = Enumerable.Range(left, 5 - left).Select(value => (long)value);
                var rightRows = Enumerable.Range(right, 5 - right).Select(value => (long)value);
                var expected = (all ? leftRows.Concat(rightRows) : leftRows.Union(rightRows)).OrderByDescending(value => value);
                Check(rows.SequenceEqual(expected), "排序联合 SQLite 原始行顺序");
                ref var cached = ref (shared ? ref sharedSql : ref separateSql);
                if (cached == null) cached = plan.CommandText;
                else Check(ReferenceEquals(cached, plan.CommandText), "排序联合结构复用");
                Console.WriteLine($"PASS ORDERED_UNION {(all ? "UnionAll" : "Union")} {left} {right}");
            }
            Check(!ReferenceEquals(sharedSql, separateSql), "排序联合不同参数布局隔离");
        }
        Console.WriteLine("ORDERED_UNION_TEMPLATE_NATIVE_PASS");
    }

    private static List<long> OrderedUnion(ISqlQueryPlanExecutor executor, int left, int right) =>
        SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
            .Select("s.Id").From("items", "s").Where("s.Id", left, Bing.Operator.GreaterEqual)
            .Union(SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                .Select("s.Id").From("items", "s").Where("s.Id", right, Bing.Operator.GreaterEqual))
            .OrderBy("Id Desc").ToList<long>();

    private static List<long> OrderedUnionAll(ISqlQueryPlanExecutor executor, int left, int right) =>
        SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
            .Select("s.Id").From("items", "s").Where("s.Id", left, Bing.Operator.GreaterEqual)
            .UnionAll(SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                .Select("s.Id").From("items", "s").Where("s.Id", right, Bing.Operator.GreaterEqual))
            .OrderBy("Id Desc").ToList<long>();

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException("固定 Union Native 冒烟失败：" + description);
    }
}
