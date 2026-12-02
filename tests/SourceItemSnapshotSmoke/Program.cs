using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using TerrariaRuntime;

if (args.Length is < 2 or > 3)
{
    Console.Error.WriteLine("Usage: <developer-local fixture.wld> <existing evidence root> [expected wrapped clones: 1 or 2]");
    return 2;
}
int expectedWrappedClones = args.Length == 3 ? int.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture) : 0;
if (expectedWrappedClones != 0 && expectedWrappedClones is not (1 or 2)) throw new ArgumentOutOfRangeException(nameof(expectedWrappedClones));
string fixture = Path.GetFullPath(args[0]);
string evidence = Path.Combine(Path.GetFullPath(args[1]), "item-snapshot-" + Guid.NewGuid().ToString("N"));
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
    var previous = Main.player[0];
    try
    {
        Require(Main.dedServ && Main.netMode == 2 && Main.myPlayer != 0, "Native dedicated remote fixture");
        var player = new Player
        {
            whoAmI = 0, active = true, statLife = 400, statLifeMax = 400,
            position = new Vector2(Main.spawnTileX * 16, Main.spawnTileY * 16 - 80),
            direction = 1, gravDir = 1, IsAllowedToHoldItems = true
        };
        Main.player[0] = player;
        var wrapper = typeof(Player).GetMethod("ItemCheckWrapped", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.CreateDelegate<Action<Player, int>>() ?? throw new InvalidOperationException("Native wrapper unavailable.");
        var fields = typeof(Item).GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        player.inventory[0].SetDefaults(ItemID.WoodenSword);
        player.selectedItemState.Select(0);
        var held = player.HeldItem;
        Require(held.type == ItemID.WoodenSword, "Ordinary selected item");
        held.SetNameOverride("fixture-custom");
        held.damage = 12;
        held.knockBack = 3.25f;

        Item initial = player.lastVisualizedSelectedItem;
        wrapper(player, 0);
        Item first = player.lastVisualizedSelectedItem;
        Require(!ReferenceEquals(initial, first) && !ReferenceEquals(first, held), "Final idle snapshot is fresh and independent");
        EqualFields(fields, held, first);
        wrapper(player, 0);
        Item second = player.lastVisualizedSelectedItem;
        Require(!ReferenceEquals(second, first), "Every wrapped idle tick publishes a fresh snapshot");
        EqualFields(fields, held, second);
        held.damage = 17;
        held.SetNameOverride("changed");
        wrapper(player, 0);
        Require(first.damage == 12 && second.damage == 12 && player.lastVisualizedSelectedItem.damage == 17,
            "Previously retained snapshots are not reused or mutated");
        EqualFields(fields, held, player.lastVisualizedSelectedItem);

        // A standalone ItemCheck call has no later wrapper refresh; it still clones.
        var beforeDirect = player.lastVisualizedSelectedItem;
        held.knockBack = 4.5f;
        player.ItemCheck();
        Require(!ReferenceEquals(beforeDirect, player.lastVisualizedSelectedItem), "Direct native ItemCheck preserves clone");
        EqualFields(fields, held, player.lastVisualizedSelectedItem);

        // While animating an item that disappeared from the selected slot, the
        // prior independent snapshot must remain available to native style logic.
        player.itemAnimation = 4;
        player.itemAnimationMax = 4;
        player.itemTime = 4;
        player.itemTimeMax = 4;
        Item beforeAnim = player.lastVisualizedSelectedItem;
        held.TurnToAir();
        wrapper(player, 0);
        Require(player.itemAnimation == 3 && !ReferenceEquals(beforeAnim, player.lastVisualizedSelectedItem) &&
            beforeAnim.type == ItemID.WoodenSword && beforeAnim.knockBack == 4.5f,
            "Active animation fallback retained previous item and still published native remote snapshot");
        EqualFields(fields, held, player.lastVisualizedSelectedItem);
        Console.WriteLine(FormattableString.Invariant($"Animation: {player.itemAnimation},{player.itemTime},{player.itemLocation.X:R},{player.itemLocation.Y:R},{player.itemRotation:R},{player.compositeFrontArm.enabled},{player.compositeBackArm.enabled}"));

        // At animation end the wrapper still owns the final idle snapshot.
        player.itemAnimation = 1;
        Item ending = player.lastVisualizedSelectedItem;
        player.HeldItem.SetDefaults(ItemID.WoodenSword);
        wrapper(player, 0);
        Require(player.itemAnimation == 0 && !ReferenceEquals(ending, player.lastVisualizedSelectedItem),
            "Animation-end idle snapshot refresh");
        EqualFields(fields, player.HeldItem, player.lastVisualizedSelectedItem);

        MeasureCloneAndIdle(wrapper, player, expectedWrappedClones);
        Require(SHA256.HashData(File.ReadAllBytes(fixture)).AsSpan().SequenceEqual(original), "Original fixture unchanged");
        tested = true;
        Console.WriteLine("Source item visual snapshot smoke: PASS");
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine(ex);
        Environment.Exit(1);
    }
    finally
    {
        Main.player[0] = previous;
        Netplay.SaveOnServerExit = false;
        Netplay.Disconnect = true;
    }
}

static void EqualFields(FieldInfo[] fields, Item expected, Item actual)
{
    foreach (var field in fields)
    {
        object? lhs = field.GetValue(expected), rhs = field.GetValue(actual);
        bool equal = field.FieldType.IsValueType ? Equals(lhs, rhs) : ReferenceEquals(lhs, rhs);
        Require(equal, $"Native shallow clone field {field.Name}");
    }
}

static void MeasureCloneAndIdle(Action<Player, int> wrapped, Player player, int expectedWrappedClones)
{
    var held = player.HeldItem;
    player.itemAnimation = 0;
    player.itemTime = 0;
    const int count = 20_000;
    for (int i = 0; i < 1000; i++)
    {
        wrapped(player, 0);
        player.ItemCheck();
        GC.KeepAlive(held.Clone());
    }

    long Measure(string label, Action operation)
    {
        long before = GC.GetAllocatedBytesForCurrentThread(), start = Stopwatch.GetTimestamp();
        for (int i = 0; i < count; i++) operation();
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        double ns = Stopwatch.GetElapsedTime(start).TotalNanoseconds / count;
        Console.WriteLine(FormattableString.Invariant($"Sample {label}: {ns:F2} ns/call, {bytes / (double)count:F2} B/call"));
        return bytes;
    }

    long cloneBytes = Measure("clone", () => GC.KeepAlive(held.Clone()));
    long directBytes = Measure("direct", player.ItemCheck);
    long wrappedBytes = Measure("wrapped", () => wrapped(player, 0));
    if (expectedWrappedClones != 0)
        Require(cloneBytes > 0 && directBytes == cloneBytes && wrappedBytes == cloneBytes * expectedWrappedClones,
            "Pinned idle path preserves one public direct clone and expected wrapped count");
    Require(player.itemAnimation == 0, "Measured idle path");
}

static void Require(bool condition, string description)
{
    if (!condition) throw new InvalidOperationException(description);
}
