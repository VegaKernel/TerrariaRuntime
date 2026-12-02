using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using TerrariaRuntime;
using OnNpc = On.Terraria.NPC;
using OnProj = On.Terraria.Projectile;
using OnPlayer = On.Terraria.Player;
using OnBestiary = On.Terraria.GameContent.Bestiary.NPCKillsTracker;

if (args.Length != 2)
{
    Console.Error.WriteLine("Usage: <local fixture.wld> <existing evidence root>");
    return 2;
}

string fixture = Path.GetFullPath(args[0]);
string evidence = Path.Combine(Path.GetFullPath(args[1]), "on-gameplay-" + Guid.NewGuid().ToString("N"));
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
Hooks.Main.DedicatedWorldReady += Run;
Terraria.Program.LaunchGame([
    "-world", world, "-savedirectory", Path.Combine(evidence, "data"), "-ip", "127.0.0.1",
    "-port", port.ToString(System.Globalization.CultureInfo.InvariantCulture), "-maxplayers", "4",
    "-noupnp", "-nogns", "-lang", "1"
]);
return tested ? 0 : 1;

void Run()
{
    Hooks.Main.DedicatedWorldReady -= Run;
    try
    {
        Require(Main.dedServ && Main.netMode == 2, "Native dedicated authoritative world");
        VerifyNpcAllocation();
        VerifyProjectileBoundaries();
        VerifyPlayerBoundaries();
        VerifyBestiary();
        BenchmarkHurtReturn();
        Require(SHA256.HashData(File.ReadAllBytes(fixture)).AsSpan().SequenceEqual(original), "Unchanged developer fixture");
        tested = true;
        Console.WriteLine("Source gameplay continuation hooks smoke: PASS");
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine(ex);
        Environment.Exit(1);
    }
    finally
    {
        Netplay.SaveOnServerExit = false;
        Netplay.Disconnect = true;
    }
}

static void VerifyNpcAllocation()
{
    // Use a spare inactive slot in a disposable world; no external sessions.
    int slot = Enumerable.Range(0, Main.npc.Length - 1).Last(i => !Main.npc[i].active);
    var trace = new List<string>();
    NPC A(OnNpc.orig_NewNPCInstanceInSlot orig, int chosen, byte generation)
    {
        Require(chosen == slot, "Allocation slot argument preserved");
        trace.Add("A+");
        NPC result = orig(chosen, generation);
        trace.Add("A-");
        return result;
    }
    NPC B(OnNpc.orig_NewNPCInstanceInSlot orig, int chosen, byte generation)
    {
        trace.Add("B+");
        NPC result = orig(chosen, generation);
        trace.Add("B-");
        return result;
    }
    void Check(string expected)
    {
        NPC previous = Main.npc[slot];
        NPC result = NPC.NewNPCInstanceInSlot(slot);
        Require(!ReferenceEquals(previous, result) && ReferenceEquals(Main.npc[slot], result) && result.whoAmI == slot,
            "Actual canonical native NPC allocation");
        Require(string.Join(",", trace) == expected, $"Allocation continuation chain expected {expected}, got {string.Join(",", trace)}");
        trace.Clear();
    }
    OnNpc.hook_NewNPCInstanceInSlot multicast = A;
    multicast += B;
    OnNpc.NewNPCInstanceInSlot += multicast;
    try { Check("A+,A-,B+,B-"); }
    finally { OnNpc.NewNPCInstanceInSlot -= multicast; }
    Check("");
    OnNpc.NewNPCInstanceInSlot += A;
    OnNpc.NewNPCInstanceInSlot += B;
    try
    {
        Check("B+,A+,A-,B-");
#if !LEGACY_RUNTIME_BASELINE
        // Old HookEndpointManager can leak a detour when duplicate Add throws.
        // The source chain rejects duplicates before publication instead.
        bool rejected = false;
        try { OnNpc.NewNPCInstanceInSlot += A; }
        catch (ArgumentException) { rejected = true; }
        Require(rejected, "Duplicate registration atomically rejected");
        Check("B+,A+,A-,B-");
#endif
        OnNpc.NewNPCInstanceInSlot -= A;
        Check("B+,B-");
        OnNpc.NewNPCInstanceInSlot -= A;
        Check("B+,B-");
    }
    finally
    {
        OnNpc.NewNPCInstanceInSlot -= A;
        OnNpc.NewNPCInstanceInSlot -= B;
    }
    Check("");

#if !LEGACY_RUNTIME_BASELINE
    // An in-flight immutable chain continues across re-entrant subscription
    // removal; the next native invocation sees the replacement snapshot.
    NPC RemoveInner(OnNpc.orig_NewNPCInstanceInSlot orig, int chosen, byte generation)
    {
        trace.Add("outer");
        OnNpc.NewNPCInstanceInSlot -= A;
        return orig(chosen, generation);
    }
    OnNpc.NewNPCInstanceInSlot += A;
    OnNpc.NewNPCInstanceInSlot += RemoveInner;
    try
    {
        Check("outer,A+,A-");
        Check("outer");
    }
    finally
    {
        OnNpc.NewNPCInstanceInSlot -= A;
        OnNpc.NewNPCInstanceInSlot -= RemoveInner;
    }
    Check("");
#endif
}

