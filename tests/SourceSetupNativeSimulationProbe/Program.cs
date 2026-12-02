using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.Chat;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.Localization;
using Terraria.Net;
using Terraria.Net.Sockets;
using Terraria.Utilities;
using TerrariaRuntime;
using GameMain = Terraria.Main;

// Disposable source-only adaptation of Vega's FullWorldMixedCommand fixture.
// All mutations are made by the authoritative game thread after native ticks.
// Passive recording clients send no ingress and no second game loop is run.
if (args is ["bench-diagnostics"])
{
    NativeRegression.BenchmarkDiagnostics();
    return;
}
if (args is not ["serve", string report, string countText, .. string[] serverArgs] ||
    !int.TryParse(countText, out int ticks) || ticks is < 120 or > 3600)
    throw new ArgumentException("Usage: serve <report.json> <ticks> <local native server arguments>");
using var trial = new NativeTrial(report, ticks);
Hooks.Main.DedicatedWorldReady += trial.Ready;
Hooks.Main.DedicatedTickCompleted += trial.Tick;
Hooks.Main.DedicatedWorldStopping += trial.Stopping;
try
{
    (typeof(Terraria.Program).Assembly.EntryPoint ?? throw new InvalidOperationException("No candidate entry point."))
        .Invoke(null, [serverArgs]);
    trial.VerifyStopped();
}
finally
{
    Hooks.Main.DedicatedWorldReady -= trial.Ready;
    Hooks.Main.DedicatedTickCompleted -= trial.Tick;
    Hooks.Main.DedicatedWorldStopping -= trial.Stopping;
}

sealed class NativeTrial(string report, int ticks) : IDisposable
{
    private const int Players = 255, Warmup = 300, ProjectileTarget = 64, ItemTarget = 32;
    private readonly PassiveSocket[] sockets = new PassiveSocket[Players];
    private readonly Process process = Process.GetCurrentProcess();
    private readonly double[] native = new double[ticks], injection = new double[ticks],
        busy = new double[ticks], cadence = new double[ticks];
    private readonly EntitySource_DebugCommand actorSource = new();
    private Player[]? originalPlayers;
    private RemoteClient[]? originalClients;
    private bool[]? originalBroadcast;
    private bool day;
    private double time;
    private UnifiedRandom? originalRandom;
    private int thread, bossSlot = -1, warmup, measured, ready, stopped;
    private uint previousUpdate;
    private bool hasPrevious, started, finished, restored;
    private long last, begin, allocated, moves, hits, damage, messages, projectileSpawns, itemSpawns;
    private long projectileActiveSamples, itemActiveSamples, npcActiveSamples;
    private double previousInjection;
    private TimeSpan cpu, pause;
    private int gen0, gen1, gen2;
    private float x, y;
    private string? collisionDigest;

    public void Ready()
    {
        if (++ready != 1 || !GameMain.dedServ || GameMain.netMode != 2 ||
            Netplay.Clients.Any(client => client?.IsActive == true))
            throw new InvalidOperationException("Requires a fresh isolated source server.");
        thread = Environment.CurrentManagedThreadId;
        collisionDigest = NativeRegression.Verify();
        originalPlayers = (Player[])GameMain.player.Clone();
        originalClients = (RemoteClient[])Netplay.Clients.Clone();
        originalBroadcast = NetMessage.buffer.Take(Players).Select(buffer => buffer.broadcast).ToArray();
        day = GameMain.dayTime; time = GameMain.time;
        originalRandom = GameMain.rand;
        GameMain.rand = new UnifiedRandom(20261202);
        x = GameMain.spawnTileX * 16; y = GameMain.spawnTileY * 16 - 250;
        for (int i = 0; i < Players; i++)
        {
            var player = new Player
            {
                whoAmI = i, active = true, name = $"NativeP{i:D3}", statLife = 400,
                statLifeMax = 400, position = new(x, y)
            };
            GameMain.player[i] = player;
            var socket = sockets[i] = new PassiveSocket();
            var client = new RemoteClient { Id = i };
            client.Activate(socket);
            client.State = 10;
            Netplay.Clients[i] = client;
            NetMessage.buffer[i].broadcast = true;
        }
        GameMain.dayTime = false; GameMain.time = 0;
        // Like the Vega fixture, exclude native autosave from the measured
        // simulation window. This is an isolated no-save world copy.
        HookEvents.Terraria.Main.DoUpdate_AutoSave += SuppressAutoSave;
        bossSlot = NPC.NewNPC(actorSource, (int)x, (int)y - 90, NPCID.EyeofCthulhu);
        if ((uint)bossSlot >= GameMain.npc.Length) throw new InvalidOperationException("Native boss spawn failed.");
        GameMain.npc[bossSlot].life = GameMain.npc[bossSlot].lifeMax = 1_000_000;
    }

