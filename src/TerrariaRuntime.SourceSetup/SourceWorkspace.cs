using System.Text.Json;
using System.Xml.Linq;

namespace TerrariaRuntime.SourceSetup;

internal sealed class SourceWorkspace
{
    public const string Schema = "TerrariaRuntime.SourceSetup/1";
    private readonly string root;
    public string Root => root;
    public string Original => Path.Combine(root, "original");
    public string Candidate => Path.Combine(root, "candidate");
    public string Build => Path.Combine(root, CandidateTargetFramework == "net11.0" ? "build-net11" : "build");
    public string Input => Path.Combine(root, "input", "TerrariaServer.exe");
    public string CandidateProject => Path.Combine(Candidate, "TerrariaServer.csproj");
    public string CandidateTargetFramework => XDocument.Load(CandidateProject).Root!.Elements("PropertyGroup")
        .SelectMany(group => group.Elements("TargetFramework")).Single().Value;
    public string CandidateAssembly => Path.Combine(Build, "bin", "TerrariaServer", "release",
        CandidateTargetFramework switch
        {
            "net48" => "TerrariaServer.exe",
            "net11.0" => "TerrariaServer.dll",
            _ => throw new InvalidDataException("Unknown source candidate target framework.")
        });

    private SourceWorkspace(string path) => root = Path.GetFullPath(path);

    public static SourceWorkspace Create(string input, string path, CancellationToken token)
    {
        input = Path.GetFullPath(input);
        ServerDecompilation.VerifyInput(input);
        var workspace = new SourceWorkspace(path);
        if (Directory.Exists(workspace.root) && Directory.EnumerateFileSystemEntries(workspace.root).Any())
            throw new IOException("Source setup requires a new or empty workspace; it never erases an existing directory.");
        Directory.CreateDirectory(workspace.root);
        // Generated Terraria sources and official binaries must not enter the repository.
        File.WriteAllText(Path.Combine(workspace.root, ".gitignore"), "*\n");
        File.WriteAllText(Path.Combine(workspace.root, "global.json"),
            """{"sdk":{"version":"11.0.100","rollForward":"disable"}}""");
        Directory.CreateDirectory(Path.GetDirectoryName(workspace.Input)!);
        File.Copy(input, workspace.Input);
        ServerDecompilation.Prepare(input, workspace.root, token);
        CopyTree(workspace.Original, workspace.Candidate, token);
        File.WriteAllText(Path.Combine(workspace.root, "workspace.json"),
            JsonSerializer.Serialize(new Manifest(Schema, ServerDecompilation.LinuxServerHash, ServerDecompilation.DecompilerVersion)));
        return workspace;
    }

    public static SourceWorkspace Open(string path)
    {
        var workspace = new SourceWorkspace(path);
        var manifest = JsonSerializer.Deserialize<Manifest>(File.ReadAllText(Path.Combine(workspace.root, "workspace.json")));
        if (manifest != new Manifest(Schema, ServerDecompilation.LinuxServerHash, ServerDecompilation.DecompilerVersion))
            throw new InvalidDataException("Unsupported source workspace schema or baseline version.");
        return workspace;
    }

    private static void CopyTree(string source, string destination, CancellationToken token)
    {
        Directory.CreateDirectory(destination);
        foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            token.ThrowIfCancellationRequested();
            string output = Path.Combine(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            File.Copy(file, output);
        }
    }

    private sealed record Manifest(string Schema, string InputSha256, string DecompilerVersion);
}
