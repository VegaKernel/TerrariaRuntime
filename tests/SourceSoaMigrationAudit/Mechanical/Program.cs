using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

if (args.Length != 2)
    throw new ArgumentException("Usage: Mechanical <local migration candidate directory> <compiler log>");
string rootPath = Path.GetFullPath(args[0]);
if (!Directory.Exists(rootPath)) throw new DirectoryNotFoundException(rootPath);
string prefix = rootPath.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
var regex = new Regex(@"^(.*?\.cs)\((\d+),(\d+)\):\s+error\s+(CS0019|CS0037|CS0200|CS0023):");
var sites = new HashSet<Site>();
foreach (string line in File.ReadLines(args[1]))
{
    Match m = regex.Match(line);
    if (!m.Success) continue;
    if (!line.Contains(m.Groups[4].Value == "CS0200" ? "TileMap" : "Tile", StringComparison.Ordinal)) continue;
    string path = Path.GetFullPath(m.Groups[1].Value);
    if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        throw new InvalidDataException("Diagnostic source is outside the supplied local candidate.");
    sites.Add(new(path, int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value), m.Groups[4].Value));
}

int nullCompare = 0, nullValue = 0, guardedNew = 0, guardedLocal = 0, conditional = 0, files = 0;
foreach (var file in sites.GroupBy(s => s.Path))
{
    string content = File.ReadAllText(file.Key);
    var text = SourceText.From(content, Encoding.UTF8);
    var syntax = CSharpSyntaxTree.ParseText(text,
        new CSharpParseOptions(LanguageVersion.CSharp12, preprocessorSymbols: ["NET11_0_OR_GREATER", "NET11_0", "NETCOREAPP"]));
    var tree = syntax.GetRoot();
    var edits = new Dictionary<TextSpan, string>();

    foreach (Site site in file)
    {
        int position = text.Lines[site.Line - 1].Start + site.Column - 1;
        SyntaxToken token = tree.FindToken(position);
        if (site.Code == "CS0019")
        {
            var comparison = token.Parent?.AncestorsAndSelf().OfType<BinaryExpressionSyntax>()
                .FirstOrDefault(b => NullOperand(b) is not null);
            if (comparison is null) continue;
            ExpressionSyntax operand = NullOperand(comparison)!;
            string replacement = (comparison.IsKind(SyntaxKind.EqualsExpression) ? "!" : "") +
                "(" + operand.ToString() + ").IsValid";
            if (edits.TryAdd(comparison.Span, replacement)) nullCompare++;
        }
        else if (site.Code == "CS0037")
        {
            var literal = token.Parent?.AncestorsAndSelf().OfType<LiteralExpressionSyntax>()
                .FirstOrDefault(n => n.IsKind(SyntaxKind.NullLiteralExpression));
            if (literal is not null && edits.TryAdd(literal.Span, "default(global::Terraria.Tile)")) nullValue++;
        }
        else if (site.Code == "CS0023")
        {
            var access = token.Parent?.AncestorsAndSelf().OfType<ConditionalAccessExpressionSyntax>().FirstOrDefault();
            if (access?.WhenNotNull is not MemberBindingExpressionSyntax member) continue;
            if (access.Expression is IdentifierNameSyntax local &&
                member.Name.Identifier.ValueText == "frameY" &&
                access.Parent is BinaryExpressionSyntax coalesce && coalesce.IsKind(SyntaxKind.CoalesceExpression))
            {
                if (edits.TryAdd(coalesce.Span, $"({local}.IsValid ? (int){local}{member} : {coalesce.Right})"))
                    conditional++;
            }
            else if (access.Expression is InvocationExpressionSyntax call &&
                call.Expression is IdentifierNameSyntax method && method.Identifier.ValueText == "GetFloorTile" &&
                member.Name.Identifier.ValueText == "type" &&
                access.Ancestors().OfType<ReturnStatementSyntax>().FirstOrDefault() is { Expression: { } returned } &&
                access.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault()?.Identifier.ValueText == "GetFloorTileType")
            {
                // Evaluate the original method exactly once, preserving the
                // -1 missing-floor sentinel rather than a shared fake tile.
                if (edits.TryAdd(returned.Span, $"{call} is var floor && floor.IsValid ? floor.type : -1"))
                    conditional++;
            }
        }
        else
        {
            var assignment = token.Parent?.AncestorsAndSelf().OfType<AssignmentExpressionSyntax>()
                .FirstOrDefault(a => a.Left is ElementAccessExpressionSyntax);
            if (assignment?.Left is not ElementAccessExpressionSyntax slot ||
                assignment.Parent is not ExpressionStatementSyntax statement)
                continue;

            // Convert only the first statement of an exact same-slot null
            // guard. An unguarded replacement might detach an old retained alias.
            IfStatementSyntax? directGuard = FirstStatementGuard(statement);
            if (IsEmptyTile(assignment.Right) && directGuard is not null &&
                GuardMatches(directGuard.Condition, slot))
            {
                if (edits.TryAdd(assignment.Span, Initialize(slot))) guardedNew++;
                continue;
            }

            // A local declared from the same slot, then assigned a new empty
            // tile under that exact null guard, is the other provably local
            // initialization. Require adjacent declaration and consecutive
            // assignments, without intervening native action.
            if (assignment.Right is not IdentifierNameSyntax local ||
                statement.Parent is not BlockSyntax block || block.Parent is not IfStatementSyntax guard ||
                guard.Statement != block || block.Statements.Count < 2 || block.Statements[1] != statement ||
                block.Statements[0] is not ExpressionStatementSyntax { Expression: AssignmentExpressionSyntax initial } ||
                initial.Left is not IdentifierNameSyntax assignedLocal ||
                assignedLocal.Identifier.ValueText != local.Identifier.ValueText || !IsEmptyTile(initial.Right) ||
                !(GuardMatches(guard.Condition, local) || GuardMatches(guard.Condition, slot)) || guard.Parent is not BlockSyntax outer)
                continue;
            int guardIndex = outer.Statements.IndexOf(guard);
            if (guardIndex < 1) continue;
            SyntaxNode? previousSource = outer.Statements[guardIndex - 1] switch
            {
                LocalDeclarationStatementSyntax declaration when declaration.Declaration.Variables.Count == 1 &&
                    declaration.Declaration.Variables[0].Identifier.ValueText == local.Identifier.ValueText
                    => declaration.Declaration.Variables[0].Initializer?.Value,
                ExpressionStatementSyntax { Expression: AssignmentExpressionSyntax previous } when
                    previous.Left is IdentifierNameSyntax previousLocal &&
                    previousLocal.Identifier.ValueText == local.Identifier.ValueText => previous.Right,
                _ => null
            };
            if (previousSource is not ElementAccessExpressionSyntax source ||
                !SyntaxFactory.AreEquivalent(source, slot)) continue;
            // Keep the local descriptor bound to the newly present cell.
            if (edits.TryAdd(initial.Span, Initialize(slot)) &&
                edits.TryAdd(assignment.Span, $"{local} = {slot}"))
                guardedLocal++;
        }
    }

    if (edits.Count == 0) continue;
    var changes = edits.OrderBy(e => e.Key.Start).Select(e => new TextChange(e.Key, e.Value)).ToArray();
    for (int i = 1; i < changes.Length; i++)
        if (changes[i - 1].Span.End > changes[i].Span.Start)
            throw new InvalidOperationException("Mechanical edits overlap; inspect the native site manually.");
    File.WriteAllText(file.Key, text.WithChanges(changes).ToString(), new UTF8Encoding(false));
    files++;
}
Console.WriteLine($"Mechanical changes: null comparisons={nullCompare}, explicit invalid descriptors={nullValue}, " +
    $"guarded slot initialization={guardedNew}, guarded local initialization={guardedLocal}, null conditionals={conditional}, files={files}.");