    public void Tick(TimeSpan elapsed)
    {
        VerifyThread();
        if (finished) return;
        uint update = GameMain.GameUpdateCount;
        uint delta = unchecked(update - previousUpdate);
        previousUpdate = update;
        if (!hasPrevious) { hasPrevious = true; return; }
        if (!Netplay.HasFullyConnectedClients || delta == 0)
        {
            if (started) throw new InvalidOperationException("Active fixture lost a native tick.");
            return;
        }
        if (delta != 1) throw new InvalidOperationException("Expected exactly one native simulation update.");
        long now = Stopwatch.GetTimestamp();
        if (started)
        {
            native[measured] = elapsed.TotalMilliseconds;
            injection[measured] = previousInjection;
            busy[measured] = native[measured] + previousInjection;
            cadence[measured] = Stopwatch.GetElapsedTime(last, now).TotalMilliseconds;
            measured++;
            if (measured == ticks) { Finish(now); return; }
        }
        else if (++warmup == Warmup)
        {
            foreach (var socket in sockets) socket.Reset();
            cpu = process.TotalProcessorTime;
            allocated = GC.GetTotalAllocatedBytes(true);
            pause = GC.GetTotalPauseDuration();
            gen0 = GC.CollectionCount(0); gen1 = GC.CollectionCount(1); gen2 = GC.CollectionCount(2);
            begin = now;
            started = true;
            Console.WriteLine($"NATIVE_PROFILE_MEASURE_START pid={Environment.ProcessId} managed-thread={thread}");
        }
        last = now;
        long injectStart = Stopwatch.GetTimestamp();
        Inject(started ? measured : warmup - Warmup);
        previousInjection = Stopwatch.GetElapsedTime(injectStart).TotalMilliseconds;
    }

    private void Inject(int tick)
    {
        NPC boss = GameMain.npc[bossSlot];
        if (!boss.active || boss.life <= 0) throw new InvalidOperationException("Synthetic boss fixture ended early.");

        for (int i = 0; i < Players; i++)
        {
            var client = Netplay.Clients[i];
            var player = GameMain.player[i];
            if (!client.IsActive || client.State != 10 || !ReferenceEquals(client.Socket, sockets[i]))
                throw new InvalidOperationException($"Fixture slot {i} retired.");
            client.TimeOutTimer = 0;
            player.active = true; player.dead = false; player.statLife = 400; player.immune = true; player.immuneTime = 2;
            if ((tick + i) % 6 == 0)
            {
                float angle = i * .17f + tick * .025f;
                player.position = new(x + MathF.Cos(angle) * 180, y + MathF.Sin(angle) * 100);
                player.velocity = Vector2.Zero;
                NetMessage.SendData(MessageID.PlayerControls, -1, i, null, i);
                if (started) moves++;
            }
            if ((tick + i) % 30 == 0)
            {
                int inflicted = boss.StrikeNPC(20, 0, 1, false, false, i, player);
                if (started) { hits++; damage += inflicted; }
            }
            if ((tick + i) % 120 == 0)
            {
                ChatHelper.BroadcastChatMessage(NetworkText.FromLiteral($"{player.name}: native profiling fixture"), Color.White);
                if (started) messages++;
            }
        }
        if (tick % 6 == 0) NetMessage.SendData(MessageID.SyncNPC, -1, -1, null, bossSlot);

        // Moderate, ordinary actor activity in the existing small world.
        // Cap fixture-created actors; do not generate backlogs or packet input.
        if (tick % 30 == 0)
        {
            int count = GameMain.projectile.Count(p => p.active);
            for (int n = count; n < ProjectileTarget; n++)
            {
                var position = new Vector2(x - 180 + (n % 12) * 30, y - 100 - (n / 12) * 20);
                var velocity = new Vector2(n % 2 == 0 ? 3 : -3, 1);
                int slot = Projectile.NewProjectile(actorSource, position, velocity, ProjectileID.WoodenArrowFriendly, 2, 0, GameMain.myPlayer);
                if ((uint)slot < GameMain.projectile.Length && started) projectileSpawns++;
            }
        }
        if (tick % 60 == 0)
        {
            int count = GameMain.item.Count(item => item.active);
            for (int n = count; n < ItemTarget; n++)
            {
                var position = new Vector2(x - 600 + (n % 16) * 76, y - 160 - (n / 16) * 20);
                int slot = Item.NewItem(actorSource, position, ItemID.StoneBlock);
                if ((uint)slot < GameMain.item.Length && started) itemSpawns++;
            }
        }
        if (started && tick % 6 == 0)
        {
            projectileActiveSamples += GameMain.projectile.Count(p => p.active);
            itemActiveSamples += GameMain.item.Count(item => item.active);
            npcActiveSamples += GameMain.npc.Count(n => n.active);
        }
    }

