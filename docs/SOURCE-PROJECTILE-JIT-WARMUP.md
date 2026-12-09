# Dedicated projectile first-use JIT warmup (2026-12-09)

## Localized stall

Current source-built TerrariaRuntime RC6, Terraria 1.4.6.2, .NET 11.0.100 and Vega `fd1cd744`, Ryzen 9 5950X, same copied medium world and fixed synthetic RNG seed. Ordinary world simulation, 255 synthetic player slots, boss damage, movement, chat and 255 actual loopback TCP recipients. No public server, normal client ingress or client rendering was measured.

Three local diagnostic patches (`experiments/native-simulation/126-dedicated-tick-phase-probe.patch`, `127-dedicated-projectile-phase-probe.patch`, `128-dedicated-projectile-tile-probe.patch`) bracket native phases with `Stopwatch.GetTimestamp()`, retain only bounded slow samples and dump them after stopping. They are **not** part of the normal runtime profile. Nested projectile timings are inclusive and can overlap. Initial section delivery during synthetic admission is separate from post-warmup spikes.

The first phase probe found three long updates dominated by `UpdateWorld_Projectiles`:

| Native tick | Total, ms | Projectile phase, ms |
|---|---:|---:|
| 66848 | 160.461 | 153.948 |
| 66076 | 166.220 | 158.440 |
| 65791 (warm-up) | 156.069 | 149.936 |

Two narrower diagnostic runs confirmed `FallingStarSpawner` (native type 720, AI style 148, slot 0):

| Tick | Projectile update, ms | `AI`, ms | movement, ms | damage, ms |
|---|---:|---:|---:|---:|
| 66293 | 191.529 | 173.186 | 11.090 | 4.236 |
| 66600 | 149.809 | 132.523 | 10.166 | 4.240 |

Neither tile placement nor tile-explosion work ran in these samples. The star's ordinary initial AI path calls the enormous native `Projectile.AI()` dispatcher. The controlled first-use probe below distinguishes compilation from recurring simulation cost.

## Candidate 126

`126-projectile-jit-warmup.patch` extends the already-qualified dedicated pre-admission `RuntimeHelpers.PrepareMethod` list by exactly five names on `Projectile`: `Update`, `AI`, `AI_148_StarSpawner`, `HandleMovement`, and `Damage`. The existing `Kill_Inner`, collision and other warmup targets stay intact. The code does not invoke, spawn, advance, suppress or retime projectiles. It runs only before admission in the existing startup path. No packet, world state, physics, RNG sequence, hook order or client protocol changes.

Fresh-process ABBA with the same native input and `SourceSoaNativeProbe`, which runs initial star-spawner AI on a detached local test object with a non-local owner, restores day state, and checks exact ordinary AI output. Times are milliseconds:

| Trial | Prepared | Skipped | Pre-admission preparation | First AI call |
|---|---:|---:|---:|---:|
| A1 | 32 | 0 | 218.22 | 134.037 |
| B1 | 37 | 0 | 351.23 | 0.136 |
| B2 | 37 | 0 | 342.48 | 0.085 |
| A2 | 32 | 0 | 212.72 | 129.309 |

The average code preparation grows by 131.39 ms before admission, while the first AI call falls from 131.673 to 0.111 ms. All native readiness/differential probes passed. This establishes the source of the observed first-use stall, without assuming every unrelated slow tick is JIT.

## Uninstrumented full-world ABBA

Same Vega deployment, changing only the source-built `TerrariaServer.dll`; 300 warm-up, 1,800 measured ticks in each of four fresh processes. Fixed fixture seed, actual TCP loopback. All 255 peers verified their own output payload and callbacks. Percentiles below are means of the two per-run percentiles, not merged distributions.

| Metric | A | B |
|---|---:|---:|
| TPS | 59.519 | 59.905 |
| Native mean, ms | 6.088 | 5.874 |
| CPU ms/tick | 42.661 | 42.170 |
| Busy p99, ms | 18.841 | 18.077 |
| Busy p99.9, ms | 32.215 | 30.397 |
| Busy >16.67 ms | 124/3600 | 94/3600 |
| Worst busy tick, ms (A1/A2 or B1/B2) | 194.27 / 204.83 | 48.03 / 38.66 |
| Worst native update, ms | 187.09 / 197.55 | 41.21 / 30.80 |

Raw local evidence: `E:/VegaBuilds/runtime-phases-20261209-132211`, including `run-*`, `projectile-run-*`, `cold-*`, diagnostic and ordinary candidate assemblies. This data is not distributed in the runtime package.

## Instrumented TCP delivery ABBA

