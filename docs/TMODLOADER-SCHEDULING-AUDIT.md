# Dedicated scheduler qualification (Terraria 1.4.6.1)

Scope: tModLoader modernization items 3 and 4. No network or world format
changes; the authoritative game-thread path and the existing runtime lifecycle
callbacks remain the same. Both candidates are **opt-in**, read once per
process. To disable, leave the corresponding variable unset or set it to 0:

- `TERRARIARUNTIME_DEDICATED_TICK_PACING=1`: paced connected-world native ticks
  at a monotonic 60 Hz target. Drop expired whole tick deadlines rather than
  carrying an unlimited backlog. Native idle/network-only ticks retain their
  original pacing. A transition out of the connected mode resets the target
  and vanilla credit. Stop, world load/save, packet pass and tick hooks are not
  reordered.
- `TERRARIARUNTIME_FASTPARALLEL_WAIT=1`: retain the native contiguous range
  partition and synchronous caller range, but do not elevate the calling
  thread's priority or spin indefinitely. Worker completion is in finally;
  after a failure, **all started ranges are joined before propagation**.
  Report a stalled barrier after ten seconds; do not resume world simulation
  while workers may still own mutable state. There is no global cap across
  sandbox processes; operating system CPU allocation and standard .NET
  processor count control remain the deployment's responsibility.

## Upstream and native audit

Primary references:

