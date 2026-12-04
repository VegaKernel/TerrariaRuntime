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

### Tail-latency attribution (same hosted candidate, 2026-12-04)

The original 600-tick trials were too short for an independent per-world
p99.9 estimate (with nearest-rank quantiles, p99.9 is the maximum for 600
samples). Repeat the ABBA with 1,800 measured native ticks per world and
120 warmup updates, retaining individual tick timings. The optional diagnostic
records native busy time, inter-tick cadence, thread-local and process-wide JIT
compilation time, cumulative GC pause deltas and allocation counters. On Windows
it also records OS thread ID and CPU cycles for correlation with EventPipe.
No production hooks were added; the diagnostic uses the existing update and
completed-tick hooks and writes the preallocated trace after simulation.

```powershell
python tests/EmbeddedWorldQualification.py --host <probe.dll> --worker <worker.dll> `
    --world <fixture.wld> --output <new-results> --players 255 --ticks 1800 `
    --warmup 120 --trace --skip-lifecycle
python tests/AnalyzeEmbeddedWorldTicks.py <new-results> --warmup 120
```

Pooled nearest-rank quantiles (7,200 measured ticks per topology, Windows,
offline fixture, same dedicated engine assembly):

| Metric | Two processes | Two contexts, one process |
| --- | ---: | ---: |
| Busy p50 | 6.687 ms | 7.115 ms |
| Busy p95 | 8.475 ms | 9.738 ms |
| Busy p99 | 10.681 ms | 11.565 ms |
| Busy p99.9 | 24.900 ms | 36.300 ms |
| Busy maximum | 149.501 ms | 199.360 ms |
| Cadence p99.9 | 34.661 ms | 45.115 ms |
| Ticks over 16.67 ms | 20 | 27 |
| Over-budget ticks with JIT >= half of the excess over budget | 20 | 27 |
| Over-budget ticks with GC pause > 1 ms | 0 | 0 |
| Diagnostic p99.9 of busy minus thread-local JIT | 11.707 ms | 12.414 ms |

The worst pair tick (199.360 ms) compiled 73 methods synchronously on that
world's game thread, accounting for 191.566 ms with no GC pause. Its
two-process counterpart's maximum was 149.501 ms, including 137.493 ms of JIT.
Subtracting recorded JIT time is an attribution diagnostic, **not** a
benchmark of a hypothetical precompiled server.

A separate pair run with CLR JIT/GC EventPipe events matched the JIT start and
load events to the raw update window and OS game thread. Examples:

| Tick | Busy | Synchronous JIT | Largest individual method compilations |
| --- | ---: | ---: | --- |
| A/438 | 125.573 ms | 118.534 ms | `Projectile.Kill_Inner` (62.26 ms), `Projectile.Damage_PVE_Inner` (33.03 ms), `Projectile.Colliding` (12.19 ms) |
| A/795 | 120.326 ms | 111.522 ms | `NPC.HitEffect` (63.54 ms), `Projectile.StatusNPC` (5.49 ms), `NPC.StrikeNPC_Inner` (4.84 ms) |
| A/304 | 75.812 ms | 68.650 ms | `WorldGen.KillTile_MakeTileDust` (49.87 ms), `WorldGen.KillTile_GetItemDrops` (9.36 ms) |
| B/1801 | 25.040 ms | 18.534 ms | `WorldGen.GrowTree` (12.15 ms), `WorldGen.SecretSeed..cctor` (4.56 ms) |

These are late first-use paths in native NPC death, projectile collision/death
and random world updates. The extra tail in this sample is mostly synchronous
compilation, not a demonstrated shared-GC stall or ALC dispatch overhead.
Timing and number of first-use paths depend on native random events; this
experiment does not prove that ALC intrinsically makes JIT slower. Each private
engine still has its own native code paths to compile, just as in two separate
processes. Do not use aggregate process JIT time to attribute a particular
world's tick: the other world and CLR background threads can compile concurrently.

As a control, repeat the entire ABBA with 1,200 warmup updates (roughly 20
seconds) followed by another 1,800 measured updates per world. Both topologies
retained 255 active player objects per world. Pooled results:

