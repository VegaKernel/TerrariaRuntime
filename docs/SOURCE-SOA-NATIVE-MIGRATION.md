# Native SoA source migration inventory (experimental, never a default)

The separate real-data POC in SOURCE-SOA-TILE-POC.md demonstrates a genuine
canonical SoA representation and good isolated storage/traversal measurements.
This chapter records the next step: attempting to compile the actual pinned
Terraria 1.4.6.1 dedicated source engine against that representation. This is
not an enabled SourceSetup profile, not an IL rewrite, and not a claim of
complete engine migration.

## Actual source changes

The local branch starts from the qualified source-only 070 concrete provider.
Patches are in SourceSetup/experimental, deliberately outside automatic
profiles. The native Tile is a readonly indexed descriptor with nine ref
fields; a separate 14-byte TileData value is a detached snapshot. Main.tile
owns a single TileMap whose typed component arrays are authoritative.
There is no ITile implementation or per-cell heap object, and no second
canonical tile payload. The old index setter is intentionally absent:
assigning a descriptor is not the old reference replacement operation.

The native WLD decoder now expands repeated runs directly into component
spans, with the existing parsing/counting semantics. The exclusive dedicated
world reset initializes the component store. DebugRotate explicitly snapshots
the first cell and copies values around the cycle rather than rotating
descriptors that would alias the first cell. Seven native array aliases use
the canonical TileMap. The initial experiment keeps the native maximum
grid allocation and fixed owner lifetime; active-sized allocation and
safe owner replacement are later qualification gates.

A one-bit-per-coordinate presence map preserves genuine missing-cell
semantics during migration. An absent slot returns an invalid descriptor,
not a mutable zero-valued singleton. Guarded initialization is explicit
and publishes presence after clearing the payload. This does not preserve
old object identity across a reset or coordinate replacement; lifetime,
parallel worldgen and retained-reference audits remain mandatory.
Presence is metadata, not a duplicate tile buffer or a proxy.

## Semantic inventory and compiler gates

The read-only Roslyn analyzer in tests/SourceSoaMigrationAudit runs against
the intact 070 source compilation. Baseline compile passed with 0 errors.
Unlike the earlier lexical estimate, these are deduplicated semantic
source sites (same source location/code/category):

| Category | Sites |
|---|---:|
| Tile null comparisons | 1084 |
| Tile construction | 371 |
| Canonical index-slot assignment | 376 |
| CopyFrom calls on native Tile | 4 |
| Clone calls on native Tile | 0 |
| Direct reference identity comparisons/ReferenceEquals | 0 |
| Retained Tile field/array/property declaration | 10 |
| Returned Tile expressions | 6 |

The 376 assignments consist of 339 new-object, one null, three other-slot
assignments and 33 local references/expressions (29 initially loaded
from a canonical slot and four other local expressions). A local
initializer origin is not proof of its later control flow.

Initial native descriptor compile failed with 1840 errors:
1082 CS0019, 370 CS0619, 370 CS0200, 12 CS0037, five CS0023 and
one CS0185. The compiler located real old null, detached construction,
index replacement, null-conditional and object-lock semantics. No
placeholder conversions made these diagnostics disappear.

The next pass (101 plus the diagnostic-driven Mechanical tool) made
only exact syntax-matched adaptations: 1082 typed null comparisons,
12 explicit invalid descriptors, 331 guarded same-slot initialization,
23 adjacent same-slot local initialization patterns, and five verified
null-conditional expressions across 57 files. There is no blanket
alias assignment-to-copy rule. That reduced the compile to 33 errors.

The reviewed 102 patch handles two range/null guards, the chained
CountTiles initialization, seven same-slot door-neighbor local
initializations, the exclusive generation mound payload reset, and
the LiquidRenderer read-only missing-cell fallback. The former native
lock on a tile reference becomes a bounded world-owned coordinate lock
stripe with the original lock scope (same-coordinate exclusion;
unrelated coordinates may share a stripe). This is not an assertion
of engine-wide concurrency safety. The explicit TryGetTileSafely /
GetTileDataSafely split retains canonical initialization and detached
read-only zero fallback. Nineteen direct read-only consumers use it.
After this pass the actual compile had nine errors.

