using System.Collections.Generic;
using System.IO;
using UnityEngine;
using Terraform.Core;
using Terraform.Simulation;
using Terraform.Span;

namespace Terraform.Net
{
    /// <summary>A sum over a world's changed ground. Two worlds that agree on it hold the same ground.</summary>
    public struct GroundDigest
    {
        public ulong Heights, Columns, Bricks, Looks;

        public bool Equals(GroundDigest o)
        {
            return Heights == o.Heights && Columns == o.Columns && Bricks == o.Bricks && Looks == o.Looks;
        }

        public string Difference(GroundDigest o)
        {
            var parts = new List<string>();
            if (Heights != o.Heights) parts.Add("heights");
            if (Columns != o.Columns) parts.Add("underground");
            if (Bricks != o.Bricks) parts.Add("which ground is dug");
            if (Looks != o.Looks) parts.Add("ore on walls");
            return parts.Count == 0 ? "none" : string.Join(", ", parts);
        }

        public void Write(NetWriter w) { w.Count(Heights); w.Count(Columns); w.Count(Bricks); w.Count(Looks); }

        public static GroundDigest Read(NetReader r)
        {
            return new GroundDigest { Heights = r.Long(), Columns = r.Long(), Bricks = r.Long(), Looks = r.Long() };
        }

        // Added up, not chained, so the order things are visited in does not matter.
        internal static ulong Item(ulong key, ulong value)
        {
            ulong h = (key + 0x9E3779B97F4A7C15UL) * 0xBF58476D1CE4E5B9UL ^ value;
            h = (h ^ (h >> 30)) * 0xBF58476D1CE4E5B9UL;
            h = (h ^ (h >> 27)) * 0x94D049BB133111EBUL;
            return h ^ (h >> 31);
        }

        internal static ulong Column(HybridWorld hybrid, int column)
        {
            int x = column % hybrid.Spans.ColumnsX, z = column / hybrid.Spans.ColumnsX;
            ulong h = Item((ulong)column, (uint)hybrid.TopMm(x, z));
            List<MaterialSpan> spans = hybrid.Spans.Column(x, z);
            for (int i = 0; i < spans.Count; i++)
                h = Item(h, (ulong)(uint)spans[i].BottomMm << 32 ^ (uint)spans[i].TopMm ^ (ulong)spans[i].Material << 56);
            return h;
        }

        internal static ulong OfHeights(HeightGrid grid)
        {
            ulong sum = 0;
            foreach (KeyValuePair<int, ushort> v in grid.Changed)
                sum += Item((ulong)v.Key, grid.GetRaw(v.Key % grid.VertsX, v.Key / grid.VertsX));
            return sum;
        }

        /// <summary>Over the bricks known about, with the world's own count so that one nobody noted still shows.</summary>
        internal static ulong OfBricks(HybridWorld hybrid, HashSet<int> known)
        {
            ulong sum = Item((ulong)hybrid.CededBricks, 2);
            foreach (int b in known) if (hybrid.BrickCeded(b % hybrid.BricksX, b / hybrid.BricksX)) sum += Item((ulong)b, 1);
            return sum;
        }

        internal static ulong OfLooks(Dictionary<long, byte> looks)
        {
            ulong sum = 0;
            foreach (KeyValuePair<long, byte> look in looks) if (look.Value != SpanMaterials.Rock) sum += Item((ulong)look.Key, look.Value);
            return sum;
        }
    }

    /// <summary>
    /// The server's half of keeping every player's ground the same.
    ///
    /// Sends what the ground now IS, never what was done to it: a player's copy cannot drift by applying a
    /// rule slightly differently, and has no rules to cheat with. Only what changed goes out, and someone
    /// joining is sent the whole of it once. What is in a block is never sent, only how much ore shows on
    /// walls that are open to the air.
    ///
    /// Everything joined is told about every change, near or far. Fine for a few players; a hundred will
    /// need it narrowed to what is near each.
    /// </summary>
    public sealed class GroundSender
    {
        readonly TerrainWorld _world;
        readonly HybridWorld _hybrid;

        // What players have been told, so a change is found by comparison and nothing is sent twice.
        readonly Dictionary<int, ushort> _heights = new Dictionary<int, ushort>();
        readonly Dictionary<int, ulong> _columns = new Dictionary<int, ulong>();
        readonly HashSet<int> _bricks = new HashSet<int>();
        readonly Dictionary<long, byte> _looks = new Dictionary<long, byte>();

