using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using Terraria;
using TerrariaRuntime;
using Game = Terraria.Main;
using Generated = HookEvents.Terraria.Main;
using GeneratedNet = HookEvents.Terraria.Netplay;
using Microsoft.Xna.Framework;

if (args.Length != 3)
{
    Console.Error.WriteLine("Usage: <local fixture.wld> <existing evidence root> <local tbot.exe>");
    return 2;
}

#if LEGACY_RUNTIME_BASELINE
// The old package does not declare its map-compression dependency in the
// NuGet closure. Optionally resolve the exact vendor ref supplied locally;
// no source candidate or original asset is copied into the repository.
string? ionicReference = Environment.GetEnvironmentVariable("SOURCE_MAIN_LEGACY_IONIC");
if (!string.IsNullOrWhiteSpace(ionicReference))
{
    string assemblyPath = Path.GetFullPath(ionicReference);
    const string expectedName = "Ionic.Zip.CF, Version=1.9.1.8, Culture=neutral, PublicKeyToken=edbe51ad942a3f5c";
    if (AssemblyName.GetAssemblyName(assemblyPath).FullName != expectedName)
        throw new InvalidOperationException("Incorrect Ionic.Zip.CF reference for legacy baseline.");
    System.Runtime.Loader.AssemblyLoadContext.Default.Resolving += (context, name) =>
        name.FullName == expectedName ? context.LoadFromAssemblyPath(assemblyPath) : null;
}
#endif
string fixture = Path.GetFullPath(args[0]);
string bot = Path.GetFullPath(args[2]);
string evidence = Path.Combine(Path.GetFullPath(args[1]), "main-hooks-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(evidence);
string world = Path.Combine(evidence, "fixture.wld");
File.Copy(fixture, world);
byte[] original = SHA256.HashData(File.ReadAllBytes(fixture));
Directory.SetCurrentDirectory(evidence);
var listener = new TcpListener(IPAddress.Loopback, 0);
listener.Start();
int port = ((IPEndPoint)listener.LocalEndpoint).Port;
listener.Stop();

using var input = new BlockingCollection<string>(1);
Process? peer = null;
using var watchdog = new Timer(_ => Fail(new TimeoutException("Native Main hook test timed out.")), null,
    TimeSpan.FromSeconds(45), Timeout.InfiniteTimeSpan);
int gameThread = 0, inputStartCalls = 0, inputCalls = 0, preInitStatus = 0, tickCalls = 0, autoSaveCalls = 0, serverPassCalls = 0;
bool tested = false;
Generated.set_statusText += CaptureInitialStatus;
Generated.startDedInput += StartInput;
Generated.ReadLineInput += ReadInput;
Hooks.Main.DedicatedWorldReady += WorldReady;
Hooks.Main.DedicatedTickCompleted += TickDone;
try
{
    Terraria.Program.LaunchGame([
        "-world", world, "-savedirectory", Path.Combine(evidence, "data"), "-ip", "127.0.0.1",
        "-port", port.ToString(CultureInfo.InvariantCulture), "-maxplayers", "4",
        "-noupnp", "-nogns", "-lang", "1"
    ]);
    Require(tested && inputStartCalls == 1 && inputCalls >= 1, "Native input, ready and tick assertions passed");
    Require(SHA256.HashData(File.ReadAllBytes(fixture)).AsSpan().SequenceEqual(original), "Original fixture unchanged");
    Console.WriteLine("Source Main and Netplay hooks native smoke: PASS");
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex);
    return 1;
}
finally
{
    StopPeer();
}

void CaptureInitialStatus(object? sender, Generated.set_statusTextEventArgs hook)
{
    if (sender is null && hook.value == "") preInitStatus++;
}

void StartInput(object? sender, Generated.startDedInputEventArgs hook)
{
    Require(sender is null && hook.ContinueExecution, "Dedicated input start before native original");
    inputStartCalls++;
    hook.ContinueExecution = false;
    hook.OriginalMethod(); // actual thread, exactly once
}

void ReadInput(object? sender, Generated.ReadLineInputEventArgs hook)
{
    Require(sender is null && hook.ContinueExecution, "Native ReadLineInput continuation");
    Interlocked.Increment(ref inputCalls);
    // Simulates the TUI's normal input-queue replacement; no console competition.
    hook.ContinueExecution = false;
    hook.HookReturnValue = input.Take();
}

