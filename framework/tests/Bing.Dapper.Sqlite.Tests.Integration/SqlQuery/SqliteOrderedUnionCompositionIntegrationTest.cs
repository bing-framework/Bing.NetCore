using Bing.Data.Sql.Builders;
using Bing.Data.Sql.Configs;
using Bing.Dapper;

namespace Bing.Dapper.Tests.SqlQuery;

/// <summary>固定联合排序模板经过实际 SQLite 执行器绑定当前参数。</summary>
public sealed class SqliteOrderedUnionCompositionIntegrationTest
{
    /// <summary>共享与独立布局交替使用时，排序、去重和重复行语义均保持正确。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OrderedUnion_TemplateExecutesCurrentValues(bool all)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSqlCore();
        using var host = services.BuildServiceProvider();
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "CREATE TABLE items (Id INTEGER); INSERT INTO items VALUES (1), (2), (3), (4);";
            command.ExecuteNonQuery();
        }
        using var root = new SqliteSqlQuery(host, new SqlOptions<SqliteSqlQuery>
            { DatabaseType = DatabaseType.Sqlite, Connection = connection });
        var executor = (ISqlQueryPlanExecutor)root;
        var template = new SqlGeneratedCompositionTemplate();
        foreach (var (left, right) in new[] { (2, 2), (4, 4), (2, 3), (4, 1) })
        {
            var query = SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                .Select("s.Id").From("items", "s").Where("s.Id", left, Operator.GreaterEqual);
            var branch = SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                .Select("s.Id").From("items", "s").Where("s.Id", right, Operator.GreaterEqual);
            if (all) query.UnionAll(branch);
            else query.Union(branch);
            query.OrderBy("Id Desc");
            var innerName = left == right ? "@_p_0" : "@_p_1";
            var nl = Environment.NewLine;
            var expectedSql = "Select `s`.`Id` " + nl + "From `items` As `s` " + nl +
                "Where `s`.`Id`>=@_p_0 " + nl + (all ? "Union All" : "Union") + " " + nl +
                "Select `s`.`Id` " + nl + "From `items` As `s` " + nl +
                "Where `s`.`Id`>=" + innerName + " " + nl + "Order By `Id` Desc";
            Assert.Equal(expectedSql, query.ToSql());
            var rows = SqlGeneratedCompositionTemplate.ToList<long>(query, template, typeof(SqliteBuilder));
            var leftRows = Enumerable.Range(left, 5 - left).Select(value => (long)value);
            var rightRows = Enumerable.Range(right, 5 - right).Select(value => (long)value);
            var expected = all ? leftRows.Concat(rightRows) : leftRows.Union(rightRows);
            Assert.Equal(expected.OrderByDescending(value => value), rows);
            Assert.Equal(expectedSql, query.ToSql());
        }
    }
}