- [tModLoader 1.4.5 Main.cs patch](https://github.com/tModLoader/tModLoader/blob/1.4.5/patches/tModLoader/Terraria/Main.cs.patch),
  dedicated loop rewrite uses a monotonic stopwatch and a future tick target.
- [tModLoader #3593](https://github.com/tModLoader/tModLoader/pull/3593),
  [FastParallel source patch](https://github.com/tModLoader/tModLoader/blob/1.4.5/patches/TerrariaNetCore/ReLogic/Threading/FastParallel.cs.patch):
  remove priority escalation and unbounded busy waiting, ensure barrier
  notification on failures and report starvation.
- [Win32 high-resolution waitable timers](https://learn.microsoft.com/en-us/windows/win32/api/synchapi/nf-synchapi-createwaitabletimerexw),
  [relative one-shot deadlines](https://learn.microsoft.com/en-us/windows/win32/api/synchapi/nf-synchapi-setwaitabletimer).

The implementation is original, based on those algorithms and on the local
1.4.6.1 IL, rather than copying proprietary decompiled source or bringing over
tModLoader's mod machinery. No decompiled source is included.

1. Existing runtime already uses Stopwatch, but its native `Main.DedServ`
   resets it each update and carries a double credit without an upper limit.
   When the next tick is not due it repeatedly calls Sleep(0). Empty worlds use
   a separate sleep/debt reset policy. Do not turn the no-player maintenance
   callback into simulated world ticks. The candidate keeps the native
   stopwatch reset at the actual update boundary so Vega's tick-duration hook
   retains its meaning. The independent IL insertion checks the original
   native scheduling anchors instead of replacing the entire server loop.
2. Native `ReLogic.Threading.FastParallel.For` still elevates the caller's
   priority and spin-waits on CountdownEvent. The native range callback
   fails to signal if the action throws. Instead of returning on timeout
   (which could expose partially-mutated state), the candidate records
   failures and waits for all ranges. A single range is still immediate.
3. Native IL call-site census finds FastParallel.For in WorldGenerator.HashWorld,
   TileSnapshot.Save/Restore/Swap, testing backups/restores, lighting and
   debug world-generation UI. No use in the ordinary dedicated simulation
   path was found. **FastParallel improvements are not evidence of higher
   gameplay TPS.** Generation/snapshot benchmarks require a separate fixture.
4. Positive millisecond Sleep alone produced large tick cadence jitter on the
   tested Windows system. The Windows candidate therefore uses a private
   one-shot high-resolution waitable timer (supported from Windows 10 1803),
   releases it on idle transition/shutdown, and falls back to managed Sleep
   when unsupported. No global `timeBeginPeriod` change. Other platforms use
   the same monotonic scheduling with managed Sleep.

## FastParallel results

Windows 10 x64, .NET 11.0.100 SDK, original runtime 1.1.11 and isolated patched
runtime at the same source revision. Native and candidate selected by process
environment from the same patched assembly. Two logical CPUs selected by the
fixture, `DOTNET_PROCESSOR_COUNT=4` (3 ranges), 2500 batches of 4096 disjoint
values each, deterministic CPU work, identical checksums. Pressure consists of
two separate local competing CPU threads, not external traffic or a game
client. CPU includes the competing threads; wall time therefore matters as
well. A/B/B/A order for each group.

| Competitors | Mode | Wall ms | CPU ms | B/batch | p50 ms | p95 ms | p99 ms | p99.9 ms | Max ms |
| ---: | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 0 | A1 Native | 660.3 | 1312.5 | 400.30 | .2633 | .2671 | .2849 | .3956 | .4217 |
| 0 | B1 Wait | 637.1 | 1218.8 | 248.00 | .2506 | .2686 | .3282 | .4590 | .6787 |
| 0 | B2 Wait | 623.7 | 1140.6 | 248.45 | .2507 | .2673 | .3842 | .4654 | .8443 |
| 0 | A2 Native | 690.2 | 1375.0 | 400.01 | .2511 | .2662 | .3096 | 8.9427 | 18.4706 |
| 2 | A1 Native | 1532.3 | 3125.0 | 400.49 | .2631 | .2680 | .4831 | 47.6441 | 134.5183 |
| 2 | B1 Wait | 1846.3 | 3671.9 | 248.00 | .2646 | .2704 | 31.6497 | 48.7706 | 63.8227 |
| 2 | B2 Wait | 1662.4 | 3343.8 | 248.00 | .2642 | .2691 | 24.5016 | 55.2728 | 74.3999 |
| 2 | A2 Native | 7482.3 | 14953.1 | 400.30 | .2633 | .2699 | 63.1285 | 64.5933 | 5186.2261 |

A preliminary independent baseline pair (2000 batches, same two-core
pressure) recorded a 9791.9 ms native maximum, whereas the first waiting
candidate recorded a 64.1 ms maximum. These are significant but variable
scheduler tails, not throughput guarantees. Candidate allocation falls about
38%; uncontended elapsed time improves modestly. At contention the lower
caller priority plus waiting sometimes increases individual wake latency
relative to the best native series (see p99); the native series also exhibits
much larger stalls. The candidate deliberately gives workers and unrelated
server work a chance to make progress. **Do not enable it by default on the
basis of this CPU-only fixture.**

The test probe executes actual patched `FastParallel.For`, verifies exact
partition coverage, unmodified empty/forced-caller modes, context identity and
ExecutionContext flow, exceptions in caller and worker batches, and that
every entered range has completed before the exception reaches the caller.
It also checks deterministic timer targets and transitions. Tests passed
against an independently built merged TerrariaRuntime.dll.

## Pacing investigation

First candidate (managed Sleep only), same Vega RC8 host, copied small
fixture world, 255 simulated players, 300 warm-up and 600 measured native
updates with movement/NPC combat/chat and recording transport. Native updates
and counters were verified. A/B are different process runs; this preliminary
pair was not ABBA and other developer builds were active.

| Metric | Native A | Sleep-only B (superseded) |
| --- | ---: | ---: |
| World updates | 600 | 600 |
| Wall ms | 3980.3 | 10018.9 |
| TPS (updates/wall) | 150.7 | 59.9 |
| CPU ms | 4250.0 | 5687.5 |
| Allocation MiB | 240.8 | 244.8 |
| GC pauses ms | 14.83 | 14.70 |
| Busy p99 ms | 10.8821 | 14.7572 |
| Busy overruns | 1 | 4 |
| Cadence p99 ms | 10.9036 | 33.6498 |

Native in this particular synthetic startup fixture ran well above 60 TPS,
consistent with old debt from warmup/catch-up. This is not a normal TPS
baseline, and the faster wall time is not a performance target. The simple
Sleep candidate fixes the rate but introduces timer quantization. It was
therefore replaced with a high-resolution Windows waiter. Standalone timer
qualification: 300 waits, mean interval 16.668 ms, p95 17.300 ms, p99
17.529 ms, max 17.620 ms, process CPU 15.6 ms for about 5 s wall.

### Final high-resolution candidate: ABBA with actual Ordered TCP

The final independent TerrariaRuntime patch build completed. Its merged DLL
and generated hook DLL were installed into the same disposable Vega RC8
deployment for every run. The full-world benchmark used 255 peers, actual
Ordered TCP loopback transport with normal server batching settings, 300
warm-up and 600 measured ticks. Pacing flag only (FastParallel disabled).
All four runs confirmed 600 distinct native world ticks, 255 receivers,
matching scheduled/completed callbacks (over 8.2 million per run), payload
hashes, 25,500 movement updates, 5,100 hits and 1,275 chat messages.
Native world save and plugin unload completed normally.

| Metric | A1 Native | B1 Paced | B2 Paced | A2 Native |
| --- | ---: | ---: | ---: | ---: |
| Wall ms | 7950.2 | 9995.7 | 9996.8 | 7729.6 |
| World updates/s | 75.470 | 60.026 | 60.019 | 77.624 |
| Aggregate process CPU ms | 27796.9 | 26750.0 | 32765.6 | 30015.6 |
| Equivalent CPU cores (CPU/wall) | 3.50 | 2.68 | 3.28 | 3.88 |
| CPU ms/update | 46.33 | 44.58 | 54.61 | 50.03 |
| Allocation MiB | 300.84 | 298.22 | 303.26 | 299.56 |
| Private memory MiB | 540.19 | 532.45 | 535.04 | 537.85 |
| GC Gen0/1/2 | 19/1/0 | 19/1/0 | 19/1/0 | 19/1/0 |
| Total GC pause ms | 52.22 | 53.90 | 48.09 | 50.63 |
| Busy p50 ms | 12.654 | 11.823 | 13.024 | 12.555 |
| Busy p95 ms | 17.249 | 14.427 | 16.288 | 15.718 |
| Busy p99 ms | 20.188 | 16.414 | 18.304 | 17.466 |
| Busy p99.9 / max ms | 36.407 | 18.711 | 19.678 | 20.816 |
| Busy >16.67 ms | 40 | 5 | 25 | 13 |
| Cadence p50 ms | 12.664 | 16.650 | 16.682 | 12.564 |
| Cadence p95 ms | 17.263 | 17.945 | 18.426 | 15.732 |
| Cadence p99 ms | 20.202 | 19.827 | 19.841 | 17.483 |
| Cadence p99.9 / max ms | 36.449 | 21.494 | 20.898 | 20.828 |
| Cadence >16.67 ms | 40 | 299 | 304 | 14 |

The paced runs stay at 60 updates/s and eliminate the artificial overspeed
of both native fixture runs. The high-resolution timer removes the earlier
Sleep-only 33.65 ms p99 cadence mode. The extra interval budget is used for
sleep, not additional ticks; aggregate CPU use per wall second is lower.
However CPU per completed update and busy percentiles vary between trials
and no reliable throughput or algorithmic CPU improvement has been
demonstrated. With exact 60 Hz scheduling, a cadence just above nominal due
to OS wake jitter naturally counts as a cadence overrun; use the separately
measured **busy** budget for CPU capacity. The fixture ran while other
development processes were active; keep this candidate opt-in until
repeatably qualified with stock clients, overload/save interruptions,
multiple sandboxes and Linux execution.

Final Windows validation:

- Rebuilt the actual merged TerrariaRuntime and HookGen DLLs with the
  pinned official 1.4.6.1 server, using the real commit suffix for an
  isolated source archive (no NuGet publication).
- `DedicatedSchedulingProbe verify` passed against the final DLL,
  including real deadline waits and priority/context/barrier invariants.
- Existing `HookEmitterSmoke` and `WorldSaveBufferSmoke` passed against
  the same final runtime; the independent source archive's original
  regression tests were used, without mixing other concurrent patches.
- Final Ordered TCP full-world ABBA passed all four payload/state checks.
- Linux/macOS runtime execution remains pending; those platforms use
  managed positive waits (the Windows P/Invoke path is not entered).

## Reproduction

Build and patch the official server using the repository instructions
(license and pinned hash unchanged). An isolated source archive build should
supply its actual revision via `-p:SourceRevisionId=<commit>`, because the
existing runtime's VersionShort expects a commit suffix. Use the same
candidate assembly for both A and B.

```powershell
$env:DOTNET_PROCESSOR_COUNT = '4'
$env:TERRARIARUNTIME_FASTPARALLEL_WAIT = '1'
$env:TERRARIARUNTIME_DEDICATED_TICK_PACING = '1'
dotnet run --project tests/DedicatedSchedulingProbe -c Release -- verify

# Each fresh child gets a selected CPU subset and process flags.
$env:TERRARIARUNTIME_TEST_TWO_CORES = '1'
foreach ($pressure in @(0,2)) {
    foreach ($mode in @('0','1','1','0')) {
        $env:TERRARIARUNTIME_FASTPARALLEL_WAIT = $mode
        dotnet run --project tests/DedicatedSchedulingProbe -c Release --no-build -- bench 2500 $pressure
    }
}
```

Pacing live test: deploy the patched runtime into a disposable Vega fixture,
run its existing `scripts/Measure-MixedGameplay.ps1 -FullWorld -Modes optimized
-TransportModes ordered -ServerTransportDefaults -Ticks 600`, select pacing
by the process flag, and keep the FastParallel flag off for isolation. Verify
all native world updates, output payload hashes and callback counts; compare
measured work and wall cadence separately. This exercise avoids adding a
second simulated game loop or direct mutation on worker threads.
