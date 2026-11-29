using System;
using System.ComponentModel.DataAnnotations.Schema;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using BenchmarkDotNet.Attributes;
using Bing.Data.Sql;
using Bing.Data.Sql.Builders;
using Bing.Data.Sql.Builders.Core;

namespace Bing.Data.Sql.Benchmarks;

/// <summary>比较单个启用连接在桥接和热模板路径的渲染与绑定开销。</summary>
[MemoryDiagnoser]
[SimpleJob(launchCount: 3, warmupCount: 6, iterationCount: 15, id: "FormalHost")]
public class SqlGeneratedJoinTemplateBenchmarks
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
    private SqlBuilderServices _services;
    private ISqlQueryPlanExecutor _executor;
    private int _request;

    /// <summary>验证完整 SQL、模板命中和每次请求的参数。</summary>
    [GlobalSetup]
    public void Setup()
    {
        _services = SqlBuilderServices.CreateDefault();
        _executor = DispatchProxy.Create<ISqlQueryPlanExecutor, NoOpExecutor>();
        var bridge = CreateQuery(false, 2);
        var cold = CreateQuery(true, 2);
        var hot = CreateQuery(true, 3);
        const string sql = "Select * \r\nFrom `BenchOwners` As `o` \r\nJoin `BenchItems` As `i` On `o`.`Id`=`i`.`OwnerId` \r\nWhere `o`.`Id`=@_p_0";
        if (bridge.ToSql() != sql || cold.ToSql() != sql || !ReferenceEquals(cold.ToSql(), hot.ToSql()) ||
            !hot.GeneratedCore.TemplateState.TryPrepare(typeof(void), out var snapshot, out _) ||
            !Equals(snapshot.Parameters.Single().Value, 3))
            throw new InvalidOperationException("连接模板和桥接的 SQL、结构命中或请求参数不一致。");
    }

    /// <summary>每次创建查询并通过静态桥接渲染。</summary>
    [Benchmark(Baseline = true)]
    public string Bridge() => CreateQuery(false, ++_request).ToSql();

    /// <summary>每次创建查询并使用预热后的连接模板。</summary>
    [Benchmark]
    public string WarmTemplate() => CreateQuery(true, ++_request).ToSql();

    /// <summary>运行本机定向观察；结果不代表容量或正式性能门禁。</summary>
    internal static int RunProbe(string output)
    {
        const int warmup = 2048, iterations = 10000, repetitions = 5;
        var benchmark = new SqlGeneratedJoinTemplateBenchmarks();
        benchmark.Setup();
        object Measure(Func<string> operation)
        {
            for (var i = 0; i < warmup; i++) operation();
            var bytes = new double[repetitions];
            var nanos = new double[repetitions];
            for (var sample = 0; sample < repetitions; sample++)
            {
                var before = GC.GetAllocatedBytesForCurrentThread();
                var started = Stopwatch.GetTimestamp();
                string result = null;
                for (var i = 0; i < iterations; i++) result = operation();
                nanos[sample] = (Stopwatch.GetTimestamp() - started) * (1_000_000_000d / Stopwatch.Frequency) / iterations;
                bytes[sample] = (GC.GetAllocatedBytesForCurrentThread() - before) / (double)iterations;
                GC.KeepAlive(result);
            }
            return new { allocatedBytesPerOperation = bytes, elapsedNanosecondsPerOperation = nanos };
        }
        var report = new { probe = "GeneratedJoinTemplateProbe-v1", runtime = RuntimeInformation.FrameworkDescription,
            architecture = RuntimeInformation.ProcessArchitecture.ToString(), warmup, iterations, repetitions,
            note = "Local elapsed and allocation observations; excludes database I/O and is not a capacity gate.",
            bridge = Measure(benchmark.Bridge), warmTemplate = Measure(benchmark.WarmTemplate) };
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        File.WriteAllText(output, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }),
            new UTF8Encoding(false));
        Console.WriteLine("GENERATED_JOIN_TEMPLATE_PROBE_PASS");
        return 0;
    }

    private SqlLambdaQuery CreateQuery(bool useTemplate, int value)
    {
        var query = SqlQueryRuntimeFactory.CreateLambdaQuery(_executor, new SqliteBuilder(_services)).From<Owner>("o");
        SqlGeneratedQueryBridge.Join(query, false, typeof(Owner), typeof(Item), "o", "i", "Id", "OwnerId", "i", null);
        if (useTemplate) SqlGeneratedQueryTemplate.Apply(query, Template, 0, new object[] { value });
        else SqlGeneratedQueryBridge.Compare(query, false, Types, Names, null, Id, null, Operator.Equal, value);
        return query;
    }

    /// <summary>根表模型。</summary>
    [Table("BenchOwners")]
    public sealed class Owner { public int Id { get; set; } }
    /// <summary>连接表模型。</summary>
    [Table("BenchItems")]
    public sealed class Item { public int OwnerId { get; set; } }

    private class NoOpExecutor : DispatchProxy
    {
        protected override object Invoke(MethodInfo targetMethod, object[] args) =>
            targetMethod.ReturnType.IsValueType ? Activator.CreateInstance(targetMethod.ReturnType) : null;
    }
}
