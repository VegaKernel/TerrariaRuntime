using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace SourceSoaMigrationAudit;

// Read-only semantic inventory of the locally prepared native source. It does
// not edit game code or infer that a reference operation may be deleted.
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class TileAuditAnalyzer : DiagnosticAnalyzer
{
    private static readonly DiagnosticDescriptor NewTile = Rule("TRSOA001", "Tile construction");
    private static readonly DiagnosticDescriptor SlotAssignment = Rule("TRSOA002", "Tile slot assignment");
    private static readonly DiagnosticDescriptor Null = Rule("TRSOA003", "Tile null semantics");
    private static readonly DiagnosticDescriptor Clone = Rule("TRSOA004", "Tile clone");
    private static readonly DiagnosticDescriptor Copy = Rule("TRSOA005", "Tile copy");
    private static readonly DiagnosticDescriptor Identity = Rule("TRSOA006", "Tile reference identity");
    private static readonly DiagnosticDescriptor Retained = Rule("TRSOA007", "Retained tile field or property");
    private static readonly DiagnosticDescriptor Return = Rule("TRSOA008", "Tile-returning method");
    private static readonly DiagnosticDescriptor SafeLookup = Rule("TRSOA009", "Framing safe lookup consumer");
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        [NewTile, SlotAssignment, Null, Clone, Copy, Identity, Retained, Return, SafeLookup];

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterSyntaxNodeAction(Construction, SyntaxKind.ObjectCreationExpression, SyntaxKind.ImplicitObjectCreationExpression);
        context.RegisterSyntaxNodeAction(Assignment, SyntaxKind.SimpleAssignmentExpression);
        context.RegisterSyntaxNodeAction(Comparison, SyntaxKind.EqualsExpression, SyntaxKind.NotEqualsExpression);
        context.RegisterSyntaxNodeAction(Pattern, SyntaxKind.IsPatternExpression);
        context.RegisterSyntaxNodeAction(Invoke, SyntaxKind.InvocationExpression);
        context.RegisterSyntaxNodeAction(Field, SyntaxKind.FieldDeclaration);
        context.RegisterSyntaxNodeAction(Property, SyntaxKind.PropertyDeclaration);
        context.RegisterSyntaxNodeAction(ReturnValue, SyntaxKind.ReturnStatement, SyntaxKind.ArrowExpressionClause);
    }

    private static DiagnosticDescriptor Rule(string id, string title) =>
        new(id, title, "{0}", "SoaMigrationInventory", DiagnosticSeverity.Warning, true);

    private static bool IsTile(ITypeSymbol? type) =>
        type?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) == "global::Terraria.Tile";

    private static bool ContainsTile(ITypeSymbol? type) => IsTile(type) ||
        type is IArrayTypeSymbol array && ContainsTile(array.ElementType) ||
        type is INamedTypeSymbol named && named.TypeArguments.Any(ContainsTile);

    private static bool TileExpression(SyntaxNodeAnalysisContext ctx, ExpressionSyntax node) =>
        IsTile(ctx.SemanticModel.GetTypeInfo(node, ctx.CancellationToken).Type);

    private static void Report(SyntaxNodeAnalysisContext ctx, DiagnosticDescriptor descriptor, SyntaxNode syntax, string category) =>
        ctx.ReportDiagnostic(Diagnostic.Create(descriptor, syntax.GetLocation(), category));

    private static string SlotKind(SyntaxNodeAnalysisContext ctx, ElementAccessExpressionSyntax slot)
    {
        var storage = ctx.SemanticModel.GetTypeInfo(slot.Expression, ctx.CancellationToken).Type;
        if (storage is INamedTypeSymbol named &&
            named.OriginalDefinition.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat).StartsWith("global::TerrariaRuntime.ICollection<", StringComparison.Ordinal))
            return "canonical-provider";
        return storage is IArrayTypeSymbol ? "tile-array" : "other-tile-indexer";
    }

    private static void Construction(SyntaxNodeAnalysisContext ctx)
    {
        var expression = (ExpressionSyntax)ctx.Node;
        if (!TileExpression(ctx, expression)) return;
        string category = expression.Parent switch
        {
            AssignmentExpressionSyntax { Left: ElementAccessExpressionSyntax slot } when TileExpression(ctx, slot)
                => SlotKind(ctx, slot) + "-new",
            EqualsValueClauseSyntax => "local-or-field-new",
            ReturnStatementSyntax or ArrowExpressionClauseSyntax => "returned-new",
            ArgumentSyntax => "argument-new",
            _ => "other-new"
        };
        Report(ctx, NewTile, expression, category);
    }

    private static void Assignment(SyntaxNodeAnalysisContext ctx)
    {
        var assignment = (AssignmentExpressionSyntax)ctx.Node;
        if (assignment.Left is not ElementAccessExpressionSyntax slot || !TileExpression(ctx, slot)) return;
        string value = assignment.Right switch
        {
            LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.NullLiteralExpression) => "null",
            ObjectCreationExpressionSyntax or ImplicitObjectCreationExpressionSyntax => "new-object",
            ElementAccessExpressionSyntax other when TileExpression(ctx, other) => "other-slot",
            IdentifierNameSyntax local => LocalSource(ctx, local),
            _ => "reference-or-expression"
        };
        Report(ctx, SlotAssignment, assignment, SlotKind(ctx, slot) + ":" + value);
    }

    private static string LocalSource(SyntaxNodeAnalysisContext ctx, IdentifierNameSyntax name)
    {
        if (ctx.SemanticModel.GetSymbolInfo(name, ctx.CancellationToken).Symbol is not ILocalSymbol local)
            return "field-or-other-reference";
        // This is the declaration origin, not proof that later assignments
        // did not alter the local. Such sites still need control-flow review.
        var declaration = local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(ctx.CancellationToken)
            as VariableDeclaratorSyntax;
        return declaration?.Initializer?.Value switch
        {
            ObjectCreationExpressionSyntax or ImplicitObjectCreationExpressionSyntax => "local-new-initializer",
            ElementAccessExpressionSyntax slot when TileExpression(ctx, slot) => "local-" + SlotKind(ctx, slot) + "-initializer",
            _ => "local-reference-or-expression"
        };
    }

    private static void Comparison(SyntaxNodeAnalysisContext ctx)
    {
        var binary = (BinaryExpressionSyntax)ctx.Node;
        bool left = TileExpression(ctx, binary.Left), right = TileExpression(ctx, binary.Right);
        if (left && binary.Right.IsKind(SyntaxKind.NullLiteralExpression) ||
            right && binary.Left.IsKind(SyntaxKind.NullLiteralExpression))
            Report(ctx, Null, binary, "comparison-" + binary.OperatorToken.Text);
        else if (left && right)
            Report(ctx, Identity, binary, "tile-reference-comparison-" + binary.OperatorToken.Text);
    }

    private static void Pattern(SyntaxNodeAnalysisContext ctx)
    {
        var pattern = (IsPatternExpressionSyntax)ctx.Node;
        if (TileExpression(ctx, pattern.Expression) &&
            pattern.Pattern.DescendantNodesAndSelf().Any(n => n.IsKind(SyntaxKind.NullLiteralExpression)))
            Report(ctx, Null, pattern, "null-pattern");
    }

    private static void Invoke(SyntaxNodeAnalysisContext ctx)
    {
        var invoke = (InvocationExpressionSyntax)ctx.Node;
        if (ctx.SemanticModel.GetSymbolInfo(invoke, ctx.CancellationToken).Symbol is not IMethodSymbol method) return;
        if (method.Name == "GetTileSafely" && method.ContainingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) == "global::Terraria.Framing")
            Report(ctx, SafeLookup, invoke, SafeLookupConsumer(ctx, invoke));
        if (IsTile(method.ContainingType))
        {
            if (method.Name == "Clone") Report(ctx, Clone, invoke, "detached-object-clone");
            else if (method.Name == "CopyFrom") Report(ctx, Copy, invoke, "copy-into-existing-tile");
        }
        else if (method.Name == "ReferenceEquals" && invoke.ArgumentList.Arguments.Any(a => TileExpression(ctx, a.Expression)))
            Report(ctx, Identity, invoke, "ReferenceEquals");
    }

    private static string SafeLookupConsumer(SyntaxNodeAnalysisContext ctx, InvocationExpressionSyntax call)
    {
        if (call.Parent is MemberAccessExpressionSyntax member && member.Expression == call)
            return MemberUse(ctx, member) switch
            {
                Usage.Read => "direct-read",
                Usage.Mutate => "direct-write-or-mutating-method",
                _ => "direct-member-unknown"
            };
        if (call.Parent is EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax variable } &&
            ctx.SemanticModel.GetDeclaredSymbol(variable, ctx.CancellationToken) is ILocalSymbol local)
        {
            // Conservative lexical-use classification on the actual Roslyn
            // local symbol, not a claim of interprocedural purity.
            var scope = variable.Ancestors().OfType<BlockSyntax>().FirstOrDefault();
            if (scope is null) return "local-unknown";
            bool read = false, mutate = false, escape = false;
            var uses = new List<IdentifierNameSyntax>();
            foreach (var identifier in scope.DescendantNodes().OfType<IdentifierNameSyntax>())
            {
                if (!SymbolEqualityComparer.Default.Equals(ctx.SemanticModel.GetSymbolInfo(identifier, ctx.CancellationToken).Symbol, local))
                    continue;
                uses.Add(identifier);
                Usage usage = identifier.Parent is MemberAccessExpressionSyntax access && access.Expression == identifier
                    ? MemberUse(ctx, access)
                    : identifier.Parent is BinaryExpressionSyntax binary &&
                        (binary.IsKind(SyntaxKind.EqualsExpression) || binary.IsKind(SyntaxKind.NotEqualsExpression)) &&
                        (binary.Left.IsKind(SyntaxKind.NullLiteralExpression) || binary.Right.IsKind(SyntaxKind.NullLiteralExpression))
                        ? Usage.Read
                        : Usage.Unknown;
                read |= usage == Usage.Read;
                mutate |= usage == Usage.Mutate;
                escape |= usage == Usage.Unknown;
            }
            if (mutate) return escape ? "local-mutating-and-escaped" : "local-mutating";
            if (escape) return "local-escaped-or-reassigned";
            return read ? SnapshotSafe(variable, scope, uses) ? "local-read-only-immediate" : "local-read-only-may-observe-later-state" : "local-unused";
        }
        return call.Parent switch
        {
            AssignmentExpressionSyntax => "assigned-existing-local-or-field",
            ArgumentSyntax => "passed-to-other-method",
            ReturnStatementSyntax or ArrowExpressionClauseSyntax => "returned-or-expression-body",
            ExpressionStatementSyntax => "discarded-initialization-side-effect",
            _ => "other-consumer"
        };
    }

    private static bool SnapshotSafe(VariableDeclaratorSyntax variable, BlockSyntax scope, List<IdentifierNameSyntax> uses)
    {
        // A detached snapshot cannot observe a later mutation through another
        // alias. Be conservative: no intervening calls, assignments, increments
        // or asynchronous/nested-function boundary before the last use, except
        // the already classified read-only calls on this exact local.
        int start = variable.Span.End;
        int end = uses.Max(u => u.Span.End);
        var readCalls = uses.Select(u => u.Parent).OfType<MemberAccessExpressionSyntax>()
            .Select(m => m.Parent).OfType<InvocationExpressionSyntax>().ToHashSet();
        foreach (SyntaxNode node in scope.DescendantNodes())
        {
            if (node.SpanStart < start || node.SpanStart >= end) continue;
            if (node is InvocationExpressionSyntax call && !readCalls.Contains(call) ||
                node is AssignmentExpressionSyntax ||
                node is AwaitExpressionSyntax or YieldStatementSyntax or LambdaExpressionSyntax or LocalFunctionStatementSyntax ||
                node is PrefixUnaryExpressionSyntax p && (p.IsKind(SyntaxKind.PreIncrementExpression) || p.IsKind(SyntaxKind.PreDecrementExpression)) ||
                node is PostfixUnaryExpressionSyntax post && (post.IsKind(SyntaxKind.PostIncrementExpression) || post.IsKind(SyntaxKind.PostDecrementExpression)))
                return false;
        }
        return true;
    }

    private static Usage MemberUse(SyntaxNodeAnalysisContext ctx, MemberAccessExpressionSyntax member)
    {
        if (member.Parent is AssignmentExpressionSyntax assignment && assignment.Left == member ||
            member.Parent is PrefixUnaryExpressionSyntax pre && (pre.IsKind(SyntaxKind.PreIncrementExpression) || pre.IsKind(SyntaxKind.PreDecrementExpression)) ||
            member.Parent is PostfixUnaryExpressionSyntax post && (post.IsKind(SyntaxKind.PostIncrementExpression) || post.IsKind(SyntaxKind.PostDecrementExpression)) ||
            member.Parent is ArgumentSyntax arg && arg.RefKindKeyword.RawKind != 0)
            return Usage.Mutate;
        if (member.Parent is InvocationExpressionSyntax invocation && invocation.Expression == member)
        {
            if (ctx.SemanticModel.GetSymbolInfo(invocation, ctx.CancellationToken).Symbol is not IMethodSymbol method)
                return Usage.Unknown;
            if (method.Parameters.Length == 0 && method.Name is
                "active" or "nactive" or "inActive" or "halfBrick" or "slope" or
                "liquidType" or "color" or "wallColor" or "wallFrameX" or "wallFrameY" or
                "frameNumber" or "wallFrameNumber" or "wire" or "wire2" or "wire3" or "wire4" or
                "actuator" or "invisibleBlock" or "invisibleWall" or "fullbrightBlock" or "fullbrightWall" or
                "blockType" or "lava" or "honey" or "shimmer")
                return Usage.Read;
            return method.ReturnsVoid ? Usage.Mutate : Usage.Unknown;
        }
        return ctx.SemanticModel.GetSymbolInfo(member, ctx.CancellationToken).Symbol is IFieldSymbol or IPropertySymbol
            ? Usage.Read : Usage.Unknown;
    }

    private enum Usage { Read, Mutate, Unknown }

    private static void Field(SyntaxNodeAnalysisContext ctx)
    {
        var declaration = (FieldDeclarationSyntax)ctx.Node;
        var type = ctx.SemanticModel.GetTypeInfo(declaration.Declaration.Type, ctx.CancellationToken).Type;
        if (ContainsTile(type)) Report(ctx, Retained, declaration, "tile-field-or-array");
    }

    private static void Property(SyntaxNodeAnalysisContext ctx)
    {
        var declaration = (PropertyDeclarationSyntax)ctx.Node;
        var type = ctx.SemanticModel.GetTypeInfo(declaration.Type, ctx.CancellationToken).Type;
        if (ContainsTile(type)) Report(ctx, Retained, declaration, "tile-property-or-array");
    }

    private static void ReturnValue(SyntaxNodeAnalysisContext ctx)
    {
        ExpressionSyntax? expression = ctx.Node switch
        {
            ReturnStatementSyntax statement => statement.Expression,
            ArrowExpressionClauseSyntax arrow => arrow.Expression,
            _ => null
        };
        if (expression is null || !TileExpression(ctx, expression)) return;
        Report(ctx, Return, expression, "returned-tile-reference");
    }
}
