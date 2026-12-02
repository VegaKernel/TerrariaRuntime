# Source-level concrete tile provider pilot (2026-12-02)

This is a separate optional source patch, **not** an enabled production
provider change. The assembled source candidate still uses the vanilla
rectangular array unless patch 070 is explicitly applied. Existing Vega
continues to use the production IL runtime and its Paged provider.

## Native design

The source audit found one canonical two-dimensional tile grid in
`Main.tile` and ten array-typed aliases/locals across seven other files. The
pilot replaces the grid type with `ICollection<Tile>` and uses the existing
collection-factory pattern, with **concrete Tile references**, rather than
remapping all individual tile calls to `ITile`. No coordinate proxy, boxing,
second canonical state or per-tile virtual-interface dispatch is introduced
by the collection change. The default provider owns one normal rectangular
reference array; a host can provide a different grid at initialization. Its
dimensions are validated, and the canonical grid field is readonly to
prevent unsupported live replacement while references may escape.

This intentionally changes the two vanilla signatures for the grid field
and GenBase getter. It does not claim compatibility with existing
`ICollection<ITile>` consumers; the seven Vega world implementation files
using ITile still require a deliberate source-target adaptation. No
Plugin SDK native structures are exposed by this experiment.

The optional WLD RLE span path is allowed only on the exact built-in
rectangular provider. A subclass or a custom grid does not expose its
private backing storage, and the native indexer + CopyFrom path remains
the fallback. The RLE optimization therefore cannot bypass an overridden
provider or a sparse page boundary.

## Verification

```powershell
# Use a separate already assembled .NET 11 source workspace.
dotnet $tool apply $workspace src/TerrariaRuntime.SourceSetup/patches/070-native-provider-pilot-net11.patch
dotnet $tool build $workspace
dotnet $tool verify $workspace --provider-pilot
$candidate = Join-Path $workspace "build-net11/bin/TerrariaServer/release/TerrariaServer.dll"
dotnet build tests/SourceNativeProviderProbe -c Release "-p:CandidateAssembly=$candidate"
$env:DOTNET_STARTUP_HOOKS = (Resolve-Path tests/SourceNativeProviderProbe/bin/Release/net11.0/SourceNativeProviderProbe.dll).Path
$env:TERRARIARUNTIME_EXPERIMENTAL_RLE_SPAN = "1"
$env:SOURCE_PROVIDER_MODE = "flat"
python tests/SourceSetupLiveSmoke.py $workspace $world --bot $bot
$env:SOURCE_PROVIDER_MODE = "paged"
python tests/SourceSetupLiveSmoke.py $workspace $world --bot $bot
Remove-Item Env:DOTNET_STARTUP_HOOKS
Remove-Item Env:SOURCE_PROVIDER_MODE
```

The startup fixture tests null cells, retained references, aliased cells,
assignment and bounds on both providers before any world initialization.
It then installs a 64x64 sparse reference provider at the native static
construction boundary, tests the provider identity and hashes all nine
native tile fields across the active world on the real game thread.

On two independent small-world flat/paged live comparisons, both ordinary
clients joined and exchanged public chat; save, shutdown and reload passed.
The ready-state field hash matched on both provider types, including the
combined 25-hook profile, and the original fixture file was not modified.
The combined provider verifier retained the original public/protected
surface except the two explicitly verified grid signatures and the
separately approved statusText field-to-property change (94/94 resources).

| Ready-process private memory, small fixture | Flat reference grid | Paged reference fixture |
| --- | ---: | ---: |
| Initial source profile | 550.10 MiB | 432.31 MiB |
| Combined source profile through 062 | 549.71 MiB | 431.82 MiB |

This is an approximately 118 MiB reduction in a ready-state sample, not
a controlled 255-player TPS/CPU benchmark. The source fixture is not the
production Vega provider, and the pilot changes native ABI. Full native
generation, physical gameplay, custom-provider semantics at scale, cache
integration, runtime identity and fair ABBA would be required before
switching any production default.

**Not a completed data-oriented TileData/SoA migration.** The pilot retains
object identity and makes provider selection explicit, so a future source
refactoring can be qualified without introducing the previously rejected
per-tile interface/proxy hybrid. Do not make SoA or the pilot default from
these memory samples alone.
