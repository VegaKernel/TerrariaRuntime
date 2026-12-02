using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using SourceSoaTileProbe;
using Terraria;
using TerrariaRuntime;
using Vega.Terraria.Worlds;
using Grid = TerrariaRuntime.ICollection<Terraria.Tile>;

if (args.Length != 2 || args[0] is not ("flat" or "paged" or "soa"))
    throw new ArgumentException("Usage: SourceSoaTileProbe flat|paged|soa <fixture.wld with adjacent schema-2 .vworld>");
if (!BitConverter.IsLittleEndian || Unsafe.SizeOf<PackedTile>() != 14 || Unsafe.SizeOf<RunRecord>() != 16)
    throw new PlatformNotSupportedException("The probe reads the pinned little-endian 16-byte run record.");

string mode = args[0], world = Path.GetFullPath(args[1]);
string image = Path.ChangeExtension(world, ".vworld");
var validation = VegaWorldImageReader.Validate(world, image);
if (!validation.IsValid || validation.Manifest is not { } manifest)
    throw new InvalidDataException("Fixture image validation: " + validation.Reason);
int width = manifest.MaxTilesX, height = manifest.MaxTilesY;
Grid? native = null;
SoaTileGrid? soa = null;
ForceCollect();
var before = Memory();
var init = Measure(() =>
{
    if (mode == "soa") soa = new(width, height);
    else
    {
        native = mode == "flat" ? new DefaultCollection<Tile>(width, height) : new PagedNativeTileCollection(width, height);
        for (int x = 0; x < width; x++)
        for (int y = 0; y < height; y++)
            native[x, y] = new Tile();
    }
});
var decode = Measure(() => Decode(image, manifest.TileRuns, width, height, native, soa));
ForceCollect();
var live = Memory();

// Descriptor and native-object field semantics are checked with a tiny
// private independent fixture, outside the timed canonical workload.
VerifyDescriptor();
string rawBefore = native is not null
    ? HashAll(new NativeReader(native), width, height)
    : HashAll(new SoaReader(soa!), width, height);

ulong scanChecksum = native is not null ? ScanNative(native) : ScanDescriptor(soa!);
ulong scatterChecksum = native is not null ? Scatter(new NativeReader(native), width, height)
    : Scatter(new SoaReader(soa!), width, height);
const int repetitions = 3;
var scan = Measure(() =>
{
    for (int pass = 0; pass < repetitions; pass++)
        if ((native is not null ? ScanNative(native) : ScanDescriptor(soa!)) != scanChecksum)
            throw new Exception("Repeated scan changed checksum");
}, repetitions);
var scatter = Measure(() =>
{
    for (int pass = 0; pass < repetitions; pass++)
        if ((native is not null ? Scatter(new NativeReader(native), width, height)
            : Scatter(new SoaReader(soa!), width, height)) != scatterChecksum)
            throw new Exception("Repeated scatter changed checksum");
}, repetitions);
Timing? componentScan = null;
if (soa is not null)
{
    if (ScanComponents(soa) != scanChecksum) throw new Exception("Component scan parity");
    componentScan = Measure(() =>
    {
        for (int pass = 0; pass < repetitions; pass++)
            if (ScanComponents(soa) != scanChecksum) throw new Exception("Component scan parity");
    }, repetitions);
}

string snapshotBefore = "";
var encode = Measure(() => snapshotBefore = native is not null
    ? Encode(new NativeReader(native), width, height, checked((int)manifest.TileRuns.Length))
    : Encode(new SoaReader(soa!), width, height, checked((int)manifest.TileRuns.Length)));
if (snapshotBefore != Convert.ToHexString(manifest.TileRuns.Sha256))
    throw new Exception("Re-encoded canonical section differs from real fixture");

var edit = Measure(() =>
{
    if (native is not null) EditNative(native, second: false);
    else EditDescriptor(soa!);
});
string rawAfter = native is not null
    ? HashAll(new NativeReader(native), width, height)
    : HashAll(new SoaReader(soa!), width, height);
if (rawAfter == rawBefore) throw new Exception("Fixture edit did not change fields");
string snapshotAfter = native is not null
    ? Encode(new NativeReader(native), width, height, checked((int)manifest.TileRuns.Length))
    : Encode(new SoaReader(soa!), width, height, checked((int)manifest.TileRuns.Length));
