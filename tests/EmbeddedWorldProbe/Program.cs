using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json;
using EmbeddedWorldProbe;

if (args.Length is < 6 or > 8 || args[3] is not ("pair" or "A" or "B") ||
    !int.TryParse(args[4], out int players) || players is < 1 or > 255 ||
    !int.TryParse(args[5], out int ticks) || ticks < 120 || ticks > 3600)
    throw new ArgumentException("Usage: EmbeddedWorldProbe <worker.dll> <fixture.wld> <new-output-dir> <pair|A|B> <players> <ticks> [external-go-file|-] [stagger|reload]");

string workerPath = Path.GetFullPath(args[0]), fixture = Path.GetFullPath(args[1]), output = Path.GetFullPath(args[2]);
string? externalGate = args.Length >= 7 && args[6] != "-" ? Path.GetFullPath(args[6]) : null;
bool stagger = args.Length == 8 && args[7] == "stagger";
bool reload = args.Length == 8 && args[7] == "reload";
int warmup = int.Parse(Environment.GetEnvironmentVariable("EMBEDDED_WORLD_WARMUP") ?? "120");
if (warmup is < 1 or > 7200) throw new ArgumentOutOfRangeException(nameof(warmup));
if (reload && args[3] == "pair") throw new ArgumentException("Reload verifies one already saved world.");
if (!File.Exists(workerPath) || !File.Exists(fixture)) throw new FileNotFoundException("Worker or native fixture missing.");
if (Directory.Exists(output) && Directory.EnumerateFileSystemEntries(output).Any())
    throw new IOException("Use a new or empty output directory; the probe never overwrites fixtures.");
Directory.CreateDirectory(output);
using var gate = new ManualResetEventSlim();
string[] names = args[3] == "pair" ? ["A", "B"] : [args[3]];
WorldRun[] worlds = names.Select(name =>
{
    string directory = Path.Combine(output, name);
    Directory.CreateDirectory(directory);
    string world = Path.Combine(directory, "fixture.wld");
    File.Copy(fixture, world);
    return new WorldRun(workerPath, new(name, world, Path.Combine(directory, "save"),
        name == "A" ? (ushort)1 : (ushort)38, players, warmup, stagger && name == "A" ? Math.Max(120, ticks / 3) : ticks,
        SaveOnStop: true, VerifySavedState: reload), gate);
}).ToArray();

