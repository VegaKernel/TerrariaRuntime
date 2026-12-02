using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using ReLogic.Threading;
using Terraria;
using TerrariaRuntime;
using GameMain = Terraria.Main;

if (args is ["verify"])
{
    VerifyAlgorithms();
    return;
}
if (args is ["verify-defaults"])
{
    VerifyDefaults();
    return;
}
if (args is ["verify-qualified-pacing-default"])
{
    Require(Environment.GetEnvironmentVariable("TERRARIARUNTIME_DEDICATED_TICK_PACING") is null,
        "Unset the pacing variable for the OS-specific default check.");
    const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    var pacing = typeof(Terraria.Program).Assembly.GetType("TerrariaRuntime.DedicatedTickPacing", true)!;
    Require((bool)pacing.GetField("Enabled", flags)!.GetValue(null)! == OperatingSystem.IsWindows(),
        "Unexpected qualified pacing default.");
    Console.WriteLine("Qualified source pacing OS default: PASS");
    return;
}
if (args is not ["serve", string report, string tickText, string stallText, .. string[] serverArgs] ||
    !int.TryParse(tickText, out int ticks) || ticks is < 120 or > 3600 ||
    !int.TryParse(stallText, out int stallMs) || stallMs is < 0 or > 500)
    throw new ArgumentException("Usage: verify | verify-defaults | serve <report.json> <ticks> <stall-ms> <local server arguments>");

var observer = new LiveTicks(report, ticks, stallMs);
Hooks.Main.DedicatedWorldReady += observer.Ready;
Hooks.Main.DedicatedTickCompleted += observer.Tick;
Hooks.Main.DedicatedWorldStopping += observer.Stopping;
try
{
    (typeof(Terraria.Program).Assembly.EntryPoint ?? throw new InvalidOperationException("No candidate entry point."))
        .Invoke(null, [serverArgs]);
    observer.VerifyStopped();
}
finally
{
    Hooks.Main.DedicatedWorldReady -= observer.Ready;
    Hooks.Main.DedicatedTickCompleted -= observer.Tick;
    Hooks.Main.DedicatedWorldStopping -= observer.Stopping;
}

static void VerifyAlgorithms()
{
    Require(Environment.GetEnvironmentVariable("TERRARIARUNTIME_FASTPARALLEL_WAIT") == "1", "Enable the waiting candidate.");
    Require(Environment.GetEnvironmentVariable("TERRARIARUNTIME_DEDICATED_TICK_PACING") == "1", "Enable the pacing candidate.");
    var assembly = typeof(Terraria.Program).Assembly;
    const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    var parallel = assembly.GetType("TerrariaRuntime.DedicatedFastParallel", true)!;
    var run = parallel.GetMethod("For", flags)!.CreateDelegate<RunRanges>();
    var pacing = assembly.GetType("TerrariaRuntime.DedicatedTickPacing", true)!;
    var next = pacing.GetMethod("NextTarget", flags)!.CreateDelegate<Func<double, double, double, double>>();
    var wait = pacing.GetMethod("TryWait", flags)!.CreateDelegate<WaitTick>();

    int caller = Environment.CurrentManagedThreadId;
    ThreadPriority initialPriority = Thread.CurrentThread.Priority;
    var context = new object();
    var flow = new AsyncLocal<int> { Value = 17 };
    var visits = new int[127];
    int ranges = Math.Min(visits.Length, Math.Max(Environment.ProcessorCount - 1, 1));
    int calls = 0;
    run(0, 0, (_, _, _) => Interlocked.Increment(ref calls), null);
    Require(calls == 0, "Empty range must stay empty.");
    run(-5, 122, (start, end, input) =>
    {
        Require(ReferenceEquals(input, context) && flow.Value == 17, "Context identity or execution context changed.");
        if (start == -5) Require(Environment.CurrentManagedThreadId == caller, "First range was not executed on caller.");
        for (int i = start; i < end; i++) Interlocked.Increment(ref visits[i + 5]);
        Interlocked.Increment(ref calls);
    }, context);
    Require(calls == ranges && visits.All(v => v == 1), "Partition coverage mismatch.");
    Require(Thread.CurrentThread.Priority == initialPriority, "Caller priority changed.");

    bool forced = FastParallel.ForceTasksOnCallingThread;
    try
    {
        FastParallel.ForceTasksOnCallingThread = true;
        calls = 0;
        run(0, 127, (start, end, _) =>
        {
            calls++;
            Require(start == 0 && end == 127 && Environment.CurrentManagedThreadId == caller, "Forced caller range mismatch.");
        }, null);
        Require(calls == 1, "Forced caller split its work.");
    }
    finally { FastParallel.ForceTasksOnCallingThread = forced; }

    if (ranges > 1)
    {
        foreach (bool failCaller in new[] { true, false })
        {
            int completed = 0, fail = 0;
            try
            {
                run(0, 127, (start, end, _) =>
                {
                    try
                    {
                        if ((start == 0) == failCaller && Interlocked.Exchange(ref fail, 1) == 0)
                            throw new ApplicationException("fixture range failure");
                        Thread.Sleep(10);
                    }
                    finally { Interlocked.Increment(ref completed); }
                }, null);
                throw new InvalidOperationException("Range failure was swallowed.");
            }
            catch (ApplicationException ex) when (ex.Message == "fixture range failure")
            { Require(completed == ranges, "Source worker survived failure barrier."); }
        }
    }

    Require(next(100, 101, 10) == 110 && next(100, 110, 10) == 120 &&
            next(100, 300, 10) == 310, "Monotonic schedule accumulated old debt.");
    double target = 0, credit = 5;
    Require(wait(ref target, ref credit, true) && target > 0 && credit == 0, "Connected timer initialization failed.");
    for (int i = 0; i < 20; i++)
    {
        double due = target;
        Require(wait(ref target, ref credit, true) && Stopwatch.GetTimestamp() >= due, "Timer returned before its deadline.");
    }
    Require(!wait(ref target, ref credit, false) && target == 0 && credit == 0, "Idle transition retained active credit.");
    credit = 3;
    Require(!wait(ref target, ref credit, false) && credit == 3, "Idle native credit was changed.");
    Console.WriteLine("PASS source-built scheduling algorithms and real wait path.");
}

