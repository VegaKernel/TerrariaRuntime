using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Running;
using BenchmarkDotNet.Toolchains.InProcess.NoEmit;

// Ordinary overlapping buffer compaction only; no packet parsing or traffic.
var random = new Random(1246);
foreach (int length in new[] { 0, 1, 2, 8, 31, 32, 64, 256, 1024, 8192 })
foreach (int consumed in new[] { 3, 65, 1024 })
{
    var old = new byte[length + consumed + 32];
    random.NextBytes(old);
    var updated = (byte[])old.Clone();
    var hybrid = (byte[])old.Clone();
    Compaction.Legacy(old, consumed, length);
    Compaction.Bulk(updated, consumed, length);
    Compaction.Hybrid(hybrid, consumed, length);
    if (!old.AsSpan().SequenceEqual(updated) || !old.AsSpan().SequenceEqual(hybrid))
        throw new InvalidOperationException($"Compaction parity failed: {consumed}/{length}.");
}
Console.WriteLine("Overlapping normal-buffer compaction parity: PASS");
if (args.Contains("--bench"))
    BenchmarkRunner.Run<Compaction>(ManualConfig.Create(DefaultConfig.Instance)
        .AddJob(Job.ShortRun.WithToolchain(InProcessNoEmitToolchain.Instance)));

[MemoryDiagnoser]
public class Compaction
{
    private byte[] buffer = null!;
    [Params(1, 8, 32, 256, 1024)]
    public int Length { get; set; }

    [GlobalSetup]
    public void Setup() => buffer = new byte[Length + 65];

    [Benchmark(Baseline = true)]
    public void LegacyLoop() => Legacy(buffer, 65, Length);

    [Benchmark]
    public void BlockCopy() => Bulk(buffer, 65, Length);

    public static void Legacy(byte[] bytes, int consumed, int length)
    {
        for (int i = 0; i < length; i++)
            bytes[i] = bytes[i + consumed];
    }

    public static void Bulk(byte[] bytes, int consumed, int length)
    {
        if (length > 0)
            Buffer.BlockCopy(bytes, consumed, bytes, 0, length);
    }

    public static void Hybrid(byte[] bytes, int consumed, int length)
    {
        if (length >= 8)
            Buffer.BlockCopy(bytes, consumed, bytes, 0, length);
        else
            Legacy(bytes, consumed, length);
    }
}
