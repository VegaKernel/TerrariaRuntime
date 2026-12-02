# Source-first NPC hook group — local qualification

## Scope

These four context-checked C# source patches target the pinned Terraria 1.4.6.1
server-only decompilation and the opt-in net11.0 candidate. They preserve the
remaining original gameplay code and do not generate or rewrite IL. The
definitions are derived from the shipped TerrariaRuntime 1.1.11 hook contracts;
the inherited GPL notices remain in the files which implement those contracts.
No generated original source files or original assemblies are distributed.

| Patch | Implemented boundary |
| --- | --- |
| `030-npc-generated-hooks.patch` | Source equivalents of generated `HookEvents.Terraria.NPC.NewNPC`, `GetActivePlayerCount`, `AI`, `OnSetDefaultType` |
| `031-npc-lifecycle-hooks.patch` | Existing `Hooks.NPC.Create`, `Spawn`, `Killed`, `Transforming` |
| `032-npc-strike-hooks.patch` | Generated `StrikeNPC` wrapper, optional caller entity, post-finally `StrikeCompleted` and `StrikeCompletedWithSource` |
| `033-npc-loot-hooks.patch` | Existing `DropLoot` before/after and `BossBag` cancel/replacement boundaries |

These groups depend on the shared HookEvent/HookResult enum declarations
(`002-shared-hook-contracts.patch`). They require the dedicated world lifecycle
patch only for the native test harness. The `034-npc-network-strike-source.patch`
is a separate networking-owned call-site adaptation, not included in the
independent NPC test group.

## Contract and semantic details

- Generated wrappers snapshot the subscribed delegate once. No subscriber means
  direct call to the preserved `terraria_runtime_hook_*` native body with no
  event argument or original-method delegate allocation. Observed calls use
  the public field-based argument classes, same public nested
  OriginalMethodDelegate, default ContinueExecution=true, forwarded modified
  arguments, and return override where applicable. Explicit original-method
  invocation skips that generated wrapper. Static sender is null;
  instance sender is the actual native NPC. Subscriber exceptions propagate
  like the shipped generated before hooks.
- The legacy Create factory receives the chosen slot and requested generation,
  not an already initialized NPC; a plugin-supplied instance bypasses the
  default allocation. The later Spawn event runs after native initialization
  of the NPC, before remaining post-spawn actions. A cancel there does not
  roll back an allocated entity. Use generated NewNPC for a true pre-allocation
  veto. OnSetDefaultType preserves the shipped explicitly empty continuation:
  the original engine has no extra native operation at that insertion point.
- Killed notification occurs after native loot processing and before the
  native active=false transition. It has no cancellation contract.
- **Deliberate branch-coverage correction:** the published 1.1.11
  Transforming hook is inserted after the native town-home-state branch.
  Ordinary transform branches bypass that IL insertion entirely. The
  source counterpart invokes the same legacy late-phase callback after the
  native transform for every completed transform, before its remaining sync
  and postprocessing. The separate native test confirms the old ordinary
  transform bypass, and confirms the special town transform boundary in
  both runtimes. This repairs missing observations; it is **not** a
  pre-mutation veto. Cancellation still cannot undo type, life, position
  or AI changes that have already happened. A true pre-mutation policy is a
  separate deliberate contract change.
- Strike preserves the original six-argument CLR signature through an
  overload and adds the shipped optional caller Entity parameter. Native
  source call sites Player.ApplyDamageToNPC, Player.ProcessHitAgainstNPC
  and Projectile.Damage_PVE_Inner pass their actual caller object.
  StrikeNPCNoInteraction continues with no caller. The independent 030–033
  build deliberately leaves MessageBuffer unchanged; the networking-owned
  034 group carries that separate call-site change. A caller object is
  observational context, **not** proof of the identity or authorization of
  an attacker.
- Completed strike notification happens only after successful native
  StrikeNPC_Inner and its existing finally cleanup. Zero/early returns do
  not notify; exceptions do not become successful completion. Source-aware
  handlers run before legacy handlers; one throwing observer does not
  suppress other observers or alter the damage already returned.
- Loot preserves both Before and After event phases, mutable source/fields,
  item index and cancellation semantics. The After phase rereads the current
  multicast subscription. It intentionally keeps its argument object across
  the native creation call, even if there are no Before subscribers: a
  handler may be installed during that call. On cancel it returns the
  legacy mutable item index (default 0), and does not synthesize an After
  event. BossBag preserves its separate -1 cancellation result, early
  return before native instancing, and legacy original source argument.

