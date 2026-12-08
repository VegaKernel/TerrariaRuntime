# Experimental server-only source setup (2026-12-02)

The current source setup targets Terraria 1.4.6.2. The qualification results
below identify the server version used for each run.

The 2.0.0-rc.1 source SoA package has since been published. The latest local
SoA profile also removes external FNA/ReLogic/Windows Forms dependencies and
adds explicit world collision boundaries; see
[headless source qualification](SOURCE-HEADLESS-AND-WORLD-COLLISION.md).
Patch 114 adds default-on [targeted native JIT preparation](SOURCE-EMBEDDED-WORLD-HOST.md#targeted-jit-preparation-patch-114)
to both ordinary and hosted SoA profiles before player admission.
Patch 115 replaces client-authored custom combat/death text with a native
default reason before the damage/death handler and its broadcast. Ordinary
reasons and server-authored custom text are unchanged. The source verifier and
typed native readiness test check the boundary in the SoA package profile.
The flat/vendor-library profiles described below remain comparison baselines.

## Scope and status

This is an independent, source-first development path inspired by tModLoader 1.4.5
[Setup.Core and Setup.CLI](https://github.com/tModLoader/tModLoader/tree/1.4.5/setup)
and its [server-only decompilation fix](https://github.com/tModLoader/tModLoader/commit/7a9389432d9c5124f7cc7937bfa42ecae67face4).
The source review used upstream commit `46ee7bfc25d5bd8b6b3a282a6ca5bd5c8248501e`.
tModLoader's setup combines client/server source, independent ReLogic decompilation,
patch/diff tasks and the project generator; distribution/metadata/next steps
specific to tModLoader mods are intentionally not part of this experiment. No
tModLoader implementation or encrypted client resources are copied. Existing
TerrariaRuntime hook definitions and the repository license remain applicable.
ILSpy is a pinned NuGet development dependency, not a server dependency.

**Implemented and locally verified:** official 1.4.6.1 dedicated-server binary
to server-only source, context-checked source patch, Roslyn build, and resource and
public API verification. Dedicated lifecycle, listener/connection, native
receive/send, entity observation and save-completion hooks compile as ordinary C#.
The resulting native call sites invoke them directly, without IL rewriting.
See [source host hooks](SOURCE-HOST-HOOKS.md) for the ordered groups and their
qualification limits.

**Additional opt-in milestone:** the same server source can now be retargeted
to CoreCLR net11.0, built without IL rewriting, and run as a dedicated TCP
server. A local Windows experiment passed world load, two ordinary tbot
connections, reciprocal public chat, save, clean shutdown and reload. See the
separate CoreCLR qualification below.

**Not yet a TerrariaRuntime replacement:** the original reference target
remains net48 with the vendor Mono/FNA ABI. The experimental CoreCLR target
still uses some original FNA/ReLogic/social libraries and is not a drop-in
replacement for the published TerrariaRuntime ABI. The optional
[`assemble-vega` integration profile](SOURCE-VEGA-INTEGRATION.md) now builds
and runs the actual Vega.Server, including its required native continuations,
cache and interprocess session handoff. The production default still uses
the existing Windows-origin patcher. The source candidate is not published.
The experimental [`assemble-vega-soa` profile](SOURCE-SOA-NATIVE-MIGRATION.md)
builds the real data-oriented native server in one command, with independent
world ownership and strict `verify --vega-soa` layout/hook checks. It requires
the matching explicit Vega SoA build option; it is not the production default.
Compilability and API matching do not prove gameplay equivalence. `TerrariaRuntime.SourceSetup`
itself runs on .NET 11.

## Reproduce locally

Obtain the official [Terraria 1.4.6.2 dedicated-server archive](https://terraria.org/api/download/pc-dedicated-server/terraria-server-1462.zip).
Extract it locally and retain the Linux server directory including its managed
reference assemblies. The CLI verifies the exact Linux server SHA-256
(`669088427736C62FA8162B010584E3D09A00C8A0D1DDBC70B7EFF2094FC2AF97`)
and the external reference assembly hashes. It does not need the game client,
Steam, credentials, an XNA installation, or an installed Mono runtime merely to
build the source. Uses .NET SDK 11.0.100, ILSpy 9.1.0.7988, and Git for patching.

Run these commands from the TerrariaRuntime repository root (PowerShell
example; Linux uses the same CLI commands and paths):

```powershell
dotnet build src/TerrariaRuntime.SourceSetup -c Release
$tool = "src/TerrariaRuntime.SourceSetup/bin/Release/net11.0/TerrariaRuntime.SourceSetup.dll"
$server = "src/terraria-server-1462/1462/Linux/TerrariaServer.exe"
$workspace = "artifacts/source-setup/local-1462"
dotnet $tool assemble $server $workspace src/TerrariaRuntime.SourceSetup/patches
dotnet $tool verify $workspace --vega-hooks
```

Use a fresh workspace, including an external disk if desired. The tool does
not erase previous workspaces. It creates a local ignore file that excludes
all generated material, copies the pinned input, extracts references by their
assembly metadata, decompiles only the server, and creates separate baseline
and editable source trees. The baseline includes two tightly scoped fixes for
pinned decompiler output (an otherwise invalid reference cast in the dead
client branch, and an inline out-variable typing artefact); the compiler
requires both corrections. The SDK project uses explicit local references (and a pinned Microsoft .NET Framework net48 reference package solely for cross-host MSBuild target resolution),
LF text, deterministic compilation, and the original resource logical names
(without splitting language resources into satellite assemblies).

Editable source is in `candidate/` and the assembled local CoreCLR candidate
is under `build-net11/bin/TerrariaServer/release/TerrariaServer.dll`.
For isolated experiments, `prepare`, `apply`, `retarget-net11`, `build` and
`verify` remain individually available. Do not copy this
assembly into a Vega installation. For subsequent source changes edit
`candidate/`, then generate a source-only unified patch for review:

```powershell
dotnet $tool diff $workspace "artifacts/source-setup/proposed.patch"
```

The diff command exports changed .cs/.csproj files only, excludes binary
resources and build output, and does not overwrite an existing patch file.
A patch generated against the baseline can be applied to a fresh prepared
workspace. Patch paths are scoped to the candidate tree via an explicit local
Git context: it cannot accidentally discover the repository containing the
ignored workspace. Git checks the patch before application, without fuzzy
replacement. Set `TERRARIARUNTIME_GIT` to an explicit Git executable path if Git
is not on PATH. Paths generated by the CLI use slash separators on every OS.

**Do not commit or upload the generated baseline, candidate, dependencies,
decompiled files, or official binaries.** Only the tool, authored patches
containing minimal contextual code, and its verification/report belong to the
repository. Existing license/copyright metadata from the server is retained.
The independent source-setup CI matrix qualifies Windows and Ubuntu hosts and
does not upload generated files.

## Qualification so far

Local Windows 10 x64, .NET SDK 11.0.100 (official Linux server 1.4.6.1):

| Check | Result |
| --- | --- |
| Server-only C# files | 1,559 |
| First CLI prepare including copying baseline | 40.10 s |
| First candidate build | 7.60 s, 0 errors, 697 warnings from decompiled vanilla source |
| Embedded resource comparison by name and SHA-256 | 95/95, no mismatches |
| Public/protected type, method and field signatures | 38,832/38,832 retained |
| Lifecycle-source patch | Compiles, same 95 resource hashes and all 38,832 original signatures, +11 hook members/types |
| Static verification of ready, tick-completed and stopping call sites | PASS |

A fresh end-to-end smoke also regenerated the same lifecycle patch, applied it to the candidate, and rejected repeated application/nonempty preparation. The second prepare/build took 40.64/8.48 s. The test is a source/ABI qualification, not a performance benchmark. Warnings
remain visible for porting; there is no measured TPS or gameplay advantage
from generating source. Source setup test:

```powershell
./tests/SourceSetupSmoke.ps1 -OfficialServer $server
```

Without an official binary, the smoke still exercises context-checked source
patch generation/application, additions/removals, reapplication failure and
hash rejection. No external server is contacted. Linux-host CI is a
qualification gate, not yet a local runtime test.

## Experimental CoreCLR candidate (net11.0)

When taking the manual route, after applying the baseline patches in the local
workspace, retarget and apply the CoreCLR-specific patches in the documented order
([host hook profile](SOURCE-HOST-HOOKS.md)):

```powershell
dotnet $tool retarget-net11 $workspace
dotnet $tool apply $workspace src/TerrariaRuntime.SourceSetup/patches/006-server-send-hooks-net11.patch
dotnet $tool apply $workspace src/TerrariaRuntime.SourceSetup/patches/009-generated-send-hooks-net11.patch
dotnet $tool build $workspace
dotnet $tool verify $workspace --host-hooks
```

This command edits only the local `candidate/` project and source. It refuses
repeated retargeting, overwriting a compatibility directory, or unexpected
source replacement contexts. The original net48 baseline is unchanged, and
net11 build output is isolated in
`build-net11/bin/TerrariaServer/release/TerrariaServer.dll`.
The current net48 compiler/patch smoke also accepts `-Net11Candidate` to
exercise both targets. Independent Windows/Ubuntu CI compiles and verifies
both; the Ubuntu runtime tests remain pending.

The port is intentionally narrow:

- Use normal SDK framework references rather than the original Mono desktop
  framework assemblies; retain the pinned vendor FNA, ReLogic and other
  managed libraries as local references where still needed.
- Reuse the repository's existing licensed WinForms compatibility
  definitions only to compile client-only method signatures, without their
  IL relinking script. The client window dispatcher is explicitly
  unsupported and throws if executed. No server-side gameplay code is
  replaced by fake methods.
- Use pinned System.Drawing.Common, System.Configuration.ConfigurationManager
  and System.IO.Packaging compatibility packages (11.0.0). Newtonsoft.Json
  13.0.4 replaces the old embedded serializer: the old version failed to load
  localization on CoreCLR. The verifier explicitly permits only that one
  obsolete embedded DLL resource to be omitted and checks the new target
  framework as well as every remaining resource hash.
- Use the existing quick-load branch for a dedicated server: eagerly
  reflecting/JIT-compiling every client-only method on a background thread
  attempted to load the old RailSDK binary, which fails on Windows CoreCLR.
  Do not silently catch or suppress game-loop exceptions. Broadcast worker
  cancellation uses cooperative termination and a join instead of
  unsupported Thread.Abort. Both changes are made in C# source.
- TCP-only qualification uses the existing `-nogns` and `-noupnp` switches.
  The optional GNS native transport requires platform-specific binaries; it
  is not replaced with a stub or silently advertised as supported.

Observed on Windows x64, .NET SDK 11.0.100, after a fresh prepare plus the
lifecycle source patch:

| Check | Result |
| --- | --- |
| CoreCLR compile | 0 errors, 742 warnings (vanilla obsolete APIs, desktop-only paths, etc.) |
| Resource comparison | 94/94 after the explicit legacy serializer removal, no changed game resources |
| Original public/protected signatures | all 38,832 retained (39,086 candidate signatures including compatibility definitions) |
| Ready, tick-completed and stopping source hook call sites | PASS |
| Real dedicated world load | PASS (copy of a local 1.4.6.1 test world) |
| Two ordinary tbot TCP sessions and reciprocal public chat | PASS |
| Console exit and native save | PASS, exit 0, saved world SHA-256 changed |
| Reload that saved world and exit-nosave | PASS, exit 0 |

Local-only runtime qualification, using a disposable copy of a supplied
world and optionally the existing tbot client executable:

```powershell
python tests/SourceSetupLiveSmoke.py $workspace <local-test.wld> --bot <tbot-executable>
```

The script binds the TCP listener to loopback, uses a test-only password,
allocates a local temporary evidence directory, checks public chat between
the two clients, exits/saves, reopens the saved copy and checks that the
original fixture remains byte-identical. The observed Linux-origin
ReLogic console input uses UTF-8 on this Windows CoreCLR run; native GNS and
LAN/platform behavior remain separate qualification tasks. It neither
redistributes a fixture world nor uploads logs or binaries. The optional bot
argument can be omitted for a world-only smoke.

Remaining blockers for a production source-only TerrariaRuntime build:
remove or fully isolate the incompatible optional RailSDK/WeGame client
dependency, qualify ReLogic OS services and FNA math against the existing
server ABI (an old transitive desktop library is still present locally),
replace remaining obsolete server-reachable framework APIs rather than
ignoring their warnings, port the complete runtime hook and provider
contracts (not merely their names), and run platform-native Linux/Windows
simulation, network, persistence and plugin tests. Full Vega compatibility,
WLD equivalence beyond this save/reload sample, GNS and Steam paths,
Level-1 isolation, and load performance have not been established.

## Source-first migration gates

1. Keep the original IL patcher unchanged. Establish an equivalent
   `.NET 11` server source baseline: separate ReLogic generation, library
   relinking/shim changes, graphics/client-only code isolation, explicit SDK
   references, headless startup and native publish layout. TCP startup,
   ordinary chat and WLD save/reload have passed in the opt-in CoreCLR
   candidate above, but the vendor dependency and platform ABI migration is
   still incomplete; no silent substitution.
2. Move small, cohesive hooks to source, starting with the dedicated
   lifecycle hooks here. Map each existing patch/hook and its cancellation,
   exception, threading and ordering semantics to the new source path.
   Compare public TerrariaRuntime/Hooks ABI, startup, native world
   generation/load/save, wire packets, objects and gameplay behavior.
   Retain IL for unported boundaries; no runtime plugin API change.
3. Qualify the `.NET 11` build with Vega regression tests and actual stock
   clients, then run ABBA gameplay benchmarks on the same world/clients/SDK
   and same server configuration. Remove IL patches only when each
   corresponding source patch is independently equivalent and tested.

## Tile storage and WLD audit

tModLoader's [data-oriented tile design](https://github.com/tModLoader/tModLoader/pull/2047)
replaces each heap Tile with a readonly coordinate/index descriptor, and
stores independently typed arrays for tile type, wall type, liquid, packed
state and visibility. It returns ref access to component values; component
arrays are pinned and managed statically. The index is not a detached value
snapshot. That design avoids per-tile wrapper allocation and whole-tile
copies, but changes what assignment, null, copy and retained references mean.
Review `Tilemap.cs`, `Tile.TML.cs`, `TileData.cs` and `TileData.Default.cs` at
the pinned upstream commit. In particular, do not transplant static component
arrays into multi-provider or multiple-world contexts without explicit storage
ownership and lifetime guarantees.

The current TerrariaRuntime relinks the native object grid to
`ICollection<ITile>` and makes properties accessible for provider substitution.
Vega currently uses the paged **native-reference** provider (64 by 64 pages,
preserving native object identity). Original 1.4.6.1 uses detached Tile
clones, null cells, assignment of existing object references and escaping
tile references. In the previous structural experiment the native IL audit
found 13,370 tile-indexer reads, 376 assignments, 493 tile-bearing method
signatures and 80 fields including generated hook arguments. See
[Vega's archived experiment](https://github.com/VegaKernel/Vega/blob/general-devel/docs/native-tile-data.md)
and [paged storage rationale](https://github.com/VegaKernel/Vega/blob/general-devel/docs/paged-native-tiles.md).
A descriptor conversion is a source/method-semantics migration, not a new
provider hidden behind ITile. Replacing every ITile access with a boxed
descriptor would recreate the previous allocation and dispatch problem.
Do not reintroduce the archived hybrid.

In the 1 December balanced 255-peer native comparison, the final hybrid
Data14 implementation saved roughly 16%, 22% and 27% private memory on
small, medium and large worlds, but busy tick p99 increased from
17.34/19.52/21.97 ms (Paged) to 18.92/20.67/24.61 ms (Data14), and
WLD tile-section encoding slowed from 121/233/407 ms to 169/363/622 ms.
The source-first SoA idea is not the same implementation; it needs its own
measurements. Those historical regressions exclude switching the default
before qualification.

The upstream [WorldFile.cs.patch](https://github.com/tModLoader/tModLoader/blob/1.4.5/patches/tModLoader/Terraria/IO/WorldFile.cs.patch)
changes the repeated tile decode run to copy the five core SoA components
directly. Native 1.4.6.1 already uses RLE and `Tile.CopyFrom` for repeated
tiles, which copies native fields. The upstream improvement depends on the
new SoA layout and bypassing optional mod components; it is not an isolated
optimization for the current reference provider. Never bypass custom
provider behavior or omit liquid, actuator/wire, coating/invisibility and
frame data to gain throughput. Other upstream world patches primarily address
mod-owned content and sidecar persistence; retain the vanilla .wld format
and canonical native state. The existing exact-buffer save smoke remains a
separate qualified optimization.

Proposed source-first SoA gate after .NET 11 ABI parity: index ownership,
independent detached snapshots, null/assignment/clone semantics with source
call-site adaptation, scoped direct ref access, explicit provider boundary,
exact-byte WLD and tile section tests including RLE, generation, wiring,
liquid, collisions and world editing. Compare SoA with Paged on small/medium/
large disposable worlds and 255 peers, measuring CPU, p99/p99.9, tick deadline
misses, GC, memory, world loading/saving. No SoA or WLD hot-path change is
enabled in the production runtime. The separate opt-in
[WLD RLE experiment](SOURCE-WLD-RLE-EXPERIMENT.md) has now qualified a bounded
source-only decode improvement without changing the storage provider.

## Level-1 sandbox boundaries

Source-first patching helps make these boundaries explicit but does not imply
full independent simulation in one process. In Vega today
`SceneVisibilityRuntime` owns per-session visibility/layer assignments;
`NativeSceneVisibilityHooks` filters several native SendData player/NPC/
projectile packets; `SceneEntityInteractionAuthorityPolicy` resolves some
inbound entity references. `TerrariaSceneRenderSink` composes tile overlays,
tile-square packets and virtual signs; managed chest GUI and other scene
policies constrain interactions. These are a good basis for presentation
and scene-level isolation, not evidence that all simulation is isolated.

For real Level-1 scenes add and verify the following exact server boundaries:

- Per-recipient native section/tile-square serialization using the same
  session/layer revision for initial join sections, updates, and refresh.
  Never replace global Main.tile for one viewer. Continue to use one
  authoritative physical world; render overlays from immutable projections.
- Canonical recipient routing for ordinary and direct raw/borrowed sends.
  Visibility changes issue remove/resync transitions for an observer; joins,
  disconnects, slot reuse and scene changes invalidate visibility state.
  Include player metadata/equipment, NPCs, projectiles, item drops, chest and
  sign data, and associated world-object identities, not just movement fanout.
- Matching authoritative inbound interaction checks for tiles, chest/sign
  identity, inventory transfers, NPC talk/shop/strike, player/PvP and
  projectile targeting. Use the exact player session generation throughout;
  hidden or stale objects cannot be used by an observer.
- If scenes are expected to have independent NPC AI, item/projectile physics,
  collision, wiring/liquid or disjoint state at identical coordinates, native
  entity targeting, collision/query and mutation boundaries must also respect
  scene identity on the game thread. Plain per-client rendering cannot provide
  that guarantee. Until the complete semantic boundary passes isolation and
  gameplay tests, keep physically independent worlds in Level-2 processes.

The source-first hook path is designed to make such boundaries easier to
review and port at a future game update. See Vega docs/level1-player-visibility.md for the implemented player hide/reveal delivery boundary. This is a boundary audit and a
staged implementation plan, not a claim that Level-1 sandbox isolation is
complete.

## Server-owned player actors (patches 116–119)

The source SoA profile reserves actor slots independently of RemoteClient
state, using the same short slot-claim gate as native connection acceptance.
The game thread alone creates, controls and removes actors; the dedicated
loop continues normal world simulation when actors exist without real clients.
Player synchronization includes native actors, while targeted socket sends to
actor slots are skipped. `SourcePackageSmoke.ps1` includes an isolated actor
probe for native movement, slot exclusion and retirement.

Patch 119 adds the bounded dedicated actor item-use boundary. It uses native
item timings, hitboxes, NPC damage resolution and ammo consumption for
qualified basic broadswords, bows with wooden arrows, and simple guns with
musket balls. The native projectile association is generation-bound to its
actor and removed before slot reuse. Actor GodMode is also owned and retired
by this boundary, not by a UI or plugin. The diagnostic probe verifies
movement, jumps, NPC melee/projectile damage, ammo and potion consumption,
native god mode and its retirement. It uses an isolated copied world.

The actor boundary also supports reciprocal server actor duels with native
melee/projectile damage. Duel projectiles retain the exact generation of
the pair; neither bot is made a network PvP participant. The probe verifies
actual damage, neutral actors, stale duel projectiles and slot reuse.

This is not a general client item-use or network PvP implementation. Full pathfinding,
other weapon classes, flight, and graphical client replication still need
separate qualification.


Qualified actor weapons also include the seven simple gem staves and
ordinary fire/frostburn/unholy/jester arrows and silver/tungsten bullets.
The actor resolves native ammo and validates the exact weapon/ammo/projectile
through its game-thread authorization callback immediately before use.
The projectile creation boundary accepts only the actor's current authorized
item-use operation. Gem staves use native mana payment. The native
probe verifies actual damage, mana and ammunition consumption, and denied
selected ammunition without consumption.


Patch 119 additionally supports experimental native server melee sparring
with an exact remote player reference and host-provided current-session
and weapon authorization callbacks. It never consumes a client-reported
damage claim as an actor attack. The native probe checks both directions,
neutral bystanders and revocation using a remote-player fixture, not a
network client. Human projectile PvP and ordinary-client prediction
reconciliation are not qualified.


Patch 119 also qualifies Phoenix Blaster, Shotgun, Boomstick and Tactical
Shotgun with supported bullet ammunition. Scatter fire uses one native
ammo selection/consumption and item-time update per trigger, followed
by native spread and individually authorized projectile creation.
The actor weapon variant probe checks pellet count, single ammo cost
and actual damage. The dedicated-world shutdown probe leaves a native
actor alive and requires its retirement on normal world exit.


Patch 120 suppresses only byte-identical stationary periodic actor
control broadcasts, with a 15-tick heartbeat. Changed state and active
movement retain the original three-tick cadence. Targeted profile
synchronization is not coalesced. Patch 121 binds bot sparring projectiles
to the exact current human-duel generation; retired projectiles cannot
fall back to PvE. Patch 122 adds the three qualified contact minions and
five additional ammunition types; minion damage requires the exact
generation and current authorization, and starting a duel dismisses it.
The integrated source package probe verifies all three through native
simulation, not stock-client qualification.


Patch 123 exposes opt-in aggregate actor update timings through the
TerrariaRuntime-ServerActors EventSource. The unobserved path keeps
native update, controls, and replication at their original cadence
without timestamps. Patch 124 retains the native projectile-cache
scan, simplifies the reset operations, and opens one borrowed packet
scope per PlayerControls broadcast; each recipient still passes
through native send hooks, with independent copies for mutable
hooks. The benchmark's ProfileBots mode is diagnostic only.
