using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Globalization;

namespace EmbeddedWorldWorker;

// Offline only: fixed-size buffers and no per-tick file I/O or callbacks into
// the shared host from the trace. CSV is written after simulation.
internal sealed class TickTrace(int count)
{
    private readonly Sample[] samples = new Sample[count];
    private Counters before;
    private long started;
    private long lastEnd;
    private uint osThreadId;

    public void BeforeUpdate(Terraria.Main sender, HookEvents.Terraria.Main.UpdateEventArgs args)
    {
        if (osThreadId == 0 && OperatingSystem.IsWindows()) osThreadId = GetCurrentThreadId();
        before = Counters.Read();
        started = Stopwatch.GetTimestamp();
    }

    public void Complete(int tick, TimeSpan busy)
    {
        long ended = Stopwatch.GetTimestamp();
        var after = Counters.Read();
        samples[tick - 1] = new(ended, DateTime.UtcNow.Ticks, busy.TotalMilliseconds,
            lastEnd == 0 ? 0 : Stopwatch.GetElapsedTime(lastEnd, ended).TotalMilliseconds,
            Stopwatch.GetElapsedTime(started, ended).TotalMilliseconds,
            (after.GcPause - before.GcPause).TotalMilliseconds,
            after.Gen0 - before.Gen0, after.Gen1 - before.Gen1, after.Gen2 - before.Gen2,
            (after.ThreadJit - before.ThreadJit).TotalMilliseconds,
            (after.ProcessJit - before.ProcessJit).TotalMilliseconds,
            after.Methods - before.Methods, after.Bytes - before.Bytes,
            after.Cycles - before.Cycles);
        lastEnd = ended;
    }

    public void Save(string path)
    {
        using var file = new StreamWriter(path);
        file.WriteLine("tick,end_ticks,frequency,end_utc_ticks,os_thread_id,busy_ms,cadence_ms,update_ms,gc_pause_ms,gen0,gen1,gen2,thread_jit_ms,process_jit_ms,thread_jit_methods,thread_alloc_bytes,thread_cpu_cycles");
        for (int i = 0; i < samples.Length; i++)
        {
            var s = samples[i];
            file.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{i + 1},{s.End},{Stopwatch.Frequency},{s.EndUtc},{osThreadId},{s.Busy},{s.Cadence},{s.Update},{s.GcPause},{s.Gen0},{s.Gen1},{s.Gen2},{s.ThreadJit},{s.ProcessJit},{s.Methods},{s.Bytes},{s.Cycles}"));
        }
    }

    private readonly record struct Sample(long End, long EndUtc, double Busy, double Cadence, double Update, double GcPause,
        int Gen0, int Gen1, int Gen2, double ThreadJit, double ProcessJit, long Methods, long Bytes, ulong Cycles);

    private readonly record struct Counters(TimeSpan GcPause, int Gen0, int Gen1, int Gen2, TimeSpan ThreadJit,
        TimeSpan ProcessJit, long Methods, long Bytes, ulong Cycles)
    {
        public static Counters Read() => new(GC.GetTotalPauseDuration(), GC.CollectionCount(0), GC.CollectionCount(1),
            GC.CollectionCount(2), JitInfo.GetCompilationTime(true), JitInfo.GetCompilationTime(false),
            JitInfo.GetCompiledMethodCount(true), GC.GetAllocatedBytesForCurrentThread(),
            OperatingSystem.IsWindows() && QueryThreadCycleTime(GetCurrentThread(), out ulong cycles) ? cycles : 0);
    }

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentThread();

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryThreadCycleTime(nint thread, out ulong cycles);
}
