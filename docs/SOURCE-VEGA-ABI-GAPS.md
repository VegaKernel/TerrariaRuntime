# Source runtime: remaining Vega integration contracts

Snapshot: Vega 943f6bbd (working tree, 2026-12-02), published runtime
1.1.11 and local source candidate
`D:/VegaBuilds/source-runtime-combined-6e01ecc8` through patch 034,
including 012 (console). This is a static usage and metadata audit, not
a claim that Vega builds or runs on the candidate. All Vega locations
below are relative to `Vega/src/Vega.Terraria/` unless otherwise stated.

**Subsequent resolution:** the assembled source profile through 062
contains all 25 direct generated hooks listed below. `verify --vega-hooks`
confirms their actual native call sites. The original missing-hook table is
retained as the migration inventory. The subsequent 080–086 groups close
the eleven `On.Terraria` continuation entrypoints, source receive
readiness, and native member-access compile gaps. The `assemble-vega`
profile combines these with 070 and has been built and run with the real
Vega.Server and three-process direct session handoff. See
[source Vega integration](SOURCE-VEGA-INTEGRATION.md). This is still an
opt-in source build, not the old package's binary ABI.

## Required generated source wrappers

Of 25 distinct directly referenced `HookEvents.Terraria.*` methods in
Vega/src, three NPC methods have source counterparts (NewNPC,
GetActivePlayerCount, AI). The remaining 22 are not defined in this
candidate. The table groups by integration responsibility rather than
the number of members in the old generated assembly.

| Priority | Missing generated wrapper(s) | Actual Vega usage / role |
|---|---|---|
| P0 | Main.Update | Threading/TerrariaRuntimeGameThreadDispatcher.cs:123,188 — dispatcher on the authoritative thread; Operations/TerrariaOperationsState.cs:52,75 — sampling; Players/TerrariaPlayerBoundary.cs:70,300 — player updates; Worlds/TerrariaNpcActorService.cs:105,123 and TerrariaWorldClockSynchronizer.cs:25,48. An after-tick notification is not an equivalent replacement for the before-original hook. |
| P0 | Netplay.UpdateServerInMainThread | Networking/NativeTcpTransportHost.cs:90,139 — drain native receive completions at the packet-pass boundary. The candidate's ServerPacketPass property is not the same source contract; integrate intentionally and check phase. |
| P0 | IO.WorldFile.LoadWorld; WorldGen.GenerateWorld | Hooking/NativeLifecycleHooks.cs:34–35,55–61 — lifecycle start and local world setup; Worlds/TerrariaWorldImageService.cs:64,114–125 — alternate load orchestration. |
| P0 | WorldGen.nextCount | TerrariaServerHost.cs:286–288 temporarily installs Worlds/NativeCaveTileCount.cs:10 — iterative cave-count replacement during generation; verify equivalent results on actual generated worlds. |
| P0 | Main.DoUpdate_AutoSave | Worlds/TerrariaWorldMaintenanceService.cs:43,99 — Vega owns one autosave scheduler and suppresses native scheduling. |
| P1 | Main.ReadLineInput; Main.startDedInput; Main.set_statusText | Operations/TerrariaStartupProgress.cs:57–59,67,210,235 — TUI/native input ownership, input readiness and progress; preserve return override and continuation. |
| P1 | WorldGen.StartHardmode | Hooking/NativeWorldDecisionHooks.cs:30,47 — world configuration and plugin's cancellable decision before hardmode. |
| P1 | WorldGen.TileFrame; WorldGen.KillTile | Worlds/TerrariaWorldTileService.Placement.cs:51–74 — temporarily capture framing/breaking effects for world edit operations and undo boundaries. |
| P1 | IO.WorldFile.LoadWorld_Version2, LoadWorldTiles, LoadChests, LoadSigns, LoadNPCs, LoadTileEntities | Worlds/TerrariaWorldImageService.cs:65–70,273–336 — world-image sections and measurements, explicit OriginalMethod continuation, cached tile-stream substitution. |
| P1 | IO.WorldFile.InternalSaveWorld; WorldGen.WaterCheck; Main.get_worldPathName | Worlds/TerrariaWorldImageService.cs:71–73,343–423 — cache/save lifecycle, liquid restoration, alternate world path. These three and the previous row are coupled; do not claim image parity from ordinary WLD load/save. |
| P2 | Projectile.Damage_TryUsingPowders | Players/TerrariaPlayerGodMode.cs:71–79 — optional godmode miss-text visual feedback from the native projectile damage rectangle. |

