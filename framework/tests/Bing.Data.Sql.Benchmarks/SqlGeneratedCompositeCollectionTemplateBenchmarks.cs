using System;
using System.Collections.Generic;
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
using Bing.Data.Sql.Builders.Params;

namespace Bing.Data.Sql.Benchmarks;

/// <summary>比较集合与独立标量组合的静态桥接和热模板绑定成本。</summary>
[MemoryDiagnoser]
[SimpleJob(launchCount: 3, warmupCount: 6, iterationCount: 15, id: "FormalHost")]
public class SqlGeneratedCompositeCollectionTemplateBenchmarks
{
    private static readonly Type[] Types = { typeof(Row) };
    private static readonly string[] Names = { "r" };
    private static readonly SqlGeneratedColumn Id = new(0, nameof(Row.Id), null, typeof(int));
    private static readonly SqlGeneratedColumn Name = new(0, nameof(Row.Name), null, typeof(string));
    private static readonly SqlGeneratedPredicate Predicate = SqlGeneratedPredicate.And(
        SqlGeneratedPredicate.CompareParameter(Id, Operator.In, 0),
        SqlGeneratedPredicate.CompareParameter(Name, Operator.Equal, 1));
    private static readonly SqlGeneratedQueryTemplate Template = new(new[]
    {
        new SqlGeneratedQueryTemplate.Operation(
            static (query, _, values) => SqlGeneratedQueryBridge.WherePredicate(query, Types, Names, Names, Predicate, values),
            static arguments =>
            {
                var value = ((int[] ids, string name))arguments[0];
                return new object[] { value.ids, value.name };
            }, static _ => Operator.In, 0, -1, new[] { Operator.In, Operator.Equal }, true)
    });
    private static readonly SqlGeneratedColumn OtherId = new(0, nameof(Row.OtherId), null, typeof(int));
    private static readonly SqlGeneratedPredicate MultiPredicate = SqlGeneratedPredicate.And(
        SqlGeneratedPredicate.And(SqlGeneratedPredicate.CompareParameter(Id, Operator.In, 0),
            SqlGeneratedPredicate.CompareParameter(OtherId, Operator.In, 1)),
        SqlGeneratedPredicate.CompareParameter(Name, Operator.Equal, 2));
    private static readonly SqlGeneratedQueryTemplate MultiTemplate = new(new[]
    {
        new SqlGeneratedQueryTemplate.Operation(
            static (query, _, values) => SqlGeneratedQueryBridge.WherePredicate(query, Types, Names, Names, MultiPredicate, values),
            static arguments =>
            {
                var value = ((int[] ids, int[] others, string name))arguments[0];
                return new object[] { value.ids, value.others, value.name };
            }, static _ => Operator.In, 0, -1, new[] { Operator.In, Operator.In, Operator.Equal }, true, 2)
    });
    private static readonly SqlGeneratedPredicate NegatedAnd = SqlGeneratedPredicate.Not(SqlGeneratedPredicate.And(
        SqlGeneratedPredicate.CompareParameter(Id, Operator.In, 0),
        SqlGeneratedPredicate.CompareParameter(OtherId, Operator.In, 1)));
    private static readonly SqlGeneratedPredicate NegatedOr = SqlGeneratedPredicate.Not(SqlGeneratedPredicate.Or(
        SqlGeneratedPredicate.CompareParameter(Id, Operator.In, 0),
        SqlGeneratedPredicate.CompareParameter(OtherId, Operator.In, 1)));
    private static readonly SqlGeneratedQueryTemplate NegatedAndTemplate = CreateNegatedGroupTemplate(NegatedAnd);
    private static readonly SqlGeneratedQueryTemplate NegatedOrTemplate = CreateNegatedGroupTemplate(NegatedOr);
    private SqlBuilderServices _services;
    private ISqlQueryPlanExecutor _executor;
    private int _request;

