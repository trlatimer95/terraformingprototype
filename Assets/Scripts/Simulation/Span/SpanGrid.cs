using System.Collections.Generic;
using Terraform.Core;
using UnityEngine;

namespace Terraform.Span
{
    /// <summary>
    /// One uniformly composed prism over a single column footprint.
    ///
    /// Bounds are millimetres: bottom inclusive, top exclusive, so a material interface is
    /// owned by exactly one span. Vertical position is NOT quantised to the column size --
    /// that is the whole point of spans over cubes. A 0.25 m column can still hold a
    /// soil/rock interface at 4.2 m.
    /// </summary>
    public struct MaterialSpan
    {
        public int BottomMm;
        public int TopMm;
        public byte Material;

        public MaterialSpan(int bottomMm, int topMm, byte material)
        {
            BottomMm = bottomMm;
            TopMm = topMm;
            Material = material;
        }

        public int HeightMm { get { return TopMm - BottomMm; } }
    }

    /// <summary>One column's spans, for reading. It looks at the store itself, so it is only good until that column changes.</summary>
    public struct SpanColumn : IReadOnlyList<MaterialSpan>
    {
        readonly ulong[] _in;
        readonly int _at, _count;

        internal SpanColumn(ulong[] block, int at, int count) { _in = block; _at = at; _count = count; }

        public int Count { get { return _count; } }

        public MaterialSpan this[int i]
        {
            get
            {
                if ((uint)i >= (uint)_count) throw new System.ArgumentOutOfRangeException("i");
                return Unpack(_in[_at + i]);
            }
        }

        // In the store a span is eight bytes, not twelve: 28 bits each for where it starts and how thick it
        // is, in millimetres, and its material. That reaches 134 km either way.
        const int Bias = 1 << 27, Low28 = (1 << 28) - 1;

        internal static ulong Pack(MaterialSpan s)
        {
            long bottom = (long)s.BottomMm + Bias, thick = (long)s.TopMm - s.BottomMm;
            if ((ulong)bottom > Low28 || (ulong)thick > Low28) throw new System.ArgumentOutOfRangeException("s", "ground this deep or thick cannot be stored");
            return (ulong)bottom << 36 | (ulong)thick << 8 | s.Material;
        }

        static MaterialSpan Unpack(ulong s)
        {
            int bottom = (int)(s >> 36) - Bias;
            return new MaterialSpan(bottom, bottom + (int)(s >> 8 & Low28), (byte)s);
        }

        public Enumerator GetEnumerator() { return new Enumerator(this); }
        IEnumerator<MaterialSpan> IEnumerable<MaterialSpan>.GetEnumerator() { return GetEnumerator(); }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() { return GetEnumerator(); }

        public struct Enumerator : IEnumerator<MaterialSpan>
        {
            readonly SpanColumn _of;
            int _i;
            internal Enumerator(SpanColumn of) { _of = of; _i = -1; }
            public bool MoveNext() { return ++_i < _of._count; }
            public MaterialSpan Current { get { return Unpack(_of._in[_of._at + _i]); } }
            object System.Collections.IEnumerator.Current { get { return Current; } }
            public void Reset() { _i = -1; }
            public void Dispose() { }
        }
    }

    /// <summary>
    /// A grid of columns, each holding sorted non-overlapping solid spans. A gap in the
    /// list is air, and more than one gap can occur at different depths -- which is what
    /// lets a column describe a tunnel with intact ground above it.
    ///
    /// Columns nobody has dug near are not stored at all.
    /// </summary>
    public sealed class SpanGrid
    {
        public const float MmPerMetre = 1000f;

        public readonly int ColumnsX;
        public readonly int ColumnsZ;
        public readonly float ColumnSize;
        public readonly Vector3 Origin;

        /// <summary>
        /// Bottom of the supported vertical domain. Bedrock, effectively: the mesher treats
        /// it as a boundary rather than a surface, so the world does not carry a downward
        /// face under every column that nothing can ever see.
        /// </summary>
        public readonly int FloorMm;

        /// <summary>
        /// Only the columns that have ever held spans take any room. A world people have lived in for years
        /// has tens of millions of spans, so they lie together in a few large blocks of memory: a list for
        /// each column took eight times as much, and gave the memory manager millions of things to look
        /// through while everyone waited.
        /// </summary>
        readonly PagedGrid<Slot> _columns;

        /// <summary>Where a column's spans lie. Room is an index into Rooms.</summary>
        struct Slot { public int At; public byte Count, Room; public bool Used; }

        static readonly int[] Rooms = { 0, 1, 2, 3, 4, 6, 8, 12, 16, 24, 32, 48, 64, 96, 128, 192, 255 };
        const int BlockShift = 14, BlockSpans = 1 << BlockShift;

        readonly List<ulong[]> _blocks = new List<ulong[]>();
        int _next = BlockSpans;                      // how much of the last block is taken
        readonly Stack<int>[] _free = new Stack<int>[Rooms.Length];

