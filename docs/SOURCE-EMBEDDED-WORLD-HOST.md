# Embedded native worlds with collectible AssemblyLoadContext (2026-12-04)

## Scope

This is a deliberately **offline, opt-in** source experiment, not a released
Vega Level-1 backend. `assemble-vega-soa-hosted` applies source patch 113 after
the normal SoA profile. The ordinary `assemble-vega-soa` package does not
include it. The verifier rejects a hosted assembly when asked to verify a
regular release profile.

Each world loads its own copy of the native server and managed dependencies in
a collectible .NET `AssemblyLoadContext`. The host has no Terraria reference;
only the small worker interface, value DTOs and BCL types are shared. Native
entities, tiles, dictionaries, hooks and caches never cross into the host.
This gives each world its own static state, without rewriting the thousands
of references to `Main.tile`, `Main.player`, `Main.npc`, etc.

The experimental `EmbeddedWorldHost.Run` enters the normal native dedicated
world initialization, load, tick and save path. It uses a private absolute save
directory and a copied WLD, bypasses `Program.LaunchGame`'s process-level crash
subscriptions, console input/output configuration and priority changes, and
does not start the socket listener, broadcast thread, GNS or UPNP. In this
offline fixture the native update loop continues even without network peers.
Cancellation is observed by the ordinary dedicated loop; it saves and returns
normally. One native assembly instance is single-use. No thread abortion or
global field swapping is used. Console status messages remain interleaved for
this diagnostic; production log routing is a separate requirement.

## Verification

`EmbeddedWorldProbe` owns the collectible contexts and separate game threads;
`EmbeddedWorldWorker` is loaded privately into each context and uses the
native game types. Each fixture copies the same WLD and creates distinct
same-coordinate tile/chest markers, player names, NPC, projectile and item
types (including reused native slots). The worker executes real native ticks,
checks the GameUpdateCount delta, and verifies that the markers remain local.
The qualification also:

- starts two worlds in one PID on different game threads;
- stops and collects A while B is still simulating, checks that B advances;
- saves the two private WLD copies and reopens each in a new context to
  verify its own persisted chest and tile marker; checks the input file hash;
- verifies collectible context weak references after retirement rather than
  assuming `Unload()` immediately frees all roots;
- compares the same offline worker in two processes (one context each)
  against two contexts in one process, synchronized by a ready barrier.

Run from the repository root with the pinned official server and a disposable
small world fixture:

```powershell
dotnet build src/TerrariaRuntime.SourceSetup -c Release
$tool = 'src/TerrariaRuntime.SourceSetup/bin/Release/net11.0/TerrariaRuntime.SourceSetup.dll'
dotnet $tool assemble-vega-soa-hosted <official-linux-server> <new-workspace> src/TerrariaRuntime.SourceSetup/patches
$native = '<new-workspace>/build-net11/bin/TerrariaServer/release'
dotnet build tests/EmbeddedWorldWorker -c Release "-p:CandidateDirectory=$native" --artifacts-path <new-probe-build>
python tests/EmbeddedWorldQualification.py --host <new-probe-build>/bin/EmbeddedWorldProbe/release/EmbeddedWorldProbe.dll `
    --worker <new-probe-build>/bin/EmbeddedWorldWorker/release/EmbeddedWorldWorker.dll `
    --world <fixture.wld> --output <new-results> --players 255 --ticks 600
```

Use `--lifecycle-only` to skip the performance trials. The script never opens
a public socket or overwrites the supplied input. Generated Terraria source,
binaries and worlds remain in local ignored workspaces.

## Local results

Windows qualification succeeded. In the first two-context run, the native
slots 2 (NPC), 0 (projectile) and 0 (item) held different types in the two
worlds; both contexts had distinct native tiles and different chest/player
names. In a staggered lifecycle trial, A was collected while B was still
active. Both persisted WLD markers reloaded correctly in fresh contexts.
The final clean-source build also passed the lifecycle and 255-per-world
fixture with explicit active-player counts: both worlds retained all 255
active player objects and verified 720 native updates. The release verifier
rejected this hosted assembly, and accepted the normal SoA assembly.

The ABBA trial used 255 synthetic active player objects plus a native boss in
each world, 120 warmup and 600 measured updates per world. CPU measurements
include the post-ready warmup and native saves. These are **offline native
simulations**, not 510 authenticated socket clients or a comparison of two
complete Vega deployment graphs. Each of the eight world runs verified all
720 native updates and context collection after shutdown.

| Metric | Two processes | Two contexts, one process |
| --- | ---: | ---: |
| Aggregate CPU, mean per trial | 25.14 s | 22.58 s |
| Aggregate ready private memory, mean | 1093.13 MiB | 1070.07 MiB |
| Sum of per-process private peaks, mean | 1163.01 MiB | 1154.25 MiB |
| Mean observed per-world TPS | 59.07 | 59.59 |
| Mean native p99 | 10.88 ms | 14.13 ms |
| Over-budget measured ticks, total | 21 | 20 |

The summed individual process peaks are an upper bound for their simultaneous
peak. The small private-memory difference shows that this architecture will
not automatically save the large tile arrays or duplicated native game
catalogues. CPU was about 10% lower in these short trials, but p99 was worse;
these are not production latency guarantees. Raw local reports:
`D:/VegaBuilds/alc-probe-69740ca4/qualification`.

### Memory after unload

A separate four-player staggered lifecycle run measured 994 MiB private on
ready and about 980 MiB after A had been collected while B still ran. Once
both had stopped and the context weak references had cleared, about 762 MiB
private remained, with only 0.48 MiB of live managed objects and 725 MiB of
committed GC heap. An aggressive collection **after all worlds stopped**
reduced private memory to about 30 MiB. Thus successful ALC collection does
not imply immediate OS memory return; CoreCLR can retain/reuse heap segments.
Do not force aggressive GC while a different world is actively simulating.
The long-running repeated create/remove cycle with networked worlds still
needs qualification. Evidence: `memory-lifecycle/result.json` in the same
local work root.

## Remaining work before real Vega integration

- The shared Vega host must own the listener/admission, authorization, SSC,
  global bans/groups, TUI and plugin lifecycle. Load the native world adapter
  alongside each private engine; pass only world/session-scoped contracts
  across contexts. Existing strongly typed `Vega.Terraria` native types cannot
  be exchanged between different engine copies.
- Route accepted connections from host to the appropriate native world via a
  managed transport boundary. Preserve lifetime, queue ownership, session
  generations, disconnect/transfer semantics and SSC. Do not start the stock
  listener/broadcast globally per context. The stock TCP listener's stop
  operation also needs lifetime work before collectible networked hosting.
- Audit platform/native libraries, global console/log routing, process-wide
  callbacks, pending tasks, saves and retirement with real connected clients.
  Prove normal client login, transfer and unload after socket callbacks drain.
- Benchmark complete Vega against existing Level 2 on Windows and Linux.
  ALC is not a security or crash boundary; a process crash still affects all
  worlds. Keep Level 2 as the default for hard isolation. Do not remove the
  explicit-map APIs or generalize a global mutable context merely because the
  offline experiment succeeded.
