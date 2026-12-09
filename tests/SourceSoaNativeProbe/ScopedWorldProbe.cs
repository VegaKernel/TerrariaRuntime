using System.IO.Compression;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.DataStructures;
using Terraria.GameContent.Tile_Entities;
using Terraria.ID;

// Test only local, independently owned native data. No socket/input replay or
// replacement of Main.tile, Main.player, or the primary object tables.
internal static class ScopedWorldProbe
{
    internal static void Verify()
    {
        VerifySections();
        VerifyTargets();
        WorldItemOwnerProbe.Verify();
        Console.WriteLine("source-soa:explicit-world-sections-and-targets:PASS");
    }

    private static void VerifySections()
    {
        var primaryMap = Main.tile;
        var primaryChests = Main.chest;
        var primarySigns = Main.sign;
        var primaryEntities = TileEntity.ByID;
        int oldChests = Chest._chestsByCoords.Count, oldEntities = primaryEntities.Count;
        int oldSigns = primarySigns.Count(x => x != null);
        var a = new ObjectFixture("alpha", 1, 2, 7, ItemID.DirtBlock);
        var b = new ObjectFixture("beta", 3, 4, 8, ItemID.StoneBlock);
        Assert(Chest.FindEmptyChest(a.Chests, 10, 10) == -1 && Chest.FindEmptyChest(b.Chests, 10, 10) == -1,
            "independent occupied chest coordinates");
        Assert(Sign.ReadSign(a.Map, a.Signs, Main.tileSign, 12, 10, false) == 2 &&
            Sign.ReadSign(b.Map, b.Signs, Main.tileSign, 12, 10, false) == 4, "independent sign coordinates");
        VerifyObjects(a);
        VerifyObjects(b);
        VerifyObjects(new ObjectFixture("gamma", 1, 2, 7, ItemID.StoneBlock)); // same native IDs as A, different contents
        VerifyObjects(a); // no reuse of another world's scratch list

        Chest.RemoveChest(a.Chests, a.ChestIndex, 1);
        Sign.KillSign(a.Signs, 12, 10);
        Assert(a.ChestIndex.Count == 0 && b.ChestIndex.Count == 1 && b.Chests[3] != null && b.Signs[4] != null,
            "scoped object removal");
        _ = Encode(a.Source, 12, 10, 1, 1);
        Assert(Sign.ReadSign(a.Map, a.Signs, Main.tileSign, 12, 10, false) == 0 &&
            a.Signs[0]!.text == "" && b.Signs[4]!.text == "beta-sign", "native missing-sign creation remains world-local");
        Assert(ReferenceEquals(Main.tile, primaryMap) && ReferenceEquals(Main.chest, primaryChests) &&
            ReferenceEquals(Main.sign, primarySigns) && ReferenceEquals(TileEntity.ByID, primaryEntities) &&
            Chest._chestsByCoords.Count == oldChests && primaryEntities.Count == oldEntities &&
            primarySigns.Count(x => x != null) == oldSigns, "primary object registries unchanged");

        // Compare actual primary serialization with explicit primary source,
        // excluding the compression header. Never route the explicit send via
        // a primary cache keyed only by coordinates.
        int px = Main.spawnTileX, py = Main.spawnTileY;
        var source = new WorldSectionSource(primaryMap, Main.maxTilesX, Main.maxTilesY, primaryChests, primarySigns,
            Chest._chestsByCoords, TileEntity.ByPosition, TileEntity.ByID, Main.tileFrameImportant, Main.tileSign);
        using var expected = new MemoryStream();
        using (var writer = new BinaryWriter(expected, System.Text.Encoding.UTF8, true))
            NetMessage.CompressTileBlock_Inner(writer, px, py, 8, 4);
        Assert(Encode(source, px, py, 8, 4).AsSpan(12).SequenceEqual(expected.ToArray()), "primary section byte parity");
    }

