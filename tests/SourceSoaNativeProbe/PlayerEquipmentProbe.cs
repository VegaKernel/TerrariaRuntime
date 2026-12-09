using System.Reflection;
using Terraria;
using Terraria.ID;

internal static class PlayerEquipmentProbe
{
    private static readonly string[] Fields = [
        "hasLuck_LuckyClover", "hasLuck_WiltedClover", "hasLuck_RavenFeather", "accWatch",
        "accCompass", "accDepthMeter", "accFishFinder", "accWeatherRadio", "accCalendar",
        "accThirdEye", "accJarOfSouls", "accCritterGuide", "accStopwatch", "accOreFinder",
        "accDreamCatcher", "InfoAccMechShowWires", "rulerLine", "rulerGrid", "autoPaint",
        "autoActuator", "preventAllItemPickups", "dontHurtCritters", "dontHurtNature",
        "hasLucyTheAxe", "oldStyleParkour", "selectedKite", "hasFootball"
    ];

    internal static void Verify()
    {
        // Compare the original inventory scan with the actual UpdateEquips path.
        // Both players are detached; no inventory or actor is registered in Main.
        int kite = Array.FindIndex(ItemID.Sets.IsAKite, 1, value => value);
        if (kite <= 0) throw new InvalidOperationException("No kite type found.");
        int[] accessories = [5574, 5575, 5576, 15, 393, 18, 3036, 3122, 3121, 3611, 2216,
            3624, 4346, 5323, 5095, 6190, 4743, kite];
        bool oldKite = ItemID.Sets.IsAKite[0];
        try
        {
            foreach (bool zeroIsKite in new[] { false, true })
            {
                ItemID.Sets.IsAKite[0] = zeroIsKite;
                Check([], selectedItem: 0);
                Check(accessories, selectedItem: 0);
                Check(accessories, selectedItem: accessories.Length * 2 - 1);
            }
        }
        finally { ItemID.Sets.IsAKite[0] = oldKite; }
        Console.WriteLine("source-soa:player-equipment-refresh:PASS");
        if (Environment.GetEnvironmentVariable("SOURCE_SOA_MEASURE_EQUIPMENT") == "1")
            Measure(accessories);
    }

    private static void Check(int[] types, int selectedItem)
    {
        var expected = new Player { selectedKite = -1, whoAmI = 0 };
        var actual = new Player { selectedKite = -1, whoAmI = 0 };
        expected.selectedItemState.Select(selectedItem);
        actual.selectedItemState.Select(selectedItem);
        for (int i = 0; i < types.Length; i++)
            expected.inventory[i * 2 + 1].type = actual.inventory[i * 2 + 1].type = types[i];
        expected.RefreshAutoKitingFromItemTypeAndSlot(expected.HeldItem.type, selectedItem);
        for (int i = 0; i < 58; i++)
        {
            int type = expected.inventory[i].type;
            expected.RefreshInfoAccsFromItemType(type);
            expected.RefreshMechanicalAccsFromItemType(type);
            expected.RefreshAutoKitingFromItemTypeAndSlot(type, i);
            if (type == 4743) expected.hasFootball = true;
        }
        actual.UpdateEquips(actual.whoAmI);
        foreach (string name in Fields)
        {
            var field = typeof(Player).GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!;
            if (!Equals(field.GetValue(expected), field.GetValue(actual)))
                throw new InvalidOperationException($"Inventory refresh changed {name}.");
        }
    }

    private static void Measure(int[] types)
    {
        string[] labels = ["empty", "half", "full"];
        Player[] players = new Player[labels.Length];
        for (int n = 0; n < players.Length; n++)
        {
            players[n] = new Player { selectedKite = -1, whoAmI = 0 };
            for (int i = 0; i < n * 29; i++) players[n].inventory[i].type = types[i % types.Length];
        }
        // Warm all occupancy patterns before timing to avoid comparing tier-0
        // code in the first case against later tiered-compilation results.
        for (int i = 0; i < 100_000; i++)
            foreach (var player in players) Update(player);
        const int repeats = 50_000;
        double[][] times = [new double[3], new double[3], new double[3]];
        for (int trial = 0; trial < 3; trial++)
        {
            for (int step = 0; step < players.Length; step++)
            {
                int n = (trial + step) % players.Length;
                long start = System.Diagnostics.Stopwatch.GetTimestamp();
                for (int i = 0; i < repeats; i++) Update(players[n]);
                times[n][trial] = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds * 1000 / repeats;
            }
        }
        for (int n = 0; n < players.Length; n++)
        {
            Array.Sort(times[n]);
            Console.WriteLine(FormattableString.Invariant($"source-soa:player-equipment:{labels[n]}:us={times[n][1]:F3}"));
        }
        static void Update(Player player)
        {
            player.selectedKite = -1;
            player.UpdateEquips(player.whoAmI);
        }
    }
}
