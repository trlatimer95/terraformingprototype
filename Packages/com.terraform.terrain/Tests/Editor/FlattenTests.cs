using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using Terraform.Core;
using Terraform.Simulation;

namespace Terraform.Tests
{
    /// <summary>One press makes the cell looked at flat to its edges. Its neighbours keep their heights, and nothing is made or lost.</summary>
    public sealed class FlattenTests
    {
        const float Ground = 40f;
        const int Size = 64;

        /// <summary>A slope with bumps on it: every plot a different height, none too steep to work.</summary>
        static TerrainWorld World(int detail = 4, float slope = 0.4f, int bumps = 6)
        {
            var grid = new HeightGrid(Size, Size, 1f, Vector3.zero, Ground);
            var random = new System.Random(5);
            for (int z = 0; z <= Size; z++)
                for (int x = 0; x <= Size; x++)
                    grid.SetRaw(x, z, (ushort)(HeightGrid.ToRaw(Ground + x * slope) + random.Next(-bumps, bumps + 1)));
            return new TerrainWorld(grid, new TerrainWorldSettings { SurfaceDetail = detail, ColumnSize = 0.25f });
        }

        static ushort[] Heights(TerrainWorld w)
        {
            var h = new ushort[(Size + 1) * (Size + 1)];
            for (int i = 0; i < h.Length; i++) h[i] = w.Grid.GetStored(i % (Size + 1), i / (Size + 1));
            return h;
        }

        /// <summary>The most and least of the drawn ground over the cell round a plot.</summary>
        static float Uneven(TerrainWorld w, int vx, int vz)
        {
            float low = float.MaxValue, high = float.MinValue;
            for (float z = -0.5f; z <= 0.5f; z += 0.0625f)
                for (float x = -0.5f; x <= 0.5f; x += 0.0625f)
                {
                    float y = w.Hybrid.Ground.MetresAt(vx + x, vz + z);
                    low = Mathf.Min(low, y);
                    high = Mathf.Max(high, y);
                }
            return high - low;
        }

        static int Units(TerrainWorld w)
        {
            int n = 0;
            for (int z = 20; z < 40; z++)
                for (int x = 20; x < 40; x++)
                    for (int level = 60; level < 170; level++) n += w.Hybrid.Blocks.At(x, z, level).Total;
            return n;
        }

        static void Flatten(TerrainWorld w, int x, int z, MaterialPack pack = null)
        {
            SurfaceEdit edit = w.FlattenPlot(x, z, w.FlattenLevel(x, z), pack);
            Assert.IsTrue(edit.Applied, edit.Refusal);
        }

        [Test]
        public void OnlyTheCellBecomesFlatAndItsNeighboursKeepTheirHeights([Values(2, 4)] int detail)
        {
            TerrainWorld w = World(detail);
            var heights = new int[Size + 1, Size + 1];
            for (int z = 0; z <= Size; z++) for (int x = 0; x <= Size; x++) heights[x, z] = w.Grid.GetRaw(x, z);
            var drawn = new Dictionary<Vector2, float>();
            for (float z = 27f; z <= 33f; z += 1f / detail)
                for (float x = 27f; x <= 33f; x += 1f / detail) drawn[new Vector2(x, z)] = w.Hybrid.Ground.MetresAt(x, z);
            Assert.Greater(Uneven(w, 30, 30), 0.1f);
            var pack = new MaterialPack();

            Flatten(w, 30, 30, pack);

            Assert.AreEqual(0f, Uneven(w, 30, 30), 1e-4f);
            foreach (float x in new[] { 29.5f, 30.5f })
                foreach (float z in new[] { 29.5f, 30.5f })
                    Assert.AreEqual(w.Grid.GetMetres(30, 30), w.Hybrid.Ground.MetresAt(x, z), 1e-4f, "a corner");
            for (int z = 0; z <= Size; z++) for (int x = 0; x <= Size; x++) Assert.AreEqual(heights[x, z], w.Grid.GetRaw(x, z));
            foreach (KeyValuePair<Vector2, float> d in drawn)
                if (Mathf.Abs(d.Key.x - 30f) >= 1f || Mathf.Abs(d.Key.y - 30f) >= 1f)
                    Assert.AreEqual(d.Value, w.Hybrid.Ground.MetresAt(d.Key.x, d.Key.y), 1e-5f, "from the middle of each neighbour outward nothing moves: " + d.Key);
            Assert.AreEqual(0, pack.Total);
            StringAssert.Contains("flat", w.FlattenPlot(30, 30, w.Grid.GetRaw(30, 30)).Refusal);
        }