Separate 600 measured ticks per run, with `-MeasureWriteAge -MeasureMovementStages` enabled identically in A and B. All 255 actual loopback TCP recipients, payload hashes, completion callbacks and exact recipient sets of 399 sampled movement broadcasts per run were verified.

| Enqueue-to-write-completion age, ms | A1 | B1 | B2 | A2 |
|---|---:|---:|---:|---:|
| p50 | 4.1 | 4.5 | 4.6 | 4.1 |
| p95 | 7.9 | 9.0 | 9.1 | 8.0 |
| p99 | 9.0 | 10.4 | 10.7 | 9.3 |
| Worst | 40.32 | 20.65 | 20.69 | 15.74 |

Mean per-run p99 rose from 9.15 to 10.55 ms (+1.40 ms); worst observed age across the two runs fell from 40.32 to 20.69 ms. These are mixed diagnostic results, not a claim of universally lower network latency. They measure local server write completion, not WAN RTT or client animation smoothness. No movement update suppression, batching delay or protocol change is included in candidate 126.

## Decision

Include candidate 126 in the normal and hosted SoA build profiles. The controlled first-call result and full-world ABBA establish a concrete startup-only improvement, with no change to recurring AI or packet scheduling. The extra preparation costs about 131 ms before players are admitted. This removes the observed first-use projectile stalls; it does not eliminate all over-budget ticks. Candidate 125 remains experimental and excluded. The currently released runtime package remains unchanged until a new release is published.

## Packaged-runtime regression smoke

The normal `assemble-vega-soa` profile built successfully and passed `verify --vega-soa`: 93/93 embedded resources, no missing public API, 25/25 generated Vega hooks, 11/11 direct continuations and explicit world boundaries. `tests/SourcePackageSmoke.ps1` exited successfully using a fresh local feed (`TerrariaRuntime.2.0.0-rc.6-local.jit.1`); the consuming project restored and compiled against this package, generated, loaded and saved a small world, and passed native gameplay (section serialization, liquids, sensors, lighting), detached owner, owner retirement and server actor weapon/duel/world retirement probes. All four fresh processes prepared 37 methods with zero skips; first projectile AI took 0.089–0.110 ms. This is package-level regression smoke, not exhaustive game or platform qualification. No package was published.

## Follow-up: ordinary arrow first use

Two additional diagnostic 255-player runs used the star-spawner warmup, 300 warm-up and 1,800 measured ticks. In the second run, native tick 65983 took 42.915 ms, including 33.892 ms in projectiles. A standard arrow (type 1, style 1) accounted for 33.772 ms, of which 27.231 ms was `AI`, 0.286 ms movement and 4.580 ms damage. No tile placement or tile explosion occurred inside that update. The native dispatcher was already prepared, but its `AI_001()` implementation had not been compiled.

A detached ordinary arrow probe runs at readiness after the existing detached star-spawner check. It asserts the initial AI timer, unchanged velocity, rotation and active state without registering a projectile or producing an impact. Fresh-process ABBA on the same small world:

| Trial | Prepared | Skipped | Pre-admission preparation, ms | First arrow AI, ms |
|---|---:|---:|---:|---:|
| A1 | 37 | 0 | 388.67 | 23.338 |
| B1 | 38 | 0 | 390.86 | 0.326 |
| B2 | 38 | 0 | 413.27 | 0.242 |
| A2 | 37 | 0 | 358.55 | 26.646 |

Mean first-call latency fell from 24.992 to 0.284 ms, with unchanged initial arrow AI output in every run. Average preparation rose by 28.46 ms in these samples. The current patch 126 includes `AI_001` as its sixth additional target; this follow-up compares against the preceding five-target warmup, not against RC6. No recurring projectile work or network behavior has changed.

## Remaining native player work

Diagnostic patch `experiments/native-simulation/129-dedicated-player-phase-probe.patch` builds on the three earlier phase probes. It excludes the first 300 active native ticks (admission and fixture warmup), samples the 32 worst native updates above 12 ms, and accumulates timings for the normally processed player-update stages. It is intentionally excluded from production. One 255-player run produced exactly 1,800 measured native ticks; all phases are inclusive elapsed measurements with instrumentation overhead.

| Native phase mean | ms per tick |
|---|---:|
| Players | 4.680 |
| Worldgen/invasion | 0.684 |
| NPCs | 0.240 |
| Server/client | 0.154 |
| Spawn NPCs | 0.146 |
| Projectiles | 0.077 |
| Items | 0.014 |

| Ordinary player update stage | ms per tick (all players) |
|---|---:|
| Pre-effects | 0.255 |
| Reset effects and dyes | 1.078 |
| Projectile cache | 0.264 |
| Buffs | 0.105 |
| Equipment | 0.896 |
| Armor and stats | 0.134 |
| Controls and preceding gameplay | 0.535 |
| Movement | 1.068 |
| Item check | 0.141 |
| Frame and tail | 0.183 |

