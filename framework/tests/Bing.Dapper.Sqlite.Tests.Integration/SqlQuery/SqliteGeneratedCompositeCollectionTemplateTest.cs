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

/// <summary>复合集合模板通过真实 Dapper/SQLite 执行器读取本次参数对应的行。</summary>
public sealed class SqliteGeneratedCompositeCollectionTemplateTest
{
    private static readonly Type[] Types = { typeof(Row) };
    private static readonly string[] Names = { "r" };
    private static readonly SqlGeneratedColumn Id = new(0, nameof(Row.Id), null, typeof(int));
    private static readonly SqlGeneratedColumn Group = new(0, nameof(Row.GroupId), null, typeof(int?));
    private static readonly SqlGeneratedColumn Name = new(0, nameof(Row.Name), null, typeof(string));
    private static readonly SqlGeneratedPredicate Predicate = SqlGeneratedPredicate.And(
        SqlGeneratedPredicate.CompareParameter(Group, Operator.In, 0),
        SqlGeneratedPredicate.CompareParameter(Name, Operator.Equal, 1));
    private static readonly SqlGeneratedQueryTemplate Template = new(new[]
    {
        new SqlGeneratedQueryTemplate.Operation(static (query, args, values) =>
        {
            if ((bool)args[0]) SqlGeneratedQueryBridge.WherePredicate(query, Types, Names, Names, Predicate, values);
        }, static args =>
        {
            var tuple = ((IEnumerable<int?> ids, string name))args[1];
            return new object[] { tuple.ids, tuple.name };
        }, static _ => Operator.In, 1, 0, new[] { Operator.In, Operator.Equal }, true),
        new SqlGeneratedQueryTemplate.Operation(static (query, args) =>
            SqlGeneratedQueryBridge.Project(query, "Select", Types, Names, Names, new[] { Id }))
    }, true);

    [Fact]
    public void CompositeCollectionWhereIf_ExecutesCurrentRowsAcrossShapes()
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
            setup.CommandText = "CREATE TABLE CompositeItems (Id INTEGER, GroupId INTEGER, Name TEXT); " +
                "INSERT INTO CompositeItems VALUES (1, 1, 'alice'), (2, 2, 'bob'), (3, 3, NULL), (4, NULL, 'alice');";
            setup.ExecuteNonQuery();
        }
        (string Sql, int[] Ids) Run(bool enabled, IEnumerable<int?> ids, string name)
        {
            using var executor = new SqliteSqlQuery(host, new SqlOptions<SqliteSqlQuery> { DatabaseType = DatabaseType.Sqlite });
            SqlQueryRuntimeBinding.BindExternalConnection(executor, connection, SqlConnectionSource.External);
            var query = executor.From<Row>("r");
            SqlGeneratedQueryTemplate.Apply(query, Template, 0, new object[] { enabled, (ids, name) });
            SqlGeneratedQueryTemplate.Apply(query, Template, 1, Array.Empty<object>());
            var sql = query.ToSql();
            var rows = SqlGeneratedExecution.ToList(query, row =>
            {
                if (!row.TryGetOrdinal(nameof(Row.Id), out var ordinal)) throw new InvalidOperationException("Id not projected");
                return new Row { Id = Convert.ToInt32(row.Reader.GetValue(ordinal)) };
            }, SqlGeneratedExecution.BindParameters, null);
            return (sql, rows.Select(row => row.Id).ToArray());
        }
        var cold = Run(true, new int?[] { 1, 2 }, "alice");
        var hot = Run(true, new int?[] { 2, 3 }, "bob");
        var nullValue = Run(true, new int?[] { 2, 3 }, null);
        var empty = Run(true, Array.Empty<int?>(), "alice");
        var duplicate = Run(true, new int?[] { 2, 2, null }, "bob");
        var disabled = Run(false, null, null);
        const string prefix = "Select `r`.`Id` \r\nFrom `CompositeItems` As `r`";
        Assert.Equal(prefix + " \r\nWhere `r`.`GroupId` In (@_p_0,@_p_1) And `r`.`Name`=@_p_2", cold.Sql);
        Assert.Same(cold.Sql, hot.Sql);
        Assert.Equal(prefix + " \r\nWhere `r`.`GroupId` In (@_p_0,@_p_1) And `r`.`Name` Is Null", nullValue.Sql);
        Assert.Equal(prefix + " \r\nWhere 1 = 0 And `r`.`Name`=@_p_0", empty.Sql);
        Assert.Equal(prefix + " \r\nWhere `r`.`GroupId` In (@_p_0,@_p_1,@_p_2) And `r`.`Name`=@_p_3", duplicate.Sql);
        Assert.Equal(prefix, disabled.Sql);
        Assert.Equal(new[] { 1 }, cold.Ids);
        Assert.Equal(new[] { 2 }, hot.Ids);
        Assert.Equal(new[] { 3 }, nullValue.Ids);
        Assert.Empty(empty.Ids);
        Assert.Equal(new[] { 2 }, duplicate.Ids);
        Assert.Equal(new[] { 1, 2, 3, 4 }, disabled.Ids);
    }

    [Table("CompositeItems")]
    public sealed class Row { public int Id { get; set; } public int? GroupId { get; set; } public string Name { get; set; } }
}
