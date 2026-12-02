# Source-first host integration (2026-12-02)

The source candidate is built from locally obtained, hash-pinned Terraria
1.4.6.1 server inputs. These patches are an **experimental** replacement path
for specific IL transformations, not a replacement for the published
TerrariaRuntime package. No decompiled game sources, assemblies or assets are
distributed by this pipeline.

## Ordered build

```powershell
dotnet build src/TerrariaRuntime.SourceSetup -c Release
$tool = "src/TerrariaRuntime.SourceSetup/bin/Release/net11.0/TerrariaRuntime.SourceSetup.dll"
dotnet $tool assemble $server $workspace src/TerrariaRuntime.SourceSetup/patches
dotnet $tool verify $workspace --vega-hooks
```

`assemble` requires a fresh workspace. It checks the patch files before
preparation, decompiles the official server, applies the baseline groups,
retargets to .NET 11, applies the remaining groups, compiles, and verifies
resources, original signatures and actual native hook call sites. It neither
changes the production patcher nor writes to Vega's deployment directory.

For manual application, the explicit dependency order is:

| Stage | Groups | Native boundary |
| --- | --- | --- |
| Before retargeting | 001, 002 | Ready/tick/stopping; shared hook enums |
| Before retargeting | 003 | Listener replacement, packet pass, admission, slot activation/reset, UUID, world entry |
| Before retargeting | 004, 005 | Incoming data, per-pass frame budget, section writer, NPC-hit and projectile observations |
| Before retargeting | 007, 008, 011, 012 | SendData before/after routing, player announcements, world save outcome, exact-size local save buffer and console commands |
| After retargeting | 006, 009 | Local serialization stream, legacy/fast/read-only delivery hooks, synchronous borrowed packets, generated SendData/SendPacket hooks |
| After retargeting | 010, 020, 021 | Opt-in WLD RLE, dedicated tick pacing, FastParallel waiting |
| After retargeting | 030–034 | NPC generated hooks, lifecycle, source-aware strike, loot and native network caller |
| After retargeting | 040–043 | Main update, autosave, input/status/path and Netplay packet pass |
| After retargeting | 050 | WorldFile load/save and section continuations |
| After retargeting | 060–062 | Native world-generation, tile and projectile wrappers |

Keep source patches small and context-checked. The explicit order, rather than
lexicographic application of every file, matters because the send and NPC
groups extend earlier boundaries. RLE, dedicated tick pacing and FastParallel
behavior remain opt-in by environment flags. See [WLD measurements](SOURCE-WLD-RLE-EXPERIMENT.md)
and [scheduling measurements](SOURCE-SCHEDULING.md).

## Native boundaries and ownership

- Connection metadata is owned by each RemoteClient. Closing observes the old
  metadata/socket; closed observes cleared metadata and a free slot.
  World-data and world-entry observers run at the actual initial state
  transitions, not every repeated sync.
- Frame allowance is counted after a normal complete frame. A pending complete
  frame keeps the buffer scheduled for a later packet pass. The default
  frame-budget callback is absent, retaining the vanilla loop.
- SendData has a local serialization stream; read-only delivery observers
  receive a span scoped to a synchronous callback. Legacy mutable observers,
  unsupported sockets and observed generated SendPacket hooks use an owned
  exact-length array. A borrowed-capable socket must copy synchronously and
  cannot retain the original span. The server write callback is cached on
  its actual RemoteClient, not reused across client objects.
- The source send path intentionally retains vanilla's serialization lock.
  Removing it is an independent concurrency decision; source compilation is
  not sufficient evidence that all shared serialization state is safe.
- In 1.4.6.1 native join/leave announcements are in SyncConnectedPlayer and
  SyncDisconnectedPlayer, not SyncOnePlayer. The previous IL patch's anchor
  no longer matched that layout. The source patch uses the real methods;
  this is a deliberate correction, not a claim of identical old behavior.
- Save completion reports the result after the actual native write,
  validation and backup/rollback handling. The stream optimization uses
  exact byte count for local writes and retains the old cloud-array path.

## Qualification and remaining gates

The clean source build retains 38,831 of the 38,832 original public/protected
signatures, with one explicit and verified field-to-property change
(`Main.statusText`, matching the production patch). Resource verification preserves 95/95 on the net48 host subset
and 94/94 on net11 with the explicitly permitted serializer replacement.
The net11 combined hooks, NPC groups and optimization groups compile with
zero errors. The combined live smoke with all three experimental flags
enabled used two independent ordinary TCP bots; both joined, exchanged
public chat, disconnected, and passed the native hook trace including
listener, admission, receive, UUID, initial world-data and entry, generated
and borrowed sends, announcements, closing/closed, console interception
and successful save.
The saved world was reopened successfully. The native exact-size save-buffer
probe also passed.

```powershell
$candidate = Join-Path $workspace "build-net11/bin/TerrariaServer/release/TerrariaServer.dll"
dotnet build tests/SourceHostHookProbe -c Release "-p:CandidateAssembly=$candidate"
python tests/SourceSetupLiveSmoke.py $workspace $world --bot $bot --host-probe tests/SourceHostHookProbe/bin/Release/net11.0/SourceHostHookProbe.dll
dotnet run --project tests/WorldSaveBufferSmoke -c Release "-p:RuntimeAssemblyPath=$candidate"
dotnet $tool compare-hooks $workspace $oldPatchedRuntime
```

The report compares exact Cecil signature strings. The combined candidate
currently matches 433/624 public/protected signatures in the
`TerrariaRuntime` namespace and 411/40,216 in the legacy generated
`HookEvents` namespace. This is a conservative inventory, not a behavioral
coverage percentage: the legacy generator used a nonconventional generic
delegate metadata name; a normal source declaration changes those exact
signature strings. The generated namespace also covers many native methods
not used by Vega. The actual Vega direct generated-hook set is now
**25/25**: the verifier checks both event declarations and native callback
sites. See [the original usage audit](SOURCE-VEGA-ABI-GAPS.md).
Assembly identity and missing signatures still prohibit a binary replacement,
and a complete Vega integration test is still pending.

The major unresolved migration gates are the native tile provider
(`ITile`/collection contracts and reference semantics), the eleven separate
`On.Terraria` detour entrypoints used by Vega and native member accessibility,
dependency/assembly identity, generation/load/save and gameplay equivalence
at scale. Full independent same-process scene physics is not provided by
these hook additions. Source-only scheduling and RLE experiments have
separate A/B evidence; there is no demonstrated 255-client performance
advantage of this complete source candidate over production.

The [optional concrete tile provider pilot](SOURCE-NATIVE-PROVIDER-PILOT.md)
tests a narrower source-level provider design. It is deliberately outside
the assembled profile and does not yet qualify Vega against that design.

**Later qualification:** `assemble-vega` adds that provider and 080–086,
with all eleven direct continuation entrypoints and actual Vega build/live
tests. See [source Vega integration](SOURCE-VEGA-INTEGRATION.md).

Until those gates pass, retain the IL pipeline and Paged runtime as the
production default.