        int Take(int room)
        {
            Stack<int> free = _free[room];
            if (free != null && free.Count > 0) return free.Pop();
            if (_next + Rooms[room] > BlockSpans) { _blocks.Add(new ulong[BlockSpans]); _next = 0; }
            int at = (_blocks.Count - 1) << BlockShift | _next;
            _next += Rooms[room];
            return at;
        }

        /// <summary>Make a slot big enough for this many. What was in it is not kept.</summary>
        void Fit(ref Slot slot, int count)
        {
            if (count > 255) throw new System.InvalidOperationException("a column cannot hold more than 255 layers");
            int room = 0;
            while (Rooms[room] < count) room++;
            if (room == slot.Room) return;
            if (slot.Room > 0) (_free[slot.Room] ?? (_free[slot.Room] = new Stack<int>())).Push(slot.At);
            slot.Room = (byte)room;
            slot.At = room > 0 ? Take(room) : 0;
        }

        void Write(int index, List<MaterialSpan> spans)
        {
            if (Touched != null) Touched.Add(index);
            Slot slot = _columns[index];
            if (!slot.Used) StoredColumns++;
            SpanCount += spans.Count - slot.Count;
            Fit(ref slot, spans.Count);
            slot.Used = true;
            slot.Count = (byte)spans.Count;
            for (int i = 0; i < slot.Count; i++) _blocks[slot.At >> BlockShift][(slot.At & (BlockSpans - 1)) + i] = SpanColumn.Pack(spans[i]);
            _columns[index] = slot;
        }

        public SpanGrid(int columnsX, int columnsZ, float columnSize, Vector3 origin, int floorMm)
        {
            ColumnsX = columnsX;
            ColumnsZ = columnsZ;
            ColumnSize = columnSize;
            Origin = origin;
            FloorMm = floorMm;
            _columns = new PagedGrid<Slot>(columnsX, columnsZ, new Slot());
        }

        public bool InBounds(int cx, int cz)
        {
            return cx >= 0 && cz >= 0 && cx < ColumnsX && cz < ColumnsZ;
        }

        /// <summary>A column's spans, bottom up. An untouched column reads as empty. Good until that column is next changed.</summary>
        public SpanColumn Column(int cx, int cz)
        {
            Slot slot = _columns[cz * ColumnsX + cx];
            return slot.Count == 0 ? new SpanColumn() : new SpanColumn(_blocks[slot.At >> BlockShift], slot.At & (BlockSpans - 1), slot.Count);
        }

        /// <summary>Columns written since a save last looked, or null when nothing is saving this ground.</summary>
        public HashSet<int> Touched;

        /// <summary>Replace a column outright, with spans already sorted and not overlapping.</summary>
        public void Set(int cx, int cz, List<MaterialSpan> spans) { Write(cz * ColumnsX + cx, spans); }

        /// <summary>How many columns have ever held spans.</summary>
        public int StoredColumns { get; private set; }

        public static int ToMm(float metres) { return Mathf.RoundToInt(metres * MmPerMetre); }
        public static float ToMetres(int mm) { return mm / MmPerMetre; }

        public float WorldX(int cx) { return Origin.x + cx * ColumnSize; }
        public float WorldZ(int cz) { return Origin.z + cz * ColumnSize; }

        /// <summary>Total live spans, which is the number the fragmentation limit watches.</summary>
        public int SpanCount { get; private set; }

        /// <summary>
        /// Append a span on top of a column. Coalesces only with an identical material that
        /// it exactly touches -- never merely because the material ids match, since in the
        /// real store provenance and allocation would differ.
        /// </summary>
        public void Append(int cx, int cz, int bottomMm, int topMm, byte material)
        {
            if (topMm <= bottomMm || !InBounds(cx, cz)) return;

            Scratch.Clear();
            foreach (MaterialSpan s in Column(cx, cz)) Scratch.Add(s);

            if (Scratch.Count > 0)
            {
                MaterialSpan last = Scratch[Scratch.Count - 1];
                if (last.TopMm == bottomMm && last.Material == material)
                {
                    last.TopMm = topMm;
                    Scratch[Scratch.Count - 1] = last;
                    Write(cz * ColumnsX + cx, Scratch);
                    return;
                }
            }

            Scratch.Add(new MaterialSpan(bottomMm, topMm, material));
            Write(cz * ColumnsX + cx, Scratch);
        }

        static readonly List<MaterialSpan> Scratch = new List<MaterialSpan>(8);

