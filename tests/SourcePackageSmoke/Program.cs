// Use the package's actual runtime assembly and dependency graph. No direct
// DLL references or runtime IL detours are permitted in this consumer.
if (!typeof(Terraria.Tile).IsValueType || typeof(Terraria.Main).Assembly.GetName().Name != "TerrariaServer")
    throw new InvalidOperationException("The installed package is not the source SoA runtime.");
Terraria.Program.LaunchGame(args);
