# Source-first Main and Netplay wrapper qualification

Scope: source-built pinned 1.4.6.1 net11.0 candidate, after 001–034.
No legacy IL rewrite or HookGen step is needed for this group. Existing
HookEmitter and Main-status GPL notices remain in the new hook files.

| Patch | Required Vega-native boundary |
| --- | --- |
| 040-generated-main-tick-hooks.patch | Main.Update, Main.DoUpdate_AutoSave |
| 041-generated-main-input-path-hooks.patch | Main.ReadLineInput, Main.startDedInput, Main.get_worldPathName |
| 042-generated-netplay-pass-hook.patch | Netplay.UpdateServerInMainThread |
| 043-generated-main-status-hook.patch | Main.set_statusText, legacy Hooks.Main.StatusTextChange |

Independent local workspace:
`D:/VegaBuilds/source-main-wrappers-audit`. Fresh ordered patch replay
succeeded; all edited files equal the built candidate after normalizing
Windows CRLF/LF. The source candidate compiled with zero errors.

## Native behavior

Each generated wrapper has the existing source event name, public
field-based arguments, OriginalMethodDelegate and Invoke helper. It
captures one delegate snapshot, skips argument and original-delegate
allocation when unobserved, forwards mutated arguments when continuing,
and supports explicit original invocation or suppressed/overridden
return. Static native sender is null; the Update sender is the real
Main instance. Like the preexisting generated wrappers, subscriber
exceptions propagate. No asynchronous scheduling or new game-thread
authority is introduced.

- Update is still the native protected override required by the unmerged
  vendor base type. The moved public original body preserves the actual
  C# override flow, including the base Update call. The published IL
  runtime publicizes the wrapper itself; that binary accessibility
  difference is intentional here. Vega subscribes rather than calls it.
  Native idle ticks remain idle; do not synthesize an Update event for
  ticks that do not run the original Main.Update.
- DoUpdate_AutoSave preserves scheduler continuation and supports Vega's
  replacement scheduler.
- startDedInput and ReadLineInput preserve native input-thread creation
  and original input parser. A TUI may replace the ReadLineInput return
  with a dequeued command; native calls are not moved to the game thread.
- The world path getter preserves native ActiveWorldFileData.Path and
  supports an explicit original call or return override.
- Netplay.UpdateServerInMainThread remains a pre-original boundary for
  completions. Its existing ServerPacketPass override is **inside** the
  original continuation, ahead of the unchanged native default packet
  pass. The generated event neither bypasses nor duplicates it.
- statusText is remapped from a vanilla static field to a public property
  (also how the shipped runtime implements the status hooks). Local
  source search found no ref/out/address-taking uses. Initialization
  calls the setter at the former field initialization position, matching
  the legacy .cctor call observed with Cecil. The generated set event
  precedes the mutable legacy StatusTextChange event; the latter
  precedes the backing-field store. Canceling the generated continuation
  suppresses both. The no-subscriber original setter returns the input
  unchanged without allocating legacy event arguments. The getter is an
  ordinary property getter: the unused generated get_statusText event
  is outside this group.
- A vanilla signature comparison must recognize only this explicit
  field-to-property change; a missing field elsewhere should not be
  silently accepted. The combined verifier owner integrates that narrow
  allowance. Generic HookDelegate CLR arity identity still differs
  from old generated metadata (see SOURCE-NPC-HOOKS.md).

## Native regression test

`tests/SourceMainHooksSmoke` uses a disposable local WLD copy, native
dedicated server, one ordinary loopback tbot peer and the actual
dedicated input thread. It verifies the initial native status write, the
real startDedInput original, ReadLineInput replacement with a normal
exit-nosave command, authoritative Main.Update sender and thread,
regular and explicit original continuation, exactly one autosave
phase per simulated update, pre-original native packet pass, coexistence
with ServerPacketPass, path return override and unsubscribe snapshot,
legacy/generated setter ordering, mutable status value and suppressed
original. It asserts the input started once and the original source WLD
hash remains unchanged. A 45-second watchdog prevents stuck test
processes.

Build and run in a local development checkout, for example:

```powershell
dotnet run -c Release --project tests/SourceMainHooksSmoke `
  "-p:CandidateProject=$workspace/candidate/TerrariaServer.csproj" -- `
  <local-test.wld> <existing-local-evidence-directory> <local-tbot.exe>
```

The published 1.1.11 baseline's package-only test initially passed the
direct setup assertions, but its first fully connected game tick failed
to load Ionic.Zip.CF (MapHelper type initialization). Its NuGet closure
does not supply that external assembly. The test supports an explicit
developer-supplied vendor reference of the exact strong-name identity
Ionic.Zip.CF version 1.9.1.8; this is an isolated harness dependency
resolution, not a runtime change or a package fix:

```powershell
$env:SOURCE_MAIN_LEGACY_IONIC = "$workspace/references/Ionic.Zip.CF.dll"
dotnet run -c Release --project tests/SourceMainHooksSmoke `
  -p:BaselineRuntimeVersion=1.1.11 -- `
  <local-test.wld> <existing-local-evidence-directory> <local-tbot.exe>
```

With that dependency resolved, fresh native A/B/B/A processes all
completed successfully. They each advanced three actual connected
Main.Update ticks and three native autosave phases, with normal native
packet passes, and shut down with exit code zero. The package-only
baseline failure is not hidden by the test; it remains a separate
dependency qualification issue.

The same native fixture executes 100,000 warm-up writes and 2,000,000
constant-string statusText writes on the authoritative game thread with
all status subscribers detached:

| Process | Status setter ns/call | Allocated B/call | Native smoke |
| --- | ---: | ---: | --- |
| A1 published 1.1.11 | 9.58 | 24 | PASS |
| B1 source-built | 3.02 | 0 | PASS |
| B2 source-built | 2.96 | 0 | PASS |
| A2 published 1.1.11 | 9.85 | 24 | PASS |

Evidence is in the local workspace's `abba-{1-baseline,2-source,3-source,4-baseline}.log`.
This establishes a zero-allocation unobserved status setter and local
dispatch improvement, **not** an aggregate TPS or CPU claim. No full
Vega integration, Linux runtime qualification, 255-player load or
legacy binary ABI compatibility is asserted by this group.