        readonly List<int> _newHeights = new List<int>(), _newColumns = new List<int>(), _newBricks = new List<int>();
        readonly List<long> _newLooks = new List<long>();
        readonly HashSet<int> _candidates = new HashSet<int>(), _cells = new HashSet<int>();
        readonly Dictionary<long, bool> _air = new Dictionary<long, bool>();

        public GroundSender(TerrainWorld world)
        {
            _world = world;
            _hybrid = world.Hybrid;
            world.Grid.TrackChanges();
        }

        public int Columns { get { return _columns.Count; } }

        /// <summary>One message with everything that changed, or null. Call before collision clears the server's lists.</summary>
        public byte[] Changes(DigServer server)
        {
            _newHeights.Clear(); _newColumns.Clear(); _newBricks.Clear(); _newLooks.Clear();

            HeightGrid grid = _world.Grid;
            foreach (RectInt r in server.SurfaceChanges)
                for (int vz = Mathf.Max(0, r.yMin); vz <= Mathf.Min(grid.CellsZ, r.yMax); vz++)
                    for (int vx = Mathf.Max(0, r.xMin); vx <= Mathf.Min(grid.CellsX, r.xMax); vx++)
                    {
                        int i = vz * grid.VertsX + vx;
                        ushort now = grid.GetRaw(vx, vz), told;
                        if (!_heights.TryGetValue(i, out told)) told = grid.OriginalRaw(vx, vz);
                        if (now == told) continue;
                        _heights[i] = now;
                        _newHeights.Add(i);
                    }

            Collect(server.BrickChanges);
            return _newHeights.Count + _newColumns.Count + _newBricks.Count + _newLooks.Count == 0
                ? null : Encode(_newHeights, _newBricks, _newColumns, _newLooks);
        }

        void Collect(IEnumerable<int> bricks)
        {
            _candidates.Clear();
            int per = _hybrid.ColumnsPerBrick;

            foreach (int brick in bricks)
            {
                int bx = brick % _hybrid.BricksX, bz = brick / _hybrid.BricksX;
                bool fresh = _hybrid.BrickCeded(bx, bz) && _bricks.Add(brick);
                if (fresh) _newBricks.Add(brick);

                // A newly dug brick brings the ring of columns around it, which its walls are drawn against.
                int ring = fresh ? 1 : 0;
                for (int z = bz * per - ring; z < (bz + 1) * per + ring; z++)
                    for (int x = bx * per - ring; x < (bx + 1) * per + ring; x++)
                    {
                        if (!_hybrid.Spans.InBounds(x, z)) continue;
                        int column = z * _hybrid.Spans.ColumnsX + x;
                        if (fresh && !_columns.ContainsKey(column)) _columns[column] = 0;
                        if (_columns.ContainsKey(column)) _candidates.Add(column);
                    }
            }

            foreach (int column in _candidates)
            {
                ulong now = GroundDigest.Column(_hybrid, column);
                if (_columns[column] == now) continue;
                _columns[column] = now;
                _newColumns.Add(column);
            }
            CollectLooks();
        }

        /// <summary>What shows on walls: every block with air in it or beside it, near a column that changed.</summary>
        void CollectLooks()
        {
            _cells.Clear();
            _air.Clear();
            int per = _hybrid.ColumnsPerCell, across = _hybrid.Ground.CellsX;

            foreach (int column in _newColumns)
            {
                int cx = column % _hybrid.Spans.ColumnsX / per, cz = column / _hybrid.Spans.ColumnsX / per;
                for (int j = -1; j <= 1; j++)
                    for (int i = -1; i <= 1; i++)
                    {
                        int x = cx + i, z = cz + j;
                        if (x < 0 || z < 0 || x >= across || z >= _hybrid.Ground.CellsZ) continue;
                        if (_columns.ContainsKey(z * per * _hybrid.Spans.ColumnsX + x * per)) _cells.Add(z * across + x);
                    }
            }

            foreach (int cell in _cells)
            {
                int cx = cell % across, cz = cell / across;
                int lowest = int.MaxValue, highest = int.MinValue;
                for (int j = -1; j <= 1; j++)
                    for (int i = -1; i <= 1; i++) Reach(cx + i, cz + j, i == 0 && j == 0, ref lowest, ref highest);
                if (highest == int.MinValue) continue;

                for (int level = GroundBlocks.LevelOf(lowest) - 1; level <= GroundBlocks.LevelOf(highest); level++)
                {
                    if (!Air(cx, cz, level) && !Air(cx - 1, cz, level) && !Air(cx + 1, cz, level) && !Air(cx, cz - 1, level)
                        && !Air(cx, cz + 1, level) && !Air(cx, cz, level - 1) && !Air(cx, cz, level + 1)) continue;

                    byte look = _hybrid.Blocks.SlotAt(cx * per, cz * per, level * GroundBlocks.BlockMm, SpanMaterials.Rock), told;
                    long key = _hybrid.Blocks.Key(cx, cz, level);
                    if (!_looks.TryGetValue(key, out told)) told = SpanMaterials.Rock;
                    if (look == told) continue;
                    _looks[key] = look;
                    _newLooks.Add(key);
                }
            }
        }