        /// <summary>
        /// Remove a vertical interval from a column. A cut through the middle of a span
        /// leaves two remnants; this is the operation that opens a tunnel under intact
        /// ground, and the reason a column needs a list rather than a height.
        /// </summary>
        public void Subtract(int cx, int cz, int bottomMm, int topMm)
        {
            if (topMm <= bottomMm || !InBounds(cx, cz)) return;

            SpanColumn column = Column(cx, cz);
            if (column.Count == 0) return;     // nothing there, and nothing to create

            Scratch.Clear();

            for (int i = 0; i < column.Count; i++)
            {
                MaterialSpan s = column[i];

                if (s.TopMm <= bottomMm || s.BottomMm >= topMm)
                {
                    Scratch.Add(s);            // untouched
                    continue;
                }

                if (s.BottomMm < bottomMm)
                    Scratch.Add(new MaterialSpan(s.BottomMm, bottomMm, s.Material));

                if (s.TopMm > topMm)
                    Scratch.Add(new MaterialSpan(topMm, s.TopMm, s.Material));
            }

            Write(cz * ColumnsX + cx, Scratch);
        }

        /// <summary>
        /// Is any solid stacked above this height in the column? True means standing here
        /// puts rock overhead -- which is the only reliable way to know you are in a tunnel
        /// rather than a trench.
        /// </summary>
        public bool SolidAbove(int cx, int cz, int mm)
        {
            if (!InBounds(cx, cz)) return false;

            SpanColumn column = Column(cx, cz);
            for (int i = column.Count - 1; i >= 0; i--)
                if (column[i].BottomMm >= mm) return true;

            return false;
        }

        /// <summary>
        /// Remove an interval, but only where the span is the given material. This is what
        /// lets a pick take the ore out of a face and leave the rock standing, instead of
        /// forcing the player to choose between the whole bite and none of it.
        /// </summary>
        public void SubtractMaterial(int cx, int cz, int bottomMm, int topMm, byte material)
        {
            if (topMm <= bottomMm || !InBounds(cx, cz)) return;

            SpanColumn column = Column(cx, cz);
            if (column.Count == 0) return;     // nothing there, and nothing to create

            Scratch.Clear();

            for (int i = 0; i < column.Count; i++)
            {
                MaterialSpan s = column[i];

                if (s.Material != material || s.TopMm <= bottomMm || s.BottomMm >= topMm)
                {
                    Scratch.Add(s);
                    continue;
                }

                if (s.BottomMm < bottomMm)
                    Scratch.Add(new MaterialSpan(s.BottomMm, bottomMm, s.Material));

                if (s.TopMm > topMm)
                    Scratch.Add(new MaterialSpan(topMm, s.TopMm, s.Material));
            }

            Write(cz * ColumnsX + cx, Scratch);
        }

        /// <summary>Material at a height in this column, or 255 for air.</summary>
        public byte MaterialAt(int cx, int cz, int mm)
        {
            if (!InBounds(cx, cz)) return 255;

            SpanColumn column = Column(cx, cz);
            for (int i = 0; i < column.Count; i++)
                if (mm >= column[i].BottomMm && mm < column[i].TopMm) return column[i].Material;

            return 255;
        }

        /// <summary>
        /// The open surface nearest a height -- the one you would be standing on. A column
        /// with a tunnel under a mountain has several, and the topmost is the summit.
        /// </summary>
        public int OpenTopNear(int cx, int cz, int targetMm)
        {
            if (!InBounds(cx, cz)) return int.MinValue;

            SpanColumn column = Column(cx, cz);

            int best = int.MinValue;
            int bestDelta = int.MaxValue;

            for (int i = 0; i < column.Count; i++)
            {
                if (i + 1 < column.Count && column[i + 1].BottomMm == column[i].TopMm) continue;

                int delta = Mathf.Abs(column[i].TopMm - targetMm);
                if (delta >= bestDelta) continue;

                bestDelta = delta;
                best = column[i].TopMm;
            }

            return best;
        }

        /// <summary>
        /// The open ceiling nearest a height -- the underside of a span with air below it.
        /// The mirror of OpenTopNear, and needed for the same reason: a wall that ends at a
        /// ceiling has to end where that ceiling actually is.
        /// </summary>
        public int OpenBottomNear(int cx, int cz, int targetMm)
        {
            if (!InBounds(cx, cz)) return int.MinValue;

            SpanColumn column = Column(cx, cz);

            int best = int.MinValue;
            int bestDelta = int.MaxValue;

            for (int i = 0; i < column.Count; i++)
            {
                if (i > 0 && column[i - 1].TopMm == column[i].BottomMm) continue;

                int delta = Mathf.Abs(column[i].BottomMm - targetMm);
                if (delta >= bestDelta) continue;

                bestDelta = delta;
                best = column[i].BottomMm;
            }

            return best;
        }

        /// <summary>Height of the topmost solid in this column, or int.MinValue if empty.</summary>
        public int SurfaceMm(int cx, int cz)
        {
            if (!InBounds(cx, cz)) return int.MinValue;

            SpanColumn column = Column(cx, cz);
            return column.Count == 0 ? int.MinValue : column[column.Count - 1].TopMm;
        }
    }
}
