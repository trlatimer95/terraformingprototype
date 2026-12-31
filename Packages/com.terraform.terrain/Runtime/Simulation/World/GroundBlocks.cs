using System.Collections.Generic;
using UnityEngine;
using Terraform.Core;
using Terraform.Span;

namespace Terraform.Simulation
{
    /// <summary>
    /// What the ground holds, block by block: 1 x 1 x 0.5 m, twenty units each. Section 5 of
    /// Docs/terrain-spec.md.
    ///
    /// The spans say where there is ground and which layer it is. This says what is in it. A block
    /// nobody has touched is worked out when asked for, from its layers and the vein field; one that
    /// has been dug or built on is remembered, because by then its contents are history and not
    /// something a formula can give back.
    ///
    /// The count is the truth and the shape follows it. Every unit a tool takes comes out of a
    /// block, every unit dropped goes into one, and a block dug away gives up exactly what it held.
    ///
    /// Server state. A client is told about blocks it has exposed, never handed this.
    /// </summary>
    public sealed class GroundBlocks : IBlockSkin
    {
        public const int UnitsPerBlock = 20;
        public const int BlockMm = 500;

        /// <summary>Units in one height step of one plot: a shovel is two steps, so four units.</summary>
        public const int UnitsPerHeightUnit = UnitsPerBlock * 50 / BlockMm;

        readonly HybridWorld _hybrid;
        readonly ShardedMap<BlockMix> _changed = new ShardedMap<BlockMix>();
        readonly float[] _grades = new float[OreField.OreCount];

        // Natural ore at a block, for drawing. Only a cache: cleared whenever it grows large.
        readonly Dictionary<long, byte> _slots = new Dictionary<long, byte>();

        public GroundBlocks(HybridWorld hybrid) { _hybrid = hybrid; }

        /// <summary>Blocks remembered because they were worked. Everything a save would hold.</summary>
        public int ChangedBlocks { get { return _changed.Count; } }
        public IEnumerable<KeyValuePair<long, BlockMix>> Changed { get { return _changed; } }

        /// <summary>Blocks written since a save last looked, or null when nothing is saving this ground.</summary>
        public HashSet<long> Touched;

        /// <summary>Remember what a block holds. A save uses this too, to put a world back.</summary>
        public void Put(long key, BlockMix mix)
        {
            if (Touched != null) Touched.Add(key);
            _changed[key] = mix;
        }

        public bool TryChanged(long key, out BlockMix mix) { return _changed.TryGetValue(key, out mix); }

        // ---- addressing -------------------------------------------------------------------

        const int LevelBias = 1 << 15;

        public static int LevelOf(int mm) { return mm >= 0 ? mm / BlockMm : -((BlockMm - 1 - mm) / BlockMm); }

        public long Key(int cx, int cz, int level)
        {
            return ((long)(cz * _hybrid.Ground.CellsX + cx) << 16) | (uint)(level + LevelBias);
        }

        public void FromKey(long key, out int cx, out int cz, out int level)
        {
            int cell = (int)(key >> 16);
            cx = cell % _hybrid.Ground.CellsX;
            cz = cell / _hybrid.Ground.CellsX;
            level = (int)(key & 0xFFFF) - LevelBias;
        }

        bool InWorld(int cx, int cz)
        {
            return cx >= 0 && cz >= 0 && cx < _hybrid.Ground.CellsX && cz < _hybrid.Ground.CellsZ;
        }

        /// <summary>Span millimetres summed over a cell's columns that make one full block.</summary>
        long FullMm { get { return (long)BlockMm * _hybrid.ColumnsPerCell * _hybrid.ColumnsPerCell; } }

        // ---- contents ---------------------------------------------------------------------

        /// <summary>What a block holds now.</summary>
        public BlockMix At(int cx, int cz, int level)
        {
            if (!InWorld(cx, cz)) return new BlockMix();
            BlockMix mix;
            return _changed.TryGetValue(Key(cx, cz, level), out mix) ? mix : Natural(cx, cz, level);
        }