static void VerifyProjectileBoundaries()
{
    Projectile? allocated = null;
    int allocations = 0, damage = 0, ending = 0;
    var box = new Rectangle(32, 32, 8, 8);
    Projectile Allocate(OnProj.orig_NewProjectileSetup orig, ProjectileKey key)
    {
        Require((int)key == (int)default(ProjectileKey), "Native default projectile key");
        allocations++;
        allocated = orig(key);
        return allocated;
    }
    void ObserveDamage(OnProj.orig_Damage_PVP orig, Projectile self, Rectangle supplied, float multiplier)
    {
        Require(ReferenceEquals(self, allocated) && supplied == box && multiplier == .75f, "Projectile self/rectangle/multiplier");
        damage++;
        orig(self, supplied, multiplier);
    }
    void ObserveEnding(OnProj.orig_Kill_ExplodeTiles orig, Projectile self)
    {
        Require(ReferenceEquals(self, allocated), "Projectile ending self");
        ending++;
        orig(self);
    }
    OnProj.NewProjectileSetup += Allocate;
    OnProj.Damage_PVP += ObserveDamage;
    OnProj.Kill_ExplodeTiles += ObserveEnding;
    try
    {
        var p = Projectile.NewProjectileSetup();
        Require(ReferenceEquals(p, allocated) && ReferenceEquals(Main.projectile[p.whoAmI], p) && allocations == 1,
            "Native canonical projectile allocation once");
        // Benign inert projectile and no PvP participants; observe the native
        // no-hit/no-tile-effect branches without constructing attack inputs.
        p.type = ProjectileID.WoodenArrowFriendly;
        p.damage = 0;
        p.owner = Main.myPlayer;
        p.Damage_PVP(box, .75f);
        p.Kill_ExplodeTiles();
        Require(damage == 1 && ending == 1, "Projectile native continuations once");
        p.active = false;
    }
    finally
    {
        OnProj.NewProjectileSetup -= Allocate;
        OnProj.Damage_PVP -= ObserveDamage;
        OnProj.Kill_ExplodeTiles -= ObserveEnding;
    }
}

static void VerifyPlayerBoundaries()
{
    // A non-playing local fixture exercises native godmode/no-PvP branches.
    // No unauthenticated or network-supplied state is involved.
    var player = new Player { creativeGodMode = true, hostile = false, statLife = 100 };
    var reason = PlayerDeathReason.ByOther(0);
    var box = new Rectangle(32, 32, 16, 16);
    var item = new Item();
    var trace = new List<string>();
    double HurtA(OnPlayer.orig_Hurt orig, Player self, PlayerDeathReason source,
        int amount, int direction, bool pvp, bool quiet, bool crit, int cooldown, bool dodgeable)
    {
        Require(ReferenceEquals(self, player) && ReferenceEquals(source, reason) &&
            amount == 8 && direction == -1 && !pvp && quiet && !crit && cooldown == -1 && !dodgeable,
            "Hurt original typed parameters forwarded");
        trace.Add("A+");
        double result = orig(self, source, amount, direction, pvp, quiet, crit, cooldown, dodgeable);
        trace.Add("A-");
        return result;
    }
    double HurtB(OnPlayer.orig_Hurt orig, Player self, PlayerDeathReason source,
        int amount, int direction, bool pvp, bool quiet, bool crit, int cooldown, bool dodgeable)
    {
        Require(amount == 4, "Hurt input argument original");
        trace.Add("B+");
        double result = orig(self, source, 8, direction, pvp, quiet, crit, cooldown, dodgeable);
        trace.Add("B-");
        return result;
    }
    int death = 0, melee = 0;
    void Death(OnPlayer.orig_KillMe orig, Player self, PlayerDeathReason source, double amount, int direction, bool pvp)
    {
        Require(ReferenceEquals(self, player) && ReferenceEquals(source, reason) && amount == 20 && direction == 1 && !pvp,
            "KillMe typed parameters");
        death++;
        orig(self, source, amount, direction, pvp);
    }
    void Melee(OnPlayer.orig_ItemCheck_MeleeHitPVP orig, Player self, Item supplied,
        Rectangle suppliedBox, int amount, float knockback)
    {
        Require(ReferenceEquals(self, player) && ReferenceEquals(supplied, item) &&
            suppliedBox == box && amount == 8 && knockback == 1f, "Melee typed parameters");
        melee++;
        orig(self, supplied, suppliedBox, amount, knockback);
    }
    OnPlayer.Hurt += HurtA;
    OnPlayer.Hurt += HurtB;
    OnPlayer.KillMe += Death;
    OnPlayer.ItemCheck_MeleeHitPVP += Melee;
    try
    {
        Require(player.Hurt(reason, 4, -1, false, true, false, -1, false) == 0 && player.statLife == 100,
            "Native godmode return preserved");
        Require(string.Join(",", trace) == "B+,A+,A-,B-", "Hurt newest-first nested continuation");
        player.KillMe(reason, 20, 1);
        player.ItemCheck_MeleeHitPVP(item, box, 8, 1f);
        Require(death == 1 && melee == 1 && !player.dead, "Native godmode death veto and non-PvP melee unchanged");
    }
    finally
    {
        OnPlayer.Hurt -= HurtB;
        OnPlayer.Hurt -= HurtA;
        OnPlayer.KillMe -= Death;
        OnPlayer.ItemCheck_MeleeHitPVP -= Melee;
    }
}

