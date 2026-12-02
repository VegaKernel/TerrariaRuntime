# Source-first dedicated scheduling qualification (net11.0)

Independent port of the previously measured optional server-loop and
FastParallel candidates into the experimental server-only C# setup. See
[Source setup](SOURCE-SETUP.md) and [IL-path scheduling audit](TMODLOADER-SCHEDULING-AUDIT.md).
The production IL patcher, its runtime defaults and its published package
are not changed by these source groups.

**Later qualification (097):** the Windows source profile now enables
bounded-debt pacing by default; set
`TERRARIARUNTIME_DEDICATED_TICK_PACING=0` to retain vanilla pacing.
Linux/macOS retain explicit opt-in until runtime qualification.
FastParallel remains opt-in. The original 020 experiment described below
used explicit flags.

## Patch groups

- `020-dedicated-tick-pacing-net11.patch`: small source changes around
  the existing dedicated loop plus an authored pacing helper. It preserves
  the ready/tick-completed/stopping callbacks installed by patch 001, the
  original stopwatch measurement boundary and the native idle/network-only
  path. The connected loop waits against a monotonic 60 Hz target; missing
  an entire deadline advances the future target instead of repaying old
  tick debt. The Windows waiter uses a local high-resolution waitable timer
  without changing the system timer resolution; unsupported Windows targets
  and other OSes use positive managed waits. Enabled by
  `TERRARIARUNTIME_DEDICATED_TICK_PACING=1`, off otherwise.
- `021-fast-parallel-wait-net11.patch`: local authored replacement
  scheduler and 12 redirected existing Terraria source call sites
  (eight source files, including generator hashing, tile snapshots and
  client/debug lighting). This candidate still uses the pinned external
  ReLogic DLL; **it does not recompile ReLogic or redirect calls made from
  other assemblies**. The optional source helper preserves native range
  partitioning and caller execution, flows execution context, does not raise
  thread priority or spin indefinitely, records exceptions and joins all
  ranges before propagation. Timeout diagnostics do not release still-running
  world work. Enabled by `TERRARIARUNTIME_FASTPARALLEL_WAIT=1`; opt-out
  delegates to the original ReLogic API.

These are independent net11-only groups (the pacing group assumes patch 001
has installed its lifecycle hooks). The two authored helper algorithms follow
the qualified IL-path implementations. They are duplicated in the source
patches intentionally while both build pipelines are evaluated; no proprietary
decompiled source is distributed beyond small context-checked patch hunks.
The existing vendor DLLs, original world format, and client protocol remain
unchanged.

## Reproduce

After preparing the pinned server-only source locally and applying 001,
retarget to CoreCLR and apply the optional groups:

```powershell
dotnet $tool prepare $officialLinuxServer $workspace
dotnet $tool apply $workspace src/TerrariaRuntime.SourceSetup/patches/001-dedicated-lifecycle.patch
dotnet $tool retarget-net11 $workspace
dotnet $tool apply $workspace src/TerrariaRuntime.SourceSetup/patches/020-dedicated-tick-pacing-net11.patch
dotnet $tool apply $workspace src/TerrariaRuntime.SourceSetup/patches/021-fast-parallel-wait-net11.patch
dotnet $tool build $workspace
dotnet $tool verify $workspace --lifecycle-hooks

$bin = "$workspace/build-net11/bin/TerrariaServer/release"
dotnet build tests/SourceSetupSchedulingProbe -c Release "-p:SourceCandidateDirectory=$bin"
$probe = "tests/SourceSetupSchedulingProbe/bin/Release/net11.0/SourceSetupSchedulingProbe.dll"
$env:TERRARIARUNTIME_DEDICATED_TICK_PACING = '0'
$env:TERRARIARUNTIME_FASTPARALLEL_WAIT = '0'
$env:DOTNET_PROCESSOR_COUNT = '4'
dotnet $probe verify-defaults
$env:TERRARIARUNTIME_DEDICATED_TICK_PACING = '1'
$env:TERRARIARUNTIME_FASTPARALLEL_WAIT = '1'
dotnet $probe verify
Remove-Item Env:DOTNET_PROCESSOR_COUNT

python tests/SourceSetupLiveSmoke.py $workspace $FixtureWorld --bot $Tbot
python tests/SourceSetupSchedulingSmoke.py --probe $probe --world $FixtureWorld --bot $Tbot --output $NewProbeOutput --ticks 600 --stall-ms 200
```

