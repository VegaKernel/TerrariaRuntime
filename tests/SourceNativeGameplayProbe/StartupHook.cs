using Terraria;
using Terraria.ID;
using TerrariaRuntime;
using System.Security.Cryptography;
using Terraria.DataStructures;
using Terraria.GameContent.Tile_Entities;
using Terraria.Graphics.Light;
using Microsoft.Xna.Framework;

// The same native operations are compiled against both concrete and SoA
// runtimes. This hook is used only on a disposable world, never a live server.
public static class StartupHook
{
    public static void Initialize() => Hooks.Main.DedicatedWorldReady += Verify;

    private static void Verify()
    {
        const int width = 24, height = 16;
        int x = Main.spawnTileX, y = 40;
        for (int i = x - 2; i < x + width + 2; i++)
            for (int j = y - 2; j < y + height + 2; j++)
                Main.tile[i, j].ClearEverything();

        // Ordinary switch, adjacent torch and solid actuator; one activation
        // and its reversal. No timers or large circuits are involved.
        SetBlock(x, y + 1, TileID.Stone);
        SetBlock(x + 1, y + 1, TileID.Stone);
        SetBlock(x, y, TileID.Switches).wire(true);
        Tile torch = SetBlock(x + 1, y, TileID.Torches);
        torch.frameX = 0;
        torch.wire(true);
        Tile actuator = SetBlock(x + 2, y, TileID.Stone);
        actuator.wire(true);
        actuator.actuator(true);
        Wiring.HitSwitch(x, y);
        Assert(torch.active() && torch.frameX >= 66 && actuator.inActive(), $"wire activation ({torch.active()}/{torch.frameX}/{actuator.inActive()})");
        Wiring.HitSwitch(x, y);
        Assert(torch.active() && torch.frameX < 66 && !actuator.inActive(), "wire reversal");

        // Real native section serialization, not an SDK projection. The
        // dedicated server sends sections; native section decoding requires
        // client-only map state, outside this dedicated regression.
        Tile sample = SetBlock(x + 1, y + 4, TileID.Stone);
        sample.wall = WallID.Stone;
        sample.color(8);
        sample.wallColor(3);
        sample.wire2(true);
        byte[] packet = Encode(x, y + 3, 5, 3);
        Assert(packet.Length > 0 && packet.AsSpan().SequenceEqual(Encode(x, y + 3, 5, 3)), "section repeatability");

        // A normal chest on a solid floor, using vanilla placement and cleanup.
        for (int i = x + 6; i < x + 10; i++) SetBlock(i, y + 10, TileID.Stone);
        int id = WorldGen.PlaceChest(x + 7, y + 9);
        Assert(id >= 0 && Main.chest[id] is { } chest && Chest.FindChest(chest.x, chest.y) == id, "chest placement");
        var placed = Main.chest[id];
        Assert(Chest.DestroyChest(placed.x, placed.y), "empty chest cleanup");

        // A normal logic sensor tile entity; the native placement callback
        // updates frame state and the native registry, then removal clears it.
        int sx = x + 12, sy = y + 8;
        SetBlock(sx, sy, TileID.LogicSensor);
        int sensor = TELogicSensor.Hook_AfterPlacement(sx, sy);
        Assert(sensor >= 0 && TileEntity.TryGetAt<TELogicSensor>(sx, sy, out var entry) && entry.ID == sensor,
            "logic sensor registration");
        TELogicSensor.Kill(sx, sy);
        Assert(!TileEntity.TryGetAt<TELogicSensor>(sx, sy, out _), "logic sensor cleanup");

        // Native light scanner samples a small region with solid and empty
        // tiles. Compare masks; light intensity can have random variation.
        var light = new LightMap();
        light.SetSize(3, 3);
        new TileLightScanner().ExportTo(new Rectangle(x, y, 3, 3), light, default);
        Assert(light.GetMask(0, 1) == LightMaskMode.Solid && light.GetMask(0, 2) == LightMaskMode.None,
            "native light mask");

        // Small enclosed water basin. Invoke the real per-cell liquid
        // update directly: readiness precedes initialization of the active
        // tick's global queue budget. Queue scheduling is a separate test.
        int bx = x + 17, by = y + 8;
        for (int i = bx; i <= bx + 4; i++) SetBlock(i, by + 4, TileID.Stone);
        for (int j = by; j < by + 4; j++) { SetBlock(bx, j, TileID.Stone); SetBlock(bx + 4, j, TileID.Stone); }
        Main.tile[bx + 2, by].liquid = 255;
        var liquid = new Liquid { x = bx + 2, y = by };
        liquid.Update();
        int mass = 0, lower = 0;
        for (int i = bx + 1; i < bx + 4; i++)
            for (int j = by; j < by + 4; j++)
            {
                int amount = Main.tile[i, j].liquid;
                mass += amount;
                if (j > by) lower += amount;
            }
        Assert(mass > 0 && mass <= 255 && lower > 0, $"native liquid movement ({mass}/{lower})");
        Console.WriteLine($"source-native-gameplay:PASS:section:{Convert.ToHexString(SHA256.HashData(packet))}:liquid:{mass}:{lower}:sensor:PASS:light:PASS");
    }

    private static Tile SetBlock(int x, int y, ushort type)
    {
        Tile tile = Main.tile[x, y];
        tile.ClearEverything();
        tile.type = type;
        tile.active(true);
        return tile;
    }

    private static byte[] Encode(int x, int y, int width, int height)
    {
        using var bytes = new MemoryStream();
        using var writer = new BinaryWriter(bytes);
        NetMessage.CompressTileBlock_Inner(writer, x, y, width, height);
        writer.Flush();
        return bytes.ToArray();
    }

    private static void Assert(bool condition, string stage)
    {
        if (!condition) throw new InvalidOperationException("Source native gameplay regression: " + stage);
    }
}