        /// <summary>Solid ground in a block, in span millimetres over its columns, by layer.</summary>
        long Solid(int cx, int cz, int level, out long topsoil, out long subsoil, out long rock)
        {
            topsoil = subsoil = rock = 0;
            int lo = level * BlockMm, hi = lo + BlockMm, per = _hybrid.ColumnsPerCell;

            for (int j = 0; j < per; j++)
            {
                for (int i = 0; i < per; i++)
                {
                    int colX = cx * per + i, colZ = cz * per + j;

                    if (!_hybrid.IsMaterialised(colX, colZ))
                    {
                        int top, soil, sub;
                        _hybrid.NaturalLayers(colX, colZ, out top, out soil, out sub);
                        topsoil += Overlap(soil, top, lo, hi);
                        subsoil += Overlap(sub, soil, lo, hi);
                        rock += Overlap(_hybrid.Spans.FloorMm, sub, lo, hi);
                        continue;
                    }

                    SpanColumn column = _hybrid.Spans.Column(colX, colZ);
                    for (int s = 0; s < column.Count; s++)
                    {
                        int mm = Overlap(column[s].BottomMm, column[s].TopMm, lo, hi);
                        if (column[s].Material == SpanMaterials.Topsoil) topsoil += mm;
                        else if (column[s].Material == SpanMaterials.Subsoil) subsoil += mm;
                        else rock += mm;
                    }
                }
            }

            return topsoil + subsoil + rock;
        }

        static int Overlap(int bottom, int top, int lo, int hi)
        {
            int a = bottom > lo ? bottom : lo, b = top < hi ? top : hi;
            return b > a ? b - a : 0;
        }

        int UnitsFor(long solidMm)
        {
            return (int)((solidMm * UnitsPerBlock * 2 + FullMm) / (FullMm * 2));
        }

        /// <summary>
        /// A block's contents as the world made them. Its layers share out the units by volume, ore
        /// takes its share from the rock only, and the leftovers of rounding go to whichever part
        /// was cut shortest, so the parts always add up.
        /// </summary>
        public BlockMix Natural(int cx, int cz, int level)
        {
            var mix = new BlockMix();
            long topsoil, subsoil, rock;
            long solid = Solid(cx, cz, level, out topsoil, out subsoil, out rock);
            int units = UnitsFor(solid);
            if (units == 0) return mix;

            var share = new double[SpanMaterials.Solids];
            share[SpanMaterials.Topsoil] = topsoil;
            share[SpanMaterials.Subsoil] = subsoil;
            share[SpanMaterials.Rock] = rock;

            if (rock > 0 && Grades(cx, cz, level))
            {
                // Four materials to a block at most: the layers present, then the richest ores.
                int room = 4 - (topsoil > 0 ? 1 : 0) - (subsoil > 0 ? 1 : 0) - 1;
                for (int n = 0; n < room; n++)
                {
                    int best = -1;
                    for (int o = 0; o < OreField.OreCount; o++)
                        if (_grades[o] > 0f && (best < 0 || _grades[o] > _grades[best])) best = o;
                    if (best < 0) break;

                    double ore = rock * (double)_grades[best];
                    share[SpanMaterials.FirstOre + best] = ore;
                    share[SpanMaterials.Rock] -= ore;
                    _grades[best] = 0f;
                }
            }

            int given = 0;
            for (int m = 0; m < share.Length; m++)
            {
                share[m] = share[m] * units / solid;
                int whole = (int)share[m];
                mix.Add(m, whole);
                share[m] -= whole;
                given += whole;
            }

            for (; given < units; given++)
            {
                int best = 0;
                for (int m = 1; m < share.Length; m++) if (share[m] > share[best] + 1e-9) best = m;
                mix.Add(best, 1);
                share[best] -= 1.0;
            }

            return mix;
        }