The test references the developer's local source-built assembly only.
It subscribes directly to its source lifecycle events and invokes its existing
entry point; it does not simulate a second game loop or rewrite IL. Both
real tbot connections and world copy are local/disposable. Keep the probe
output, generated source, test worlds and binaries outside version control.

## Verified locally (Windows 10 x64, .NET 11.0.100)

- Both source groups applied cleanly to a detached copy of the confirmed
  net11 source candidate containing lifecycle patch 001. Build: 0 errors,
  742 existing decompiled/framework warnings. Source verifier: all 38,832
  original public/protected signatures retained (39,086 candidate), all
  94 expected embedded resources unchanged, lifecycle call-site checks pass.
  Additionally, each group was applied and built **alone** in a fresh
  independent copy of the 001/net11 baseline, was verified against the same
  API/resource/lifecycle counts, and rejected reapplication. Neither
  source group depends on the other.
- SourceSetupSchedulingProbe compiles without warnings. Its algorithm check
  executes actual source-built helper methods: exact range coverage, empty
  and forced-caller paths, unchanged priority and execution context, caller
  and worker failures joined before propagation, deadline and idle transitions,
  and actual monotonic waits. PASS.
- With both environment flags unset, the default-path probe confirms the
  original external ReLogic assembly is still present, both helpers are
  disabled, forwarding has the same native range coverage and disabled
  pacing leaves the caller's target/credit unchanged. PASS.
- Ordinary SourceSetupLiveSmoke with **both flags enabled**: two local
  independent tbot joins and reciprocal public chat, clean save, changed
  disposable world hash, reload and no-save shutdown; original fixture
  remains unchanged. Repeated with both flags explicitly disabled. PASS in
  both configurations.
- Real hook ABBA below: one ready and one stopping callback on the same
  main thread; 600 actual +1 active native world updates per trial; idle
  network-only callbacks before and after peers leave; reciprocal public
  chat; clean shutdown; original world unchanged. The source
  `WorldGenerator.HashWorld` call site is executed twice synchronously
  after each measured trial (with FastParallel enabled in both A/B).
  Each pair produced the same hash of the loaded world; hash work is outside
  the timing interval. PASS in every trial.

## Real native loop ABBA, bounded test-only 200 ms pause

Same source-built DLL and probe, two real ordinary TCP clients, copied small
world, 180 active warm-up ticks and 600 measured ticks. A = pacing flag 0;
B = pacing flag 1. FastParallel flag 1 throughout to isolate timing mode;
actual hash-partition work follows measurement. The probe adds one 200 ms
pause after the 200th measured callback, **not** via client packets or any
production patch. Cadence includes this deliberately scheduled pause; busy
measurement is the existing native stopwatch value before the hook's pause.
Process CPU excludes the separate tbot processes.

| Metric | A1 Native | B1 Paced | B2 Paced | A2 Native |
|---|---:|---:|---:|---:|
| Active native ticks | 600 | 600 | 600 | 600 |
| TPS, including pause | 59.978 | 58.436 | 58.841 | 59.969 |
| Wall ms | 10003.69 | 10267.73 | 10196.89 | 10005.15 |
| CPU ms/tick | 4.193 | 3.932 | 3.073 | 4.818 |
| Allocated bytes | 5,570,952 | 5,885,784 | 5,801,024 | 5,500,768 |
| GC pause ms | 0.862 | 0.908 | 2.039 | 0.924 |
| Busy p99 ms | 2.390 | 2.991 | 2.226 | 2.295 |
| Busy p99.9/max ms | 20.076 | 94.593 | 4.641 | 15.282 |
| Busy >16.67 ms | 1 | 2 | 0 | 0 |
| Cadence p50 ms | 15.391 | 16.658 | 16.670 | 15.410 |
| Cadence p95 ms | 28.847 | 17.646 | 17.445 | 28.739 |
| Cadence p99 ms | 29.728 | 19.104 | 18.341 | 29.738 |
| Cadence p99.9/max ms | 212.283 | 206.454 | 213.320 | 213.841 |
| Cadence >16.67 ms | 92 | 297 | 304 | 92 |
| Longest run of <8 ms cadence during recovery | 12 | 1 | 0 | 12 |

The recovery metric considers the next 20 intervals after the pause
interval. A repays its credit with 12 consecutive short updates in both
trials; B does not enter a sustained catch-up burst. The reduced TPS in B
is the intentional effect of dropping missed deadlines rather than making
the world run faster immediately afterward. Ordinary connected cadence is
more regular, but one B1 busy outlier (94.6 ms) demonstrates that a better
scheduler cannot prevent all work/OS stalls. These short two-player trials
do not establish reliable production CPU improvement, and allocation totals
are slightly higher in B. The cadence >16.67 count includes ordinary OS
wake jitter around the exact period and does not indicate native busy
capacity.