void WorldReady()
{
    try
    {
        Hooks.Main.DedicatedWorldReady -= WorldReady;
        gameThread = Environment.CurrentManagedThreadId;
        Require(Game.dedServ && Game.netMode == 2 && inputStartCalls == 1 && preInitStatus >= 1, "Real native initialization and setter phase");
        Generated.set_statusText -= CaptureInitialStatus;
        VerifyPath();
        VerifyStatus();
        VerifyAutosave();
        VerifyPacketPass();
        Generated.DoUpdate_AutoSave += ObserveAutoSave;
        GeneratedNet.UpdateServerInMainThread += ObservePacketPass;
        Generated.Update += ObserveTick;

        var start = new ProcessStartInfo(bot)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = evidence
        };
        foreach (string arg in new[]{"-s", $"127.0.0.1:{port}", "-n", "SourceMainFixture", "-h"})
            start.ArgumentList.Add(arg);
        peer = Process.Start(start) ?? throw new InvalidOperationException("Could not start ordinary fixture client.");
        peer.BeginOutputReadLine();
        peer.BeginErrorReadLine();
    }
    catch (Exception ex) { Fail(ex); }
}

void VerifyPath()
{
    string native = Game.terraria_runtime_hook_get_worldPathName();
    Require(Game.worldPathName == native && Path.GetFullPath(native) == world, "Native world path unchanged");
    int first = 0, second = 0;
    void First(object? _, Generated.get_worldPathNameEventArgs hook)
    {
        Require(hook.OriginalMethod() == native && hook.ContinueExecution, "World path OriginalMethod");
        hook.HookReturnValue = "fixture-image-path";
        hook.ContinueExecution = false;
        first++;
        Generated.get_worldPathName -= Second;
    }
    void Second(object? sender, Generated.get_worldPathNameEventArgs hook)
    {
        Require(sender is null && !hook.ContinueExecution && hook.HookReturnValue == "fixture-image-path", "Path shared multicast state");
        second++;
    }
    Generated.get_worldPathName += First;
    Generated.get_worldPathName += Second;
    try
    {
        Require(Game.worldPathName == "fixture-image-path" && first == 1 && second == 1, "Path override and captured subscriber snapshot");
        Require(Game.worldPathName == "fixture-image-path" && first == 2 && second == 1, "Unsubscribe effective on next invocation");
    }
    finally
    {
        Generated.get_worldPathName -= First;
        Generated.get_worldPathName -= Second;
    }
    Require(Game.worldPathName == native, "Native world path after detach");
}

void VerifyStatus()
{
    var previous = Game.statusText;
    int generated = 0, legacy = 0;
    void ObserveLegacy(object? sender, Hooks.Main.StatusTextChangeArgs hook)
    {
        Require(sender is null && hook.Value == "rewritten", "Generated mutation forwarded into legacy original");
        legacy++;
        hook.Value = "final";
    }
    void ObserveGenerated(object? sender, Generated.set_statusTextEventArgs hook)
    {
        Require(sender is null && hook.ContinueExecution, "Generated status sender and continuation");
        generated++;
        switch (hook.value)
        {
            case "cancel":
                hook.ContinueExecution = false;
                break;
            case "explicit":
                hook.ContinueExecution = false;
                hook.OriginalMethod("rewritten");
                break;
            default:
                hook.value = "rewritten";
                break;
        }
    }
    Hooks.Main.StatusTextChange += ObserveLegacy;
    Generated.set_statusText += ObserveGenerated;
    try
    {
        Game.statusText = "automatic";
        Require(Game.statusText == "final" && generated == 1 && legacy == 1, "Status automatic original path");
        Game.statusText = "cancel";
        Require(Game.statusText == "final" && generated == 2 && legacy == 1, "Status cancellation suppresses original and legacy");
        Game.statusText = "explicit";
        Require(Game.statusText == "final" && generated == 3 && legacy == 2, "Status explicit original exactly once");
    }
    finally
    {
        Generated.set_statusText -= ObserveGenerated;
        Hooks.Main.StatusTextChange -= ObserveLegacy;
    }
    // Isolate the no-subscriber setter from startup strings and log formatting.
    for (int i = 0; i < 100_000; i++) Game.statusText = "fixture";
    long allocated = GC.GetAllocatedBytesForCurrentThread();
    long start = Stopwatch.GetTimestamp();
    for (int i = 0; i < 2_000_000; i++) Game.statusText = "fixture";
    double ns = Stopwatch.GetElapsedTime(start).TotalNanoseconds / 2_000_000;
    long bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
    Require(Game.statusText == "fixture", "Native setter no subscriber");
#if !LEGACY_RUNTIME_BASELINE
    Require(bytes == 0, "Source no-subscriber setter allocates zero bytes");
#endif
    Console.WriteLine($"Status setter: {ns:F2} ns/call; {bytes / 2_000_000.0:F2} B/call");
    Game.statusText = previous;
}

