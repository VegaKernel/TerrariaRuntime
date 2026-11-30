using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using Terraria;
using Native = Terraria.Main;

if (args.Length != 1 || args[0] is not ("native" or "packed" or "verify"))
    throw new ArgumentException("Expected native, packed or verify.");
Terraria.Program.SavePath = Path.GetTempPath();
bool verify = args[0] == "verify";
int width = verify ? 256 : 6400, height = verify ? 160 : 1800;
Native.maxTilesX = width;
Native.maxTilesY = height;
Native.tileSolid[1] = Native.tileSolid[2] = true;
Native.tileSolidTop[1] = false;
Native.tileSolidTop[2] = true;
if (Unsafe.SizeOf<Cell>() != 14) throw new InvalidOperationException("Unexpected packed tile size.");

long before = GC.GetTotalMemory(true);
PackedGrid? packed = args[0] != "native" ? new(width, height) : null;
bool native = args[0] != "packed";
if (native) Native.tile = new TerrariaRuntime.DefaultCollection<ITile>(width, height);
for (int x = 0; x < width; x++)
    for (int y = 0; y < height; y++)
    {
        uint hash = unchecked((uint)x * 2654435761u ^ (uint)y * 2246822519u);
        if (hash % 191 == 0) continue; // A missing cell ends the native query immediately.
        ushort type = (ushort)(hash % 3);
        bool active = (hash & 7) == 0, actuated = (hash & 16) != 0;
        if (native)
        {
            var tile = new Tile { type = type };
            tile.active(active);
            tile.inActive(actuated);
            Native.tile[x, y] = tile;
        }
        packed?.Set(x, y, type, active, actuated);
    }
long retained = GC.GetTotalMemory(true) - before;
const int queries = 65536;
var cases = new (int left, int right, int top, int bottom)[queries];
var random = new Random(329);
for (int i = 0; i < cases.Length; i++)
{
    int x = random.Next(-1, width), y = random.Next(-1, height);
    cases[i] = (x, x + random.Next(8), y, y + random.Next(12));
}

long Run()
{
    long checksum = 0;
    foreach (var (left, right, top, bottom) in cases)
    {
        bool solid;
        if (packed is null) solid = Collision.SolidTiles(left, right, top, bottom);
        else
        {
            solid = packed.SolidTiles(left, right, top, bottom);
            if (verify && solid != Collision.SolidTiles(left, right, top, bottom))
                throw new InvalidOperationException($"Collision mismatch at {left},{top}..{right},{bottom}.");
        }
        checksum = unchecked(checksum * 31 + (solid ? 1 : 0));
    }
    return checksum;
}
long expected = Run();
if (verify) { Console.WriteLine($"Matched {queries} native collision queries."); return; }
for (int i = 0; i < 3; i++) Run();
var durations = new double[9];
long scanBytes = GC.GetAllocatedBytesForCurrentThread();
for (int i = 0; i < durations.Length; i++)
{
    long start = Stopwatch.GetTimestamp();
    if (Run() != expected) throw new InvalidOperationException("Unstable collision checksum.");
    durations[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
}
scanBytes = GC.GetAllocatedBytesForCurrentThread() - scanBytes;
Array.Sort(durations);
Console.WriteLine(JsonSerializer.Serialize(new { variant = args[0], width, height, queries, retained,
    medianMs = durations[durations.Length / 2], scanBytes, checksum = expected }));
GC.KeepAlive(packed);

[StructLayout(LayoutKind.Sequential, Pack = 1)]
struct Cell
{
    public ushort Type, Wall, Header;
    public short FrameX, FrameY;
    public byte Liquid, Header1, Header2, Header3;
}

// Isolated value-storage prototype for the four-integer Collision.SolidTiles overload.
sealed class PackedGrid(int width, int height)
{
    private readonly Cell[] cells = new Cell[checked(width * height)];
    private readonly uint[] present = new uint[(checked(width * height) + 31) / 32];
    public void Set(int x, int y, ushort type, bool active, bool actuated)
    {
        int index = x * height + y;
        present[index >> 5] |= 1u << (index & 31);
        cells[index].Type = type;
        cells[index].Header = (ushort)((active ? 0x20 : 0) | (actuated ? 0x40 : 0));
    }

    public bool SolidTiles(int left, int right, int top, int bottom)
    {
        if (left < 0 || right >= width || top < 0 || bottom >= height - 40) return true;
        for (int x = left; x <= right; x++)
        {
            int index = x * height + top;
            for (int y = top; y <= bottom; y++, index++)
            {
                if ((present[index >> 5] & (1u << (index & 31))) == 0) return false;
                ref readonly var cell = ref cells[index];
                if ((cell.Header & 0x60) == 0x20 && Native.tileSolid[cell.Type] && !Native.tileSolidTop[cell.Type])
                    return true;
            }
        }
        return false;
    }
}
