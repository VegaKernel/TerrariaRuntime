using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.CSharp.ProjectDecompiler;
using ICSharpCode.Decompiler.Metadata;
using Mono.Cecil;

namespace TerrariaRuntime.SourceSetup;

internal static class ServerDecompilation
{
    // Use the Linux server because the official archive carries the complete managed
    // Mono/FNA reference set. The current production IL patcher still uses the Windows server.
    public const string LinuxServerHash = "DFBE424CC369DF146534536EA1C1CC6D1F37573AC37A5F4BA74948C0D6CBB211";
    public const string DecompilerVersion = "9.1.0.7988";
    private static readonly Dictionary<string, string> ExternalReferences = new(StringComparer.Ordinal)
    {
        ["mscorlib"] = "F3C572C4368AAB5BAB4CA6BD83D0EECF4027FF153B0149B6B3C3571A59A17984",
        ["System.Core"] = "1C8ECD6347D8CBD7B2426A6D70FA13801CBA46F1A1AC1060565B633CAA56AF46",
        ["System"] = "B186CC07D7DC6DBABF1BF2C268D72223D57EE5228400E3E2ACBD428FC03E8CDF",
        ["FNA"] = "46D201F59CE6C3827414B2C2C5141C218ACABDA605B02E564D73CA2EFB2A3171",
        ["OpenNAT"] = "448DD7EFEBC1BC68D0B31D4F515DCE97D7F9D415AB38E4E19E6568F319A94BA0",
        ["System.Windows.Forms"] = "0C850CD1D5343599A1C3CB2751E280903FB3668C29EF0AED93E3D84C453BEECF",
        ["System.Drawing"] = "AC8A0902494A1FED2911032D7CCA37D8D37954D3B551933D38AD30333C7D05D8",
        ["System.Runtime.Serialization"] = "109DE79302A2D2A32FBA7FA04FC912ED7D0E4E941C813F091D6B505E490EEF89",
        ["WindowsBase"] = "D4DB491DE06752EE77E2D2090A086BD4B79C7987EFDCD9373ED4272DF85EDBBF",
        ["System.Xml"] = "3CC6358058255DF27898684CEF88A527F86B471BC4D79E03E0F8DC25ECDF5E39",
    };

    public static void VerifyInput(string input)
    {
        using var stream = File.OpenRead(input);
        if (Convert.ToHexString(SHA256.HashData(stream)) != LinuxServerHash)
            throw new InvalidDataException("Expected the unmodified Terraria 1.4.6.1 Linux dedicated server.");
    }

    public static void Prepare(string input, string workspace, CancellationToken token)
    {
        string references = Path.Combine(workspace, "references");
        Directory.CreateDirectory(references);

        string[] referenceNames;
        using (var module = ModuleDefinition.ReadModule(input))
        {
            // Preserve the original resource names in the generated project, and
            // extract dedicated reference files using their actual assembly names.
            foreach (var resource in module.Resources.OfType<EmbeddedResource>().Where(x => x.Name.EndsWith(".dll", StringComparison.Ordinal)))
            {
                token.ThrowIfCancellationRequested();
                using var contents = resource.GetResourceStream();
                using var memory = new MemoryStream();
                contents.CopyTo(memory);
                memory.Position = 0;
                using var library = ModuleDefinition.ReadModule(memory, new ReaderParameters { InMemory = true });
                string name = library.Assembly.Name.Name + ".dll";
                if (Path.GetFileName(name) != name) throw new InvalidDataException("Invalid embedded library name.");
                File.WriteAllBytes(Path.Combine(references, name), memory.ToArray());
            }
            referenceNames = module.AssemblyReferences.Select(x => x.Name).Append("System.Xml")
                .Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        }

        foreach (string name in referenceNames)
        {
            string destination = Path.Combine(references, name + ".dll");
            if (!File.Exists(destination))
            {
                string source = Path.Combine(Path.GetDirectoryName(input)!, name + ".dll");
                using (var reference = File.OpenRead(source))
                {
                    string hash = Convert.ToHexString(SHA256.HashData(reference));
                    if (!ExternalReferences.TryGetValue(name, out string? expected) || hash != expected)
                        throw new InvalidDataException("Unexpected official server reference: " + name);
                }
                File.Copy(source, destination);
            }
        }

        using var pe = new PEFile(input, PEStreamOptions.PrefetchEntireImage);
        var resolver = new UniversalAssemblyResolver(input, true, pe.DetectTargetFrameworkId());
        resolver.AddSearchDirectory(references);
        var settings = new DecompilerSettings { UseSdkStyleProjectFormat = true, RemoveDeadCode = true };
        var decompiler = new WholeProjectDecompiler(settings, resolver, null, null, null)
        {
            MaxDegreeOfParallelism = Math.Max(1, Math.Min(4, Environment.ProcessorCount))
        };
        string original = Path.Combine(workspace, "original");
        Directory.CreateDirectory(original);
        decompiler.DecompileProject(pe, original, token);
        NormalizeProject(original, referenceNames);
        NormalizeDecompilerOutput(original, token);
        Console.WriteLine($"Generated {Directory.EnumerateFiles(original, "*.cs", SearchOption.AllDirectories).Count()} source files.");
    }