        /// <summary>Fill _grades for a block's middle. False when there is no ore there.</summary>
        bool Grades(int cx, int cz, int level)
        {
            if (!_hybrid.UseOreField || _hybrid.Ore == null) return false;

            IGroundSurface g = _hybrid.Ground;
            float depth = SpanGrid.ToMetres(_hybrid.RockHeadMm(cx, cz) - (level * BlockMm + BlockMm / 2));
            return _hybrid.Ore.GradesAt(g.Origin.x + (cx + 0.5f) * g.CellSize, depth,
                                        g.Origin.z + (cz + 0.5f) * g.CellSize, _grades);
        }

        /// <summary>Whether any vein comes near this cell, at any depth. Where none does, untouched rock is plain.</summary>
        public bool VeinNear(int cx, int cz)
        {
            if (!_hybrid.UseOreField || _hybrid.Ore == null) return false;
            IGroundSurface g = _hybrid.Ground;
            return _hybrid.Ore.AnyNear(g.Origin.x + (cx + 0.5f) * g.CellSize, g.Origin.z + (cz + 0.5f) * g.CellSize);
        }

        /// <summary>
        /// The richest ore of a block as a share of it, 0 to 1. Cheaper than the full contents: a
        /// block nobody has touched is judged on its vein alone, without measuring its layers.
        /// </summary>
        public float OreShare(int cx, int cz, int level, out byte ore)
        {
            ore = SpanMaterials.FirstOre;
            if (!InWorld(cx, cz)) return 0f;

            BlockMix mix;
            if (_changed.TryGetValue(Key(cx, cz, level), out mix))
            {
                int total = mix.Total;
                return total == 0 ? 0f : mix.RichestOre(out ore) / (float)total;
            }

            if (!Grades(cx, cz, level)) return 0f;
            float best = 0f;
            for (int o = 0; o < OreField.OreCount; o++)
                if (_grades[o] > best) { best = _grades[o]; ore = (byte)(SpanMaterials.FirstOre + o); }
            return best;
        }

        // ---- taking and giving ------------------------------------------------------------

        /// <summary>A block as it was before an edit, so what the edit moved can be settled after it.</summary>
        struct Before
        {
            public long Key;
            public int Cx, Cz, Level;
            public BlockMix Mix;
            public long Solid;
            public bool WasStored;
        }

        /// <summary>What one edit did to the blocks: enough to take it back exactly.</summary>
        public sealed class Receipt
        {
            /// <summary>Units taken from the ground, or put into it.</summary>
            public BlockMix Moved;
            public bool Taken;

            internal readonly List<long> Keys = new List<long>();
            internal readonly List<BlockMix> Was = new List<BlockMix>();
            internal readonly List<BlockMix> Became = new List<BlockMix>();
            internal readonly List<bool> WasStored = new List<bool>();
        }

        readonly List<Before> _before = new List<Before>();

        /// <summary>
        /// Note every block an edit might change, between two heights over a rectangle of cells. Call
        /// before the ground moves, then one of the Settle methods after.
        /// </summary>
        public void Watch(int cx0, int cz0, int cx1, int cz1, int bottomMm, int topMm)
        {
            _before.Clear();
            int first = LevelOf(Mathf.Max(bottomMm, _hybrid.Spans.FloorMm)), last = LevelOf(topMm);

            for (int cz = cz0; cz <= cz1; cz++)
            {
                for (int cx = cx0; cx <= cx1; cx++)
                {
                    if (!InWorld(cx, cz)) continue;
                    for (int level = first; level <= last; level++)
                    {
                        long a, b, c;
                        var before = new Before { Cx = cx, Cz = cz, Level = level, Key = Key(cx, cz, level) };
                        before.WasStored = _changed.TryGetValue(before.Key, out before.Mix);
                        if (!before.WasStored) before.Mix = Natural(cx, cz, level);
                        before.Solid = Solid(cx, cz, level, out a, out b, out c);
                        _before.Add(before);
                    }
                }
            }
        }

