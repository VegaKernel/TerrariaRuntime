using System.Text;
using System.Xml.Linq;

namespace TerrariaRuntime.SourceSetup;

/// <summary>
/// Opt-in CoreCLR build of the local server-only source. Client desktop APIs are
/// excluded from runtime use; the game simulation is still the vanilla source.
/// This experimental target is not the TerrariaRuntime/Vega compatibility ABI.
/// </summary>
internal static class Net11Candidate
{
    internal const string LegacyJsonResource = "Terraria.Libraries.JSON.NET.Newtonsoft.Json.dll";
    private const string CompatibilityPrefix = "SourceSetup.Compatibility.";

    private static readonly string[] RemovedFrameworkProperties =
    [
        "DisableImplicitFrameworkReferences", "FrameworkPathOverride", "AutomaticallyUseReferenceAssemblyPackages",
        "NoStdLib", "GenerateTargetFrameworkAttribute", "AutoGenerateBindingRedirects"
    ];

    private static readonly HashSet<string> LegacyReferences = new(StringComparer.Ordinal)
    {
        "mscorlib", "System", "System.Core", "System.Drawing", "System.Runtime.Serialization",
        "System.Xml", "WindowsBase", "System.Windows.Forms", "Newtonsoft.Json"
    };

    public static void Prepare(SourceWorkspace workspace, CancellationToken token)
    {
        ServerDecompilation.VerifyInput(workspace.Input);
        if (workspace.CandidateTargetFramework != "net48")
            throw new InvalidOperationException("Retarget requires an unmodified net48 target framework in the candidate.");

        string shimDirectory = Path.Combine(workspace.Candidate, "TerrariaRuntime.Compatibility");
        if (Directory.Exists(shimDirectory))
            throw new IOException("Candidate compatibility directory already exists; existing work will not be overwritten.");

        // Prepare every source replacement before writing any source. Do not
        // guess at a new upstream body or overwrite edits to the affected code.
        string programPath = Path.Combine(workspace.Candidate, "Terraria", "Program.cs");
        string program = ReplaceOnce(File.ReadAllText(programPath).ReplaceLineEndings("\n"),
            "if (!Main.SkipAssemblyLoad)",
            "if (!Main.dedServ && !Main.SkipAssemblyLoad)", "dedicated preload");
        string netplayPath = Path.Combine(workspace.Candidate, "Terraria", "Netplay.cs");
        string netplay = ReplaceOnce(File.ReadAllText(netplayPath).ReplaceLineEndings("\n"),
            "\t\twhile (true)\n\t\t{\n\t\t\tint num2 = 0;",
            "\t\twhile (ReferenceEquals(Thread.CurrentThread, Volatile.Read(ref broadcastThread)))\n\t\t{\n\t\t\tint num2 = 0;",
            "broadcast lifetime");
        netplay = ReplaceOnce(netplay,
            "\t\tif (broadcastThread != null)\n\t\t{\n\t\t\tbroadcastThread.Abort();\n\t\t\tbroadcastThread = null;\n\t\t}",
            "\t\tThread previous = Interlocked.Exchange(ref broadcastThread, null);\n\t\tif (previous != null && previous != Thread.CurrentThread)\n\t\t{\n\t\t\tprevious.Join();\n\t\t}",
            "broadcast shutdown");
        string project = RetargetProject(workspace.CandidateProject);
        var assembly = typeof(Net11Candidate).Assembly;
        string[] shims = assembly.GetManifestResourceNames().Where(n => n.StartsWith(CompatibilityPrefix, StringComparison.Ordinal))
            .OrderBy(n => n, StringComparer.Ordinal).ToArray();
        if (shims.Length == 0) throw new InvalidDataException("Dedicated desktop compatibility resources are missing.");
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(shimDirectory);
        foreach (string resource in shims)
        {
            token.ThrowIfCancellationRequested();
            string name = resource[CompatibilityPrefix.Length..];
            if (Path.GetFileName(name) != name || !name.EndsWith(".cs", StringComparison.Ordinal))
                throw new InvalidDataException("Unexpected compatibility resource name.");
            using var reader = new StreamReader(assembly.GetManifestResourceStream(resource)!);
            string destination = Path.Combine(shimDirectory, name);
            using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write);
            using var writer = new StreamWriter(output, new UTF8Encoding(false));
            writer.Write(reader.ReadToEnd().ReplaceLineEndings("\n"));
        }
        File.WriteAllText(programPath, program, new UTF8Encoding(false));
        File.WriteAllText(netplayPath, netplay, new UTF8Encoding(false));
        File.WriteAllText(workspace.CandidateProject, project, new UTF8Encoding(false));

        Console.WriteLine("Experimental net11.0 source candidate prepared. Use an isolated TCP test with -noupnp -nogns.");
    }

    private static string RetargetProject(string path)
    {
        var project = XDocument.Load(path);
        var root = project.Root!;
        var properties = root.Elements("PropertyGroup").Single(g => g.Element("TargetFramework") is not null);
        properties.SetElementValue("TargetFramework", "net11.0");
        foreach (string key in RemovedFrameworkProperties) properties.Element(key)?.Remove();
        foreach (var reference in root.Descendants("Reference").ToArray())
        {
            string name = reference.Attribute("Include")!.Value;
            if (LegacyReferences.Contains(name)) reference.Remove();
            else reference.SetElementValue("Private", "true");
        }
        var net48Pack = root.Descendants("PackageReference").SingleOrDefault(p => (string?)p.Attribute("Include") == "Microsoft.NETFramework.ReferenceAssemblies.net48");
        net48Pack?.Remove();
        var legacyJson = root.Descendants("EmbeddedResource").Single(r => (string?)r.Attribute("Include") == LegacyJsonResource);
        legacyJson.Remove();
        // These are the same modern framework compatibility packages used by
        // the production patcher. Keep vendor FNA/ReLogic and protocol libraries
        // for now; a complete source ABI migration must qualify those separately.
        (string Name, string Version)[] packages =
        [
            ("System.Drawing.Common", "11.0.0"),
            ("System.Configuration.ConfigurationManager", "11.0.0"),
            ("System.IO.Packaging", "11.0.0"),
            ("Newtonsoft.Json", "13.0.4")
        ];
        foreach (var package in packages)
            if (root.Descendants("PackageReference").Any(p => (string?)p.Attribute("Include") == package.Name))
                throw new InvalidDataException("Candidate already has a package reference: " + package.Name);
        root.Add(new XElement("ItemGroup", packages.Select(p => new XElement("PackageReference",
            new XAttribute("Include", p.Name), new XAttribute("Version", p.Version)))));
        return project.ToString().ReplaceLineEndings("\n") + "\n";
    }

    private static string ReplaceOnce(string source, string before, string after, string description)
    {
        int index = source.IndexOf(before, StringComparison.Ordinal);
        if (index < 0 || source.IndexOf(before, index + before.Length, StringComparison.Ordinal) >= 0)
            throw new InvalidDataException("Unexpected source context for net11 retarget: " + description);
        return source[..index] + after + source[(index + before.Length)..];
    }
}