Patch 103 handles the remaining original conditional replacement
payloads in NPC AI without silently changing their target coordinates
(the native null guard and assignment targets differ at three sites).
Chest lock/unlock now uses a detached initial read and canonical
mutation where a coordinate exists; the legacy detached empty
replacement when type=0 is an explicit slot payload reset. Bounds
checks stay in the storage owner. These sites no longer claim old
object-reference alias identity; tests must establish that the
coordinate-based authority model is valid. Compilation then had
one error, the legacy mutable detached Framing fallback.

## Why the last compile error does not mean only one behavior remains

The analyzer found 239 semantic invocations of Framing.GetTileSafely
(including its overload forwarders). The old helper returns an actual
canonical reference inside the world but creates a fresh mutable,
detached empty object outside it. A coordinate-only descriptor cannot
represent that second result. Returning an invalid descriptor, clamping
to an edge, or using a shared mutable empty tile would silently change
the native semantics. This is the important migration boundary.

Initial consumer inventory:

| Consumer category | Calls |
|---|---:|
| Direct read | 19 |
| Read-only local (lexical, not proof of snapshot safety) | 101 |
| Local escaped/reassigned | 47 |
| Passed to another method | 29 |
| Assigned existing local/field | 26 |
| Local mutating / mutating and escaped | 5 / 6 |
| Direct mutating member access | 2 |
| Returned/expression body | 3 |
| Discarded initialization side effect | 1 |

The FramingReads tool further migrates only locals whose semantic
symbol is read-only and has no intervening unknown call, assignment,
increment or nested/asynchronous scope before its final use. A
read-only reference can otherwise observe later canonical mutation,
so copying it to TileData would not be equivalent. This pass migrated
42 additional immediate detached locals across nine files; the
compiler still reported only the intentional Framing detached fallback
error. With the direct reads and chest changes, 174 legacy callsites
remain, including the 57 read-only locals that may observe later state,
47 escaping/reassigned, 29 passed to methods, 26 assigned existing
locals/fields, nine mutating locals, two direct writes, three return
wrappers and one initialization-only call.

Patch 104 is strictly **diagnostic-only**: the unresolved detached
mutable path throws an explicit SOA_DIAGNOSTIC_UNPORTED_DETACHED_TILE
exception to reveal any actual dedicated native call chain. This is
not a semantic implementation of that path, not a promoted runtime,
and not an adequate substitute for migrating its callers.

## Native dedicated qualification: actual source engine

All measurements below use the pinned 070 source candidate on .NET 11,
not the original IL-patched engine or a later combined source profile.
Under 104 the actual build completed with **zero compiler errors** (744
pre-existing source warnings). The guard never fired in the tested runs.
The same seed 4123917 and reference Flat WLD fixtures are used throughout.
The startup probe hashes the active grid in native column order, including
presence and all nine payload fields. WLD section parity hashes the native
on-disk tile section (not a re-encoded test approximation).

| World | Native generation SoA / Flat (s) | Native save SoA / Flat (ms) | Native decode SoA / Flat (ms) | Ready private SoA / Flat (MiB) |
|---|---:|---:|---:|---:|
| Small (4200x1200) | 15.94 / 15.98 | 176.99 / 135.39 | 107.65 / 66.12 | 526.42 / 571.10 |
| Medium (6400x1800) | 27.67 / 29.10 | 300.60 / 247.28 | 208.15 / 139.51 | 556.54 / 791.17 |
| Large (8400x2400) | 58.79 / 58.41 | 449.76 / 391.07 | 284.34 / 229.12 | 595.75 / 1101.30 |

These are one native generation trial per size, not a statistically robust
performance claim. All three full generations independently produced exactly
the same ready grid hash and binary WLD tile-section hash and length as Flat.
There were no missing active cells. The measured decode and save regressions
are real on this fixture despite the substantially smaller large-world memory.

| Generated world | Ready-grid SHA256 (prefix) | WLD tile-section SHA256 (prefix) | Section bytes |
|---|---|---|---:|
| Small | AA32B40A4A297CD3 | 880a6c0dc6d00322 | 2,966,748 |
| Medium | 16265F9A49CD70C7 | 2b8c2c0de2388e41 | 6,854,134 |
| Large | FD7E0B9609B792E6 | 1a8c6b51147a1956 | 12,037,826 |

Explicit persistence qualification performed a normal native load then save
of the three SoA-generated WLDs; both SoA and unchanged Flat subsequently
reloaded exactly the same saved bytes without saving again. All nine runs
completed, all-field ready hashes matched between readers, and the original
fixtures remained unchanged. Normal world initialization makes the post-load
ready hash different from the initial generation hash; the comparison uses
identical input and equivalent lifecycle stages, not a false round-trip gate.

