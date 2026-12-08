// Use the package's actual runtime assembly and dependency graph. No direct
// DLL references or runtime IL detours are permitted in this consumer.
if (!typeof(Terraria.Tile).IsValueType || typeof(Terraria.Main).Assembly.GetName().Name != "TerrariaServer")
    throw new InvalidOperationException("The installed package is not the source SoA runtime.");
var runtime = typeof(Terraria.Main).Assembly;
if (runtime.GetName().Version != new Version(1, 4, 6, 2))
    throw new InvalidOperationException("Expected the packaged Terraria 1.4.6.2 server.");
if (typeof(Microsoft.Xna.Framework.Vector2).Assembly != runtime || typeof(ReLogic.Threading.FastParallel).Assembly != runtime ||
    runtime.GetReferencedAssemblies().Any(x => x.Name is "FNA" or "ReLogic" or "System.Windows.Forms") ||
    runtime.GetManifestResourceNames().Any(x => x.EndsWith(".ReLogic.dll", StringComparison.Ordinal)) ||
    new[] { "FNA.dll", "ReLogic.dll", "System.Windows.Forms.dll" }.Any(x => File.Exists(Path.Combine(AppContext.BaseDirectory, x))))
    throw new InvalidOperationException("The packaged runtime still depends on a desktop assembly.");
Terraria.Program.LaunchGame(args);
