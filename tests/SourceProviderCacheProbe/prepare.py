#!/usr/bin/env python3
"""Create a local test-only adaptation of current Vega cache implementation."""
import argparse
from pathlib import Path

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("vega", type=Path)
parser.add_argument("output", type=Path)
args = parser.parse_args()
worlds = args.vega / "src/Vega.Terraria/Worlds"
args.output.mkdir(exist_ok=False, parents=True)
for name in ("VegaWorldImageFormat.cs", "WorldImageRuntimeSnapshot.cs", "WorldImageTileLoader.cs",
             "PackedTile.cs", "PagedNativeTileCollection.cs"):
    text = (worlds / name).read_text(encoding="utf-8-sig").replace("Terraria.ITile", "Terraria.Tile")
    if name == "WorldImageRuntimeSnapshot.cs":
        # The source pilot does not expose Liquid.wetCounter. These tests use
        # only FromLoadedTiles; explicitly disable the save-time liquid capture
        # entry point instead of inventing a counter value.
        start = text.index("    public static WorldImageRuntimeSnapshot Capture(")
        end = text.index("    internal static WorldImageRuntimeSnapshot FromLoadedTiles", start)
        text = text[:start] + "    public static WorldImageRuntimeSnapshot Capture(string sourcePath) =>\n        throw new NotSupportedException(\"Tile-only source cache probe\");\n\n" + text[end:]
        start = text.index("    private static byte[] CaptureLiquidState(")
        text = text[:start] + "}\n"
    (args.output / name).write_text(text, encoding="utf-8")
