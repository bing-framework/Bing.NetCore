using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BenchmarkDotNet.Attributes;
using Bing.Data.Sql.Benchmarks.Models;
using Bing.Data.Sql.Builders;
using Bing.Data.Sql.Builders.Core;
using Bing.Data.Sql.Builders.Params;

namespace Bing.Data.Sql.Benchmarks;

/// <summary>显式集合自动模板从调用点到生成计划的客户端成本。</summary>
[MemoryDiagnoser]
public class SqlCollectionPerformanceBenchmarks
{
    private SqlBuilderServices _services;
    private ISqlQueryPlanExecutor _executor;
    private int[] _values;
    private static readonly Expression<Func<CollectionPerformanceRow, int[], bool>> RuntimePredicate =
        (row, ids) => ids.Contains(row.Id);

    /// <summary>集合长度。</summary>
    [Params(0, 1, 10, 100)] public int Length { get; set; }

    /// <summary>建立服务并使所选形状预热。</summary>
    [GlobalSetup]
    public void Setup()
    {
        _services = SqlBuilderServices.CreateDefault();
        _executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CaptureExecutor>();
        _values = Enumerable.Range(1, Length).ToArray();
        Execute(_services, _executor, _values);
        ExecuteRuntime(_services, _executor, _values);
    }

    /// <summary>共享服务、已命中形状，每次创建查询和执行计划。</summary>
    [Benchmark]
    public SqlQueryPlan WarmPlan() => Execute(_services, _executor, _values);

    /// <summary>使用预先建立的动态表达式，通过运行时解析构建同语义计划。</summary>
    [Benchmark(Baseline = true)]
    public SqlQueryPlan WarmRuntimePlan() => ExecuteRuntime(_services, _executor, _values);

    private static SqlQueryPlan Execute(SqlBuilderServices services, ISqlQueryPlanExecutor executor, int[] values)
    {
        CollectionPerformanceWorkload.Execute(executor, new SqliteBuilder(services), values);
        return ((CaptureExecutor)executor).Plan;
    }

    private static SqlQueryPlan ExecuteRuntime(SqlBuilderServices services, ISqlQueryPlanExecutor executor, int[] values)
    {
        CollectionPerformanceWorkload.ExecuteRuntime(executor, new SqliteBuilder(services), values, RuntimePredicate);
        return ((CaptureExecutor)executor).Plan;
    }

