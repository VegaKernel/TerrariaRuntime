# Generated WorldFile hooks in the source-built server (2026-12-02)

Patch group `050-generated-world-file-hooks.patch` closes the eight generated
world persistence hooks required by Vega's `TerrariaWorldImageService`:

- `LoadWorld`
- `LoadWorld_Version2`
- `LoadWorldTiles`
- `LoadChests`
- `LoadSigns`
- `LoadNPCs`
- `LoadTileEntities`
- `InternalSaveWorld`

It applies after the combined source profile through group 034, including the
existing save-completion and save-buffer groups. No game source or binary is
committed. The source edit moves each original body under its existing
`terraria_runtime_hook_...` method name and inserts a small C# wrapper; the
body itself, native save ordering, source WLD format, and original native
section-pointer checks are unchanged.

## Compatibility and semantics

The public static `HookEvents.Terraria.IO.WorldFile` events, nested EventArgs
types, mutable fields and typed `OriginalMethodDelegate` signatures match
the published TerrariaRuntime 1.1.11 generated ABI (including public
`Invoke...` methods and native original methods). In particular:

- The wrapper snapshots the subscriber delegate once and calls the original
  native method directly when that snapshot is empty. No event object or
  original delegate is created on that path.
- Observed calls pass a null sender and a real original-body delegate. The
  event args default to `ContinueExecution = true`; subscribers share the
  same event object. Unsubscribing another subscriber affects subsequent
  calls, not the in-progress multicast snapshot.
- The continuation reads the final mutable event fields, so a listener can
  substitute a `BinaryReader`, the tile-importance array or the save flags.
  Cancellation skips the body; for version 2 loading the supplied
  `HookReturnValue` is returned. Calling the original delegate does not
  enter the same wrapper again, but deeper native section calls still raise
  their own hooks. A listener that executes the original itself must set
  `ContinueExecution = false` to avoid repeated execution.
- `InternalSaveWorld` retains the public wrapper/original accessibility of
  the IL-generated runtime. The durable save completion notification remains
  in the original native body, not in the wrapper. A cancelled save does not
  manufacture a successful completion.

This is a source-level ABI qualification of these eight hooks, not evidence
that Vega can yet run unmodified on the source runtime. Other generated and
specialized hooks, including world-path substitution and tile provider
compatibility, remain outside this group.

## Reproducible local verification

After applying group 050 to the net11.0 candidate:

```powershell
dotnet build tests/SourceWorldHooksProbe -c Release `
  -p:CandidateAssembly=<candidate-TerrariaServer.dll>
python tests/SourceWorldHooksSmoke.py <candidate-TerrariaServer.dll> `
  tests/SourceWorldHooksProbe/bin/Release/net11.0/SourceWorldHooksProbe.dll `
  <fixture.wld> --output <local-evidence-directory>
```

The startup-hook probe executes in an ordinary dedicated-server process
with a disposable real WLD. It observes the exact load/save hook order and
single invocation, calls the original version-2 parser on a separate copied
stream, verifies the substituted tile/sign/entity readers actually read
bytes, exercises direct original-body delegation for load/chests/NPCs/save,
and checks cancellation, return override, source-compatible public invokers
and unsubscribe-during-dispatch semantics on the game thread.

Results on the pinned Terraria 1.4.6.1 source candidate:

- Patch replay after group 034: PASS, including byte-identical generated
  patch target files between direct and clean replay.
- net11 source build: 0 errors.
- Local Cecil comparison against the published 1.1.11 assembly: all 91
  selected event, nested field, delegate, public invoker and native
  wrapper/original signature records match.
- Observed real WLD load and save: PASS; exactly one successful native save
  completion between the before and after callbacks.
- Observed reload of that saved WLD: PASS, all expected load callbacks and
  no save callbacks; unobserved reload: PASS as well.
- Original fixture unchanged, saved WLD unchanged by both read-only reloads.

Local-only evidence:
`D:/VegaBuilds/source-world-hooks-replay/source-world-hooks-duhd_nal`.
No bundled original sources or world assets are required by the tracked
test project.