using var process = Process.GetCurrentProcess();
var stopwatch = Stopwatch.StartNew();
foreach (var world in worlds) world.Start();
try
{
    WaitFor(() => worlds.All(w => w.Latest is not null), TimeSpan.FromMinutes(3), "native worlds ready");
    var initial = worlds.Select(w => w.Latest!).ToArray();
    if (AssemblyLoadContext.Default.Assemblies.Any(a => a.GetName().Name == "TerrariaServer") ||
        initial.Any(x => x.ProcessId != Environment.ProcessId || x.MeasuredTicks != 0 || x.ActivePlayers != players ||
            !x.ContextName.StartsWith("native-world-", StringComparison.Ordinal)) ||
        initial.Select(x => x.ContextName).Distinct().Count() != initial.Length ||
        initial.Select(x => x.ThreadId).Distinct().Count() != initial.Length)
        throw new InvalidOperationException("The isolated workers do not have distinct native contexts and game threads: " + JsonSerializer.Serialize(initial));
    if (initial.Length == 2 && (initial[0].TileMarker == initial[1].TileMarker || initial[0].ItemType == initial[1].ItemType ||
        initial[0].PlayerMarker == initial[1].PlayerMarker || initial[0].ChestMarker == initial[1].ChestMarker ||
        initial[0].NpcType == initial[1].NpcType || initial[0].ProjectileType == initial[1].ProjectileType))
        throw new InvalidOperationException("The native initial world state is not distinct.");
    process.Refresh();
    long readyPrivate = process.PrivateMemorySize64, peakPrivate = readyPrivate;
    double readyMs = stopwatch.Elapsed.TotalMilliseconds;
    File.WriteAllText(Path.Combine(output, "ready.json"), JsonSerializer.Serialize(initial));
    if (externalGate is not null)
        WaitFor(() => File.Exists(externalGate), TimeSpan.FromMinutes(3), "external test barrier");

    TimeSpan cpuStart = process.TotalProcessorTime;
    long wallStart = Stopwatch.GetTimestamp();
    gate.Set();
    bool staggerVerified = false;
    bool firstUnloadedWhileSurvivorRunning = false;
    long firstUnloadPrivateBytes = 0;
    int survivorTick = -1;
    while (worlds.Any(w => !w.Completed))
    {
        foreach (var world in worlds) world.ThrowIfFailed();
        if (Stopwatch.GetElapsedTime(wallStart) > TimeSpan.FromMinutes(3))
            throw new TimeoutException("The native simulation did not stop in time.");
        process.Refresh(); peakPrivate = Math.Max(peakPrivate, process.PrivateMemorySize64);
        if (stagger && worlds.Length == 2 && !staggerVerified && worlds[0].Completed)
        {
            worlds[0].Join();
            survivorTick = worlds[1].Latest?.MeasuredTicks ?? 0;
            if (worlds[1].Completed) throw new InvalidOperationException("Both native simulations stopped together.");
            // Lifecycle qualification only; do not include forced GC during
            // the normal ABBA runs. The remaining world must survive it.
            for (int i = 0; i < 8 && worlds[0].ContextReference?.IsAlive == true; i++)
            {
                GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); Thread.Sleep(25);
            }
            firstUnloadedWhileSurvivorRunning = worlds[0].ContextReference?.IsAlive == false && !worlds[1].Completed;
            if (!firstUnloadedWhileSurvivorRunning)
                throw new InvalidOperationException("The first context could not be collected while the other world was still active.");
            process.Refresh(); firstUnloadPrivateBytes = process.PrivateMemorySize64;
            staggerVerified = true;
        }
        Thread.Sleep(25);
    }
    foreach (var world in worlds) { world.Join(); world.ThrowIfFailed(); }
    process.Refresh();
    double cpuMs = (process.TotalProcessorTime - cpuStart).TotalMilliseconds;
    double wallMs = Stopwatch.GetElapsedTime(wallStart).TotalMilliseconds;
    WorldResult[] results = worlds.Select(w => w.Result!).ToArray();
    if (stagger && worlds.Length == 2 && (!staggerVerified || results[1].Final.MeasuredTicks <= survivorTick))
        throw new InvalidOperationException("The surviving world did not advance after the first stopped.");

    // Force collection only after all benchmarked simulation has ended.
    for (int i = 0; i < 12 && worlds.Any(w => w.ContextReference?.IsAlive == true); i++)
    {
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); Thread.Sleep(25);
    }
    bool[] unloaded = worlds.Select(w => w.ContextReference?.IsAlive == false).ToArray();
    process.Refresh();
    long afterUnloadPrivate = process.PrivateMemorySize64, afterUnloadManaged = GC.GetTotalMemory(false);
    long afterUnloadCommitted = GC.GetGCMemoryInfo().TotalCommittedBytes;
    // Distinguish collection of the ALC from GC segment/OS private-memory
    // retention. Never do this while a measured world is still running.
    GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
    GC.WaitForPendingFinalizers();
    process.Refresh();
    var report = new { Mode = args[3], ProcessId = Environment.ProcessId, PlayersPerWorld = players, ReadyMs = readyMs,
        ReadyPrivateBytes = readyPrivate, PeakPrivateBytes = peakPrivate, CpuMs = cpuMs, WallMs = wallMs,
        StaggerVerified = staggerVerified, FirstUnloadedWhileSurvivorRunning = firstUnloadedWhileSurvivorRunning,
        FirstUnloadPrivateBytes = firstUnloadPrivateBytes, AfterUnloadPrivateBytes = afterUnloadPrivate,
        AfterUnloadManagedBytes = afterUnloadManaged, AfterUnloadCommittedBytes = afterUnloadCommitted,
        AfterAggressiveCollectionPrivateBytes = process.PrivateMemorySize64, SurvivorTickAtFirstStop = survivorTick,
        ReloadVerified = reload, Unloaded = unloaded, Worlds = results };
    string json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
    File.WriteAllText(Path.Combine(output, "result.json"), json);
    Console.WriteLine(json);
    if (unloaded.Any(x => !x)) throw new InvalidOperationException("A stopped native AssemblyLoadContext is still rooted.");
}
finally
{
    foreach (var world in worlds) world.RequestStop();
    gate.Set();
    foreach (var world in worlds) world.JoinForCleanup();
}

