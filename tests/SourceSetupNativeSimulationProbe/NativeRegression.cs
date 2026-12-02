using System.Security.Cryptography;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using GameMain = Terraria.Main;

// Runs outside warm-up and measurement. The fixture touches a small ordinary
// tile area, then restores the identical original references on the game thread.
internal static class NativeRegression
{
    public static void BenchmarkDiagnostics()
    {
        Terraria.Program.SavePath = Path.GetTempPath();
        VerifyDiagnosticSeries();
        const int iterations = 500_000;
        var series = new TimeLogger.DataSeries();
        for (int i = 0; i < 10_000; i++) series.StartNextFrame();
        var samples = new double[5];
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        for (int run = 0; run < samples.Length; run++)
        {
            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < iterations; i++) series.StartNextFrame();
            samples[run] = Stopwatch.GetElapsedTime(start).TotalNanoseconds / iterations;
        }
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        if (series.HasData || series.frequency != 0 || series.previous != 0 ||
            series.median != 0 || series.p90 != 0 || series.max != 0)
            throw new InvalidOperationException("Empty diagnostic rollover changed.");
        Console.WriteLine(JsonSerializer.Serialize(new { iterations, nsPerRollover = samples, allocated }));
    }

    public static string Verify()
    {
        VerifyDiagnosticSeries();
        var random = new Random(84752);
        using var result = new MemoryStream();
        using var writer = new BinaryWriter(result);
        const int size = 10;
        int x = GameMain.spawnTileX - size / 2, y = GameMain.spawnTileY - size / 2;
        var original = new Tile[size, size];
        try
        {
            for (int i = 0; i < size; i++)
            for (int j = 0; j < size; j++)
                original[i, j] = GameMain.tile[x + i, y + j];

            for (int shape = 0; shape < 8; shape++)
            {
                for (int i = 0; i < size; i++)
                for (int j = 0; j < size; j++)
                {
                    var tile = new Tile();
                    if (i is >= 2 and <= 7 && j == 5)
                    {
                        tile.active(true);
                        tile.type = shape == 6 ? TileID.Platforms : TileID.Stone;
                        if (shape is >= 1 and <= 4) tile.slope((byte)shape);
                        if (shape == 5) tile.halfBrick(true);
                        if (shape == 7) tile.inActive(true);
                    }
                    GameMain.tile[x + i, y + j] = tile;
                }
                for (int i = 0; i < 600; i++)
                {
                    var position = new Vector2((x + 3) * 16 + random.Next(40), (y + 3) * 16 + random.Next(50));
                    var velocity = new Vector2(random.Next(-12, 13), random.Next(-12, 13));
                    Vector2 actual = Collision.TileCollision(position, velocity, 16, 20,
                        fallThrough: i % 3 == 0, fall2: i % 5 == 0, gravDir: i % 7 == 0 ? -1 : 1,
                        ignoreDoors: i % 2 == 0, ignoreAetheriumPlatforms: i % 2 != 0, hoik: i % 11 != 0);
                    writer.Write(actual.X); writer.Write(actual.Y);
                    writer.Write(Collision.up); writer.Write(Collision.down);
                }
            }
        }
        finally
        {
            for (int i = 0; i < size; i++)
            for (int j = 0; j < size; j++)
                GameMain.tile[x + i, y + j] = original[i, j];
        }
        writer.Flush();
        return Convert.ToHexString(SHA256.HashData(result.GetBuffer().AsSpan(0, (int)result.Length)));
    }

    private static void VerifyDiagnosticSeries()
    {
        var rng = new Random(9384);
        var actual = new TimeLogger.DataSeries();
        var expected = new ReferenceSeries(TimeLogger.FrameCount);
        for (int i = 0; i < 10_000; i++)
        {
            if (i % 1301 == 1000) { actual.Reset(); expected.Reset(); }
            // Exercise full-window unused rollovers, active/sparse frames,
            // multiple additions, wraparound and reset with stale entries.
            if (i % 1900 >= 750)
            {
                int additions = rng.Next(4);
                for (int n = 0; n < additions; n++)
                {
                    int value = rng.Next(200);
                    actual.Add(value, out bool a);
                    bool b = expected.Add(value);
                    if (a != b) throw new InvalidOperationException("Diagnostic newMax changed.");
                }
            }
            actual.StartNextFrame(); expected.Next();
            if (actual.previous != expected.Previous || actual.median != expected.Median ||
                actual.p90 != expected.P90 || actual.max != expected.Max ||
                actual.HasData != expected.HasData || actual.frequency != expected.Frequency)
                throw new InvalidOperationException($"Diagnostic series differed at frame {i}.");
        }
    }

    private sealed class ReferenceSeries(int capacity)
    {
        private readonly int[] values = new int[capacity];
        private readonly bool[] used = new bool[capacity];
        private int next, count, usedCount;
        public int Previous, Median, P90, Max;
        public bool HasData => usedCount != 0;
        public float Frequency => count == 0 ? 0 : (float)usedCount / count;
        public bool Add(int value) { values[next] += value; used[next] = true; return values[next] > Max; }
        public void Reset() => next = count = usedCount = Previous = Median = P90 = Max = 0;
        public void Next()
        {
            if (used[next]) Previous = values[next];
            count = Math.Min(count + 1, capacity);
            next = (next + 1) % capacity;
            var samples = Enumerable.Range(0, count).Where(i => used[i]).Select(i => values[i]).Order().ToArray();
            usedCount = samples.Length;
            int Quantile(float p)
            {
                float index = p * (samples.Length - 1);
                return (int)MathHelper.Lerp(samples[(int)Math.Floor(index)], samples[(int)Math.Ceiling(index)], index % 1f);
            }
            if (usedCount == 0) Previous = Median = P90 = Max = 0;
            else { Median = Quantile(.5f); P90 = Quantile(.9f); Max = Quantile(1f); }
            values[next] = 0; used[next] = false;
        }
    }
}