Source runtime artifacts and raw results are local only:
`D:/VegaBuilds/source-scheduling-20261202`. No source-generated assembly
was installed in Vega or published.

## Repeat without the artificial pause

The real-loop ABBA was repeated with `--stall-ms 0`, otherwise unchanged.
All four runs passed the same lifecycle, simulation-update, chat, hash and
idle-after-disconnect checks:

| Metric | A1 Native | B1 Paced | B2 Paced | A2 Native |
|---|---:|---:|---:|---:|
| Active native ticks | 600 | 600 | 600 | 600 |
| TPS | 59.936 | 58.837 | 60.005 | 60.024 |
| Wall ms | 10010.74 | 10197.71 | 9999.23 | 9996.05 |
| CPU ms/tick | 5.130 | 4.167 | 4.089 | 5.651 |
| Allocated bytes | 5,504,520 | 5,781,840 | 5,521,792 | 5,442,864 |
| GC pause ms | 0.862 | 0.871 | 0.895 | 0.922 |
| Busy p99 ms | 6.444 | 3.207 | 3.212 | 5.613 |
| Busy p99.9/max ms | 14.378 | 139.041 | 15.996 | 189.488 |
| Busy >16.67 ms | 0 | 2 | 0 | 4 |
| Cadence p50 ms | 15.374 | 16.661 | 16.658 | 15.365 |
| Cadence p95 ms | 28.990 | 17.490 | 17.503 | 29.015 |
| Cadence p99 ms | 30.277 | 18.895 | 18.157 | 32.675 |
| Cadence p99.9/max ms | 33.836 | 152.281 | 32.649 | 191.829 |
| Cadence >16.67 ms | 133 | 296 | 298 | 116 |

Without any injected pause, both schedulers still encounter occasional
long native/host scheduling intervals. Native A2 catches up even after
a 189 ms busy outlier, whereas paced B1 does not repay the 139 ms stall
with a prolonged simulation burst. This is why B1 averages only 58.84 TPS
over the short window. B2 remains at 60.005 TPS. The ordinary connected
cadence p99 improves in these low-load Windows trials, and CPU/tick is
lower, but allocation changes are not a consistent advantage. Testing
with two clients, eight brief windows and a development host is not
qualification for 255 players or a claim of universal CPU/TPS gains.

At this initial qualification stage both source flags remained experimental.
See the subsequent Windows pacing decision below. Remaining gates include
Linux/macOS runtime execution, larger real-client loads/worlds, more
complete source ABI migration and combined qualification with other
independent patch groups. The source-first candidate is not yet a
replacement for the production IL-patched TerrariaRuntime or Vega.

## Whole-Vega Windows pacing qualification

After the source-native continuation, receive compaction and ItemCheck
snapshot changes were integrated, the same source Vega assembly was
measured in fresh processes with pacing 0/1/1/0, 255 Ordered TCP
receivers, medium world, 600 actual world updates per trial.
FastParallel remained disabled. All native tick and output hash checks
passed.

| Metric | A1 off | B1 paced | B2 paced | A2 off |
|---|---:|---:|---:|---:|
| Measured TPS | 77.56 | 59.68 | 59.28 | 70.91 |
| CPU ms/native tick | 43.96 | 48.15 | 42.40 | 51.75 |
| Busy p99 ms | 17.66 | 21.86 | 16.79 | 20.83 |
| Busy p99.9 ms | 102.36 | 35.97 | 94.78 | 180.42 |
| Busy overruns | 16 | 25 | 7 | 49 |
| Cadence p99 ms | 17.68 | 22.95 | 20.61 | 20.85 |

The intended correction is the removal of sustained catch-up bursts,
not a claim that every game tick fits 16.67 ms. The qualified B profile
maintained approximately 59.3–59.7 TPS, with fewer mean busy overruns;
busy p99 and CPU still vary. Its cadence p99 is slightly higher than
the off trials, which repay elapsed debt with shorter intervals.
097 makes this correctness policy the Windows source default with
an explicit opt-out. The old IL build and unqualified OS defaults
are unchanged. Raw local results:
`D:/VegaBuilds/source-vega-integration-fc326402/final-pacing-abba`.