All priorities are integration order: even feature-specific references
must compile before replacing the package. Static events used by
live code still need native call-site coverage tests; signatures
alone are insufficient.

## Explicit TerrariaRuntime.Hooks contracts

After 012, no directly referenced member in the existing
`TerrariaRuntime.Hooks` families below is absent by source declaration
in this candidate. There may still be behavioral differences.
For example, NPC transform observation is deliberately corrected
(see SOURCE-NPC-HOOKS.md). The relevant groups are:

| Existing direct member(s) | Vega usage |
|---|---|
| Main.CommandProcess | Hooking/NativeConsoleCommandHooks.cs:41,56 — console dispatch (012). |
| Main.DedicatedWorldReady, DedicatedWorldStopping, DedicatedTickCompleted, DedicatedWorldSaveCompleted | Hooking/NativeLifecycleHooks.cs:36–37; NativeGameplayEventHooks.cs:36–37; Operations/TerrariaOperationsState.cs:54 — lifecycle, SDK events and TPS. |
| MessageBuffer.GetData, ServerNpcHit, ServerProjectileSynced, ServerProjectileRemoved | Hooking/NativeGameplayReadinessHooks.cs:23; NativeNpcCombatAuthorityHooks.cs:17–19; NativeGameplayEventHooks.cs:34–35 — receive policy, hit resolution, entity observations. |
| NetMessage.ServerFrameBudget, SendData, SendBytesReadOnly | Hooking/NativeNetworkBudgetHooks.cs:18–20; NativeSceneNetworkHooks.cs:29; NativeMovementInterestHooks.cs:23–24 — budget, projection and send observation. |
| Netplay.ServerTcpListenerFactory, ServerPendingConnectionLimit, ServerConnectionActivated, ServerConnectionClosing, ServerConnectionClosed, ServerPlayerBeforeWorldData, ServerPlayerEnteringWorld, NotifyServerConnectionActivated | Networking/NativeTcpListener.cs:22; Hooking/NativeNetworkBudgetHooks.cs:17; NativeConnectionLifecycleHooks.cs:16–17; NativeSscLifecycleHooks.cs:20–25; Networking/NativeLocalSessionHandoff.cs:159. |
| NPC.Create, Killed, StrikeCompleted, StrikeCompletedWithSource, Transforming, DropLoot | Hooking/NativeGameplayEventHooks.cs:25–33. |

The many other missing legacy TerrariaRuntime members (e.g. Main.StatusTextChange,
MessageBuffer.NameCollision, NPC/Item.MechSpawn, Chest.QuickStack,
Collision.PressurePlate, Wiring.AnnouncementBox, WorldGen.HardmodeTilePlace,
HardmodeTileUpdate, Meteor and Initializers.AchievementInitializerLoad)
are not directly used by Vega/src. Do not treat them as mandatory
current Vega entrypoints solely because they appear in the parity report.

## Separate On.Terraria dependency

The 11 distinct native On entrypoints below are **also absent**; the parity
report's `On: 0/0` is not an assertion of parity. In 1.1.11 they are
generated into a separate `TerrariaRuntime.Hooks.dll` (see
`src/TerrariaRuntime.Patcher/ServerPatchOperations.cs:73–84`), not counted
by inspecting only TerrariaRuntime.dll. Vega consumes them via the
published package. For a source-first target, either supply a supported
source-level equivalent with explicit continuation semantics and port
the adapters, or deliberately qualify a separate detour compatibility
assembly; do not silently drop these subscriptions.

