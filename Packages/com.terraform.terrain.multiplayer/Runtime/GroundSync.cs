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

        public void Write(ByteWriter w) { w.Count(Heights); w.Count(Columns); w.Count(Bricks); w.Count(Looks); }

        public static GroundDigest Read(ByteReader r)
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
            SpanColumn spans = hybrid.Spans.Column(x, z);
            for (int i = 0; i < spans.Count; i++)
                h = Item(h, (ulong)(uint)spans[i].BottomMm << 32 ^ (uint)spans[i].TopMm ^ (ulong)spans[i].Material << 56);
            return h;
        }

        internal static ulong OfHeights(HeightGrid grid)
        {
            ulong sum = 0;
            foreach (KeyValuePair<int, ushort> v in grid.Changed)
                sum += Item((ulong)v.Key, grid.GetStored(v.Key % grid.VertsX, v.Key / grid.VertsX));
            return sum;
        }

        /// <summary>Over the bricks known about, with the world's own count so that one nobody noted still shows.</summary>
        internal static ulong OfBricks(HybridWorld hybrid, HashSet<int> known)
        {
            ulong sum = Item((ulong)hybrid.CededBricks, 2);
            foreach (int b in known) if (hybrid.BrickCeded(b % hybrid.BricksX, b / hybrid.BricksX)) sum += Item((ulong)b, 1);
            return sum;
        }

        internal static ulong OfLooks(IEnumerable<KeyValuePair<long, byte>> looks)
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
        readonly PagedGrid<ulong> _columns;                 // 0: not theirs to know about yet. 1: about to be told
        const ulong Untold = 1;

        // The digest of what players were told, kept up as they are told it. Working it out afresh reads
        // everything ever dug, which in an old world would stop the server for seconds each time.
        ulong _heightSum, _columnSum, _lookSum;

        ulong HeightItem(int i, ushort raw)
        {
            HeightGrid g = _world.Grid;
            return raw == g.OriginalRaw(i % g.VertsX, i / g.VertsX) ? 0 : GroundDigest.Item((ulong)i, raw);
        }

        readonly HashSet<int> _bricks = new HashSet<int>();
        readonly ShardedMap<byte> _looks = new ShardedMap<byte>();

        readonly List<int> _newHeights = new List<int>(), _newColumns = new List<int>(), _newBricks = new List<int>();
        readonly List<long> _newLooks = new List<long>();
        readonly HashSet<int> _candidates = new HashSet<int>(), _cells = new HashSet<int>();
        readonly Dictionary<int, CellAir> _air = new Dictionary<int, CellAir>();

        public GroundSender(TerrainWorld world)
        {
            _world = world;
            _hybrid = world.Hybrid;
            _columns = new PagedGrid<ulong>(_hybrid.Spans.ColumnsX, _hybrid.Spans.ColumnsZ, 0);
            if (!world.Grid.Tracking) world.Grid.TrackChanges();

            // Ground a saved world was dug into before anyone here had joined.
            foreach (KeyValuePair<int, ushort> v in world.Grid.Changed)
            {
                ushort raw = _heights[v.Key] = world.Grid.GetStored(v.Key % world.Grid.VertsX, v.Key / world.Grid.VertsX);
                _heightSum += HeightItem(v.Key, raw);
            }
            var dug = new List<int>();
            for (int b = 0; b < _hybrid.BricksX * _hybrid.BricksZ; b++)
                if (_hybrid.BrickCeded(b % _hybrid.BricksX, b / _hybrid.BricksX)) dug.Add(b);
            // A few at a time: gathering all of an old world at once would leave behind lists as big as the world.
            const int batch = 64;
            for (int i = 0; i < dug.Count; i += batch)
            {
                CollectColumns(dug.GetRange(i, Mathf.Min(batch, dug.Count - i)));
                _newColumns.Clear(); _newBricks.Clear();
            }
            // Then the walls, once for each cell now that every column is known.
            int cells = _hybrid.CellsPerBrick;
            for (int i = 0; i < dug.Count; i += batch)
            {
                _cells.Clear();
                for (int n = i; n < Mathf.Min(i + batch, dug.Count); n++)
                {
                    int cx = dug[n] % _hybrid.BricksX * cells, cz = dug[n] / _hybrid.BricksX * cells;
                    for (int z = cz - 1; z <= cz + cells; z++)
                        for (int x = cx - 1; x <= cx + cells; x++)
                        {
                            bool ring = x < cx || z < cz || x >= cx + cells || z >= cz + cells;
                            if (x >= 0 && z >= 0 && x < _hybrid.Ground.CellsX && z < _hybrid.Ground.CellsZ && !(ring && _hybrid.CellCeded(x, z))) AddCell(x, z);
                        }
                }
                Look();
                _newLooks.Clear();
            }
        }

        public int Columns { get; private set; }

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
                        ushort now = grid.GetStored(vx, vz), told;
                        if (!_heights.TryGetValue(i, out told)) told = grid.OriginalRaw(vx, vz);
                        if (now == told) continue;
                        _heightSum += HeightItem(i, now) - HeightItem(i, told);
                        _heights[i] = now;
                        _newHeights.Add(i);
                    }

            Collect(server.BrickChanges);
            return _newHeights.Count + _newColumns.Count + _newBricks.Count + _newLooks.Count == 0
                ? null : Encode(_newHeights, _newBricks, _newColumns, _newLooks);
        }

        void Collect(IEnumerable<int> bricks)
        {
            CollectColumns(bricks);
            CollectLooks();
        }

        void CollectColumns(IEnumerable<int> bricks)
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
                        if (_columns[column] == 0)
                        {
                            if (!fresh) continue;
                            _columns[column] = Untold;
                            Columns++;
                        }
                        _candidates.Add(column);
                    }
            }

            foreach (int column in _candidates)
            {
                ulong now = GroundDigest.Column(_hybrid, column);
                ulong told = _columns[column];
                if (told == now) continue;
                _columnSum += now - (told == Untold ? 0 : told);
                _columns[column] = now;
                _newColumns.Add(column);
            }
        }

        /// <summary>What shows on walls: every block with air in it or beside it, near a column that changed.</summary>
        void CollectLooks()
        {
            _cells.Clear();
            int per = _hybrid.ColumnsPerCell, across = _hybrid.Ground.CellsX;

            foreach (int column in _newColumns)
            {
                int cx = column % _hybrid.Spans.ColumnsX / per, cz = column / _hybrid.Spans.ColumnsX / per;
                for (int j = -1; j <= 1; j++)
                    for (int i = -1; i <= 1; i++)
                    {
                        int x = cx + i, z = cz + j;
                        if (x < 0 || z < 0 || x >= across || z >= _hybrid.Ground.CellsZ) continue;
                        AddCell(x, z);
                    }
            }
            Look();
        }

        /// <summary>Only cells players have been told about: the rest are still whole ground to them.</summary>
        void AddCell(int cx, int cz)
        {
            int per = _hybrid.ColumnsPerCell;
            if (_columns[cz * per * _hybrid.Spans.ColumnsX + cx * per] != 0) _cells.Add(cz * _hybrid.Ground.CellsX + cx);
        }

        void Look()
        {
            _air.Clear();
            int per = _hybrid.ColumnsPerCell, across = _hybrid.Ground.CellsX;
            foreach (int cell in _cells)
            {
                int cx = cell % across, cz = cell / across;
                CellAir own = AirOf(cx, cz);
                if (own.Highest == int.MinValue) continue;

                int lowest = int.MaxValue;
                for (int j = -1; j <= 1; j++)
                    for (int i = -1; i <= 1; i++) lowest = Mathf.Min(lowest, AirOf(cx + i, cz + j).Lowest);
                bool vein = _hybrid.Blocks.VeinNear(cx, cz);
                CellAir west = AirOf(cx - 1, cz), east = AirOf(cx + 1, cz), south = AirOf(cx, cz - 1), north = AirOf(cx, cz + 1);

                for (int level = GroundBlocks.LevelOf(lowest) - 1; level <= GroundBlocks.LevelOf(own.Highest); level++)
                {
                    if (!own.At(level) && !west.At(level) && !east.At(level) && !south.At(level) && !north.At(level)
                        && !own.At(level - 1) && !own.At(level + 1)) continue;

                    long key = _hybrid.Blocks.Key(cx, cz, level);
                    BlockMix worked;
                    byte look = vein || _hybrid.Blocks.TryChanged(key, out worked)
                        ? _hybrid.Blocks.SlotAt(cx * per, cz * per, level * GroundBlocks.BlockMm, SpanMaterials.Rock) : SpanMaterials.Rock, told;
                    if (!_looks.TryGetValue(key, out told)) told = SpanMaterials.Rock;
                    if (look == told) continue;
                    _lookSum += LookItem(key, look) - LookItem(key, told);
                    _looks[key] = look;
                    _newLooks.Add(key);
                }
            }
            _airUsed = 0;
        }

        /// <summary>Which half-metre levels of one cell have any air in them. Read once from its columns, then asked many times.</summary>
        sealed class CellAir
        {
            /// <summary>The lowest air in ground that has been dug near, and the top of it.</summary>
            public int Lowest, Highest;

            int _from, _above, _below;
            readonly List<ulong> _bits = new List<ulong>();

            public void Clear(int from) { Lowest = _above = int.MaxValue; Highest = _below = int.MinValue; _from = from; _bits.Clear(); }
            public void Above(int level) { _above = Mathf.Min(_above, level); }
            public void Below(int level) { _below = Mathf.Max(_below, level); }

            public void Between(int first, int last)
            {
                for (int i = first - _from; i <= last - _from; i++)
                {
                    while (_bits.Count <= i >> 6) _bits.Add(0);
                    _bits[i >> 6] |= 1UL << (i & 63);
                }
            }

            public bool At(int level)
            {
                if (level >= _above || level <= _below) return true;
                int i = level - _from;
                return i >= 0 && i >> 6 < _bits.Count && (_bits[i >> 6] >> (i & 63) & 1) != 0;
            }
        }

        readonly List<CellAir> _airPool = new List<CellAir>();
        int _airUsed;

        // Off the edge of the world there is nothing, not even air.
        static readonly CellAir Outside = Nothing();
        static CellAir Nothing() { var a = new CellAir(); a.Clear(0); return a; }

        CellAir AirOf(int cx, int cz)
        {
            if (cx < 0 || cz < 0 || cx >= _hybrid.Ground.CellsX || cz >= _hybrid.Ground.CellsZ) return Outside;
            int cell = cz * _hybrid.Ground.CellsX + cx;
            CellAir air;
            if (_air.TryGetValue(cell, out air)) return air;

            if (_airUsed == _airPool.Count) _airPool.Add(new CellAir());
            _air[cell] = air = _airPool[_airUsed++];
            int per = _hybrid.ColumnsPerCell, floor = _hybrid.Spans.FloorMm;
            air.Clear(GroundBlocks.LevelOf(floor));

            for (int j = 0; j < per; j++)
                for (int i = 0; i < per; i++)
                {
                    int x = cx * per + i, z = cz * per + j;
                    if (!_hybrid.IsMaterialised(x, z)) { air.Above(GroundBlocks.LevelOf(_hybrid.SurfaceMmAt(x, z))); continue; }

                    SpanColumn spans = _hybrid.Spans.Column(x, z);
                    if (spans.Count == 0) { air.Above(int.MinValue); air.Lowest = Mathf.Min(air.Lowest, floor); continue; }

                    int solid = floor, top = spans[0].BottomMm;
                    bool open = false;
                    air.Below(GroundBlocks.LevelOf(top - 1));
                    foreach (MaterialSpan s in spans)
                    {
                        if (s.BottomMm > top) air.Between(GroundBlocks.LevelOf(top), GroundBlocks.LevelOf(s.BottomMm - 1));
                        if (s.BottomMm > solid) open = true;
                        if (!open) solid = s.TopMm;
                        top = s.TopMm;
                    }
                    air.Above(GroundBlocks.LevelOf(top));
                    air.Lowest = Mathf.Min(air.Lowest, solid);
                    air.Highest = Mathf.Max(air.Highest, top);
                }
            return air;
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

            var columns = new List<int>(Columns);
            foreach (KeyValuePair<int, ulong> c in _columns.Pages) if (c.Value != 0) columns.Add(c.Key);
            columns.Sort();
            for (int i = 0; i < columns.Count; i += batch)
                messages.Add(Encode(none, none, columns.GetRange(i, Mathf.Min(batch, columns.Count - i)), noLooks));

            var looks = new List<long>();
            foreach (KeyValuePair<long, byte> look in _looks) if (look.Value != SpanMaterials.Rock) looks.Add(look.Key);
            for (int i = 0; i < looks.Count; i += batch)
                messages.Add(Encode(none, none, none, looks.GetRange(i, Mathf.Min(batch, looks.Count - i))));
            return messages;
        }

        static ulong LookItem(long key, byte look) { return look == SpanMaterials.Rock ? 0 : GroundDigest.Item((ulong)key, look); }

        /// <summary>What players should have, at no cost however much has been dug. Good for checking them, not this.</summary>
        public GroundDigest Told()
        {
            return new GroundDigest { Heights = _heightSum, Columns = _columnSum, Looks = _lookSum, Bricks = GroundDigest.OfBricks(_hybrid, _bricks) };
        }

        /// <summary>
        /// Taken from the world itself, not from what was sent, so a change that was missed shows up. It reads
        /// everything ever dug: for tests.
        /// </summary>
        public GroundDigest Digest()
        {
            var d = new GroundDigest { Heights = GroundDigest.OfHeights(_world.Grid), Looks = GroundDigest.OfLooks(_looks) };
            foreach (KeyValuePair<int, ulong> c in _columns.Pages) if (c.Value != 0) d.Columns += GroundDigest.Column(_hybrid, c.Key);
            d.Bricks = GroundDigest.OfBricks(_hybrid, _bricks);
            return d;
        }

        byte[] Encode(List<int> heights, List<int> bricks, List<int> columns, List<long> looks)
        {
            var w = new ByteWriter();
            w.Byte((byte)NetMessage.Ground);
            HeightGrid grid = _world.Grid;
            heights.Sort(); bricks.Sort(); columns.Sort(); looks.Sort();   // sorted, the gaps between them are short numbers

            w.Count(heights.Count);
            int last = 0;
            foreach (int i in heights)
            {
                w.Count(i - last);
                w.UShort(grid.GetStored(i % grid.VertsX, i / grid.VertsX));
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

                SpanColumn spans = _hybrid.Spans.Column(x, z);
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

        public void Apply(ByteReader r)
        {
            HeightGrid grid = _world.Grid;
            int at = 0;
            for (int n = r.Items(3); n > 0; n--)
            {
                at = Step(at, r.Int(), grid.VertsX * grid.VertsZ);
                int vx = at % grid.VertsX, vz = at / grid.VertsX;
                grid.SetStored(vx, vz, r.UShort());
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

        /// <summary>Written down, to hold against a save after the server has been killed.</summary>
        public void Dump(TextWriter to)
        {
            foreach (KeyValuePair<int, ushort> h in _heights) to.WriteLine("H " + h.Key + " " + h.Value);
            foreach (KeyValuePair<int, ulong> c in _columns) to.WriteLine("C " + c.Key + " " + c.Value.ToString("x16"));
        }

        public GroundPicture(TerrainWorld world) { _original = world.Grid; _floor = world.Hybrid.Spans.FloorMm; }

        public void Apply(ByteReader r)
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
