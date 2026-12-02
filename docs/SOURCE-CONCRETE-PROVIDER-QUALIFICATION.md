# Concrete Tile provider qualification (source-first, .NET 11)

This report qualifies the optional 070 source pilot; it is not a change
to published TerrariaRuntime or Vega's default provider. Native tile
objects remain canonical, and the test provider is a sparse 64×64 grid
of concrete references rather than per-coordinate proxies.

## Semantic assessment: TileData and SoA

The source audit on pinned Terraria 1.4.6.1 confirms why replacing only
the grid is materially narrower than replacing every tile. The native
Tile class contains nine scalar fields (14 bytes before the managed
object envelope). Its constructor and ClearEverything initialize fields;
Clone returns a detached object, CopyFrom mutates the existing object,
and isTheSameAs accepts a null operand. Local references to a tile may
be retained and mutations through them affect the canonical object.

A lexical scan of the source candidate (not a claim of a Roslyn call-site
count) found Tile mentioned in 133 C# files, 369 lines assigning
Main.tile indexed cells, 597 lines with direct indexed null comparisons,
371 occurrences/lines constructing new Tile, and 11 array-type references.
Copies through locals and aliases add further cases; a mechanical migration
from class to struct would not preserve those semantics. The native
TileSnapshot and StateSnapshot routines already use detached value
snapshots, which are a suitable boundary for serialization and history,
not a second canonical tile grid.

