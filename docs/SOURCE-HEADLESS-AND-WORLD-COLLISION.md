# Headless source runtime and explicit world collision (2026-12-04)

The separate [embedded world experiment](SOURCE-EMBEDDED-WORLD-HOST.md) now
also qualifies two private native assembly contexts in one process. It is
not part of the regular source package.

## Dependencies

The existing `2.0.0-rc.1` package contains FNA, ReLogic, and Windows Forms
DLLs. The next `assemble-vega-soa` candidate no longer ships these three
assemblies. The other source/flat profiles remain reference baselines.

- ReLogic is decompiled locally from the hash-checked, pinned reference,
  compiled into `TerrariaServer.dll`, and removed from both the project
  references and embedded assemblies. Its existing threading, platform,
  content, and reflection behavior is retained. The unavailable client-only
  SteelSeries serializer rejects use; existing dedicated compatibility types
  cover the RGB signatures. The Linux-origin platform selection is unchanged
  in this change, so it does not silently alter the default storage path.
- The gameplay mathematical types (`Vector2/3/4`, `Color`, `Rectangle`,
  `Point`, `Matrix`, `Quaternion`, `MathHelper`, geometry helpers and packed
  vectors) use the pinned FNA 26.03 implementations generated locally from the
  verified reference. Do not substitute approximate vector arithmetic for
  the native simulation. The selected source types include their converters.
  Desktop-only types use the existing XNA dedicated compatibility declarations.
  The remaining SDL3 and IME declarations reject client operations; no native
  SDL dependency is introduced. The FNA and Mono.Xna notices from the
  [pinned upstream license directory](https://github.com/FNA-XNA/FNA/tree/26.03/licenses)
  accompany the package. Generated source is not checked in or published.
- The source verifier checks the actual assembly references, type ownership,
  embedded-resource set and native hook surface. Packaging lists only the six
  remaining runtime assemblies. A clean consumer tests the installed package,
  including the absence of the three DLLs, rather than just the packaging list.

This changes the assembly identities of the XNA/ReLogic types, even though
the names and namespaces used by the native code are preserved. Rebuild Vega
and any plugins directly referencing those native types. It does not change
the ordinary managed Vega Plugin SDK contracts. Existing published packages
are not modified. A future release must pass the Linux package and Windows
source gates as well as consumer qualification.

## Level-1 simulation prerequisite

The new SoA patches `109` and `110` expose explicit world overloads for
`Collision.SolidCollision`, `LavaCollision`, `WetCollision`, and
`TileCollision`. They use the existing native collision algorithms, operating
on the supplied `TileMap`, *logical* width/height (not the allocated capacity)
and, where applicable, tile rule tables supplied by the caller. Wet and
movement results return local flags through `out` parameters. The existing
native primary-world signatures continue to supply the original global
parameters and global result fields; the specialized three-argument solid
collision hot path remains unchanged. No provider or global `Main.tile`
switch is performed, and no per-query allocation is introduced. Movement
collision retains vanilla's possible initialization of an adjacent absent tile
in the supplied map. Callers must own the map lifetime and mutations, and must
keep supplied rule tables stable for the operation; these overloads do not
make an arbitrary live tile map concurrently writable.

The native probe checks two independent maps at identical coordinates:
solid/empty, half-block, actuator, floor and horizontal contact, lava and
honey, neighbor initialization, logical bounds smaller than physical capacity,
and no leakage into the primary map or global collision result flags. It
also checks the explicit overloads against the normal primary-world queries.

This is not full Level-1 world simulation. In particular, player and NPC AI,
projectiles and item drops, remaining slope/line-of-sight collision helpers,
native section serialization, chest/sign/tile entity stores, wiring, liquids,
world clock and progression still need explicit world ownership. Keep the
independent physical world management on Level 2 until these boundaries and
their gameplay, transfer, save and network invariants pass tests. Do not
reuse a visibility layer as a physical simulation identity.

### Explicit native section and entity sources (patches 111–112)

`WorldSectionSource` is a non-owning view of a game-thread-owned tile map,
logical dimensions, chest and sign arrays, chest coordinate index, and tile
entity indexes. The native `NetMessage.CompressTileBlock` overload consumes
that source and reuses the original RLE/wire format. It deliberately bypasses
the primary world's coordinate-only compression hook/cache. Its scratch
lists are rented for that call, so separate maps do not share the primary
scratch buffers. The existing primary overload keeps its original storage
and hook. Native sign creation and removal and chest registration, free-slot
search and removal now also accept explicitly supplied object tables.

`WorldTargetSource` holds the supplied native player/NPC/projectile slot
arrays and tile collision rules. The regular NPC `TargetClosest` and WOF
selection, and projectile `FindTargetWithLineOfSight`, use the shared scoped
algorithms. Native line-of-sight now accepts a map and its bounds. The
explicit `NPC.TryTargetClosest` overload accepts a world-local tick and
reports no target instead of falling back to the primary player zero.
Projectile selection preserves local NPC immunity checks and uses the supplied
map for line of sight. `WorldItem.FindOwnerCandidate` searches only the given
player slots and preserves inventory/pickup rules; it does not reserve or
send an item. Ordinary native ownership retains its existing hopper,
emergency-stack and network operations.

Neither source owns or switches global state. Objects and registries must be
consistent, belong to the same simulation, and remain stable while the
operation runs on the game thread. These are native foundations, not separate
active sandbox instances. In particular other NPC targeting helpers, AI
reads and updates, damage and global immunity, projectile spawn/physics,
item reservation/stacking/pickup, chest placement/inventory authority, tile
entity placement/update, and per-peer section routing remain to be separated.
The pinned native source still has roughly 2,465 matching lines in `NPC.cs`
and 1,670 in `Projectile.cs` accessing the global entity/tile/object arrays;
an entity visibility filter cannot turn those into independent simulations.
The native probe verifies independent same-coordinate chest/sign/entity wire
records, object deletion and local sign creation, primary byte parity,
separate NPC target slots, no-target handling, projectile line of sight and
immunity, and item candidate selection without ownership mutation.

The fresh source package `2.0.0-rc.2-local.3` passed clean-consumer generation,
save/load, native gameplay and retired-owner probes. A separate native probe
also checked alternate tank-pet targeting against different maps. Rebuilt
Vega passed 1,211 runtime and 35 architecture tests (12 external DB cases
skipped). The direct primary section encoder ABBA used a medium world and
500 identical 200 × 150 sections per run (100 warm-up). Mean encoding time
was 0.694 ms before versus 0.688 ms after; all four payload SHA-256 hashes
matched, and allocations remained 40 bytes per section. No performance gain
is inferred from that small timing difference. Evidence and the benchmark
startup-hook source: `D:/VegaBuilds/level1-scopes-f9fd073e/section-abba` and
`D:/VegaBuilds/level1-scopes-f9fd073e/section-bench`.

The 255-player medium-world native ABBA compared the headless collision-only
candidate with patches 111–112, using 600 measured ticks after 300 warmup per
trial and the same Ordered Transferable TCP fixture. All 600 updates and all
255 peer payload hashes passed in each run. Mean CPU was 27.09 → 26.02 s,
TPS 59.98 → 59.73, busy p99 16.80 → 17.37 ms, p99.9 33.53 → 63.87 ms, and
over-budget ticks 23 → 18 per 1,200. The short runs do not establish tail
latency parity; one B run contained a 98.69 ms outlier. The new explicit
world APIs were not used to run multiple active worlds in that benchmark.
Evidence: `D:/VegaBuilds/level1-scopes-f9fd073e/abba`.

## Reproduce

Use `assemble-vega-soa` and `verify --vega-soa` with the pinned original server
as usual, followed by `tests/SourcePackageSmoke.ps1` and the Vega source
consumer. The normal source SoA qualification compares deterministic world
and gameplay outputs with the existing external-library flat reference.

Local Windows evidence: `D:/VegaBuilds/level1-headless-2cb5a630`.

### Qualification results

- Fresh generated source build, strict resource/API check (zero missing API
  entries or unapproved resources), 25/25 generated Vega hooks and 11/11
  continuations, native isolated collision probe, clean local package
  generation/load/save and native gameplay probe passed on Windows. The
  4200 x 1200 deterministic world has the same tile and serialized tile-section
  SHA-256 hashes as the external-library reference. Native section, wiring,
  actuator, liquid, chest, sensor and lighting probes passed; a separate
  owner-retirement run passed as well.
- A second clean package (`2.0.0-rc.2-local.2`) passed the same gates, including
  an explicit check for absent external DLL files. Deterministic medium
  (6400 x 1800) and large (8400 x 2400) worlds also matched both the tile and
  WLD tile-section hashes of the earlier reference. The final local nupkg
  was 8,458,021 bytes, compared with 9,946,198 for published rc.1. The
  package archive contains the six native/runtime DLLs and the two upstream
  FNA/Mono.Xna notices; no generated sources or desktop DLLs.
- Vega `59414a41` was rebuilt against the local package in a disposable
  worktree. 1,206 runtime tests passed on the first run; five failed due to
  missing ignored MaxMind fixtures and passed after restoring the actual test
  data. The architecture suite passed all 35 after adjusting its version-pin
  assertion for the local package. The 12 live external DB cases remained
  skipped. The published dependency pin in Vega was not altered.
- Native full-world ABBA used the same medium WLD, 255 synthetic native players,
  boss hits, movement and chat, Ordered Transferable TCP, 300 warmup and 1,200
  measured ticks per run. Both binaries were built from the same Vega source;
  A was the published runtime and B the new headless/collision candidate.
  Each run verified all 1,200 native updates, all 255 peers, and payload hashes.

| Metric | A (published) | B (headless) |
| --- | ---: | ---: |
| CPU milliseconds, mean per trial | 52,296.9 | 47,929.7 |
| Observed TPS, mean | 59.52 | 59.71 |
| Busy p99 milliseconds, mean of trial percentiles | 16.38 | 16.03 |
| Busy p99.9 milliseconds, mean of trial percentiles | 34.22 | 53.52 |
| Busy ticks exceeding 16.67 ms, total / 2,400 | 23 | 16 |
| GC pause milliseconds, mean per trial | 60.12 | 55.59 |
| Private bytes, mean MiB | 686.70 | 687.58 |

CPU was 8.35% lower in this short local trial. This is a combined bundle
comparison, not attribution of the gain to one dependency or collision patch.
The tails remain variable: B had a p99.9 regression in one trial, while its
worst individual tick was smaller than A's. No sustained 60 TPS or tail
latency guarantee is inferred. Report JSON: `abba/*/*/fullworld-optimized.json`.