    private static void VerifyObjects(ObjectFixture fixture)
    {
        // Each one-tile fixture is followed by native object tables. Verify the
        // exact table entries, including native wire IDs and entity bytes.
        var chest = fixture.Chests[fixture.ChestId];
        var sign = fixture.Signs[fixture.SignId];
        Assert(Encode(fixture.Source, 10, 10, 1, 1).AsSpan().EndsWith(Tail(writer =>
        {
            writer.Write((short)1); writer.Write((short)fixture.ChestId);
            writer.Write((short)10); writer.Write((short)10); writer.Write(chest.name);
            writer.Write((short)0); writer.Write((short)0);
        })), "native chest section payload");
        Assert(Encode(fixture.Source, 12, 10, 1, 1).AsSpan().EndsWith(Tail(writer =>
        {
            writer.Write((short)0); writer.Write((short)1); writer.Write((short)fixture.SignId);
            writer.Write((short)12); writer.Write((short)10); writer.Write(sign.text); writer.Write((short)0);
        })), "native sign section payload");
        Assert(Encode(fixture.Source, 14, 10, 1, 1).AsSpan().EndsWith(Tail(writer =>
        {
            writer.Write((short)0); writer.Write((short)0); writer.Write((short)1);
            TileEntity.Write(writer, fixture.Entity);
        })), "native tile entity section payload");
    }

    private static byte[] Encode(WorldSectionSource source, int x, int y, short width, short height)
    {
        using var compressed = new MemoryStream();
        NetMessage.CompressTileBlock(source, x, y, width, height, compressed);
        compressed.Position = 0;
        using var deflate = new DeflateStream(compressed, CompressionMode.Decompress);
        using var decoded = new MemoryStream();
        deflate.CopyTo(decoded);
        return decoded.ToArray();
    }

    private static byte[] Tail(Action<BinaryWriter> write)
    {
        using var bytes = new MemoryStream();
        using (var writer = new BinaryWriter(bytes, System.Text.Encoding.UTF8, true)) write(writer);
        return bytes.ToArray();
    }

    private sealed class ObjectFixture
    {
        internal readonly TileMap Map = new(64, 96);
        internal readonly Chest[] Chests = new Chest[8];
        internal readonly Sign[] Signs = new Sign[8];
        internal readonly Dictionary<Point, Chest> ChestIndex = [];
        internal readonly int ChestId, SignId;
        internal readonly TEItemFrame Entity;
        internal readonly WorldSectionSource Source;

        internal ObjectFixture(string name, int chestId, int signId, int entityId, int itemId)
        {
            ChestId = chestId; SignId = signId;
            Block(Map, 10, 10, TileID.Containers);
            Block(Map, 12, 10, TileID.Signs);
            Block(Map, 14, 10, TileID.ItemFrame);
            Chest.Assign(Chests, ChestIndex, new Chest(chestId, 10, 10) { name = name + "-chest" });
            Signs[signId] = new Sign { x = 12, y = 10, text = name + "-sign" };
            Entity = new TEItemFrame { ID = entityId, Position = new Point16(14, 10), type = TileEntityType<TEItemFrame>.EntityTypeID };
            Entity.item.SetDefaults(itemId);
            Source = new WorldSectionSource(Map, 48, 80, Chests, Signs, ChestIndex,
                new Dictionary<Point16, TileEntity> { [Entity.Position] = Entity },
                new Dictionary<int, TileEntity> { [entityId] = Entity }, Main.tileFrameImportant, Main.tileSign);
        }
    }

