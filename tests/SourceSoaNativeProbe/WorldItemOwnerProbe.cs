using System.Diagnostics;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;

internal static class WorldItemOwnerProbe
{
    internal static void Verify()
    {
        const int count = 255;
        var random = new Random(14206);
        var full = new Item { type = ItemID.StoneBlock, stack = 1, maxStack = 1 };
        var empty = new Item();
        var players = new Player[count];
        for (int i = 0; i < count; i++)
        {
            var player = players[i] = new Player { active = true, width = 20, height = 42 };
            Array.Fill(player.inventory, full);
            if (i % 3 == 0) player.inventory[0] = empty;
        }

        int[] types = [ItemID.DirtBlock, 184, 1735, 1868, 58, 1734, 1867, 4143, ItemID.CopperCoin, ItemID.WoodenArrow];
        foreach (var type in types)
        {
            var item = new Item(); item.SetDefaults(type);
            var drop = new WorldItem(item) { position = new(2000, 2000) };
            for (int trial = 0; trial < 40; trial++)
            {
                for (int i = 0; i < count; i++)
                {
                    var player = players[i];
                    player.active = random.Next(5) != 0;
                    player.dead = random.Next(7) == 0;
                    player.position = new(2000 + random.Next(-3500, 3501), 2000 + random.Next(-3500, 3501));
                    player.manaMagnet = random.Next(3) == 0;
                    player.lifeMagnet = random.Next(3) == 0;
                    player.preventAllItemPickups = random.Next(7) == 0;
                    player.inventory[0] = random.Next(2) == 0 ? empty : full;
                }
                drop.grabDelayTime = trial % 2;
                drop.grabDelayPlayer = random.Next(count);
                float distance = trial % 4 == 0 ? 0 : trial % 4 == 1 ? 250 : 2000;
                Check(drop, players, distance);
            }
        }

        // Stable native index ordering for equal distances, pickup denial and
        // the strict distance limit. Include null and non-finite positions.
        var dirt = new Item(); dirt.SetDefaults(ItemID.DirtBlock);
        var tied = new WorldItem(dirt) { position = new(100, 100) };
        var left = players[0]; var right = players[1];
        left.active = right.active = true; left.dead = right.dead = false;
        left.preventAllItemPickups = right.preventAllItemPickups = false;
        left.inventory[0] = right.inventory[0] = empty;
        left.position = right.position = tied.position;
        Player[] pair = [left, right];
        if (tied.FindOwnerCandidate(pair, 1000) != 0) throw new InvalidOperationException("Owner tie changed.");
        left.inventory[0] = full;
        if (tied.FindOwnerCandidate(pair, 1000) != 1) throw new InvalidOperationException("Full inventory must not win.");
        left.IsVoidVaultEnabled = true;
        Array.Fill(left.bank4.item, full);
        left.bank4.item[0] = empty;
        Check(tied, pair, 1000);
        if (tied.FindOwnerCandidate(pair, 1000) != 0) throw new InvalidOperationException("Void vault eligibility changed.");
        left.IsVoidVaultEnabled = false;
        var unique = new Item(); unique.SetDefaults(ItemID.DirtBlock); unique.uniqueStack = true;
        var uniqueDrop = new WorldItem(unique) { position = tied.position };
        left.inventory[0] = unique; left.inventory[1] = empty;
        Check(uniqueDrop, pair, 1000);
        if (uniqueDrop.FindOwnerCandidate(pair, 1000) != 1) throw new InvalidOperationException("Unique item eligibility changed.");
        left.inventory[0] = left.inventory[1] = full;
        left.position.X = float.NaN;
        Check(tied, [left, null!, right], 1000);
        Check(tied, pair, float.NaN);
        Console.WriteLine("source-soa:item-owner-differential:PASS");

        string? scenario = Environment.GetEnvironmentVariable("SOURCE_SOA_OWNER_BENCH");
        if (scenario is not ("full-inventories" or "descending" or "no-space")) return;
        for (int i = 0; i < count; i++)
        {
            var player = players[i]; player.active = true; player.dead = false;
            player.preventAllItemPickups = false;
            player.inventory[0] = i == 0 ? empty : full;
            player.position = tied.position + new Vector2(i * 12, i * 4);
        }
        if (scenario == "full-inventories")
        {
            Benchmark(scenario, tied, players, 0);
            return;
        }
        if (scenario == "no-space")
        {
            // No eligible winner: all candidates remain inside the maximum
            // distance, so the full inventory scan is still necessary.
            foreach (Player player in players)
            {
                player.inventory[0] = full;
                player.position = tied.position;
            }
            Benchmark(scenario, tied, players, 255);
            return;
        }
        // Worst ordering: every successive candidate is closer and can take
        // the item. All inventory checks must remain, no shortcut is allowed.
        for (int i = 0; i < count; i++)
        {
            players[i].inventory[0] = empty;
            players[i].position = tied.position + new Vector2((count - 1 - i) * 4, 0);
        }
        Benchmark(scenario, tied, players, count - 1);
    }

    private static void Benchmark(string scenario, WorldItem item, Player[] players, int expected)
    {
        const int repetitions = 60000;
        Check(item, players, 2000);
        for (int i = 0; i < 50000; i++) _ = item.FindOwnerCandidate(players, 2000);
        int checksum = 0;
        long before = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        for (int i = 0; i < repetitions; i++) checksum += item.FindOwnerCandidate(players, 2000);
        double ns = Stopwatch.GetElapsedTime(start).TotalNanoseconds / repetitions;
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        if (checksum != repetitions * expected) throw new InvalidOperationException("Owner benchmark result changed.");
        Console.WriteLine(FormattableString.Invariant($"source-soa:item-owner-bench:{scenario}:ns={ns:F2}:allocated={allocated}:count={repetitions}"));
    }

    private static void Check(WorldItem item, Player[] players, float maxDistance)
    {
        int reservation = item.playerIndexTheItemIsReservedFor;
        int expected = ReferenceOwner(item, players, maxDistance);
        int actual = item.FindOwnerCandidate(players, maxDistance);
        if (actual != expected || reservation != item.playerIndexTheItemIsReservedFor)
            throw new InvalidOperationException($"Item owner changed: type {item.type}, expected {expected}, actual {actual}.");
    }

    // Reference ordering predates the distance-first optimization. Preserve the
    // same operations (including magnet reductions and strict comparison).
    private static int ReferenceOwner(WorldItem item, Player[] players, float best)
    {
        int owner = 255;
        for (int i = 0; i < Math.Min(255, players.Length); i++)
        {
            if (item.grabDelayTime > 0 && item.grabDelayPlayer == i) continue;
            Player player = players[i];
            if (player == null || !player.active || player.dead) continue;
            if (!player.CanPullItem(item, player.ItemSpace(item))) continue;
            float distance = Math.Abs(player.position.X + player.width / 2 - item.position.X - item.width / 2) +
                Math.Abs(player.position.Y + player.height / 2 - item.position.Y - item.height);
            if (player.manaMagnet && item.type is 184 or 1735 or 1868) distance -= Item.manaGrabRange;
            if (player.lifeMagnet && item.type is 58 or 1734 or 1867) distance -= Item.lifeGrabRange;
            if (item.type == 4143) distance -= Item.manaGrabRange;
            if (best > distance) { best = distance; owner = i; }
        }
        return owner;
    }
}
