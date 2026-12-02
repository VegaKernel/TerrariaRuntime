using System.Diagnostics;
using System.Reflection;
using Terraria;

internal static class Program
{
    private delegate void CopyRun(Tile[,] grid, int x, int sourceY, int repeat, int activeHeight, Tile source);
    private delegate Span<Tile> ReadColumn(Tile[,] grid, int x, int activeHeight);
    private delegate void CopySpan(Span<Tile> column, int sourceY, int repeat, Tile source);
    private static readonly Type RleType = typeof(Tile).Assembly
        .GetType("TerrariaRuntime.SourceOptimizations.WorldTileRle", throwOnError: true)!;
    private static readonly ReadColumn GetColumn = RleType.GetMethod("GetColumn", BindingFlags.Static | BindingFlags.NonPublic)!
        .CreateDelegate<ReadColumn>();
    private static readonly CopySpan CopyRepeated = RleType.GetMethod("CopyRepeated", BindingFlags.Static | BindingFlags.NonPublic)!
        .CreateDelegate<CopySpan>();

    private static void Optimized(Tile[,] grid, int x, int sourceY, int repeat, int activeHeight, Tile source) =>
        CopyRepeated(GetColumn(grid, x, activeHeight), sourceY, repeat, source);

    public static int Main(string[] args)
    {
        Verify();
        if (args is ["verify-default"])
        {
            var enabled = RleType.GetProperty("Enabled", BindingFlags.Static | BindingFlags.NonPublic)!;
            const string variable = "TERRARIARUNTIME_EXPERIMENTAL_RLE_SPAN";
            string? previous = Environment.GetEnvironmentVariable(variable);
            try
            {
                Environment.SetEnvironmentVariable(variable, null);
                if (!(bool)enabled.GetValue(null)!) throw new Exception("Qualified source RLE default is disabled.");
                Environment.SetEnvironmentVariable(variable, "0");
                if ((bool)enabled.GetValue(null)!) throw new Exception("Source RLE opt-out is ignored.");
            }
            finally { Environment.SetEnvironmentVariable(variable, previous); }
            Console.WriteLine("Source RLE default and opt-out: PASS");
        }
        if (args is ["measure"]) Measure();
        return 0;
    }

    private static void Verify()
    {
        foreach (int repeat in new[] { 0, 1, 2, 7, 8, 16, 63 })
        {
            var left = Grid(3, 64);
            // Aliases intentionally include the source, another cell inside
            // the run, and a cell in a different column.
            left[1, 3] = left[1, 0];
            left[2, 9] = left[1, 5];
            var right = ClonePreservingAliases(left);
            Tile[,] identities = (Tile[,])right.Clone();
            Baseline(left, 1, 0, repeat, 64, left[1, 0]);
            Optimized(right, 1, 0, repeat, 64, right[1, 0]);
            for (int x = 0; x < right.GetLength(0); x++)
            for (int y = 0; y < right.GetLength(1); y++)
            {
                if (!ReferenceEquals(right[x, y], identities[x, y]))
                    throw new Exception("RLE copy replaced a canonical tile reference.");
                if (Fields(left[x, y]) != Fields(right[x, y]))
                    throw new Exception($"Native RLE mismatch at ({x}, {y}), repeat={repeat}.");
            }
        }

        var bounded = Grid(2, 16);
        var untouched = Fields(bounded[0, 8]);
        try
        {
            // The active-world column may be shorter than the backing array.
            Optimized(bounded, 0, 7, 2, 9, bounded[0, 7]);
            throw new Exception("Out-of-column span accepted.");
        }
        catch (InvalidDataException) { }
        if (Fields(bounded[0, 8]) != untouched) throw new Exception("Rejected run modified state.");
        Console.WriteLine("Source RLE copy parity (all fields, aliases, reference identity, bounds): PASS");
    }

    private static Tile[,] Grid(int width, int height)
    {
        var grid = new Tile[width, height];
        var random = new Random(14461);
        for (int x = 0; x < width; x++)
        for (int y = 0; y < height; y++)
            grid[x, y] = new Tile
            {
                type = (ushort)random.Next(ushort.MaxValue + 1), wall = (ushort)random.Next(ushort.MaxValue + 1),
                liquid = (byte)random.Next(256), sTileHeader = (ushort)random.Next(ushort.MaxValue + 1),
                bTileHeader = (byte)random.Next(256), bTileHeader2 = (byte)random.Next(256), bTileHeader3 = (byte)random.Next(256),
                frameX = (short)random.Next(short.MinValue, short.MaxValue + 1), frameY = (short)random.Next(short.MinValue, short.MaxValue + 1)
            };
        return grid;
    }

    private static Tile[,] ClonePreservingAliases(Tile[,] source)
    {
        var clones = new Dictionary<Tile, Tile>(ReferenceEqualityComparer.Instance);
        var result = new Tile[source.GetLength(0), source.GetLength(1)];
        for (int x = 0; x < result.GetLength(0); x++)
        for (int y = 0; y < result.GetLength(1); y++)
        {
            if (!clones.TryGetValue(source[x, y], out var tile))
                clones[source[x, y]] = tile = (Tile)source[x, y].Clone();
            result[x, y] = tile;
        }
        return result;
    }

    private static (ushort, ushort, byte, ushort, byte, byte, byte, short, short) Fields(Tile tile) =>
        (tile.type, tile.wall, tile.liquid, tile.sTileHeader, tile.bTileHeader, tile.bTileHeader2, tile.bTileHeader3, tile.frameX, tile.frameY);

    private static void Baseline(Tile[,] grid, int x, int sourceY, int repeat, int activeHeight, Tile source)
    {
        for (int i = 1; i <= repeat; i++) grid[x, sourceY + i].CopyFrom(source);
    }

    private static void Measure()
    {
        const int width = 128, height = 1025, passes = 128;
        var grid = Grid(width, height);
        foreach (int repeat in new[] { 1, 2, 4, 8, 16, 32, 64, 256, 1024 })
        {
            Run(Baseline, grid, repeat, 32);
            Run(Optimized, grid, repeat, 32);
            Console.Write($"repeat={repeat}");
            foreach (var action in new[] { (CopyRun)Baseline, Optimized, Optimized, Baseline })
            {
                long allocated = GC.GetAllocatedBytesForCurrentThread();
                long started = Stopwatch.GetTimestamp();
                long count = Run(action, grid, repeat, passes);
                double ns = Stopwatch.GetElapsedTime(started).TotalNanoseconds / count;
                long delta = GC.GetAllocatedBytesForCurrentThread() - allocated;
                Console.Write($" {ns:F2}ns/{delta}B");
            }
            Console.WriteLine();
        }
        GC.KeepAlive(grid);
    }

    private static long Run(CopyRun copy, Tile[,] grid, int repeat, int passes)
    {
        int width = grid.GetLength(0), height = grid.GetLength(1);
        long count = 0;
        for (int pass = 0; pass < passes; pass++)
        for (int x = 0; x < width; x++)
        for (int y = 0; y + repeat < height; y += repeat + 1)
        {
            copy(grid, x, y, repeat, height, grid[x, y]);
            count += repeat;
        }
        return count;
    }
}
