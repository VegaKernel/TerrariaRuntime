# Source-only TileData / SoA proof of concept (2026-12-02)

## Canonical data-oriented model

`tests/SourceSoaTileProbe` is a new, opt-in qualification executable,
not an engine patch or a production provider. It builds against the
actual source-compiled native Terraria.Tile type and the concrete
070 collection contract. Its third storage representation is genuine
SoA: nine typed managed component arrays own the entire canonical
14-byte tile payload. There is no canonical Tile object in this mode,
no per-cell proxy object, no interface boxing, and no second shadow
grid.

Its readonly descriptor is an inline owner reference plus a linear
index (16 bytes while used as a value, not allocated/stored per cell).
It provides writable ref fields, supports ref-readonly locals for
reading, and aliases the same indexed storage when copied. This
follows the tML descriptor concept, but keeps explicit storage
ownership and managed refs rather than global static pinned pointers.
The grid cannot resize while descriptors or refs exist. A detached
snapshot materializes a 14-byte value only on request (for example
serialization, edit history or transfer); mutating its source
descriptor does not change the snapshot.

Codec runs expand directly into the component arrays; short runs use
the typed descriptor, long runs fill contiguous per-component spans.
Read-only component spans expose a specialized traversal path without
a coordinate lookup per cell. The detached encoder emits one
compressed run chunk at a time and hashes the encoded bytes. It does
not retain a duplicate active tile state.

## Real-data comparison

Inputs are the real pinned WLDs generated in the earlier 070
qualification, with independently validated adjacent schema-2
Vega world-image tile sections. The executable validates the actual
source fingerprint and all cache checksums through the existing
source-adapted Vega reader. The exact cached native fields are
decoded into one of three grids, in separate fresh processes:

- **Flat**: concrete native Tile objects in DefaultCollection<Tile>.
- **Paged**: the actual Vega PagedNativeTileCollection source adapted
  to concrete Tile, preserving reference and page publication semantics.
- **SoA**: the new canonical component ownership model.

All three allocate the active-world dimensions, so the comparison
isolates tile representation rather than the unused maximum-grid
margin of the actual dedicated server. This is intentionally a codec
and tile traversal experiment, not complete server-process RSS or
native game-loop TPS. The ordinary runtime has additional assets,
NPC/player state, liquid queues, network buffers and other memory.

Measured stages are native/concrete allocation and initial decode
(including page first-touch effects), sequential collision-like
field reads, deterministic scattered cardinal-neighbor reads,
lossless run encoding, and deterministic region edits. The
collision-like checksum uses native active/inactive, half-block,
slope, liquid and wall/type fields; it does not execute the real
Terraria Collision engine. Scattered sampling reads only the same
five relevant fields for each representation. The first region
edit changes six fields through the native object or SoA descriptor;
the second edit uses direct component spans in SoA with an exact
corresponding native edit. SoA additionally measures direct
ReadOnlySpan component scanning separately from descriptor scanning.

The measured scans have a warm-up pass, then three repetitions per
sample. Allocation and decode are cold single-process stages. Each
sample records elapsed and CPU time, managed allocations and GC
collection counts; live managed heap and RSS/private memory are
sampled after a complete collection and decode, before snapshots.
Allocations are recorded per stage (three-pass scan allocation totals,
not per iteration). Windows process CPU granularity limits precision
on short operations.

Six processes per size use balanced palindromic orders (ABC-CBA
with the order rotated between sizes); each uses only its own grid.
All nine raw fields in every active tile are independently SHA-256
hashed before and after each mutation. The initial compressed
section must match the existing Vega cache byte-for-byte; the edited
section must also match across all modes. Scattered/sequential
checksums and input WLD/cache hashes must match. A separate tiny
fixture verifies descriptor alias/ref mutation and detached snapshot
independence. No world files are mutated.

## Results

All 18 processes passed initial byte-for-byte schema-2 encoding,
full-field hashes before and after the descriptor/native edit and
the component/native edit, edited compressed snapshot parity,
collision-like scan/scatter checksums and immutable source hashes.

In the tables every triple is **Flat / Paged / SoA**, medians of two
fresh processes per representation. Times are milliseconds, memory
and allocation values are MiB.