| Metric | Two processes | Two contexts, one process |
| --- | ---: | ---: |
| Busy p99 | 10.171 ms | 9.996 ms |
| Busy p99.9 | 13.022 ms | 13.278 ms |
| Busy maximum | 139.703 ms | 26.368 ms |
| Cadence p99.9 | 23.016 ms | 22.887 ms |
| Ticks over 16.67 ms | 4 | 4 |
| Over-budget ticks with JIT >= half of the excess over budget | 4 | 4 |
| Over-budget ticks with GC pause > 1 ms | 0 | 0 |

The p99.9 gap fell from 11.400 ms to 0.256 ms in this independent warmed
trial. The maximum two-process tick still included 130.684 ms of synchronous
JIT, so a fixed-duration warmup is not a complete solution. This motivated
the targeted pre-admission method preparation described below, rather than
changing GC settings or tile storage.
The hosted profile remains experimental; these tests do not establish a
production networking or cross-platform performance guarantee.

Raw reports, individual `ticks.csv`, the EventPipe `jit.nettrace` and decoded
JIT events are retained under `D:/VegaBuilds/alc-tail-20261204`.

### Targeted JIT preparation (patch 114)

Both `assemble-vega-soa` and `assemble-vega-soa-hosted` now apply
`114-dedicated-jit-warmup.patch` after their respective world patches.
After a successful world load, before starting the dedicated listener or
reporting world readiness, `DedicatedJitWarmup` prepares the 32 observed
expensive native method bodies via `RuntimeHelpers.PrepareMethod`. It does not
invoke gameplay methods, run type initializers explicitly, change the world,
or compile the entire assembly. There are no retained `MethodInfo` objects,
background callbacks or shared cross-context native references. It emits a
warning and leaves ordinary lazy JIT available for unsupported methods.

The optimization is enabled by default; `TERRARIARUNTIME_DISABLE_DEDICATED_JIT_WARMUP=1`
is a diagnostic baseline switch, not a Vega configuration option. The source
verifier checks the preparation call precedes `Netplay.StartServer`. The
ordinary native and hosted readiness probes require all 32 methods prepared
without skips when enabled, and no prepared methods when disabled.

Reproduction with the same patched native assembly, in a fresh directory:

```powershell
python tests/EmbeddedWorldQualification.py --host <probe.dll> --worker <worker.dll> `
    --world <fixture.wld> --output <new-results> --players 255 --ticks 1800 `
    --warmup 120 --trace --skip-lifecycle --compare-jit-warmup
python tests/AnalyzeEmbeddedWorldTicks.py <new-results> --warmup 120 --compare-jit-warmup
```

ABBA (off/on/on/off), two ALCs in one process, 255 active synthetic player
objects and a native boss per world. Each condition contains 7,200 measured
updates after 120 warmup ticks; pooled nearest-rank quantiles:

| Metric | Lazy JIT | Targeted preparation |
| --- | ---: | ---: |
| Busy p50 | 6.926 ms | 6.727 ms |
| Busy p95 | 9.357 ms | 8.508 ms |
| Busy p99 | 11.962 ms | 10.571 ms |
| Busy p99.9 | 91.954 ms | 14.458 ms |
| Busy maximum | 152.822 ms | 20.199 ms |
| Cadence p99.9 | 102.219 ms | 24.285 ms |
| Over-budget ticks | 30 | 7 |
| Mean observed TPS | 59.522 | 60.000 |
| Mean per-trial CPU after ready (excludes preparation) | 43.133 s | 41.641 s |
| Mean ready private memory | 1089.28 MiB | 1078.58 MiB |
| Mean pre-admission preparation per world | 0 ms | 388.52 ms |

The rare tail improved by approximately 84% in this offline trial. Seven
remaining slow ticks still included nested/other first-use compilation. This
does not imply that every method or every native workload is precompiled, nor
that real 510-client Vega deployments achieve these figures. Do not expand the
list indiscriminately: retest candidate methods against actual traces. Raw
reports: `D:/VegaBuilds/jit-warmup-20261204/abba`.

The regular source-built package passed clean consumer compilation, world
generation, native gameplay, WLD load and owner retirement. The same WLD with
preparation off/on produced identical ready-tile and WLD section hashes and
the same native gameplay result. A disposable Vega RC15 deployment using the
new native DLL also passed loopback REST, schematic export, sandbox readiness,
policy isolation and graceful shutdown. The hosted lifecycle test passed
independent save/reload and collection of a retired context while its sibling
continued ticking. The ALC profile
continues to be opt-in, but the JIT preparation is independent of it and is
included in the ordinary SoA profile for subsequent releases.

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
