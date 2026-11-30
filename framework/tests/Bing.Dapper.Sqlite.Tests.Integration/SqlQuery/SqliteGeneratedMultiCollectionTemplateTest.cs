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

public sealed class SqliteGeneratedMultiCollectionTemplateTest
{
    private static readonly Type[] Types = { typeof(Row) };
    private static readonly string[] Names = { "r" };
    private static readonly SqlGeneratedColumn Id = new(0, nameof(Row.Id), null, typeof(int));
    private static readonly SqlGeneratedColumn Group = new(0, nameof(Row.GroupId), null, typeof(int?));
    private static readonly SqlGeneratedColumn Other = new(0, nameof(Row.OtherGroup), null, typeof(int?));
    private static readonly SqlGeneratedColumn Name = new(0, nameof(Row.Name), null, typeof(string));
    private static SqlGeneratedQueryTemplate CreateTemplate(bool or, bool negateFirst = false)
    {
        var groups = SqlGeneratedPredicate.CompareParameter(Group, Operator.In, 0);
        if (negateFirst) groups = SqlGeneratedPredicate.Not(groups);
        var others = SqlGeneratedPredicate.CompareParameter(Other, Operator.In, 1);
        var name = SqlGeneratedPredicate.CompareParameter(Name, Operator.Equal, 2);
        var predicate = SqlGeneratedPredicate.And(or ? SqlGeneratedPredicate.Or(groups, others) :
            SqlGeneratedPredicate.And(groups, others), name);
        return new SqlGeneratedQueryTemplate(new[]
        {
            new SqlGeneratedQueryTemplate.Operation((query, args, values) =>
            {
                if ((bool)args[0]) SqlGeneratedQueryBridge.WherePredicate(query, Types, Names, Names, predicate, values);
            }, args =>
            {
                var tuple = ((IEnumerable<int?> groups, IEnumerable<int?> others, string name))args[1];
                return new object[] { tuple.groups, tuple.others, tuple.name };
            }, _ => Operator.In, 1, 0, new[] { Operator.In, Operator.In, Operator.Equal }, true, 2),
            new SqlGeneratedQueryTemplate.Operation((query, args) =>
                SqlGeneratedQueryBridge.Project(query, "Select", Types, Names, Names, new[] { Id }))
        }, true);
    }

    private static SqlGeneratedQueryTemplate CreateNegatedGroupTemplate(bool or)
    {
        var groups = SqlGeneratedPredicate.CompareParameter(Group, Operator.In, 0);
        var others = SqlGeneratedPredicate.CompareParameter(Other, Operator.In, 1);
        var predicate = SqlGeneratedPredicate.Not(or ? SqlGeneratedPredicate.Or(groups, others) :
            SqlGeneratedPredicate.And(groups, others));
        return new SqlGeneratedQueryTemplate(new[]
        {
            new SqlGeneratedQueryTemplate.Operation((query, args, values) =>
            {
                if ((bool)args[0]) SqlGeneratedQueryBridge.WherePredicate(query, Types, Names, Names, predicate, values);
            }, args =>
            {
                var tuple = ((IEnumerable<int?> groups, IEnumerable<int?> others))args[1];
                return new object[] { tuple.groups, tuple.others };
            }, _ => Operator.In, 1, 0, new[] { Operator.In, Operator.In }, true, 2),
            new SqlGeneratedQueryTemplate.Operation((query, args) =>
                SqlGeneratedQueryBridge.Project(query, "Select", Types, Names, Names, new[] { Id }))
        }, true);
    }