static void VerifyBestiary()
{
    int i = NPC.NewNPC(new EntitySource_DebugCommand(), Main.spawnTileX * 16, Main.spawnTileY * 16, NPCID.BlueSlime);
    Require((uint)i < (uint)Main.maxNPCs, "Spawn ordinary slime fixture");
    var npc = Main.npc[i];
    var tracker = Main.BestiaryTracker.Kills;
    int before = tracker.GetKillCount(npc), seen = 0;
    void Observe(OnBestiary.orig_RegisterKill orig, Terraria.GameContent.Bestiary.NPCKillsTracker self, NPC supplied)
    {
        Require(ReferenceEquals(self, tracker) && ReferenceEquals(supplied, npc) && tracker.GetKillCount(npc) == before,
            "Bestiary before native registration");
        orig(self, supplied);
        Require(tracker.GetKillCount(npc) == before + 1, "Bestiary native post state");
        seen++;
    }
    OnBestiary.RegisterKill += Observe;
    try
    {
        tracker.RegisterKill(npc);
        Require(seen == 1 && tracker.GetKillCount(npc) == before + 1, "One native progression increment");
    }
    finally
    {
        OnBestiary.RegisterKill -= Observe;
        npc.active = false;
    }
}

static void BenchmarkHurtReturn()
{
    // Constant godmode fixture isolates hook overhead, not combat simulation.
    var player = new Player { creativeGodMode = true };
    var reason = PlayerDeathReason.ByOther(0);
    static double Observe(OnPlayer.orig_Hurt orig, Player self, PlayerDeathReason source,
        int amount, int direction, bool pvp, bool quiet, bool crit, int cooldown, bool dodgeable) =>
        orig(self, source, amount, direction, pvp, quiet, crit, cooldown, dodgeable);
    void Sample(string kind)
    {
        const int count = 2_000_000;
        for (int i = 0; i < 100_000; i++) _ = player.Hurt(reason, 1, 1);
        long before = GC.GetAllocatedBytesForCurrentThread(), start = Stopwatch.GetTimestamp();
        double sum = 0;
        for (int i = 0; i < count; i++) sum += player.Hurt(reason, 1, 1);
        double ns = Stopwatch.GetElapsedTime(start).TotalNanoseconds / count;
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Require(sum == 0, "Native godmode return checksum");
#if !LEGACY_RUNTIME_BASELINE
        Require(bytes == 0, "Source dispatch without per-invocation allocations");
#endif
        Console.WriteLine($"Hurt {kind}: {ns:F2} ns/call, {bytes / (double)count:F2} B/call");
    }
    Sample("unobserved");
    OnPlayer.Hurt += Observe;
    try { Sample("one-continuation"); }
    finally { OnPlayer.Hurt -= Observe; }
}

static void Require(bool value, string name)
{
    if (!value) throw new InvalidOperationException(name);
}