    /// <summary>验证完整 SQL、热缓存和当前请求的集合及标量参数。</summary>
    [GlobalSetup]
    public void Setup()
    {
        _services = SqlBuilderServices.CreateDefault();
        _executor = DispatchProxy.Create<ISqlQueryPlanExecutor, NoOpExecutor>();
        var bridge = CreateQuery(false, 2);
        var cold = CreateQuery(true, 2);
        var hot = CreateQuery(true, 3);
        const string sql = "Select * \r\nFrom `CompositeCollectionProbeRows` As `r` \r\nWhere `r`.`Id` In (@_p_0,@_p_1) And `r`.`Name`=@_p_2";
        if (bridge.ToSql() != sql || cold.ToSql() != sql || !ReferenceEquals(cold.ToSql(), hot.ToSql()) ||
            !hot.GeneratedCore.TemplateState.TryPrepare(typeof(void), out var snapshot, out _) ||
            !snapshot.Parameters.Select(parameter => parameter.Value).SequenceEqual(new object[] { 3, 4, "probe" }))
            throw new InvalidOperationException("复合集合模板与桥接的 SQL、结构缓存或当前参数不一致。");
        var multiBridge = CreateMultiQuery(false, 2);
        var multiCold = CreateMultiQuery(true, 2);
        var multiHot = CreateMultiQuery(true, 3);
        const string multiSql = "Select * \r\nFrom `CompositeCollectionProbeRows` As `r` \r\nWhere `r`.`Id` In (@_p_0,@_p_1) And `r`.`OtherId` In (@_p_2) And `r`.`Name`=@_p_3";
        if (multiBridge.ToSql() != multiSql || multiCold.ToSql() != multiSql || !ReferenceEquals(multiCold.ToSql(), multiHot.ToSql()) ||
            !multiHot.GeneratedCore.TemplateState.TryPrepare(typeof(void), out var multiSnapshot, out _) ||
            !multiSnapshot.Parameters.Select(parameter => parameter.Value).SequenceEqual(new object[] { 3, 4, 5, "probe" }))
            throw new InvalidOperationException("Multi-collection bridge/template SQL, cache, or current parameters differ.");
    }

    /// <summary>每次创建查询并通过静态桥接渲染。</summary>
    [Benchmark(Baseline = true)]
    public string Bridge() => CreateQuery(false, ++_request).ToSql();

    /// <summary>每次创建查询并使用预热后的复合集合模板。</summary>
    [Benchmark]
    public string WarmTemplate() => CreateQuery(true, ++_request).ToSql();

    /// <summary>Renders two collection predicates through the bridge.</summary>
    [Benchmark]
    public string MultiBridge() => CreateMultiQuery(false, ++_request).ToSql();

    /// <summary>Renders the same predicates with a warm structural template.</summary>
    [Benchmark]
    public string MultiWarmTemplate() => CreateMultiQuery(true, ++_request).ToSql();