static ExpressionSyntax? NullOperand(ExpressionSyntax expression)
{
    if (expression is ParenthesizedExpressionSyntax p) return NullOperand(p.Expression);
    if (expression is not BinaryExpressionSyntax b ||
        !(b.IsKind(SyntaxKind.EqualsExpression) || b.IsKind(SyntaxKind.NotEqualsExpression))) return null;
    if (b.Right.IsKind(SyntaxKind.NullLiteralExpression)) return b.Left;
    if (b.Left.IsKind(SyntaxKind.NullLiteralExpression)) return b.Right;
    return null;
}

static bool GuardMatches(ExpressionSyntax condition, ExpressionSyntax expected)
{
    while (condition is ParenthesizedExpressionSyntax p) condition = p.Expression;
    return condition.IsKind(SyntaxKind.EqualsExpression) && NullOperand(condition) is { } operand &&
           SyntaxFactory.AreEquivalent(operand, expected);
}

static bool IsEmptyTile(ExpressionSyntax expr) =>
    expr is ObjectCreationExpressionSyntax { Initializer: null } creation &&
    creation.Type.ToString() == "Tile" && creation.ArgumentList?.Arguments.Count == 0;

static IfStatementSyntax? FirstStatementGuard(ExpressionStatementSyntax statement)
{
    if (statement.Parent is IfStatementSyntax direct && direct.Statement == statement) return direct;
    if (statement.Parent is BlockSyntax block && block.Statements.FirstOrDefault() == statement &&
        block.Parent is IfStatementSyntax guard && guard.Statement == block) return guard;
    return null;
}

static string Initialize(ElementAccessExpressionSyntax slot) =>
    $"{slot.Expression}.InitializeAbsent({string.Join(", ", slot.ArgumentList.Arguments)})";

internal record Site(string Path, int Line, int Column, string Code);
