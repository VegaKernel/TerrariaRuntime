using System;
using System.Runtime.InteropServices;

namespace Terraria
{
    /// <summary>Scalar reads of canonical cells. A provider must preserve missing-cell and custom tile behavior.</summary>
    public interface ITileDataReads
    {
        ushort ReadType(int x, int y);
        ushort ReadWall(int x, int y);
        byte ReadLiquid(int x, int y);
        bool ReadActive(int x, int y);
    }

    /// <summary>Opt-in native decoder for private cells of a world being loaded.</summary>
    public interface ITileDataRuns
    {
        bool CanLoadTileRuns { get; }
        TileData ReadTileForLoad(int x, int y);
        void WriteTileRun(int x, int y, int repeats, in TileData value);
    }

    /// <summary>Read one consistent cell for a synchronous native world or section encoder.</summary>
    public interface ITileDataSnapshots
    {
        bool CanEncodeTileValues { get; }
        bool TryReadTileData(int x, int y, out TileData value);
    }

    public enum TileDataMutation
    {
        Type, Wall, Liquid, FrameX, FrameY, STileHeader, BTileHeader, BTileHeader2, BTileHeader3,
        Active, Inactive, Actuator, Wire, Wire2, Wire3, Wire4, Slope, HalfBrick,
        Color, WallColor, Lava, Honey, Shimmer, CheckingLiquid, SkipLiquid,
        InvisibleBlock, InvisibleWall, FullbrightBlock, FullbrightWall
    }

    /// <summary>Apply a scalar write directly to an unexposed cell; false requests the ordinary reference path.</summary>
    public interface ITileDataMutations
    {
        bool TryMutateTileData(int x, int y, TileDataMutation operation, int argument);
    }

    /// <summary>The native tile payload. World and network codecs retain their own field order.</summary>
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct TileData : IEquatable<TileData>
    {
        public ushort Type, Wall, STileHeader;
        public short FrameX, FrameY;
        public byte Liquid, BTileHeader, BTileHeader2, BTileHeader3;

        public TileData(ushort type, ushort wall, byte liquid, ushort header, byte header1,
            byte header2, byte header3, short frameX, short frameY)
        {
            Type = type; Wall = wall; Liquid = liquid; STileHeader = header; BTileHeader = header1;
            BTileHeader2 = header2; BTileHeader3 = header3; FrameX = frameX; FrameY = frameY;
        }

        public bool Equals(TileData other) => Type == other.Type && Wall == other.Wall &&
            STileHeader == other.STileHeader && FrameX == other.FrameX && FrameY == other.FrameY &&
            Liquid == other.Liquid && BTileHeader == other.BTileHeader &&
            BTileHeader2 == other.BTileHeader2 && BTileHeader3 == other.BTileHeader3;
        public override bool Equals(object? other) => other is TileData tile && Equals(tile);
        public override int GetHashCode() => HashCode.Combine(Type, Wall, STileHeader, FrameX, FrameY,
            Liquid, BTileHeader, (BTileHeader2 << 8) | BTileHeader3);
        public static bool operator ==(TileData left, TileData right) => left.Equals(right);
        public static bool operator !=(TileData left, TileData right) => !left.Equals(right);
    }

    /// <summary>One contiguous part of a world column. Presence distinguishes uninitialized cells from air.</summary>
    public readonly ref struct TileDataColumn
    {
        private readonly Span<ulong> presence;
        private readonly int firstBit;
        public Span<TileData> Cells { get; }

        public TileDataColumn(Span<TileData> cells, Span<ulong> presence, int firstBit)
        {
            if ((uint)firstBit >= 64 || (long)firstBit + cells.Length > (long)presence.Length * 64)
                throw new ArgumentOutOfRangeException(nameof(firstBit));
            Cells = cells;
            this.presence = presence;
            this.firstBit = firstBit;
        }

        public bool IsPresent(int index)
        {
            if ((uint)index >= (uint)Cells.Length) throw new ArgumentOutOfRangeException(nameof(index));
            int bit = firstBit + index;
            return (presence[bit >> 6] & (1UL << (bit & 63))) != 0;
        }

        public void SetPresent(int index, bool value)
        {
            if ((uint)index >= (uint)Cells.Length) throw new ArgumentOutOfRangeException(nameof(index));
            int bit = firstBit + index;
            ref ulong word = ref presence[bit >> 6];
            ulong mask = 1UL << (bit & 63);
            if (value) word |= mask;
            else
            {
                word &= ~mask;
                Cells[index] = default;
            }
        }
    }

    public delegate void TileColumnAction(scoped TileDataColumn column);

    /// <summary>World-local data. Only its owning thread may borrow a column during a synchronous callback.</summary>
    public abstract class TileDataStore
    {
        private readonly int owner = Environment.CurrentManagedThreadId;
        public int Width { get; }
        public int Height { get; }

        protected TileDataStore(int width, int height)
        {
            if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException();
            Width = width;
            Height = height;
        }

        public void VisitColumn(int x, int y, int length, TileColumnAction visit)
        {
            if (Environment.CurrentManagedThreadId != owner) throw new InvalidOperationException("Tile access requires the owning thread.");
            if ((uint)x >= (uint)Width || (uint)y > (uint)Height || (uint)length > (uint)(Height - y))
                throw new ArgumentOutOfRangeException();
            ArgumentNullException.ThrowIfNull(visit);
            while (length != 0)
            {
                var column = Borrow(x, y, length);
                int count = column.Cells.Length;
                if (count == 0 || count > length) throw new InvalidOperationException("Invalid tile segment length.");
                visit(column);
                y += count;
                length -= count;
            }
        }

        protected abstract TileDataColumn Borrow(int x, int y, int maximumLength);
    }

    public sealed class FlatTileDataStore : TileDataStore
    {
        private readonly TileData[] cells;
        private readonly ulong[] presence;
        public FlatTileDataStore(int width, int height) : base(width, height)
        {
            cells = new TileData[checked(width * height)];
            presence = new ulong[1 + (cells.Length - 1) / 64];
        }

        protected override TileDataColumn Borrow(int x, int y, int maximumLength)
        {
            int start = x * Height + y;
            return new TileDataColumn(new Span<TileData>(cells, start, maximumLength),
                new Span<ulong>(presence, start >> 6, presence.Length - (start >> 6)), start & 63);
        }
    }

    public sealed class PagedTileDataStore : TileDataStore
    {
        private const int Side = 64;
        private sealed class Page
        {
            internal readonly TileData[] Cells = new TileData[Side * Side];
            internal readonly ulong[] Presence = new ulong[Side];
        }
        private readonly Page?[] pages;
        private readonly int rows;
        public PagedTileDataStore(int width, int height) : base(width, height)
        {
            rows = 1 + (height - 1) / Side;
            pages = new Page?[checked((1 + (width - 1) / Side) * rows)];
        }

        protected override TileDataColumn Borrow(int x, int y, int maximumLength)
        {
            var page = pages[x / Side * rows + y / Side] ??= new Page();
            int localX = x % Side, localY = y % Side;
            int length = Math.Min(maximumLength, Side - localY);
            return new TileDataColumn(new Span<TileData>(page.Cells, localX * Side + localY, length),
                new Span<ulong>(page.Presence, localX, 1), localY);
        }
    }
}
