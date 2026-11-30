using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Bing.Data.Sql;
using Bing.Data.Sql.Builders;
using Bing.Data.Sql.Builders.Core;
using Bing.Data.Sql.Builders.Params;

namespace Bing.Data.Sql.Benchmarks;

/// <summary>固定规模的 Builder 资源探测。不是正式性能门槛，达到固定次数即停止。</summary>
internal static class SqlBuilderStateProbe
{
    internal static int Run(string output)
    {
        const int batch = 32, warmups = 2, samples = 5, renderIterations = 100;
        var results = new List<object>();
        foreach (var shape in new[]
                 {
                     "simple", "cte-union-depth6", "fragment-cte-union", "dynamic-filter-page", "cte-wide-1", "cte-wide-8",
                     "cte-wide-32", "cte-wide-128"
                 })
        {
            var expected = Build(shape);
            var candidate = Build(shape);
            var baseline = (SqlBuilderBase)expected.Clone();
            baseline.Where("Probe", 9);
            using (var checkpoint = candidate.BeginMutationCheckpoint())
            {
                if (checkpoint == null) throw new InvalidOperationException("Probe must exercise the built-in checkpoint.");
                candidate.Where("Probe", 9);
                checkpoint.Complete();
            }
            if (baseline.ToSql() != candidate.ToSql() ||
                !baseline.GetParams().SequenceEqual(candidate.GetParams()))
                throw new InvalidOperationException("SQL/parameter pairs differ.");

            foreach (var mode in new[] { "full-tree-clone", "clause-checkpoint" })
            {
                for (var sample = -warmups; sample < samples; sample++)
                {
                    var inputs = Enumerable.Range(0, batch).Select(_ => Build(shape)).ToArray();
                    CountedChild.Clones = 0;
                    var allocated = GC.GetAllocatedBytesForCurrentThread();
                    var timer = Stopwatch.StartNew();
                    foreach (var source in inputs)
                    {
                        if (mode == "full-tree-clone")
                            ((SqlBuilderBase)source.Clone()).Where("Probe", 9);
                        else
                        {
                            using var checkpoint = source.BeginMutationCheckpoint();
                            source.Where("Probe", 9);
                            checkpoint.Complete();
                        }
                    }
                    timer.Stop();
                    allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
                    if (sample >= 0) results.Add(new
                    {
                        shape, operation = "draft-mutation", mode, sample, operations = batch,
                        nsPerOperation = timer.Elapsed.TotalNanoseconds / batch,
                        bytesPerOperation = (double)allocated / batch,
                        // 子树 Clone 为实际覆写计数；根 Clone 是此探测显式执行的调用。
                        rootCloneCalls = mode == "full-tree-clone" ? batch : 0,
                        childCloneCalls = CountedChild.Clones
                    });
                }
            }
            var render = Build(shape);
            var first = render.ToSql();
            for (var sample = -warmups; sample < samples; sample++)
            {
                CountedChild.Clones = 0;
                var allocated = GC.GetAllocatedBytesForCurrentThread();
                var timer = Stopwatch.StartNew();
                for (var iteration = 0; iteration < renderIterations; iteration++)
                    if (render.ToSql() != first) throw new InvalidOperationException("Unstable render.");
                timer.Stop();
                allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
                if (sample >= 0) results.Add(new
                {
                    shape, operation = "repeat-render", mode = "current", sample, operations = renderIterations,
                    nsPerOperation = timer.Elapsed.TotalNanoseconds / renderIterations,
                    bytesPerOperation = (double)allocated / renderIterations,
                    childCloneCalls = CountedChild.Clones,
                    sqlCharacters = first.Length, parameterCount = render.GetParams().Count
                });
            }
        }
        ProbeFragmentMerges(results, warmups, samples);
        ProbeNestedBuilders(results, warmups, samples);
        File.WriteAllText(output, JsonSerializer.Serialize(new
        {
            workload = "SqlBuilderStateProbe-v1", framework = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
            warmups, samples, batch, renderIterations,
            comparison = "Same-candidate old full-tree strategy vs clause checkpoint; not a historical binary baseline",
            results
        }, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        return 0;
    }

    /// <summary>记录嵌套 Builder 合并和模板冻结的每次分配，分别测量有键与无键情况。</summary>
    private static void ProbeNestedBuilders(List<object> results, int warmups, int samples)
    {
        const int iterations = 1000;
        foreach (var keyed in new[] { false, true })
        {
            var key = new SqlParameterKey("request", "id");
            var fragment = new SqlQueryFragment("SELECT @id AS value", new[] { new SqlParam("id", 7) });
            if (keyed) fragment = fragment.WithParameterKey("id", key);
            var child = new SqliteBuilder().Select("*").From(fragment, "leaf");
            for (var sample = -warmups; sample < samples; sample++)
            {
                var allocated = GC.GetAllocatedBytesForCurrentThread();
                var timer = Stopwatch.StartNew();
                for (var iteration = 0; iteration < iterations; iteration++)
                {
                    var template = new SqliteBuilder().Select("*").From(child, "outer").ToTemplate();
                    if (template.Sql != "Select * \r\nFrom (Select * \r\nFrom (SELECT @id AS value) As `leaf`) As `outer`" ||
                        template.Slots.Count != 1 || template.Slots[0] != (keyed ? key : new SqlParameterKey("id")))
                        throw new InvalidOperationException("Nested builder template differs.");
                }
                timer.Stop();
                allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
                if (sample >= 0) results.Add(new
                {
                    shape = keyed ? "keyed-nested-builder" : "nested-builder",
                    operation = "nested-builder-template", mode = "current", sample, operations = iterations,
                    nsPerOperation = timer.Elapsed.TotalNanoseconds / iterations,
                    bytesPerOperation = (double)allocated / iterations
                });
            }
        }
    }

    /// <summary>测量冻结片段合并时的常见名称和发生冲突时的开销。</summary>
    private static void ProbeFragmentMerges(List<object> results, int warmups, int samples)
    {
        const int iterations = 1000;
        var fragment = new SqlQueryFragment("SELECT @id AS value", new[] { new SqlParam("@id", 7) });
        foreach (var scenario in new[] { "fragment-no-collision", "fragment-collision", "keyed-fragment" })
        {
            var collision = scenario == "fragment-collision";
            var input = scenario == "keyed-fragment"
                ? fragment.WithParameterKey("id", new SqlParameterKey("request", "id")) : fragment;
            for (var sample = -warmups; sample < samples; sample++)
            {
                var allocated = GC.GetAllocatedBytesForCurrentThread();
                var timer = Stopwatch.StartNew();
                for (var iteration = 0; iteration < iterations; iteration++)
                {
                    var builder = new SqliteBuilder();
                    if (collision) builder.AddParam("id", 100);
                    builder.Select("*").From(input, "items");
                    if (builder.GetParams().Count != (collision ? 2 : 1))
                        throw new InvalidOperationException("Fragment merge parameter count differs.");
                }
                timer.Stop();
                allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
                if (sample >= 0) results.Add(new
                {
                    shape = scenario,
                    operation = "fragment-merge", mode = "current", sample, operations = iterations,
                    nsPerOperation = timer.Elapsed.TotalNanoseconds / iterations,
                    bytesPerOperation = (double)allocated / iterations
                });
            }
        }
        ProbeFragmentTemplates(results, warmups, samples);
    }

    /// <summary>分别记录普通与逻辑键片段冻结为模板的分配，不作为历史版本对照。</summary>
    private static void ProbeFragmentTemplates(List<object> results, int warmups, int samples)
    {
        const int iterations = 1000;
        foreach (var keyed in new[] { false, true })
        {
            var fragment = new SqlQueryFragment("SELECT @id AS value", new[] { new SqlParam("id", 7) });
            if (keyed) fragment = fragment.WithParameterKey("id", new SqlParameterKey("request", "id"));
            var builder = new SqliteBuilder().Select("*").From(fragment, "items");
            for (var sample = -warmups; sample < samples; sample++)
            {
                var allocated = GC.GetAllocatedBytesForCurrentThread();
                var timer = Stopwatch.StartNew();
                for (var iteration = 0; iteration < iterations; iteration++)
                {
                    var template = builder.ToTemplate();
                    if (template.Sql != "Select * \r\nFrom (SELECT @id AS value) As `items`" ||
                        template.Slots.Count != 1)
                        throw new InvalidOperationException("Fragment template differs.");
                }
                timer.Stop();
                allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
                if (sample >= 0) results.Add(new
                {
                    shape = keyed ? "keyed-fragment" : "fragment-no-collision",
                    operation = "fragment-template", mode = "current", sample, operations = iterations,
                    nsPerOperation = timer.Elapsed.TotalNanoseconds / iterations,
                    bytesPerOperation = (double)allocated / iterations
                });
            }
        }
    }

    /// <summary>观察排序联合在桥接及生成组合模板下的同语义计划分配，不执行数据库 I/O。</summary>
    internal static int RunOrderedUnionTemplateProbe(string output)
    {
        const int warmup = 512, iterations = 1000, repetitions = 3;
        var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, OrderedUnionExecutor>();
        var capture = (OrderedUnionExecutor)executor;

        SqlQueryPlan Execute(bool all, SqlGeneratedCompositionTemplate template, int left, int right)
        {
            var query = SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                .Select("s.Id").From("items", "s").Where("s.Id", left, Bing.Operator.GreaterEqual);
            var child = SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                .Select("s.Id").From("items", "s").Where("s.Id", right, Bing.Operator.GreaterEqual);
            if (all) query.UnionAll(child); else query.Union(child);
            query.OrderBy("Id Desc");
            if (template == null) query.ToList<long>();
            else SqlGeneratedCompositionTemplate.ToList<long>(query, template, typeof(SqliteBuilder));
            return capture.Plan;
        }

        // 两种路径先触发 JIT；冷态仅指新组合模板的第一次使用。
        foreach (var all in new[] { false, true })
        foreach (var shared in new[] { false, true })
        {
            var jitTemplate = new SqlGeneratedCompositionTemplate();
            Execute(all, null, 2, shared ? 2 : 3);
            Execute(all, jitTemplate, 2, shared ? 2 : 3);
            Execute(all, jitTemplate, 4, shared ? 4 : 1);
        }

        var cases = new List<object>();
        foreach (var all in new[] { false, true })
        foreach (var shared in new[] { false, true })
        {
            var template = new SqlGeneratedCompositionTemplate();
            var before = GC.GetAllocatedBytesForCurrentThread();
            var bridge = Execute(all, null, 2, shared ? 2 : 3);
            var bridgeCold = GC.GetAllocatedBytesForCurrentThread() - before;
            before = GC.GetAllocatedBytesForCurrentThread();
            var cold = Execute(all, template, 2, shared ? 2 : 3);
            var templateCold = GC.GetAllocatedBytesForCurrentThread() - before;
            var bridgeHot = Execute(all, null, 4, shared ? 4 : 1);
            var hot = Execute(all, template, 4, shared ? 4 : 1);
            var nl = Environment.NewLine;
            var expected = "Select `s`.`Id` " + nl + "From `items` As `s` " + nl +
                "Where `s`.`Id`>=@_p_0 " + nl + (all ? "Union All" : "Union") + " " + nl +
                "Select `s`.`Id` " + nl + "From `items` As `s` " + nl +
                "Where `s`.`Id`>=" + (shared ? "@_p_0" : "@_p_1") + " " + nl + "Order By `Id` Desc";
            bool ParametersMatch(SqlQueryPlan plan, int left, int right)
            {
                var parameters = ((IEnumerable<SqlParam>)plan.Parameters).ToArray();
                return parameters.Length == (shared ? 1 : 2) && parameters[0].Name == "@_p_0" &&
                    parameters[0].Value is int first && first == left && (shared ||
                    parameters[1].Name == "@_p_1" && parameters[1].Value is int second && second == right);
            }
            if (bridge.CommandText != expected || cold.CommandText != expected || bridgeHot.CommandText != expected ||
                hot.CommandText != expected || !ReferenceEquals(cold.CommandText, hot.CommandText) ||
                !ParametersMatch(bridge, 2, shared ? 2 : 3) || !ParametersMatch(cold, 2, shared ? 2 : 3) ||
                !ParametersMatch(bridgeHot, 4, shared ? 4 : 1) || !ParametersMatch(hot, 4, shared ? 4 : 1))
                throw new InvalidOperationException("排序联合模板与桥接的完整 SQL、参数或结构复用不一致。");

            double[] Warm(bool useTemplate)
            {
                for (var i = 0; i < warmup; i++) Execute(all, useTemplate ? template : null, 2 + i % 2, shared ? 2 + i % 2 : 3 + i % 2);
                var bytes = new double[repetitions];
                for (var sample = 0; sample < repetitions; sample++)
                {
                    var start = GC.GetAllocatedBytesForCurrentThread();
                    for (var i = 0; i < iterations; i++)
                        Execute(all, useTemplate ? template : null, 2 + i % 2, shared ? 2 + i % 2 : 3 + i % 2);
                    bytes[sample] = (GC.GetAllocatedBytesForCurrentThread() - start) / (double)iterations;
                }
                return bytes;
            }
            cases.Add(new { operation = all ? "UnionAll" : "Union", layout = shared ? "shared" : "independent",
                cold = new { bridgeBytes = bridgeCold, templateBytes = templateCold },
                warm = new { bridgeBytesPerOperation = Warm(false), templateBytesPerOperation = Warm(true) } });
        }
        var report = new { probe = "OrderedUnionTemplateProbe-v1", runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
            architecture = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(), warmup, iterations, repetitions,
            correctness = new { sqlAndParametersMatch = true, templateReused = true }, cases,
            note = "No database I/O, parameter binding or row reading. Both paths build the same query and use a capture-only DispatchProxy; the template path calls the generated terminal helper directly. Cold is the first request with a fresh template after JIT, excluding construction of the template itself; warm uses a reused template. These observations are not a performance or capacity gate." };
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        File.WriteAllText(output, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        Console.WriteLine("ORDERED_UNION_TEMPLATE_PROBE_PASS");
        return 0;
    }

    private class OrderedUnionExecutor : DispatchProxy
    {
        internal SqlQueryPlan Plan { get; private set; }
        protected override object Invoke(MethodInfo method, object[] args)
        {
            if (method.Name != "ToList" || args[0] is not SqlQueryPlan plan) throw new NotSupportedException(method.Name);
            Plan = plan;
            return new List<long>();
        }
    }

    private static SqliteBuilder Build(string shape)
    {
        var services = shape == "dynamic-filter-page" || shape.StartsWith("cte-wide-", StringComparison.Ordinal)
            ? new SqlBuilderServices(filters: new ISqlFilter[]
            {
                shape.StartsWith("cte-wide-", StringComparison.Ordinal) ? new SnapshotFilter() : new ProbeFilter()
            }) : null;
        var root = new SqliteBuilder(services);
        if (shape == "dynamic-filter-page") root.Select<ProbeRow>(row => row.Id).From<ProbeRow>("r").Where("Enabled", true);
        else root.Select("Id").From("Rows").Where("Enabled", true);
        if (shape == "cte-union-depth6")
        {
            root.With("nested", Nested(6));
            root.Union(Nested(0));
            root.UnionAll(Nested(0));
        }
        if (shape == "fragment-cte-union")
        {
            root.With("fragment_cte", new SqlQueryFragment("SELECT @id AS Id", new[] { new SqlParam("id", 7) }));
            root.UnionAll(new SqlQueryFragment("SELECT @id AS Id", new[] { new SqlParam("id", 9) }));
        }
        if (shape.StartsWith("cte-wide-", StringComparison.Ordinal))
        {
            var width = int.Parse(shape.AsSpan("cte-wide-".Length));
            for (var index = 0; index < width; index++)
                root.With("wide" + index.ToString("D3"), Nested(0));
        }
        if (shape == "dynamic-filter-page") root.OrderBy("Id").Page(new Bing.Data.Pager(2, 20));
        return root;
    }

    private static CountedChild Nested(int depth)
    {
        var child = new CountedChild();
        child.Select("Id").From("Rows").Where("Depth", depth);
        if (depth != 0) child.With("level" + depth, Nested(depth - 1));
        return child;
    }

    /// <summary>仅测量可扩展子树边界的真实 Clone 次数，不修改生产热路径。</summary>
    private sealed class CountedChild : SqliteBuilder
    {
        internal static int Clones;
        public override ISqlBuilder Clone() { Clones++; return base.Clone(); }
        protected override SqlBuilderBase CreateBuilder(IParameterManager parameters) => new CountedChild();
    }

    private sealed class ProbeFilter : ISqlFilter
    {
        public void Filter(SqlFilterContext context)
        {
            foreach (var source in context.Sources)
                context.AddPredicate(source, context.GetColumn(source, nameof(ProbeRow.Tenant)), 7);
        }
    }

    private sealed class SnapshotFilter : ISqlFilter
    {
        public void Filter(SqlFilterContext context) { }
    }

    private sealed class ProbeRow { public int Id { get; set; } public int Tenant { get; set; } }
}