| World | Live managed heap | Live RSS (working set) | Live private bytes |
|---|---:|---:|---:|
| 4200 × 1200 | 193.23 / 194.01 / 68.26 | 223.73 / 225.56 / 97.52 | 211.15 / 211.73 / 83.35 |
| 6400 × 1800 | 440.30 / 443.12 / 154.65 | 474.07 / 477.06 / 184.18 | 462.02 / 463.99 / 171.10 |
| 8400 × 2400 | 770.76 / 773.86 / 270.89 | 805.51 / 820.89 / 300.17 | 798.78 / 809.74 / 288.94 |

| World | Initialization | Tile-run decode | Initialization + decode | Run encoding |
|---|---:|---:|---:|---:|
| Small | 336.74 / 321.14 / 0.95 | 75.29 / 85.69 / 183.26 | 412.03 / 406.83 / 184.21 | 78.93 / 80.47 / 76.58 |
| Medium | 802.48 / 813.17 / 1.13 | 149.15 / 158.08 / 235.32 | 951.63 / 971.25 / 236.45 | 162.73 / 175.85 / 165.18 |
| Large | 1355.60 / 1492.94 / 1.82 | 227.68 / 257.21 / 378.44 | 1583.28 / 1750.15 / 380.26 | 278.22 / 286.62 / 282.73 |

The dense component arrays avoid allocating a native reference object
per cell, saving roughly 65% of the live managed tile heap in every
size. Allocation timing alone is not a fair decode comparison because
zeroed arrays may be populated lazily by the OS: the combined
initialization/decode stage includes actual first-touch costs and is
still substantially faster. SoA's run decode itself is slower than
the concrete variants (more independent component writes per run),
and encoding all nine fields is essentially unchanged. Low
allocation is not the same as zero CPU; short timings are limited
by the process CPU clock resolution.

| World | Descriptor/native collision-like scan | SoA component scan only | Scattered reads (1.25M) | Descriptor/native edit | Component/native second edit |
|---|---:|---:|---:|---:|---:|
| Small | 42.04 / 38.99 / 16.83 | 9.12 | 80.47 / 78.15 / 61.57 | 9.38 / 9.13 / 6.03 | 9.58 / 9.24 / 8.16 |
| Medium | 72.12 / 76.39 / 40.38 | 21.63 | 68.54 / 84.86 / 54.74 | 16.83 / 18.80 / 12.88 | 16.08 / 19.32 / 11.69 |
| Large | 117.82 / 139.93 / 67.79 | 39.34 | 70.38 / 82.87 / 58.49 | 27.93 / 30.86 / 22.39 | 27.66 / 31.43 / 17.88 |

The regular descriptor itself is materially faster in these kernels,
not only an ideal direct-array benchmark. Direct component scans are
faster again because they avoid descriptor lookup and only touch
the required fields. Both edits preserve exact equality with the
corresponding native edit; their patterns differ, so compare each
stage across representations rather than comparing the two columns
to each other.

| World | Init+decode CPU (ms) | Scan CPU (ms) | Scattered CPU (ms) | Init allocated MiB | GC 0/1/2 during init |
|---|---:|---:|---:|---:|---|
| Small | 390.62 / 421.88 / 195.31 | 44.27 / 39.06 / 18.23 | 88.54 / 78.12 / 62.50 | 192.26 / 193.04 / 67.29 | 12/11/3; 15/14/3; 1/1/1 |
| Medium | 1007.81 / 953.13 / 250.00 | 72.92 / 75.52 / 39.06 | 67.71 / 85.94 / 54.69 | 439.45 / 442.28 / 153.81 | 27/26/5; 31/30/4; 1/1/1 |
| Large | 1585.94 / 1734.37 / 390.62 | 117.19 / 140.62 / 67.71 | 70.31 / 80.73 / 57.29 | 769.04 / 772.14 / 269.17 | 43/42/5; 53/52/5; 1/1/1 |