        [Test]
        public void ARowIsReadAsSingleSamplesAre([Values(2, 4)] int detail)
        {
            TerrainWorld w = World(detail);
            for (int i = 0; i < 40; i++) w.Grid.SetFlat(25 + i * 7 % 11, 25 + i * 5 % 13, (ushort)(w.Grid.GetRaw(30, 30) + i % 9));
            var row = new float[Size * detail + 1];
            for (int z = 20 * detail; z < 42 * detail; z++)
            {
                w.Hybrid.Ground.SampleRow(0, row.Length, z, row);
                for (int x = 0; x < row.Length; x++) Assert.AreEqual(w.Hybrid.Ground.SampleMetres(x, z), row[x], 1e-4f);
            }
        }

        [Test]
        public void FlatteningAlongTheEdgeGrowsOneLevelPad()
        {
            TerrainWorld w = World(4, 0.2f);
            ushort level = w.Grid.GetRaw(28, 30);
            for (int x = 28; x <= 33; x++) Flatten(w, x, 30);
            for (int x = 28; x <= 33; x++) Flatten(w, x, 31);
            for (int z = 30; z <= 31; z++)
                for (int x = 28; x <= 33; x++)
                {
                    Assert.AreEqual(level, w.Grid.GetRaw(x, z));
                    Assert.AreEqual(0f, Uneven(w, x, z), 1e-4f, "cell " + x + "," + z);
                }
        }

        [Test]
        public void ItStaysFlatWhateverIsDoneBesideItUntilItIsDugItself()
        {
            TerrainWorld w = World(4, 0.2f);
            Flatten(w, 30, 30);
            for (int i = 0; i < 4; i++)
            {
                Assert.IsTrue(w.Shovel(31, 30, -1).Applied);
                Assert.IsTrue(w.Shovel(29, 31, +1).Applied);
            }
            Assert.AreEqual(0f, Uneven(w, 30, 30), 1e-4f);
            Assert.AreEqual(1, w.Grid.FlatPlots);
            Assert.IsTrue(w.Shovel(30, 30, -1).Applied);
            Assert.Greater(Uneven(w, 30, 30), 0.05f);
            Assert.AreEqual(0, w.Grid.FlatPlots);
        }

        [Test]
        public void EveryUnitIsAccountedFor()
        {
            TerrainWorld w = World(4, 0.8f);
            var pack = new MaterialPack();
            int start = Units(w), applied = 0;
            var random = new System.Random(3);
            for (int i = 0; i < 150; i++)
            {
                int x = random.Next(25, 35), z = random.Next(25, 35), before = pack.Total, kind = random.Next(5);
                SurfaceEdit edit = kind == 0 ? w.Shovel(x, z, -1, pack) : kind == 1 ? w.Shovel(x, z, +1, pack) : kind == 2 ? w.Undo(pack)
                                 : w.FlattenPlot(x, z, (ushort)(w.FlattenLevel(x, z) + (kind == 3 ? random.Next(-15, 16) : 0)), pack);
                if (edit.Applied) applied++;
                Assert.AreEqual(edit.Applied ? -edit.NetUnits * GroundBlocks.UnitsPerHeightUnit : 0, pack.Total - before, "press " + i);
                Assert.AreEqual(start, Units(w) + pack.Total, "press " + i);
            }
            Assert.Greater(applied, 80);
            while (w.Undo(pack).Applied) Assert.AreEqual(start, Units(w) + pack.Total);
        }

