using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using EmbeddedWorldProbe;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using TerrariaRuntime;

namespace EmbeddedWorldWorker;

// The only assembly that knows native types. A new instance is loaded in
// each collectible context; the process host sees only shared DTOs.
public sealed class WorldWorker : IWorldWorker
{
    public WorldResult Run(WorldRequest request, Action<WorldObservation> report, CancellationTokenSource stop)
    {
        WorldObservation? initial = null, final = null;
        int tick = 0, x = 0, y = 40, chest = -1, npc = -1, projectile = -1, item = -1;
        uint nativeStart = 0;
        long measuredStart = 0, measuredEnd = 0;
        int preparedMethods = 0;
        double jitWarmupMs = 0;
        var duration = new double[request.Ticks];
        var trace = Environment.GetEnvironmentVariable("EMBEDDED_WORLD_TRACE") == "1"
            ? new TickTrace(request.Warmup + request.Ticks) : null;
        var context = AssemblyLoadContext.GetLoadContext(typeof(Main).Assembly)?.Name ?? "unknown";

        WorldObservation Observe(int measuredTicks) => new(request.Name, context, Environment.ProcessId,
            Environment.CurrentManagedThreadId, Main.GameUpdateCount, measuredTicks, Main.tile[x, y].type,
            Main.player[0].name, Main.chest[chest].name, npc, Main.npc[npc].type,
            projectile, Main.projectile[projectile].type, item, Main.item[item].type,
            Main.player.Take(255).Count(p => p.active));

        void Ready()
        {
            var preparation = typeof(Main).Assembly.GetType("TerrariaRuntime.DedicatedJitWarmup");
            if (preparation != null)
            {
                const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
                preparedMethods = (int)preparation.GetProperty("PreparedMethods", flags)!.GetValue(null)!;
                int skipped = (int)preparation.GetProperty("SkippedMethods", flags)!.GetValue(null)!;
                jitWarmupMs = (double)preparation.GetProperty("ElapsedMilliseconds", flags)!.GetValue(null)!;
                bool enabled = Environment.GetEnvironmentVariable("TERRARIARUNTIME_DISABLE_DEDICATED_JIT_WARMUP") != "1";
                if (skipped != 0 || (enabled ? preparedMethods < 32 : preparedMethods != 0))
                    throw new InvalidOperationException("Unexpected pre-admission JIT warmup result.");
            }
            x = Main.spawnTileX + 20;
            if (request.VerifySavedState)
            {
                chest = Array.FindIndex(Main.chest, c => c != null && c.name == request.Name &&
                    Math.Abs(c.x - (x + 4)) <= 1 && Math.Abs(c.y - (y + 3)) <= 1);
                if (chest < 0 || !Main.tile[x, y].active() || Main.tile[x, y].type != request.Marker)
                    throw new InvalidDataException("The reloaded WLD does not contain this world's persisted marker and chest.");
            }
            else
            {
                for (int i = x - 2; i <= x + 8; i++)
                    for (int j = y - 2; j <= y + 5; j++)
                        Main.tile[i, j].ClearEverything();
                var marker = Main.tile[x, y];
                marker.type = request.Marker; marker.active(true);
                for (int i = x + 3; i <= x + 6; i++)
                {
                    var floor = Main.tile[i, y + 4]; floor.type = TileID.Stone; floor.active(true);
                }
                chest = WorldGen.PlaceChest(x + 4, y + 3);
                if (chest < 0) throw new InvalidOperationException("Native test chest placement failed.");
                Main.chest[chest].name = request.Name;
            }
            var spawn = new Vector2(Main.spawnTileX * 16, Main.spawnTileY * 16 - 200);
            for (int i = 0; i < request.Players; i++)
                Main.player[i] = new Player { whoAmI = i, active = true, name = i == 0 ? request.Name : $"{request.Name}-{i}",
                    statLife = 400, statLifeMax = 400, statMana = 200, statManaMax = 200, position = spawn };
            Main.dayTime = false; Main.time = 0;
            var origin = new EntitySource_DebugCommand();
            npc = NPC.NewNPC(origin, (int)spawn.X, (int)spawn.Y - 80,
                request.Name == "A" ? NPCID.EyeofCthulhu : NPCID.KingSlime);
            if ((uint)npc >= Main.npc.Length) throw new InvalidOperationException("Native boss spawn failed.");
            Main.npc[npc].life = Main.npc[npc].lifeMax = 1_000_000;
            var markerPosition = new Vector2((x + 15) * 16, (y + 10) * 16);
            projectile = Projectile.NewProjectile(origin, markerPosition, Vector2.Zero,
                request.Name == "A" ? ProjectileID.WoodenArrowFriendly : ProjectileID.FireArrow, 0, 0, 255);
            item = Item.NewItem(origin, markerPosition, request.Marker == TileID.Stone ? ItemID.StoneBlock : ItemID.DirtBlock, noBroadcast: true);
            if ((uint)projectile >= Main.projectile.Length || (uint)item >= Main.item.Length)
                throw new InvalidOperationException("Native projectile/item allocation failed.");
            Main.projectile[projectile].timeLeft = request.Warmup + request.Ticks + 300;
            Main.projectile[projectile].tileCollide = false;
            Main.ignoreErrors = false;
            nativeStart = Main.GameUpdateCount;
            initial = Observe(0);
            report(initial); // The host's ready barrier releases all worlds together.
        }

        void Tick(TimeSpan elapsed)
        {
            tick++;
            trace?.Complete(tick, elapsed);
            if (Main.GameUpdateCount - nativeStart != tick)
                throw new InvalidOperationException("Dedicated callback did not represent a real native world update.");
            if (tick == request.Warmup) measuredStart = Stopwatch.GetTimestamp();
            int measured = tick - request.Warmup;
            if (measured <= 0) return;
            if (request.Warmup == 0 && measured == 1) measuredStart = Stopwatch.GetTimestamp();
            duration[measured - 1] = elapsed.TotalMilliseconds;
            if (measured % 60 == 0 || measured == request.Ticks)
            {
                var observed = Observe(measured);
                if (observed.TileMarker != request.Marker || observed.PlayerMarker != request.Name || observed.ChestMarker != request.Name ||
                    observed.ActivePlayers != request.Players)
                    throw new InvalidOperationException("Native world state changed across the isolated context boundary.");
                report(observed);
                if (measured == request.Ticks)
                {
                    final = observed;
                    measuredEnd = Stopwatch.GetTimestamp();
                    stop.Cancel(); // normal native loop exit and save, not thread abortion
                }
            }
        }

        Hooks.Main.DedicatedWorldReady += Ready;
        Hooks.Main.DedicatedTickCompleted += Tick;
        if (trace != null) HookEvents.Terraria.Main.Update += trace.BeforeUpdate;
        try { EmbeddedWorldHost.Run(request.WorldPath, request.SaveDirectory, request.SaveOnStop, stop.Token); }
        finally
        {
            if (trace != null) HookEvents.Terraria.Main.Update -= trace.BeforeUpdate;
            Hooks.Main.DedicatedWorldReady -= Ready;
            Hooks.Main.DedicatedTickCompleted -= Tick;
        }
        if (initial is null || final is null || final.MeasuredTicks != request.Ticks)
            throw new InvalidOperationException("Native world stopped before its requested simulation count.");
        double wall = Stopwatch.GetElapsedTime(measuredStart, measuredEnd).TotalMilliseconds;
        trace?.Save(Path.Combine(Path.GetDirectoryName(request.WorldPath)!, "ticks.csv"));
        Array.Sort(duration);
        double P(double p) => duration[Math.Clamp((int)Math.Ceiling(duration.Length * p) - 1, 0, duration.Length - 1)];
        return new(initial, final, tick, wall, P(.5), P(.95), P(.99), P(.999), duration[^1], duration.Count(x => x > 1000d / 60), preparedMethods, jitWarmupMs);
    }
}
