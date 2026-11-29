using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Bing.Data.Enums;
using Bing.Data.Sql;
using Bing.Data.Sql.Builders;
using Bing.Data.Sql.Builders.Core;
using Bing.Data.Sql.Builders.Params;

namespace Bing.Data.Sql.Benchmarks;

/// <summary>对照多条件与较大集合的绑定快照，记录本机耗时和分配。</summary>
internal static class SqlGeneratedManyPredicatesProbe
{
    private const int Warmup = 100;
    private const int Iterations = 250;
    private const int Repetitions = 3;
    private static readonly Type[] Types = { typeof(SqlGeneratedQueryTemplateBenchmarks.Row) };
    private static readonly string[] Names = { "r" };
    private static readonly SqlGeneratedColumn Id = new(0, nameof(SqlGeneratedQueryTemplateBenchmarks.Row.Id), null, typeof(int));
    private static readonly SqlGeneratedColumn[] Projection = { Id };

    internal static int Run(string output)
    {
        var results = new List<object>();
        var countComparison = new List<object>();
        foreach (var (conditionCount, collectionLength) in new[] { (1, 1), (8, 32), (32, 128) })
        {
            var scenario = new Scenario(conditionCount, collectionLength);
            scenario.Validate();
            results.Add(new { conditionCount, collectionLength, path = "StaticBridge", samples = Measure(scenario.BridgeSnapshot) });
            results.Add(new { conditionCount, collectionLength, path = "QueryTemplate", samples = Measure(scenario.TemplateSnapshot) });

            var manager = (IAdvancedParameterManager)new SqliteBuilder().ParameterManager;
            for (var index = 0; index < collectionLength; index++) manager.Add("p" + index, index);
            int DirectCount()
            {
                var total = 0;
                for (var index = 0; index < conditionCount; index++) total += manager.Count;
                return total;
            }
            int CopiedCount()
            {
                var total = 0;
                for (var index = 0; index < conditionCount; index++) total += manager.GetSqlParams().Count;
                return total;
            }
            if (DirectCount() != CopiedCount()) throw new InvalidOperationException("参数计数对照不一致。");
            countComparison.Add(new { conditionCount, collectionLength, path = "Count", samples = Measure(DirectCount) });
            countComparison.Add(new { conditionCount, collectionLength, path = "GetSqlParamsCount", samples = Measure(CopiedCount) });
        }

        var report = new
        {
            probe = "GeneratedManyPredicatesAllocationProbe-v1",
            runtime = RuntimeInformation.FrameworkDescription,
            architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            warmup = Warmup,
            iterations = Iterations,
            repetitions = Repetitions,
            elapsedMeasure = "Elapsed ns/op; local observation including probe loop overhead, not a capacity gate.",
            results,
            countComparison
        };
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        File.WriteAllText(output,
            JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase }),
            new UTF8Encoding(false));
        Console.WriteLine("GENERATED_MANY_PREDICATES_PROBE_PASS");
        return 0;
    }

    private static Samples Measure<T>(Func<T> operation)
    {
        for (var index = 0; index < Warmup; index++) operation();
        var allocations = new double[Repetitions];
        var elapsed = new double[Repetitions];
        for (var sample = 0; sample < Repetitions; sample++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            var started = Stopwatch.GetTimestamp();
            T last = default;
            for (var index = 0; index < Iterations; index++) last = operation();
            var ticks = Stopwatch.GetTimestamp() - started;
            allocations[sample] = (GC.GetAllocatedBytesForCurrentThread() - before) / (double)Iterations;
            elapsed[sample] = ticks * (1_000_000_000d / Stopwatch.Frequency) / Iterations;
            GC.KeepAlive(last);
        }
        return new Samples(allocations, elapsed);
    }

    private sealed record Samples(double[] AllocatedBytesPerOperation, double[] ElapsedNanosecondsPerOperation);

    private sealed class Scenario
    {
        private readonly int _conditionCount;
        private readonly int _collectionLength;
        private readonly SqlBuilderServices _services = SqlBuilderServices.CreateDefault();
        private readonly ISqlQueryPlanExecutor _executor = DispatchProxy.Create<ISqlQueryPlanExecutor, NoOpExecutor>();
        private readonly SqlGeneratedQueryTemplate _template;
        private int _request;

        internal Scenario(int conditionCount, int collectionLength)
        {
            _conditionCount = conditionCount;
            _collectionLength = collectionLength;
            var operations = new List<SqlGeneratedQueryTemplate.Operation>();
            operations.Add(new SqlGeneratedQueryTemplate.Operation(
                static (query, arguments) => SqlGeneratedQueryBridge.Compare(query, false, Types, Names, null,
                    Id, null, Operator.In, arguments[0]),
                static arguments => arguments[0], static _ => Operator.In, valueArgument: 0));
            for (var index = 0; index < conditionCount; index++)
                operations.Add(new SqlGeneratedQueryTemplate.Operation(
                    static (query, arguments) => SqlGeneratedQueryBridge.Compare(query, false, Types, Names, null,
                        Id, null, Operator.GreaterEqual, arguments[0]),
                    static arguments => arguments[0], static _ => Operator.GreaterEqual, valueArgument: 0));
            operations.Add(new SqlGeneratedQueryTemplate.Operation(
                static (query, _) => SqlGeneratedQueryBridge.Project(query, "Select", Types, Names, null, Projection)));
            _template = new SqlGeneratedQueryTemplate(operations.ToArray());
        }

        internal void Validate()
        {
            var values = CreateValues();
            var bridge = CreateBridgeQuery(values);
            var query = CreateTemplateQuery(values);
            var bridgeSnapshot = SqlBuilderRuntimeBridge.CreateExecutionSnapshot(bridge.GetBuilder());
            var snapshot = Snapshot(query);
            var expectedSql = "Select `r`.`Id` \r\nFrom `AutoTemplateRows` As `r` \r\nWhere `r`.`Id` In (" +
                string.Join(",", Enumerable.Range(0, _collectionLength).Select(index => "@_p_" + index)) + ") And " +
                string.Join(" And ", Enumerable.Range(_collectionLength, _conditionCount).Select(index => "`r`.`Id`>=@_p_" + index));
            if (bridgeSnapshot.Sql != expectedSql || snapshot.Sql != expectedSql || bridge.ToSql() != expectedSql || query.ToSql() != expectedSql)
                throw new InvalidOperationException("多条件探针的完整 SQL 不一致。");
            ValidateParameters(bridgeSnapshot, values);
            ValidateParameters(snapshot, values);

            var nextValues = CreateValues();
            var next = Snapshot(CreateTemplateQuery(nextValues));
            if (!ReferenceEquals(snapshot.Sql, next.Sql))
                throw new InvalidOperationException("多条件探针没有复用结构 SQL。");
            ValidateParameters(next, nextValues);
        }

        internal SqlBuilderExecutionSnapshot BridgeSnapshot() =>
            SqlBuilderRuntimeBridge.CreateExecutionSnapshot(CreateBridgeQuery(CreateValues()).GetBuilder());

        internal SqlBuilderExecutionSnapshot TemplateSnapshot() => Snapshot(CreateTemplateQuery(CreateValues()));

        private SqlLambdaQuery CreateBridgeQuery(Values values)
        {
            var query = CreateQuery();
            SqlGeneratedQueryBridge.Compare(query, false, Types, Names, null, Id, null, Operator.In, values.Ids);
            for (var index = 0; index < _conditionCount; index++)
                SqlGeneratedQueryBridge.Compare(query, false, Types, Names, null, Id, null, Operator.GreaterEqual, values.Minimum + index);
            SqlGeneratedQueryBridge.Project(query, "Select", Types, Names, null, Projection);
            return query;
        }

        private SqlLambdaQuery CreateTemplateQuery(Values values)
        {
            var query = CreateQuery();
            SqlGeneratedQueryTemplate.Apply(query, _template, 0, new object[] { values.Ids });
            for (var index = 0; index < _conditionCount; index++)
                SqlGeneratedQueryTemplate.Apply(query, _template, index + 1, new object[] { values.Minimum + index });
            SqlGeneratedQueryTemplate.Apply(query, _template, _conditionCount + 1, Array.Empty<object>());
            return query;
        }

        private SqlLambdaQuery CreateQuery() => SqlQueryRuntimeFactory.CreateLambdaQuery(_executor, new SqliteBuilder(_services))
            .From<SqlGeneratedQueryTemplateBenchmarks.Row>("r");

        private Values CreateValues()
        {
            var minimum = ++_request;
            return new Values(minimum, Enumerable.Range(minimum + _conditionCount, _collectionLength).ToArray());
        }

        private void ValidateParameters(SqlBuilderExecutionSnapshot snapshot, Values values)
        {
            var parameters = snapshot.Parameters.ToArray();
            if (parameters.Length != _conditionCount + _collectionLength)
                throw new InvalidOperationException("多条件探针的参数数量不一致。");
            for (var index = 0; index < parameters.Length; index++)
            {
                var expected = index < _collectionLength ? values.Ids[index] : values.Minimum + index - _collectionLength;
                if (parameters[index].Name != "@_p_" + index || !Equals(parameters[index].Value, expected))
                    throw new InvalidOperationException("多条件探针的参数值不一致。");
            }
        }

        private static SqlBuilderExecutionSnapshot Snapshot(SqlLambdaQuery query)
        {
            if (!query.GeneratedCore.TemplateState.TryPrepare(typeof(void), out var snapshot, out _))
                throw new InvalidOperationException("多条件探针没有生成绑定快照。");
            return snapshot;
        }
    }

    private sealed record Values(int Minimum, int[] Ids);

    private class NoOpExecutor : DispatchProxy
    {
        protected override object Invoke(MethodInfo targetMethod, object[] args) =>
            targetMethod.ReturnType.IsValueType ? Activator.CreateInstance(targetMethod.ReturnType) : null;
    }
}