static void VerifyDefaults()
{
    Require(Environment.GetEnvironmentVariable("TERRARIARUNTIME_FASTPARALLEL_WAIT") != "1" &&
            Environment.GetEnvironmentVariable("TERRARIARUNTIME_DEDICATED_TICK_PACING") != "1", "Disable both candidates.");
    var assembly = typeof(Terraria.Program).Assembly;
    Require(typeof(FastParallel).Assembly != assembly, "The source runtime must still use the external ReLogic ABI.");
    const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    var parallel = assembly.GetType("TerrariaRuntime.DedicatedFastParallel", true)!;
    var pacing = assembly.GetType("TerrariaRuntime.DedicatedTickPacing", true)!;
    Require(!(bool)parallel.GetField("Enabled", flags)!.GetValue(null)! &&
            !(bool)pacing.GetField("Enabled", flags)!.GetValue(null)!, "A source flag was unexpectedly enabled.");
    var run = parallel.GetMethod("For", flags)!.CreateDelegate<RunRanges>();
    var wait = pacing.GetMethod("TryWait", flags)!.CreateDelegate<WaitTick>();
    var native = new int[127];
    var forwarded = new int[127];
    FastParallel.For(0, native.Length, (start, end, _) =>
    {
        for (int i = start; i < end; i++) Interlocked.Increment(ref native[i]);
    });
    run(0, forwarded.Length, (start, end, _) =>
    {
        for (int i = start; i < end; i++) Interlocked.Increment(ref forwarded[i]);
    }, null);
    Require(native.All(value => value == 1) && native.SequenceEqual(forwarded), "Opt-out forwarding changed native coverage.");
    double target = 12, credit = 3;
    Require(!wait(ref target, ref credit, true) && target == 12 && credit == 3, "Disabled pacing changed native scheduling state.");
    Console.WriteLine("PASS explicitly disabled source flags preserve native behavior.");
}

static void Require(bool condition, string error)
{
    if (!condition) throw new InvalidOperationException(error);
}

delegate void RunRanges(int from, int to, ParallelForAction action, object? context);
delegate bool WaitTick(ref double target, ref double credit, bool connected);

sealed class LiveTicks(string report, int ticks, int stallMs)
{
    private const int Warmup = 180;
    private readonly double[] cadence = new double[ticks];
    private readonly double[] busy = new double[ticks];
    private readonly Process process = Process.GetCurrentProcess();
    private int thread, ready, stopping, warmup, count, idleBefore, idleAfter;
    private long last, started, allocated;
    private uint previousUpdate;
    private bool hasPrevious;
    private TimeSpan cpu, pause;
    private bool completed;
    private readonly bool pacing = Environment.GetEnvironmentVariable("TERRARIARUNTIME_DEDICATED_TICK_PACING") == "1";
    private readonly bool parallel = Environment.GetEnvironmentVariable("TERRARIARUNTIME_FASTPARALLEL_WAIT") == "1";

    public void Ready()
    {
        if (++ready != 1) throw new InvalidOperationException("Duplicate ready notification.");
        thread = Environment.CurrentManagedThreadId;
    }