| Priority | On.Terraria entrypoint(s) | Vega usage / role |
|---|---|---|
| P0 | MessageBuffer.GetData | Hooking/NativeGameplayEventHooks.TileChanges.cs:37,64 — native tile-change observation around original handling. |
| P0 | WorldGen.Check3x2 | Hooking/NativeChestPolicyHooks.cs:29,46 — furniture safety policy. |
| P0 | Wiring.TripWire | Hooking/NativeWiringWorkBudget.cs:43,56 — game-thread work budgeting. |
| P1 | NPC.NewNPCInstanceInSlot; Projectile.NewProjectileSetup | Hooking/NativeEntityVisibilityProjection.cs:38–40,64–73 — entity allocation identity and scoped visibility; also NativeGameplayEventHooks.FallingBlocks.cs:27,47. |
| P1 | Projectile.Kill_ExplodeTiles | Hooking/NativeGameplayEventHooks.FallingBlocks.cs:29,73 — landing and tile change observation. |
| P1 | Player.Hurt, Player.ItemCheck_MeleeHitPVP, Projectile.Damage_PVP | Hooking/NativeGameplayEventHooks.PlayerHurt.cs:27–31,62–98 — observed native damage and combat attribution. |
| P1 | Player.KillMe | Hooking/NativeWorldGameplayRules.cs:24,97 — configured death behavior. |
| P1 | GameContent.Bestiary.NPCKillsTracker.RegisterKill | Hooking/NativeGameplayEventHooks.cs:28; NativeGameplayEventHooks.Progression.cs:25 — progression events. |

## P0 non-hook ABI blockers

| Blocker | Evidence / necessary architecture decision |
|---|---|
| Canonical tile provider | Candidate Terraria/Main.cs:1716 still has `Tile[,] tile`; Terraria/Tile.cs:8 has plain Tile, with no ITile implementation, and no source collection-provider contract. Vega Worlds/NativeTileStorageScope.cs:12,35 registers DefaultCollection<ITile>.OnCreateCollection before Main initialization, verifies identity in Complete(); Worlds/PagedNativeTileCollection.cs:1,10,32 implements ICollection<ITile> with Width, Height, indexer and sparse reference pages. Vega/src/Vega.Runtime/RuntimeHost.cs:57,148–155 installs it during world preparation. Worlds/TerrariaWorldTileService.cs:139,271,315,344 and WorldImageTileLoader.cs:182–186,286 additionally depend on the provider and ITile. This is a first-order compile, memory and runtime contract blocker, not a disabled optional plugin hook. Preserve current reference identity/null/copy semantics and one canonical state; source adaptation must replace multidimensional array-specific operations consistently and qualify WLD, generation, image, tile edits and paged performance. No structural TileData reintroduction is implied. |
| Assembly identity | Vega.Terraria.csproj:15–17 directly references TerrariaRuntime 1.1.11 and MonoMod.RuntimeDetour, plus Multiplicity. The existing package contains TerrariaRuntime.dll and TerrariaRuntime.Hooks.dll; candidate TerrariaServer.csproj:3 names TerrariaServer and :215,231 references separate FNA and ReLogic assemblies. Binary type identities, references and packaging cannot be preserved by merely renaming a file. Rebuild Vega against the intended source target, resolve runtime/dependency loading and package contracts, then verify all consumers. |
| HookDelegate metadata and accessibility | Source delegates use normal C# generic arity (CLR name HookDelegate with an arity suffix); legacy generated metadata omits the suffix. NPC.AI is present and source-compatible but its exact ABI differs. Source-native visibility is also not automatically equivalent to legacy publicized members; some targets remain private/internal (e.g. Netplay.UpdateServerInMainThread, Main.DoUpdate_AutoSave, NPC.NewNPCInstanceInSlot). A candidate compile of Vega, not only a vanilla signature verifier, is needed to establish the complete direct-access gap. |

### Counts and boundary of audit

At this snapshot the local report lists 426/624 TerrariaRuntime
signatures and 113/40,216 HookEvents signatures, including the generic
delegate identity mismatch. A missing *signature* is not a missing
*entrypoint*; a single generated wrapper accounts for numerous
members. Most of this tens-of-thousands-signatures surface does not
appear in Vega/src. The source usage inventory above is a practical
minimum to qualify Vega, not a statement about all conceivable
third-party native detour consumers or legacy binary compatibility.
No additional source patches or long tests were performed for this audit.
