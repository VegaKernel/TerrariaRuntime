using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Xml.Linq;
using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.CSharp.ProjectDecompiler;
using ICSharpCode.Decompiler.Metadata;
using Mono.Cecil;

namespace TerrariaRuntime.SourceSetup;

// Generate the pinned vendor library locally, just as we generate Terraria's
// source. Keep the existing gameplay, threading and platform implementations;
// only the unavailable client RGB serializer is replaced by a rejecting stub.
internal static class IntegratedReLogic
{
    internal const string ResourceName = "Terraria.Libraries.ReLogic.ReLogic.dll";
    private const string ReferenceHash = "1F98236C3B3ED419CF2E3DFE3164F5C5D7804EA37C9D8D033B58262331B8FA8B";
    private const string ShimPrefix = "SourceSetup.SteelSeries.";

    public static void Prepare(SourceWorkspace workspace, CancellationToken token)
    {
        if (workspace.CandidateTargetFramework != "net11.0")
            throw new InvalidOperationException("ReLogic integration requires the CoreCLR source candidate.");
        string references = Path.Combine(workspace.Root, "references");
        string input = Path.Combine(references, "ReLogic.dll");
        using (var stream = File.OpenRead(input))
            if (Convert.ToHexString(SHA256.HashData(stream)) != ReferenceHash)
                throw new InvalidDataException("Unexpected ReLogic input for the source integration.");
        using (var module = ModuleDefinition.ReadModule(input))
            if (module.Resources.Count != 0)
                throw new InvalidDataException("Unreviewed ReLogic resources cannot be silently discarded.");

        string generated = Path.Combine(workspace.Root, "relogic-source");
        string destination = Path.Combine(workspace.Candidate, "IntegratedReLogic");
        if (Directory.Exists(generated) || Directory.Exists(destination))
            throw new IOException("ReLogic source integration requires a fresh candidate.");

        var project = XDocument.Load(workspace.CandidateProject);
        var reference = project.Descendants("Reference").Single(x => (string?)x.Attribute("Include") == "ReLogic");
        var embedded = project.Descendants("EmbeddedResource").Single(x => (string?)x.Attribute("Include") == ResourceName);

        Directory.CreateDirectory(generated);
        using var pe = new PEFile(input, PEStreamOptions.PrefetchEntireImage);
        // The vendor SteelSeries client dependency is absent from the server
        // archive; it is resolved by existing dedicated compatibility types.
        var resolver = new UniversalAssemblyResolver(input, false, pe.DetectTargetFrameworkId());
        resolver.AddSearchDirectory(references);
        var settings = new DecompilerSettings { UseSdkStyleProjectFormat = true, RemoveDeadCode = true };
        var decompiler = new WholeProjectDecompiler(settings, resolver, null, null, null)
        {
            MaxDegreeOfParallelism = Math.Max(1, Math.Min(4, Environment.ProcessorCount))
        };
        decompiler.DecompileProject(pe, generated, token);

        foreach (string source in Directory.EnumerateFiles(generated, "*.cs", SearchOption.AllDirectories))
        {
            token.ThrowIfCancellationRequested();
            string relative = Path.GetRelativePath(generated, source);
            if (relative == Path.Combine("Properties", "AssemblyInfo.cs")) continue;
            string output = Path.Combine(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            File.WriteAllText(output, File.ReadAllText(source).ReplaceLineEndings("\n"));
        }

        string connection = Path.Combine(destination, "ReLogic.Peripherals.RGB.SteelSeries", "GameSenseConnection.cs");
        string code = File.ReadAllText(connection);
        const string signature = "\tprivate string _toJSON<T>(T obj)\n\t{";
        int start = code.IndexOf(signature, StringComparison.Ordinal);
        int end = start < 0 ? -1 : code.IndexOf("\n\tprivate bool _isClientActive()", start, StringComparison.Ordinal);
        if (start < 0 || end < 0 || !code.AsSpan(start, end - start).Contains("_mSerializer.TrySerialize<T>", StringComparison.Ordinal))
            throw new InvalidDataException("Unexpected SteelSeries decompiler output.");
        File.WriteAllText(connection, code[..start] +
            "\tprivate string _toJSON<T>(T obj) => throw new PlatformNotSupportedException(\"SteelSeries is unavailable on a dedicated server.\");\n" + code[end..]);

        var assembly = typeof(IntegratedReLogic).Assembly;
        string[] shims = assembly.GetManifestResourceNames().Where(x => x.StartsWith(ShimPrefix, StringComparison.Ordinal)).ToArray();
        if (shims.Length == 0) throw new InvalidDataException("Missing dedicated SteelSeries compatibility declarations.");
        string shimDirectory = Path.Combine(destination, "SteelSeries");
        Directory.CreateDirectory(shimDirectory);
        foreach (string resource in shims)
        {
            string name = resource[ShimPrefix.Length..];
            if (Path.GetFileName(name) != name || !name.EndsWith(".cs", StringComparison.Ordinal))
                throw new InvalidDataException("Unexpected SteelSeries compatibility resource.");
            using var reader = new StreamReader(assembly.GetManifestResourceStream(resource)!);
            using var output = new FileStream(Path.Combine(shimDirectory, name), FileMode.CreateNew);
            using var writer = new StreamWriter(output);
            writer.Write(reader.ReadToEnd().ReplaceLineEndings("\n"));
        }

        reference.Remove();
        embedded.Remove();
        File.WriteAllText(workspace.CandidateProject, project.ToString().ReplaceLineEndings("\n") + "\n");
        Console.WriteLine("Integrated pinned ReLogic source; external reference and embedded DLL removed.");
    }
}