var editComponents = Measure(() =>
{
    if (native is not null) EditNative(native, second: true);
    else soa!.EditComponents();
});
string rawAfterComponents = native is not null
    ? HashAll(new NativeReader(native), width, height)
    : HashAll(new SoaReader(soa!), width, height);
if (rawAfterComponents == rawAfter) throw new Exception("Component edit did not change fields");
ForceCollect();
var end = Memory();
Console.WriteLine(JsonSerializer.Serialize(new
{
    Mode = mode, Width = width, Height = height, CellCount = (long)width * height,
    NativeTilePayloadBytes = Unsafe.SizeOf<PackedTile>(), DescriptorBytes = Unsafe.SizeOf<SoaTileGrid.TileDescriptor>(),
    Before = before, Live = live, End = end, Init = init, Decode = decode, Scan = scan, Scatter = scatter,
    ComponentScan = componentScan, Encode = encode, Edit = edit, EditComponents = editComponents,
    RawBefore = rawBefore, RawAfter = rawAfter, RawAfterComponents = rawAfterComponents, SnapshotBefore = snapshotBefore, SnapshotAfter = snapshotAfter,
    ScanChecksum = scanChecksum, ScatterChecksum = scatterChecksum
}));
GC.KeepAlive(native);
GC.KeepAlive(soa);

