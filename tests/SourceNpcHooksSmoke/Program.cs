using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Terraria;
using Terraria.DataStructures;
using Terraria.GameContent.ItemDropRules;
using Terraria.ID;
using TerrariaRuntime;
using Game = Terraria.Main;
using Generated = HookEvents.Terraria.NPC;
using Legacy = TerrariaRuntime.Hooks.NPC;

// The fixture is supplied locally and copied. The test runs on the authoritative
// world thread of the actual source-built dedicated server, not a fake NPC engine.
if (args.Length != 2)
{
    Console.Error.WriteLine("Usage: <local fixture.wld> <existing local evidence root>");
    return 2;
}
string fixture = Path.GetFullPath(args[0]);
string evidence = Path.Combine(Path.GetFullPath(args[1]), "npc-hooks-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(evidence);
string world = Path.Combine(evidence, "fixture.wld");
File.Copy(fixture, world);
byte[] original = SHA256.HashData(File.ReadAllBytes(fixture));
Directory.SetCurrentDirectory(evidence);
var listener = new TcpListener(IPAddress.Loopback, 0);
listener.Start();
int port = ((IPEndPoint)listener.LocalEndpoint).Port;
listener.Stop();

bool tested = false;
Hooks.Main.DedicatedWorldReady += RunOnGameThread;
Terraria.Program.LaunchGame([
    "-world", world, "-savedirectory", Path.Combine(evidence, "data"), "-ip", "127.0.0.1",
    "-port", port.ToString(System.Globalization.CultureInfo.InvariantCulture), "-maxplayers", "4",
    "-noupnp", "-nogns", "-lang", "1"
]);
return tested ? 0 : 1;

void RunOnGameThread()
{
    Hooks.Main.DedicatedWorldReady -= RunOnGameThread;
    try
    {
        Require(Game.dedServ && Game.netMode == 2, "Dedicated authoritative native world");
        VerifyPlayerCount();
        VerifySpawnAndAi();
        NPC transformed = SpawnFixture();
        VerifyTransform(transformed);
        VerifyTownTransform();
        VerifyStrike(transformed);
        VerifyLoot(transformed);
        VerifyKilled(transformed);
        BenchmarkUnobservedCount();
        Require(SHA256.HashData(File.ReadAllBytes(fixture)).AsSpan().SequenceEqual(original), "Original fixture unchanged");
        tested = true;
        Console.WriteLine("Source NPC hooks native smoke: PASS");
    }
    catch (Exception error)
    {
        Console.Error.WriteLine(error);
        Environment.Exit(1);
    }
    finally
    {
        Netplay.SaveOnServerExit = false;
        Netplay.Disconnect = true;
    }
}

static void VerifyPlayerCount()
{
    int expected = NPC.terraria_runtime_hook_GetActivePlayerCount();
    Require(NPC.GetActivePlayerCount() == expected, "Unobserved player count");
    int firstCalls = 0, secondCalls = 0;
    void First(object? sender, Generated.GetActivePlayerCountEventArgs hook)
    {
        Require(sender is null && hook.ContinueExecution && hook.OriginalMethod() == expected,
            "Generated static sender, original delegate and default continuation");
        firstCalls++;
        hook.HookReturnValue = 7;
        hook.ContinueExecution = false;
        Generated.GetActivePlayerCount -= Second;
    }
    void Second(object? _, Generated.GetActivePlayerCountEventArgs hook)
    {
        Require(!hook.ContinueExecution && hook.HookReturnValue == 7, "Shared multicast event object");
        secondCalls++;
    }
    Generated.GetActivePlayerCount += First;
    Generated.GetActivePlayerCount += Second;
    try
    {
        Require(NPC.GetActivePlayerCount() == 7 && firstCalls == 1 && secondCalls == 1,
            "Generated hook returns override and retains captured subscriber snapshot");
        Require(NPC.GetActivePlayerCount() == 7 && firstCalls == 2 && secondCalls == 1,
            "Unsubscribe takes effect on next invocation");
    }
    finally
    {
        Generated.GetActivePlayerCount -= First;
        Generated.GetActivePlayerCount -= Second;
    }
    Require(NPC.GetActivePlayerCount() == expected, "Original player count restored");
}

static NPC SpawnFixture()
{
    int slot = NPC.NewNPC(new EntitySource_DebugCommand(), Game.spawnTileX * 16, Game.spawnTileY * 16, NPCID.BlueSlime);
    Require((uint)slot < (uint)Game.maxNPCs && Game.npc[slot].active, "Native fixture NPC creation");
    return Game.npc[slot];
}

static void VerifySpawnAndAi()
{
    int actual = 0;
    int activeBefore = Game.npc.Count(npc => npc.active);
    void ObserveCreate(object? _, Legacy.CreateEventArgs hook) => actual++;
    void Cancel(object? _, Generated.NewNPCEventArgs hook)
    {
        hook.HookReturnValue = Game.maxNPCs;
        hook.ContinueExecution = false;
    }
    Legacy.Create += ObserveCreate;
    Generated.NewNPC += Cancel;
    try
    {
        int slot = NPC.NewNPC(new EntitySource_DebugCommand(), Game.spawnTileX * 16, Game.spawnTileY * 16, NPCID.BlueSlime);
        Require(slot == Game.maxNPCs && actual == 0 && Game.npc.Count(npc => npc.active) == activeBefore,
            "Generated NewNPC veto precedes native allocation");
    }
    finally
    {
        Legacy.Create -= ObserveCreate;
        Generated.NewNPC -= Cancel;
    }

    // A supplied instance is returned by the legacy factory seam; that seam
    // itself does not overwrite the native slot on the plugin's behalf.
    var replacement = new NPC();
    NPC priorZero = Game.npc[0];
    void Replace(object? _, Legacy.CreateEventArgs hook) => hook.Npc = replacement;
    Legacy.Create += Replace;
    try
    {
        Require(ReferenceEquals(Legacy.InvokeCreate(0, 0, new EntitySource_DebugCommand(), 0, 0, NPCID.BlueSlime,
            0, 0, 0, 0, 0, 255), replacement) && ReferenceEquals(Game.npc[0], priorZero),
            "Legacy custom instance replacement skips default slot allocation");
    }
    finally { Legacy.Create -= Replace; }

    var source = new EntitySource_DebugCommand();
    int x = Game.spawnTileX * 16, y = Game.spawnTileY * 16;
    var order = new List<string>();
    NPC? created = null;
    int selected = -1;
    void Prepare(object? _, Generated.NewNPCEventArgs hook)
    {
        Require(ReferenceEquals(hook.source, source) && hook.X == x && hook.Y == y && hook.Type == NPCID.BlueSlime,
            "Generated NewNPC initial native arguments");
        order.Add("new");
        hook.ai0 = 3.5f;
    }
    void Creating(object? _, Legacy.CreateEventArgs hook)
    {
        Require(ReferenceEquals(hook.Source, source) && hook.Ai0 == 3.5f && hook.Generation == 0,
            "Create receives the forwarded arguments before defaults");
        selected = hook.Slot;
        order.Add("create");
    }
    void Defaults(NPC npc, Generated.OnSetDefaultTypeEventArgs hook)
    {
        created = npc;
        order.Add("defaults");
        hook.OriginalMethod();
        hook.ContinueExecution = false;
    }
    void Spawned(object? _, Legacy.SpawnEventArgs hook)
    {
        Require(hook.Index == selected && ReferenceEquals(Game.npc[hook.Index], created) &&
            created!.active && created.ai[0] == 3.5f && created.target == 255,
            "Legacy spawn sees initialized NPC after allocation");
        order.Add("spawn");
    }
    Generated.NewNPC += Prepare;
    Legacy.Create += Creating;
    Generated.OnSetDefaultType += Defaults;
    Legacy.Spawn += Spawned;
    try
    {
        int index = NPC.NewNPC(source, x, y, NPCID.BlueSlime);
        Require(index == selected && order.SequenceEqual(new[] { "new", "create", "defaults", "spawn" }),
            "Expected native hook ordering");
    }
    finally
    {
        Generated.NewNPC -= Prepare;
        Legacy.Create -= Creating;
        Generated.OnSetDefaultType -= Defaults;
        Legacy.Spawn -= Spawned;
    }

    int aiCalls = 0;
    void BeforeAi(NPC npc, Generated.AIEventArgs hook)
    {
        Require(ReferenceEquals(npc, created) && hook.ContinueExecution, "Generated AI sender and default continuation");
        aiCalls++;
        npc.ai[0] = 10;
        hook.ContinueExecution = false;
    }
    Generated.AI += BeforeAi;
    try
    {
        created!.AI();
        Require(aiCalls == 1 && created.ai[0] == 10, "AI cancellation leaves plugin-owned behavior");
    }
    finally { Generated.AI -= BeforeAi; }

    void LateCancel(object? _, Legacy.SpawnEventArgs hook) => hook.Result = HookResult.Cancel;
    Legacy.Spawn += LateCancel;
    try
    {
        int index = NPC.NewNPC(source, x, y, NPCID.BlueSlime);
        Require((uint)index < (uint)Game.maxNPCs && Game.npc[index].active && !Game.npc[index].spawnNeedsSyncing,
            "Legacy late cancellation is not an allocation rollback");
        Game.npc[index].active = false;
    }
    finally { Legacy.Spawn -= LateCancel; }
    int requestedIndex = 3;
    void RedirectIndex(object? _, Legacy.SpawnEventArgs hook)
    {
        hook.Index = 4;
        hook.Result = HookResult.Cancel;
    }
    Legacy.Spawn += RedirectIndex;
    try
    {
        Require(!Legacy.InvokeSpawn(ref requestedIndex) && requestedIndex == 4, "Legacy spawn ref index is copied even after cancellation");
    }
    finally { Legacy.Spawn -= RedirectIndex; }
    created!.active = false;
}

static void VerifyTransform(NPC npc)
{
    int calls = 0;
    void Transforming(object? _, Legacy.TransformingEventArgs hook)
    {
        Require(ReferenceEquals(hook.Npc, npc) && hook.NewType == NPCID.Zombie &&
            npc.type == NPCID.Zombie && npc.ai[0] == 4.5f,
            "Shipped legacy transform hook runs after type and AI changes");
        calls++;
        hook.Result = HookResult.Cancel;
    }
    Legacy.Transforming += Transforming;
    try
    {
        npc.Transform(NPCID.Zombie, ai0: 4.5f, withReposition: false);
#if LEGACY_RUNTIME_BASELINE
        Require(calls == 0 && npc.type == NPCID.Zombie, "Legacy IL ordinary transform bypasses the hook anchor");
        Console.WriteLine("Legacy IL ordinary Transforming callback bypass reproduced; source group repairs branch coverage.");
#else
        Require(calls == 1 && npc.type == NPCID.Zombie, "Late transform cancel preserves already-applied state");
#endif
    }
    finally { Legacy.Transforming -= Transforming; }
}

static void VerifyTownTransform()
{
    NPC npc = SpawnFixture();
    int calls = 0;
    void Transforming(object? _, Legacy.TransformingEventArgs hook)
    {
        Require(ReferenceEquals(hook.Npc, npc) && hook.NewType == NPCID.GoblinTinkerer &&
            npc.type == NPCID.GoblinTinkerer && npc.ai[0] == 4,
            "Specialized town transform invokes the late hook in both runtimes");
        calls++;
        hook.Result = HookResult.Cancel;
    }
    Legacy.Transforming += Transforming;
    try
    {
        npc.Transform(NPCID.GoblinTinkerer, ai0: 4, withReposition: false);
        Require(calls == 1 && npc.type == NPCID.GoblinTinkerer, "Town transform phase matches shipped hook");
    }
    finally
    {
        Legacy.Transforming -= Transforming;
        npc.active = false;
    }
}

static void VerifyStrike(NPC npc)
{
    npc.life = npc.lifeMax = 100;
    npc.defense = 0;
    npc.realLife = -1;
    npc.takenDamageMultiplier = 1;
    npc.knockBackResist = 0;
    var observed = new List<string>();
    Entity? caller = null;
    int result = 0, requested = 0;
    void ThrowLegacy(NPC _, int __, int ___, bool ____) => throw new InvalidOperationException("fixture observer");
    void ThrowSource(NPC _, int __, int ___, bool ____, Entity? _____) => throw new InvalidOperationException("fixture observer");
    void Source(NPC target, int damage, int request, bool critical, Entity? source)
    {
        Require(ReferenceEquals(target, npc) && !critical && damage > 0, "Source-aware completed strike");
        result = damage;
        requested = request;
        caller = source;
        observed.Add("source");
    }
    void LegacyObserver(NPC target, int damage, int request, bool critical)
    {
        Require(ReferenceEquals(target, npc) && damage == result && request == requested && !critical, "Legacy completion parity");
        observed.Add("legacy");
    }
    Legacy.StrikeCompletedWithSource += ThrowSource;
    Legacy.StrikeCompletedWithSource += Source;
    Legacy.StrikeCompleted += ThrowLegacy;
    Legacy.StrikeCompleted += LegacyObserver;
    try
    {
        var player = new Player();
        int before = npc.life;
        int damage = npc.StrikeNPC(10, 0, 0, false, true, 1, player);
        Require(damage == result && requested == 10 && npc.life == before - damage && ReferenceEquals(caller, player),
            "Native damage and source survive throwing completion observers");
        Require(observed.SequenceEqual(new[] { "source", "legacy" }), "Completion order");
        observed.Clear();
        before = npc.life;
        void Cancel(NPC target, Generated.StrikeNPCEventArgs hook)
        {
            Require(ReferenceEquals(target, npc) && ReferenceEquals(hook.entity, player), "Generated strike event source");
            hook.HookReturnValue = 123;
            hook.ContinueExecution = false;
        }
        Generated.StrikeNPC += Cancel;
        try
        {
            Require(npc.StrikeNPC(10, 0, 0, false, true, 1, player) == 123 &&
                npc.life == before && observed.Count == 0, "Before strike cancellation does not perform native damage");
        }
        finally { Generated.StrikeNPC -= Cancel; }

        var projectile = new Projectile();
        void ExplicitOriginal(NPC target, Generated.StrikeNPCEventArgs hook)
        {
            hook.HookReturnValue = hook.OriginalMethod(hook.Damage, hook.knockBack, hook.hitDirection,
                hook.crit, hook.fromNet, hook.owner, hook.entity);
            hook.ContinueExecution = false;
        }
        Generated.StrikeNPC += ExplicitOriginal;
        try
        {
            damage = npc.StrikeNPC(10, 0, 0, false, true, 1, projectile);
            Require(damage == result && npc.life == before - damage && ReferenceEquals(caller, projectile) &&
                observed.SequenceEqual(new[] { "source", "legacy" }), "Explicit original continuation completes exactly once");
        }
        finally { Generated.StrikeNPC -= ExplicitOriginal; }
        observed.Clear();
        before = npc.life;
        damage = npc.StrikeNPC(10, 0, 0, false, true, 1);
        Require(damage == result && npc.life == before - damage && caller is null &&
            observed.SequenceEqual(new[] { "source", "legacy" }), "Omitted caller context remains explicitly unknown");
        observed.Clear();
        npc.active = false;
        Require(npc.StrikeNPC(10, 0, 0, false, true, 1) == 0 && observed.Count == 0, "Early zero return produces no completion");
        npc.active = true;
    }
    finally
    {
        Legacy.StrikeCompletedWithSource -= ThrowSource;
        Legacy.StrikeCompletedWithSource -= Source;
        Legacy.StrikeCompleted -= ThrowLegacy;
        Legacy.StrikeCompleted -= LegacyObserver;
    }
}

static void VerifyLoot(NPC npc)
{
    int itemIndex = -1;
    var phases = new List<HookEvent>();
    void Modify(object? _, Legacy.DropLootEventArgs hook)
    {
        Require(ReferenceEquals(hook.Npc, npc), "Loot NPC context");
        phases.Add(hook.Event);
        if (hook.Event == HookEvent.Before)
        {
            hook.Type = ItemID.DirtBlock;
            hook.Stack = 2;
        }
        else itemIndex = hook.ItemIndex;
    }
    Legacy.DropLoot += Modify;
    try { CommonCode.DropItemFromNPC(npc, ItemID.CopperCoin, 1); }
    finally { Legacy.DropLoot -= Modify; }
    Require(phases.SequenceEqual(new[] { HookEvent.Before, HookEvent.After }) &&
        (uint)itemIndex < Game.item.Length && Game.item[itemIndex].active &&
        Game.item[itemIndex].type == ItemID.DirtBlock && Game.item[itemIndex].stack == 2,
        "Native loot before/after mutation and item index");

    var source = new EntitySource_DebugCommand();
    int firstCalls = 0, afterCalls = 0;
    void ReplaceSubscriber(object? _, Legacy.DropLootEventArgs hook)
    {
        Require(hook.Event == HookEvent.Before, "First subscriber sees only before phase");
        firstCalls++;
        Legacy.DropLoot -= ReplaceSubscriber;
        Legacy.DropLoot += AfterSubscriber;
    }
    void AfterSubscriber(object? _, Legacy.DropLootEventArgs hook)
    {
        Require(hook.Event == HookEvent.After && hook.ItemIndex >= 0, "After phase uses current subscribers");
        afterCalls++;
    }
    Legacy.DropLoot += ReplaceSubscriber;
    try
    {
        _ = Legacy.InvokeDropLoot(source, (int)npc.position.X, (int)npc.position.Y, 0, 0, ItemID.DirtBlock, 1,
            true, 0, NewItemOwnership.None, null, null, npc);
        Require(firstCalls == 1 && afterCalls == 1, "DropLoot subscriber changes are visible at next phase");
    }
    finally
    {
        Legacy.DropLoot -= ReplaceSubscriber;
        Legacy.DropLoot -= AfterSubscriber;
    }

    int beforeCancel = Game.item.Count(item => item.active);
    int cancelCalls = 0;
    void CancelLoot(object? _, Legacy.DropLootEventArgs hook)
    {
        Require(hook.Event == HookEvent.Before, "Cancelled loot has no after phase");
        cancelCalls++;
        hook.Result = HookResult.Cancel;
        hook.ItemIndex = itemIndex;
    }
    Legacy.DropLoot += CancelLoot;
    try
    {
        int returned = Legacy.InvokeDropLoot(source, (int)npc.position.X, (int)npc.position.Y, 0, 0, ItemID.DirtBlock, 1,
            true, 0, NewItemOwnership.None, null, null, npc);
        Require(returned == itemIndex && cancelCalls == 1 && Game.item.Count(item => item.active) == beforeCancel,
            "Legacy loot cancellation returns provided item index without allocation");
    }
    finally { Legacy.DropLoot -= CancelLoot; }

    int cancelled = 0;
    void CancelBag(object? _, Legacy.BossBagEventArgs hook)
    {
        Require(ReferenceEquals(hook.Npc, npc), "Boss-bag NPC context");
        cancelled++;
        hook.Result = HookResult.Cancel;
    }
    int activeBefore = Game.item.Count(item => item.active);
    float valueBefore = npc.value;
    Legacy.BossBag += CancelBag;
    try { CommonCode.DropItemLocalPerClientAndSetNPCMoneyTo0(npc, ItemID.DirtBlock, 1); }
    finally { Legacy.BossBag -= CancelBag; }
    Require(cancelled == 1 && Game.item.Count(item => item.active) == activeBefore && npc.value == valueBefore,
        "Boss-bag veto occurs before native instancing and NPC money change");
}

static void VerifyKilled(NPC npc)
{
    int calls = 0;
    void Killed(object? _, Legacy.KilledEventArgs hook)
    {
        Require(ReferenceEquals(hook.Npc, npc) && npc.active && npc.life == 0, "Killed callback before deactivation");
        calls++;
    }
    Legacy.Killed += Killed;
    try
    {
        npc.life = 0;
        npc.checkDead();
        Require(calls == 1 && !npc.active, "Native killed notification and deactivation");
    }
    finally { Legacy.Killed -= Killed; }
}

static void BenchmarkUnobservedCount()
{
    int mode = Game.netMode;
    try
    {
        // A fixed ordinary branch isolates wrapper dispatch from player-array scan.
        Game.netMode = 0;
        const int iterations = 2_000_000;
        Measure("raw", NPC.terraria_runtime_hook_GetActivePlayerCount, iterations);
        Measure("wrapped", NPC.GetActivePlayerCount, iterations);
        Measure("wrapped", NPC.GetActivePlayerCount, iterations);
        Measure("raw", NPC.terraria_runtime_hook_GetActivePlayerCount, iterations);
    }
    finally { Game.netMode = mode; }
}

static void Measure(string label, Func<int> call, int iterations)
{
    for (int i = 0; i < 100_000; i++) _ = call();
    long start = Stopwatch.GetTimestamp();
    long before = GC.GetAllocatedBytesForCurrentThread();
    int sum = 0;
    for (int i = 0; i < iterations; i++) sum += call();
    long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
    double ns = Stopwatch.GetElapsedTime(start).TotalNanoseconds / iterations;
    Require(sum == iterations && bytes <= 1024, "Unobserved count dispatch must preserve result and allocate no event state");
    Console.WriteLine(FormattableString.Invariant($"Source NPC count {label}: calls={iterations}; ns/op={ns:F2}; allocated={bytes}"));
}

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}
