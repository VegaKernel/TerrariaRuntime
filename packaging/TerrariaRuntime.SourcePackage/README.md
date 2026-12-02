# TerrariaRuntime 2 source runtime

Prerelease dedicated server integration for Terraria 1.4.6.1 on .NET 11.
The runtime uses native data-oriented TileMap storage, managed `ref` tile
descriptors and direct C# hook boundaries. The public assembly identity is
`TerrariaServer`; the TerrariaRuntime hook namespaces are part of that
assembly. Rebuild native consumers against this release; it is not a binary
replacement for TerrariaRuntime 1.x. The source setup, patch history and
reproduction/test instructions are in the repository. The package contains
runtime binaries, not original or decompiled game source files.

This is a dedicated-server prerelease, not a full Terraria client build.