static void Decode(string image, WorldImageSectionEntry section, int width, int height, Grid? native, SoaTileGrid? soa)
{
    using var stream = File.OpenRead(image);
    using var reader = new BinaryReader(stream);
    stream.Position = section.Offset;
    int expectedChunks = (width + 63) / 64;
    if (reader.ReadInt32() != expectedChunks) throw new InvalidDataException("Wrong fixture chunk count");
    for (int chunk = 0; chunk < expectedChunks; chunk++)
    {
        int startX = reader.ReadInt32(), columns = reader.ReadInt32(), records = reader.ReadInt32();
        if (startX != chunk * 64 || columns != Math.Min(64, width - startX) ||
            records <= 0 || records > checked(columns * height))
            throw new InvalidDataException("Invalid fixture chunk");
        int bytes = checked(records * 16);
        if (stream.Position + bytes > section.Offset + section.Length)
            throw new InvalidDataException("Truncated fixture chunk");
        var buffer = ArrayPool<byte>.Shared.Rent(bytes);
        try
        {
            stream.ReadExactly(buffer.AsSpan(0, bytes));
            int x = startX, y = 0;
            foreach (ref readonly RunRecord run in MemoryMarshal.Cast<byte, RunRecord>(buffer.AsSpan(0, bytes)))
            {
                int count = run.Repeat + 1;
                if (x >= startX + columns || count > height - y)
                    throw new InvalidDataException("Run exceeds fixture column");
                if (soa is not null) soa.FillRun(x, y, count, run.Tile);
                else
                {
                    Tile first = native![x, y];
                    run.Tile.CopyTo(first);
                    for (int i = 1; i < count; i++) native[x, y + i].CopyFrom(first);
                }
                y += count;
                if (y == height) { x++; y = 0; }
            }
            if (x != startX + columns || y != 0) throw new InvalidDataException("Incomplete fixture chunk");
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
    if (stream.Position != section.Offset + section.Length) throw new InvalidDataException("Fixture length mismatch");
}

// Collision-like flag and liquid reads using the native bit semantics. This
// is intentionally not Terraria.Collision or an actual simulation benchmark.
[MethodImpl(MethodImplOptions.AggressiveOptimization)]
static ulong ScanNative(Grid grid)
{
    ulong checksum = 0;
    for (int x = 0; x < grid.Width; x++)
    for (int y = 0; y < grid.Height; y++)
    {
        Tile tile = grid[x, y];
        checksum += TileCollisionProbe.Key(tile.type, tile.wall, tile.sTileHeader, tile.liquid, tile.bTileHeader);
    }
    return checksum;
}

[MethodImpl(MethodImplOptions.AggressiveOptimization)]
static ulong ScanDescriptor(SoaTileGrid grid)
{
    ulong checksum = 0;
    for (int x = 0; x < grid.Width; x++)
    for (int y = 0; y < grid.Height; y++)
    {
        var tile = grid[x, y];
        ref readonly ushort flags = ref tile.Flags;
        checksum += TileCollisionProbe.Key(tile.Type, tile.Wall, flags, tile.Liquid, tile.Header1);
    }
    return checksum;
}

[MethodImpl(MethodImplOptions.AggressiveOptimization)]
static ulong ScanComponents(SoaTileGrid grid)
{
    var types = grid.Types;
    var walls = grid.Walls;
    var flags = grid.Flags;
    var liquids = grid.Liquids;
    var header1 = grid.Header1;
    ulong checksum = 0;
    for (int i = 0; i < types.Length; i++)
        checksum += TileCollisionProbe.Key(types[i], walls[i], flags[i], liquids[i], header1[i]);
    return checksum;
}

// Constrained generic calls give benchmark readers value semantics with no
// per-cell boxing/delegate. Both readers return exactly the same packed value.
[MethodImpl(MethodImplOptions.AggressiveOptimization)]
static ulong Scatter<T>(T reader, int width, int height) where T : struct, IReader
{
    ulong sum = 0;
    uint random = 4123917;
    for (int i = 0; i < 250_000; i++)
    {
        random = unchecked(random * 1664525 + 1013904223);
        int x = 1 + (int)(random % (uint)(width - 2));
        random = unchecked(random * 1664525 + 1013904223);
        int y = 1 + (int)(random % (uint)(height - 2));
        sum += reader.CollisionKey(x, y);
        sum += reader.CollisionKey(x - 1, y) + reader.CollisionKey(x + 1, y);
        sum += reader.CollisionKey(x, y - 1) + reader.CollisionKey(x, y + 1);
    }
    return sum;
}

[MethodImpl(MethodImplOptions.AggressiveOptimization)]
static void EditNative(Grid grid, bool second)
{
    ushort wall = second ? (ushort)53 : (ushort)42;
    short frameX = second ? (short)-21 : (short)-17;
    short frameY = second ? (short)31 : (short)29;
    ushort flip = second ? (ushort)0x100 : (ushort)0x400;
    byte headerFlip = second ? (byte)0x12 : (byte)0x24;
    int factor = second ? 3 : 1;
    for (int x = grid.Width / 4; x < grid.Width * 3 / 4; x++)
    for (int y = grid.Height / 4; y < grid.Height * 3 / 4; y++)
    {
        Tile tile = grid[x, y];
        tile.wall = wall;
        tile.liquid = (byte)((x * factor + y) & 0xff);
        tile.frameX = frameX;
        tile.frameY = frameY;
        tile.sTileHeader ^= flip;
        tile.bTileHeader3 ^= headerFlip;
    }
}

[MethodImpl(MethodImplOptions.AggressiveOptimization)]
static void EditDescriptor(SoaTileGrid grid)
{
    for (int x = grid.Width / 4; x < grid.Width * 3 / 4; x++)
    for (int y = grid.Height / 4; y < grid.Height * 3 / 4; y++)
    {
        var tile = grid[x, y];
        tile.Wall = 42;
        tile.Liquid = (byte)((x + y) & 0xff);
        tile.FrameX = -17;
        tile.FrameY = 29;
        tile.Flags ^= 0x400;
        tile.Header3 ^= 0x24;
    }
}

static string HashAll<T>(T reader, int width, int height) where T : struct, IReader
{
    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    var column = new byte[checked(height * 14)];
    for (int x = 0; x < width; x++)
    {
        Span<PackedTile> values = MemoryMarshal.Cast<byte, PackedTile>(column);
        for (int y = 0; y < height; y++) values[y] = reader.Read(x, y);
        hash.AppendData(column);
    }
    return Convert.ToHexString(hash.GetHashAndReset());
}

static string Encode<T>(T reader, int width, int height, int capacity) where T : struct, IReader
{
    using var output = new MemoryStream(capacity);
    using var writer = new BinaryWriter(output);
    int chunks = (width + 63) / 64;
    writer.Write(chunks);
    var runs = new List<RunRecord>();
    for (int chunk = 0; chunk < chunks; chunk++)
    {
        int startX = chunk * 64, columns = Math.Min(64, width - startX);
        runs.Clear();
        for (int x = startX; x < startX + columns; x++)
        {
            PackedTile current = reader.Read(x, 0);
            ushort repeat = 0;
            for (int y = 1; y < height; y++)
            {
                PackedTile next = reader.Read(x, y);
                if (next == current && repeat < ushort.MaxValue) repeat++;
                else
                {
                    runs.Add(new(current, repeat));
                    current = next;
                    repeat = 0;
                }
            }
            runs.Add(new(current, repeat));
        }
        writer.Write(startX); writer.Write(columns); writer.Write(runs.Count);
        writer.Write(MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(runs)));
    }
    writer.Flush();
    return Convert.ToHexString(SHA256.HashData(output.GetBuffer().AsSpan(0, checked((int)output.Length))));
}

static void VerifyDescriptor()
{
    var grid = new SoaTileGrid(2, 4);
    var descriptor = grid[1, 1];
    var alias = descriptor;
    descriptor.Type = 123;
    descriptor.FrameX = -17;
    PackedTile detached = alias.Snapshot();
    alias.Type = 321;
    if (descriptor.Type != 321 || detached.Type != 123 || detached.FrameX != -17)
        throw new Exception("Descriptor alias and detached snapshot semantics");
    var value = new PackedTile(5, 6, 7, 8, 9, 10, 11, -12, 13);
    grid.FillRun(0, 1, 2, value);
    if (grid[0, 1].Snapshot() != value || grid[0, 2].Snapshot() != value || grid[0, 0].Type != 0)
        throw new Exception("SoA component fill");
    descriptor.CopyFrom(value);
    if (alias.Snapshot() != value) throw new Exception("Ref descriptor write changed owner");
}

static void ForceCollect()
{
    GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
}

static MemorySample Memory()
{
    using var p = Process.GetCurrentProcess();
    return new(GC.GetTotalMemory(false), p.PrivateMemorySize64, p.WorkingSet64, p.PeakWorkingSet64);
}

static Timing Measure(Action action, int repetitions = 1)
{
    using var p = Process.GetCurrentProcess();
    long bytes = GC.GetTotalAllocatedBytes(precise: true);
    int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
    var cpu = p.TotalProcessorTime;
    long start = Stopwatch.GetTimestamp();
    action();
    double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    return new(elapsed / repetitions, (p.TotalProcessorTime - cpu).TotalMilliseconds / repetitions,
        GC.GetTotalAllocatedBytes(precise: true) - bytes, GC.CollectionCount(0) - g0,
        GC.CollectionCount(1) - g1, GC.CollectionCount(2) - g2, repetitions);
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal readonly record struct RunRecord(PackedTile Tile, ushort Repeat);
internal interface IReader { PackedTile Read(int x, int y); uint CollisionKey(int x, int y); }
internal readonly record struct NativeReader(Grid Grid) : IReader
{
    public PackedTile Read(int x, int y) => PackedTile.From(Grid[x, y]);
    public uint CollisionKey(int x, int y)
    {
        Tile tile = Grid[x, y];
        return TileCollisionProbe.Key(tile.type, tile.wall, tile.sTileHeader, tile.liquid, tile.bTileHeader);
    }
}
internal readonly record struct SoaReader(SoaTileGrid Grid) : IReader
{
    public PackedTile Read(int x, int y) => Grid[x, y].Snapshot();
    public uint CollisionKey(int x, int y)
    {
        var tile = Grid[x, y];
        return TileCollisionProbe.Key(tile.Type, tile.Wall, tile.Flags, tile.Liquid, tile.Header1);
    }
}
internal sealed record Timing(double Ms, double CpuMs, long AllocatedBytes, int Gc0, int Gc1, int Gc2, int Repetitions);
internal sealed record MemorySample(long ManagedBytes, long PrivateBytes, long WorkingSetBytes, long PeakWorkingSetBytes);

internal static class TileCollisionProbe
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint Key(ushort type, ushort wall, ushort flags, byte liquid, byte header1)
    {
        uint solid = (flags & 0x60) == 0x20 ? (uint)(1 + type + ((flags & 0x7000) >> 12) * 7 + ((flags & 0x400) >> 5)) : 0;
        uint wet = liquid == 0 ? 0u : (uint)(liquid + (header1 & 0x60) * 8);
        return solid + wet + wall;
    }
}