| World | Same-WLD post-save reload hash (prefix) | Saved tile-section hash (prefix) | Section bytes |
|---|---|---|---:|
| Small | 20A72DF38F71B8DA | bf80302f1085740a | 2,966,358 |
| Medium | 744D9E6CC02D5C31 | c0989b8f813fd573 | 6,853,174 |
| Large | 0B0F96B4B0E515A8 | 9826b66cde4348ae | 12,036,833 |

This demonstrates normal native WLD encoding and decoding compatibility for
these fixtures. It does not establish all world formats, separately exercised
cache layouts, or Vega-specific editing/virtual provider compatibility.

### Native simulation (255 populated synthetic slots, A/B/B/A)

The unchanged original NativeRegression fixture could not compile against the
actual SoA engine: three errors from `new Tile()` and two grid assignments.
The separate `tests/SourceSoaNativeSimulationProbe/prepare.py` derives a
common value-based fixture for both Flat and SoA: it captures all nine fields,
mutates the actual canonical region, runs the same native collision queries,
and restores exactly those fields. The original NativeTrial remains untouched.
Its native game loop and deterministic injected workload are identical for both
candidates, including the existing Main.rand seed; each process has 300 warmup
and 600 measured ticks on the same medium WLD. Passive sockets represent
native output receivers, not 255 network-connected clients.

| Trial | TPS | CPU ms | Busy p50/p95/p99/p99.9 (ms) | >16.67ms | Alloc MiB | GC pause ms | Private MiB |
|---|---:|---:|---|---:|---:|---:|---:|
| Flat A1 | 60.009 | 3734.4 | 5.111 / 6.219 / 7.240 / 8.868 | 0 | 178.33 | 6.122 | 801.47 |
| SoA B1 | 59.998 | 3437.5 | 5.286 / 6.263 / 7.869 / 13.138 | 0 | 177.66 | 7.151 | 565.76 |
| SoA B2 | 60.015 | 4468.8 | 5.444 / 7.146 / 8.916 / 13.496 | 0 | 176.88 | 7.179 | 564.85 |
| Flat A2 | 60.008 | 4109.4 | 5.480 / 6.583 / 8.851 / 11.268 | 0 | 178.23 | 7.259 | 797.53 |

Every process completed 600 actual native simulation updates, 25,500 movement
updates, 5,100 strikes with 71,400 damage and 1,275 chats. All had the same
ready-grid hash `637401DB48209702B9DA98DCAE1664117EBFC35AAF2009FB2BB80DA0D06F981A`
and collision digest
`B2089524B5A085C6F1682B741E4143A86CC8F6C19A37D4AAAEE24C3831F17FFB`.
However the initial strict aggregate count assertion failed: the original native
trial replenishes projectiles conditionally, and native emergent counts were
399/417/392/396 respectively; item spawns were zero for all. Native output sends
were 8,491,778 / 8,505,029 / 8,477,711 / 8,635,049. This is **not exact
whole-state trace equivalence**, even with the same Main.rand seed. The revised
measurement reports deterministic workload parity and separate native count
variation, with `--strict-native-counts` retaining the strict optional gate.
There is no evidence of a failed native tick or missing explicit action.

Per-pair medians show private memory 799.50 -> 565.30 MiB (-29.3%),
CPU 3921.9 -> 3953.1 ms (+0.8%), busy p99 8.046 -> 8.392 ms (+4.3%) and
busy p99.9 10.068 -> 13.317 ms. Native mean tick 4.873 -> 5.042 ms.
The candidate therefore demonstrates actual native operation and memory
reduction, **not** a TPS, CPU or tail-latency improvement. The conditional
entity-count variation and small sample size further limit attribution.

## Independent detached fallback (105)

The diagnostic throw in 104 now has a semantically useful experimental
replacement. A genuine out-of-world legacy `GetTileSafely` request creates a
fresh one-cell TileMap with normal component arrays and one lock. Ordinary
canonical descriptors and these exceptional descriptors use identical direct
ref accessors; there is no branch in every accessor and no allocation per
canonical tile. The owner is not Main.tile. An alias copies its owner/index
and observes the same independent mutable payload. A subsequent fallback
gets another owner, including for the same invalid coordinate. The proven
read-only consumers continue to receive detached 14-byte values with no
exceptional owner allocation.