There were zero GC collections during the measured decode,
collision-like scans and edits; each of the read/scan/edit stages
allocated zero managed bytes in all modes. Decode buffers allocated
approximately 0.88 / 0.75 / 1.63 MiB by size, independently of
representation. Detached encoding allocates approximately
14.59 / 32.62 / 57.99 MiB by size, also independent of representation.
Direct component scan CPU was 10.42 / 20.83 / 39.06 ms by size.
The complete per-trial timings, CPU, allocation and memory samples
are in the local evidence JSON.

## Decision and source migration gates

This proof of concept establishes a substantial storage and representative
traversal advantage for a genuine SoA design. It does not establish
native game-loop TPS improvement, full native generation parity or
compatibility with live Vega. It is not the prior per-tile object
proxy or a hybrid of object and component state; those experiments
remain rejected. No production or source candidate default changes.

The next source-level migration must be a separate compiler-guided
branch, with one authoritative representation at a time:

1. Introduce explicit world-owned component storage and an indexed
   readonly Tile descriptor. Keep detached TileData values for
   serialization/undo/schematic/snapshot/temporary work. Do not let
   a copied descriptor masquerade as a deep snapshot. Keep provider
   selection at storage creation, not per-field virtual dispatch.
   A future alternate storage needs a stable ref/component contract;
   the old reference-replacement ICollection<Tile> contract cannot
   transparently promise the same semantics.
2. Convert the engine's Main.tile field and tile-map aliases. Classify
   each null check, allocation, assignment, Clone and retained Tile
   reference: initialization becomes zeroed component storage,
   detached copies become explicit TileData, and authoritative
   mutation occurs through a descriptor or a narrow scoped ref.
   Do not blindly replace object null/assignment with default values.
   The pinned source audit already identifies hundreds of such
   direct expressions in over a hundred Tile-referencing files.
3. Fix storage lifetime and world-generation/teardown boundaries.
   Descriptors/refs must not write a stale world after provider
   replacement; either scope them to exclusive authoritative operations
   or enforce generation validity at ownership boundaries. The POC
   holds a single immutable-size owner throughout, and therefore
   does not qualify provider swapping or cross-thread mutation.
4. Rewrite the dense hot kernels to consume only relevant components
   where profiling justifies it: WLD RLE, native tile count/section
   encoding, collision, liquid, wiring/actuators and lighting.
   Preserve actual native behavior, tile field semantics and order;
   performance gains in a checksum kernel do not substitute for
   testing these systems.
5. Compile Vega's concrete world-edit, FakeProvider/scene overlay,
   schematic, world-image and undo paths against explicit
   descriptor-to-detached snapshot conversion. Maintain a single
   canonical world and separate intentional per-player projected
   overlays, not a second full native tile grid.
6. Gate promotion on successful full real small/medium/large native
   generation, load/save/reload and WLD section parity; all nine
   field parity through world edits/snapshots/virtual projection;
   physical collision, NPC, chest/sign and tile-entity placement,
   wiring, liquid and illumination regression; world-switch and
   thread-lifetime checks. Then run same-version real server
   ABBA at ordinary and 255-player workload, recording CPU,
   memory, allocation/GC, p50/p95/p99/p99.9 and over-budget ticks.
   Only that result can justify replacing concrete Flat/Paged
   storage in the production source runtime.

## Reproduction

Use the local .NET 11 candidate with 070 and the same local
source-adapted Vega cache files used by SourceProviderCacheProbe.
No original game/world files are bundled in this repository.

```powershell
python tests/SourceProviderCacheProbe/prepare.py <local-Vega-checkout> <new-adapted-sources>
dotnet build tests/SourceSoaTileProbe -c Release `
  -p:CandidateAssembly=<local-source-candidate.dll> `
  -p:AdaptedWorldSources=<new-adapted-sources>
$probe = (Resolve-Path tests/SourceSoaTileProbe/bin/Release/net11.0/SourceSoaTileProbe.dll).Path
python tests/SourceSoaTileProbe/measure.py $probe `
  --world <small.wld> <medium.wld> <large.wld> `
  --output <new-local-results-directory>
```

Each world must have the validated adjacent schema-2 .vworld file
produced in the earlier native provider qualification. The script
produces 18 JSON trial records, checks source/cache identity and
all-field/snapshot/scan parity, and never modifies the fixture files.

Local results: D:/VegaBuilds/source-provider-qualification/soa-abccba/results.json.
