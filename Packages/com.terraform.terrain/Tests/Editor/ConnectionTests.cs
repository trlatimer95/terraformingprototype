using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using Terraform.Core;
using Terraform.Simulation;
using Terraform.Span;

namespace Terraform.Tests
{
    /// <summary>What a game plugs into the ground: an inventory, permission, and news of changes.</summary>
    public class ConnectionTests
    {
        const int Size = 96;

        static TerrainWorld World(int detail = 2)
        {
            var grid = new HeightGrid(Size, Size, 1f, Vector3.zero, 60f);
            for (int z = 0; z <= Size; z++)
                for (int x = 0; x <= Size; x++) grid.SetRaw(x, z, HeightGrid.SnapRaw(60f + 3f * Mathf.Sin(x * 0.1f) * Mathf.Cos(z * 0.08f), 2));
            var world = new TerrainWorld(grid, new TerrainWorldSettings { ColumnSize = 0.5f, SurfaceDetail = detail, UndoSteps = 16, OreSeed = 9 });
            world.BuildOreField();
            return world;
        }

        /// <summary>A game's own bags, which know nothing of MaterialPack.</summary>
        sealed class Bags : IMaterialStore
        {
            public readonly Dictionary<string, int> Things = new Dictionary<string, int>();
            static string Name(int material) { return "thing " + material; }
            public int this[int material] { get { int n; Things.TryGetValue(Name(material), out n); return n; } }
            public void Add(BlockMix mix) { for (int m = 0; m < SpanMaterials.Solids; m++) if (mix[m] > 0) Things[Name(m)] = this[m] + mix[m]; }
            public void Remove(BlockMix mix) { for (int m = 0; m < SpanMaterials.Solids; m++) if (mix[m] > 0) Things[Name(m)] = this[m] - mix[m]; }
            public void Set(int[] units) { Things.Clear(); for (int m = 0; m < units.Length; m++) Things[Name(m)] = units[m]; }
        }

        static DigResult Swing(TerrainWorld w, float x, float z, float below, IMaterialStore pack)
        {
            var at = new Vector3(x, w.GroundMetresAt(x, z) - below, z);
            Vector3 mid;
            float across;
            w.PlanSwing(at, Vector3.down, 1f, true, out mid, out across);
            DigResult dug = w.Mine(mid, across, 1f, false, true, pack, at);
            w.Hybrid.ClearDirty();
            return dug;
        }

        static int[] Heights(TerrainWorld w)
        {
            var all = new int[(Size + 1) * (Size + 1)];
            for (int i = 0; i < all.Length; i++) all[i] = w.Grid.GetRaw(i % (Size + 1), i / (Size + 1));
            return all;
        }

        [Test]
        public void AGamesOwnInventoryGetsExactlyWhatThePlainOneWould()
        {
            TerrainWorld a = World(), b = World();
            var plain = new MaterialPack();
            var bags = new Bags();
            var random = new System.Random(4);
            for (int i = 0; i < 300; i++)
            {
                int x = 30 + random.Next(20), z = 30 + random.Next(20), what = random.Next(4);
                if (what == 0) { a.Shovel(x, z, -1, plain); b.Shovel(x, z, -1, bags); }
                else if (what == 1) { a.Shovel(x, z, +1, plain); b.Shovel(x, z, +1, bags); }
                else if (what == 2) { a.Undo(plain); b.Undo(bags); }
                else { Swing(a, x + 0.5f, z + 0.5f, 1f, plain); Swing(b, x + 0.5f, z + 0.5f, 1f, bags); }
                a.Hybrid.ClearDirty();
                b.Hybrid.ClearDirty();
                for (int m = 0; m < SpanMaterials.Solids; m++) Assert.AreEqual(plain[m], bags[m], "material " + m + " after " + i);
            }
            Assert.Greater(bags.Total(), 100);
        }