    private static void VerifyTargets()
    {
        var mapA = new TileMap(64, 96);
        var mapB = new TileMap(64, 96);
        for (int x = 4; x <= 24; x++)
            for (int y = 6; y <= 20; y++)
            {
                mapA.InitializeAbsent(x, y);
                mapB.InitializeAbsent(x, y);
            }
        for (int y = 6; y <= 20; y++)
        {
            Tile wall = mapB[13, y]; wall.type = TileID.Stone; wall.active(true);
        }
        var p1 = new Player { whoAmI = 1, active = true, position = new(160, 160) };
        var p2 = new Player { whoAmI = 2, active = true, position = new(160, 160) };
        Player[] playersA = [null!, p1, null!], playersB = [null!, null!, p2];
        var n1 = new NPC { whoAmI = 1, type = NPCID.BlueSlime, active = true, lifeMax = 100, position = new(288, 160), width = 16, height = 16 };
        var n2 = new NPC { whoAmI = 2, type = NPCID.BlueSlime, active = true, lifeMax = 100, position = new(288, 160), width = 16, height = 16 };
        var sourceA = new WorldTargetSource(mapA, 48, 80, Main.tileSolid, Main.tileSolidTop, playersA, [null!, n1, null!], []);
        var sourceB = new WorldTargetSource(mapB, 48, 80, Main.tileSolid, Main.tileSolidTop, playersB, [null!, null!, n2], []);
        var searcher = new NPC { type = NPCID.BlueSlime, position = new(176, 160), width = 16, height = 16 };
        Assert(searcher.TryTargetClosest(sourceA, 100) && searcher.target == 1 && searcher.targetSetFrame == 100,
            "NPC target world A");
        Assert(searcher.TryTargetClosest(sourceB, 101) && searcher.target == 2 && searcher.targetSetFrame == 101,
            "NPC target world B");
        var reusedSlot = new Player { whoAmI = 1, active = true, position = new(192, 160) };
        var sameSlotSource = new WorldTargetSource(mapB, 48, 80, Main.tileSolid, Main.tileSolidTop, [null!, reusedSlot], [], []);
        Assert(searcher.TryTargetClosest(sameSlotSource, 101) && searcher.target == 1 && searcher.targetRect == reusedSlot.Hitbox,
            "identical native player slot resolves against selected world");
        p2.dead = true;
        Assert(!searcher.TryTargetClosest(sourceB, 102) && searcher.target == 255 && searcher.targetRect == Rectangle.Empty,
            "no fallback to another world's player");
        p2.dead = false;
        // Same tank-pet slot and position in distinct pools. The wall exists
        // only in map B, so selecting an alternate target must not use Main.tile.
        p1.tankPet = p2.tankPet = 0;
        var petA = new Projectile { active = true, owner = 1, position = new(288, 160), width = 16, height = 16 };
        var petB = new Projectile { active = true, owner = 2, position = new(288, 160), width = 16, height = 16 };
        var withPetA = new WorldTargetSource(mapA, 48, 80, Main.tileSolid, Main.tileSolidTop, playersA, [], [petA]);
        var withPetB = new WorldTargetSource(mapB, 48, 80, Main.tileSolid, Main.tileSolidTop, playersB, [], [petB]);
        Assert(searcher.TryTargetClosest(withPetA, 103) && searcher.targetRect == petA.Hitbox,
            "NPC tank pet uses supplied world A pool");
        Assert(searcher.TryTargetClosest(withPetB, 104) && searcher.targetRect == p2.Hitbox,
            "NPC tank pet obeys supplied world B obstruction");
        p1.tankPet = p2.tankPet = -1;
        var proj = new Projectile { position = new(160, 160), width = 16, height = 16 };
        Assert(Projectile.FindTargetWithLineOfSight(sourceA, proj) == 1, "projectile target world A");
        Assert(Projectile.FindTargetWithLineOfSight(sourceB, proj) == -1, "projectile blocked by world B tile map");
        proj.localNPCImmunity[1] = 1;
        Assert(Projectile.FindTargetWithLineOfSight(sourceA, proj) == -1, "native projectile immunity preserved");

        var nativeItem = new Item(); nativeItem.SetDefaults(ItemID.DirtBlock);
        var drop = new WorldItem(nativeItem) { position = new(160, 160) };
        var owner = drop.playerIndexTheItemIsReservedFor;
        Assert(drop.FindOwnerCandidate(playersA, 1000) == 1 && drop.FindOwnerCandidate(playersB, 1000) == 2 &&
            drop.playerIndexTheItemIsReservedFor == owner, "world item candidate selection without mutation");
        drop.grabDelayTime = 1; drop.grabDelayPlayer = 2;
        Assert(drop.FindOwnerCandidate(playersB, 1000) == 255, "world item pickup delay");
    }

    private static void Block(TileMap map, int x, int y, ushort type)
    {
        map.InitializeAbsent(x, y);
        Tile tile = map[x, y]; tile.type = type; tile.active(true);
    }

    private static void Assert(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException("Scoped world: " + description);
    }
}
