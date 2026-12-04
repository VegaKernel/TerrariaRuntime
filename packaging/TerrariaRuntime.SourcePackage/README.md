# TerrariaRuntime 2 source runtime

Prerelease dedicated server integration for Terraria 1.4.6.1 on .NET 11.
The runtime uses native data-oriented TileMap storage, managed `ref` tile
descriptors and direct C# hook boundaries. The public assembly identity is
`TerrariaServer`; the TerrariaRuntime hook namespaces are part of that
assembly. Rebuild native consumers against this release; it is not a binary
replacement for TerrariaRuntime 1.x. The source setup, patch history and
reproduction/test instructions are in the repository. The package contains
runtime binaries, not original or decompiled game source files.

The mathematical XNA types and ReLogic are integrated into the native server
assembly in this source profile; FNA.dll, ReLogic.dll and System.Windows.Forms.dll
are not external runtime dependencies. Native consumers compiled against the
previous external type identities must be rebuilt. FNA and Mono.Xna notices
are included under `licenses/` (upstream FNA 26.03).

This is a dedicated-server prerelease, not a full Terraria client build.
