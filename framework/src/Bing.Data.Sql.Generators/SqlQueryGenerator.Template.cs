using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Bing.Data.Sql.Generators;

public sealed partial class SqlQueryGenerator
{
    /// <summary>只优化完整且独占的 fluent 链，未知操作保留原来的逐调用生成路径。</summary>
    private static string GenerateTemplates(ImmutableArray<Call?> calls,
        Dictionary<InvocationExpressionSyntax, (Call Call, string Code)> generated, ref int nextCallId)
    {
        var descriptors = new StringBuilder();
        var id = 0;
        var bySyntax = calls.Where(call => call != null).ToDictionary(call => call!.Syntax, call => call!);
        foreach (var terminal in calls.Where(call => call != null).Select(call => call!))
        {
            if (terminal.Model.Compilation.GetTypeByMetadataName("Bing.Data.Sql.SqlGeneratedQueryTemplate") == null ||
                terminal.Method.Name is not ("ToSql" or "To" or "ToAsync" or "ToList" or "ToListAsync" or
                    "First" or "FirstAsync" or "FirstOrDefault" or "FirstOrDefaultAsync" or "Single" or
                    "SingleAsync" or "ToEntity" or "ToEntityAsync" or "Scalar" or "ScalarAsync" or "ToPage" or "ToPageAsync") ||
                terminal.Method.TypeArguments.Length > 1 ||
                terminal.Method.Parameters.Any(parameter => parameter.Name == "projectionPrototype") ||
                terminal.Method.Name != "ToSql" && !generated.ContainsKey(terminal.Syntax)) continue;
            var chain = new List<Call>();
            var cursor = terminal.Syntax;
            Call? root = null;
            while (cursor.Expression is MemberAccessExpressionSyntax member && member.Expression is InvocationExpressionSyntax receiver &&
                   bySyntax.TryGetValue(receiver, out var previous))
            {
                if (previous.Method.Name == "From") { root = previous; break; }
                chain.Add(previous);
                cursor = previous.Syntax;
            }
            if (root == null || !FreshRoot(root) || !chain.Any(call => call.Method.Name is "Where" or "WhereIf")) continue;
            chain.Reverse();
            // 连接仍在原调用点执行；运行时仅将受支持的单等值连接及关闭形状纳入模板。
            var hasJoin = chain.Any(call => call.Method.Name is "JoinIf" or "LeftJoinIf");
            if (hasJoin)
            {
                var supportedSuffix = chain.Count == 2 || chain.Count == 3 &&
                    chain[2].Method.Name == "Select" && chain[2].Method.TypeArguments.Length == 1 &&
                    root.Method.TypeArguments.Length == 1 &&
                    SymbolEqualityComparer.Default.Equals(root.Method.TypeArguments[0], chain[2].Method.TypeArguments[0]) &&
                    IsDirectMemberProjection(chain[2]);
                if (!supportedSuffix || chain[0].Method.Name is not ("JoinIf" or "LeftJoinIf") ||
                    (chain[1].Method.Name != "Where" && !IsOptionalDirectComparison(chain[1])) || terminal.Method.Name != "ToList" ||
                    root.Method.TypeArguments.Length != 1 || chain[0].Method.TypeArguments.Length != 2 ||
                    chain[1].Method.TypeArguments.Length != 2 || terminal.Method.TypeArguments.Length != 1 ||
                    !SymbolEqualityComparer.Default.Equals(root.Method.TypeArguments[0], chain[0].Method.TypeArguments[0]) ||
                    !SymbolEqualityComparer.Default.Equals(root.Method.TypeArguments[0], chain[1].Method.TypeArguments[0]) ||
                    !SymbolEqualityComparer.Default.Equals(root.Method.TypeArguments[0], terminal.Method.TypeArguments[0])) continue;
                chain.RemoveAt(0);
            }
            var operations = new List<string>();
            var replacements = new List<(Call Call, string Code)>();
            var templateName = "Template_" + id++;
            foreach (var call in chain)
            {
                string operation;
                string replacement;
                if (call.Method.Name == "SelectAll")
                {
                    // 仅对可完整识别的链生成拦截，其他 SelectAll 保持原来的调用路径。
                    operation = "new " + Prefix + "SqlGeneratedQueryTemplate.Operation(static (source, arguments) => { _ = source.SelectAll(); })";
                    replacement = Interceptor(call, nextCallId++, Prefix + "SqlGeneratedQueryTemplate.Apply(source, " +
                        templateName + ", " + operations.Count + ", global::System.Array.Empty<object>())");
                }
                else if (call.Method.Name is not ("Where" or "WhereIf" or "Select" or "ReplaceSelect" or "ExcludeSelect" or "GroupBy" or "OrderBy") ||
                    !generated.TryGetValue(call.Syntax, out var item) ||
                    !TryTemplateOperation(call, item.Code, templateName, operations.Count, out operation, out replacement)) break;
                operations.Add(operation);
                replacements.Add((call, replacement));
            }
            if (operations.Count != chain.Count) continue;
            descriptors.Append("private static readonly ").Append(Prefix).Append("SqlGeneratedQueryTemplate ")
                .Append(templateName).Append(" = new ").Append(Prefix).Append("SqlGeneratedQueryTemplate(new ")
                .Append(Prefix).Append("SqlGeneratedQueryTemplate.Operation[]{")
                .Append(string.Join(",\n", operations)).Append("}, ")
                .Append(chain.Any(call => call.Method.Name is "Select" or "ReplaceSelect" or "SelectAll") ? "true" : "false").AppendLine(");");
            foreach (var replacement in replacements) generated[replacement.Call.Syntax] = (replacement.Call, replacement.Code);
        }
        return descriptors.ToString();
    }

