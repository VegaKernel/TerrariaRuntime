# Source-first native simulation profile (2026-12-02)

## Scope and methodology

Local Windows x64, .NET 11, Terraria 1.4.6.1 source candidate (frozen combined
source workspace, before patch groups 090/091), small existing world, dedicated
pacing enabled, experimental FastParallel disabled. Native tile storage is
the ordinary native `Tile[,]` array. This is not a Vega process benchmark and
does not measure TCP transport or packet ingress.

`tests/SourceSetupNativeSimulationProbe` extends the existing Vega-style
full-world mixed gameplay fixture using the **native** dedicated lifecycle.
255 active passive peer slots have ordinary player updates, movement, boss
damage and chat activity; capped ordinary server-owned arrows and dropped
items exercise actor updates. Packet sockets count normal outbound sends,
bytes and callbacks without a client network stack. Each sample verifies
that `Main.GameUpdateCount` advances exactly once; mutations occur on the
authoritative game thread. There is no artificial circuit, liquid or tile
update stress. Native autosave is suppressed only within the disposable
fixture. The runner checks the original world hash and a clean lifecycle.

The initial profile is 300 warm-up ticks plus 2,400 measured ticks. The
trace collector attaches at the measurement marker for 30 seconds using
`dotnet-trace --profile dotnet-sampled-thread-time`, then converts to
Speedscope. `tests/AnalyzeSourceSimulationTrace.py` reconstructs the
weighted stacks (the converter emits evented frames), filters the actual
dedicated game loop and excludes pacing/sleep frames. These times are
**sampled managed thread residence estimates**, not exact per-call clocks
or kernel CPU counters. Inclusive subsystem stacks may overlap (e.g. a
projectile calling collision). Nothing is inferred from a zero sample
count about a subsystem's performance under a different workload.

### Initial profile

| Metric | Baseline, 2,400 ticks |
|---|---:|
| TPS | 60.001 |
| CPU ms/tick (process counter) | 6.003 |
| Native tick mean / p99 / p99.9, ms | 4.912 / 8.600 / 10.587 |
| Busy tick mean / p99 / p99.9, ms | 5.361 / 9.053 / 11.014 |
| Busy ticks >16.67 ms | 0 / 2,400 |
| Allocation | 749,826,624 B |
| GC pauses / collections G0/G1/G2 | 26.034 ms / 45/4/0 |
| Working set / private bytes | 621,830,144 / 627,183,616 |
| Movement updates / boss hits / chat messages | 102,000 / 20,400 / 5,100 |
| Mean live projectiles / items / NPCs | 51.11 / 36.05 / 7.83 |
| Sends / output bytes | 33,780,439 / 604,650,665 |

Weighted dedicated-thread trace: 30,022 ms total, 9,030 ms excluding pacing.

| Native subsystem | Inclusive sampled ms | Exclusive sampled ms | Share of non-pacing inclusive samples |
|---|---:|---:|---:|
| Collision | 164.93 | 164.93 | 1.83% |
| Liquid | 10.36 | 10.36 | 0.11% |
| Wiring | 0 | 0 | 0% (no samples) |
| NPC | 246.07 | 230.68 | 2.72% |
| Projectile | 375.34 | 315.60 | 4.16% |
| Item / WorldItem | 59.07 | 12.82 | 0.65% |
| SceneMetrics | 0 | 0 | 0% (no samples) |

The busiest sampled paths are player update / `ItemCheck`; specifically
`Object.MemberwiseClone` below ItemCheck appears in about 6,040 sampled ms.
The fixture sees about 312 KB of allocation per tick. The native
`lastVisualizedSelectedItem` snapshot is publicly observable and is consumed
by player animation calculations; removing it just because the process is
dedicated would be a semantic change, not a demonstrated optimization.
`DetailedFPS.StartNextFrame` / `TimeLogger.StartNextFrame` also appear for
460 ms inclusive; `DataSeries.StartNextFrame` alone accounts for 323 ms
of leaf samples. `NetMessage.orig_SendData` and the runtime packet dispatch
appear prominently even without native TCP I/O.

## Candidate changes and regression checks

* **090 – Collision local tile.** Reuse the already-read current tile and
  slope in `TileCollision` instead of repeatedly indexing the same cell.
  No change to collision branch order, arithmetic, flags, neighboring-cell
  reads/writes, or slope/half-brick/platform semantics.