void VerifyAutosave()
{
    // Same native timer used by the maintenance adapter; only inspect its state.
    var saveTime = (Stopwatch)(typeof(Game).GetField("saveTime", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
        ?.GetValue(null) ?? throw new InvalidOperationException("Native save timer unavailable."));
    saveTime.Reset();
    Game.DoUpdate_AutoSave();
    Require(saveTime.IsRunning, "Native autosave starts timer with no event");
    saveTime.Reset();
    int calls = 0;
    void Cancel(object? sender, Generated.DoUpdate_AutoSaveEventArgs hook)
    {
        Require(sender is null && hook.ContinueExecution, "Autosave pre hook");
        hook.ContinueExecution = false;
        calls++;
        if (calls == 2) hook.OriginalMethod();
    }
    Generated.DoUpdate_AutoSave += Cancel;
    try
    {
        Game.DoUpdate_AutoSave();
        Require(!saveTime.IsRunning && calls == 1, "Autosave scheduler veto");
        Game.DoUpdate_AutoSave();
        Require(saveTime.IsRunning && calls == 2, "Autosave explicit native continuation");
    }
    finally
    {
        Generated.DoUpdate_AutoSave -= Cancel;
        saveTime.Reset();
    }
}

void VerifyPacketPass()
{
    var previous = Hooks.Netplay.ServerPacketPass;
    int nativeCalls = 0, calls = 0;
    void Decide(object? sender, GeneratedNet.UpdateServerInMainThreadEventArgs hook)
    {
        Require(sender is null && hook.ContinueExecution, "Packet pass pre hook");
        calls++;
        if (calls == 1) Require(nativeCalls == 1, "Before native pass");
        hook.ContinueExecution = false;
        if (calls == 2) hook.OriginalMethod();
    }
    Hooks.Netplay.ServerPacketPass = () => nativeCalls++;
    try
    {
        Netplay.UpdateServerInMainThread();
        Require(nativeCalls == 1, "Existing direct packet-pass owner called");
        GeneratedNet.UpdateServerInMainThread += Decide;
        Netplay.UpdateServerInMainThread();
        Require(nativeCalls == 1 && calls == 1, "Packet-pass wrapper veto");
        Netplay.UpdateServerInMainThread();
        Require(nativeCalls == 2 && calls == 2, "Packet-pass explicit continuation once");
    }
    finally
    {
        GeneratedNet.UpdateServerInMainThread -= Decide;
        Hooks.Netplay.ServerPacketPass = previous;
    }
}

void ObserveAutoSave(object? sender, Generated.DoUpdate_AutoSaveEventArgs hook)
{
    Require(Environment.CurrentManagedThreadId == gameThread && sender is null, "Actual autosave thread");
    autoSaveCalls++;
    hook.ContinueExecution = false; // mirror Vega's native scheduler ownership during this test
}

void ObservePacketPass(object? sender, GeneratedNet.UpdateServerInMainThreadEventArgs hook)
{
    Require(Environment.CurrentManagedThreadId == gameThread && sender is null, "Actual server packet-pass thread");
    serverPassCalls++;
}

void ObserveTick(Game sender, Generated.UpdateEventArgs hook)
{
    Require(Environment.CurrentManagedThreadId == gameThread && ReferenceEquals(sender, Game.instance) && hook.ContinueExecution,
        "Actual Main.Update authoritative sender before continuation");
    tickCalls++;
    if (tickCalls == 1)
    {
        // One normal explicit continuation, no double invocation.
        hook.ContinueExecution = false;
        hook.OriginalMethod(hook.gameTime);
    }
}

void TickDone(TimeSpan _)
{
    try
    {
        if (tested || tickCalls < 3) return;
        Require(autoSaveCalls == tickCalls && serverPassCalls >= tickCalls, "Explicit and implicit continuations reach native tick phases exactly once");
        Require(Netplay.HasFullyConnectedClients && inputCalls >= 1, "Actual ordinary game session and native input callback");
        tested = true;
        Console.WriteLine($"Tick hook {tickCalls}; autosave {autoSaveCalls}; packet pass {serverPassCalls}");
        input.Add("exit-nosave");
    }
    catch (Exception ex) { Fail(ex); }
}

void StopPeer()
{
    if (peer is null) return;
    try
    {
        if (!peer.HasExited)
        {
            peer.StandardInput.WriteLine("quit");
            peer.StandardInput.Flush();
            if (!peer.WaitForExit(3000)) peer.Kill();
        }
    }
    catch (InvalidOperationException) { }
    catch (IOException) { }
}

void Fail(Exception ex)
{
    Console.Error.WriteLine(ex);
    StopPeer();
    Environment.Exit(1);
}

static void Require(bool value, string description)
{
    if (!value) throw new InvalidOperationException(description);
}