The focused native regression verifies exact zero initial fields, all-nine
mutable field propagation through an alias, isolation of independent fallback
results and the canonical edge tile, CopyFrom, reset, and detached snapshot
value semantics. It passes inside both native small-world generation and
reload. The exceptional path allocates 488 bytes per call in a 1024-iteration
measurement, notably more than the old single heap Tile. It must remain rare;
profiling and migration of additional proven read-only consumers could reduce
this exceptional cost. This is neither a shared mutable sentinel nor a heap
proxy per world cell, but it does not revive general reference-replacement
semantics across canonical owner or slot resets.

The 105 rerun also passed a short 255-slot A/B/B/A (120 measured native
updates per process after the same 300 warmup). Every trial retained the same
collision/ready-grid digest and deterministic workload (5100 movement updates,
1020 hits and 255 chats); native replenishment counts remained variable
(98/83/83/84). TPS 59.969?60.053 with zero measured busy overruns, private
MiB 800.02 / 563.06 / 562.99 / 803.34, busy p99 8.227 / 9.732 / 8.303 /
8.930 ms. This is a post-fix smoke, not a new long-window benchmark.

## Reproduction (local licensed source only)

1. Prepare a local 1.4.6.1 .NET 11 source candidate through 070, as in
   SOURCE-SETUP.md and SOURCE-CONCRETE-PROVIDER-QUALIFICATION.md. Copy to a disposable
   directory; do not run these edits on the production source candidate.
2. Build the Roslyn analyzer and its `Mechanical` and `FramingReads` tools
   with `dotnet build -c Release`. For analysis, add a local Directory.Build.targets
   that includes `SourceSoaMigrationAudit.dll` as an `<Analyzer>` only when
   `$(SoaInventory)` is true. Build the unchanged source with that property
   and retain the inventory log. After the initial failed compile in step 3,
   use `report.py <inventory-log> <compiler-log> --output <inventory.json>`.
3. Apply experimental patch 100 to the 070 candidate (`git apply -p1`, not an
   automatic SourceSetup profile). Compile and capture the expected failed
   compiler log. Apply 101, then run `Mechanical.dll <local candidate root>
   <100 compiler log>`. This pass relies on exact semantic compiler locations
   and matched syntax; do not reuse the old log on a different revision.
4. Apply 102 and 103 and compile with `-p:SoaInventory=true`; capture the
   analyzer diagnostics. Run `FramingReads.dll <local candidate root>
   <103 semantic log>`. Apply 104 for the initial guard experiment, and 105
   to make the genuine exceptional fallback independently mutable.
5. Build source server normally. Build the startup probe with
   `dotnet build tests/SourceSoaNativeProbe -c Release -p:CandidateAssembly=<native-server-dll>`.
   Use `python tests/SourceSoaNativeDiagnostic.py --assembly <native-server-dll>
   --probe <startup-probe-dll> --metrics <optional-provider-metrics-dll>
   --size 1 --output <new-local-results-dir> --verify-detached` (size 2 or 3
   for medium/large). For the same-WLD load, replace `--size` with `--world`.
   Use `--save` to write the copied input on normal shutdown (never modify the
   original); `--concrete` with the old provider assembly/probe for cross-load.
6. Run `python tests/SourceSoaNativeSimulationProbe/prepare.py <new-value-source.cs>`
   then compile that project twice with `-p:SourceCandidateDirectory=<directory-of-native-binaries>`
   and `-p:ValueRegressionSource=<generated-file>`, in different artifact paths.
   Invoke `measure.py --flat <flat-probe-dll> --soa <soa-probe-dll>
   --flat-hook <flat-provider-startup-probe> --soa-hook <soa-startup-probe>
   --world <medium-wld> --expected-ready-hash 637401DB48209702B9DA98DCAE1664117EBFC35AAF2009FB2BB80DA0D06F981A
   --ticks 600 --output <new-local-results-dir>`.

For the subsequent Vega integration experiment, make a separate copy of the
105 source candidate. Apply source patch groups 080?087, 096 and 097 in that
order (their current patch paths use `git apply -p2`). All ten applied without
context conflicts and the actual combined source assembly built with zero
errors and 744 warnings. Skip 088 (the concrete Flat object RLE path is not
applicable because 100 already implements direct component filling). This
build establishes a viable source-hook ABI starting point; Vega qualification
is in progress and is separate from the timings above.

The six experimental patch files 100?105 use uniform `a/<native-path>` and
`b/<native-path>` headers. The exact expected predecessor context passed
`git apply -p1 --check` for 100?104 and the equivalent reverse check for 105.

