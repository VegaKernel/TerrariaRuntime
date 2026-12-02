using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using ReLogic.Threading;

if (args is ["verify"])
{
    Verify();
    return;
}
if (args is not ["bench", _, _] || !int.TryParse(args[1], out int batches) || batches is < 1 or > 100_000 ||
    !int.TryParse(args[2], out int competitors) || competitors is < 0 or > 8)
    throw new ArgumentException("Use verify or bench <batches> <competing_threads>.");

Benchmark(batches, competitors);

static void Verify()
{
    Require(Environment.GetEnvironmentVariable("TERRARIARUNTIME_FASTPARALLEL_WAIT") == "1", "Enable the FastParallel candidate.");
    Require(Environment.GetEnvironmentVariable("TERRARIARUNTIME_DEDICATED_TICK_PACING") == "1", "Enable the tick pacing candidate.");
    var expectedContext = new object();
    var caller = Environment.CurrentManagedThreadId;
    var initialPriority = Thread.CurrentThread.Priority;
    var flow = new AsyncLocal<int> { Value = 37 };
    int calls = 0;
    FastParallel.For(0, 0, (_, _, _) => Interlocked.Increment(ref calls));
    Require(calls == 0, "Empty range must not invoke the action.");

    var visits = new int[127];
    FastParallel.For(-5, 122, (start, end, context) =>
    {
        Require(ReferenceEquals(context, expectedContext), "Context identity changed.");
        Require(flow.Value == 37, "ExecutionContext must flow into queued ranges.");
        if (start == -5) Require(Environment.CurrentManagedThreadId == caller, "The first range must run on the caller.");
        for (int i = start; i < end; i++) Interlocked.Increment(ref visits[i + 5]);
        Interlocked.Increment(ref calls);
    }, expectedContext);
    int partitions = Math.Min(127, Math.Max(Environment.ProcessorCount - 1, 1));
    Require(calls == partitions && visits.All(v => v == 1), "Range coverage differs from native partitioning.");
    Require(Thread.CurrentThread.Priority == initialPriority, "The caller's priority must remain unchanged.");

    bool old = FastParallel.ForceTasksOnCallingThread;
    try
    {
        FastParallel.ForceTasksOnCallingThread = true;
        calls = 0;
        FastParallel.For(1, 8, (start, end, _) =>
        {
            Require(start == 1 && end == 8 && Environment.CurrentManagedThreadId == caller, "Forced caller execution changed.");
            calls++;
        });
        Require(calls == 1, "Forced caller must run one range.");
    }
    finally { FastParallel.ForceTasksOnCallingThread = old; }

    // Both an exception in the calling range and an exception in a worker
    // must reach the caller only after all started ranges finish.
    if (partitions > 1)
    {
        foreach (bool failCaller in new[] { true, false })
        {
            int entered = 0, completed = 0, failure = 0;
            try
            {
                FastParallel.For(0, 127, (start, end, _) =>
                {
                    Interlocked.Increment(ref entered);
                    try
                    {
                        if ((start == 0) == failCaller && Interlocked.CompareExchange(ref failure, 1, 0) == 0)
                            throw new ApplicationException("range fixture");
                        Thread.Sleep(10);
                    }
                    finally { Interlocked.Increment(ref completed); }
                });
                throw new InvalidOperationException("Range failure was swallowed.");
            }
            catch (ApplicationException ex) when (ex.Message == "range fixture")
            {
                Require(entered == partitions && completed == entered, "A worker survived the barrier.");
            }
        }
    }

    var runtime = typeof(FastParallel).Assembly;
    var pacing = runtime.GetType("TerrariaRuntime.DedicatedTickPacing", true)!;
    const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    var next = pacing.GetMethod("NextTarget", flags)!.CreateDelegate<Func<double, double, double, double>>();
    Require(next(100, 101, 10) == 110, "Small drift should retain the original phase.");
    Require(next(100, 300, 10) == 310, "Old debt must be abandoned after missing an entire period.");
    Require(next(100, 110, 10) == 120, "Missed exact deadline must not create a burst.");
    var wait = pacing.GetMethod("TryWait", flags)!.CreateDelegate<WaitTick>();
    double target = 0, credit = 15;
    Require(wait(ref target, ref credit, true) && target > 0 && credit == 0, "Connected tick initialization failed.");
    // Exercise the actual host wait path, not just NextTarget arithmetic.
    for (int i = 0; i < 20; i++)
    {
        double due = target;
        Require(wait(ref target, ref credit, true) && Stopwatch.GetTimestamp() >= due,
            "The wait returned before its monotonic deadline.");
    }
    Require(!wait(ref target, ref credit, false) && target == 0 && credit == 0, "Idle transition must clear paced state.");
    credit = 7;
    Require(!wait(ref target, ref credit, false) && credit == 7, "Idle native pacing must remain untouched.");
    Console.WriteLine("PASS native patched FastParallel and bounded tick pacing invariants.");
}

