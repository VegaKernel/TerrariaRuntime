# TerrariaRuntime

A server-only TerrariaRuntime distribution for Terraria 1.4.6.2 and .NET 11.

The 2.x prerelease channel builds the official dedicated server from local
decompilation and context-checked source patches. Its native SoA `TileMap`
and direct C# hooks are contained in `TerrariaServer.dll`; the NuGet package
ID remains `TerrariaRuntime`. The 1.x IL rewrite pipeline is retained as a
historical build path, not used to publish 2.x releases.

## Scope

The fork intentionally supports one target: the PC dedicated server.

- Target framework: `net11.0`
- SDK: `11.0.100`, pinned by `global.json`
- Terraria server: `1.4.6.2`
- Package ID: `TerrariaRuntime`
- Package version: `2.0.0-rc.7`
- Runtime hooks: direct source hooks, no runtime IL detours required

Client patching, mobile and tModLoader targets remain out of scope. The
source build integrates the pinned ReLogic implementation and the necessary
FNA mathematical types into `TerrariaServer.dll`, with dedicated-only
compatibility declarations for unused desktop APIs. It no longer ships
FNA.dll, ReLogic.dll or System.Windows.Forms.dll. The previously published
2.0.0-rc.1 still has those dependencies. See [headless source qualification](docs/SOURCE-HEADLESS-AND-WORLD-COLLISION.md).
This is not a playable graphical client.

## Build and validate

For the 2.x source runtime, use the pinned official Linux server input and
[`assemble-vega-soa`](docs/SOURCE-SOA-NATIVE-MIGRATION.md), then run
`tests/SourcePackageSmoke.ps1` to pack the candidate and execute it from a
clean NuGet consumer. The tag workflow runs this gate on Linux before
publishing. Neither generated source nor original game archives are uploaded.
The [dropped-item owner selection qualification](docs/SOURCE-ITEM-OWNER-SELECTION.md)
records the exact native equivalence and 255-player measurements for experimental patch 125 (not enabled by default).
The [projectile JIT qualification](docs/SOURCE-PROJECTILE-JIT-WARMUP.md) documents
pre-admission preparation of the native projectile and first-player/NPC update paths (patches 126 and 128).

### Historical 1.x IL build

The patcher downloads the pinned official Terraria dedicated-server archive
when it is not already cached.

```bash
cd src
dotnet build TerrariaRuntime.Patcher/TerrariaRuntime.Patcher.csproj
dotnet TerrariaRuntime.Patcher/bin/Debug/net11.0/TerrariaRuntime.Patcher.dll
dotnet build TerrariaRuntime.Server.Launcher/TerrariaRuntime.Server.Launcher.csproj
dotnet TerrariaRuntime.Server.Launcher/bin/Debug/net11.0/TerrariaRuntime.Server.Launcher.dll -test-init
```

Successful patching produces:

- `src/TerrariaRuntime.Patcher/bin/Debug/net11.0/TerrariaRuntime.dll`
- `src/TerrariaRuntime.Patcher/bin/Debug/net11.0/TerrariaRuntime.Hooks.dll`
- `src/TerrariaRuntime.Patcher/bin/Debug/net11.0/TerrariaRuntime.nupkg`
- `src/TerrariaRuntime.Patcher/bin/Debug/net11.0/artifact-pc/`

NuGet publication uses GitHub Actions Trusted Publishing when a version tag matches
the built package. No long-lived NuGet API key is stored in the repository.

See [the .NET 11 baseline](docs/NET11.md) for dependency and validation rules.
See [the server integration boundaries](docs/SERVER-BOUNDARIES.md) for network overrides, world ownership and damage validation.
See [the source setup](docs/SOURCE-SETUP.md) for local server-only decompilation,
source patch generation and compilation.
The [source Vega integration profile](docs/SOURCE-VEGA-INTEGRATION.md)
builds Vega directly against the local source-built runtime without the
legacy IL detours.

## Future hook work

Application-specific hook additions should remain narrow and measured. NPC creation,
spawn, transform, death and loot hooks already exist and provide the natural
boundary for a future NPC-AI optimization experiment. Do not move Terraria
mutable NPC state to worker threads; first profile AI families, then add the
smallest hook or pure snapshot boundary required by a measured optimization.

## Origin

TerrariaRuntime is derived from [Open Terraria API](https://github.com/SignatureBeef/Open-Terraria-API).
The inherited GPLv3 license and upstream author notices are retained.
