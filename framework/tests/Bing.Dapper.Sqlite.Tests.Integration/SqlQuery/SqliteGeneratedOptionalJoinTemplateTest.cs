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

/// <summary>单连接模板通过真实 SQLite 执行器绑定并读取当前请求。</summary>
public sealed class SqliteGeneratedOptionalJoinTemplateTest
{
    private static readonly Type[] Types = { typeof(Owner) };
    private static readonly string[] Names = { "o" };
    private static readonly SqlGeneratedColumn Id = new(0, nameof(Owner.Id), null, typeof(int));
    private static readonly SqlGeneratedQueryTemplate Template = new(new[]
    {
        new SqlGeneratedQueryTemplate.Operation(static (query, args) =>
            SqlGeneratedQueryBridge.Compare(query, false, Types, Names, null, Id, null, Operator.Equal, args[0]),
            static args => args[0], static _ => Operator.Equal, valueArgument: 0)
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EnabledAndDisabledJoin_ExecuteWithCurrentValues(bool leftJoin)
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
            setup.CommandText = "CREATE TABLE JoinOwners (Id INTEGER); CREATE TABLE JoinItems (OwnerId INTEGER); " +
                "INSERT INTO JoinOwners VALUES (2), (3); INSERT INTO JoinItems VALUES (3);";
            setup.ExecuteNonQuery();
        }

        (string Sql, int[] Ids) Run(bool enabled, int value)
        {
            using var executor = new SqliteSqlQuery(host, new SqlOptions<SqliteSqlQuery> { DatabaseType = DatabaseType.Sqlite });
            SqlQueryRuntimeBinding.BindExternalConnection(executor, connection, SqlConnectionSource.External);
            var query = executor.From<Owner>("o");
            if (enabled)
                SqlGeneratedQueryBridge.Join(query, leftJoin, typeof(Owner), typeof(Item), "o", "i", "Id", "OwnerId", "i", null);
            SqlGeneratedQueryTemplate.Apply(query, Template, 0, new object[] { value });
            var sql = query.ToSql();
            var rows = SqlGeneratedExecution.ToList(query, row =>
            {
                if (!row.TryGetOrdinal(nameof(Owner.Id), out var ordinal)) throw new InvalidOperationException("Id not projected");
                return new Owner { Id = Convert.ToInt32(row.Reader.GetValue(ordinal)) };
            }, SqlGeneratedExecution.BindParameters, null);
            return (sql, rows.Select(row => row.Id).ToArray());
        }

        var cold = Run(true, 3);
        var hot = Run(true, 2);
        var off = Run(false, 2);
        var keyword = leftJoin ? "Left Join" : "Join";
        Assert.Equal($"Select `o`.`Id` \r\nFrom `JoinOwners` As `o` \r\n{keyword} `JoinItems` As `i` On `o`.`Id`=`i`.`OwnerId` \r\nWhere `o`.`Id`=@_p_0", cold.Sql);
        Assert.Equal("Select `o`.`Id` \r\nFrom `JoinOwners` As `o` \r\nWhere `o`.`Id`=@_p_0", off.Sql);
        Assert.Same(cold.Sql, hot.Sql);
        Assert.Equal(new[] { 3 }, cold.Ids);
        Assert.Equal(leftJoin ? new[] { 2 } : Array.Empty<int>(), hot.Ids);
        Assert.Equal(new[] { 2 }, off.Ids);
    }

    [Table("JoinOwners")]
    public sealed class Owner { public int Id { get; set; } }

    [Table("JoinItems")]
    public sealed class Item { public int OwnerId { get; set; } }
}
