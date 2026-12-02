# Source-built Vega integration profile

The local source pipeline now includes the eleven directly used
`On.Terraria` continuation boundaries (080–083), in addition to the 25
generated hooks verified by the previous profile. The native receive
readiness policy is a regular C# callback (084), not a runtime IL edit.
085 exposes only the native members identified by compiling the actual
Vega consumer; it does not publicize the entire game assembly.
086 uses the actual process OS for the console encoding.
087 replaces longer ordinary receive-buffer compaction tails with bulk copying;
088 enables the qualified rectangular WLD RLE path unless explicitly disabled;
096 eliminates the redundant dedicated remote idle ItemCheck snapshot.
097 enables bounded tick debt in the Windows source profile (explicit opt-out);
FastParallel remains opt-in because its combined gains were not established.

The continuation chain is constructed when subscriptions change, not
during gameplay. Latest registration is outermost, multicast registration
retains its original semantics, and an in-flight call holds an immutable
continuation. Duplicate registration fails before publishing any handler.
See [native gameplay hooks](SOURCE-ON-GAMEPLAY-HOOKS.md).

## Build a local integration candidate

Run from the TerrariaRuntime repository:

```powershell
dotnet build src/TerrariaRuntime.SourceSetup -c Release
$tool = "src/TerrariaRuntime.SourceSetup/bin/Release/net11.0/TerrariaRuntime.SourceSetup.dll"
dotnet $tool assemble-vega $officialLinuxServer $newWorkspace src/TerrariaRuntime.SourceSetup/patches
dotnet $tool verify $newWorkspace --vega-integration
```

Use the source profile directly when compiling Vega, rather than replacing
the legacy assembly in an existing deployment:

```powershell
$native = Join-Path $newWorkspace "build-net11/bin/TerrariaServer/release"
dotnet publish src/Vega.Runtime -c Release --no-self-contained "-p:TerrariaRuntimeSourceDir=$native" --artifacts-path $newBuildRoot -o $newDeployment
```

The second command is run from the Vega repository. The opt-in property
replaces the published TerrariaRuntime and MonoMod package references at
the native boundary; the source candidate uses its own assembly identity
and matching vendor libraries. SDK and Core contracts are unchanged.
The default Vega build still uses the published IL runtime.

## Local integrated qualification

The actual Vega.Terraria project compiled with zero warnings/errors;
the complete Vega.Server publish, including all modules, succeeded.
A subsequent clean `assemble-vega` from the pinned official input including
097 and an independent `verify --vega-integration` both succeeded.
The source verifier reported 25/25 generated hooks, 11/11 continuation
hooks, receive readiness and lifecycle PASS. All 94 approved embedded
resources matched; the only three approved vanilla-signature changes
were statusText and the two concrete-provider grid signatures.

On Windows:

- A real source-built Vega process loaded an existing small `.vworld`
  with a cache hit and no fallback, saved the canonical WLD, captured
  its native snapshot, rebuilt the image, and shut down.
- The existing direct-session handoff smoke started three Vega processes,
  authenticated an ordinary TCP client, transferred it from primary to
  sandbox to second sandbox to primary, preserved the single client TCP
  session and verified the authoritative SSC inventory in every world.
  The final server exit code was zero.
- The old Windows console contract (UTF-16LE on redirected input) now
  works in the source profile. Without 086 the Linux-origin executable
  used a different input encoding and native console commands were not
  recognized by the existing deployment tooling.

The local evidence root is
`D:/VegaBuilds/source-vega-integration-fc326402`. No original game
source or generated candidate binaries are tracked or uploaded.

### Whole-Vega 255-player ABBA

Both servers were rebuilt from the same Vega working tree, A against
published TerrariaRuntime 1.1.11, B against the source profile through
086, with their corresponding benchmark plugin. The fixture used a
medium world, Paged, normal Ordered TCP defaults, 255 passive localhost
receivers, 300 warmup and 600 measured authoritative ticks in each
fresh process. It executed ordinary movement, NPC damage and chat;
every transport payload hash and all 600 native world updates were
verified per run. No synthetic malformed input was generated.

| Metric | A1 legacy | B1 source | B2 source | A2 legacy |
|---|---:|---:|---:|---:|
| CPU ms/tick | 57.01 | 56.72 | 42.68 | 48.49 |
| Busy p50 ms | 14.36 | 13.28 | 12.32 | 14.00 |
| Busy p95 ms | 18.19 | 17.60 | 16.09 | 17.54 |
| Busy p99 ms | 20.00 | 21.21 | 18.11 | 19.41 |
| Busy p99.9/max ms | 22.76 | 169.33 | 25.16 | 21.32 |
| Busy ticks >16.67 ms | 76 | 49 | 19 | 60 |
| Allocated bytes | 323997920 | 302662352 | 297019776 | 327044784 |
| GC pause ms | 55.67 | 55.69 | 53.07 | 55.68 |
| Gen0/Gen1/Gen2 | 19/1/0 | 18/0/0 | 18/0/0 | 20/1/0 |
| Private bytes | 933416960 | 913092608 | 905392128 | 930254848 |

Source allocation totals decreased by about 8% and the average number
of busy budget overruns halved. CPU per tick was about 6% lower on
average but varied substantially. One source run had a 169 ms busy
outlier, so p99/p99.9 stability is not yet established. Both profiles
still used the vanilla pacing/debt behavior (experimental pacing
disabled for this comparison), which can report >60 TPS during
catch-up; it is not evidence of a higher sustained simulation rate.

