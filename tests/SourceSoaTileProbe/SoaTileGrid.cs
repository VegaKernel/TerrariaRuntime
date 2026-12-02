using System.Runtime.CompilerServices;
using Vega.Terraria.Worlds;

namespace SourceSoaTileProbe;

/// <summary>
/// Test-only canonical SoA storage. Every field belongs to one component
/// array; a descriptor is an inline value (owner + index), not a heap proxy.
/// The arrays are never resized while descriptors or refs can escape.
/// </summary>
internal sealed class SoaTileGrid
{
    private readonly ushort[] types, walls, flags;
    private readonly short[] framesX, framesY;
    private readonly byte[] liquids, header1, header2, header3;
    public int Width { get; }
    public int Height { get; }
    public int Length => types.Length;

    public SoaTileGrid(int width, int height)
    {
        Width = width;
        Height = height;
        int length = checked(width * height);
        types = new ushort[length];
        walls = new ushort[length];
        flags = new ushort[length];
        framesX = new short[length];
        framesY = new short[length];
        liquids = new byte[length];
        header1 = new byte[length];
        header2 = new byte[length];
        header3 = new byte[length];
    }

    public TileDescriptor this[int x, int y]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            if ((uint)x >= (uint)Width || (uint)y >= (uint)Height)
                throw new IndexOutOfRangeException();
            return new(this, x * Height + y);
        }
    }

    // A decoded run is column-local and has no alternate canonical state.
    // Component-wise contiguous fills are the actual SoA codec operation.
    public void FillRun(int x, int y, int count, in PackedTile value)
    {
        if ((uint)x >= (uint)Width || (uint)y >= (uint)Height || count <= 0 || count > Height - y)
            throw new ArgumentOutOfRangeException(nameof(count));
        int index = x * Height + y;
        // Short runs avoid repeatedly constructing tiny component spans.
        if (count < 4)
        {
            for (int i = 0; i < count; i++)
                new TileDescriptor(this, index + i).CopyFrom(value);
            return;
        }
        types.AsSpan(index, count).Fill(value.Type);
        walls.AsSpan(index, count).Fill(value.Wall);
        flags.AsSpan(index, count).Fill(value.STileHeader);
        framesX.AsSpan(index, count).Fill(value.FrameX);
        framesY.AsSpan(index, count).Fill(value.FrameY);
        liquids.AsSpan(index, count).Fill(value.Liquid);
        header1.AsSpan(index, count).Fill(value.BTileHeader);
        header2.AsSpan(index, count).Fill(value.BTileHeader2);
        header3.AsSpan(index, count).Fill(value.BTileHeader3);
    }

    // Second deterministic region edit, after the descriptor edit. This is
    // the data-oriented alternative using actual component spans.
    public void EditComponents()
    {
        int firstY = Height / 4, count = Height * 3 / 4 - firstY;
        for (int x = Width / 4; x < Width * 3 / 4; x++)
        {
            int start = x * Height + firstY;
            walls.AsSpan(start, count).Fill(53);
            framesX.AsSpan(start, count).Fill(-21);
            framesY.AsSpan(start, count).Fill(31);
            var liquid = liquids.AsSpan(start, count);
            var tileFlags = flags.AsSpan(start, count);
            var header = header3.AsSpan(start, count);
            for (int y = 0; y < count; y++)
            {
                liquid[y] = (byte)((x * 3 + firstY + y) & 0xff);
                tileFlags[y] ^= 0x100;
                header[y] ^= 0x12;
            }
        }
    }

    public ReadOnlySpan<ushort> Types => types;
    public ReadOnlySpan<ushort> Walls => walls;
    public ReadOnlySpan<ushort> Flags => flags;
    public ReadOnlySpan<byte> Liquids => liquids;
    public ReadOnlySpan<byte> Header1 => header1;

    internal readonly struct TileDescriptor(SoaTileGrid owner, int index)
    {
        public ref ushort Type => ref owner.types[index];
        public ref ushort Wall => ref owner.walls[index];
        public ref ushort Flags => ref owner.flags[index];
        public ref short FrameX => ref owner.framesX[index];
        public ref short FrameY => ref owner.framesY[index];
        public ref byte Liquid => ref owner.liquids[index];
        public ref byte Header1 => ref owner.header1[index];
        public ref byte Header2 => ref owner.header2[index];
        public ref byte Header3 => ref owner.header3[index];

        public PackedTile Snapshot() =>
            new(Type, Wall, Liquid, Flags, Header1, Header2, Header3, FrameX, FrameY);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void CopyFrom(in PackedTile value)
        {
            Type = value.Type;
            Wall = value.Wall;
            Flags = value.STileHeader;
            FrameX = value.FrameX;
            FrameY = value.FrameY;
            Liquid = value.Liquid;
            Header1 = value.BTileHeader;
            Header2 = value.BTileHeader2;
            Header3 = value.BTileHeader3;
        }
    }
}