The upstream tModLoader 1.4.5 design uses index-valued Tile descriptors,
per-component unmanaged arrays and a static storage lifecycle; it
specifically removes vanilla null and replaceable reference semantics.
This is a whole-engine design, not a provider implementation that can
be dropped into ICollection<Tile>. See the pinned [Tilemap](https://github.com/tModLoader/tModLoader/blob/46ee7bfc25d5bd8b6b3a282a6ca5bd5c8248501e/patches/tModLoader/Terraria/Tilemap.cs)
and [TileData](https://github.com/tModLoader/tModLoader/blob/46ee7bfc25d5bd8b6b3a282a6ca5bd5c8248501e/patches/tModLoader/Terraria/TileData.cs)
sources reviewed for the WLD RLE experiment.

A concrete, direct reference provider avoids the prior IL
ICollection<ITile> approach's per-tile interface dispatch. Source-first
compilation also exposes which engine operations retain references
rather than silently altering their meaning. That does not establish
that value storage is faster: a TileData local copied by value would
detach mutations; ref-based storage requires scoped lifetimes and a
conversion of every affected hot path; a descriptor can preserve
mutation but still adds indexing into component arrays. All
representations change memory locality, initialization and copy costs.
Independent gameplay measurements, not only bytes per tile, are needed
for a full SoA migration. The previous Data14/Packed proxy experiments
did not establish stable TPS improvements, so no hybrid provider or
coordinate proxy is reintroduced.

## Qualification approach

The combined native source candidate through 070 is copied to an
independent evidence directory. The same assembly is used in both
modes, changing only the startup factory: A is its built-in rectangular
reference grid, B uses the existing concrete Paged fixture (same
64×64 ownership and volatile reference publication as Vega).
RLE span mode is held off for comparison because it applies only to
the exact built-in rectangular provider. FastParallel waiting is off,
and connected tick pacing is held on for both modes.

Full native generation uses seed 4123917, the three ordinary world
sizes, and fixed launch options, switching order for the medium
pair. No preloaded world is supplied; each run generates, performs
its normal initial save, loads the saved WLD and reaches native
WorldReady. Generation itself is instrumented via the generated
GenerateWorld original delegate, with process CPU and total allocated
bytes recorded at the boundary. The native load/save hooks separately
measure the initial save and decode stages. The ready-state hash
contains every tile's nine fields and a null-presence flag. The
private-byte sample is taken after that same scan in both modes.
Generation is a single pair per size, not an ABBA latency distribution.

A separate cache probe compiles the current Vega codec source files
locally against concrete Tile (including its real Paged implementation)
rather than writing a second cache format or faking native tile state.
It substitutes only the native tile-section loader and continues
loading the other sections from the validated canonical WLD. The
source candidate's Liquid.wetCounter is private; therefore the test
explicitly disables the unused save-time liquid capture method, does
not invent a counter value, and qualifies tile-only runtime snapshots.
Liquid startup/restoration parity beyond the stock initialization path
is outside the test.


## Full native generation results

All six trials completed generation, native initial save, and load through
the resulting WLD. All three same-seed flat/paged ready tile hashes matched.
The whole WLD SHA-256 differs between independently generated worlds, as
expected for native per-world metadata, timestamps and identifiers; the
comparison is of every active tile field, not an assertion that world
identity is deterministic.

| World | Generation A/B (s) | Paged change | Initial native save A/B (ms) | Native tile decode A/B (ms) | Ready private A/B (MiB) |
|---|---:|---:|---:|---:|---:|
| 4200×1200 | 15.98 / 19.07 | +19.3% | 135.39 / 187.08 | 66.12 / 64.69 | 571.10 / 461.06 |
| 6400×1800 | 29.10 / 34.27 | +17.8% | 247.28 / 248.42 | 139.51 / 129.19 | 791.17 / 739.97 |
| 8400×2400 | 58.41 / 75.18 | +28.7% | 391.07 / 396.35 | 229.12 / 217.37 | 1101.30 / 1108.18 |

Generation CPU followed wall time: small 33.28/39.45 s, medium
59.03/69.30 s, large 117.14/150.89 s. Process allocations are
approximate counters across generation, not surviving heap sizes;
they increased in the paged trial. The large world already fills
almost the entire maximum-sized backing reference grid, so
sparsity cannot save meaningful reference-array memory there.
The small and medium saving is a genuine reduction in the unused
margin. Generation is slower with the tested Paged fixture, so this
evidence does not recommend changing the 070 default flat selection
or the published Vega provider. Generation and tile decode are
separate workloads from the active game loop.

Evidence: D:/VegaBuilds/source-provider-qualification/generate/results.json.

## Vega source-target integration boundary

The seven concrete provider adaptation files are
`NativeTileStorageScope.cs` (factory generic), `PagedNativeTileCollection.cs`
(provider cells and indexer), `PackedTile.cs` (value capture/apply),
`TerrariaWorldTileService.cs` (native world edit and area access),
`VegaWorldImageFormat.cs` (legacy file-derived tile conversion),
`WorldImageRuntimeSnapshot.cs` (detached capture), and
`WorldImageTileLoader.cs` (decode, Paged runs). All are under
Vega/src/Vega.Terraria/Worlds. The parallel Vega integration work introduced
NativeRuntimeAliases.cs with an explicit VEGA_SOURCE_RUNTIME compilation
selection, so these can use concrete Tile and ICollection<Tile> on the
source target without altering the standard published-runtime build.

An additional, independent ABI issue is Liquid.wetCounter: the pinned
070 source profile made it private while the generated IL runtime
exposes it publicly to WorldImageRuntimeSnapshot and
WorldImageLiquidStateLoader. Group 085 in the later combined integration
profile addresses the field visibility. The older 070-specific probe
intentionally tests only tile sections instead of substituting a fake
liquid value. Full integrated Vega runtime qualification belongs to the
combined source build, not this isolated provider result.


## Native WLD and schema-2 cache cross-provider parity

For each generated flat WLD, two independent copies were made. One
cache was built from the ordinary flat native load, the other from
the ordinary source-adapted Vega Paged load. Each image was then
loaded on the opposite provider through the actual native
LoadWorldTiles hook, including the existing optimized Paged long-run
decoder. All 12 server processes reached WorldReady and stopped
cleanly. The independent encoded tile sections and the ready-state
full native tile hash matched exactly for each size; all source and
disposable WLD copies remained byte-identical.

| World | Cache hit decoder, flat (ms) | Cache hit decoder, Paged (ms) | Parity |
|---|---:|---:|---|
| Small | 137.73 | 211.62 | PASS |
| Medium | 267.13 | 284.71 | PASS |
| Large | 334.21 | 423.92 | PASS |

These are single smoke samples, not an A/B conclusion about the
provider's intrinsic speed: the known built-in flat provider allows
up to four parallel cache decoders, while the Paged provider is
sequential. Native WLD decode from the preceding generation was
already substantially faster than these tile-only cache hits. The
concrete source path therefore cannot justify a cache performance
claim merely from its compatibility. The currently disabled liquid
runtime restoration, full startup time, and actual integrated Vega
server must be qualified independently. The stock WLD path remains
the correctness fallback.

Evidence: D:/VegaBuilds/source-provider-qualification/cache/results.json.

## Reproducing the qualification

Use a locally compiled net11.0 source candidate with 070 applied.
Build both startup hooks against that same assembly. The optional bot
must be an ordinary protocol-329 client; the gameplay comparison is
restricted to two local authenticated clients and ordinary public chat.

```powershell
dotnet build tests/SourceNativeProviderProbe -c Release -p:CandidateAssembly=$candidate
dotnet build tests/SourceProviderQualification -c Release -p:CandidateAssembly=$candidate
$provider = (Resolve-Path tests/SourceNativeProviderProbe/bin/Release/net11.0/SourceNativeProviderProbe.dll).Path
$metrics = (Resolve-Path tests/SourceProviderQualification/bin/Release/net11.0/SourceProviderQualification.dll).Path

python tests/SourceProviderQualification.py --assembly $candidate `
  --provider $provider --metrics $metrics --generate --output <new-local-results>
python tests/SourceProviderQualification.py --assembly $candidate `
  --provider $provider --metrics $metrics --world <generated-medium.wld> `
  --players 2 --bot <local-tbot.exe> --output <new-local-gameplay-results>

python tests/SourceProviderCacheProbe/prepare.py <local-Vega-checkout> <new-local-adapted-sources>
dotnet build tests/SourceProviderCacheProbe -c Release `
  -p:CandidateAssembly=$candidate -p:AdaptedWorldSources=<new-local-adapted-sources>
$cacheProbe = (Resolve-Path tests/SourceProviderCacheProbe/bin/Release/net11.0/SourceProviderCacheProbe.dll).Path
python tests/SourceProviderCacheProbe/smoke.py $candidate $cacheProbe `
  --world <generated-small.wld> <generated-medium.wld> <generated-large.wld> `
  --output <new-local-cache-results>
```

All generated worlds, assemblies, copied source and results remain
local; no original game sources/world assets are part of the repository.
The harnesses use loopback, ephemeral ports and disposable worlds. They
verify the original WLD files remain unchanged.


## Connected native gameplay ABBA

The same generated medium WLD was copied for four ordinary dedicated
server processes in flat/Paged/Paged/flat order. Two local protocol-329
tbot clients really joined, exchanged public chat in both directions,
and sent five additional low-frequency messages during the sampling
window. The native game loop had two fully connected clients for
120 warm-up ticks and then 600 measured ticks per trial. The measured
tick duration is the dedicated update body, including ordinary network
processing, not its pacing wait. No synthetic malformed traffic,
special server actions, or stress packet generator were used.

| Metric | Flat A median | Paged B median |
|---|---:|---:|
| TPS | 59.9115 | 59.9149 |
| Tick p50 (ms) | 0.9051 | 0.8372 |
| Tick p95 (ms) | 2.0758 | 2.0022 |
| Tick p99 (ms) | 3.6211 | 4.1091 |
| Tick p99.9 (ms) | 27.2723 | 29.3930 |
| Ticks over 16.67 ms / trial | 1 | 1 |
| Process CPU over 600 ticks (ms) | 2093.75 | 2210.94 |
| Allocated bytes over 600 ticks | 5,889,060 | 5,859,596 |
| Ready private bytes (MiB) | 757.03 | 695.84 |
| End-sample private bytes (MiB) | 761.42 | 700.44 |
| Native WLD tile decode (ms) | 134.55 | 137.42 |

All four trials had identical complete ready-state tile hashes and the
original generated WLD SHA remained unchanged. Both clients disconnected
normally. Native disconnect can save the disposable active world even
when the later exit command is exit-nosave; these four disposable worlds
did legitimately save. The first replay checker had incorrectly
required those mutable disposable outputs to remain unchanged; it was
corrected to require immutable source/ready parity and full tick
samples for actual gameplay, while keeping the stricter check for
read-only replays. The corrected checker passed on the four completed
results. No measured run is discarded or repeated.

At this low load, both paths reach essentially 60 TPS, with identical
median delayed-tick counts; the Paged fixture reduces memory by around
61 MiB, but CPU and p99 are slightly higher and the run-to-run tail
variation is considerable. The two trials per mode are insufficient
for a tail-latency superiority claim. This is not a 255-player stress
test, and does not override previously measured gameplay regressions
of compact proxy or Data14 providers.

**Decision:** keep 070 optional and preserve its rectangular fallback.
The concrete Paged provider and existing optimized cache codec now have
source compatibility and all-three-size generation/cache parity
evidence. Do not introduce a further storage representation or change
the production default without a workload-specific measured benefit.
In particular the faster source WLD decode and slower independent
cache-hit samples warrant full startup qualification before promoting
the cache as an optimization on this source target. No new native
storage patch was justified by these measurements.

Evidence: D:/VegaBuilds/source-provider-qualification/gameplay/results.json.