    public void Tick(TimeSpan elapsed)
    {
        VerifyThread();
        uint update = GameMain.GameUpdateCount;
        uint delta = unchecked(update - previousUpdate);
        previousUpdate = update;
        bool active = Netplay.HasFullyConnectedClients;
        if (!hasPrevious) { hasPrevious = true; return; }

        // Connection admission can change the connected flag in an idle
        // packet pass. Only actual +1 simulation updates count as active ticks.
        if (!active || delta == 0)
        {
            if (!active && delta == 0)
            {
                if (completed) idleAfter++;
                else idleBefore++;
            }
            if (started != 0 && !completed)
                throw new InvalidOperationException("Connected fixture left during measurement.");
            if (!completed) warmup = 0;
            return;
        }
        if (delta != 1) throw new InvalidOperationException("Dedicated loop did not advance exactly one game update.");
        if (completed) return;
        if (warmup++ < Warmup) return;
        long now = Stopwatch.GetTimestamp();
        if (started == 0)
        {
            started = last = now;
            cpu = process.TotalProcessorTime;
            allocated = GC.GetTotalAllocatedBytes(true);
            pause = GC.GetTotalPauseDuration();
            return;
        }
        cadence[count] = Stopwatch.GetElapsedTime(last, now).TotalMilliseconds;
        busy[count] = elapsed.TotalMilliseconds;
        last = now;
        count++;
        // One explicit bounded test-only game-thread pause, not client traffic.
        // The old scheduler then has a large credit; the paced loop must not
        // repay it with a long train of back-to-back simulation updates.
        if (stallMs > 0 && count == ticks / 3) Thread.Sleep(stallMs);
        if (count != ticks) return;

        double wall = Stopwatch.GetElapsedTime(started, now).TotalMilliseconds;
        double cpuMs = (process.TotalProcessorTime - cpu).TotalMilliseconds;
        long bytes = GC.GetTotalAllocatedBytes(true) - allocated;
        double pauseMs = (GC.GetTotalPauseDuration() - pause).TotalMilliseconds;
        double? recoveryMax = null;
        int recoveryShortRun = 0;
        if (stallMs > 0)
        {
            int run = 0;
            int firstAfterStall = ticks / 3;
            recoveryMax = cadence[firstAfterStall];
            foreach (double period in cadence.Skip(firstAfterStall + 1).Take(20))
            {
                run = period < 8 ? run + 1 : 0;
                recoveryShortRun = Math.Max(recoveryShortRun, run);
            }
            if (pacing && recoveryShortRun > 2)
                throw new InvalidOperationException("Paced recovery fired a sustained catch-up burst.");
        }
        // Exercise a real Terraria source call site on the loaded world, on
        // the game thread and outside the measured interval. No tile writes.
        bool hashVerified = false;
        if (parallel)
        {
            uint first = Terraria.WorldBuilding.WorldGenerator.HashWorld();
            uint second = Terraria.WorldBuilding.WorldGenerator.HashWorld();
            hashVerified = first == second;
            if (!hashVerified) throw new InvalidOperationException("World hash changed during synchronous read-only partition pass.");
        }
        WriteReport(report, new
        {
            Pacing = pacing, FastParallel = parallel, WorldHashVerified = hashVerified,
            VerifiedActiveNativeTicks = count, IdleTicksBefore = idleBefore, WallMs = wall,
            TPS = count * 1000 / wall, CpuMs = cpuMs, CpuMsPerTick = cpuMs / count, AllocatedBytes = bytes,
            GcPauseMs = pauseMs, BusyOverruns = busy.Count(value => value > 1000d / 60),
            CadenceOverruns = cadence.Count(value => value > 1000d / 60),
            Busy = Stats(busy), Cadence = Stats(cadence),
            StallMs = stallMs, RecoveryStallCadenceMs = recoveryMax, RecoveryShortRun = recoveryShortRun
        });
        completed = true;
    }

    public void Stopping()
    {
        VerifyThread();
        if (++stopping != 1) throw new InvalidOperationException("Duplicate stopping notification.");
    }

    public void VerifyStopped()
    {
        if (!completed || ready != 1 || stopping != 1 || idleBefore == 0 || idleAfter == 0)
            throw new InvalidOperationException("Incomplete lifecycle/tick test.");
        WriteReport(report + ".stopped", new { Ready = ready, Stopping = stopping, IdleTicksAfter = idleAfter });
        process.Dispose();
    }

    private void VerifyThread()
    {
        if (ready != 1 || stopping != 0 || Environment.CurrentManagedThreadId != thread)
            throw new InvalidOperationException("Dedicated callback escaped its lifecycle/game thread.");
    }

    private static object Stats(double[] values)
    {
        double[] sorted = (double[])values.Clone();
        Array.Sort(sorted);
        double P(double q) => sorted[(int)Math.Ceiling(sorted.Length * q) - 1];
        return new { MeanMs = sorted.Average(), P50Ms = P(.5), P95Ms = P(.95), P99Ms = P(.99), P999Ms = P(.999), MaxMs = sorted[^1] };
    }

    private static void WriteReport(string path, object value)
    {
        string temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(value));
        File.Move(temporary, path, overwrite: false);
    }
}
