using System.ComponentModel.DataAnnotations.Schema;
using Bing.Data;
using Bing.Data.Enums;
using Bing.Data.Sql;
using Bing.Data.Sql.Builders.Core;
using Bing.Data.Sql.Configs;
using Bing.Dapper;
using Bing.Dapper.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Bing.Dapper.Sqlite.Tests.Integration.SqlQuery;

/// <summary>多值槽模板通过真实 SQLite 执行器复用结构并读取当前行。</summary>
public sealed class SqliteGeneratedMultiSlotTemplateTest
{
    private static readonly Type[] Types = { typeof(Row) };
    private static readonly string[] Names = { "r" };
    private static readonly SqlGeneratedColumn Id = new(0, nameof(Row.Id), null, typeof(int));
    private static readonly SqlGeneratedColumn Name = new(0, nameof(Row.Name), null, typeof(string));
    private static readonly SqlGeneratedColumn Alias = new(0, nameof(Row.Alias), null, typeof(string));
    private static readonly SqlGeneratedPredicate Predicate = SqlGeneratedPredicate.And(
        SqlGeneratedPredicate.CompareParameter(Id, Operator.GreaterEqual, 0),
        SqlGeneratedPredicate.Or(SqlGeneratedPredicate.CompareParameter(Name, Operator.Equal, 1),
            SqlGeneratedPredicate.CompareParameter(Alias, Operator.Equal, 2)));
    private static readonly SqlGeneratedQueryTemplate Template = new(new[]
    {
        new SqlGeneratedQueryTemplate.Operation(static (query, args, values) =>
        {
            if ((bool)args[0]) SqlGeneratedQueryBridge.WherePredicate(query, Types, Names, Names, Predicate, values);
        }, static args =>
        {
            var tuple = ((int minimum, string name, string alias))args[1];
            return new object[] { tuple.minimum, tuple.name, tuple.alias };
        }, static _ => Operator.GreaterEqual, 1, 0,
            new[] { Operator.GreaterEqual, Operator.Equal, Operator.Equal }),
        new SqlGeneratedQueryTemplate.Operation(static (query, args) =>
            SqlGeneratedQueryBridge.Project(query, "Select", Types, Names, Names, new[] { Id }))
    }, true);

    [Fact]
    public void MultiSlotWhereIf_ExecutesCurrentRowsAcrossHotNullAndDisabledShapes()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSqlCore();
        services.AddSqliteProvider();
        using var host = services.BuildServiceProvider();
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using (var setup = connection.CreateCommand())
        {
            setup.CommandText = "CREATE TABLE MultiRows (Id INTEGER, Name TEXT, Alias TEXT); " +
                "INSERT INTO MultiRows VALUES (1, 'alice', 'a'), (2, 'bob', 'b'), (3, NULL, 'a'), (4, 'carol', NULL);";
            setup.ExecuteNonQuery();
        }

        (string Sql, int[] Ids) Run(bool enabled, int minimum, string name, string alias)
        {
            using var executor = new SqliteSqlQuery(host, new SqlOptions<SqliteSqlQuery> { DatabaseType = DatabaseType.Sqlite });
            SqlQueryRuntimeBinding.BindExternalConnection(executor, connection, SqlConnectionSource.External);
            var query = executor.From<Row>("r");
            SqlGeneratedQueryTemplate.Apply(query, Template, 0, new object[] { enabled, (minimum, name, alias) });
            SqlGeneratedQueryTemplate.Apply(query, Template, 1, Array.Empty<object>());
            var sql = query.ToSql();
            var rows = SqlGeneratedExecution.ToList(query, row =>
            {
                if (!row.TryGetOrdinal(nameof(Row.Id), out var ordinal)) throw new InvalidOperationException("Id not projected");
                return new Row { Id = Convert.ToInt32(row.Reader.GetValue(ordinal)) };
            }, SqlGeneratedExecution.BindParameters, null);
            return (sql, rows.Select(row => row.Id).ToArray());
        }

        var cold = Run(true, 2, "bob", "a");
        var hot = Run(true, 1, "alice", "b");
        var withNull = Run(true, 1, null, "a");
        var disabled = Run(false, 99, "unused", "unused");
        Assert.Equal("Select `r`.`Id` \r\nFrom `MultiRows` As `r` \r\nWhere `r`.`Id`>=@_p_0 And (`r`.`Name`=@_p_1 Or `r`.`Alias`=@_p_2)", cold.Sql);
        Assert.Same(cold.Sql, hot.Sql);
        Assert.Equal("Select `r`.`Id` \r\nFrom `MultiRows` As `r` \r\nWhere `r`.`Id`>=@_p_0 And (`r`.`Name` Is Null Or `r`.`Alias`=@_p_2)", withNull.Sql);
        Assert.Equal("Select `r`.`Id` \r\nFrom `MultiRows` As `r`", disabled.Sql);
        Assert.Equal(new[] { 2, 3 }, cold.Ids);
        Assert.Equal(new[] { 1, 2 }, hot.Ids);
        Assert.Equal(new[] { 1, 3 }, withNull.Ids);
        Assert.Equal(new[] { 1, 2, 3, 4 }, disabled.Ids);
    }

    [Table("MultiRows")]
    public sealed class Row { public int Id { get; set; } public string Name { get; set; } public string Alias { get; set; } }
}