        /// <summary>
        /// After a swing: each block is brought down to the units its remaining ground is worth. One
        /// with no ground left gives up everything it had.
        /// </summary>
        public BlockMix SettleDug()
        {
            var taken = new BlockMix();
            for (int i = 0; i < _before.Count; i++)
            {
                Before b = _before[i];
                long x, y, z;
                long solid = Solid(b.Cx, b.Cz, b.Level, out x, out y, out z);
                if (solid == b.Solid) continue;

                BlockMix mix = b.Mix;
                int keep = UnitsFor(solid);
                for (int have = mix.Total; have > keep; have--) Draw(b.Key, ref mix, ref taken, have);
                Put(b.Key, mix);
            }
            _before.Clear();
            return taken;
        }

        /// <summary>
        /// After a shovel: exactly this many units leave the ground, or exactly this mix enters it,
        /// whichever blocks the smooth surface happened to spread the change over.
        ///
        /// A shovel moves a little of up to sixteen cells, never a whole unit of most of them. So the
        /// units come one at a time from whichever block holds most for the ground it has left, and
        /// go to whichever holds least. No block drifts far from its share and the total never drifts.
        /// </summary>
        public Receipt SettleShovel(int takeUnits, BlockMix give, bool even = false)
        {
            var receipt = new Receipt { Taken = takeUnits > 0 };
            int n = _before.Count;
            var mixes = new BlockMix[n];
            var surplus = new long[n];
            var totals = new int[n];
            var moved = new bool[n];

            for (int i = 0; i < n; i++)
            {
                Before b = _before[i];
                long x, y, z;
                long solid = Solid(b.Cx, b.Cz, b.Level, out x, out y, out z);
                mixes[i] = b.Mix;
                totals[i] = b.Mix.Total;
                surplus[i] = totals[i] * FullMm - solid * UnitsPerBlock;
                moved[i] = solid != b.Solid;
            }

            for (int u = 0; u < takeUnits; u++)
            {
                int best = -1;
                for (int i = 0; i < n; i++)
                    if (totals[i] > 0 && (best < 0 || Better(moved[i], surplus[i], moved[best], surplus[best]))) best = i;
                if (best < 0) break;

                Draw(_before[best].Key, ref mixes[best], ref receipt.Moved, totals[best]);
                totals[best]--;
                surplus[best] -= FullMm;
            }

            for (int m = 0; m < SpanMaterials.Solids; m++)
            {
                for (int u = give[m]; u > 0; u--)
                {
                    int best = -1;
                    for (int i = 0; i < n; i++)
                        if (best < 0 || Better(moved[i], -surplus[i], moved[best], -surplus[best])) best = i;
                    if (best < 0) break;

                    mixes[best].Add(m, 1);
                    receipt.Moved.Add(m, 1);
                    totals[best]++;
                    surplus[best] += FullMm;
                }
            }

            // Beside a flattened plot the ground changes shape by more than was dug or dropped. What a slope
            // lost on one side fills the other, so a block is not left full of air, or solid and empty.
            for (int guard = 0; even && guard < 4096; guard++)
            {
                int from = -1, to = -1;
                for (int i = 0; i < n; i++)
                {
                    if (totals[i] > 0 && (from < 0 || surplus[i] > surplus[from])) from = i;
                    if (to < 0 || surplus[i] < surplus[to]) to = i;
                }
                if (from < 0 || surplus[from] - surplus[to] <= FullMm) break;

                var unit = new BlockMix();
                Draw(_before[from].Key, ref mixes[from], ref unit, totals[from]);
                totals[from]--;
                surplus[from] -= FullMm;
                for (int m = 0; m < SpanMaterials.Solids; m++) mixes[to].Add(m, unit[m]);
                totals[to]++;
                surplus[to] += FullMm;
            }

            // Every block whose ground moved is remembered, not only those that gave a unit: worked
            // out afresh later, one left out could round the other way and make a unit from nothing.
            for (int i = 0; i < n; i++)
            {
                Before b = _before[i];
                if (!moved[i] && mixes[i].Bits == b.Mix.Bits) continue;

                Put(b.Key, mixes[i]);
                receipt.Keys.Add(b.Key);
                receipt.Was.Add(b.Mix);
                receipt.Became.Add(mixes[i]);
                receipt.WasStored.Add(b.WasStored);
            }

            _before.Clear();
            return receipt;
        }

