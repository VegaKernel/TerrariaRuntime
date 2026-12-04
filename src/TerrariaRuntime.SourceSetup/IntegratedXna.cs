using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Xml.Linq;
using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.CSharp.ProjectDecompiler;
using ICSharpCode.Decompiler.Metadata;

namespace TerrariaRuntime.SourceSetup;

// Keep the actual pinned mathematical implementation, not approximations of
// vector/matrix/color arithmetic. The remaining types are the existing
// dedicated-only compatibility declarations; no SDL or graphics runtime is
// linked into the distributed server.
internal static class IntegratedXna
{
    private const string ReferenceHash = "46D201F59CE6C3827414B2C2C5141C218ACABDA605B02E564D73CA2EFB2A3171";
    private const string ShimPrefix = "SourceSetup.Xna.";
    private static readonly string[] MathTypes =
    [
        "Vector2", "Vector3", "Vector4", "Matrix", "Quaternion", "Color", "Point", "Rectangle", "MathHelper",
        "BoundingBox", "BoundingSphere", "BoundingFrustum", "Plane", "Ray", "ContainmentType", "PlaneIntersectionType",
        "GameTime", "PlayerIndex"
    ];
    private static readonly string[] PackedTypes = ["HalfVector2", "HalfTypeHelper", "IPackedVector"];

    public static void Prepare(SourceWorkspace workspace, CancellationToken token)
    {
        string references = Path.Combine(workspace.Root, "references");
        string input = Path.Combine(references, "FNA.dll");
        using (var stream = File.OpenRead(input))
            if (Convert.ToHexString(SHA256.HashData(stream)) != ReferenceHash)
                throw new InvalidDataException("Unexpected FNA input for the dedicated source integration.");

        string generated = Path.Combine(workspace.Root, "fna-source");
        string destination = Path.Combine(workspace.Candidate, "IntegratedXna");
        if (Directory.Exists(generated) || Directory.Exists(destination))
            throw new IOException("XNA source integration requires a fresh candidate.");
        var project = XDocument.Load(workspace.CandidateProject);
        var reference = project.Descendants("Reference").Single(x => (string?)x.Attribute("Include") == "FNA");

        Directory.CreateDirectory(generated);
        using var pe = new PEFile(input, PEStreamOptions.PrefetchEntireImage);
        var resolver = new UniversalAssemblyResolver(input, false, pe.DetectTargetFrameworkId());
        resolver.AddSearchDirectory(references);
        var settings = new DecompilerSettings { UseSdkStyleProjectFormat = true, RemoveDeadCode = true };
        var decompiler = new WholeProjectDecompiler(settings, resolver, null, null, null)
        {
            MaxDegreeOfParallelism = Math.Max(1, Math.Min(4, Environment.ProcessorCount))
        };
        decompiler.DecompileProject(pe, generated, token);

        Directory.CreateDirectory(destination);
        foreach (string name in MathTypes)
            CopySource("Microsoft.Xna.Framework", name + ".cs");
        foreach (string name in PackedTypes)
            CopySource("Microsoft.Xna.Framework.Graphics.PackedVector", name + ".cs");
        // TypeConverter attributes are part of the mathematical value types.
        foreach (string source in Directory.EnumerateFiles(Path.Combine(generated, "Microsoft.Xna.Framework.Design"), "*.cs"))
            CopySource("Microsoft.Xna.Framework.Design", Path.GetFileName(source));

        var replaced = MathTypes.Concat(PackedTypes).Append("HalfUtils")
            .Select(name => name + ".Server.cs").ToHashSet(StringComparer.Ordinal);
        var assembly = typeof(IntegratedXna).Assembly;
        foreach (string resource in assembly.GetManifestResourceNames().Where(x => x.StartsWith(ShimPrefix, StringComparison.Ordinal)))
        {
            token.ThrowIfCancellationRequested();
            string name = resource[ShimPrefix.Length..];
            if (replaced.Contains(name)) continue;
            if (Path.GetFileName(name) != name || !name.EndsWith(".cs", StringComparison.Ordinal))
                throw new InvalidDataException("Unexpected dedicated XNA resource.");
            using var reader = new StreamReader(assembly.GetManifestResourceStream(resource)!);
            using var output = new FileStream(Path.Combine(destination, name), FileMode.CreateNew);
            using var writer = new StreamWriter(output);
            writer.Write(reader.ReadToEnd().ReplaceLineEndings("\n"));
        }

        // Same-assembly access rules and source signatures differ from the
        // old IL relinking shims. No changes to native math are made here.
        ReplaceOnce(Path.Combine(destination, "ContentManager.Server.cs"), "public T Load<T>(string path)",
            "protected virtual System.IO.Stream OpenStream(string assetName) => throw new PlatformNotSupportedException();\n        public T Load<T>(string path)");
        string sprite = Path.Combine(destination, "SpriteBatch.Server.cs");
        ReplaceOnce(sprite, "public class SpriteBatch", "public class SpriteBatch : System.IDisposable");
        ReplaceOnce(sprite, "public void Draw(Texture2D a, Rectangle b, Rectangle? c, Color d, float e, Vector2 f, SpriteEffects g, float h)",
            "public void Dispose() { }\n        public void Draw(Texture2D texture, Rectangle destinationRectangle, Rectangle? sourceRectangle, Color color, float rotation, Vector2 origin, SpriteEffects effects, float layerDepth)");
        ReplaceOnce(Path.Combine(destination, "GraphicsDevice.Server.cs"), "public enum PrimitiveType\n\t{\n\n\t}",
            "public enum PrimitiveType { TriangleList }");
        ReplaceOnce(Path.Combine(workspace.Candidate, "IntegratedReLogic", "ReLogic.Graphics", "DynamicSpriteFontReader.cs"),
            "protected override DynamicSpriteFont", "protected internal override DynamicSpriteFont");

        reference.Remove();
        File.WriteAllText(workspace.CandidateProject, project.ToString().ReplaceLineEndings("\n") + "\n");
        Console.WriteLine("Integrated pinned XNA math and dedicated compatibility types; FNA external reference removed.");

        void CopySource(string directory, string name)
        {
            token.ThrowIfCancellationRequested();
            string text = File.ReadAllText(Path.Combine(generated, directory, name));
            File.WriteAllText(Path.Combine(destination, name), text.ReplaceLineEndings("\n"));
        }
    }

    private static void ReplaceOnce(string path, string before, string after)
    {
        string text = File.ReadAllText(path);
        int start = text.IndexOf(before, StringComparison.Ordinal);
        if (start < 0 || text.IndexOf(before, start + before.Length, StringComparison.Ordinal) >= 0)
            throw new InvalidDataException("Unexpected dedicated XNA source context: " + Path.GetFileName(path));
        File.WriteAllText(path, text[..start] + after + text[(start + before.Length)..]);
    }
}