    private void Finish(long now)
    {
        double wall = Stopwatch.GetElapsedTime(begin, now).TotalMilliseconds;
        double cpuMs = (process.TotalProcessorTime - cpu).TotalMilliseconds;
        long bytes = GC.GetTotalAllocatedBytes(true) - allocated;
        double gc = (GC.GetTotalPauseDuration() - pause).TotalMilliseconds;
        if (measured != ticks || moves != (long)ticks * Players / 6 ||
            hits != (long)ticks * Players / 30 || damage <= 0 ||
            sockets.Any(s => s.Sends == 0))
            throw new InvalidOperationException("Incomplete native simulation workload.");
        var result = new
        {
            Players, WarmupTicks = Warmup, VerifiedNativeTicks = measured, WallMs = wall, TPS = measured * 1000 / wall,
            CollisionDigest = collisionDigest,
            CpuMs = cpuMs, CpuMsPerTick = cpuMs / measured, AllocatedBytes = bytes,
            GcPauseMs = gc, Gen0 = GC.CollectionCount(0) - gen0,
            Gen1 = GC.CollectionCount(1) - gen1, Gen2 = GC.CollectionCount(2) - gen2,
            WorkingSetBytes = process.WorkingSet64, PrivateBytes = process.PrivateMemorySize64,
            MovementUpdates = moves, Hits = hits, Damage = damage, Messages = messages,
            ProjectileSpawns = projectileSpawns, ItemSpawns = itemSpawns,
            MeanActiveProjectiles = projectileActiveSamples / (double)((ticks + 5) / 6),
            MeanActiveItems = itemActiveSamples / (double)((ticks + 5) / 6),
            MeanActiveNpcs = npcActiveSamples / (double)((ticks + 5) / 6),
            Sends = sockets.Sum(s => s.Sends), OutputBytes = sockets.Sum(s => s.Bytes),
            Native = Stats(native), Injection = Stats(injection), Busy = Stats(busy), Cadence = Stats(cadence),
            BusyOverruns = busy.Count(v => v > 1000d / 60),
            CadenceOverruns = cadence.Count(v => v > 1000d / 60)
        };
        finished = true;
        Restore();
        File.WriteAllText(report + ".tmp", JsonSerializer.Serialize(result));
        File.Move(report + ".tmp", report, overwrite: false);
        Console.WriteLine("NATIVE_PROFILE_MEASURE_END");
    }

    public void Stopping() { VerifyThread(); stopped++; Restore(); }

    public void VerifyStopped()
    {
        if (!finished || ready != 1 || stopped != 1) throw new InvalidOperationException("Native fixture did not stop normally.");
        File.WriteAllText(report + ".stopped", "ok");
    }

    private void VerifyThread()
    {
        if (ready != 1 || Environment.CurrentManagedThreadId != thread)
            throw new InvalidOperationException("Native trial escaped its game thread.");
    }

    private void Restore()
    {
        if (restored || originalPlayers is null || originalClients is null || originalBroadcast is null) return;
        restored = true;
        if ((uint)bossSlot < GameMain.npc.Length) GameMain.npc[bossSlot].active = false;
        for (int slot = 0; slot < Players; slot++)
            if (sockets[slot] is not null && ReferenceEquals(Netplay.Clients[slot].Socket, sockets[slot]))
                Hooks.Netplay.NotifyServerConnectionClosed(Netplay.Clients[slot], sockets[slot]);
        Array.Copy(originalClients, Netplay.Clients, originalClients.Length);
        Array.Copy(originalPlayers, GameMain.player, originalPlayers.Length);
        for (int i = 0; i < Players; i++) NetMessage.buffer[i].broadcast = originalBroadcast[i];
        GameMain.dayTime = day; GameMain.time = time;
        if (originalRandom is not null) GameMain.rand = originalRandom;
    }

    private static void SuppressAutoSave(object? sender, HookEvents.Terraria.Main.DoUpdate_AutoSaveEventArgs args) =>
        args.ContinueExecution = false;

    private static object Stats(double[] values)
    {
        double[] sorted = (double[])values.Clone(); Array.Sort(sorted);
        double P(double q) => sorted[(int)Math.Ceiling(sorted.Length * q) - 1];
        return new { MeanMs = sorted.Average(), P50Ms = P(.5), P95Ms = P(.95), P99Ms = P(.99), P999Ms = P(.999), MaxMs = sorted[^1] };
    }

    public void Dispose()
    {
        HookEvents.Terraria.Main.DoUpdate_AutoSave -= SuppressAutoSave;
        Restore();
        process.Dispose();
    }

    private sealed class PassiveSocket : ISocket, IBorrowedPacketSocket
    {
        private static readonly TcpAddress Address = new(IPAddress.Loopback, 0);
        public long Sends, Bytes;
        public void Reset() => Sends = Bytes = 0;
        public void Close() { }
        public bool IsConnected() => true;
        public bool IsDataAvailable() => false;
        public RemoteAddress GetRemoteAddress() => Address;
        public void Connect(RemoteAddress remoteAddress) => throw new NotSupportedException();
        public bool StartListening(SocketConnectionAccepted callback) => throw new NotSupportedException();
        public void StopListening() => throw new NotSupportedException();
        public void AsyncReceive(byte[] data, int offset, int size, SocketReceiveCallback callback, object? state = null) { }
        public void AsyncSend(byte[] data, int offset, int size, SocketSendCallback callback, object? state = null)
        { Sends++; Bytes += size; callback?.Invoke(state); }
        public void SendBorrowed(ReadOnlySpan<byte> packet, SocketSendCallback callback, object? state)
        { Sends++; Bytes += packet.Length; callback?.Invoke(state); }
    }
}