        [TestCase(2)]
        [TestCase(0)]
        public void NothingMovesWithoutPermissionAndTheReasonIsPassedOn(int detail)
        {
            TerrainWorld w = World(detail);
            var pack = new MaterialPack();
            for (int i = 0; i < 6; i++) w.Shovel(40 + i, 40, -1, pack);
            w.Hybrid.ClearDirty();

            int told = 0, asked = 0;
            w.Changed += c => told++;
            w.MayWork = work => { asked++; return "this land is Ann's"; };
            int[] before = Heights(w);
            string carried = pack.ToString();
            int blocks = w.Hybrid.Blocks.ChangedBlocks, columns = w.Hybrid.MaterialisedColumns;

            Assert.AreEqual("this land is Ann's", w.Shovel(42, 42, -1, pack).Refusal);
            Assert.AreEqual("this land is Ann's", w.Shovel(42, 42, +1, pack).Refusal);
            Assert.AreEqual("this land is Ann's", w.Undo(pack).Refusal);
            Assert.AreEqual("this land is Ann's", Swing(w, 50.5f, 50.5f, 1f, pack).Note);

            Assert.AreEqual(4, asked);
            Assert.AreEqual(0, told, "nothing happened, so there is no news");
            CollectionAssert.AreEqual(before, Heights(w));
            Assert.AreEqual(carried, pack.ToString());
            Assert.AreEqual(blocks, w.Hybrid.Blocks.ChangedBlocks);
            Assert.AreEqual(columns, w.Hybrid.MaterialisedColumns);

            w.MayWork = null;
            Assert.IsTrue(w.Undo(pack).Applied, "a refused undo can still be undone later");
        }

        [Test]
        public void PermissionCanDependOnWhereAndWhat()
        {
            TerrainWorld w = World();
            var claim = new Bounds(new Vector3(40f, 60f, 40f), new Vector3(10f, 200f, 10f));
            w.MayWork = work => work.Area.Intersects(claim) && work.Action != DigAction.Mine ? "claimed" : null;
            Assert.AreEqual("claimed", w.Shovel(40, 40, -1).Refusal);
            Assert.AreEqual("claimed", w.Shovel(46, 40, -1).Refusal, "a plot whose edge would slope into the claim");
            Assert.IsTrue(w.Shovel(48, 40, -1).Applied);
            w.Hybrid.ClearDirty();
            Assert.Greater(Swing(w, 40.5f, 40.5f, 6f, null).RemovedCubicMetres, 0f, "a tunnel under it");
        }

        [Test]
        public void EveryChangeIsReportedOnceAndCoversAllThatMoved()
        {
            TerrainWorld w = World();
            var news = new List<GroundWork>();
            w.Changed += news.Add;
            w.Worker = 7;
            var pack = new MaterialPack();
            var random = new System.Random(8);
            int applied = 0;
            for (int i = 0; i < 300; i++)
            {
                int[] before = Heights(w);
                news.Clear();
                int x = 30 + random.Next(20), z = 30 + random.Next(20), what = random.Next(4);
                bool changed;
                DigAction? action = null;
                if (what == 3)
                {
                    changed = Swing(w, x + 0.5f, z + 0.5f, 1.5f, pack).RemovedCubicMetres > 0f;
                    action = DigAction.Mine;
                }
                else if (what == 2) changed = w.Undo(pack).Applied;
                else { changed = w.Shovel(x, z, what == 0 ? -1 : +1, pack).Applied; action = what == 0 ? DigAction.Dig : DigAction.Drop; }
                w.Hybrid.ClearDirty();

                Assert.AreEqual(changed ? 1 : 0, news.Count, "action " + i);
                if (!changed) continue;
                applied++;
                Assert.AreEqual(7, news[0].Player);
                if (action != null) Assert.AreEqual(action.Value, news[0].Action);
                Bounds area = news[0].Area;
                area.Expand(0.001f);
                int[] after = Heights(w);
                for (int v = 0; v < after.Length; v++)
                    if (after[v] != before[v])
                    {
                        Assert.IsTrue(area.Contains(new Vector3(v % (Size + 1), HeightGrid.ToMetres((ushort)after[v]), v / (Size + 1))), "new ground at action " + i);
                        Assert.IsTrue(area.Contains(new Vector3(v % (Size + 1), HeightGrid.ToMetres((ushort)before[v]), v / (Size + 1))), "old ground at action " + i);
                    }
            }
            Assert.Greater(applied, 150);
        }
    }
}