    /// <summary>在单独进程中测量选定路径的首次查询，不包括服务、执行器和输入准备。</summary>
    internal static int RunCold(string path, int length, string output)
    {
        if ((path != "runtime" && path != "template") || length is not (0 or 1 or 10 or 100))
            throw new ArgumentException("Invalid cold path or length.");
        var predicate = RuntimePredicate;
        var services = SqlBuilderServices.CreateDefault();
        var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CaptureExecutor>();
        var values = Enumerable.Range(1, length).ToArray();
        var bytesBefore = GC.GetAllocatedBytesForCurrentThread();
        var start = Stopwatch.GetTimestamp();
        var plan = path == "runtime" ? ExecuteRuntime(services, executor, values) : Execute(services, executor, values);
        var ticks = Stopwatch.GetTimestamp() - start;
        var bytes = GC.GetAllocatedBytesForCurrentThread() - bytesBefore;
        Validate(plan, values);
        GC.KeepAlive(predicate);
        var result = new { path, length, ns = ticks * 1e9 / Stopwatch.Frequency, bytes,
            runtime = RuntimeInformation.FrameworkDescription, os = RuntimeInformation.OSDescription,
            note = "Fresh process first query after services, executor, expression and input setup; includes JIT and query initialization, excludes DB IO." };
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        File.WriteAllText(output, JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        return 0;
    }

    /// <summary>采集有界冷形状、热形状与客户端并发观察值。</summary>
    internal static int RunProbe(string output)
    {
        var serial = new List<object>();
        foreach (var length in new[] { 0, 1, 10, 100 })
        {
            var values = Enumerable.Range(1, length).ToArray();
            var services = SqlBuilderServices.CreateDefault();
            var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CaptureExecutor>();
            var beforeBytes = GC.GetAllocatedBytesForCurrentThread();
            var start = Stopwatch.GetTimestamp();
            var first = Execute(services, executor, values);
            var coldTicks = Stopwatch.GetTimestamp() - start;
            var coldBytes = GC.GetAllocatedBytesForCurrentThread() - beforeBytes;
            Validate(first, values);
            for (var i = 0; i < 1000; i++) Execute(services, executor, values);
            var samples = new List<object>();
            for (var sample = 0; sample < 3; sample++)
            {
                beforeBytes = GC.GetAllocatedBytesForCurrentThread();
                start = Stopwatch.GetTimestamp();
                for (var i = 0; i < 2000; i++) Execute(services, executor, values);
                var ticks = Stopwatch.GetTimestamp() - start;
                var bytes = GC.GetAllocatedBytesForCurrentThread() - beforeBytes;
                samples.Add(new { nsPerOp = ticks * 1e9 / Stopwatch.Frequency / 2000, bytesPerOp = bytes / 2000d });
            }
            serial.Add(new { length, coldNs = coldTicks * 1e9 / Stopwatch.Frequency, coldBytes, warmSamples = samples });
        }

        var concurrent = ObserveConcurrent(new[] { 0, 1, 10, 100 }, new[] { 1, 16, 64, 256 }, 32);
        var report = new { probe = "SqlCollectionPerformance-v2", runtime = RuntimeInformation.FrameworkDescription,
            os = RuntimeInformation.OSDescription, architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            processorCount = Environment.ProcessorCount, serial, concurrent,
            notes = "Serial is template only: first operation on new services, ordered 0/1/10/100, then 1000 warmups and 3x2000. Current-thread managed allocation only. Concurrency groups each path and length separately; ThreadPool workers have independent executors and per-request values. Validation is outside per-operation latency but inside throughput; throughput includes task startup and counts successful operations only. Percentiles include successful operations only. Maximum active counts overlapping calls, not CPU parallelism. No database IO; no method CPU, queue, lock or cache-hit instrumentation." };
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        File.WriteAllText(output, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        return 0;
    }

    /// <summary>按路径、长度和工作者数量分别观察并发，参数校验失败计入失败数。</summary>
    private static List<object> ObserveConcurrent(int[] lengths, int[] workerCounts, int iterations)
    {
        var concurrent = new List<object>();
        foreach (var path in new[] { "template", "runtime" })
        foreach (var length in lengths)
        foreach (var workers in workerCounts)
        {
            var services = SqlBuilderServices.CreateDefault();
            SqlQueryPlan Run(ISqlQueryPlanExecutor executor, int[] values) => path == "template"
                ? Execute(services, executor, values) : ExecuteRuntime(services, executor, values);
            var warmValues = Enumerable.Range(1, length).ToArray();
            Validate(Run(DispatchProxy.Create<ISqlQueryPlanExecutor, CaptureExecutor>(), warmValues), warmValues);
            var active = 0;
            var maximum = 0;
            var failures = 0;
            string firstFailure = null;
            var durations = new long?[workers * iterations];
            var tasks = new Task[workers];
            using var gate = new ManualResetEventSlim(false);
            var wall = Stopwatch.GetTimestamp();
            for (var worker = 0; worker < workers; worker++)
            {
                var id = worker;
                tasks[worker] = Task.Run(() =>
                {
                    var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CaptureExecutor>();
                    gate.Wait();
                    for (var i = 0; i < iterations; i++)
                    {
                        var values = Enumerable.Range((id * iterations + i) * 200 + 1, length).ToArray();
                        try
                        {
                            var nowActive = Interlocked.Increment(ref active);
                            int observed;
                            do { observed = maximum; if (observed >= nowActive) break; }
                            while (Interlocked.CompareExchange(ref maximum, nowActive, observed) != observed);
                            SqlQueryPlan plan;
                            long ticks;
                            try
                            {
                                var started = Stopwatch.GetTimestamp();
                                plan = Run(executor, values);
                                ticks = Stopwatch.GetTimestamp() - started;
                            }
                            finally { Interlocked.Decrement(ref active); }
                            Validate(plan, values);
                            durations[id * iterations + i] = ticks;
                        }
                        catch (Exception exception)
                        {
                            Interlocked.Increment(ref failures);
                            Interlocked.CompareExchange(ref firstFailure, exception.ToString(), null);
                        }
                    }
                });
            }
            gate.Set();
            Task.WaitAll(tasks);
            var elapsed = Stopwatch.GetTimestamp() - wall;
            var successfulDurations = durations.Where(duration => duration.HasValue).Select(duration => duration.Value).OrderBy(duration => duration).ToArray();
            double? Percentile(double p) => successfulDurations.Length == 0 ? null :
                successfulDurations[(int)Math.Ceiling(p * successfulDurations.Length) - 1] * 1e6 / Stopwatch.Frequency;
            concurrent.Add(new { path, length, requestedWorkers = workers, maximumActive = maximum, operations = durations.Length,
                successes = successfulDurations.Length, failures, firstFailure,
                wallSeconds = elapsed / (double)Stopwatch.Frequency, operationsPerSecond = successfulDurations.Length * (double)Stopwatch.Frequency / elapsed,
                p50Microseconds = Percentile(.50), p95Microseconds = Percentile(.95), p99Microseconds = Percentile(.99) });
        }
        return concurrent;
    }

    private static void Validate(SqlQueryPlan plan, int[] values)
    {
        var parameters = (SqlParam[])plan.Parameters;
        if (parameters.Length != values.Length) throw new InvalidOperationException("参数数量不一致。");
        for (var i = 0; i < values.Length; i++)
            if (parameters[i].Name != "@_p_" + i || !Equals(parameters[i].Value, values[i]))
                throw new InvalidOperationException("请求参数名称或值发生污染。");
    }

    /// <summary>仅捕获生成计划，不访问数据库。</summary>
    public class CaptureExecutor : DispatchProxy, ISqlGeneratedPlanExecutor
    {
        internal SqlQueryPlan Plan { get; private set; }
        protected override object Invoke(MethodInfo method, object[] args) => throw new NotSupportedException(method.Name);
        public List<T> ToGeneratedList<T>(SqlQueryPlan plan, Func<DbDataReader, T> reader, int? timeout)
        { Plan = plan; return new List<T>(); }
        public Task<List<T>> ToGeneratedListAsync<T>(SqlQueryPlan plan, Func<DbDataReader, T> reader, int? timeout, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