        [Test]
        public void GroundThatRisesHoldsSomethingToDig()
        {
            TerrainWorld w = World(4, 1f, 0);
            Flatten(w, 30, 30);
            float worst = 0f;
            for (int x = 29; x <= 30; x++)
                for (int z = 29; z <= 30; z++)
                    for (int level = 120; level < 150; level++)
                    {
                        int held = w.Hybrid.Blocks.At(x, z, level).Total;
                        float solid = 0f;
                        for (int j = 0; j < 4; j++)
                            for (int i = 0; i < 4; i++)
                                solid += Mathf.Clamp01((w.Hybrid.TopMm(x * 4 + i, z * 4 + j) - level * GroundBlocks.BlockMm) / (float)GroundBlocks.BlockMm) / 16f;
                        worst = Mathf.Max(worst, Mathf.Abs(held - solid * GroundBlocks.UnitsPerBlock));
                    }
            Assert.Less(worst, 3f, "units a block holds, against what it looks like it holds");
        }

        [Test]
        public void StoredGroundAlwaysEndsWhereTheDrawnGroundIs()
        {
            TerrainWorld w = World(4, 0.8f);
            var random = new System.Random(11);
            for (int i = 0; i < 200; i++)
            {
                int x = random.Next(25, 35), z = random.Next(25, 35), kind = random.Next(4);
                if (kind == 0) w.Shovel(x, z, -1);
                else if (kind == 1) w.Shovel(x, z, +1);
                else if (kind == 2) w.Undo();
                else w.FlattenPlot(x, z, (ushort)(w.FlattenLevel(x, z) + random.Next(-15, 16)));
                for (int cz = 22 * 4; cz < 38 * 4; cz++)
                    for (int cx = 22 * 4; cx < 38 * 4; cx++)
                        if (w.Hybrid.IsMaterialised(cx, cz)) Assert.AreEqual(w.Hybrid.SurfaceMmAt(cx, cz), w.Hybrid.TopMm(cx, cz), "press " + i + " column " + cx + "," + cz);
            }
            Assert.Greater(w.Hybrid.MaterialisedColumns, 100);
        }

        [Test]
        public void OneUndoTakesItBack()
        {
            TerrainWorld w = World(4, 0.9f);
            var pack = new MaterialPack();
            w.Shovel(40, 40, -1, pack);
            Flatten(w, 29, 30, pack);
            ushort[] before = Heights(w);
            string held = pack.ToString();
            Flatten(w, 30, 30, pack);

            SurfaceEdit undo = w.Undo(pack);

            Assert.IsTrue(undo.Applied, undo.Refusal);
            Assert.AreEqual("took back the flattening", undo.Note);
            CollectionAssert.AreEqual(before, Heights(w));
            Assert.AreEqual(held, pack.ToString());
            Assert.IsTrue(w.Undo(pack).Applied);
            Assert.AreEqual("took back the last shovel", w.Undo(pack).Note);
        }

        [Test]
        public void ARefusalChangesNothing()
        {
            TerrainWorld w = World(4, 0.2f);
            var pack = new MaterialPack();
            System.Action<string, int, int, float> refused = (why, x, z, up) =>
            {
                ushort[] before = Heights(w);
                int held = pack.Total, columns = w.Hybrid.MaterialisedColumns;
                SurfaceEdit edit = w.FlattenPlot(x, z, (ushort)(w.Grid.GetRaw(x, z) + Mathf.RoundToInt(up * HeightGrid.UnitsPerMetre)), pack);
                Assert.IsFalse(edit.Applied, why);
                StringAssert.Contains(why, edit.Refusal);
                CollectionAssert.AreEqual(before, Heights(w));
                Assert.AreEqual(held, pack.Total);
                Assert.AreEqual(columns, w.Hybrid.MaterialisedColumns);
            };

            refused("steep", 20, 20, -5f);
            refused("too far", 20, 20, -9f);
            refused("too deep", 20, 20, 2.4f);
            refused("edge", 1, 20, 0f);

            float top = w.GroundMetresAt(30.5f, 30.5f);
            Assert.IsTrue(w.Mine(new Vector3(30.5f, top, 30.5f), 1f, 1f, false, true).Applied);
            refused("opening", 30, 30, 0f);

            top = w.GroundMetresAt(44.5f, 44.5f);
            for (int x = 42; x <= 46; x++) w.Mine(new Vector3(x + 0.5f, top - 2f, 44.5f), 1f, 2f, false, false);
            refused("roof", 44, 44, -1.2f);

            w.MayWork = work => work.Action == DigAction.Drop ? "no dumping" : null;
            refused("no dumping", 20, 40, 0.5f);
        }
    }
}
