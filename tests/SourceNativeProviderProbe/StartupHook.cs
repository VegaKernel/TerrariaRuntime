using System.Buffers.Binary;
using System.Security.Cryptography;
using Terraria;
using TerrariaRuntime;
using Grid = TerrariaRuntime.ICollection<Terraria.Tile>;

// This fixture deliberately does not introduce an ITile proxy. The native
// source calls a provider once for the concrete Tile reference, which retains
// its normal object lifetime and identity.
public static class StartupHook
{
    private static PagedFixture? installed;

    public static void Initialize()
    {
        bool paged = Environment.GetEnvironmentVariable("SOURCE_PROVIDER_MODE") == "paged";
        VerifyReferences(new DefaultCollection<Tile>(130, 130));
        VerifyReferences(new PagedFixture(130, 130));
        if (paged)
        {
            DefaultCollection<Tile>.OnCreateCollection += Create;
        }
        Hooks.Main.DedicatedWorldReady += () =>
        {
            Grid grid = Main.tile;
            if (paged && !ReferenceEquals(grid, installed))
                throw new InvalidOperationException("Paged fixture was not installed at native construction.");
            if (!paged && grid.GetType() != typeof(DefaultCollection<Tile>))
                throw new InvalidOperationException("Unexpected default provider.");
            if (grid.Width < Main.maxTilesX || grid.Height < Main.maxTilesY)
                throw new InvalidOperationException("Canonical dimensions changed.");
            Console.WriteLine($"source-provider:mode:{(paged ? "paged" : "flat")}");
            Console.WriteLine($"source-provider:sha256:{HashActiveTiles(grid)}");
            Console.WriteLine($"source-provider:private-bytes:{System.Diagnostics.Process.GetCurrentProcess().PrivateMemorySize64}");
        };
    }

    private static Grid Create(int width, int height, string source)
    {
        if (source != "System.Void Terraria.Main::.cctor()")
            return null!;
        DefaultCollection<Tile>.OnCreateCollection -= Create;
        return installed = new PagedFixture(width, height);
    }

    private static void VerifyReferences(Grid grid)
    {
        if (grid[0, 0] is not null)
            throw new InvalidOperationException("Untouched cells must remain null.");
        var original = new Tile { type = 123, wall = 456, frameX = -17, liquid = 42 };
        grid[0, 0] = original;
        grid[64, 64] = original;
        var detached = grid[0, 0];
        detached.type = 321;
        if (!ReferenceEquals(grid[64, 64], original) || grid[64, 64].type != 321)
            throw new InvalidOperationException("Native alias semantics changed.");
        grid[0, 0] = null!;
        if (grid[0, 0] is not null || detached.wall != 456 || grid[64, 64].frameX != -17)
            throw new InvalidOperationException("A detached native reference did not survive reassignment.");
        try
        {
            _ = grid[130, 0];
            throw new InvalidOperationException("Out-of-bounds cell was accepted.");
        }
        catch (IndexOutOfRangeException) { }
    }

    private static string HashActiveTiles(Grid grid)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var column = new byte[checked(Main.maxTilesY * 15)];
        for (int x = 0; x < Main.maxTilesX; x++)
        {
            for (int y = 0; y < Main.maxTilesY; y++)
            {
                Span<byte> data = column.AsSpan(y * 15, 15);
                var tile = grid[x, y];
                if (tile is null)
                {
                    data.Clear();
                    continue;
                }
                data[0] = 1;
                BinaryPrimitives.WriteUInt16LittleEndian(data[1..], tile.type);
                BinaryPrimitives.WriteUInt16LittleEndian(data[3..], tile.wall);
                BinaryPrimitives.WriteInt16LittleEndian(data[5..], tile.frameX);
                BinaryPrimitives.WriteInt16LittleEndian(data[7..], tile.frameY);
                BinaryPrimitives.WriteUInt16LittleEndian(data[9..], tile.sTileHeader);
                data[11] = tile.liquid;
                data[12] = tile.bTileHeader;
                data[13] = tile.bTileHeader2;
                data[14] = tile.bTileHeader3;
            }
            sha.AppendData(column);
        }
        return Convert.ToHexString(sha.GetHashAndReset());
    }

    // Test-only sparse reference provider with the same 64x64 page ownership
    // semantics as Vega's Paged implementation, but concrete Tile references.
    private sealed class PagedFixture : Grid
    {
        private const int Shift = 6, Mask = 63, Size = 64;
        private readonly Tile?[]?[] pages;
        private readonly int rows;
        public int Width { get; }
        public int Height { get; }

        public PagedFixture(int width, int height)
        {
            Width = width;
            Height = height;
            rows = (height + Mask) >> Shift;
            pages = new Tile?[checked(((width + Mask) >> Shift) * rows)][];
        }

        public Tile this[int x, int y]
        {
            get
            {
                var page = Volatile.Read(ref pages[Page(x, y)]);
                return page is null ? null! : Volatile.Read(ref page[Cell(x, y)])!;
            }
            set
            {
                int index = Page(x, y);
                var page = Volatile.Read(ref pages[index]);
                if (page is null)
                {
                    if (value is null) return;
                    var created = new Tile?[Size * Size];
                    page = Interlocked.CompareExchange(ref pages[index], created, null) ?? created;
                }
                Volatile.Write(ref page[Cell(x, y)], value);
            }
        }

        private int Page(int x, int y)
        {
            if ((uint)x >= (uint)Width || (uint)y >= (uint)Height)
                throw new IndexOutOfRangeException();
            return (x >> Shift) * rows + (y >> Shift);
        }

        private static int Cell(int x, int y) => ((x & Mask) << Shift) + (y & Mask);
    }
}