* **091 – Empty diagnostic series.** After a full-window scan proves all
  slots unused, the next empty rollover can avoid scanning 300 slots.
  Any Add invalidates the fast path through the current used bit; Reset
  invalidates it through count. Preserve public previous/median/p90/max,
  used count, frequency, wraparound, and stale-array Reset behavior.

These are independent **experimental** source patch groups retained in
`src/TerrariaRuntime.SourceSetup/experiments/native-simulation/`, outside
the default source patch directory; they do not change the default IL
pipeline either. The same native probe runs a 4,800-case deterministic collision
differential digest across solid, four slopes, half brick, platform and
actuated tiles; it restores the original references prior to warm-up. It
also checks 10,000 diagnostic frames against a reference implementation
including sparse and dense updates, multiple Adds, Reset and rollover. Probe
results must match for A and B; the regression checks run before timing.

### Uninstrumented 255-peer ABBA

A is the exact frozen baseline and B is A + 090 + 091. Four fresh processes,
each 300 warm-up ticks followed by 600 verified native ticks, same WLD and
pacing settings. No trace attachment. Heavy agent benchmarks were
serialized; ordinary OS/background scheduling can still vary. The mean
NPC and item counts differ slightly due to native randomness.
Later, the fixture sets and restores a deterministic native RNG seed to
reduce this variation in subsequent experiments. The initial profile
and first ABBA in this section were recorded before that fixture-only change.

| Metric | A1 | B1 | B2 | A2 |
|---|---:|---:|---:|---:|
| TPS | 59.995 | 60.005 | 59.774 | 59.995 |
| CPU ms/tick | 6.901 | 8.229 | 8.411 | 5.130 |
| Native mean ms | 5.607 | 5.508 | 6.430 | 4.235 |
| Native p50 ms | 5.440 | 5.315 | 5.083 | 4.048 |
| Native p95 ms | 7.258 | 7.134 | 14.706 | 5.475 |
| Native p99 ms | 9.002 | 8.291 | 24.292 | 6.495 |
| Native p99.9 ms | 10.685 | 10.739 | 36.064 | 8.550 |
| Busy mean ms | 6.072 | 5.986 | 6.930 | 4.650 |
| Busy p95 ms | 7.771 | 7.736 | 15.523 | 5.905 |
| Busy p99 ms | 9.446 | 8.930 | 25.586 | 6.952 |
| Busy p99.9 ms | 11.165 | 11.735 | 36.488 | 8.940 |
| Busy >16.67 ms | 0 | 0 | 24 | 0 |
| Cadence >16.67 ms | 301 | 300 | 290 | 293 |
| Allocated bytes | 187,487,776 | 187,621,416 | 186,597,616 | 188,481,800 |
| GC pause ms | 7.646 | 8.387 | 7.971 | 8.013 |
| GC G0/G1/G2 | 11/1/0 | 11/1/0 | 11/1/0 | 11/1/0 |
| Working set MiB | 589.5 | 589.8 | 590.4 | 589.9 |
| Private MiB | 597.8 | 597.9 | 601.6 | 599.3 |
| Mean live projectiles | 50.48 | 50.64 | 50.85 | 50.33 |
| Mean live items | 33.63 | 32.79 | 32.16 | 33.00 |
| Mean live NPCs | 6.21 | 6.21 | 7.22 | 7.28 |
| Sends | 8,449,965 | 8,441,878 | 8,440,847 | 8,479,087 |
| Output bytes | 150,916,160 | 150,763,209 | 150,868,178 | 151,552,738 |

All four executed exactly 25,500 movement updates, 5,100 boss hits
(71,400 damage), 1,275 chat messages, the same collision digest
`B2089524B5A085C6F1682B741E4143A86CC8F6C19A37D4AAAEE24C3831F17FFB`,
the reference diagnostic checks and a clean lifecycle. Both candidates
compile with the same inherited 744 warnings, zero errors. The original
WLD remains unchanged. The sends/bytes are close but not byte-identical,
because native world simulation continues to evolve independently.

**Decision: do not select these two changes for the default source build.**
The measured CPU and B2 tail worsen despite matching regression checks,
and the A1/A2 spread is already substantial. This experiment does not
prove a full-world gain from either local change. Cadence misses include
small scheduling jitter around the exact 16.667 ms boundary and must
not be conflated with simulation busy overruns. Reducing the major
allocation source (visual snapshots) merits a separate semantics-aware
experiment. Do not infer that Wiring/Liquid are never bottlenecks.

### Isolated diagnostic rollover ABBA

The precise empty-window path of 091 was also measured separately, after
10,000 reference-parity frames and 10,000 empty warm-up rollovers. Each
fresh process performs five runs of 500,000 empty rollovers:

| Trial | Median ns/rollover | Managed allocations, all 2.5M rollovers |
|---|---:|---:|
| A1 | 162.79 | 0 B |
| B1 | 6.65 | 0 B |
| B2 | 7.19 | 0 B |
| A2 | 188.71 | 0 B |

This verifies the expected removal of the empty 300-entry scan, but it
does not establish a full-world improvement; the path is reached only
for wholly unused, full-window diagnostic series. No default changes
are justified by this result alone.

### Follow-up: isolate patch 091 in the full native game loop

The candidate C adds **only 091** to the original A (090 entirely excluded).
New probe assembly sets and restores a fixed `Main.rand` seed. The
world evolves through native scheduling, so actor counts and packet
volumes are still not bit-identical. ABBA with four fresh processes
and the same 300 + 600 ticks:

| Metric | A1 | C1 | C2 | A2 |
|---|---:|---:|---:|---:|
| TPS | 59.996 | 59.993 | 60.036 | 60.011 |
| CPU ms/tick | 6.198 | 6.927 | 6.615 | 7.083 |
| Native mean ms | 4.796 | 5.122 | 5.277 | 5.278 |
| Native p50 ms | 4.648 | 4.978 | 5.087 | 5.161 |
| Native p95 ms | 6.447 | 6.219 | 6.804 | 6.425 |
| Native p99 ms | 7.606 | 7.633 | 8.382 | 7.516 |
| Native p99.9 ms | 12.910 | 9.604 | 10.936 | 9.365 |
| Busy mean ms | 5.237 | 5.576 | 5.741 | 5.755 |
| Busy p50 ms | 5.077 | 5.405 | 5.543 | 5.642 |
| Busy p95 ms | 6.980 | 6.687 | 7.428 | 7.037 |
| Busy p99 ms | 8.335 | 8.091 | 8.852 | 8.026 |
| Busy p99.9 ms | 13.800 | 10.257 | 12.309 | 9.784 |
| Busy >16.67 ms | 0 | 0 | 0 | 0 |
| Cadence >16.67 ms | 294 | 313 | 294 | 306 |
| Allocated bytes | 186,388,496 | 186,398,664 | 186,377,920 | 186,788,224 |
| GC pause ms | 7.639 | 9.047 | 7.977 | 8.189 |
| GC G0/G1/G2 | 11/1/0 | 11/1/0 | 11/1/0 | 11/1/0 |
| Working set bytes | 619,311,104 | 619,773,952 | 618,627,072 | 619,118,592 |
| Private bytes | 626,200,576 | 626,438,144 | 626,573,312 | 626,974,720 |
| Sends | 8,435,550 | 8,438,099 | 8,440,905 | 8,439,022 |
| Output bytes | 150,592,729 | 150,659,278 | 150,727,114 | 150,735,456 |

All four passed the same collision digest, 10,000 diagnostic reference
frames, expected movement/hits/damage/chat totals, and clean world-copy
lifecycle. CPU mean 6.641 ms/tick for A versus 6.771 for C (+1.96%).
No consistent improvement in busy tails, allocation or GC, with substantial
A1/A2 variation already. This isolates 091 from 090 and preserves the
decision: **retain 091 only as an experiment**, not a selected production
optimization. 090 is rejected for default integration as well.

## Reproduction

Prepare two disposable source workspaces from precisely the same source
baseline. Apply only 090/091 to B, then build both with SourceSetup. Build
the probe using each native assembly directory and copy each output to a
separate folder to avoid a stale assembly reference:

```powershell
dotnet build tests/SourceSetupNativeSimulationProbe -c Release `
  -p:SourceCandidateDirectory=<source-workspace>/build-net11/bin/TerrariaServer/release
python tests/SourceSetupNativeSimulation.py --probe <probe>/SourceSetupNativeSimulationProbe.dll `
  --world <existing-test-world.wld> --output <new-run-directory> --ticks 600
```

For profiling only, add `--ticks 2400 --trace <dotnet-trace.exe> --duration 30`;
then process the generated `native.speedscope.json` with
`python tests/AnalyzeSourceSimulationTrace.py <file>`. Keep profile runs
separate from uninstrumented A/B timings.

The isolated diagnostic test uses the same two compiled probe directories:

```powershell
dotnet <probe>/SourceSetupNativeSimulationProbe.dll bench-diagnostics
```

Raw local evidence (not distributed): `D:/VegaBuilds/native-simulation-profile-20261202`.