        /// <summary>The lowest air near a cell, and the top of its own ground.</summary>
        void Reach(int cx, int cz, bool own, ref int lowest, ref int highest)
        {
            int per = _hybrid.ColumnsPerCell;
            for (int j = 0; j < per; j++)
                for (int i = 0; i < per; i++)
                {
                    int x = cx * per + i, z = cz * per + j;
                    if (!_hybrid.Spans.InBounds(x, z) || !_hybrid.IsMaterialised(x, z)) continue;
                    List<MaterialSpan> spans = _hybrid.Spans.Column(x, z);
                    int solid = _hybrid.Spans.FloorMm;
                    for (int s = 0; s < spans.Count && spans[s].BottomMm <= solid; s++) solid = spans[s].TopMm;
                    lowest = Mathf.Min(lowest, solid);
                    if (own && spans.Count > 0) highest = Mathf.Max(highest, spans[spans.Count - 1].TopMm);
                }
        }

        bool Air(int cx, int cz, int level)
        {
            if (cx < 0 || cz < 0 || cx >= _hybrid.Ground.CellsX || cz >= _hybrid.Ground.CellsZ) return false;
            long key = _hybrid.Blocks.Key(cx, cz, level);
            bool air;
            if (_air.TryGetValue(key, out air)) return air;

            int per = _hybrid.ColumnsPerCell, lo = level * GroundBlocks.BlockMm, hi = lo + GroundBlocks.BlockMm;
            for (int j = 0; j < per && !air; j++)
                for (int i = 0; i < per && !air; i++)
                {
                    int x = cx * per + i, z = cz * per + j;
                    if (!_hybrid.IsMaterialised(x, z)) { air = hi > _hybrid.SurfaceMmAt(x, z); continue; }
                    int solid = 0;
                    List<MaterialSpan> spans = _hybrid.Spans.Column(x, z);
                    for (int s = 0; s < spans.Count; s++) solid += Mathf.Max(0, Mathf.Min(spans[s].TopMm, hi) - Mathf.Max(spans[s].BottomMm, lo));
                    air = solid < GroundBlocks.BlockMm;
                }
            return _air[key] = air;
        }

        /// <summary>
        /// All of it, for someone joining, in messages small enough to show progress between. Take it after
        /// Changes in the same update, so what follows is exactly what this lacks.
        /// </summary>
        public List<byte[]> Everything()
        {
            const int batch = 2000;
            var messages = new List<byte[]>();
            var heights = new List<int>();
            foreach (KeyValuePair<int, ushort> v in _world.Grid.Changed) heights.Add(v.Key);
            var none = new List<int>();
            var noLooks = new List<long>();

            for (int i = 0; i < heights.Count; i += batch)
                messages.Add(Encode(heights.GetRange(i, Mathf.Min(batch, heights.Count - i)), none, none, noLooks));
            if (_bricks.Count > 0) messages.Add(Encode(none, new List<int>(_bricks), none, noLooks));

            var columns = new List<int>(_columns.Keys);
            columns.Sort();
            for (int i = 0; i < columns.Count; i += batch)
                messages.Add(Encode(none, none, columns.GetRange(i, Mathf.Min(batch, columns.Count - i)), noLooks));

            var looks = new List<long>();
            foreach (KeyValuePair<long, byte> look in _looks) if (look.Value != SpanMaterials.Rock) looks.Add(look.Key);
            for (int i = 0; i < looks.Count; i += batch)
                messages.Add(Encode(none, none, none, looks.GetRange(i, Mathf.Min(batch, looks.Count - i))));
            return messages;
        }

        /// <summary>Taken from the world itself, not from what was sent, so a change that was missed shows up.</summary>
        public GroundDigest Digest()
        {
            var d = new GroundDigest { Heights = GroundDigest.OfHeights(_world.Grid), Looks = GroundDigest.OfLooks(_looks) };
            foreach (int column in _columns.Keys) d.Columns += GroundDigest.Column(_hybrid, column);
            d.Bricks = GroundDigest.OfBricks(_hybrid, _bricks);
            return d;
        }

