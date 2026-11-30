using System.Data.Common;
using Bing.Data;
using Bing.Data.Sql;
using Bing.Data.Sql.Builders.Params;
using Microsoft.Data.Sqlite;

internal sealed class FixedCtePlanExecutor(SqliteConnection connection) : ISqlQueryPlanExecutor, ISqlGeneratedPlanExecutor
{
    internal SqlQueryPlan Plan { get; private set; }

    private List<TResult> Execute<TResult>(SqlQueryPlan plan)
    {
        Plan = plan;
        if (typeof(TResult) != typeof(long)) throw new NotSupportedException();
        using var command = connection.CreateCommand();
        command.CommandText = plan.CommandText;
        foreach (var parameter in (IEnumerable<SqlParam>)plan.Parameters)
            command.Parameters.AddWithValue(parameter.Name, parameter.Value);
        using var reader = command.ExecuteReader();
        var rows = new List<TResult>();
        while (reader.Read()) rows.Add((TResult)(object)reader.GetInt64(0));
        return rows;
    }

    public List<TResult> ToGeneratedList<TResult>(SqlQueryPlan plan, Func<DbDataReader, TResult> read, int? timeout)
    {
        Plan = plan;
        using var command = connection.CreateCommand();
        command.CommandText = plan.CommandText;
        (plan.GeneratedParameterBinder ?? throw new InvalidOperationException("Missing generated binder."))
            (command, (IEnumerable<SqlParam>)plan.Parameters);
        using var reader = command.ExecuteReader();
        var rows = new List<TResult>();
        while (reader.Read()) rows.Add(read(reader));
        return rows;
    }

    public Task<List<TResult>> ToGeneratedListAsync<TResult>(SqlQueryPlan plan, Func<DbDataReader, TResult> read,
        int? timeout, CancellationToken cancellationToken) => throw new NotSupportedException();

    public List<TResult> ToList<TResult>(SqlQueryPlan plan, int? timeout) => Execute<TResult>(plan);
    public List<TResult> ToList<TFirst, TSecond, TResult>(SqlQueryPlan plan, Func<TFirst, TSecond, TResult> map, int? timeout) => throw new NotSupportedException();
    public List<TResult> ToList<TFirst, TSecond, TThird, TResult>(SqlQueryPlan plan, Func<TFirst, TSecond, TThird, TResult> map, int? timeout) => throw new NotSupportedException();
    public List<TResult> ToList<TFirst, TSecond, TThird, TFourth, TResult>(SqlQueryPlan plan, Func<TFirst, TSecond, TThird, TFourth, TResult> map, int? timeout) => throw new NotSupportedException();
    public List<TResult> ToList<TFirst, TSecond, TThird, TFourth, TFifth, TResult>(SqlQueryPlan plan, Func<TFirst, TSecond, TThird, TFourth, TFifth, TResult> map, int? timeout) => throw new NotSupportedException();
    public List<TResult> ToList<TFirst, TSecond, TThird, TFourth, TFifth, TSixth, TResult>(SqlQueryPlan plan, Func<TFirst, TSecond, TThird, TFourth, TFifth, TSixth, TResult> map, int? timeout) => throw new NotSupportedException();
    public List<TResult> ToList<TFirst, TSecond, TThird, TFourth, TFifth, TSixth, TSeventh, TResult>(SqlQueryPlan plan, Func<TFirst, TSecond, TThird, TFourth, TFifth, TSixth, TSeventh, TResult> map, int? timeout) => throw new NotSupportedException();
    public TResult First<TResult>(SqlQueryPlan plan, int? timeout) => throw new NotSupportedException();
    public TResult FirstOrDefault<TResult>(SqlQueryPlan plan, int? timeout) => throw new NotSupportedException();
    public TResult Single<TResult>(SqlQueryPlan plan, int? timeout) => throw new NotSupportedException();
    public TResult SingleOrDefault<TResult>(SqlQueryPlan plan, int? timeout) => throw new NotSupportedException();
    public TResult Scalar<TResult>(SqlQueryPlan plan, int? timeout) => throw new NotSupportedException();
    public Task<List<TResult>> ToListAsync<TResult>(SqlQueryPlan plan, int? timeout, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task<List<TResult>> ToListAsync<TFirst, TSecond, TResult>(SqlQueryPlan plan, Func<TFirst, TSecond, TResult> map, int? timeout, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task<List<TResult>> ToListAsync<TFirst, TSecond, TThird, TResult>(SqlQueryPlan plan, Func<TFirst, TSecond, TThird, TResult> map, int? timeout, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task<List<TResult>> ToListAsync<TFirst, TSecond, TThird, TFourth, TResult>(SqlQueryPlan plan, Func<TFirst, TSecond, TThird, TFourth, TResult> map, int? timeout, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task<List<TResult>> ToListAsync<TFirst, TSecond, TThird, TFourth, TFifth, TResult>(SqlQueryPlan plan, Func<TFirst, TSecond, TThird, TFourth, TFifth, TResult> map, int? timeout, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task<List<TResult>> ToListAsync<TFirst, TSecond, TThird, TFourth, TFifth, TSixth, TResult>(SqlQueryPlan plan, Func<TFirst, TSecond, TThird, TFourth, TFifth, TSixth, TResult> map, int? timeout, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task<List<TResult>> ToListAsync<TFirst, TSecond, TThird, TFourth, TFifth, TSixth, TSeventh, TResult>( SqlQueryPlan plan, Func<TFirst, TSecond, TThird, TFourth, TFifth, TSixth, TSeventh, TResult> map, int? timeout, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task<TResult> FirstAsync<TResult>(SqlQueryPlan plan, int? timeout, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task<TResult> FirstOrDefaultAsync<TResult>(SqlQueryPlan plan, int? timeout, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task<TResult> SingleAsync<TResult>(SqlQueryPlan plan, int? timeout, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task<TResult> SingleOrDefaultAsync<TResult>(SqlQueryPlan plan, int? timeout, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task<TResult> ScalarAsync<TResult>(SqlQueryPlan plan, int? timeout, CancellationToken cancellationToken) => throw new NotSupportedException();
    public PagerList<TResult> ToPage<TResult>(SqlQueryPlan plan, IPager pager, int? timeout) => throw new NotSupportedException();
    public IEnumerable<TResult> AsEnumerable<TResult>(SqlQueryPlan plan, int? timeout) => throw new NotSupportedException();
    public Task<PagerList<TResult>> ToPageAsync<TResult>(SqlQueryPlan plan, IPager pager, int? timeout, CancellationToken cancellationToken) => throw new NotSupportedException();
    public IAsyncEnumerable<TResult> AsAsyncEnumerable<TResult>(SqlQueryPlan plan, int? timeout, CancellationToken cancellationToken) => throw new NotSupportedException();
}
