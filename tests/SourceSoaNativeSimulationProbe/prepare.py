#!/usr/bin/env python3
"""Reproduce the original native scenario with a common value-only setup/restore."""
import argparse
from pathlib import Path

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("output", type=Path)
args = parser.parse_args()
source = Path(__file__).resolve().parent.parent / "SourceSetupNativeSimulationProbe/NativeRegression.cs"
text = source.read_text(encoding="utf-8-sig")
start = text.index("    public static string Verify()")
end = text.index("    private static void VerifyDiagnosticSeries()", start)
method = text[start:end]
# Leave the actual collision kernel, random input, sample count and
# diagnostic regression unchanged. Only the detached object/slot identity
# fixture is replaced on BOTH Flat and SoA.
def once(old, new):
    global method
    if method.count(old) != 1:
        raise RuntimeError("Original native regression fixture changed")
    method = method.replace(old, new)

once("var original = new Tile[size, size];", "var original = new TilePayload[size, size];")
once("original[i, j] = GameMain.tile[x + i, y + j];",
     "original[i, j] = TilePayload.From(GameMain.tile[x + i, y + j]);")
once("var tile = new Tile();", "Tile tile = GameMain.tile[x + i, y + j];\n                    tile.ClearEverything();")
once("                    GameMain.tile[x + i, y + j] = tile;\n", "")
once("                GameMain.tile[x + i, y + j] = original[i, j];", """                {
                    Tile tile = GameMain.tile[x + i, y + j];
                    original[i, j].CopyTo(tile);
                    if (TilePayload.From(tile) != original[i, j])
                        throw new InvalidOperationException("Value fixture restoration changed fields.");
                }""")
payload = """
    // Detached test-only value; no reference identity assertion or canonical
    // grid replacement. Both baseline and source SoA use this same setup.
    private readonly record struct TilePayload(ushort Type, ushort Wall, byte Liquid,
        ushort Flags, byte Header1, byte Header2, byte Header3, short FrameX, short FrameY)
    {
        public static TilePayload From(Tile tile) => new(tile.type, tile.wall, tile.liquid,
            tile.sTileHeader, tile.bTileHeader, tile.bTileHeader2, tile.bTileHeader3, tile.frameX, tile.frameY);

        public void CopyTo(Tile tile)
        {
            tile.type = Type; tile.wall = Wall; tile.liquid = Liquid;
            tile.sTileHeader = Flags; tile.bTileHeader = Header1;
            tile.bTileHeader2 = Header2; tile.bTileHeader3 = Header3;
            tile.frameX = FrameX; tile.frameY = FrameY;
        }
    }

"""
output = text[:start] + method + payload + text[end:]
output = output.replace("// tile area, then restores the identical original references on the game thread.",
                        "// tile area, then restores all original field values on the game thread.")
args.output.parent.mkdir(parents=True, exist_ok=True)
args.output.write_text(output, encoding="utf-8")