### Source compatibility, not complete binary ABI

The ordinary C# `HookEvents.HookDelegate<TSender,TArgs>` declaration
is source-compatible with the existing usage. The emitted legacy metadata
type has the nonstandard CLR name `HookEvents.HookDelegate` with two generic
parameters but no arity suffix. Normal C# emits ``HookDelegate`2``; the
existing binary identity is therefore not silently preserved. The source
candidate uses vendor FNA/ReLogic and the assembly name TerrariaServer, not
the current merged TerrariaRuntime ABI. The ordinary source test compiles
against both products; this does not prove legacy compiled plugins or Vega
binaries can be substituted. The independent source candidate is not
distributed as the runtime package.

## Qualification and reproduction

From a fresh local workspace, prepare the pinned source, apply
`001-dedicated-lifecycle.patch` and `002-shared-hook-contracts.patch`,
then run `retarget-net11`. Apply the four NPC groups in numerical order
using the normal SourceSetup `apply` command. Build and verify:

```powershell
dotnet $tool build $workspace
dotnet $tool verify $workspace --lifecycle-hooks
```

Fresh patch replay on Windows x64 compiled with zero errors. Static source
candidate verification retained all 38,832 original public/protected
signatures, reported 39,340 candidate signatures and matched all 94
remaining resource hashes. The only allowed resource removal is the
CoreCLR target's explicit legacy Newtonsoft.Json replacement. The three
dedicated lifecycle hook call-site checks passed. Read-only Cecil
inspection confirmed the three Player/Projectile native callers bind to
the new seven-argument overload; NPC.StrikeNPCNoInteraction remains on
the six-argument overload.

The native test harness uses a disposable copy of a developer-supplied
world, opens only a loopback TCP listener, and executes its assertions on
the actual dedicated game thread in the world-ready callback, then stops
without saving:

```powershell
dotnet run -c Release --project tests/SourceNpcHooksSmoke `
    "-p:CandidateProject=$workspace/candidate/TerrariaServer.csproj" -- `
    <local-test.wld> <existing-local-evidence-directory>

dotnet run -c Release --project tests/SourceNpcHooksSmoke `
    -p:BaselineRuntimeVersion=1.1.11 -- `
    <local-test.wld> <existing-local-evidence-directory>
```

The same source fixture tests passed in the A/B/B/A series (A = currently
published TerrariaRuntime 1.1.11, B = source-built candidate). Assertions
include static return override, captured subscriber snapshots, actual
pre-allocation spawn veto, explicit factory replacement, creation/defaults
ordering, late spawn cancellation and ref index copy, canceled AI,
normal/town transform boundary distinction, native strike damage/result,
generated strike veto and explicit original continuation, observed
player/projectile/null caller context, throwing completion observers, early
zero suppression, native loot mutation, phase re-subscription/cancellation,
boss-bag before-instancing veto and actual death notification.

The native fixture also measures the hot unobserved count dispatch using
the fixed normal single-player return branch solely to isolate hook overhead.
Each measurement executes 2,000,000 calls after warmup, checks the return
checksum and thread-local allocation counter. Two measurements for each
raw/wrapped path per fresh process:

| Process | Raw ns/call (two samples) | Wrapped ns/call (two samples) | B/call |
| --- | --- | --- | --- |
| A1 | 5.72 / 5.65 | 9.26 / 9.55 | 0 |
| B1 | 5.41 / 5.31 | 8.42 / 8.34 | 0 |
| B2 | 7.47 / 5.36 | 11.67 / 11.77 | 0 |
| A2 | 5.75 / 5.56 | 8.93 / 8.90 | 0 |

No allocations occurred in any measured path. Timings vary on the shared
host, especially B2; this supports preserving the allocation-free
no-subscriber path, not a claim of a reliable speedup or full-world TPS gain.

Finally the independently replayed source candidate (all four groups,
without the test-only game thread callback) passed the separate
`SourceSetupLiveSmoke.py`: real world load, two ordinary tbot TCP peers,
reciprocal public chat, save/exit 0, reload/exit-nosave 0, unchanged source
fixture. Local Linux runtime, full Vega ABI, native stock client, full
boss/physics/AI equivalence and 255-player sustained load qualification
remain open. No production runtime or plugin package has been published.
