using Terraria;
using Terraria.IO;
using Grid = TerrariaRuntime.ICollection<Terraria.ITile>;
using Native = Terraria.Main;

internal static class TileRunParity
{
    internal static void Verify()
    {
        const int width = 4, height = 192;
        Terraria.Program.SavePath = Path.GetTempPath();
        Lang.InitializeLegacyLocalization();
        WorldFile._versionNumber = (int)Terraria.Main.curRelease;
        Native.maxTilesX = width;
        Native.maxTilesY = height;
        var reference = new TerrariaRuntime.DefaultCollection<ITile>(width, height);
        for (int x = 0; x < width; x++)
        for (int y = 0; y < height; y++)
        {
            var t = new Tile();
            if (x != 0)
            {
                t.active(true); t.type = 1; t.wall = (ushort)(33 + x);
                t.wire(true); t.wire2(true); t.wire3(true); t.wire4(true);
                t.actuator(true); t.inActive(x == 2);
                t.liquid = (byte)(x == 2 ? 130 : 230);
                t.honey(x == 3); t.color(8); t.wallColor(7);
            }
            reference[x,y] = t;
        }
        Native.tile = reference;
        byte[] Encode(bool section)
        {
            using var output = new MemoryStream();
            using var writer = new BinaryWriter(output);
            if (section) NetMessage.terraria_runtime_hook_CompressTileBlock_Inner(writer, 0, 0, width, height);
            else WorldFile.terraria_runtime_hook_SaveWorldTiles(writer);
            writer.Flush();
            return output.ToArray();
        }
        byte[] bytes = Encode(false);
        void Decode(Grid grid)
        {
            Native.tile = grid;
            using var reader = new BinaryReader(new MemoryStream(bytes));
            WorldFile.terraria_runtime_hook_LoadWorldTiles(reader, Native.tileFrameImportant);
            if (reader.BaseStream.Position != bytes.Length) throw new InvalidOperationException("Decoder byte count changed.");
        }
        for (int x = 0; x < width; x++)
        for (int y = 0; y < height; y++) reference[x,y] = new Tile();
        Decode(reference);
        var saved = Encode(false);
        var network = Encode(true);
        foreach (TileDataStore store in new TileDataStore[] {new FlatTileDataStore(width,height), new PagedTileDataStore(width,height)})
        {
            var grid = new ValueGrid(store);
            Decode(grid);
            for (int x = 0; x < width; x++)
            for (int y = 0; y < height; y++)
            {
                var t = reference[x,y];
                var expected = new TileData(t.type,t.wall,t.liquid,t.sTileHeader,t.bTileHeader,t.bTileHeader2,t.bTileHeader3,t.frameX,t.frameY);
                if (grid.ReadTileForLoad(x,y) != expected) throw new InvalidOperationException($"Tile mismatch at {x},{y}.");
            }
            if (grid.Runs == 0 || grid.Runs >= width * height) throw new InvalidOperationException("No multi-cell runs used.");
            if (!saved.AsSpan().SequenceEqual(Encode(false)) || !network.AsSpan().SequenceEqual(Encode(true)))
                throw new InvalidOperationException("Native WLD or network section bytes changed.");
        }
    }

    // Throwing reference access makes accidental materialization a deterministic failure.
    private sealed class ValueGrid(TileDataStore store) : Grid, ITileDataRuns, ITileDataSnapshots
    {
        public int Width => store.Width;
        public int Height => store.Height;
        public int Runs { get; private set; }
        public bool CanLoadTileRuns => true;
        public bool CanEncodeTileValues => true;
        public bool TryReadTileData(int x, int y, out TileData value)
        {
            value = ReadTileForLoad(x, y);
            return true;
        }
        public ITile this[int x, int y] { get => throw new InvalidOperationException("Object read"); set => throw new InvalidOperationException("Object write"); }
        public TileData ReadTileForLoad(int x, int y)
        {
            TileData value = default;
            store.VisitColumn(x, y, 1, c => value = c.Cells[0]);
            return value;
        }
        public void WriteTileRun(int x, int y, int repeats, in TileData value)
        {
            Runs++;
            var fill = value;
            store.VisitColumn(x, y, Math.Max(0, repeats) + 1, c =>
            {
                c.Cells.Fill(fill);
                for (int i = 0; i < c.Cells.Length; i++) c.SetPresent(i, true);
            });
        }
    }
}
