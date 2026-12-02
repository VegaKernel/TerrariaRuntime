# Source-first native WLD RLE experiment (2026-12-02)

## Decision and boundaries

The dedicated server source path permits optimization of independently verifiable native
codec stages without IL rewriting. This experiment is **not** a replacement tile provider,
a full data-oriented conversion, or a production Vega optimization. The published runtime
and Vega's Paged provider remain unchanged. No original game sources or binaries are added
to the repository: the patch applies to locally prepared server-only sources.

Reference review: tModLoader 1.4.5, pinned upstream revision
`46ee7bfc25d5bd8b6b3a282a6ca5bd5c8248501e`:

- [Tilemap](https://github.com/tModLoader/tModLoader/blob/46ee7bfc25d5bd8b6b3a282a6ca5bd5c8248501e/patches/tModLoader/Terraria/Tilemap.cs):
  a value descriptor with a row-major linear index, not an independently owned tile object.
- [TileData](https://github.com/tModLoader/tModLoader/blob/46ee7bfc25d5bd8b6b3a282a6ca5bd5c8248501e/patches/tModLoader/Terraria/TileData.cs):
  per-component pinned generic arrays, global resize/clear/copy lifecycle and unload handling.
- [Tile semantics](https://github.com/tModLoader/tModLoader/blob/46ee7bfc25d5bd8b6b3a282a6ca5bd5c8248501e/patches/tModLoader/Terraria/Tile.TML.cs):
  descriptors expose state in those arrays by reference. The native object identity contract
  is replaced; an index is tied to the lifetime of the current storage.
- [WLD codec patch](https://github.com/tModLoader/tModLoader/blob/46ee7bfc25d5bd8b6b3a282a6ca5bd5c8248501e/patches/tModLoader/Terraria/IO/WorldFile.cs.patch):
  the RLE expansion path avoids copying unrelated component/mod data.

The tML approach is a whole-engine semantic choice. Its component arrays are not
interchangeable with the existing native object-based provider contract. A new provider
for Vega must have an explicit ownership/lifetime contract, avoid duplicate canonical state,
and address source call sites which initialize or retain null/reference tiles, assign tile
objects, clone snapshots and rely on reference identity. FakeProvider, virtual layers,
world editing and concurrent snapshot readers also need independent qualification.
Earlier Vega 14-byte value-storage measurements revealed gameplay regressions; this
experiment does not overturn those results.

## Vertical slice

Later qualification: patch 088 enables this verified path by default in
the .NET 11 assembled source profile. Set
`TERRARIARUNTIME_EXPERIMENTAL_RLE_SPAN=0` to disable it. With the 070
provider patch only the exact built-in rectangular provider can use it;
Paged/custom providers retain native CopyFrom traversal. The original
standalone 010 experiment below used an explicit opt-in flag.

Apply `src/TerrariaRuntime.SourceSetup/patches/010-world-rle-span.patch` separately to
the pinned server-only source candidate. On the CoreCLR net11.0 target, set
`TERRARIARUNTIME_EXPERIMENTAL_RLE_SPAN=1` to activate it. Absent that value
the existing decoder is used (the patch must also be explicitly applied). On the
legacy source target the experiment is disabled at compile time.

The opt-in decoder exposes one validated, bounded column span over the native
rectangular array of **references**; its contiguous dimension is the active y
coordinate in the zero-based rectangular array. It neither allocates tile objects
nor replaces cell references. A detached run-local value captures the native 14-byte
payload once for repetitions of at least eight cells. It writes the nine native fields
into the existing destination objects; short runs use the existing CopyFrom.
The span is not cached, captured or shared across calls. Its use is confined to native
world initialization, before serving clients, and depends on exclusive ownership of
the grid during that synchronous operation. It is not a provider API and cannot be
used against a paged grid or while switching active worlds/providers.

The WLD format, parse order, alignment counters and encoder are unchanged. There is
no persistent alternate state. This is a narrow application of compact data and
bounded, contiguous traversal, not tML's SoA storage.

## Verification

`tests/SourceTileRleProbe` directly binds the local candidate's internal methods using
typed delegates, then tests repeat lengths 0, 1, 2, 7, 8, 16 and 63. It compares all
nine fields against native CopyFrom, asserts every destination object retains its
identity, checks source/run/cross-column aliases, and verifies rejection of a run
outside the active-world column before modification. This probe passed.

The independently reproducible real-world probe builds a disposable local copy of
an already prepared net11.0 source workspace, applies the same patch, and inserts
test-only measurements into the native decoder. It launches a new server process
for each ABBA trial (A: mode off; B: mode on), using a copy of the same fixture.
Each trial measures elapsed decode duration, process CPU during the decode, allocations
on the decoder thread, GC collections and memory at completion. The untimed parity
phase hashes all 14 bytes of every active tile, native counts, and actual native
re-encoded tile section bytes. The latter's time is also recorded. For each world size,
B saves an entire WLD through the ordinary server shutdown path and A loads that
saved WLD in a new process; the original fixtures remain byte-identical.

Example (PowerShell, choose paths to local prepared source workspace and worlds):

```powershell
dotnet run --project tests/SourceTileRleProbe -c Release `
  -p:RuntimeAssemblyPath=<candidate-TerrariaServer.dll> -- measure

python tests/SourceTileRleProbe/measure.py <prepared-net11-workspace> `
  --tool <SourceSetup.dll> `
  --world <small.wld> <medium.wld> <large.wld> `
  --output <local-results-directory> --rounds 1
```

The script expects ordinary source-setup build output under
`build-net11/bin/TerrariaServer/release` and an accessible git executable
(`TERRARIARUNTIME_GIT`, if needed). Input workspace/game binaries/worlds are local
test artifacts, not prerequisites bundled into the source repository. The script
preserves those inputs, writes all raw logs/metrics and JSON results to new unique
directories and does not execute any network traffic beyond local test listeners.

## Results

Initial variant V1 acquired/validated a span on each long run. Warmed isolated
copy operations suggested gains but cold native WLD decoder tests showed a clear
regression (all rows are per-mode medians of the ABBA trials):

| World | V1 A decode ms | V1 B decode ms | V1 A CPU ms | V1 B CPU ms |
|---|---:|---:|---:|---:|
| 4200 x 1200 | 60.136 | 92.250 | 109.375 | 187.500 |
| 6400 x 1800 | 121.257 | 175.512 | 250.000 | 390.625 |
| 8400 x 2400 | 198.472 | 307.625 | 445.312 | 742.188 |

All ABBA parity comparisons and cross-mode reloads passed for V1.
This ruled out enabling per-run spans merely from microbenchmarks.
V2 moves span acquisition to each column once, uses it for the first tile and
short runs, and requests optimized JIT compilation for the two narrow span helpers.
V2 is the checked-in experimental patch.

| World | V2 A decode ms | V2 B decode ms | Decode change | V2 A CPU ms | V2 B CPU ms |
|---|---:|---:|---:|---:|---:|
| 4200 x 1200 | 60.697 | 50.474 | -16.8% | 109.375 | 125.000 |
| 6400 x 1800 | 119.935 | 86.792 | -27.6% | 250.000 | 171.875 |
| 8400 x 2400 | 198.228 | 132.597 | -33.1% | 453.125 | 250.000 |

All 12 V2 ABBA trials reproduced the same native fields, tile counts and native
encoded tile section for each fixture. All three B-save/A-reload checks succeeded.
No fixture changed. Per-thread decode allocations were identical in both modes
(302,400 / 460,800 / 604,800 bytes, respectively), and there were zero collections
of each GC generation during each decode. End-of-decode process memory is essentially
unchanged; no storage replacement is involved. Small-world process CPU varied within
the short measurement window; this row does not establish a CPU reduction. Medium
and large decode CPU medians were 31.3% and 44.8% lower. Native section encoding was
not optimized and had median times of A/B 72.244/74.655, 157.621/149.940, and
246.589/242.095 ms. That variation is not evidence of an encoding change.

The small probe separately measures synthetic warm homogeneous runs. On V2, length
8 cost approximately 4.3 ns per copied cell in both modes; length 16 was around
4.5 ns (A) versus 3.1 ns (B), length 64 around 4.4 ns (A) versus 2.1 ns (B),
and length 1024 around 4.4 ns (A) versus 1.7 ns (B). Both modes allocated zero
bytes in the sampled timed blocks. This synthetic probe invokes the helper per
run and is not a reproduction of the native one-span-per-column decoder; shorter
runs do not justify a helper path. V1's failure is a concrete illustration of why
the real-world result is the more relevant qualification.

Evidence on the development machine:

- V1 local logs: `D:/VegaBuilds/source-rle-measure/source-rle-f9_sn3ay/results.json`.
- V2 local logs: `D:/VegaBuilds/source-rle-column-measure/source-rle-yukpotve/results.json`.
- Each run's stdout/stderr and local build logs are adjacent to its results.
- Pinned fixture SHA-256:
  - Small: `77b2858f46f108cbd92ea52e11a43cc44418e8f026084f5c488628f488ee86f0`.
  - Medium: `edfcd8c9c1c77b9dccb9bbc2c1e1a5d690c0af73ef0be3ad6fc0abb9ba98bde8`.
  - Large: `54d04fc9ff86539bbdc8ebdc109b42a3d4153db78760d0294fe5c38834eb24c3`.

## Qualification limits

The evidence supports retaining V2 as an experimental source patch only. These tests
measure WLD tile decode, not total world load or generation, live game TPS, GC pauses
throughout gameplay, client section encoding, liquids, collision, wiring, lighting,
world-image/edit history or multi-world/provider switching. The three output reloads
establish native WLD readability and dimensions, not equivalence of unrelated
post-load world simulation or all world metadata over a complete server lifecycle.
No production IL patch or Paged/FakeProvider storage change is made. Full SoA remains
a separate architectural project requiring real source call-site conversion, lifetime
boundaries, editor/virtual-layer parity, and independent 255-player game-loop
qualification. Optimize the actual hot path after profiling; do not extrapolate WLD
decoder improvements to gameplay TPS.
