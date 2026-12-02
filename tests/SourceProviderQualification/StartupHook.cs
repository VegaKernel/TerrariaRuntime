using System.Diagnostics;
using System.Text.Json;
using TerrariaRuntime;

public static class StartupHook
{
    private static readonly double[] tickMs = new double[600];
    private static int measured, warm, requiredPlayers;
    private static long activeStarted, allocatedBefore;
    private static TimeSpan cpuBefore;
    private static int[] gcBefore = new int[3];

    public static void Initialize()
    {
        requiredPlayers = int.TryParse(Environment.GetEnvironmentVariable("SOURCE_PROVIDER_PLAYERS"), out int players) ? players : 0;
        global::HookEvents.Terraria.WorldGen.GenerateWorld += (_, e) =>
        {
            using var process = Process.GetCurrentProcess();
            var cpu = process.TotalProcessorTime;
            long alloc = GC.GetTotalAllocatedBytes(precise: false);
            long start = Stopwatch.GetTimestamp();
            e.ContinueExecution = false;
            e.HookReturnValue = e.OriginalMethod(e.customProgressObject, e.customController);
            Report("generation", start, cpu, alloc, process);
        };
        global::HookEvents.Terraria.IO.WorldFile.LoadWorldTiles += (_, e) =>
        {
            using var process = Process.GetCurrentProcess();
            var cpu = process.TotalProcessorTime;
            long alloc = GC.GetTotalAllocatedBytes(precise: false);
            long start = Stopwatch.GetTimestamp();
            e.ContinueExecution = false;
            e.OriginalMethod(e.reader, e.importance);
            Report("decode", start, cpu, alloc, process);
        };
        global::HookEvents.Terraria.IO.WorldFile.InternalSaveWorld += (_, e) =>
        {
            using var process = Process.GetCurrentProcess();
            var cpu = process.TotalProcessorTime;
            long alloc = GC.GetTotalAllocatedBytes(precise: false);
            long start = Stopwatch.GetTimestamp();
            e.ContinueExecution = false;
            e.OriginalMethod(e.useCloudSaving, e.resetTime, e.useTemps);
            Report("save", start, cpu, alloc, process);
        };
        if (requiredPlayers > 0)
            Hooks.Main.DedicatedTickCompleted += Tick;
    }

    private static void Report(string stage, long start, TimeSpan cpu, long alloc, Process process)
    {
        Console.WriteLine("source-provider-metric:" + JsonSerializer.Serialize(new
        {
            Stage = stage,
            DurationMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds,
            CpuMs = (process.TotalProcessorTime - cpu).TotalMilliseconds,
            AllocatedBytes = GC.GetTotalAllocatedBytes(precise: false) - alloc,
            PrivateBytes = process.PrivateMemorySize64,
            WorkingSet = process.WorkingSet64
        }));
    }

    private static void Tick(TimeSpan elapsed)
    {
        int connected = 0;
        for (int i = 0; i < global::Terraria.Netplay.Clients.Length; i++)
            if (global::Terraria.Netplay.Clients[i].State == 10) connected++;
        if (connected != requiredPlayers)
        {
            warm = 0;
            measured = 0;
            return;
        }
        if (warm++ < 120) return;
        if (measured == 0)
        {
            using var p = Process.GetCurrentProcess();
            cpuBefore = p.TotalProcessorTime;
            allocatedBefore = GC.GetTotalAllocatedBytes(precise: false);
            for (int i = 0; i < 3; i++) gcBefore[i] = GC.CollectionCount(i);
            activeStarted = Stopwatch.GetTimestamp();
        }
        tickMs[measured++] = elapsed.TotalMilliseconds;
        if (measured < tickMs.Length) return;
        Hooks.Main.DedicatedTickCompleted -= Tick;
        using var process = Process.GetCurrentProcess();
        double duration = Stopwatch.GetElapsedTime(activeStarted).TotalSeconds;
        Array.Sort(tickMs);
        Console.WriteLine("source-provider-ticks:" + JsonSerializer.Serialize(new
        {
            Players = requiredPlayers,
            Ticks = tickMs.Length,
            TPS = (tickMs.Length - 1) / duration,
            P50 = Percentile(0.50), P95 = Percentile(0.95), P99 = Percentile(0.99), P999 = Percentile(0.999),
            OverBudget = tickMs.Count(t => t > 1000d / 60),
            CpuMs = (process.TotalProcessorTime - cpuBefore).TotalMilliseconds,
            AllocatedBytes = GC.GetTotalAllocatedBytes(precise: false) - allocatedBefore,
            Gc = Enumerable.Range(0, 3).Select(i => GC.CollectionCount(i) - gcBefore[i]).ToArray(),
            PrivateBytes = process.PrivateMemorySize64
        }));
    }

    private static double Percentile(double p) => tickMs[Math.Min(tickMs.Length - 1, (int)Math.Ceiling(p * tickMs.Length) - 1)];
}
