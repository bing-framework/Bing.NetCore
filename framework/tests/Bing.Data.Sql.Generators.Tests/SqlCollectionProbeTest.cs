using System.Reflection;
using System.Text.Json;
using Bing.Data.Sql;
using Bing.Data.Sql.Benchmarks;
using Bing.Data.Sql.Builders.Params;
using Xunit;

namespace Bing.Data.Sql.Generators.Tests;

/// <summary>验证集合并发探针的分组和请求参数检查，不作为性能测量。</summary>
public sealed class SqlCollectionProbeTest
{
    [Fact]
    public void ConcurrentProbe_SeparatesPathsLengthsAndWorkers()
    {
        var method = typeof(SqlCollectionPerformanceBenchmarks).GetMethod("ObserveConcurrent", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(method);
        var result = method.Invoke(null, new object[] { new[] { 0, 1, 10, 100 }, new[] { 1, 4 }, 3 });
        var groups = JsonSerializer.SerializeToElement(result).EnumerateArray().ToArray();
        Assert.Equal(16, groups.Length);
        foreach (var path in new[] { "template", "runtime" })
        foreach (var length in new[] { 0, 1, 10, 100 })
        foreach (var workers in new[] { 1, 4 })
        {
            var group = Assert.Single(groups, item => item.GetProperty("path").GetString() == path &&
                item.GetProperty("length").GetInt32() == length && item.GetProperty("requestedWorkers").GetInt32() == workers);
            Assert.Equal(workers * 3, group.GetProperty("operations").GetInt32());
            Assert.Equal(workers * 3, group.GetProperty("successes").GetInt32());
            Assert.Equal(0, group.GetProperty("failures").GetInt32());
            Assert.InRange(group.GetProperty("maximumActive").GetInt32(), 1, workers);
            Assert.True(group.GetProperty("operationsPerSecond").GetDouble() > 0);
            Assert.True(group.GetProperty("p50Microseconds").GetDouble() >= 0);
            Assert.True(group.GetProperty("p95Microseconds").GetDouble() >= group.GetProperty("p50Microseconds").GetDouble());
            Assert.True(group.GetProperty("p99Microseconds").GetDouble() >= group.GetProperty("p95Microseconds").GetDouble());
        }
    }

    [Fact]
    public void Validate_RejectsOtherRequestsValuesAndParameterNames()
    {
        var method = typeof(SqlCollectionPerformanceBenchmarks).GetMethod("Validate", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(method);
        static SqlQueryPlan Plan(string name, int value) => SqlQueryPlan.Create("select 1", new[] { new SqlParam(name, value) });
        method.Invoke(null, new object[] { Plan("@_p_0", 7), new[] { 7 } });
        Assert.IsType<InvalidOperationException>(Assert.Throws<TargetInvocationException>(() =>
            method.Invoke(null, new object[] { Plan("@_p_0", 8), new[] { 7 } })).InnerException);
        Assert.IsType<InvalidOperationException>(Assert.Throws<TargetInvocationException>(() =>
            method.Invoke(null, new object[] { Plan("@_p_1", 7), new[] { 7 } })).InnerException);
    }
}