        /// <summary>Blocks the edit really reached come first; the rest are only there to fall back on.</summary>
        static bool Better(bool moved, long surplus, bool thanMoved, long than)
        {
            return moved != thanMoved ? moved : surplus > than;
        }

        /// <summary>
        /// Take a shovel back. Restores the blocks exactly when nothing has touched them since, and
        /// returns what the player gives back or gets back. If something has, the shovel is reversed
        /// as a fresh one instead, which still balances. Watch must have been called first.
        /// </summary>
        public Receipt Reverse(Receipt done)
        {
            bool untouched = true;
            for (int i = 0; i < done.Keys.Count && untouched; i++)
            {
                BlockMix now;
                untouched = _changed.TryGetValue(done.Keys[i], out now) && now.Bits == done.Became[i].Bits;
            }

            if (!untouched)
                return done.Taken ? SettleShovel(0, done.Moved) : SettleShovel(done.Moved.Total, new BlockMix());

            for (int i = 0; i < done.Keys.Count; i++) Put(done.Keys[i], done.Was[i]);
            _before.Clear();
            return new Receipt { Moved = done.Moved, Taken = !done.Taken };
        }

        /// <summary>
        /// One unit out of a block. Which one is fixed by the world's seed, the block and how much is
        /// left in it: digging the same block again, or in smaller bites, cannot change the answer.
        /// </summary>
        void Draw(long key, ref BlockMix mix, ref BlockMix into, int have)
        {
            uint seed = _hybrid.Ore != null ? _hybrid.Ore.Seed : 1u;
            uint h = OreField.Hash(seed ^ OreField.Hash((uint)key ^ OreField.Hash((uint)(key >> 32) ^ (uint)have)));
            int pick = (int)(h % (uint)have);

            for (int m = 0; m < SpanMaterials.Solids; m++)
            {
                pick -= mix[m];
                if (pick >= 0) continue;
                mix.Remove(m, 1);
                into.Add(m, 1);
                return;
            }
        }

        // ---- drawing ----------------------------------------------------------------------

        /// <summary>From here up a block shows flecks, then plenty, then a solid seam.</summary>
        public const float Trace = 0.025f, Some = 0.15f, Rich = 0.4f;

        public static int Band(float share) { return share >= Rich ? 3 : share >= Some ? 2 : share >= Trace ? 1 : 0; }

        public int StepMm { get { return BlockMm; } }

        /// <summary>
        /// On a player's machine, how the server says each block's walls look; absent is plain rock. The
        /// veins themselves are never there to be asked.
        /// </summary>
        public Dictionary<long, byte> Told;

        /// <summary>How a cut face looks: soil as itself, rock with as much ore in it as the block holds.</summary>
        public byte SlotAt(int colX, int colZ, int mm, byte material)
        {
            if (material != SpanMaterials.Rock) return material;
            if (Told != null)
            {
                byte told;
                return Told.TryGetValue(Key(colX / _hybrid.ColumnsPerCell, colZ / _hybrid.ColumnsPerCell, LevelOf(mm)), out told) ? told : SpanMaterials.Rock;
            }

            int cx = colX / _hybrid.ColumnsPerCell, cz = colZ / _hybrid.ColumnsPerCell, level = LevelOf(mm);
            long key = Key(cx, cz, level);
            byte slot, ore;

            if (_changed.ContainsKey(key)) return SpanMaterials.OreSlot(Band(OreShare(cx, cz, level, out ore)), ore);
            if (_slots.TryGetValue(key, out slot)) return slot;

            if (_slots.Count > 50000) _slots.Clear();
            slot = SpanMaterials.OreSlot(Band(OreShare(cx, cz, level, out ore)), ore);
            _slots[key] = slot;
            return slot;
        }
    }
}