These stage numbers identify recurring player work; they do not justify caching player state across callbacks, skipping remote-player simulation, changing movement cadence, or reducing NPC and projectile updates. The synthetic fixture uses empty player inventories, so equipment candidates must also be checked with populated inventories.

### Arrow follow-up full-world qualification

ABBA (1,800 measured ticks per trial) and reverse BAAB (1,200 per trial), both after 300 warm-up ticks, use otherwise identical deployments and fixture seed. All eight runs verified 255 TCP recipients, payload hashes and exact callback counts. Per-run percentiles are averaged, worst is the maximum across a pair.

| Metric | ABBA A | ABBA B | BAAB A | BAAB B |
|---|---:|---:|---:|---:|
| TPS | 60.000 | 59.995 | 59.891 | 59.988 |
| CPU ms/tick | 43.659 | 44.310 | 44.609 | 45.052 |
| Busy p99, ms | 18.607 | 19.156 | 19.157 | 19.394 |
| Busy p99.9, ms | 23.282 | 24.939 | 31.513 | 22.802 |
| Busy >16.67 ms | 188/3600 | 257/3600 | 150/2400 | 151/2400 |
| Worst busy, ms | 38.049 | 27.610 | 54.587 | 25.812 |

The recurring throughput is effectively unchanged; the first round has more budget overruns, small CPU/p99 increases appear in both, and p99.9 is mixed. Worst ticks improved in both rounds. The controlled first-use measurement proves an independent benefit for the ordinary arrow path; the general workload does not prove an ongoing CPU or mean TPS improvement. Keep the bounded preparation as a first-use latency fix, not a recurring simulation optimization. Source patch 126 now prepares 38 methods. Raw results: `E:/VegaBuilds/runtime-tail-20261209-134531/arrow-*`.

### Equipment candidate 127 (not selected)

Native `Player.UpdateEquips` calls `RefreshInfoAccsFromItemType` and `RefreshMechanicalAccsFromItemType` for each of the 58 inventory slots. Both routines are no-ops for type 0; candidate 127 skips exactly those two calls. `RefreshAutoKitingFromItemTypeAndSlot` retains its original position, including the mutable `IsAKite[0]` lookup. Non-empty slots, void bag scans, functional armor, item and slot ordering are unchanged. The detached differential probe compares all 27 relevant fields to the original refresh sequence for empty/mixed inventories and held-kite selection, with both possible zero-type kite metadata values, restoring metadata afterwards. All eight process probes passed.

An initial microbenchmark did not warm all occupancy patterns together and produced inconsistent timings; discard it for comparative use. The corrected native probe (`SOURCE_SOA_MEASURE_EQUIPMENT=1`) warms all three cases for 100,000 iterations each in interleaved order, rotates three timed 50,000-call samples and reports median microseconds per `UpdateEquips` call:

| Inventory | A1 | B1 | B2 | A2 | Pair mean A/B |
|---|---:|---:|---:|---:|---:|
| Empty | 1.167 | 0.516 | 0.510 | 1.269 | 1.218 / 0.513 |
| Half filled | 1.187 | 0.848 | 0.826 | 1.234 | 1.211 / 0.837 |
| Full | 1.196 | 1.217 | 1.192 | 1.244 | 1.220 / 1.205 |

Full-world ABBA (arrow warmup in both A and B; 255 players, 1,200 measured ticks/trial) verified every TCP peer and showed:

| Metric | A | B |
|---|---:|---:|
| TPS | 59.975 | 59.999 |
| Native mean, ms | 6.078 | 6.046 |
| CPU ms/tick | 44.173 | 43.796 |
| Busy p99, ms | 18.788 | 19.955 |
| Busy p99.9, ms | 22.616 | 22.572 |
| Busy >16.67 ms | 135/2400 | 169/2400 |
| Worst busy, ms | 23.516 | 32.807 |

Although the isolated empty/half-filled inventory test improves, the server measurement does not establish a meaningful native-time or TPS gain and has worse p99 and maxima. Leave `experimental/127-player-empty-inventory-refresh.patch` out of the normal profile rather than assuming a microbenchmark speedup is a server improvement. Reuse the regression probe for future candidates. Raw evidence includes `player-probe-run`, `equip-warmed-*`, `equip-abba` under `E:/VegaBuilds/runtime-tail-20261209-134531`.

### Final package smoke after follow-up

