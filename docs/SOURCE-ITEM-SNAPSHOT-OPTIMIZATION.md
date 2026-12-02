# Dedicated item visual snapshot qualification

Patch candidate: `096-dedicated-item-visual-snapshot.patch`. Both local
builds use the same frozen source-only net11 baseline from
`D:/VegaBuilds/native-simulation-profile-20261202/baseline`; the B
workspace applies only this patch. No IL rewrite, tile-provider
changes or unrelated loop optimizations enter this comparison.

## Why not remove or reuse the snapshot?

A native 255-player profiling run identified MemberwiseClone below
Player.ItemCheck as a major sampled hotspot. The measured trace
attribution is not itself proof of a safe optimization or the exact
CPU savings. Item.Clone is a shallow native object copy. The item has
117 instance fields in this pinned build, including references and
customizable values; comparing just type/stack/prefix is neither
complete value equivalence nor an acceptable revision mechanism.

All native source references to lastVisualizedSelectedItem were
inspected:

| Source location | Role |
| --- | --- |
| Terraria/Player.cs:1580,56684 | Public field and independent item initialization. |
| Terraria/Player.cs:32077 | Outer ItemCheckWrapped clones HeldItem at itemAnimation == 0. |
| Terraria/Player.cs:43588–43595 | Owner/remote update's inner selected-item clone. |
| Terraria/Player.cs:43709 | Game-thread AnimatePlayerAndGetItemFrame fallback while itemAnimation > 0 and selected item is air. This is not safe to delete merely because a server has no renderer. |
| Terraria/Mount.cs:5680,5693,5709,5726 | Mount.Draw reads style values. |
| Terraria.DataStructures/PlayerDrawSet.cs:284 | Draw setup retains the item reference. |
| Terraria.GameContent.Tile_Entities/TEDisplayDoll.cs:458 | Display-doll draw path assigns its own selected item. |

No Vega/src native integration or current TerrariaRuntime script
directly reads/writes this snapshot field. It is nevertheless public
and mutable. Retaining a single object across ticks, aliasing HeldItem,
or pooling previously returned Items would break the independent
snapshot lifetime even when most fields happened to be equal. This
optimization accepts none of those tradeoffs.

## Exact redundant-copy proof

Player.Update calls ItemCheckWrapped. For a remote player without an
active animation, the inner ItemCheck clone is superseded by the
outer fresh HeldItem clone when itemAnimation == 0. After the inner
clone, the remote path skips owner-only item consumption, has no
remaining selected-snapshot reader/callback, and does not modify
itemAnimation. The wrapper only restores lock-on and cursor state
before cloning HeldItem: LockOnHelper.SetDOWN calls ResetLockPosition
(PlayerInput cache restore), ForceSmartSelectCursor(false) and
ForceForwardCursor(false) restore input/tile cursor coordinates. No
other game-thread operation can interleave.

The patch redirects the native wrapper to a private ItemCheckCore
with an explicit refreshIdleSnapshotInCaller flag, true only in the
dedicated wrapper. It suppresses **only the intermediate remote idle
copy**. The public no-argument ItemCheck keeps its existing behavior
by passing false. The final fresh clone remains even if the held
item is unchanged; previously retained snapshots are not mutated or
reused. Active animation uses exactly its original copy and original
fallback. Local owner/client paths are unchanged. As with the native
simulation, authoritative observations happen at the game-thread
boundaries; unsynchronized direct reads during a native method's
intermediate state are not an SDK contract.

## Native focused regression

`tests/SourceItemSnapshotSmoke` compiles against either local
source-built assembly and runs on the actual dedicated world-ready
game thread. It checks all Item instance field values of the final
shallow copy, independent identity on consecutive idle ticks,
preserved old copies after selected item changes, direct native
ItemCheck unchanged, active-animation fallback and the animation-end
refresh. The supplied WLD remains unchanged. The fixture reports
actual allocated bytes on the game thread in warmed 20,000-call
samples; an optional 1 or 2 expected-clone assertion qualifies the
pinned idle path.

```powershell
dotnet run -c Release --project tests/SourceItemSnapshotSmoke `
  "-p:SourceCandidateDirectory=$workspace/build-net11/bin/TerrariaServer/release" -- `
  <local-fixture.wld> <evidence-directory> 1
```

Run the same test against the frozen A build with expected clones 2.
Initial local native A/B both passed with identical animation digest
and the following allocation measurements:

| Native path | A B/call | B B/call |
| --- | ---: | ---: |
| Explicit Item.Clone | 352 | 352 |
| Public direct ItemCheck | 352 | 352 |
| Wrapped remote idle ItemCheck | 704 | 352 |

The exact 352 B/call reduction is one independent native Item object;
it is not a removal of the final observable snapshot. On a fully
eligible 255-player 60 TPS tick this bounds the avoided allocation
rate at about 5.4 MB/s (actual workload reduction depends on animation
and held-item conditions). It is an allocation rate, not RSS savings.

## Full native 255-player ABBA

Both builds were compiled against the frozen profile baseline, with
096 as the only B change. SourceSetupNativeSimulationProbe was
built in an independent directory against each assembly. All four
runs advanced 300 warm-up and 600 measured native ticks with
255 active synthetic clients and passive output sockets (no network
ingress). Each delivered 25,500 movement updates, 5,100 bounded
ordinary boss hits, 71,400 damage, 1,275 chat messages. The native
collision regression digest matched across all runs. The test world
was copied, no save performed, normal exit and untouched original
world verified. The focused exact-clone-count test also passed on
both builds immediately before the load series.

Local evidence root:
`D:/VegaBuilds/source-item-snapshot-audit`,
`abba-{1-A,2-B,3-B,4-A}/native.json`, corresponding server logs,
and `final-smoke-baseline.log` / `final-smoke-candidate.log`.
The reproduction uses the existing native simulation fixture:

```powershell
python tests/SourceSetupNativeSimulation.py --probe <local-probe.dll> `
  --world <local-fixture.wld> --output <new-local-evidence-dir> --ticks 600
```

| Trial | Allocated MB (decimal) | CPU ms/tick | GC pause ms (total) | GC gen0/1/2 | TPS | Busy overruns |
| --- | ---: | ---: | ---: | --- | ---: | ---: |
| A1 | 186.251680 | 7.318 | 8.008 | 11/1/0 | 60.003 | 0 |
| B1 | 134.650112 | 6.953 | 5.726 | 8/1/0 | 60.005 | 0 |
| B2 | 132.561584 | 7.005 | 5.929 | 8/1/0 | 60.007 | 0 |
| A2 | 186.288232 | 6.380 | 7.126 | 11/1/0 | 60.005 | 0 |

| Trial | Native p50 / p95 / p99 / p99.9 ms | Busy p50 / p95 / p99 / p99.9 ms | Cadence p99 ms |
| --- | --- | --- | ---: |
| A1 | 5.132 / 6.560 / 8.043 / 10.601 | 5.572 / 7.187 / 8.618 / 11.070 | 19.431 |
| B1 | 5.267 / 6.431 / 7.412 / 10.981 | 5.702 / 6.875 / 7.830 / 11.378 | 19.000 |
| B2 | 5.238 / 6.722 / 7.868 / 9.486 | 5.692 / 7.368 / 8.456 / 10.022 | 19.259 |
| A2 | 4.795 / 5.925 / 7.726 / 9.030 | 5.224 / 6.368 / 8.448 / 9.494 | 19.057 |

A/B average allocated bytes dropped **28.27%**, from 310.45 KB/tick
to 222.68 KB/tick, about 5.27 MB/s at 60 TPS. Gen0 collection count
fell from 11 to 8; total measured GC pause average fell 23.0%.
These improvements agree with the exact 352-byte clone removed
from the focused authoritative test. Working set remained effectively
unchanged (~618–620 MB), as expected for a reduction in transient
allocation rather than retained state.

CPU average was 6.849 ms/tick in A and 6.979 in B (+1.9%). The A1
and A2 results drift by ~0.94 ms/tick; B sits between them. Native
mean and busy means are higher in B, while busy/native p99 are
comparable or modestly lower and no simulation tick exceeded the
budget in either build. The fixed movement/hit/chat counts match,
but vanilla stochastic NPC/projectile state is not perfectly
identical across fresh processes. This ABBA therefore establishes
the allocation/GC improvement and sustained 60 TPS on the native
fixture, **not** a statistically established CPU/TPS speedup or
proof of CPU non-regression in all workloads.

Recommendation: integrate this narrowly scoped redundant-copy
removal for its deterministic allocation benefit and proven
snapshot semantics; continue measuring full-host load as part of
source-first integration. Do not infer a six-second CPU saving
from the original sampled profiler attribution. Retain all
unavoidable final and active-animation copies. A broad mutable
snapshot pooling/reuse or dedicated skip-all design was rejected.
No package, vendor source or production deployment was published.