static void Benchmark(int batches, int competitors)
{
    if (Environment.GetEnvironmentVariable("TERRARIARUNTIME_TEST_TWO_CORES") == "1")
    {
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
        {
            using var ownProcess = Process.GetCurrentProcess();
            long available = (long)ownProcess.ProcessorAffinity;
            long selected = 0;
            for (int bit = 62; bit >= 0 && System.Numerics.BitOperations.PopCount((ulong)selected) < 2; bit--)
                if ((available & (1L << bit)) != 0) selected |= 1L << bit;
            Require(System.Numerics.BitOperations.PopCount((ulong)selected) == 2, "Two allowed CPUs are required.");
            ownProcess.ProcessorAffinity = new IntPtr(selected);
        }
        else throw new PlatformNotSupportedException();
    }
    const int length = 4096;
    var values = new uint[length];
    // Fixed work per tile-like value, disjoint ranges, no game state/network.
    ParallelForAction action = (start, end, context) =>
    {
        var target = (uint[])context;
        for (int i = start; i < end; i++)
        {
            uint x = (uint)i;
            for (int repeat = 0; repeat < 80; repeat++) x = unchecked(x * 1664525 + 1013904223);
            target[i] = x;
        }
    };
    for (int i = 0; i < 100; i++) FastParallel.For(0, length, action, values);

    using var cancel = new CancellationTokenSource();
    using var ready = new CountdownEvent(competitors);
    var pressure = new Thread[competitors];
    for (int i = 0; i < competitors; i++)
    {
        pressure[i] = new Thread(() =>
        {
            uint x = 1;
            ready.Signal();
            while (!cancel.IsCancellationRequested)
                for (int j = 0; j < 2048; j++) x = unchecked(x * 1664525 + 1013904223);
            GC.KeepAlive(x);
        }) { IsBackground = true };
        pressure[i].Start();
    }
    ready.Wait();
    var samples = new double[batches];
    var process = Process.GetCurrentProcess();
    TimeSpan cpu = process.TotalProcessorTime;
    long allocations = GC.GetTotalAllocatedBytes(true);
    var timer = Stopwatch.StartNew();
    try
    {
        for (int i = 0; i < batches; i++)
        {
            long start = Stopwatch.GetTimestamp();
            FastParallel.For(0, length, action, values);
            samples[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
    }
    finally
    {
        timer.Stop();
        cpu = process.TotalProcessorTime - cpu;
        allocations = GC.GetTotalAllocatedBytes(true) - allocations;
        cancel.Cancel();
        foreach (Thread thread in pressure) thread.Join();
    }

    ulong checksum = 0;
    for (int i = 0; i < length; i++)
    {
        uint x = (uint)i;
        for (int repeat = 0; repeat < 80; repeat++) x = unchecked(x * 1664525 + 1013904223);
        Require(values[i] == x, "Incomplete or corrupt batch output.");
        checksum += x;
    }
    Array.Sort(samples);
    double Percentile(double p) => samples[(int)Math.Ceiling(batches * p) - 1];
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        mode = Environment.GetEnvironmentVariable("TERRARIARUNTIME_FASTPARALLEL_WAIT") == "1" ? "candidate" : "native",
        processors = Environment.ProcessorCount, competitors, batches, checksum,
        wallMs = timer.Elapsed.TotalMilliseconds, cpuMs = cpu.TotalMilliseconds, allocationsPerBatch = allocations / (double)batches,
        p50 = Percentile(.50), p95 = Percentile(.95), p99 = Percentile(.99), p999 = Percentile(.999), max = samples[^1]
    }));
}

static void Require(bool condition, string error)
{
    if (!condition) throw new InvalidOperationException(error);
}

delegate bool WaitTick(ref double target, ref double credit, bool connected);
