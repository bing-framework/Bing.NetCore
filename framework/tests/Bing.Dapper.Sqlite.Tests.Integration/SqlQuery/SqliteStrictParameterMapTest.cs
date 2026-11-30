using Bing.Data;
using Bing.Data.Enums;
using Bing.Data.Sql;
using Bing.Data.Sql.Configs;
using Bing.Data.Sql.Metadata;
using Bing.Dapper.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Bing.Dapper.Sqlite.Tests.Integration.SqlQuery;

/// <summary>验证严格模式的对象映射经过文本计划后仍能执行真实 SQLite 命令。</summary>
public sealed class SqliteStrictParameterMapTest
{
    [Fact]
    public void TextPlan_WithRegisteredMap_ShouldUseCurrentValuesInSqlite()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSqlCore();
        services.ConfigureSqlMetadata(options => options.ExecutionMode = SqlExecutionMode.GeneratedOnly);
        services.AddSqlGeneratedModels(new[]
        {
            new EntityModelMetadata(typeof(Filter), "filters", null, new[]
            {
                EntityPropertyMetadata.CreateGenerated(nameof(Filter.Id), typeof(int), true, true,
                    generatedGetter: source => ((Filter)source).ReadId()),
                EntityPropertyMetadata.CreateGenerated(nameof(Filter.Name), typeof(string), true, true,
                    generatedGetter: source => ((Filter)source).ReadName())
            })
        });
        services.AddSqliteProvider();
        using var host = services.BuildServiceProvider();
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "CREATE TABLE records (Id INTEGER, Name TEXT); " +
                                  "INSERT INTO records VALUES (1, 'one'), (2, 'two');";
            command.ExecuteNonQuery();
        }
        using var query = new SqliteSqlQuery(host, new SqlOptions<SqliteSqlQuery>
            { DatabaseType = DatabaseType.Sqlite, Connection = connection });
        var filter = new Filter { Id = 1, Name = "one" };
        var map = new SqlParameterMap<Filter>().UseSource(filter)
            .Map("Id", row => row.Id).Map("Name", row => row.Name);
        const string sql = "SELECT Name FROM records WHERE Id=@Id AND Name=@Name";

        Assert.Equal("one", query.Sql(sql, map).Single<string>());
        Assert.Equal(3, filter.IdReads);
        Assert.Equal(3, filter.NameReads);
        filter.Id = 2;
        filter.Name = "two";
        Assert.Equal("two", query.Sql(sql, map).Single<string>());
        Assert.Equal(6, filter.IdReads);
        Assert.Equal(6, filter.NameReads);
    }

    private sealed class Filter
    {
        public int Id { get; set; }
        public string Name { get; set; }
        public int IdReads { get; private set; }
        public int NameReads { get; private set; }
        public int ReadId() { IdReads++; return Id; }
        public string ReadName() { NameReads++; return Name; }
    }
}