Reassembled the normal SoA source profile from the pinned official server with only the selected patch 126 (38 JIT targets; no equipment or diagnostic patch). Source build verification passed (93/93 resources, no missing public API, 25/25 Vega direct hooks, 11/11 direct continuations). `SourcePackageSmoke.ps1` exited successfully; `TerrariaRuntime.2.0.0-rc.6-local.jit.2` restored and compiled in a clean consuming project and passed small-world generation, load/save, native gameplay, detached-owner, owner-reset and server-actor regressions, including both projectile and inventory probes. No package was published.

## Expanded first-admission list (patch 128)

Candidate 128 retains the preceding 38 prepared methods and expands the bounded, source-version-specific list to 75 prepared method bodies (including overloads). The new groups are:

- Player: `Update`, `ResetEffects`, `UpdateDyes`, `UpdateEquips`, `UpdateBuffs`, `UpdateArmorSets`, `PlayerFrame`, `ItemCheckWrapped`, `ItemCheckCore`.
- NPC: `UpdateNPC`, `AI`, `terraria_runtime_hook_AI`, `SpawnNPC`, `NewNPC`, `AI_001_Slimes`, `AI_002_FloatingEye`, `AI_003_Fighters`, `AI_005_EaterOfSouls`, `AI_006_Worms`, `AI_007_TownEntities`, `AI_015_KingSlime`, `AI_077_MoonLordCore`, `AI_078_MoonLordHands`, `AI_079_MoonLordHead`, `AI_081_TrueEyeOfCthulhu`.
- Native network serialization: `NetMessage.SendData`, `orig_SendData`, `SendSection`, `SyncOnePlayer`, `CompressTileBlock` (both overloads), `CompressTileBlockCore`.
- Dedicated tick: `Main.DoUpdateInWorld_Inner`, `UpdateServer`.
- Random world updates: `WorldGen.UpdateWorld`, `UpdateWorld_OvergroundTile`, `UpdateWorld_UndergroundTile`.

This is a reviewed list, not reflection-based preparation of the entire assembly. The existing `PrepareNamed` mechanism prepares method bodies only, does not execute simulation or change packet scheduling; all 75 targets resolved in both B processes. Additional individual NPC paths are representative candidates rather than individually attributed JIT stalls. The startup probe checks that no method was skipped and at least 75 bodies prepared before readiness. Both normal and hosted profiles use the same list.

ABBA used the earlier bounded native phase probes in both builds, the same world and seed, 255 synthetic player slots and real loopback TCP peers, 300 warm-up and 1,200 measured ticks per trial. Initial simultaneous fixture admission is separate from steady-state tick statistics.

| Cold phase, ms | A1 | B1 | B2 | A2 |
|---|---:|---:|---:|---:|
| JIT preparation | 514.57 | 747.65 | 776.69 | 376.86 |
| First active update (all players/initial section sends) | 4316.260 | 3981.896 | 3967.547 | 4220.733 |
| Player phase | 144.218 | 81.370 | 73.644 | 129.194 |
| NPC phase | 338.879 | 66.672 | 69.166 | 330.818 |
| Worldgen phase | 25.947 | 15.368 | 14.412 | 22.687 |
| Server/client phase | 3741.719 | 3704.770 | 3732.864 | 3682.784 |

Pair means: preparation 445.72 → 762.17 ms (+316.46 ms before admission); first active tick 4268.50 → 3974.72 ms; players 136.71 → 77.51 ms; NPCs 334.85 → 67.92 ms. Initial section delivery for 255 simultaneous admissions is still the largest component (roughly 3.7 seconds), so this is not a general serialization-throughput fix.

| Steady-state metric | A | B |
|---|---:|---:|
| TPS | 59.985 | 60.002 |
| Native mean, ms | 5.583 | 5.461 |
| CPU ms/tick | 42.090 | 42.253 |
| Busy p99, ms | 16.646 | 16.878 |
| Busy p99.9, ms | 26.716 | 21.364 |
| Busy >16.67 ms | 23/2400 | 27/2400 |
| Worst busy, ms | 39.175 | 25.958 |
| Private memory, MiB | 686.668 | 686.174 |

All four runs confirmed the 255 peer payload hashes and completion callbacks. The recurring throughput is essentially unchanged, with small increases in CPU/p99 and overruns, and a reduction in p99.9 and worst tick. The independently measured cold player/NPC improvements justify the additional bounded startup work. Candidate 128 is selected; the inventory and item-owner experiments remain excluded. Raw evidence: `E:/VegaBuilds/runtime-warmup-20261209-141320`.

Final normal-profile assembly and package smoke passed with version `2.0.0-rc.6-local.jit.3`: 93/93 resources, no missing API, 25/25 direct generated hooks and 11/11 direct continuations. Fresh consumer generation, reload/save, native gameplay, detached owner retirement and server actor regressions passed; all four readiness probes prepared at least 75 methods with zero skips. Local package only, not published.
