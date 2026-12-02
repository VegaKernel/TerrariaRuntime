using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

if (args.Length != 2)
    throw new ArgumentException("Usage: FramingReads <local candidate> <semantic analyzer log>");
string rootPath = Path.GetFullPath(args[0]);
string prefix = rootPath.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
var regex = new Regex(@"^(.*?\.cs)\((\d+),(\d+)\):\s+warning\s+TRSOA009:\s+local-read-only-immediate\s+\[");
var sites = new HashSet<Site>();
foreach (string line in File.ReadLines(args[1]))
{
    Match m = regex.Match(line);
    if (!m.Success) continue;
    string path = Path.GetFullPath(m.Groups[1].Value);
    if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        throw new InvalidDataException("Diagnostic is outside the supplied local candidate.");
    sites.Add(new(path, int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value)));
}

var supported = new HashSet<string>(StringComparer.Ordinal)
{
    "type", "wall", "liquid", "sTileHeader", "bTileHeader", "bTileHeader2", "bTileHeader3", "frameX", "frameY",
    "active", "nactive", "inActive", "halfBrick", "slope", "liquidType", "color", "wallColor", "wallFrameX",
    "wallFrameY", "frameNumber", "wallFrameNumber", "wire", "wire2", "wire3", "wire4", "actuator",
    "invisibleBlock", "invisibleWall", "fullbrightBlock", "fullbrightWall", "blockType", "lava", "honey", "shimmer"
};
int changed = 0, skipped = 0, files = 0;
foreach (var file in sites.GroupBy(s => s.Path))
{
    var text = SourceText.From(File.ReadAllText(file.Key), Encoding.UTF8);
    var tree = CSharpSyntaxTree.ParseText(text,
        new CSharpParseOptions(LanguageVersion.CSharp12, preprocessorSymbols: ["NET11_0_OR_GREATER","NET11_0","NETCOREAPP"])).GetRoot();
    var edits = new Dictionary<TextSpan, string>();
    foreach (Site site in file)
    {
        int pos = text.Lines[site.Line - 1].Start + site.Column - 1;
        var call = tree.FindToken(pos).Parent?.AncestorsAndSelf().OfType<InvocationExpressionSyntax>()
            .FirstOrDefault(i => i.Expression is MemberAccessExpressionSyntax m && m.Name.Identifier.ValueText == "GetTileSafely");
        if (call?.Expression is not MemberAccessExpressionSyntax method ||
            call.Parent is not EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax variable } ||
            variable.Parent is not VariableDeclarationSyntax declaration || declaration.Variables.Count != 1 ||
            declaration.Type.ToString() is not ("Tile" or "var") ||
            variable.Ancestors().OfType<BlockSyntax>().FirstOrDefault() is not { } scope)
        {
            skipped++;
            continue;
        }

        // The semantic analyzer established symbol read-only use and no
        // intervening calls/assignments. Still reject any unsupported native
        // member or explicit validity check instead of inventing a value ABI.
        string local = variable.Identifier.ValueText;
        if (scope.DescendantNodes().OfType<MemberAccessExpressionSyntax>().Any(m =>
                m.Expression is IdentifierNameSyntax id && id.Identifier.ValueText == local &&
                !supported.Contains(m.Name.Identifier.ValueText)))
        {
            skipped++;
            continue;
        }

        edits.TryAdd(method.Name.Span, "GetTileDataSafely");
        if (declaration.Type.ToString() == "Tile") edits.TryAdd(declaration.Type.Span, "TileData");
        changed++;
    }
    if (edits.Count == 0) continue;
    var changes = edits.OrderBy(e => e.Key.Start).Select(e => new TextChange(e.Key, e.Value)).ToArray();
    for (int i = 1; i < changes.Length; i++)
        if (changes[i - 1].Span.End > changes[i].Span.Start)
            throw new InvalidOperationException("Overlapping reviewed detached-read edits.");
    File.WriteAllText(file.Key, text.WithChanges(changes).ToString(), new UTF8Encoding(false));
    files++;
}
Console.WriteLine($"Semantic immediate detached locals: migrated={changed}, skipped={skipped}, files={files}.");
internal record Site(string Path, int Line, int Column);
