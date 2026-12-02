# Source-only gameplay continuation hooks

The following independent patch groups, applied after 080's shared
source continuation-chain helper, replace the directly used gameplay
`On.Terraria.*` detour subscriptions with native C# wrapper entrypoints.

| Patch | Native entrypoints |
| --- | --- |
| 081-source-entity-allocation-hooks.patch | NPC.NewNPCInstanceInSlot, Projectile.NewProjectileSetup |
| 082-source-combat-continuation-hooks.patch | Player.Hurt, Player.KillMe, Player.ItemCheck_MeleeHitPVP, Projectile.Damage_PVP, Projectile.Kill_ExplodeTiles |
| 083-source-bestiary-kill-hook.patch | GameContent.Bestiary.NPCKillsTracker.RegisterKill |

All eight public event names, 16 nested orig/hook delegates and their
argument names, types and return types match published 1.1.11
`TerrariaRuntime.Hooks.dll` by read-only Cecil comparison. Native
receiver and explicit arguments are forwarded to the continuation.
The original native bodies remain in internal methods; public wrappers
retain their signature/default arguments (private/internal legacy
entrypoints used by the old publicized runtime are made public).
Allocation, simulation, death and progression bodies still execute the
original engine logic, on the calling native game thread. No background
simulation, extra world state or packet behavior is introduced.

## Chain semantics

The shared SourceHookChain from 080 rebuilds immutable typed
continuations only on registration changes. Each native wrapper reads
one published delegate; null takes a direct original call. Neither the
unobserved call nor passing through an already composed chain allocates
new per-invocation event/continuation objects. A handler may choose
whether and how to invoke its typed next continuation, just like the
old native detour contract. The supported model is synchronous,
in-scope use of the continuation; retaining it to invoke later is
not a supported plugin lifecycle or thread-safety pattern.

A native published 1.1.11 experiment verified:

- Register A, then B: B enters, A enters, original runs, A exits,
  B exits (most recently registered handler outermost).
- Register multicast delegate A+B as one subscription: A enters and
  exits, then B enters and exits. Each receives the same next
  continuation; this is not equivalent to two nested registrations.
- Removing a missing registration is a no-op.
- The old manager's duplicate-add path throws ArgumentException but
  may still leave an unintended registration. The new chain rejects
  duplicates atomically before publication rather than reproducing
  that broken resource ownership.

The source chain explicitly preserves an in-flight snapshot when a
handler removes another handler during that invocation. Subsequent
native invocations observe the new chain. It propagates exceptions
like existing native hooks; SDK/plugin exception and lifetime guards
remain the caller's responsibility. The source types live in the
candidate assembly rather than the old separate HookGen assembly.
This is source compatibility, not the full binary or arbitrary IL
detour ABI.

## Native regression qualification

Isolated local workspace:
`D:/VegaBuilds/source-on-gameplay-audit`. Source build zero errors.
Fresh staged patch replay was checked for 081 through 083; after
normalizing CRLF/LF, all replayed files match the compiled candidate.

`tests/SourceOnGameplaySmoke` starts the real dedicated native server
on a loopback port using a disposable developer WLD copy, runs
assertions on the actual authoritative world-ready thread, and stops
without saving. It covers canonical native NPC and projectile
allocation, nested and multicast continuation order, unsubscribe,
source-only atomic duplicate rejection and in-flight removal, typed
projectile/player argument and receiver forwarding, native no-hit
and godmode behavior, actual bestiary registration of a normal spawned
slime, and preservation of the source fixture hash. The hit/death
subtests deliberately use benign local godmode/no-PvP branches; they
are not exhaustive validation of PvP hit processing or attribution.

```powershell
dotnet run -c Release --project tests/SourceOnGameplaySmoke `
  "-p:CandidateProject=$workspace/candidate/TerrariaServer.csproj" -- `
  <local-test.wld> <existing-local-evidence-directory>

dotnet run -c Release --project tests/SourceOnGameplaySmoke `
  -p:BaselineRuntimeVersion=1.1.11 -- `
  <local-test.wld> <existing-local-evidence-directory>
```

A fresh native A/B/B/A series completed successfully (A = published
1.1.11, B = source). The same fixture used a fixed ordinary godmode
Hurt result to isolate dispatch overhead, with 100,000 warm-up and
2,000,000 measured native calls per sample:

| Process | Without subscription ns/call | One typed continuation ns/call | Allocations (both) | Native smoke |
| --- | ---: | ---: | ---: | --- |
| A1 | 21.84 | 36.49 | 0 B/call | PASS |
| B1 | 21.36 | 37.41 | 0 B/call | PASS |
| B2 | 21.02 | 36.00 | 0 B/call | PASS |
| A2 | 23.44 | 43.24 | 0 B/call | PASS |

Local evidence: `abba-{1-baseline,2-source,3-source,4-baseline}.log`
and the read-only `legacy-on-delegates.txt` /
`source-on-delegates.txt` comparison. The source-only dispatch path
has no per-call allocations. Shared-host timing variation, including
parallel world-generation testing, makes the numbers unsuitable as
a claim of statistically significant throughput improvement. A full
Vega compile, live PvP/falling-block automation, multi-world
isolation, Linux runtime and sustained-player-load qualification are
separate tasks. No packages or vendor source files were distributed.
