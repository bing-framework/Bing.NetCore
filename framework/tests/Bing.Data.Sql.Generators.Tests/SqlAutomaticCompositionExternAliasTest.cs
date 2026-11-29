using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Bing.Data.Sql.Generators.Tests;

public sealed partial class SqlQueryGeneratorTest
{
    /// <summary>仅通过 extern alias 引用的结果类型不应使固定组合查询生成不可编译的代码。</summary>
    [Theory]
    [InlineData("With", "resultLib::Aliased.Row")]
    [InlineData("Union", "resultLib::Aliased.Row")]
    [InlineData("UnionAll", "resultLib::Aliased.Row")]
    [InlineData("With", "resultLib::Aliased.Row[]")]
    [InlineData("Union", "resultLib::Aliased.Row[]")]
    [InlineData("UnionAll", "resultLib::Aliased.Row[]")]
    [InlineData("With", "List<resultLib::Aliased.Row>")]
    [InlineData("Union", "List<resultLib::Aliased.Row>")]
    [InlineData("UnionAll", "List<resultLib::Aliased.Row>")]
    public void AutomaticComposition_AliasOnlyResult_PreservesCompilation(string operation, string resultType)
    {
        var resultLibrary = CSharpCompilation.Create("AliasOnlyResultLibrary",
            new[] { CSharpSyntaxTree.ParseText("namespace Aliased { public sealed class Row { public int Id { get; set; } } }") },
            CreateMetadataReferences(), new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var libraryBytes = new MemoryStream();
        var libraryEmit = resultLibrary.Emit(libraryBytes);
        Assert.True(libraryEmit.Success, "RESULT LIBRARY: " + string.Join("\n", libraryEmit.Diagnostics));
        var aliasReference = MetadataReference.CreateFromImage(libraryBytes.ToArray(),
            new MetadataReferenceProperties(aliases: ImmutableArray.Create("resultLib")));
        var references = CreateMetadataReferences().Add(aliasReference);
        var composition = operation == "With" ? "With(\"selected\", " : operation + "(";
        var source = $$"""
            extern alias resultLib;
            using System.Collections.Generic;
            using Bing.Data.Sql;
            using Bing.Data.Sql.Builders;
            public static class AliasOnlyCompositionConsumer {
                public static List<{{resultType}}> Execute(ISqlQueryPlanExecutor executor, int left, int right) =>
                    SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                        .Select("s.Id").From("items", "s").Where("s.Id", left, Bing.Operator.GreaterEqual)
                        .{{composition}}SqlQueryRuntimeFactory.CreateQuery(executor, new SqliteBuilder())
                            .Select("s.Id").From("items", "s").Where("s.Id", right, Bing.Operator.GreaterEqual))
                        .ToList<{{resultType}}>();
            }
            """;

        var original = CSharpCompilation.Create("AliasOnlyCompositionConsumer",
            new[] { CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview)) },
            references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var originalBytes = new MemoryStream();
        var originalEmit = original.Emit(originalBytes);
        Assert.True(originalEmit.Success, "ORIGINAL COMPILATION: " + string.Join("\n", originalEmit.Diagnostics));

        // 无法用 global:: 引用的结果类型必须安全回退。
        var generated = RunGenerator(source, metadataReferences: references);
        AssertNoCompilationErrors(generated);
        Assert.DoesNotContain("SqlGeneratedCompositionTemplate", generated.GeneratedSource, StringComparison.Ordinal);
    }
}