    // 连接后的条件先限定为直接单值比较；复合谓词继续走原桥接。
    private static bool IsOptionalDirectComparison(Call call)
    {
        if (call.Method.Name != "WhereIf" || call.Method.TypeArguments.Length != 2) return false;
        var predicateIndex = call.Method.Parameters.ToList().FindIndex(parameter => parameter.Name == "predicate");
        if (predicateIndex < 0) return false;
        var argument = call.Syntax.ArgumentList.Arguments.FirstOrDefault(item => item.NameColon?.Name.Identifier.ValueText == "predicate")
            ?? call.Syntax.ArgumentList.Arguments.ElementAtOrDefault(predicateIndex);
        var lambda = argument?.Expression as ParenthesizedLambdaExpressionSyntax;
        if (lambda == null || lambda.ParameterList.Parameters.Count != 2) return false;
        static ExpressionSyntax Unwrap(ExpressionSyntax expression)
        {
            while (expression is ParenthesizedExpressionSyntax parenthesized) expression = parenthesized.Expression;
            return expression;
        }
        if (lambda.Body is not ExpressionSyntax body || Unwrap(body) is not BinaryExpressionSyntax binary ||
            binary.Kind() is not (SyntaxKind.EqualsExpression or SyntaxKind.NotEqualsExpression or
                SyntaxKind.GreaterThanExpression or SyntaxKind.GreaterThanOrEqualExpression or
                SyntaxKind.LessThanExpression or SyntaxKind.LessThanOrEqualExpression)) return false;
        var source = lambda.ParameterList.Parameters[0].Identifier.ValueText;
        var value = lambda.ParameterList.Parameters[1].Identifier.ValueText;
        bool IsColumn(ExpressionSyntax expression) => Unwrap(expression) is MemberAccessExpressionSyntax
            { Expression: IdentifierNameSyntax owner } && owner.Identifier.ValueText == source;
        bool IsValue(ExpressionSyntax expression) => Unwrap(expression) is IdentifierNameSyntax identifier &&
            identifier.Identifier.ValueText == value;
        return IsColumn(binary.Left) && IsValue(binary.Right) || IsValue(binary.Left) && IsColumn(binary.Right);
    }

    private static bool IsDirectMemberProjection(Call call)
    {
        var lambda = call.Syntax.ArgumentList.Arguments.Select(argument => argument.Expression)
            .OfType<SimpleLambdaExpressionSyntax>().SingleOrDefault();
        return lambda?.Body is MemberAccessExpressionSyntax
            { Expression: IdentifierNameSyntax source } member &&
            source.Identifier.ValueText == lambda.Parameter.Identifier.ValueText &&
            call.Model.GetSymbolInfo(member).Symbol is IPropertySymbol;
    }