    /// <summary>只记录本机耗时和分配观察，不作为容量门禁。</summary>
    internal static int RunProbe(string output)
    {
        const int warmup = 1024, iterations = 2000, repetitions = 3;
        var benchmark = new SqlGeneratedCompositeCollectionTemplateBenchmarks();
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
        var report = new { probe = "GeneratedCompositeCollectionTemplateProbe-v2", runtime = RuntimeInformation.FrameworkDescription,
            architecture = RuntimeInformation.ProcessArchitecture.ToString(), warmup, iterations, repetitions,
            note = "Local elapsed and allocation observations; excludes database I/O and is not a capacity gate.",
            bridge = Measure(benchmark.Bridge), warmTemplate = Measure(benchmark.WarmTemplate),
            multiBridge = Measure(benchmark.MultiBridge), multiWarmTemplate = Measure(benchmark.MultiWarmTemplate) };
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        using var stream = new FileStream(output, FileMode.CreateNew, FileAccess.Write);
        using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        writer.Write(JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine("GENERATED_COMPOSITE_COLLECTION_TEMPLATE_PROBE_PASS");
        return 0;
    }

    private static SqlGeneratedQueryTemplate CreateNegatedGroupTemplate(SqlGeneratedPredicate predicate) => new(new[]
    {
        new SqlGeneratedQueryTemplate.Operation(
            (query, _, values) => SqlGeneratedQueryBridge.WherePredicate(query, Types, Names, Names, predicate, values),
            static arguments =>
            {
                var value = ((int[] ids, int[] others))arguments[0];
                return new object[] { value.ids, value.others };
            }, static _ => Operator.In, 0, -1, new[] { Operator.In, Operator.In }, true, 2)
    });

    /// <summary>比较整体取反集合条件的等价无 I/O 计划准备分配。</summary>
    internal static int RunNegatedGroupProbe(string output)
    {
        const int warmup = 512, iterations = 1000, repetitions = 3;
        var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, SqlCollectionPerformanceBenchmarks.CaptureExecutor>();
        var capture = (SqlCollectionPerformanceBenchmarks.CaptureExecutor)executor;

        SqlQueryPlan Prepare(SqlBuilderServices services, bool template, bool isOr, int value, bool verifyTemplate = false)
        {
            var query = SqlQueryRuntimeFactory.CreateLambdaQuery(executor, new SqliteBuilder(services)).From<Row>("r");
            var ids = new[] { value, value + 1 };
            var others = new[] { value + 2 };
            var predicate = isOr ? NegatedOr : NegatedAnd;
            if (template)
                SqlGeneratedQueryTemplate.Apply(query, isOr ? NegatedOrTemplate : NegatedAndTemplate, 0, new object[] { (ids, others) });
            else
                SqlGeneratedQueryBridge.WherePredicate(query, Types, Names, Names, predicate, new object[] { ids, others });
            if (verifyTemplate)
            {
                _ = query.ToSql();
                if (!query.GeneratedCore.TemplateState.TryPrepare(typeof(void), out _, out _))
                    throw new InvalidOperationException("整体取反查询未进入模板准备路径。");
            }
            SqlGeneratedExecution.ToBoundList<Row>(query, static ordinals =>
            {
                var id = ordinals[nameof(Row.Id)];
                return reader => new Row { Id = reader.GetInt32(id) };
            }, SqlGeneratedExecution.BindParameters, null);
            return capture.Plan;
        }

        void NegatedGroupPairedSqlParameters(bool isOr)
        {
            var services = SqlBuilderServices.CreateDefault();
            var bridge = Prepare(services, false, isOr, 2);
            var cold = Prepare(services, true, isOr, 2, true);
            var bridgeCurrent = Prepare(services, false, isOr, 3);
            var hot = Prepare(services, true, isOr, 3, true);
            var condition = isOr
                ? "Not ((`r`.`Id` In (@_p_0,@_p_1) Or `r`.`OtherId` In (@_p_2)))"
                : "Not (`r`.`Id` In (@_p_0,@_p_1) And `r`.`OtherId` In (@_p_2))";
            var expected = $"Select * {Environment.NewLine}From `CompositeCollectionProbeRows` As `r` {Environment.NewLine}Where {condition}";
            bool Matches(SqlQueryPlan plan, int value)
            {
                var parameters = ((IEnumerable<SqlParam>)plan.Parameters).ToArray();
                var values = new[] { value, value + 1, value + 2 };
                return plan.CommandText == expected && parameters.Length == values.Length &&
                    parameters.Select((p, i) => p.Name == "@_p_" + i && p.Value is int actual && actual == values[i]).All(x => x);
            }
            if (!Matches(bridge, 2) || !Matches(cold, 2) || !Matches(bridgeCurrent, 3) || !Matches(hot, 3) ||
                !ReferenceEquals(cold.CommandText, hot.CommandText))
                throw new InvalidOperationException("整体取反桥接和模板的完整 SQL、当前参数或缓存复用不一致。");
        }

        // 两个条件均先验证完整 SQL、参数及模板准备，再开始任何分配观测。
        NegatedGroupPairedSqlParameters(false);
        NegatedGroupPairedSqlParameters(true);
        var jit = SqlBuilderServices.CreateDefault();
        foreach (var isOr in new[] { false, true })
        {
            Prepare(jit, false, isOr, 2);
            Prepare(jit, true, isOr, 2);
        }

        var cases = new List<object>();
        foreach (var isOr in new[] { false, true })
        {
            var bridgeServices = SqlBuilderServices.CreateDefault();
            var templateServices = SqlBuilderServices.CreateDefault();
            var before = GC.GetAllocatedBytesForCurrentThread();
            var bridge = Prepare(bridgeServices, false, isOr, 2);
            var bridgeCold = GC.GetAllocatedBytesForCurrentThread() - before;
            before = GC.GetAllocatedBytesForCurrentThread();
            var template = Prepare(templateServices, true, isOr, 2);
            var templateCold = GC.GetAllocatedBytesForCurrentThread() - before;
            GC.KeepAlive(bridge);
            GC.KeepAlive(template);

            double[] Warm(bool useTemplate, SqlBuilderServices services)
            {
                for (var i = 0; i < warmup; i++) Prepare(services, useTemplate, isOr, 2 + i % 2);
                var bytes = new double[repetitions];
                for (var sample = 0; sample < repetitions; sample++)
                {
                    var start = GC.GetAllocatedBytesForCurrentThread();
                    for (var i = 0; i < iterations; i++) Prepare(services, useTemplate, isOr, 2 + i % 2);
                    bytes[sample] = (GC.GetAllocatedBytesForCurrentThread() - start) / (double)iterations;
                }
                return bytes;
            }
            cases.Add(new { combination = isOr ? "OR" : "AND", cold = new { bridgeBytes = bridgeCold, templateBytes = templateCold },
                warm = new { bridge = new { allocatedBytesPerOperation = Warm(false, bridgeServices) },
                    template = new { allocatedBytesPerOperation = Warm(true, templateServices) } } });
        }
        var report = new { probe = "GeneratedNegatedGroupTemplateProbe-v1", runtime = RuntimeInformation.FrameworkDescription,
            architecture = RuntimeInformation.ProcessArchitecture.ToString(), warmup, iterations, repetitions,
            note = "Capture-only ToBoundList plan preparation; no database I/O, parameter binding or row reading. Cold: one request per fresh resolver after JIT. Warm: repeated current values. Observations are not a performance or capacity gate.",
            correctness = new { sqlAndParametersMatch = true, templatePrepared = true }, cases };
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        using var stream = new FileStream(output, FileMode.CreateNew, FileAccess.Write);
        using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        writer.Write(JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine("GENERATED_NEGATED_GROUP_TEMPLATE_PROBE_PASS");
        return 0;
    }

    private SqlLambdaQuery CreateQuery(bool useTemplate, int id)
    {
        var query = SqlQueryRuntimeFactory.CreateLambdaQuery(_executor, new SqliteBuilder(_services)).From<Row>("r");
        if (useTemplate) SqlGeneratedQueryTemplate.Apply(query, Template, 0, new object[] { (new[] { id, id + 1 }, "probe") });
        else SqlGeneratedQueryBridge.WherePredicate(query, Types, Names, Names, Predicate, new object[] { new[] { id, id + 1 }, "probe" });
        return query;
    }

    private SqlLambdaQuery CreateMultiQuery(bool useTemplate, int id)
    {
        var query = SqlQueryRuntimeFactory.CreateLambdaQuery(_executor, new SqliteBuilder(_services)).From<Row>("r");
        var ids = new[] { id, id + 1 };
        var others = new[] { id + 2 };
        if (useTemplate) SqlGeneratedQueryTemplate.Apply(query, MultiTemplate, 0, new object[] { (ids, others, "probe") });
        else SqlGeneratedQueryBridge.WherePredicate(query, Types, Names, Names, MultiPredicate, new object[] { ids, others, "probe" });
        return query;
    }

    /// <summary>探针行模型。</summary>
    [Table("CompositeCollectionProbeRows")]
    public sealed class Row { public int Id { get; set; } public int OtherId { get; set; } public string Name { get; set; } }

    private class NoOpExecutor : DispatchProxy
    {
        protected override object Invoke(MethodInfo targetMethod, object[] args) =>
            targetMethod.ReturnType.IsValueType ? Activator.CreateInstance(targetMethod.ReturnType) : null;
    }
}