        byte[] Encode(List<int> heights, List<int> bricks, List<int> columns, List<long> looks)
        {
            var w = new NetWriter();
            w.Byte((byte)NetMessage.Ground);
            HeightGrid grid = _world.Grid;
            heights.Sort(); bricks.Sort(); columns.Sort(); looks.Sort();   // sorted, the gaps between them are short numbers

            w.Count(heights.Count);
            int last = 0;
            foreach (int i in heights)
            {
                w.Count(i - last);
                w.UShort(grid.GetRaw(i % grid.VertsX, i / grid.VertsX));
                last = i;
            }

            w.Count(bricks.Count);
            last = 0;
            foreach (int b in bricks) { w.Count(b - last); last = b; }

            w.Count(columns.Count);
            last = 0;
            int floor = _hybrid.Spans.FloorMm;
            foreach (int c in columns)
            {
                int x = c % _hybrid.Spans.ColumnsX, z = c / _hybrid.Spans.ColumnsX;
                w.Count(c - last);
                last = c;
                w.Count(_hybrid.TopMm(x, z) - floor);

                List<MaterialSpan> spans = _hybrid.Spans.Column(x, z);
                w.Count(spans.Count);
                int top = floor;
                for (int s = 0; s < spans.Count; s++)
                {
                    w.Count(spans[s].BottomMm - top);
                    w.Count(spans[s].HeightMm);
                    w.Byte(spans[s].Material);
                    top = spans[s].TopMm;
                }
            }

            w.Count(looks.Count);
            long lastLook = 0;
            foreach (long key in looks)
            {
                w.Count((ulong)(key - lastLook));
                w.Byte(_looks[key]);
                lastLook = key;
            }
            return w.ToArray();
        }
    }

    /// <summary>A player's half: puts what the server says into their own copy of the world. Decides nothing.</summary>
    public sealed class GroundReceiver
    {
        readonly TerrainWorld _world;
        readonly HybridWorld _hybrid;

        readonly HashSet<int> _bricks = new HashSet<int>();

        /// <summary>Surface that moved since the last ClearChanges. Bricks to redraw are in the world's own Dirty.</summary>
        public readonly List<RectInt> SurfaceChanges = new List<RectInt>();

        public GroundReceiver(TerrainWorld world)
        {
            _world = world;
            _hybrid = world.Hybrid;
            world.Grid.TrackChanges();
            _hybrid.Blocks.Told = new Dictionary<long, byte>();
        }

        public void Apply(NetReader r)
        {
            HeightGrid grid = _world.Grid;
            int at = 0;
            for (int n = r.Items(3); n > 0; n--)
            {
                at = Step(at, r.Int(), grid.VertsX * grid.VertsZ);
                int vx = at % grid.VertsX, vz = at / grid.VertsX;
                grid.SetRaw(vx, vz, r.UShort());
                NoteSurface(vx, vz);
            }

            at = 0;
            for (int n = r.Items(1); n > 0; n--)
            {
                at = Step(at, r.Int(), _hybrid.BricksX * _hybrid.BricksZ);
                _hybrid.ReceiveCeded(at);
                _bricks.Add(at);
            }

            at = 0;
            var spans = new List<MaterialSpan>();
            for (int n = r.Items(3); n > 0; n--)
            {
                at = Step(at, r.Int(), _hybrid.Spans.ColumnsX * _hybrid.Spans.ColumnsZ);
                int surface = checked(_hybrid.Spans.FloorMm + r.Int()), top = _hybrid.Spans.FloorMm;
                spans.Clear();
                for (int s = r.Items(3); s > 0; s--)
                {
                    int bottom = checked(top + r.Int());
                    top = checked(bottom + r.Int());
                    byte material = r.Byte();
                    if (material >= SpanMaterials.Solids || top == bottom) throw new InvalidDataException("no such ground");
                    spans.Add(new MaterialSpan(bottom, top, material));
                }
                _hybrid.ReceiveColumn(at % _hybrid.Spans.ColumnsX, at / _hybrid.Spans.ColumnsX, surface, spans);
            }

            long key = 0;
            for (int n = r.Items(2); n > 0; n--)
            {
                key += (long)r.Long();
                byte look = r.Byte();
                if (look >= SpanMaterials.Slots) throw new InvalidDataException("no such look");
                _hybrid.Blocks.Told[key] = look;
                int cx, cz, level;
                _hybrid.Blocks.FromKey(key, out cx, out cz, out level);
                _hybrid.RedrawColumn(cx * _hybrid.ColumnsPerCell, cz * _hybrid.ColumnsPerCell);
            }
        }