All compiler/diagnostic logs, WLD files and server binaries are disposable
local artifacts, not distributed decompiled game source. Raw metrics and
run-by-run parity are generated from the actual candidate and copied worlds.

## Reproducible integrated profile (106–108)

The validated 100–105 experiment has been consolidated into one context-checked
delta (106) against the ordinary `assemble-vega` source profile. Diagnostics and
mechanical tools are retained as migration evidence, not required to build.
The 106 delta contains only changes to source files; no generated world or game
binary is included. 107 and 108 then qualify world ownership and absence
publication separately. Build the tools and use:

```powershell
dotnet build src/TerrariaRuntime.SourceSetup -c Release
$tool = "src/TerrariaRuntime.SourceSetup/bin/Release/net11.0/TerrariaRuntime.SourceSetup.dll"
dotnet $tool assemble-vega-soa $officialLinuxServer $newWorkspace src/TerrariaRuntime.SourceSetup/patches
dotnet $tool verify $newWorkspace --vega-soa
```

The verifier checks the actual value-type/readonly descriptor, all nine direct
ref accessors, no implemented tile interface, read-only indexed map, detached
packed value, privately published `Main.tile` owner and the complete hook and
resource set. Exactly 13 original surface changes are approved (statusText,
the two world-grid signatures, nine tile fields and Clone); no other missing
signature is accepted. Concrete and SoA verification deliberately reject each
other. A clean official-input build verified all 94 resources, 25 generated
hooks, 11 continuation hooks and receive readiness on Windows.

107 publishes a new canonical owner when `WorldGen.clearWorld` replaces an
already published world; a never-published initial owner can be initialized
once. This eliminates aliasing across world resets without a generation check
on every tile access. The dedicated native reset refuses connected worlds
before doing any reset work. Owners and independent managed refs remain valid
for their original data, but cannot affect the new canonical world. Reset is
an exclusive operation, not concurrent with normal gameplay. World generation
can allocate more than one max-sized owner before old references/heap memory
are collected; the initial private-memory sample after generation increased
from about 526 MiB to about 804 MiB in the measured small-world fixture. It
is a real startup-memory tradeoff, not evidence of a steady-state increase.

108 serializes initialization only for missing coordinates, using the existing
owner's lock stripe. Repeated initialization (including concurrent contenders)
does not clear already published data. The ordinary present-cell indexer and
component ref accessors are unchanged. General parallel writes to the same
tile still require the existing game-thread/explicit native ownership rules.
Native WLD/cache fill is constrained to the initialized active rectangle.

The new `SourceSetupSoaSmoke.ps1` runs both profiles from the same official
input, generates the same small world, reloads an identical WLD, and compares
all nine fields, native tile-section hashes and normal native gameplay. Exactly
matched results were observed for switch/torch/wire activation and reversal,
actuator, chest placement/cleanup, logic sensor registration/cleanup, lighting
mask and native per-cell water physics (255 units moved and retained). Native
section encoding SHA-256 matched across profiles. A separate actual native
world reset retained a descriptor and managed ref to the old world, wrote them
after replacement, and proved that the new world remained unchanged; parallel
initialization and repeated ensure checks passed across 256 cells. The two
profiles also reject each other in verification. The final full Vega build
and ordinary TCP/SDK/cache smoke passed again after 108. The test script is
part of the Windows/Ubuntu source CI matrix; Linux runtime execution is not
yet available locally. Evidence: `D:/VegaBuilds/soa-qualification-241b7ff217914ce08f28ccad7a558769`.

## Decision and remaining gates

This is a native, compilable, running, clearly experimental SoA source branch;
it is no longer merely an isolated codec POC, and genuine legacy exceptional
Framing fallback no longer throws. Nevertheless this is not production-ready.
The fixed max-sized owner and presence metadata remain unlike an active-sized
storage model. Review old reference semantics at individual slot replacements,
full world-generation concurrency and retained native fields, any remaining
Framing paths and dedicated/client ABI divergence. Dedicated tests now cover
the above representative native gameplay operations as well as native WLD
persistence, collision digest, synthetic gameplay and owner lifetime, but
not all tile types, liquid queue scheduling or all tile-entity interactions.
The corresponding Vega integration tests cover FakeProvider, world cache,
schematic/image editing and undo. See the Vega integrated profile results.
An interchangeable storage-provider design, native Linux runtime execution,
production packaging, and long-tail performance qualification remain gates
before changing the default. No direct TShock comparison is implied.
