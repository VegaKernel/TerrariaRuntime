# Native dropped-item owner selection

Profile: Terraria 1.4.6.2, .NET 11, source SoA `FindOwnerCandidateCore` (shared by `WorldItem.FindOwner` and explicitly scoped world selection). Patch 125 is limited to this native read-only selection; the reservation, hopper, pickup, network synchronization, simulation frequency and world-thread ownership paths are unchanged.

## Equivalence

The previous implementation invokes `Player.ItemSpace` and `CanPullItem` for every active, alive, non-delayed candidate, then calculates the Manhattan distance adjusted by the native mana/life magnets. A candidate only replaces the current best on a strict `best > distance` comparison. `ItemSpace`, `ItemSpaceForCofveve`, `CanItemSlotAcceptPickup`, `CanGoIntoAmmoOnPickup`, `CanPullItem` and `CanAcceptItemIntoInventory` are read-only in the pinned native source. Their dependencies (`Item.CanStack`, `HasItem`, void-vault and ammo checks) only inspect item/player state; none calls a packet observer or changes item/player state. Consequently it is safe to reject a candidate that cannot win before calling these queries. Before the first winner, the final candidate retains the original inventory-first order, avoiding unnecessary distance work when nobody can accept the item. The patch retains the same candidate index ordering, floating-point operation order (including integer half-width/height conversion), distance limit, magnet reductions, delay, alive/active/null checks and strict tie comparison. Local item type, position and dimensions are unchanged during selection and read once. No spatial cache, cross-tick state, delayed pickup or packet suppression is introduced.

`WorldItemOwnerProbe` compares the native implementation against the original ordering for 400 deterministic scenarios over 255 independently owned players, different pickup/item types, inventory states, delays, magnets and position distributions. It also checks equal-distance ordering, no-space/void-vault/unique-item eligibility, null and NaN cases. The tests do not replace primary player/item arrays. The existing `SourceSoaNativeProbe` invokes this before reporting readiness.

## Targeted measurement

A: source-built unmodified RC6 (commit `7f2f91d`). B: A with final patch 125 only (`B3`). Both built from the same pinned official Linux server input and passed resource/ABI, source hook, SoA layout, explicit-world and native readiness verification. Windows Ryzen 9 5950X, separate fresh source-server process per trial; 50,000 warm-up and 60,000 measured selections, 255 candidates, zero allocations in the timed loop. `SOURCE_SOA_OWNER_BENCH` selects the fixture scenario; no production path observes this variable.

| Scenario | A1 (µs) | B1 (µs) | B2 (µs) | A2 (µs) | Mean improvement |
|---|---:|---:|---:|---:|---:|
| Closest eligible first, other full inventories | 20.794 | 1.141 | 1.123 | 19.972 | 18.00× |
| All eligible, descending distance (all checks required) | 3.721 | 3.183 | 3.231 | 3.712 | 13.7% lower |
| All inventories full, no eligible winner | 19.757 | 20.337 | 19.777 | 20.083 | +0.7% (within repeat variation) |

The first experimental version only moved the inventory query after the comparison: it improved the full-inventory case but paid a significant cost in the descending case after mixed warm-up. The second version hoisted invariant item fields and improved the descending case in fresh warmed processes, but the no-space case was about 7% slower. The final variant preserves inventory-first rejection until a winner exists. It is not an optimization based on skipping native ticks or updating clients less often. These targeted numbers are not a server-wide throughput multiplier.


## Integrated Vega qualification

The same Vega `fd1cd744` deployment was copied twice, replacing only its native `TerrariaServer.dll` with the local A or B build. Medium copied WLD, 255 synthetic players, native world updates, boss combat, chat and movement, actual TCP loopback recipients. No public server or ordinary-client ingress was used. `P99`/`P99.9` are means of the two per-run percentiles, not merged distributions.

The preliminary B2 variant (not the final patch) showed 59.53/60.00 TPS, 6.119/5.768 ms mean native phase, 69/57 overruns out of 2,400 ticks, and essentially equal CPU (43.14/43.23 ms/tick). Its separate instrumented series had rare native spikes; the no-space microbenchmark motivated the final adaptive variant regardless of those numbers.

The final `B3` used a fixed synthetic `Main.rand` seed (restored when the fixture ends). A/B/B/A measured 1,800 ticks per run with `-MeasureWriteAge -MeasureMovementStages`. Each run verified 255 recipient streams and 1,196 sampled movement broadcasts, including the exact expected recipient set. All callbacks completed and payload hashes matched.

| Instrumented metric | A | B3 |
|---|---:|---:|
| TPS | 59.689 | 59.993 |
| CPU ms/tick | 43.212 | 41.853 |
| Busy p99, ms | 17.417 | 18.353 |
| Busy p99.9, ms | 29.527 | 25.600 |
| Over budget | 70/3600 | 138/3600 |
| Enqueue-to-write p99, ms | 9.15 | 9.85 |

The instrumented run shows mixed metrics, so it is not evidence of improved client rendering. The source patch does not change movement serialization or send policy. The queue-age metric stops at the socket, not at the client's frame. Rare native spikes also occur in the baseline. Plain uninstrumented A/B/B/A with the same seed and 1,200 ticks per run:

| Metric | A | B3 |
|---|---:|---:|
| TPS | 59.734 | 59.418 |
| Native mean, ms | 6.000 | 6.447 |
| CPU ms/tick | 43.027 | 44.974 |
| Busy p99, ms | 18.029 | 18.935 |
| Busy p99.9, ms | 24.118 | 32.626 |
| Over budget | 71/2400 | 133/2400 |

**Decision:** keep `125-world-item-owner-search.patch` as an experimental source patch, not in the default assembly profile. The targeted query is substantially faster and differential tests pass, but the final whole-world measurements do not justify claiming no performance regression. In particular, the ordinary runs showed worse tail and CPU metrics, and the instrumented runs showed ~0.7 ms higher p99 queue age despite better CPU/TPS. Both versions still experience rare native update spikes. No production movement frequency, network behavior, or TerrariaRuntime package version is changed. For further qualification, apply patch 125 to a disposable assembled RC6 workspace, run `build` and `verify --vega-soa`, and repeat the fixed-seed tests with item-heavy ordinary gameplay. The regression probe remains in the normal test suite.

Local evidence: `E:/VegaBuilds/runtime-owner-20261209-124500` (source A/B/B2/B3, `owner3-*`, `fullworld`, `delivery`, `final-abba`, `final-plain-abba`).
