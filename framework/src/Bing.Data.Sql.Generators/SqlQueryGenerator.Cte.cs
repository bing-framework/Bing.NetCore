using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Bing.Data.Sql.Generators;

public sealed partial class SqlQueryGenerator
{
    // 首版只接受两条完整、独占的 SQLite 字符串查询链；其他形式保留原调用。
    private static string? GenerateFixedCte(Call terminal, int id)
    {
        var model = terminal.Model;
        if (model.Compilation.GetTypeByMetadataName("Bing.Data.Sql.SqlGeneratedCompositionTemplate") == null ||
            terminal.Method.Parameters.Length != 0 || terminal.Method.TypeArguments.Length != 1 ||
            !ResultTypeAccessible(terminal.Method.TypeArguments[0]) ||
            terminal.Syntax.Expression is not MemberAccessExpressionSyntax { Expression: InvocationExpressionSyntax tail }) return null;
        var composition = tail;
        var hasFinalOrder = false;
        // 仅组合后的固定排序可共享结构；动态排序继续走原查询路径。
        if (Method(tail, "OrderBy", "Extensions") && tail.ArgumentList.Arguments.Count == 1 &&
            tail.ArgumentList.Arguments[0].NameColon == null && ConstantString(tail.ArgumentList.Arguments[0].Expression) &&
            tail.Expression is MemberAccessExpressionSyntax { Expression: InvocationExpressionSyntax orderedComposition })
        {
            composition = orderedComposition;
            hasFinalOrder = true;
        }
        if (composition.ArgumentList.Arguments.Any(argument => argument.NameColon != null) ||
            composition.Expression is not MemberAccessExpressionSyntax { Expression: InvocationExpressionSyntax root } ||
            !Query(root)) return null;
        InvocationExpressionSyntax branch;
        if (!hasFinalOrder && Method(composition, "With", "Extensions") && composition.ArgumentList.Arguments.Count == 2 &&
            ConstantString(composition.ArgumentList.Arguments[0].Expression) &&
            composition.ArgumentList.Arguments[1].Expression is InvocationExpressionSyntax cteBranch)
            branch = cteBranch;
        else if ((Method(composition, "Union", "Extensions") || Method(composition, "UnionAll", "Extensions")) &&
            composition.ArgumentList.Arguments.Count == 1 &&
            composition.ArgumentList.Arguments[0].Expression is InvocationExpressionSyntax unionBranch)
        {
            branch = unionBranch;
            if (Method(branch, "OrderBy", "Extensions") && branch.ArgumentList.Arguments.Count == 1 &&
                branch.ArgumentList.Arguments[0].NameColon == null && ConstantString(branch.ArgumentList.Arguments[0].Expression) &&
                branch.Expression is MemberAccessExpressionSyntax { Expression: InvocationExpressionSyntax ordered })
                branch = ordered;
        }
        else return null;
        if (!Query(branch)) return null;
        try
        {
            var resultType = TypeName(terminal.Method.TypeArguments[0]);
            return "private static readonly " + Prefix + "SqlGeneratedCompositionTemplate Cte_" + id +
                " = new " + Prefix + "SqlGeneratedCompositionTemplate();\n" +
                InterceptionLocation(terminal) + "\ninternal static global::System.Collections.Generic.List<" + resultType + "> Call_" + id +
                "(this " + Prefix + "SqlFluentQuery source) => " + Prefix +
                "SqlGeneratedCompositionTemplate.ToList<" + resultType + ">(source, Cte_" + id + ", typeof(global::Bing.Data.Sql.Builders.SqliteBuilder));";
        }
        catch (System.NotSupportedException) { return null; }

        bool ResultTypeAccessible(ITypeSymbol type) => type switch
        {
            IArrayTypeSymbol array => ResultTypeAccessible(array.ElementType),
            INamedTypeSymbol named => !named.IsAnonymousType && !named.IsFileLocal && !named.IsUnboundGenericType &&
                model.Compilation.IsSymbolAccessibleWithin(named, model.Compilation.Assembly) &&
                SymbolEqualityComparer.Default.Equals(named.OriginalDefinition,
                    model.Compilation.GetTypeByMetadataName(MetadataName(named.OriginalDefinition))) &&
                (named.ContainingType == null || ResultTypeAccessible(named.ContainingType)) &&
                named.TypeArguments.All(ResultTypeAccessible),
            _ => false
        };
        // 生成文件使用 global::，别名专用或名称冲突的类型不能安全写入签名。
        string MetadataName(INamedTypeSymbol type) => type.ContainingType != null
            ? MetadataName(type.ContainingType) + "+" + type.MetadataName
            : (type.ContainingNamespace.IsGlobalNamespace ? "" : type.ContainingNamespace.ToDisplayString() + ".") + type.MetadataName;
        bool Method(InvocationExpressionSyntax syntax, string name, string owner)
        {
            if (model.GetSymbolInfo(syntax).Symbol is not IMethodSymbol method) return false;
            method = method.ReducedFrom ?? method;
            return method.Name == name && method.ContainingType.Name == owner &&
                SymbolEqualityComparer.Default.Equals(method.ContainingAssembly,
                    model.Compilation.GetTypeByMetadataName("Bing.Data.Sql.SqlFluentQuery")?.ContainingAssembly);
        }
        bool ConstantString(ExpressionSyntax expression) =>
            model.GetConstantValue(expression) is { HasValue: true, Value: string };
        // 同名程序集身份不唯一时不能安全确定默认 Provider，保留原调用。
        INamedTypeSymbol? SqliteBuilderType()
        {
            var matches = model.Compilation.SourceModule.ReferencedAssemblySymbols
                .Where(assembly => assembly.Identity.Name == "Bing.Dapper.Sqlite").Take(2).ToArray();
            return matches.Length == 1 ? matches[0].GetTypeByMetadataName("Bing.Data.Sql.Builders.SqliteBuilder") : null;
        }
        bool Query(InvocationExpressionSyntax where)
        {
            if (!Method(where, "Where", "WhereClauseExtensions") || where.ArgumentList.Arguments.Count is not (2 or 3) ||
                where.ArgumentList.Arguments.Any(argument => argument.NameColon != null) ||
                !ConstantString(where.ArgumentList.Arguments[0].Expression) ||
                model.GetTypeInfo(where.ArgumentList.Arguments[1].Expression).Type?.SpecialType != SpecialType.System_Int32 ||
                where.ArgumentList.Arguments.Count == 3 && !model.GetConstantValue(where.ArgumentList.Arguments[2].Expression).HasValue ||
                where.Expression is not MemberAccessExpressionSyntax { Expression: InvocationExpressionSyntax from } ||
                !Method(from, "From", "Extensions") || from.ArgumentList.Arguments.Count is not (1 or 2) ||
                from.ArgumentList.Arguments.Any(argument => argument.NameColon != null) ||
                from.ArgumentList.Arguments.Any(argument => !ConstantString(argument.Expression)) ||
                from.Expression is not MemberAccessExpressionSyntax { Expression: InvocationExpressionSyntax select } ||
                !Method(select, "Select", "SelectClauseExtensions") || select.ArgumentList.Arguments.Count != 1 ||
                select.ArgumentList.Arguments.Any(argument => argument.NameColon != null) ||
                !ConstantString(select.ArgumentList.Arguments[0].Expression) ||
                select.Expression is not MemberAccessExpressionSyntax { Expression: InvocationExpressionSyntax create } ||
                create.ArgumentList.Arguments.Count != 2 ||
                create.ArgumentList.Arguments.Any(argument => argument.NameColon != null) ||
                model.GetSymbolInfo(create).Symbol is not IMethodSymbol factory || factory.Name != "CreateQuery" ||
                factory.ContainingType.ToDisplayString() != "Bing.Data.Sql.SqlQueryRuntimeFactory" ||
                !SymbolEqualityComparer.Default.Equals(factory.ContainingAssembly,
                    model.Compilation.GetTypeByMetadataName("Bing.Data.Sql.SqlFluentQuery")?.ContainingAssembly) ||
                create.ArgumentList.Arguments[1].Expression is not ObjectCreationExpressionSyntax builder ||
                builder.ArgumentList?.Arguments.Count != 0 || builder.Initializer != null ||
                !SymbolEqualityComparer.Default.Equals(model.GetTypeInfo(builder).Type,
                    SqliteBuilderType()) ||
                !SymbolEqualityComparer.Default.Equals(model.GetTypeInfo(builder).Type,
                    model.Compilation.GetTypeByMetadataName("Bing.Data.Sql.Builders.SqliteBuilder"))) return false;
            return true;
        }
    }
}
