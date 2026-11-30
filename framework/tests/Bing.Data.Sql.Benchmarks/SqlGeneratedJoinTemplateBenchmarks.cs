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
    private static readonly SqlGeneratedPredicate OptionalPredicate = SqlGeneratedPredicate.CompareParameter(Id, Operator.GreaterEqual);
    private static readonly SqlGeneratedColumn[] SelectedColumns = { Id };
    private static readonly SqlGeneratedQueryTemplate OptionalWhereIfTemplate = new(new[]
    {
        new SqlGeneratedQueryTemplate.Operation(static (query, args) =>
            { if ((bool)args[0]) SqlGeneratedQueryBridge.WherePredicate(query, Types, Names, new[] { (string)args[2] }, OptionalPredicate, args[1]); },
            static args => args[1], static _ => Operator.GreaterEqual, valueArgument: 1, conditionArgument: 0),
        new SqlGeneratedQueryTemplate.Operation(static (query, args) =>
            SqlGeneratedQueryBridge.Project(query, "Select", Types, Names, new[] { (string)args[0] }, SelectedColumns))
    }, true);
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

    /// <summary>观察同语义可选连接和直接值过滤的首次与预热分配；不访问数据库。</summary>
    internal static int RunOptionalWhereIfProbe(string output)
    {
        const int warmup = 512, iterations = 2000, repetitions = 3;
        var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, SqlCollectionPerformanceBenchmarks.CaptureExecutor>();
        var capture = (SqlCollectionPerformanceBenchmarks.CaptureExecutor)executor;

        SqlQueryPlan Execute(SqlBuilderServices services, bool template, bool left, bool join, bool filter, int value)
        {
            var query = SqlQueryRuntimeFactory.CreateLambdaQuery(executor, new SqliteBuilder(services)).From<Owner>("o");
            if (join) SqlGeneratedQueryBridge.Join(query, left, typeof(Owner), typeof(Item), "o", "i", "Id", "OwnerId", "i", null);
            if (template)
            {
                SqlGeneratedQueryTemplate.Apply(query, OptionalWhereIfTemplate, 0, new object[] { filter, value, "o" });
                SqlGeneratedQueryTemplate.Apply(query, OptionalWhereIfTemplate, 1, new object[] { "o" });
            }
            else
            {
                if (filter) SqlGeneratedQueryBridge.WherePredicate(query, Types, Names, new[] { "o" }, OptionalPredicate, value);
                SqlGeneratedQueryBridge.Project(query, "Select", Types, Names, new[] { "o" }, SelectedColumns);
            }
            SqlGeneratedExecution.ToBoundList<Owner>(query, static ordinals =>
            {
                var id = ordinals[nameof(Owner.Id)];
                return reader => new Owner { Id = reader.GetInt32(id) };
            }, SqlGeneratedExecution.BindParameters, null);
            return capture.Plan;
        }

        // 先在独立服务上触发 JIT；每个冷态观测再使用新的映射解析器和模板分桶。
        var jit = SqlBuilderServices.CreateDefault();
        foreach (var left in new[] { false, true })
        foreach (var join in new[] { false, true })
        foreach (var filter in new[] { false, true })
        {
            Execute(jit, false, left, join, filter, 2);
            Execute(jit, true, left, join, filter, 2);
        }

        var observations = new List<object>();
        foreach (var left in new[] { false, true })
        foreach (var join in new[] { false, true })
        foreach (var filter in new[] { false, true })
        {
            var bridgeServices = SqlBuilderServices.CreateDefault();
            var templateServices = SqlBuilderServices.CreateDefault();
            var before = GC.GetAllocatedBytesForCurrentThread();
            var bridge = Execute(bridgeServices, false, left, join, filter, 2);
            var bridgeCold = GC.GetAllocatedBytesForCurrentThread() - before;
            before = GC.GetAllocatedBytesForCurrentThread();
            var cold = Execute(templateServices, true, left, join, filter, 2);
            var templateCold = GC.GetAllocatedBytesForCurrentThread() - before;
            var bridgeHot = Execute(bridgeServices, false, left, join, filter, 3);
            var hot = Execute(templateServices, true, left, join, filter, 3);
            var expected = $"Select `o`.`Id` {Environment.NewLine}From `BenchOwners` As `o`" +
                (join ? $" {Environment.NewLine}{(left ? "Left Join" : "Join")} `BenchItems` As `i` On `o`.`Id`=`i`.`OwnerId`" : "") +
                (filter ? $" {Environment.NewLine}Where `o`.`Id`>=@_p_0" : "");
            var bridgeParameters = ((IEnumerable<SqlParam>)bridge.Parameters).ToArray();
            var bridgeHotParameters = ((IEnumerable<SqlParam>)bridgeHot.Parameters).ToArray();
            var coldParameters = ((IEnumerable<SqlParam>)cold.Parameters).ToArray();
            var hotParameters = ((IEnumerable<SqlParam>)hot.Parameters).ToArray();
            bool ParameterIs(SqlParam[] parameters, int value) => parameters.Length == 1 && parameters[0].Name == "@_p_0" &&
                parameters[0].Value is int actual && actual == value;
            if (bridge.CommandText != expected || bridgeHot.CommandText != expected || cold.CommandText != expected || hot.CommandText != expected ||
                !ReferenceEquals(cold.CommandText, hot.CommandText) ||
                (filter ? !ParameterIs(bridgeParameters, 2) || !ParameterIs(coldParameters, 2) ||
                    !ParameterIs(bridgeHotParameters, 3) || !ParameterIs(hotParameters, 3) :
                    bridgeParameters.Length != 0 || bridgeHotParameters.Length != 0 ||
                    coldParameters.Length != 0 || hotParameters.Length != 0))
                throw new InvalidOperationException("可选连接 WhereIf 对照不一致：" + JsonSerializer.Serialize(new
                {
                    left, join, filter, expected, bridge = bridge.CommandText, cold = cold.CommandText,
                    hot = hot.CommandText, reused = ReferenceEquals(cold.CommandText, hot.CommandText),
                    bridgeParameters = bridgeParameters.Select(p => new { p.Name, p.Value }).ToArray(),
                    bridgeHotParameters = bridgeHotParameters.Select(p => new { p.Name, p.Value }).ToArray(),
                    coldParameters = coldParameters.Select(p => new { p.Name, p.Value }).ToArray(),
                    hotParameters = hotParameters.Select(p => new { p.Name, p.Value }).ToArray()
                }));

            double[] Warm(bool template, SqlBuilderServices services)
            {
                for (var i = 0; i < warmup; i++) Execute(services, template, left, join, filter, 2 + i % 2);
                var bytes = new double[repetitions];
                for (var sample = 0; sample < repetitions; sample++)
                {
                    var start = GC.GetAllocatedBytesForCurrentThread();
                    for (var i = 0; i < iterations; i++) Execute(services, template, left, join, filter, 2 + i % 2);
                    bytes[sample] = (GC.GetAllocatedBytesForCurrentThread() - start) / (double)iterations;
                }
                return bytes;
            }
            observations.Add(new { left, join, filter, bridgeColdBytes = bridgeCold, templateColdBytes = templateCold,
                bridgeWarmBytesPerOperation = Warm(false, bridgeServices), templateWarmBytesPerOperation = Warm(true, templateServices) });
        }
        var report = new { probe = "GeneratedOptionalJoinWhereIfProbe-v1", runtime = RuntimeInformation.FrameworkDescription,
            architecture = RuntimeInformation.ProcessArchitecture.ToString(), warmup, iterations, repetitions,
            note = "Generated ToBoundList plans through a capture-only executor, no database I/O or row reading; cold is one request per fresh resolver after JIT warmup, warm is repeated current non-null integer values; observations are not a performance or capacity gate.",
            observations };
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        File.WriteAllText(output, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        Console.WriteLine("GENERATED_OPTIONAL_JOIN_WHEREIF_PROBE_PASS");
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
