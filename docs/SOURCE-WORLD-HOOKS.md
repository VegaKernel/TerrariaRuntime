# Source-generated WorldGen and Projectile hooks

This qualification extends the combined server-only net11 source candidate
through patch 034. It addresses the seven generated hook rows in
[SOURCE-VEGA-ABI-GAPS.md](SOURCE-VEGA-ABI-GAPS.md) assigned to WorldGen and
Projectile. No production IL patch, native gameplay algorithm, network
packet handler, default transport, CLI or verifier is changed.

## Source patch groups

| Group | Existing native methods and continuations |
|---|---|
| 060-worldgen-generation-hooks | WorldGen.GenerateWorld, nextCount, StartHardmode |
| 061-worldgen-tile-hooks | WorldGen.TileFrame, KillTile, WaterCheck |
| 062-projectile-powder-hook | Projectile.Damage_TryUsingPowders |

Each group independently passes context checking against the same original
combined source baseline; applying all three through the existing checked
SourceSetup CLI and compiling together succeeds. Only minimal source
signature/continuation edits and authored wrapper code are exported, not
the generated original Terraria source tree.

For every existing method the original body is retained as the public
`terraria_runtime_hook_<method>` continuation. The public entry point
reads a single subscriber snapshot and invokes that body directly if no
listener exists. Subscribed static hooks use
`EventHandler<...EventArgs>` with a null sender; the projectile instance
hook uses the existing source `HookEvents.HookDelegate<Projectile,...>`.
Each args type exposes the exact original parameter names, types and
mutable fields, `ContinueExecution=true`, and its typed
`OriginalMethodDelegate`. GenerateWorld also exposes the bool
`HookReturnValue`. Changed fields are used for automatic continuation;
cancellation skips the native method, or returns the explicit hook value.
A listener may call the provided original delegate and cancel automatic
continuation. Handler exceptions and synchronous order are not changed.

The source candidate's original private projectile method becomes public
to match the existing generated runtime API. Native recursion and cross
calls still go through their public hook boundaries: the nextCount
continuation retains all four original recursive nextCount calls, just as
the IL-generated runtime does. This is **not** a new cave count algorithm
or a guarantee of stack safety for every world seed; Vega's optional
iterative replacement remains separate.

## Contract and allocation qualification

`tests/SourceSetupWorldHookProbe verify <legacyRuntime.dll>` compares the
source-built assembly directly to the actual local legacy runtime with
Cecil. It verifies all seven corresponding events, args fields, typed
original delegates, public Invoke methods, native signatures, visibility,
parameter names and optional defaults. The existing legacy HookDelegate
generic-name spelling and redundant null constants on non-optional
cloned parameters are normalized for C# source compatibility; no claim
of binary metadata identity is made.

For every wrapper it verifies the compiled no-subscriber IL branch:
direct event-field read, native continuation and return before any
event-args allocation, delegate construction or boxing. Real warmed-up
no-op native calls exercise nextCount, StartHardmode, TileFrame,
KillTile and Damage_TryUsingPowders; the expensive GenerateWorld and
WaterCheck native bodies are **not** claimed allocation-free. Only their
unsubscribed wrapper path is audited.

## Actual native generation, save, reload

Local Windows 10 x64, .NET SDK 11.0.100. Independent copy of the combined
source runtime, not installed into Vega. Both scheduling experiments
disabled. Native small world generation, seed `31415926`, through the
actual dedicated server startup path. The test subscribes to generation
and liquid hooks, calls each original explicitly once and suppresses
automatic continuation; observes the first natural cave-count, tile
frame and tile break callbacks and unsubscribes before further hot
generation work.

At the real ready callback it uses only ordinary valid native game API
calls on the disposable world:

- GenerateWorld cancellation and false return override without starting
  a second generation; StartHardmode cancellation leaves the original
  world mode unchanged.
- nextCount cancellation and mutated valid coordinates demonstrably
  affect the native count result. The original recursive behavior is
  retained, not replaced.
- TileFrame receives the actual coordinates, invokes explicit continuation
  with the modified noBreak flag, and does not automatically continue again.