void WaitFor(Func<bool> condition, TimeSpan timeout, string stage)
{
    var wait = Stopwatch.StartNew();
    while (!condition())
    {
        foreach (var world in worlds) world.ThrowIfFailed();
        if (wait.Elapsed > timeout) throw new TimeoutException("Timed out waiting for " + stage);
        Thread.Sleep(25);
    }
}

sealed class WorldRun(string path, WorldRequest request, ManualResetEventSlim gate)
{
    private readonly CancellationTokenSource stop = new();
    private Thread? thread;
    private WorldObservation? latest;
    private string? failure;
    private int completed;
    public WorldObservation? Latest => Volatile.Read(ref latest);
    public bool Completed => Volatile.Read(ref completed) != 0;
    public WorldResult? Result { get; private set; }
    public WeakReference? ContextReference { get; private set; }

    public void Start()
    {
        thread = new Thread(() =>
        {
            try { (Result, ContextReference) = RunIsolated(path, request, Observe, stop); }
            catch (Exception ex) { Volatile.Write(ref failure, ex.ToString()); }
            finally { Volatile.Write(ref completed, 1); }
        }) { IsBackground = true, Name = "world-" + request.Name };
        thread.Start();
    }

    private void Observe(WorldObservation observation)
    {
        Volatile.Write(ref latest, observation);
        if (observation.MeasuredTicks == 0) gate.Wait(stop.Token);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WorldResult, WeakReference) RunIsolated(string path, WorldRequest request, Action<WorldObservation> observe,
        CancellationTokenSource stop)
    {
        var context = new NativeContext(request.Name, path);
        var weak = new WeakReference(context);
        try
        {
            Assembly assembly = context.LoadFromAssemblyPath(path);
            var worker = (IWorldWorker)Activator.CreateInstance(assembly.GetType("EmbeddedWorldWorker.WorldWorker", throwOnError: true)!)!;
            return (worker.Run(request, observe, stop), weak);
        }
        finally { context.Unload(); }
    }

    public void ThrowIfFailed()
    {
        if (Volatile.Read(ref failure) is { } error) throw new InvalidOperationException(request.Name + ": " + error);
    }

    public void RequestStop() => stop.Cancel();
    public void Join()
    {
        if (thread?.Join(TimeSpan.FromSeconds(10)) != true) throw new TimeoutException("Native world thread did not terminate.");
    }
    public void JoinForCleanup() { thread?.Join(TimeSpan.FromSeconds(10)); if (Completed) stop.Dispose(); }
}

sealed class NativeContext(string name, string workerPath) : AssemblyLoadContext("native-world-" + name, isCollectible: true)
{
    private readonly AssemblyDependencyResolver resolver = new(workerPath);
    private readonly string directory = Path.GetDirectoryName(workerPath)!;
    protected override Assembly? Load(AssemblyName assemblyName)
    {
        // The host-owned interface + DTO identity must be shared. Native
        // assemblies and their managed vendor dependencies are private.
        if (assemblyName.Name == typeof(IWorldWorker).Assembly.GetName().Name) return typeof(IWorldWorker).Assembly;
        string? path = resolver.ResolveAssemblyToPath(assemblyName);
        if (path is null)
        {
            string local = Path.Combine(directory, assemblyName.Name + ".dll");
            if (File.Exists(local)) path = local;
        }
        return path is null ? null : LoadFromAssemblyPath(path);
    }
}