    [Fact]
    public void MultiCollectionWhereIf_ExecutesCurrentRowsAcrossAndOrShapes()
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
            setup.CommandText = "CREATE TABLE MultiItems (Id INTEGER, GroupId INTEGER, OtherGroup INTEGER, Name TEXT); " +
                "INSERT INTO MultiItems VALUES (1, 1, 2, 'alice'), (2, 2, 1, 'bob'), (3, NULL, 1, NULL), (4, 3, 1, 'alice');";
            setup.ExecuteNonQuery();
        }
        var and = CreateTemplate(false);
        var or = CreateTemplate(true);
        (string Sql, int[] Ids) Run(SqlGeneratedQueryTemplate template, bool enabled,
            IEnumerable<int?> groups, IEnumerable<int?> others, string name)
        {
            using var executor = new SqliteSqlQuery(host, new SqlOptions<SqliteSqlQuery> { DatabaseType = DatabaseType.Sqlite });
            SqlQueryRuntimeBinding.BindExternalConnection(executor, connection, SqlConnectionSource.External);
            var query = executor.From<Row>("r");
            SqlGeneratedQueryTemplate.Apply(query, template, 0, new object[] { enabled, (groups, others, name) });
            SqlGeneratedQueryTemplate.Apply(query, template, 1, Array.Empty<object>());
            var sql = query.ToSql();
            var rows = SqlGeneratedExecution.ToList(query, row =>
            {
                if (!row.TryGetOrdinal(nameof(Row.Id), out var ordinal)) throw new InvalidOperationException("Id not projected");
                return new Row { Id = Convert.ToInt32(row.Reader.GetValue(ordinal)) };
            }, SqlGeneratedExecution.BindParameters, null);
            return (sql, rows.Select(row => row.Id).ToArray());
        }
        var cold = Run(and, true, new int?[] { 1 }, new int?[] { 2, 1 }, "alice");
        var hot = Run(and, true, new int?[] { 2 }, new int?[] { 1, 3 }, "bob");
        var swapped = Run(and, true, new int?[] { 1, 3 }, new int?[] { 1 }, "alice");
        var empty = Run(and, true, Array.Empty<int?>(), new int?[] { 1 }, "alice");
        var duplicates = Run(and, true, new int?[] { 2, 2, null }, new int?[] { 1, 1 }, "bob");
        var nullName = Run(and, true, new int?[] { 2, null }, new int?[] { 1 }, null);
        var disabled = Run(and, false, null, null, null);
        var disjunction = Run(or, true, new int?[] { 3 }, new int?[] { 2 }, "alice");
        const string prefix = "Select `r`.`Id` \r\nFrom `MultiItems` As `r`";
        Assert.Equal(prefix + " \r\nWhere `r`.`GroupId` In (@_p_0) And `r`.`OtherGroup` In (@_p_1,@_p_2) And `r`.`Name`=@_p_3", cold.Sql);
        Assert.Same(cold.Sql, hot.Sql);
        Assert.Equal(prefix + " \r\nWhere `r`.`GroupId` In (@_p_0,@_p_1) And `r`.`OtherGroup` In (@_p_2) And `r`.`Name`=@_p_3", swapped.Sql);
        Assert.Equal(prefix + " \r\nWhere 1 = 0 And `r`.`OtherGroup` In (@_p_0) And `r`.`Name`=@_p_1", empty.Sql);
        Assert.Equal(prefix + " \r\nWhere `r`.`GroupId` In (@_p_0,@_p_1,@_p_2) And `r`.`OtherGroup` In (@_p_3,@_p_4) And `r`.`Name`=@_p_5", duplicates.Sql);
        Assert.Equal(prefix + " \r\nWhere `r`.`GroupId` In (@_p_0,@_p_1) And `r`.`OtherGroup` In (@_p_2) And `r`.`Name` Is Null", nullName.Sql);
        Assert.Equal(prefix, disabled.Sql);
        Assert.Equal(prefix + " \r\nWhere (`r`.`GroupId` In (@_p_0) Or `r`.`OtherGroup` In (@_p_1)) And `r`.`Name`=@_p_2", disjunction.Sql);
        Assert.Equal(new[] { 1 }, cold.Ids);
        Assert.Equal(new[] { 2 }, hot.Ids);
        Assert.Equal(new[] { 4 }, swapped.Ids);
        Assert.Empty(empty.Ids);
        Assert.Equal(new[] { 2 }, duplicates.Ids);
        Assert.Empty(nullName.Ids);
        Assert.Equal(new[] { 1, 2, 3, 4 }, disabled.Ids);
        Assert.Equal(new[] { 1, 4 }, disjunction.Ids);
    }

    [Fact]
    public void NegatedCollection_ExecutesCurrentRowsThroughSqliteQuery()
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
            setup.CommandText = "CREATE TABLE MultiItems (Id INTEGER, GroupId INTEGER, OtherGroup INTEGER, Name TEXT); " +
                "INSERT INTO MultiItems VALUES (1,1,2,'alice'), (2,2,1,'bob'), (3,NULL,1,NULL), (4,3,1,'alice');";
            setup.ExecuteNonQuery();
        }
        var template = CreateTemplate(false, negateFirst: true);
        (string Sql, int[] Ids) Run(bool enabled, IEnumerable<int?> groups, IEnumerable<int?> others, string name)
        {
            using var executor = new SqliteSqlQuery(host, new SqlOptions<SqliteSqlQuery> { DatabaseType = DatabaseType.Sqlite });
            SqlQueryRuntimeBinding.BindExternalConnection(executor, connection, SqlConnectionSource.External);
            var query = executor.From<Row>("r");
            SqlGeneratedQueryTemplate.Apply(query, template, 0, new object[] { enabled, (groups, others, name) });
            SqlGeneratedQueryTemplate.Apply(query, template, 1, Array.Empty<object>());
            var sql = query.ToSql();
            var rows = SqlGeneratedExecution.ToList(query, row =>
            {
                if (!row.TryGetOrdinal(nameof(Row.Id), out var ordinal)) throw new InvalidOperationException("Id not projected");
                return new Row { Id = Convert.ToInt32(row.Reader.GetValue(ordinal)) };
            }, SqlGeneratedExecution.BindParameters, null);
            return (sql, rows.Select(row => row.Id).ToArray());
        }
        var cold = Run(true, new int?[] { 1 }, new int?[] { 1, 2 }, "alice");
        var warm = Run(true, new int?[] { 3 }, new int?[] { 1, 2 }, "alice");
        var empty = Run(true, Array.Empty<int?>(), new int?[] { 1 }, "alice");
        var nullCollection = Run(true, null, new int?[] { 1 }, "alice");
        var containsNull = Run(true, new int?[] { 1, null }, new int?[] { 1, 2 }, "alice");
        var disabled = Run(false, null, null, null);
        const string prefix = "Select `r`.`Id` \r\nFrom `MultiItems` As `r`";
        Assert.Equal(prefix + " \r\nWhere Not (`r`.`GroupId` In (@_p_0)) And `r`.`OtherGroup` In (@_p_1,@_p_2) And `r`.`Name`=@_p_3", cold.Sql);
        Assert.Same(cold.Sql, warm.Sql);
        Assert.Equal(prefix + " \r\nWhere Not (1 = 0) And `r`.`OtherGroup` In (@_p_0) And `r`.`Name`=@_p_1", empty.Sql);
        Assert.Equal(empty.Sql, nullCollection.Sql);
        Assert.NotSame(empty.Sql, nullCollection.Sql);
        Assert.Equal(prefix + " \r\nWhere Not (`r`.`GroupId` In (@_p_0,@_p_1)) And `r`.`OtherGroup` In (@_p_2,@_p_3) And `r`.`Name`=@_p_4", containsNull.Sql);
        Assert.Equal(prefix, disabled.Sql);
        Assert.Equal(new[] { 4 }, cold.Ids);
        Assert.Equal(new[] { 1 }, warm.Ids);
        Assert.Equal(new[] { 4 }, empty.Ids);
        Assert.Equal(new[] { 4 }, nullCollection.Ids);
        Assert.Empty(containsNull.Ids);
        Assert.Equal(new[] { 1, 2, 3, 4 }, disabled.Ids);
    }

    [Fact]
    public void NegatedGroup_ExecutesAndOrWithCurrentValuesThroughSqliteQuery()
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
            setup.CommandText = "CREATE TABLE MultiItems (Id INTEGER, GroupId INTEGER, OtherGroup INTEGER, Name TEXT); " +
                "INSERT INTO MultiItems VALUES (1,1,2,'alice'), (2,2,1,'bob'), (3,NULL,1,NULL), (4,3,1,'alice');";
            setup.ExecuteNonQuery();
        }
        var and = CreateNegatedGroupTemplate(false);
        var or = CreateNegatedGroupTemplate(true);
        (string Sql, int[] Ids) Run(SqlGeneratedQueryTemplate template, bool enabled,
            IEnumerable<int?> groups, IEnumerable<int?> others)
        {
            using var executor = new SqliteSqlQuery(host, new SqlOptions<SqliteSqlQuery> { DatabaseType = DatabaseType.Sqlite });
            SqlQueryRuntimeBinding.BindExternalConnection(executor, connection, SqlConnectionSource.External);
            var query = executor.From<Row>("r");
            SqlGeneratedQueryTemplate.Apply(query, template, 0, new object[] { enabled, (groups, others) });
            SqlGeneratedQueryTemplate.Apply(query, template, 1, Array.Empty<object>());
            var sql = query.ToSql();
            Assert.Equal(sql, query.ToSql());
            var rows = SqlGeneratedExecution.ToList(query, row =>
            {
                if (!row.TryGetOrdinal(nameof(Row.Id), out var ordinal)) throw new InvalidOperationException("Id not projected");
                return new Row { Id = Convert.ToInt32(row.Reader.GetValue(ordinal)) };
            }, SqlGeneratedExecution.BindParameters, null);
            return (sql, rows.Select(row => row.Id).ToArray());
        }
        var first = Run(and, true, new int?[] { 1 }, new int?[] { 2 });
        var warm = Run(and, true, new int?[] { 2 }, new int?[] { 1 });
        var disjunction = Run(or, true, new int?[] { 1 }, new int?[] { 2 });
        var empty = Run(and, true, Array.Empty<int?>(), new int?[] { 1 });
        var nullItem = Run(or, true, new int?[] { 1, null }, new int?[] { 2 });
        var disabled = Run(and, false, null, null);
        const string prefix = "Select `r`.`Id` \r\nFrom `MultiItems` As `r`";
        Assert.Equal(prefix + " \r\nWhere Not (`r`.`GroupId` In (@_p_0) And `r`.`OtherGroup` In (@_p_1))", first.Sql);
        Assert.Same(first.Sql, warm.Sql);
        Assert.Equal(prefix + " \r\nWhere Not ((`r`.`GroupId` In (@_p_0) Or `r`.`OtherGroup` In (@_p_1)))", disjunction.Sql);
        Assert.Equal(prefix + " \r\nWhere Not (1 = 0 And `r`.`OtherGroup` In (@_p_0))", empty.Sql);
        Assert.Equal(prefix + " \r\nWhere Not ((`r`.`GroupId` In (@_p_0,@_p_1) Or `r`.`OtherGroup` In (@_p_2)))", nullItem.Sql);
        Assert.Equal(prefix, disabled.Sql);
        Assert.Equal(new[] { 2, 3, 4 }, first.Ids);
        Assert.Equal(new[] { 1, 4 }, warm.Ids);
        Assert.Equal(new[] { 2, 4 }, disjunction.Ids);
        Assert.Equal(new[] { 1, 2, 3, 4 }, empty.Ids);
        Assert.Empty(nullItem.Ids);
        Assert.Equal(new[] { 1, 2, 3, 4 }, disabled.Ids);
    }

    [Table("MultiItems")]
    public sealed class Row { public int Id { get; set; } public int? GroupId { get; set; } public int? OtherGroup { get; set; } public string Name { get; set; } }
}