        /// <summary>
        /// Neighbouring plots share a rectangle; distant ones never do. One message can hold a shovel from
        /// each end of the map, and a rectangle around both would redraw everything between.
        /// </summary>
        void NoteSurface(int vx, int vz)
        {
            const int join = 4, largest = 32;
            HeightGrid grid = _world.Grid;
            // A plot's height reaches a cell and a half either way.
            int x0 = Mathf.Max(0, vx - 2), z0 = Mathf.Max(0, vz - 2), x1 = Mathf.Min(grid.CellsX, vx + 2), z1 = Mathf.Min(grid.CellsZ, vz + 2);
            for (int i = SurfaceChanges.Count - 1; i >= 0; i--)
            {
                RectInt r = SurfaceChanges[i];
                if (x0 > r.xMax + join || x1 < r.xMin - join || z0 > r.yMax + join || z1 < r.yMin - join) continue;
                int nx0 = Mathf.Min(x0, r.xMin), nz0 = Mathf.Min(z0, r.yMin), nx1 = Mathf.Max(x1, r.xMax), nz1 = Mathf.Max(z1, r.yMax);
                if (nx1 - nx0 > largest || nz1 - nz0 > largest) continue;
                SurfaceChanges[i] = new RectInt(nx0, nz0, nx1 - nx0, nz1 - nz0);
                return;
            }
            SurfaceChanges.Add(new RectInt(x0, z0, x1 - x0, z1 - z0));
        }

        static int Step(int at, int by, int end)
        {
            long next = (long)at + by;
            if (next >= end) throw new InvalidDataException("off the edge of the world");
            return (int)next;
        }

        public GroundDigest Digest()
        {
            var d = new GroundDigest { Heights = GroundDigest.OfHeights(_world.Grid), Looks = GroundDigest.OfLooks(_hybrid.Blocks.Told) };
            foreach (int column in _hybrid.StoredColumns) d.Columns += GroundDigest.Column(_hybrid, column);
            d.Bricks = GroundDigest.OfBricks(_hybrid, _bricks);
            return d;
        }
    }

    /// <summary>
    /// What one connection has been told, and nothing else: enough to check that it was told everything,
    /// for a hundredth of the memory of a world. For bots, which share one world to look at.
    /// </summary>
    public sealed class GroundPicture
    {
        readonly HeightGrid _original;
        readonly int _floor;
        readonly Dictionary<int, ushort> _heights = new Dictionary<int, ushort>();
        readonly Dictionary<int, ulong> _columns = new Dictionary<int, ulong>();
        readonly HashSet<int> _bricks = new HashSet<int>();
        readonly Dictionary<long, byte> _looks = new Dictionary<long, byte>();

        public GroundPicture(TerrainWorld world) { _original = world.Grid; _floor = world.Hybrid.Spans.FloorMm; }

        public void Apply(NetReader r)
        {
            int at = 0;
            for (int n = r.Items(3); n > 0; n--) { at += r.Int(); _heights[at] = r.UShort(); }
            at = 0;
            for (int n = r.Items(1); n > 0; n--) { at += r.Int(); _bricks.Add(at); }
            at = 0;
            for (int n = r.Items(3); n > 0; n--)
            {
                at += r.Int();
                int top = _floor;
                ulong h = GroundDigest.Item((ulong)at, (uint)(_floor + r.Int()));
                for (int s = r.Items(3); s > 0; s--)
                {
                    int bottom = top + r.Int();
                    top = bottom + r.Int();
                    h = GroundDigest.Item(h, (ulong)(uint)bottom << 32 ^ (uint)top ^ (ulong)r.Byte() << 56);
                }
                _columns[at] = h;
            }
            long key = 0;
            for (int n = r.Items(2); n > 0; n--) { key += (long)r.Long(); _looks[key] = r.Byte(); }
        }

        public GroundDigest Digest()
        {
            var d = new GroundDigest { Bricks = GroundDigest.Item((ulong)_bricks.Count, 2), Looks = GroundDigest.OfLooks(_looks) };
            foreach (KeyValuePair<int, ushort> v in _heights)
                if (v.Value != _original.OriginalRaw(v.Key % _original.VertsX, v.Key / _original.VertsX)) d.Heights += GroundDigest.Item((ulong)v.Key, v.Value);
            foreach (ulong h in _columns.Values) d.Columns += h;
            foreach (int b in _bricks) d.Bricks += GroundDigest.Item((ulong)b, 1);
            return d;
        }
    }
}