- KillTile cancellation leaves the original ordinary terrain intact;
  mutating the target coordinates and continuing removes the selected
  neighboring ordinary dirt/stone tile (separated from the original
  target, no items dropped). The native WLD save and reload preserve that
  removal.
- The real projectile wrapper sends the expected instance and Rectangle
  to the hook and accepts explicit continuation. The fixture uses a
  normal arrow (not an actual powder transformation); no NPC state is
  changed.
- After unsubscribing, 100,000 rounds of five ordinary native no-op calls
  allocate zero managed bytes on the game thread. The temporary count
  limit and hardmode no-op test state are restored before running the
  live server. No actual hardmode transition is attempted.

| Check | Small-world generation and save | Native WLD reload |
|---|---:|---:|
| Natural GenerateWorld callbacks | 1, bool success | 0 |
| Natural nextCount / TileFrame / KillTile observed | 1 / 1 / 1 | 0 / 0 / 0 |
| Natural WaterCheck callbacks / explicit originals | 24 / 24 | 2 / 2 |
| Real ready callback behavior assertions | PASS | PASS |
| Unsubscribed native no-op calls | 500,000 | 500,000 |
| Measured current-thread allocated bytes | 0 | 0 |
| Selected removed terrain saved and reloaded | save PASS | persisted PASS |
| Native stopping callback and process exit | PASS | PASS |

The original native server generated a 2,996,630-byte small WLD and the
probe reloaded it successfully; the reload was stopped without saving
and its file hash remained identical. A further ordinary SourceSetupLiveSmoke
using a copy of the generated world passed two independent local tbot
joins, reciprocal public chat, save and reload. No invalid packets or
adversarial network inputs were sent.

Build and source verifier on the detached combined 060–062 workspace:
0 errors, 744 existing source/framework warnings, all 38,832 original
public/protected signatures retained (39,753 candidate total), all 94
expected embedded resources unchanged, lifecycle checks PASS.
The independent hook probe builds without warnings. All seven direct
signature/branch checks passed.

## Reproduction

Use a local developer-owned combined net11 workspace through patch 034,
with the pinned official dedicated server and existing source setup tool:

```powershell
dotnet $tool apply $workspace src/TerrariaRuntime.SourceSetup/patches/060-worldgen-generation-hooks.patch
dotnet $tool apply $workspace src/TerrariaRuntime.SourceSetup/patches/061-worldgen-tile-hooks.patch
dotnet $tool apply $workspace src/TerrariaRuntime.SourceSetup/patches/062-projectile-powder-hook.patch
dotnet $tool build $workspace
dotnet $tool verify $workspace --lifecycle-hooks

$bin = "$workspace/build-net11/bin/TerrariaServer/release"
dotnet build tests/SourceSetupWorldHookProbe -c Release "-p:SourceCandidateDirectory=$bin"
$probe = "tests/SourceSetupWorldHookProbe/bin/Release/net11.0/SourceSetupWorldHookProbe.dll"
dotnet $probe verify $LegacyRuntimeDll

$env:TERRARIARUNTIME_FASTPARALLEL_WAIT = '0'
$env:TERRARIARUNTIME_DEDICATED_TICK_PACING = '0'
python tests/SourceSetupWorldHookSmoke.py --probe $probe --output $NewLocalEvidence --seed 31415926
```

Local-only artifacts and reports:
`D:/VegaBuilds/source-world-hooks-20261202`.

Candidate TerrariaServer.dll SHA256:
`59AA2B3ED2BD52EBA373AE10531CB659E8CEB71345F564DEC410E441B559C781`.
Legacy TerrariaRuntime.dll used for the signature census:
`6B1FE400F791C89899ADD91588CEF54A1717A70CFB1B260C866EFF303FD23343`.

Remaining gates include actual hardmode transformation, actual powder
gameplay, more seeds/world sizes and Linux-native runtime tests, combined
source ABI compatibility with Vega and performance under sustained loads.
These seven source hooks do not establish complete world-image, world-edit
or full Vega replacement parity.
