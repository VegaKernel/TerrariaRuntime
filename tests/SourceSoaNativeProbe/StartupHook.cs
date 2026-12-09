using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Runtime.CompilerServices;
using System.Reflection;
using Terraria;
using TerrariaRuntime;
using Terraria.ID;
using Microsoft.Xna.Framework;

// Diagnostic source-only candidate. The descriptor store is already the
// native Main.tile; no reference provider or secondary grid is installed.
public static class StartupHook
{
    public static void Initialize()
    {
        Hooks.Main.DedicatedWorldReady += () =>
        {
            VerifyJitWarmup();
            VerifyFirstProjectileAI();
            VerifyFirstArrowAI();
            PlayerEquipmentProbe.Verify();
            VerifyClientCombatText();
            VerifyExplicitWorldCollision();
            ScopedWorldProbe.Verify();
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
        if (Environment.GetEnvironmentVariable("SOURCE_SOA_VERIFY_ACTORS") == "1")
            Hooks.Main.DedicatedWorldReady += ServerActorProbe.Start;
    }

    private static void VerifyJitWarmup()
    {
        var preparation = typeof(Main).Assembly.GetType("TerrariaRuntime.DedicatedJitWarmup", throwOnError: true)!;
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        int prepared = (int)preparation.GetProperty("PreparedMethods", flags)!.GetValue(null)!;
        int skipped = (int)preparation.GetProperty("SkippedMethods", flags)!.GetValue(null)!;
        bool enabled = Environment.GetEnvironmentVariable("TERRARIARUNTIME_DISABLE_DEDICATED_JIT_WARMUP") != "1";
        if (skipped != 0 || (enabled ? prepared < 75 : prepared != 0))
            throw new InvalidOperationException("Dedicated JIT warmup must finish before world readiness.");
        double elapsed = (double)preparation.GetProperty("ElapsedMilliseconds", flags)!.GetValue(null)!;
        Console.WriteLine(FormattableString.Invariant($"source-soa:jit-warmup:prepared={prepared}:skipped={skipped}:elapsed-ms={elapsed:F2}"));
    }

    private static void VerifyFirstProjectileAI()
    {
        // Ordinary initial FallingStarSpawner AI, detached from Main.projectile.
        // The non-local owner and zero timer prevent spawning or killing any
        // world entity. Time the first call, not a later warmed invocation.
        if (Main.netMode != 2) throw new InvalidOperationException("Projectile probe requires the dedicated server.");
        bool previousDay = Main.dayTime;
        try
        {
            Main.dayTime = false;
            var projectile = new Projectile { active = true, type = ProjectileID.FallingStarSpawner,
                aiStyle = 148, owner = Main.myPlayer == 0 ? 1 : 0 };
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            projectile.AI();
            double elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (!projectile.active || projectile.ai[0] != Main.dayRate || projectile.localAI[0] != 0f)
                throw new InvalidOperationException("Initial dedicated star-spawner AI changed.");
            Console.WriteLine(FormattableString.Invariant($"source-soa:projectile-first-ai:ms={elapsed:F3}:PASS"));
        }
        finally { Main.dayTime = previousDay; }
    }

    private static void VerifyFirstArrowAI()
    {
        // A detached ordinary arrow, with no projectile registration or impact.
        var velocity = new Vector2(8f, 0f);
        var projectile = new Projectile { active = true, type = ProjectileID.WoodenArrowFriendly,
            aiStyle = 1, owner = Main.myPlayer == 0 ? 1 : 0, velocity = velocity, timeLeft = 600 };
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        projectile.AI();
        double elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        if (!projectile.active || projectile.ai[0] != 1f || projectile.velocity != velocity ||
            Math.Abs(projectile.rotation - 1.57f) > 0.0001f)
            throw new InvalidOperationException("Initial dedicated arrow AI changed.");
        Console.WriteLine(FormattableString.Invariant($"source-soa:arrow-first-ai:ms={elapsed:F3}:PASS"));
    }

    private static void VerifyClientCombatText()
    {
        var sanitize = typeof(Main).Assembly.GetType("TerrariaRuntime.ClientCombatText", throwOnError: true)!
            .GetMethod("Sanitize", BindingFlags.Static | BindingFlags.NonPublic)!;
        var custom = global::Terraria.DataStructures.PlayerDeathReason.ByCustomReason("fixture text");
        var ordinary = global::Terraria.DataStructures.PlayerDeathReason.LegacyDefault();
        if (sanitize.Invoke(null, [custom, true]) is not global::Terraria.DataStructures.PlayerDeathReason { CustomReason: null } ||
            !ReferenceEquals(sanitize.Invoke(null, [ordinary, true]), ordinary) ||
            !ReferenceEquals(sanitize.Invoke(null, [custom, false]), custom))
            throw new InvalidOperationException("Client combat text sanitization did not preserve ordinary or server-authored reasons.");
    }

    private static void VerifyExplicitWorldCollision()
    {
        var primary = Main.tile;
        var first = new TileMap(64, 96);
        var second = new TileMap(64, 96);
        const int x = 12, y = 15;
        first.InitializeAbsent(x, y);
        second.InitializeAbsent(x, y);
        Tile tile = first[x, y];
        tile.type = TileID.Stone;
        tile.active(true);
        var position = new Vector2(x * 16, y * 16);
        bool solid(TileMap map, Vector2 point) => Collision.SolidCollision(map, 48, 80, point, 14, 14,
            false, Main.tileSolid, Main.tileSolidTop, TileID.Sets.Platforms);
        if (!solid(first, position) || solid(second, position))
            throw new InvalidOperationException("Explicit solid collision crossed map ownership.");
        var doors = TileID.Sets.ForAdvancedCollision.ClosedDoors;
        bool beforeUp = Collision.up, beforeDown = Collision.down;
        var above = position - new Vector2(0, 20);
        var falling = new Vector2(0, 12);
        Vector2 move(TileMap map, Vector2 from, Vector2 velocity, out bool ceiling, out bool floor)
            => Collision.TileCollision(map, 48, 80, Main.tileSolid, Main.tileSolidTop, doors, out ceiling, out floor,
                from, velocity, 14, 14);
        if (move(first, above, falling, out bool ceiling, out bool floor).Y != 6 || ceiling || !floor ||
            move(second, above, falling, out ceiling, out floor) != falling || ceiling || floor)
            throw new InvalidOperationException("Explicit movement crossed map ownership or collision-result state.");
        var left = position - new Vector2(20, 0);
        if (move(first, left, new Vector2(12, 0), out ceiling, out floor).X != 6 ||
            !first[x - 1, y].IsValid || second[x - 1, y].IsValid || Collision.up != beforeUp || Collision.down != beforeDown)
            throw new InvalidOperationException("Explicit movement initialized another map or leaked collision flags.");
        tile.inActive(true);
        if (solid(first, position)) throw new InvalidOperationException("Explicit actuator collision differs.");
        tile.inActive(false);
        tile.halfBrick(true);
        if (solid(first, position - new Vector2(0, 8)) || !solid(first, position + new Vector2(0, 8)))
            throw new InvalidOperationException("Explicit half brick collision differs.");

        tile.ClearEverything();
        tile.liquid = 255;
        tile.lava(true);
        if (!Collision.LavaCollision(first, 48, 80, position, 14, 14) ||
            Collision.LavaCollision(second, 48, 80, position, 14, 14))
            throw new InvalidOperationException("Explicit lava collision crossed map ownership.");
        tile.honey(true);
        bool beforeHoney = Collision.honey, beforeShimmer = Collision.shimmer;
        if (!Collision.WetCollision(first, 48, 80, position, 14, 14, out bool honey, out bool shimmer) || !honey || shimmer ||
            Collision.WetCollision(second, 48, 80, position, 14, 14, out honey, out shimmer) || honey || shimmer ||
            Collision.honey != beforeHoney || Collision.shimmer != beforeShimmer)
            throw new InvalidOperationException("Explicit liquid query leaked world-local collision flags.");

        // The physical owner may have more allocated cells than its active world dimensions.
        first.InitializeAbsent(53, 15);
        Tile outside = first[53, 15];
        outside.type = TileID.Stone;
        outside.active(true);
        if (solid(first, new Vector2(53 * 16, 15 * 16)) || !ReferenceEquals(Main.tile, primary))
            throw new InvalidOperationException("Explicit query ignored logical world bounds or swapped Main.tile.");

        // Legacy callers still use the same native bounds and tile rules.
        for (int i = 0; i < 64; i++)
        {
            var point = new Vector2((Main.spawnTileX + i - 32) * 16, (Main.spawnTileY + i % 5 - 2) * 16);
            foreach (bool top in new[] { false, true })
                if (Collision.SolidCollision(point, 20, 40, top) != Collision.SolidCollision(primary,
                    Main.maxTilesX, Main.maxTilesY, point, 20, 40, top, Main.tileSolid, Main.tileSolidTop, TileID.Sets.Platforms))
                    throw new InvalidOperationException("Explicit solid collision drifted from the primary world.");
            if (Collision.LavaCollision(point, 20, 40) != Collision.LavaCollision(primary, Main.maxTilesX, Main.maxTilesY, point, 20, 40))
                throw new InvalidOperationException("Explicit lava collision drifted from the primary world.");
            var wet = Collision.WetCollision(point, 20, 40);
            if (wet != Collision.WetCollision(primary, Main.maxTilesX, Main.maxTilesY, point, 20, 40, out honey, out shimmer) ||
                honey != Collision.honey || shimmer != Collision.shimmer)
                throw new InvalidOperationException("Explicit wet collision drifted from the primary world.");
            var velocity = new Vector2(3, 5);
            var legacy = Collision.TileCollision(point, velocity, 20, 40);
            var scoped = Collision.TileCollision(primary, Main.maxTilesX, Main.maxTilesY, Main.tileSolid, Main.tileSolidTop, doors,
                out ceiling, out floor, point, velocity, 20, 40);
            if (legacy != scoped || ceiling != Collision.up || floor != Collision.down)
                throw new InvalidOperationException("Explicit movement drifted from the primary world.");
        }
        Collision.honey = beforeHoney;
        Collision.shimmer = beforeShimmer;
        Collision.up = beforeUp;
        Collision.down = beforeDown;
        Console.WriteLine("source-soa:explicit-world-collision:PASS");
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
