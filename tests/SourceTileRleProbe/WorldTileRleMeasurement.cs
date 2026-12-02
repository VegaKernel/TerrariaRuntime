using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using Terraria;
using Terraria.IO;

namespace TerrariaRuntime.SourceOptimizations;

// Test-only source copied into the ignored local benchmark candidate by measure.py.
internal static class WorldTileRleMeasurement
{
    internal readonly record struct Start(long Timestamp, long Allocated, int Gen0, int Gen1, int Gen2, TimeSpan Cpu);

    internal static Start Begin()
    {
        using var process = Process.GetCurrentProcess();
        TimeSpan cpu = process.TotalProcessorTime;
        return new(Stopwatch.GetTimestamp(), GC.GetAllocatedBytesForCurrentThread(),
            GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2), cpu);
    }

    internal static void Complete(Start start, bool spanRle)
    {
        double elapsed = Stopwatch.GetElapsedTime(start.Timestamp).TotalMilliseconds;
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start.Allocated;
        int gen0 = GC.CollectionCount(0) - start.Gen0;
        int gen1 = GC.CollectionCount(1) - start.Gen1;
        int gen2 = GC.CollectionCount(2) - start.Gen2;
        using var process = Process.GetCurrentProcess();
        double cpu = (process.TotalProcessorTime - start.Cpu).TotalMilliseconds;
        Console.WriteLine(FormattableString.Invariant($"TR_RLE_DECODE {spanRle} {Main.maxTilesX} {Main.maxTilesY} {elapsed:F3} {allocated} {cpu:F3} {gen0} {gen1} {gen2} {process.WorkingSet64} {process.PrivateMemorySize64}"));

        // Untimed parity work after native decode, before post-load simulation.
        // Capture every primitive, including the flag bits not represented in
        // the saved WLD tile section. No per-cell hash calls or heap objects.
        string digest = HashFields();
        string counts = HashCounts();
        using var section = new MemoryStream();
        using var writer = new BinaryWriter(section);
        string status = Main.statusText;
        long sectionStart = Stopwatch.GetTimestamp();
        try { WorldFile.SaveWorldTiles(writer); }
        finally { Main.statusText = status; }
        double sectionMs = Stopwatch.GetElapsedTime(sectionStart).TotalMilliseconds;
        writer.Flush();
        string sectionHash = Convert.ToHexString(SHA256.HashData(section.GetBuffer().AsSpan(0, checked((int)section.Length))));
        Console.WriteLine(FormattableString.Invariant($"TR_RLE_PARITY {digest} {counts} {sectionHash} {section.Length} {sectionMs:F3}"));
    }

    private static string HashFields()
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[64 * 1024];
        int used = 0;
        for (int x = 0; x < Main.maxTilesX; x++)
        for (int y = 0; y < Main.maxTilesY; y++)
        {
            Tile tile = Main.tile[x, y];
            if (buffer.Length - used < 14)
            {
                hash.AppendData(buffer.AsSpan(0, used));
                used = 0;
            }
            Span<byte> fields = buffer.AsSpan(used, 14);
            BinaryPrimitives.WriteUInt16LittleEndian(fields, tile.type);
            BinaryPrimitives.WriteUInt16LittleEndian(fields[2..], tile.wall);
            fields[4] = tile.liquid;
            BinaryPrimitives.WriteUInt16LittleEndian(fields[5..], tile.sTileHeader);
            fields[7] = tile.bTileHeader;
            fields[8] = tile.bTileHeader2;
            fields[9] = tile.bTileHeader3;
            BinaryPrimitives.WriteInt16LittleEndian(fields[10..], tile.frameX);
            BinaryPrimitives.WriteInt16LittleEndian(fields[12..], tile.frameY);
            used += 14;
        }
        if (used != 0) hash.AppendData(buffer.AsSpan(0, used));
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static string HashCounts()
    {
        byte[] counts = new byte[WorldGen.tileCounts.Length * sizeof(int)];
        for (int i = 0; i < WorldGen.tileCounts.Length; i++)
            BinaryPrimitives.WriteInt32LittleEndian(counts.AsSpan(i * sizeof(int)), WorldGen.tileCounts[i]);
        return Convert.ToHexString(SHA256.HashData(counts));
    }
}