    private static bool FreshRoot(Call call)
    {
        if (call.Method.TypeArguments.Length != 1 || call.Syntax.Expression is not MemberAccessExpressionSyntax member) return false;
        // ISqlQuery.From 每次创建新查询；已有 SqlLambdaQuery 可能被调用方共享，不能延迟其修改。
        if (call.Model.GetTypeInfo(member.Expression).Type?.Name == "ISqlQuery") return true;
        return member.Expression is InvocationExpressionSyntax invocation &&
            call.Model.GetSymbolInfo(invocation).Symbol is IMethodSymbol method &&
            method.ContainingType.ToDisplayString() == "Bing.Data.Sql.SqlQueryRuntimeFactory" && method.Name == "CreateLambdaQuery";
    }

    private static bool TryTemplateOperation(Call call, string code, string templateName, int index,
        out string operation, out string replacement)
    {
        operation = replacement = string.Empty;
        var tree = CSharpSyntaxTree.ParseText("class C {" + code + "}");
        var method = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().SingleOrDefault();
        if (method == null) return false;
        ReturnStatementSyntax? generatedReturn = null;
        ExpressionSyntax? expression = method.ExpressionBody?.Expression;
        if (expression == null && method.Body is { Statements.Count: 2 } body &&
            body.Statements[0] is IfStatementSyntax && body.Statements[1] is ReturnStatementSyntax statement)
        {
            // 缓存字段可能在类型初始化期间为 null，保留原调用的回退分支。
            generatedReturn = statement;
            expression = statement.Expression;
        }
        if (expression == null) return false;
        // 闭包取值含嵌套桥接调用，保留原有路径后再识别单个模板操作。
        if (expression.ToString().Contains("ComparisonValue")) return false;
        var bridge = expression.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>()
            .SingleOrDefault(invocation => invocation.Expression is MemberAccessExpressionSyntax member &&
                member.Expression.ToString() == Prefix + "SqlGeneratedQueryBridge");
        if (bridge?.Expression is not MemberAccessExpressionSyntax access) return false;
        var name = access.Name.Identifier.ValueText;
        if (name is not ("Compare" or "OptionalCompare" or "Project" or "WherePredicate")) return false;
        // 一次调用只涉及一个来源；复杂谓词继续由原生成桥接处理。
        var expressionParameter = call.Method.Parameters.FirstOrDefault(parameter =>
            parameter.Type is INamedTypeSymbol type && type.Name == "Expression");
        if (expressionParameter?.Type is not INamedTypeSymbol expressionType ||
            expressionType.TypeArguments[0] is not INamedTypeSymbol function ||
            function.TypeArguments.Length != (name is "WherePredicate" ? 3 : 2)) return false;
        var arguments = call.Method.Parameters.Where(parameter => !SymbolEqualityComparer.Default.Equals(parameter, expressionParameter)).ToArray();
        var rewriter = new TemplateArguments(arguments);
        var replay = rewriter.Visit(expression)!.ToString();
        var replayParameters = "source, arguments";
        var valueIndex = Array.FindIndex(arguments, parameter => parameter.Name == "value");
        var conditionIndex = Array.FindIndex(arguments, parameter => parameter.Name == "condition");
        var value = "null";
        var comparison = "null";
        var comparisons = "null";
        if (name == "WherePredicate")
        {
            var args = bridge.ArgumentList.Arguments;
            // 已生成的 tuple 值槽只接受直接字段、内建数值转换及限定的集合类型。
            if (valueIndex < 0 || args.Count != 6 ||
                args[4].Expression is not MemberAccessExpressionSyntax predicateReference ||
                predicateReference.Name.Identifier.ValueText != "Predicate" ||
                predicateReference.Expression is not IdentifierNameSyntax descriptorName) return false;
            bool IsCollectionType(ITypeSymbol? type) => type is IArrayTypeSymbol array
                ? array.ElementType.SpecialType != SpecialType.System_Byte
                : type is INamedTypeSymbol named && named.OriginalDefinition.ToDisplayString() is
                    "System.Collections.Generic.List<T>" or "System.Collections.Generic.IEnumerable<T>";
            var tuple = arguments[valueIndex].Type as INamedTypeSymbol;
            var indexed = tuple?.IsTupleType == true &&
                tuple.TupleElements.All(element => element.Type.SpecialType == SpecialType.System_String ||
                    element.Type.IsValueType || IsCollectionType(element.Type)) &&
                args[5].Expression is ArrayCreationExpressionSyntax { Initializer: not null } &&
                SupportsIndexedTemplate(call.Model.Compilation);
            if (!indexed && (args[5].Expression is not IdentifierNameSyntax valueName || valueName.Identifier.ValueText != "value")) return false;
            var slotCount = indexed ? ((ArrayCreationExpressionSyntax)args[5].Expression).Initializer!.Expressions.Count : 0;
            var descriptor = tree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>()
                .SingleOrDefault(type => type.Identifier.ValueText == descriptorName.Identifier.ValueText);
            var predicate = descriptor?.DescendantNodes().OfType<VariableDeclaratorSyntax>()
                .SingleOrDefault(variable => variable.Identifier.ValueText == "Predicate")?.Initializer?.Value;
            var compoundComparisons = new List<string>();
            var collectionSlots = new List<int>();
            var scalarSlots = new List<int>();
            var hasNegatedCollection = false;
            var hasNegatedScalar = false;
            var hasNegatedGroup = false;
            ITypeSymbol? SlotType(int slot)
            {
                var node = ((ArrayCreationExpressionSyntax)args[5].Expression).Initializer!.Expressions[slot];
                while (node is CastExpressionSyntax cast) node = cast.Expression;
                if (node is not MemberAccessExpressionSyntax member || member.Expression is not IdentifierNameSyntax identifier ||
                    identifier.Identifier.ValueText != "value" || !member.Name.Identifier.ValueText.StartsWith("Item", StringComparison.Ordinal) ||
                    !int.TryParse(member.Name.Identifier.ValueText.Substring(4), out var item) || item < 1 || item > tuple!.TupleElements.Length)
                    return null;
                return tuple.TupleElements[item - 1].Type;
            }
            bool CollectComparisons(ExpressionSyntax node, bool underNot = false)
            {
                if (node is not InvocationExpressionSyntax invocation ||
                    invocation.Expression is not MemberAccessExpressionSyntax member ||
                    member.Expression.ToString() != Prefix + "SqlGeneratedPredicate") return false;
                var parts = invocation.ArgumentList.Arguments;
                if (member.Name.Identifier.ValueText is "And" or "Or")
                {
                    if (underNot) hasNegatedGroup = true;
                    return parts.Count == 2 && CollectComparisons(parts[0].Expression, underNot) &&
                        CollectComparisons(parts[1].Expression, underNot);
                }
                if (member.Name.Identifier.ValueText == "Not")
                    return parts.Count == 1 && CollectComparisons(parts[0].Expression, true);
                if (member.Name.Identifier.ValueText != "CompareParameter" || parts.Count != (indexed ? 3 : 2) ||
                    parts[1].Expression is not MemberAccessExpressionSyntax op ||
                    op.Expression.ToString() != "global::Bing.Operator" ||
                    op.Name.Identifier.ValueText is not ("Equal" or "NotEqual" or "Greater" or "GreaterEqual" or "Less" or "LessEqual" or "In")) return false;
                if (op.Name.Identifier.ValueText == "In" && !indexed) return false;
                if (underNot)
                {
                    if (op.Name.Identifier.ValueText == "In") hasNegatedCollection = true;
                    else hasNegatedScalar = true;
                }
                if (indexed)
                {
                    if (parts[2].Expression is not LiteralExpressionSyntax literal ||
                        literal.Token.Value is not int slot || slot < 0 || slot >= slotCount) return false;
                    (op.Name.Identifier.ValueText == "In" ? collectionSlots : scalarSlots).Add(slot);
                }
                compoundComparisons.Add(op.ToString());
                return true;
            }
            if (predicate is not InvocationExpressionSyntax predicateCall ||
                predicateCall.Expression is not MemberAccessExpressionSyntax predicateMethod ||
                predicateMethod.Expression.ToString() != Prefix + "SqlGeneratedPredicate") return false;
            if (indexed)
            {
                if (!CollectComparisons(predicate)) return false;
                // 整组取反仅开放两个直接集合条件；更复杂的组和标量取反继续走桥接。
                var negatedCollectionPair = predicateMethod.Name.Identifier.ValueText == "Not" &&
                    predicateCall.ArgumentList.Arguments.Count == 1 &&
                    predicateCall.ArgumentList.Arguments[0].Expression is InvocationExpressionSyntax group &&
                    group.Expression is MemberAccessExpressionSyntax groupMember &&
                    groupMember.Expression.ToString() == Prefix + "SqlGeneratedPredicate" &&
                    groupMember.Name.Identifier.ValueText is "And" or "Or" &&
                    group.ArgumentList.Arguments.Count == 2 &&
                    group.ArgumentList.Arguments.All(argument =>
                        argument.Expression is InvocationExpressionSyntax leaf &&
                        leaf.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "CompareParameter" }) &&
                    collectionSlots.Count == 2 && scalarSlots.Count == 0;
                if (collectionSlots.Count > 0 && ((hasNegatedGroup && !negatedCollectionPair) || hasNegatedScalar ||
                    collectionSlots.Any(slot => !IsCollectionType(SlotType(slot))) ||
                    scalarSlots.Any(slot => SlotType(slot) is not { } type || IsCollectionType(type)) ||
                    (collectionSlots.Count == 1 && ((scalarSlots.Count != 1 &&
                        !(scalarSlots.Count == 0 && hasNegatedCollection)) ||
                        !SupportsIndexedTemplate(call.Model.Compilation, true))) ||
                    (collectionSlots.Count > 1 && !SupportsIndexedTemplate(call.Model.Compilation, true, true)))) return false;
                rewriter = new TemplateArguments(arguments, true);
                value = "static arguments => (object)(" + rewriter.Visit(args[5].Expression) + ")";
                replay = rewriter.Visit(expression.ReplaceNode(args[5].Expression,
                    SyntaxFactory.IdentifierName("templateValues")))!.ToString();
                replayParameters = "source, arguments, templateValues";
                comparisons = "new global::Bing.Operator[]{" + string.Join(",", compoundComparisons) + "}";
                if (collectionSlots.Count > 0) comparisons += ", true";
                if (collectionSlots.Count > 1) comparisons += ", " + collectionSlots.Count;
                comparison = "static arguments => " + compoundComparisons[0];
            }
            else if (predicateMethod.Name.Identifier.ValueText == "CompareParameter" &&
                predicateCall.ArgumentList.Arguments.Count == 2 &&
                predicateCall.ArgumentList.Arguments[1].Expression is MemberAccessExpressionSyntax comparisonName &&
                comparisonName.Expression.ToString() == "global::Bing.Operator" &&
                comparisonName.Name.Identifier.ValueText is "Equal" or "NotEqual" or "Greater" or "GreaterEqual" or "Less" or "LessEqual" or "In")
            {
                value = "static arguments => (object)(" + rewriter.Visit(args[5].Expression) + ")";
                comparison = "static arguments => " + comparisonName;
            }
            else
            {
                var valueType = arguments[valueIndex].Type;
                if (valueType.SpecialType != SpecialType.System_String &&
                    (!valueType.IsValueType || valueType.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T) ||
                    !CollectComparisons(predicate)) return false;
                value = "static arguments => (object)(" + rewriter.Visit(args[5].Expression) + ")";
                comparisons = "new global::Bing.Operator[]{" + string.Join(",", compoundComparisons) + "}";
                comparison = "static arguments => " + compoundComparisons[0];
            }
        }
        else if (name is not "Project")
        {
            var args = bridge.ArgumentList.Arguments;
            // 列比较不创建值槽；标量和集合只读取静态常量或显式传入的值。
            if (args[args.Count - 3].Expression is not LiteralExpressionSyntax { RawKind: (int)SyntaxKind.NullLiteralExpression }) return false;
            value = "static arguments => (object)(" + rewriter.Visit(args[args.Count - 1].Expression) + ")";
            comparison = "static arguments => " + rewriter.Visit(args[args.Count - 2].Expression);
        }
        operation = "new " + Prefix + "SqlGeneratedQueryTemplate.Operation(static (" + replayParameters + ") => { _ = " + replay +
                "; }, " + value + ", " + comparison + ", " + valueIndex + ", " + conditionIndex + ", " + comparisons + ")";
        var apply = Prefix + "SqlGeneratedQueryTemplate.Apply(source, " + templateName + ", " + index +
            ", new object[]{" + string.Join(",", arguments.Select(parameter => "@" + parameter.Name)) + "})";
        var applyExpression = SyntaxFactory.ParseExpression(apply);
        var rewritten = generatedReturn == null
            ? method.WithExpressionBody(method.ExpressionBody!.WithExpression(applyExpression))
            : method.ReplaceNode(generatedReturn, generatedReturn.WithExpression(applyExpression));
        replacement = code.Replace(method.ToString(), rewritten.ToString());
        return true;
    }

    private static bool SupportsIndexedTemplate(Compilation compilation, bool collectionShape = false, bool multipleCollections = false)
    {
        var operation = compilation.GetTypeByMetadataName("Bing.Data.Sql.SqlGeneratedQueryTemplate+Operation");
        var source = compilation.GetTypeByMetadataName("Bing.Data.Sql.SqlLambdaQuery");
        var comparison = compilation.GetTypeByMetadataName("Bing.Operator");
        var action = compilation.GetTypeByMetadataName("System.Action`3");
        var function = compilation.GetTypeByMetadataName("System.Func`2");
        if (operation == null || source == null || comparison == null || action == null || function == null) return false;
        var value = compilation.GetSpecialType(SpecialType.System_Object);
        var values = compilation.CreateArrayTypeSymbol(value);
        bool Matches(ITypeSymbol type, INamedTypeSymbol definition, params ITypeSymbol[] parameters) =>
            type is INamedTypeSymbol named && SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, definition) &&
            named.TypeArguments.Length == parameters.Length && named.TypeArguments.Zip(parameters,
                (actual, expected) => SymbolEqualityComparer.Default.Equals(actual, expected)).All(equal => equal);
        return operation.InstanceConstructors.Any(constructor => constructor.DeclaredAccessibility == Accessibility.Public &&
            constructor.Parameters.Length == (multipleCollections ? 8 : collectionShape ? 7 : 6) &&
            Matches(constructor.Parameters[0].Type, action, source, values, value) &&
            Matches(constructor.Parameters[1].Type, function, values, value) &&
            Matches(constructor.Parameters[2].Type, function, values, comparison) &&
            constructor.Parameters[3].Type.SpecialType == SpecialType.System_Int32 &&
            constructor.Parameters[4].Type.SpecialType == SpecialType.System_Int32 &&
            SymbolEqualityComparer.Default.Equals(constructor.Parameters[5].Type, compilation.CreateArrayTypeSymbol(comparison)) &&
            (!collectionShape || constructor.Parameters[6].Type.SpecialType == SpecialType.System_Boolean) &&
            (!multipleCollections || constructor.Parameters[7].Type.SpecialType == SpecialType.System_Int32));
    }

    /// <summary>参数值与表达式树分离，缓存中的静态委托不捕获调用对象。</summary>
    private sealed class TemplateArguments : CSharpSyntaxRewriter
    {
        private readonly IParameterSymbol[] _parameters;
        private readonly bool _typedValue;
        internal TemplateArguments(IParameterSymbol[] parameters, bool typedValue = false)
        {
            _parameters = parameters;
            _typedValue = typedValue;
        }
        public override SyntaxNode? VisitIdentifierName(IdentifierNameSyntax node)
        {
            var index = Array.FindIndex(_parameters, parameter => parameter.Name == node.Identifier.ValueText);
            return index < 0 ? base.VisitIdentifierName(node) :
                SyntaxFactory.ParseExpression("((" + (_parameters[index].Name == "value" && !_typedValue ? "object" : TypeName(_parameters[index].Type)) +
                    ")arguments[" + index + "])").WithTriviaFrom(node);
        }
    }
}
