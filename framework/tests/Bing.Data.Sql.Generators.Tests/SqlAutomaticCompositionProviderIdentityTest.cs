#nullable enable
using System.Reflection;
using System.Collections.Immutable;
using Bing.Data.Sql;
using Bing.Data.Sql.Builders.Params;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Bing.Data.Sql.Generators.Tests;

public sealed partial class SqlQueryGeneratorTest
{
    /// <summary>同名不同版本程序集可经别名合法引用；身份不唯一时任何 Builder 都不能进入组合缓存。</summary>
    [Theory]
    [InlineData("With", false)]
    [InlineData("Union", false)]
    [InlineData("UnionAll", false)]
    [InlineData("With", true)]
    [InlineData("Union", true)]
    [InlineData("UnionAll", true)]
    public void AutomaticComposition_DuplicateAssemblyNames_FallBackWithoutGeneratorFailure(string operation, bool useImposter)
    {
        var references = CreateMetadataReferences();
        var sqlitePath = typeof(Bing.Data.Sql.Builders.SqliteBuilder).Assembly.Location;
        var fakeReferences = references.Select(reference =>
            string.Equals(reference.Display, sqlitePath, StringComparison.OrdinalIgnoreCase)
                ? reference.WithAliases(ImmutableArray.Create("official")) : reference).ToImmutableArray();
        const string fakeSource = """
            extern alias official;
            [assembly: System.Reflection.AssemblyVersion("99.0.0.0")]
            namespace Bing.Data.Sql.Builders {
                public class SqliteBuilder : official::Bing.Data.Sql.Builders.SqliteBuilder { }
            }
            """;
        var fakeCompilation = CSharpCompilation.Create("Bing.Dapper.Sqlite",
            new[] { CSharpSyntaxTree.ParseText(fakeSource) }, fakeReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
                .WithCryptoPublicKey(ImmutableArray.CreateRange(typeof(object).Assembly.GetName().GetPublicKey()!))
                .WithPublicSign(true));
        using var image = new MemoryStream();
        var emit = fakeCompilation.Emit(image);
        Assert.True(emit.Success, string.Join(Environment.NewLine, emit.Diagnostics));
        references = references.Add(MetadataReference.CreateFromImage(image.ToArray(),
            new MetadataReferenceProperties(aliases: ImmutableArray.Create("imposter"))));

        var probe = CSharpCompilation.Create("IdentityProbe", references: references);
        Assert.Equal(2, probe.SourceModule.ReferencedAssemblySymbols.Count(assembly => assembly.Identity.Name == "Bing.Dapper.Sqlite"));
        var from = operation == "With" ? "selected" : "items";
        var composition = operation == "With" ? "With(\"selected\", " : operation + "(";
        var builder = useImposter ? "imposter::Bing.Data.Sql.Builders.SqliteBuilder" : "Bing.Data.Sql.Builders.SqliteBuilder";
        var source = $$"""
            extern alias imposter;
            using Bing.Data.Sql;
            public static class Consumer {
                public static System.Collections.Generic.List<long> Execute(ISqlQueryPlanExecutor executor, int a, int b) =>
                    SqlQueryRuntimeFactory.CreateQuery(executor, new {{builder}}())
                        .Select("s.Id").From("{{from}}", "s").Where("s.Id", a, Bing.Operator.GreaterEqual)
                        .{{composition}}SqlQueryRuntimeFactory.CreateQuery(executor, new {{builder}}())
                            .Select("s.Id").From("items", "s").Where("s.Id", b, Bing.Operator.GreaterEqual))
                        .ToList<long>();
            }
            """;
        var result = RunGenerator(source, metadataReferences: references);
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Id == "CS8785");
        AssertNoCompilationErrors(result);
        Assert.DoesNotContain("SqlGeneratedCompositionTemplate", result.GeneratedSource, StringComparison.Ordinal);
    }

    /// <summary>消费方同名 Builder 可以改变 SQL，不能复用默认 Provider 的结构。</summary>
    [Theory]
    [InlineData("With")]
    [InlineData("Union")]
    [InlineData("UnionAll")]
    public void AutomaticComposition_ConsumerNamedSqliteBuilder_FallsBack(string operation)
    {
        var from = operation == "With" ? "selected" : "items";
        var composition = operation == "With" ? "With(\"selected\", " : operation + "(";
        var source = $$"""
            using System.Text;
            using Bing.Data.Sql;
            using Bing.Data.Sql.Builders;
            using Bing.Data.Sql.Builders.Core;
            using Bing.Data.Sql.Builders.Params;
            namespace Bing.Data.Sql.Builders {
                public class SqliteBuilder : SqlBuilderBase {
                    public static bool Alternate;
                    public SqliteBuilder() : this(null) { }
                    private SqliteBuilder(IParameterManager p) : base(SqliteSqlProvider.Instance, SqlBuilderServices.CreateDefault(), p) { }
                    protected override SqlBuilderBase CreateBuilder(IParameterManager p) => new SqliteBuilder(p);
                    protected override void AppendFrom(StringBuilder text) {
                        base.AppendFrom(text);
                        if (Alternate) text.Replace("`items`", "`other_items`");
                    }
                }
            }
            public static class ProviderConsumer {
                public static System.Collections.Generic.List<long> Execute(ISqlQueryPlanExecutor executor, int outer, int inner) =>
                    SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                        .Select("s.Id").From("{{from}}", "s").Where("s.Id", outer, Bing.Operator.GreaterEqual)
                        .{{composition}}SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                            .Select("s.Id").From("items", "s").Where("s.Id", inner, Bing.Operator.GreaterEqual))
                        .ToList<long>();
                public static System.Collections.Generic.List<long> Reference(ISqlQueryPlanExecutor executor, int outer, int inner) {
                    var branch = SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                        .Select("s.Id").From("items", "s").Where("s.Id", inner, Bing.Operator.GreaterEqual);
                    return SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                        .Select("s.Id").From("{{from}}", "s").Where("s.Id", outer, Bing.Operator.GreaterEqual)
                        .{{composition}}branch).ToList<long>();
                }
            }
            """;
        var generated = RunGenerator(source);
        AssertNoCompilationErrors(generated);
        Assert.DoesNotContain("SqlGeneratedCompositionTemplate", generated.GeneratedSource, StringComparison.Ordinal);
        var assembly = LoadGeneratedAssembly(generated);
        var builder = assembly.GetType("Bing.Data.Sql.Builders.SqliteBuilder")!;
        var execute = assembly.GetType("ProviderConsumer")!.GetMethod("Execute")!;
        var reference = assembly.GetType("ProviderConsumer")!.GetMethod("Reference")!;
        var executor = DispatchProxy.Create<ISqlQueryPlanExecutor, CtePlanExecutor>();
        var capture = (CtePlanExecutor)executor;
        execute.Invoke(null, new object[] { executor, 2, 3 });
        var firstPlan = Assert.IsType<SqlQueryPlan>(capture.Plan);
        var first = firstPlan.CommandText;
        Assert.Equal(new[] { ("@_p_0", (object)2), ("@_p_1", (object)3) },
            Assert.IsAssignableFrom<IEnumerable<SqlParam>>(firstPlan.Parameters).Select(p => (p.Name, p.Value)).ToArray());
        reference.Invoke(null, new object[] { executor, 2, 3 });
        Assert.Equal(Assert.IsType<SqlQueryPlan>(capture.Plan).CommandText, first);
        builder.GetField("Alternate")!.SetValue(null, true);
        execute.Invoke(null, new object[] { executor, 4, 1 });
        var secondPlan = Assert.IsType<SqlQueryPlan>(capture.Plan);
        var second = secondPlan.CommandText;
        Assert.Equal(new[] { ("@_p_0", (object)4), ("@_p_1", (object)1) },
            Assert.IsAssignableFrom<IEnumerable<SqlParam>>(secondPlan.Parameters).Select(p => (p.Name, p.Value)).ToArray());
        reference.Invoke(null, new object[] { executor, 4, 1 });
        Assert.Equal(Assert.IsType<SqlQueryPlan>(capture.Plan).CommandText, second);
        Assert.NotEqual(first, second);
        Assert.NotSame(first, second);
    }
}
