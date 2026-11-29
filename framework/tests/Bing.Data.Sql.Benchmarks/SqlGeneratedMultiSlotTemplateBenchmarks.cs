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

/// <summary>比较独立多值槽的静态桥接与热模板绑定成本。</summary>
[MemoryDiagnoser]
[SimpleJob(launchCount: 3, warmupCount: 6, iterationCount: 15, id: "FormalHost")]
public class SqlGeneratedMultiSlotTemplateBenchmarks
{
    private static readonly Type[] Types = { typeof(Row) };
    private static readonly string[] Names = { "r" };
    private static readonly SqlGeneratedColumn Id = new(0, nameof(Row.Id), null, typeof(int));
    private static readonly SqlGeneratedColumn Name = new(0, nameof(Row.Name), null, typeof(string));
    private static readonly SqlGeneratedPredicate Predicate = SqlGeneratedPredicate.And(
        SqlGeneratedPredicate.CompareParameter(Id, Operator.GreaterEqual, 0),
        SqlGeneratedPredicate.CompareParameter(Name, Operator.Equal, 1));
    private static readonly SqlGeneratedQueryTemplate Template = new(new[]
    {
        new SqlGeneratedQueryTemplate.Operation(
            static (query, _, values) => SqlGeneratedQueryBridge.WherePredicate(query, Types, Names, Names, Predicate, values),
            static arguments =>
            {
                var value = ((int id, string name))arguments[0];
                return new object[] { value.id, value.name };
            }, static _ => Operator.GreaterEqual, 0, -1, new[] { Operator.GreaterEqual, Operator.Equal })
    });
    private SqlBuilderServices _services;
    private ISqlQueryPlanExecutor _executor;
    private int _request;

    /// <summary>验证完整 SQL、热缓存和当前请求的两个参数。</summary>
    [GlobalSetup]
    public void Setup()
    {
        _services = SqlBuilderServices.CreateDefault();
        _executor = DispatchProxy.Create<ISqlQueryPlanExecutor, NoOpExecutor>();
        var bridge = CreateQuery(false, 2);
        var cold = CreateQuery(true, 2);
        var hot = CreateQuery(true, 3);
        const string sql = "Select * \r\nFrom `MultiProbeRows` As `r` \r\nWhere `r`.`Id`>=@_p_0 And `r`.`Name`=@_p_1";
        if (bridge.ToSql() != sql || cold.ToSql() != sql || !ReferenceEquals(cold.ToSql(), hot.ToSql()) ||
            !hot.GeneratedCore.TemplateState.TryPrepare(typeof(void), out var snapshot, out _) ||
            !snapshot.Parameters.Select(parameter => parameter.Value).SequenceEqual(new object[] { 3, "probe" }))
            throw new InvalidOperationException("多值模板与桥接的 SQL、结构缓存或当前参数不一致。");
    }

    /// <summary>每次创建查询并通过静态桥接渲染。</summary>
    [Benchmark(Baseline = true)]
    public string Bridge() => CreateQuery(false, ++_request).ToSql();

    /// <summary>每次创建查询并使用预热后的多值模板。</summary>
    [Benchmark]
    public string WarmTemplate() => CreateQuery(true, ++_request).ToSql();

    /// <summary>只记录本机耗时和分配观察，不作为容量门禁。</summary>
    internal static int RunProbe(string output)
    {
        const int warmup = 1024, iterations = 2000, repetitions = 3;
        var benchmark = new SqlGeneratedMultiSlotTemplateBenchmarks();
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
        var report = new { probe = "GeneratedMultiSlotTemplateProbe-v1", runtime = RuntimeInformation.FrameworkDescription,
            architecture = RuntimeInformation.ProcessArchitecture.ToString(), warmup, iterations, repetitions,
            note = "Local elapsed and allocation observations; excludes database I/O and is not a capacity gate.",
            bridge = Measure(benchmark.Bridge), warmTemplate = Measure(benchmark.WarmTemplate) };
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        using var stream = new FileStream(output, FileMode.CreateNew, FileAccess.Write);
        using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        writer.Write(JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine("GENERATED_MULTISLOT_TEMPLATE_PROBE_PASS");
        return 0;
    }

    private SqlLambdaQuery CreateQuery(bool useTemplate, int id)
    {
        var query = SqlQueryRuntimeFactory.CreateLambdaQuery(_executor, new SqliteBuilder(_services)).From<Row>("r");
        if (useTemplate) SqlGeneratedQueryTemplate.Apply(query, Template, 0, new object[] { (id, "probe") });
        else SqlGeneratedQueryBridge.WherePredicate(query, Types, Names, Names, Predicate, new object[] { id, "probe" });
        return query;
    }

    /// <summary>探针行模型。</summary>
    [Table("MultiProbeRows")]
    public sealed class Row { public int Id { get; set; } public string Name { get; set; } }

    private class NoOpExecutor : DispatchProxy
    {
        protected override object Invoke(MethodInfo targetMethod, object[] args) =>
            targetMethod.ReturnType.IsValueType ? Activator.CreateInstance(targetMethod.ReturnType) : null;
    }
}
