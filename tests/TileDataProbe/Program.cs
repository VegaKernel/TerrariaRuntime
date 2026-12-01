using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Terraria;

if (args is ["verify-decoder"])
{
    TileRunParity.Verify();
    Console.WriteLine("Native world decoder matched the reference for flat and paged storage without object access.");
    return;
}
if (args is ["verify"])
{
    Verify(new FlatTileDataStore(129, 131));
    Verify(new PagedTileDataStore(129, 131));
    TileDataStore first = new PagedTileDataStore(1,1), selected = first;
    selected.VisitColumn(0, 0, 1, oldColumn =>
    {
        ref var borrowed = ref oldColumn.Cells[0];
        selected = new FlatTileDataStore(1,1);
        selected.VisitColumn(0, 0, 1, c => c.Cells[0].Type = 22);
        borrowed.Type = 11;
    });
    first.VisitColumn(0, 0, 1, c => { if (c.Cells[0].Type != 11) throw new InvalidOperationException("Old borrow moved."); });
    selected.VisitColumn(0, 0, 1, c => { if (c.Cells[0].Type != 22) throw new InvalidOperationException("Replacement corrupted."); });
    var original = new Tile();
    TileData data = default;
    for (int i = 0; i <= ushort.MaxValue; i++)
    {
        original.sTileHeader = data.STileHeader = (ushort)i;
        original.bTileHeader = data.BTileHeader = (byte)i;
        original.bTileHeader2 = data.BTileHeader2 = (byte)(i >> 8);
        original.bTileHeader3 = data.BTileHeader3 = (byte)(i ^ (i >> 8));
        if (data.active() != original.active() || data.inActive() != original.inActive() ||
            data.wire() != original.wire() || data.actuator() != original.actuator() ||
            data.wallFrameX() != original.wallFrameX() || data.slope() != original.slope())
            throw new InvalidOperationException($"Header mismatch at {i}.");
        bool set = (i & 1) == 0;
        data.actuator(set); original.actuator(set);
        data.wire(set); original.wire(set);
        data.slope((byte)(i & 7)); original.slope((byte)(i & 7));
        if (original.sTileHeader != data.STileHeader || original.bTileHeader3 != data.BTileHeader3)
            throw new InvalidOperationException($"Mutation mismatch at {i}.");
    }
    Console.WriteLine($"TileData ({Unsafe.SizeOf<TileData>()} bytes): store boundaries, ownership and 65536 header cases passed.");
    return;
}
if (args.Length != 2 || args[0] is not ("flat" or "paged"))
    throw new ArgumentException("Expected verify or flat|paged small|medium|large.");
var (width, height) = args[1] switch
{
    "small" => (4200, 1200), "medium" => (6400, 1800), "large" => (8400, 2400),
    _ => throw new ArgumentException("Unknown world size.")
};
long before = GC.GetTotalMemory(true);
TileDataStore grid = args[0] == "flat" ? new FlatTileDataStore(width, height) : new PagedTileDataStore(width, height);
int x = 0, y = 0;
TileColumnAction fill = column =>
{
    for (int i = 0; i < column.Cells.Length; i++, y++)
    {
        ref var cell = ref column.Cells[i];
        cell.Type = (ushort)((x * 17 + y) & 1023);
        cell.STileHeader = (ushort)(x ^ y);
        column.SetPresent(i, true);
    }
};
long sum = 0;
TileColumnAction scan = column =>
{
    foreach (ref readonly var tile in column.Cells)
        sum += (tile.STileHeader & 0x60) == 0x20 ? tile.Type : 0;
};
long fillStart = Stopwatch.GetTimestamp();
for (x = 0; x < width; x++) { y = 0; grid.VisitColumn(x, 0, height, fill); }
double fillMs = Stopwatch.GetElapsedTime(fillStart).TotalMilliseconds;
long retained = GC.GetTotalMemory(true) - before;
void Scan()
{
    sum = 0;
    for (int col = 0; col < width; col++) grid.VisitColumn(col, 0, height, scan);
}
Scan();
long expected = sum;
var times = new double[9];
long allocated = GC.GetAllocatedBytesForCurrentThread();
for (int pass = 0; pass < times.Length; pass++)
{
    long start = Stopwatch.GetTimestamp();
    Scan();
    times[pass] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    if (sum != expected) throw new InvalidOperationException("Scan checksum changed.");
}
allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
Array.Sort(times);
TileColumnAction toggle = column =>
{
    foreach (ref var tile in column.Cells) tile.STileHeader ^= 0x60;
};
void Toggle()
{
    for (int col = 0; col < width; col++) grid.VisitColumn(col, 0, height, toggle);
}
var updates = new double[8];
Toggle(); Toggle();
long mutateAllocated = GC.GetAllocatedBytesForCurrentThread();
for (int i = 0; i < updates.Length; i++)
{
    long start = Stopwatch.GetTimestamp();
    Toggle();
    updates[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
}
mutateAllocated = GC.GetAllocatedBytesForCurrentThread() - mutateAllocated;
Scan();
if (sum != expected) throw new InvalidOperationException("Mutation roundtrip changed the payload.");
Array.Sort(updates);
Console.WriteLine(JsonSerializer.Serialize(new { layout = args[0], size = args[1], width, height,
    stride = Unsafe.SizeOf<TileData>(), retained, fillMs, scanMs = times[4], allocated,
    mutateMs = (updates[3] + updates[4]) / 2, mutateAllocated, checksum = sum }));
GC.KeepAlive(grid);

static void Verify(TileDataStore store)
{
    int offset = 0;
    store.VisitColumn(128, 60, 71, column =>
    {
        for (int i = 0; i < column.Cells.Length; i++, offset++)
        {
            if (column.IsPresent(i)) throw new InvalidOperationException("New cell present.");
            column.SetPresent(i, true);
            ref var tile = ref column.Cells[i];
            tile.Type = (ushort)(offset + 1);
            if ((offset & 1) == 0) column.SetPresent(i, false);
        }
    });
    offset = 0;
    store.VisitColumn(128, 60, 71, column =>
    {
        for (int i = 0; i < column.Cells.Length; i++, offset++)
        {
            bool expected = (offset & 1) != 0;
            if (column.IsPresent(i) != expected || column.Cells[i].Type != (expected ? offset + 1 : 0))
                throw new InvalidOperationException("Missing, air and populated cells must be distinguishable.");
        }
    });
    if (offset != 71) throw new InvalidOperationException("Missing column segment.");
    store.VisitColumn(0, 131, 0, _ => throw new InvalidOperationException("Empty slice invoked callback."));
    try { store.VisitColumn(128, 130, 2, _ => { }); throw new Exception("Bounds check missing."); }
    catch (ArgumentOutOfRangeException) { }
    bool denied = false;
    var worker = new Thread(() =>
    {
        try { store.VisitColumn(0, 0, 1, _ => { }); }
        catch (InvalidOperationException) { denied = true; }
    });
    worker.Start(); worker.Join();
    if (!denied) throw new InvalidOperationException("Worker obtained a writable world reference.");
}