The source-compatible benchmark plugin builds with
`-p:TerrariaRuntimeSourceDir=$native`. Use the existing
`Vega/scripts/Measure-MixedGameplay.ps1` with
`-FullWorld -Ticks 600 -Modes optimized -TransportModes ordered -ServerTransportDefaults`
and alternate the two clean deployments. Raw results are local in
`full-vega-abba/` under the evidence root.

## Concurrent three-world qualification (final source profile)

`Vega/scripts/Measure-MultiProcessGameplay.py` starts three independent
server processes on small worlds with 85 active benchmark player slots
and passive Ordered TCP receivers per process. Each process completed 300
warmup and 600 measured updates, with verified native simulation and output
hashes. Actual measurement overlap was 5.50/9.86/9.96/5.14 seconds in ABBA.
The source profile includes 087, 088, 096 and the Windows default 097;
these are combined deployment results, not an isolated storage comparison.

| Metric (3 processes combined) | A1 legacy | B1 source | B2 source | A2 legacy |
|---|---:|---:|---:|---:|
| CPU ms | 25046.9 | 19140.6 | 19437.5 | 23953.1 |
| Allocated MiB | 250.6 | 195.5 | 195.5 | 248.6 |
| Sum of private-memory samples MiB | 1595.3 | 1402.3 | 1420.2 | 1591.8 |
| Worst world busy p99 ms | 5.79 | 9.06 | 6.70 | 6.05 |
| Busy budget overruns | 0 | 6 | 5 | 0 |
| TPS range across worlds | 94.96–108.00 | 58.77–60.05 | 58.57–60.05 | 102.99–116.86 |

Mean CPU for equal verified work fell by 21.3%, allocations by 21.7%,
and summed private-memory samples by 11.5%. However, the source runs had
rare native busy outliers up to 202 ms, and worst-world p99 increased.
All eleven over-budget source ticks had no recorded GC pause; the
native update accounted for approximately 99% of the average busy time in
each affected process. Thus neither allocation reduction nor packet
delivery alone explains the remaining tail. Further time-resolved native
profiling is needed to distinguish algorithm spikes, compilation and OS
scheduling; the aggregate stage timers cannot identify the cause.
The legacy trials accumulated tick debt during initialization and repaid it
in bursts, finishing the same number of ticks in a shorter window; this is
not a sustained 95–117 TPS production rate. These measurements demonstrate
multi-process execution, not a latency or stable-60-TPS win. Raw reports:
`D:/VegaBuilds/source-vega-integration-fc326402/multiprocess-abba`.

The final source profile also repeated the three-world TCP/SSC handoff
successfully with an ordinary test client (one TCP stream, three world
transfers, preserved inventory, exit code 0). A complete framework-dependent
Vega publish targeting `linux-x64` succeeded on Windows; this is a cross-build,
not an executed Linux qualification. The source-setup CI workflow now includes
native generation, save and reload on Windows and Ubuntu.

## Remaining qualification gates

### Large-world combined profile

The final profile was also tested in ABBA on an independently generated
8400 × 2400 WLD, 255 active synthetic slots and Ordered TCP receivers,
300 warmup + 600 verified native updates per trial. All four trials passed
the output hash verification; each performed 25,500 movement updates,
5,100 boss hits and 1,275 chat messages.

| Metric | A1 legacy | B1 source | B2 source | A2 legacy |
|---|---:|---:|---:|---:|
| TPS | 73.24 | 59.82 | 58.40 | 75.90 |
| CPU ms | 31015.6 | 32281.2 | 28687.5 | 28625.0 |
| Allocated MiB | 309.83 | 236.90 | 236.14 | 305.64 |
| GC pause ms | 55.71 | 42.02 | 43.84 | 47.48 |
| Working set MiB | 1349.1 | 1249.9 | 1259.4 | 1335.3 |
| Private bytes MiB | 1284.0 | 1253.4 | 1258.2 | 1271.4 |
| Busy p50 ms | 13.24 | 12.60 | 12.20 | 12.88 |
| Busy p95 ms | 17.22 | 16.39 | 14.43 | 15.81 |
| Busy p99 ms | 18.78 | 19.14 | 16.65 | 18.01 |
| Busy p99.9/max ms | 24.74 | 42.03 | 195.28 | 19.90 |
| Busy overruns | 39 | 25 | 6 | 17 |

Mean allocation decreased by 23.1%, GC pause duration by 16.8% and
working-set samples by 6.5%. CPU increased by 2.2%, within the sizable
between-trial variation. Mean busy overruns fell from 28 to 15.5, but
the 195-ms native-dominated non-GC outlier remains a regression gate.
Do not promote a source production default based solely on average TPS
or allocations. Raw reports: `D:/VegaBuilds/source-vega-integration-fc326402/large-world-abba`.

### Release decision

This is a local **actual Vega integration**, not a binary-compatible
replacement for the distributed TerrariaRuntime NuGet package. Native
third-party plugins compiled against the old merged runtime must be
rebuilt or remain on the legacy runtime. The source build uses separate
vendor FNA/ReLogic assemblies. Linux runtime and full production-package
qualification, longer sustained high-load measurements with native-tail
diagnostics and the remaining experimental performance decisions are required before
switching the production default. Keep the legacy build available.
