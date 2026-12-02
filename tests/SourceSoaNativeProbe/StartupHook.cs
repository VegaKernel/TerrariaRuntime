using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Runtime.CompilerServices;
using Terraria;
using TerrariaRuntime;

// Diagnostic source-only candidate. The descriptor store is already the
// native Main.tile; no reference provider or secondary grid is installed.
public static class StartupHook
{
    public static void Initialize()
    {
        Hooks.Main.DedicatedWorldReady += () =>
        {
            if (Environment.GetEnvironmentVariable("SOURCE_SOA_VERIFY_DETACHED") == "1")
                VerifyDetachedFallback();
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] column = new byte[checked(Main.maxTilesY * 15)];
            int absent = 0;
            for (int x = 0; x < Main.maxTilesX; x++)
            {
                for (int y = 0; y < Main.maxTilesY; y++)
                {
                    Span<byte> data = column.AsSpan(y * 15, 15);
                    Tile tile = Main.tile[x, y];
                    if (!tile.IsValid)
                    {
                        absent++;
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
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            Console.WriteLine($"source-soa:ready:{Main.maxTilesX}:{Main.maxTilesY}:{absent}:" +
                $"{Convert.ToHexString(sha.GetHashAndReset())}:{process.PrivateMemorySize64}");
        };
        if (Environment.GetEnvironmentVariable("SOURCE_SOA_VERIFY_OWNER_RESET") == "1")
            Hooks.Main.DedicatedWorldReady += VerifyOwnerResetAndCollect;
    }

    private static void VerifyOwnerResetAndCollect()
    {
        WeakReference<TileMap> retired = VerifyOwnerReset();
        // Diagnostic only: prove no native root keeps the retired full grid
        // alive after the retained descriptor is released.
        GC.Collect(2, GCCollectionMode.Forced, blocking: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true);
        if (retired.TryGetTarget(out _))
            throw new InvalidOperationException("Retired native tile owner remains rooted");
        Console.WriteLine("source-soa:owner-reset:PASS");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<TileMap> VerifyOwnerReset()
    {
        // Existing native initialization is not a replacement operation.
        // Concurrent ensure calls for the same and neighboring cells must
        // publish one payload without clearing an already published value.
        var isolated = new TileMap(16, 16);
        Parallel.For(0, 256 * 4, i => isolated.InitializeAbsent((i % 256) / 16, i % 16));
        for (int i = 0; i < 16; i++)
            for (int j = 0; j < 16; j++)
            {
                Tile tile = isolated[i, j];
                if (!tile.IsValid) throw new InvalidOperationException("Concurrent tile initialization lost a slot");
                tile.type = (ushort)(i * 16 + j + 1);
            }
        Parallel.For(0, 256 * 4, i => isolated.InitializeAbsent((i % 256) / 16, i % 16));
        for (int i = 0; i < 16; i++)
            for (int j = 0; j < 16; j++)
                if (isolated[i, j].type != i * 16 + j + 1)
                    throw new InvalidOperationException("Concurrent ensure reset a published coordinate");

        int x = Main.spawnTileX, y = 40;
        TileMap old = Main.tile;
        Tile retained = old[x, y];
        ref ushort retainedType = ref retained.type;
        retainedType = 1;
        WorldGen.clearWorld();
        if (ReferenceEquals(Main.tile, old) || !Main.tile[x, y].IsValid)
            throw new InvalidOperationException("World reset did not publish a new initialized owner");
        Tile current = Main.tile[x, y];
        current.type = 2;
        retainedType = 3;
        if (retained.type != 3 || current.type != 2 || Main.tile[x, y].type != 2)
            throw new InvalidOperationException("Retained tile/ref mutated the replacement world");
        return new WeakReference<TileMap>(old);
    }

    private static void VerifyDetachedFallback()
    {
        var edge = Main.tile[0, 0].Snapshot();
        Tile first = Framing.GetTileSafely(-1, -1);
        Tile second = Framing.GetTileSafely(-1, -1);
        if (!first.IsValid || !second.IsValid || first.Snapshot() != default || second.Snapshot() != default)
            throw new InvalidOperationException("Detached default tile parity failed");
        Tile alias = first;
        TileData value = new(3, 4, 5, 6, 7, 8, 9, 10, 11);
        alias.CopyFrom(in value);
        if (first.Snapshot() != value || second.Snapshot() != default || Main.tile[0, 0].Snapshot() != edge)
            throw new InvalidOperationException("Detached owner alias or world isolation failed");
        second.CopyFrom(first);
        first.ClearEverything();
        if (second.Snapshot() != value || first.Snapshot() != default || Framing.GetTileDataSafely(-1, -1) != default)
            throw new InvalidOperationException("Detached CopyFrom or fresh safe value failed");
        second.type = 42;
        if (value.Type != 3) throw new InvalidOperationException("Detached snapshot lost value semantics");
        // Explicitly quantify the exceptional path allocation, away from the timed native loop.
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1024; i++)
        {
            Tile detached = Framing.GetTileSafely(-1, -1);
            detached.type = (ushort)i;
            if (detached.type != i) throw new InvalidOperationException("Detached ref write failed");
        }
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Console.WriteLine($"source-soa:detached-owner:PASS:allocated-per-fallback:{bytes / 1024}");
    }

}
