using System.Diagnostics;
using System.Buffers.Binary;
using System.Security.Cryptography;
using TerrariaRuntime;
using Terraria;
using Vega.Terraria.Worlds;
using Generated = HookEvents.Terraria.IO.WorldFile;

public static class StartupHook
{
    public static void Initialize()
    {
        bool paged = Environment.GetEnvironmentVariable("SOURCE_PROVIDER_MODE") == "paged";
        PagedNativeTileCollection? installed = null;
        if (paged)
            DefaultCollection<Tile>.OnCreateCollection += (width, height, source) =>
                source == "System.Void Terraria.Main::.cctor()" ? installed = new PagedNativeTileCollection(width, height) : null!;
        Hooks.Main.DedicatedWorldReady += () =>
        {
            if (paged && !ReferenceEquals(Main.tile, installed))
                throw new InvalidOperationException("Source-adapted Vega Paged provider was not installed");
            if (!paged && Main.tile.GetType() != typeof(DefaultCollection<Tile>))
                throw new InvalidOperationException("Expected built-in concrete flat provider");
            Console.WriteLine("source-provider-cache:ready:" + HashActiveTiles());
        };
        Generated.LoadWorldTiles += (_, e) =>
        {
            string source = Main.ActiveWorldFileData.Path;
            string image = Path.ChangeExtension(source, ".vworld");
            var validation = VegaWorldImageReader.Validate(source, image);
            if (!validation.IsValid || validation.Manifest is not { } manifest)
            {
                e.ContinueExecution = false;
                e.OriginalMethod(e.reader, e.importance);
                var snapshot = WorldImageRuntimeSnapshot.FromLoadedTiles(VegaWorldImageReader.HashFile(source));
                VegaWorldImageCompiler.Build(source, image, snapshot);
                validation = VegaWorldImageReader.Validate(source, image);
                if (!validation.IsValid || validation.Manifest is null)
                    throw new InvalidOperationException("Source-adapted cache failed validation: " + validation.Reason);
                Console.WriteLine("source-provider-cache:built:" + Convert.ToHexString(validation.Manifest.TileRuns.Sha256));
            }
            else
            {
                e.ContinueExecution = false;
                long started = Stopwatch.GetTimestamp();
                WorldImageTileLoader.Load(image, manifest);
                e.reader.BaseStream.Position = manifest.SourceTileEnd;
                Console.WriteLine("source-provider-cache:hit:" + Convert.ToHexString(manifest.TileRuns.Sha256) + ":" +
                    Stopwatch.GetElapsedTime(started).TotalMilliseconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
        };
    }
    private static string HashActiveTiles()
    {
        var grid = Main.tile;
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var column = new byte[checked(Main.maxTilesY * 15)];
        for (int x = 0; x < Main.maxTilesX; x++)
        {
            for (int y = 0; y < Main.maxTilesY; y++)
            {
                Span<byte> data = column.AsSpan(y * 15, 15);
                var tile = grid[x, y];
                if (tile is null)
                {
                    data.Clear();
                    continue;
                }
                data[0] = 1;
                BinaryPrimitives.WriteUInt16LittleEndian(data[1..], tile.type);
                BinaryPrimitives.WriteUInt16LittleEndian(data[3..], tile.wall);
                BinaryPrimitives.WriteInt16LittleEndian(data[5..], tile.frameX);
                BinaryPrimitives.WriteInt16LittleEndian(data[7..], tile.frameY);
                BinaryPrimitives.WriteUInt16LittleEndian(data[9..], tile.sTileHeader);
                data[11] = tile.liquid;
                data[12] = tile.bTileHeader;
                data[13] = tile.bTileHeader2;
                data[14] = tile.bTileHeader3;
            }
            sha.AppendData(column);
        }
        return Convert.ToHexString(sha.GetHashAndReset());
    }

}