    private static void NormalizeProject(string original, string[] references)
    {
        string projectPath = Path.Combine(original, "TerrariaServer.csproj");
        var project = XDocument.Load(projectPath);
        var root = project.Root!;
        root.SetAttributeValue("Sdk", "Microsoft.NET.Sdk");
        var properties = root.Element("PropertyGroup")!;
        // This is a source-baseline build with Mono framework references, not yet
        // the production .NET 11 runtime. Do not mix desktop framework facades or
        // SDK references with the actual vendor Mono ABI.
        properties.SetElementValue("TargetFramework", "net48");
        properties.Element("UseWindowsForms")?.Remove();
        properties.SetElementValue("DisableImplicitFrameworkReferences", "true");
        properties.SetElementValue("FrameworkPathOverride", "$(MSBuildProjectDirectory)/../references");
        properties.SetElementValue("AutomaticallyUseReferenceAssemblyPackages", "false");
        properties.SetElementValue("NoStdLib", "true");
        properties.SetElementValue("GenerateTargetFrameworkAttribute", "false");
        properties.SetElementValue("AutoGenerateBindingRedirects", "false");
        properties.SetElementValue("Deterministic", "true");
        properties.SetElementValue("EnableDefaultEmbeddedResourceItems", "false");
        properties.SetElementValue("PathMap", "$(MSBuildProjectDirectory)=/TerrariaServer");

        foreach (var resource in root.Descendants("EmbeddedResource"))
            resource.SetAttributeValue("WithCulture", "false"); // no generated satellite assemblies

        root.Descendants("Reference").ToArray().ToList().ForEach(x => x.Remove());
        root.Add(new XElement("ItemGroup", references.Select(name => new XElement("Reference",
            new XAttribute("Include", name), new XElement("HintPath", "../references/" + name + ".dll"),
            new XElement("Private", "false")))));
        // The SDK normally requires a machine-local .NET Framework reference
        // pack to resolve the net48 moniker. Use a pinned Microsoft pack solely
        // for its MSBuild targets on a Linux/macOS build host; compiler
        // references above remain the exact vendor Mono assembly files.
        root.Add(new XElement("ItemGroup",
            new XElement("PackageReference",
                new XAttribute("Include", "Microsoft.NETFramework.ReferenceAssemblies.net48"),
                new XAttribute("Version", "1.0.3"),
                new XElement("PrivateAssets", "all"),
                new XElement("IncludeAssets", "build"))));

        File.WriteAllText(projectPath, project.ToString().ReplaceLineEndings("\n") + "\n");
    }

    private static void NormalizeDecompilerOutput(string original, CancellationToken token)
    {
        // Two pinned 1.4.6.1 server-only decompiler artefacts. Fail loudly if a
        // newer decompiler/input changes either expression; never guess a match.
        ReplaceOnce(Path.Combine(original, "Terraria", "Main.cs"),
            "this as Microsoft.Xna.Framework.Game", "(object)this as Microsoft.Xna.Framework.Game");
        ReplaceOnce(Path.Combine(original, "Terraria.GameContent.Drawing", "TileDrawing.cs"),
            "out var directionX, out directionX", "out int directionX, out directionX");

        foreach (string source in Directory.EnumerateFiles(original, "*.cs", SearchOption.AllDirectories))
        {
            token.ThrowIfCancellationRequested();
            string text = File.ReadAllText(source);
            File.WriteAllText(source, text.ReplaceLineEndings("\n"), new UTF8Encoding(false));
        }
    }

    private static void ReplaceOnce(string path, string before, string after)
    {
        string text = File.ReadAllText(path);
        int index = text.IndexOf(before, StringComparison.Ordinal);
        if (index < 0 || text.IndexOf(before, index + before.Length, StringComparison.Ordinal) >= 0)
            throw new InvalidDataException("Unexpected decompiler expression in " + Path.GetFileName(path));
        File.WriteAllText(path, text[..index] + after + text[(index + before.Length)..]);
    }
}
