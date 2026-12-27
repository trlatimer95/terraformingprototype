using NUnit.Framework;
using UnityEngine;
using Terraform.Core;
using Terraform.Simulation;

namespace Terraform.Tests
{
    /// <summary>
    /// One click, one shovel. Section 2 of Docs/terrain-spec.md, as checks: what a click moves is
    /// exact in the count and in the shape of the ground, levelling wastes nothing, and the ground
    /// over and around a mine is looked after.
    /// </summary>
    public sealed class ShovelTests
    {
        const float Ground = 10f;
        const int Shovel = 2;   // 0.1 m
        static readonly Vector3 Anywhere = Vector3.zero;
        const float LongArm = 1000f;

        static TerrainWorld World(int detail = 4, float column = 0.25f)
        {
            var grid = new HeightGrid(64, 64, 1f, new Vector3(-32f, 0f, -32f), Ground);
            return new TerrainWorld(grid, new TerrainWorldSettings { SurfaceDetail = detail, ColumnSize = column });
        }

        /// <summary>Rough ground on whole shovels, the same every run.</summary>
        static void Roughen(TerrainWorld world, int seed, int shovels)
        {
            var random = new System.Random(seed);
            for (int z = 4; z <= 60; z++)
                for (int x = 4; x <= 60; x++)
                    world.Grid.SetRaw(x, z, (ushort)(world.Grid.GetRaw(x, z) + Shovel * random.Next(-shovels, shovels + 1)));
        }

        /// <summary>Volume under the drawn samples, against flat ground. Doubles, so the sum is not the error.</summary>
        static double DrawnVolume(TerrainWorld world)
        {
            int detail = world.Settings.SurfaceDetail;
            double total = 0;
            var row = new float[64 * detail + 1];
            for (int z = 0; z < row.Length; z++)
            {
                world.Hybrid.Ground.SampleRow(0, row.Length, z, row);
                for (int x = 0; x < row.Length; x++) total += row[x] - Ground;
            }
            return total / (detail * detail);
        }

        static LevelSite Site(int x, int z, int size, float metres)
        {
            return new LevelSite { X0 = x, Z0 = z, Size = size, TargetRaw = HeightGrid.ToRaw(metres) };
        }

        static SurfaceEdit LevelOne(TerrainWorld world, LevelSite site, out int x, out int z)
        {
            int middle = site.Size / 2;
            return world.LevelOne(site, Anywhere, LongArm, site.X0 + middle, site.Z0 + middle, out x, out z);
        }

        static Vector3 CellCentre(int cx, int cz, float y) { return new Vector3(-32f + cx + 0.5f, y, -32f + cz + 0.5f); }

        // ---- one click ---------------------------------------------------------------------------

        [TestCase(2)]
        [TestCase(4)]
        public void OneShovelChangesTheDrawnGroundByExactlyOneShovel(int detail)
        {
            TerrainWorld world = World(detail);

            SurfaceEdit edit = world.Shovel(30, 30, +1);

            Assert.IsTrue(edit.Applied, edit.Refusal);
            Assert.AreEqual(Shovel, edit.NetUnits);
            Assert.AreEqual(world.ShovelVolume, edit.Volume, 1e-6f);
            Assert.AreEqual(world.ShovelVolume, DrawnVolume(world), 1e-4, "the shape holds what the count says");
        }

        [TestCase(2)]
        [TestCase(4)]
        public void ManyShovelsNeverDriftFromTheCount(int detail)
        {
            TerrainWorld world = World(detail);
            var random = new System.Random(7);
            int net = 0, applied = 0;

            for (int i = 0; i < 500; i++)
            {
                SurfaceEdit edit = world.Shovel(random.Next(2, 63), random.Next(2, 63), random.Next(2) == 0 ? 1 : -1);
                if (!edit.Applied) continue;
                applied++;
                net += edit.NetUnits;
            }

            Assert.AreEqual(500, applied);
            Assert.AreEqual(net * world.UnitVolume, DrawnVolume(world), 0.01);
        }

        [Test]
        public void DiggingThenDroppingPutsTheGroundBack()
        {
            TerrainWorld world = World();
            int before = world.Grid.GetRaw(30, 30);

            Assert.AreEqual(-Shovel, world.Shovel(30, 30, -1).NetUnits);
            Assert.AreEqual(+Shovel, world.Shovel(30, 30, +1).NetUnits);
            Assert.AreEqual(before, world.Grid.GetRaw(30, 30));
        }

        [Test]
        public void ARefusedShovelChangesNothingAndSaysWhy()
        {
            TerrainWorld world = World();
            int limit = world.MaxStepUnits / Shovel;
            for (int i = 0; i < limit; i++) Assert.IsTrue(world.Shovel(30, 30, +1).Applied);

            int before = world.Grid.GetRaw(30, 30);
            SurfaceEdit tooSteep = world.Shovel(30, 30, +1);

            Assert.IsFalse(tooSteep.Applied);
            Assert.IsNotEmpty(tooSteep.Refusal);
            Assert.AreEqual(before, world.Grid.GetRaw(30, 30));

            Assert.IsFalse(world.Shovel(1, 30, +1).Applied, "the rim of the world");
            Assert.IsFalse(world.Shovel(-5, 900, +1).Applied, "off it altogether");
        }

        [Test]
        public void TheCeilingAndTheFloorStopAShovel()
        {
            var grid = new HeightGrid(64, 64, 1f, Vector3.zero, 1f);
            var world = new TerrainWorld(grid, new TerrainWorldSettings { SurfaceDetail = 4, ColumnSize = 0.25f, FloorMetres = 0.5f, CeilingMetres = 1.15f });

            Assert.IsTrue(world.Shovel(30, 30, +1).Applied);
            Assert.IsFalse(world.Shovel(30, 30, +1).Applied, "1.2 m is over the ceiling");
            Assert.IsTrue(world.Shovel(20, 20, -1).Applied);
            Assert.IsFalse(world.Shovel(20, 20, -1).Applied, "0.8 m leaves under 0.4 m above the floor");
        }

        [Test]
        public void UndoGivesBackExactlyTheShovelItTook()
        {
            TerrainWorld world = World();
            Roughen(world, 5, 3);
            int before = world.Grid.GetRaw(30, 30);
            world.Shovel(30, 30, -1);

            SurfaceEdit undo = world.Undo();

            Assert.IsTrue(undo.Applied, undo.Refusal);
            Assert.AreEqual(+Shovel, undo.NetUnits);
            Assert.AreEqual(before, world.Grid.GetRaw(30, 30));
            Assert.Less(undo.VertexMaxX - undo.VertexMinX, 8, "redraws the plot, not the world");
        }

        // ---- levelling ---------------------------------------------------------------------------

        [Test]
        public void LevellingTakesTheFewestShovelsPossibleOneAtATime()
        {
            TerrainWorld world = World();
            Roughen(world, 11, 4);
            LevelSite site = Site(20, 20, 7, Ground);

            SitePlan plan = world.PlanSite(site);
            int needed = plan.CutShovels + plan.FillShovels;
            Assert.Greater(needed, 50, "a site worth levelling");

            int clicks = 0, x, z;
            while (!world.PlanSite(site).Level && clicks <= needed)
            {
                SurfaceEdit edit = LevelOne(world, site, out x, out z);
                Assert.IsTrue(edit.Applied, edit.Refusal);
                Assert.AreEqual(Shovel, edit.MovedUnits, "one click, one shovel");
                Assert.IsTrue(site.Contains(x, z), "never outside the site");
                clicks++;
            }

            Assert.AreEqual(needed, clicks);
            Assert.IsFalse(LevelOne(world, site, out x, out z).Applied, "and then there is nothing to charge for");
        }

        [TestCase(2)]
        [TestCase(4)]
        public void ALevelledSiteIsDrawnPerfectlyFlatInsideItsOuterRing(int detail)
        {
            TerrainWorld world = World(detail);
            Roughen(world, 3, 4);
            LevelSite site = Site(20, 20, 6, Ground + 0.3f);

            int x, z;
            for (int i = 0; i < 1000 && !world.PlanSite(site).Level; i++) LevelOne(world, site, out x, out z);
            Assert.IsTrue(world.PlanSite(site).Level);

            // Plots 21..24, edge to edge.
            for (float gz = 20.5f; gz <= 24.5f; gz += 0.1f)
                for (float gx = 20.5f; gx <= 24.5f; gx += 0.1f)
                    Assert.AreEqual(Ground + 0.3f, world.Hybrid.Ground.MetresAt(gx, gz), 1e-4f, gx + ", " + gz);
        }

        [Test]
        public void LevellingWorksTheWorstPlotFirstAndDigsBeforeItFills()
        {
            TerrainWorld world = World();
            LevelSite site = Site(20, 20, 5, Ground);
            world.Grid.SetRaw(20, 20, (ushort)(site.TargetRaw - 3 * Shovel));
            world.Grid.SetRaw(24, 24, (ushort)(site.TargetRaw + 3 * Shovel));
            world.Grid.SetRaw(22, 22, (ushort)(site.TargetRaw + 1 * Shovel));

            int x, z;
            Assert.AreEqual(-Shovel, LevelOne(world, site, out x, out z).NetUnits);
            Assert.AreEqual(new Vector2Int(24, 24), new Vector2Int(x, z), "the cut wins the tie");

            Assert.AreEqual(+Shovel, LevelOne(world, site, out x, out z).NetUnits);
            Assert.AreEqual(new Vector2Int(20, 20), new Vector2Int(x, z), "then the hollow, now the worst");
        }

        [Test]
        public void LevellingOnlyReachesAsFarAsThePlayer()
        {
            TerrainWorld world = World();
            LevelSite site = Site(20, 20, 11, Ground);
            world.Grid.SetRaw(30, 30, (ushort)(site.TargetRaw + 10 * Shovel));
            world.Grid.SetRaw(21, 21, (ushort)(site.TargetRaw + Shovel));

            int x, z;
            Vector3 corner = new Vector3(-32f + 20f, 0f, -32f + 20f);

            Assert.IsTrue(world.LevelOne(site, corner, 5f, 21, 21, out x, out z).Applied);
            Assert.AreEqual(new Vector2Int(21, 21), new Vector2Int(x, z), "the worst plot is out of reach");

            SurfaceEdit far = world.LevelOne(site, corner, 5f, 21, 21, out x, out z);
            Assert.IsFalse(far.Applied);
            StringAssert.Contains("reach", far.Refusal);
        }

        [Test]
        public void APlotPartOfAShovelOutIsTrimmedExactly()
        {
            TerrainWorld world = World();
            LevelSite site = Site(20, 20, 3, Ground);
            world.Grid.SetRaw(21, 21, (ushort)(site.TargetRaw + Shovel + 1));
            Assert.AreEqual(2, world.PlanSite(site).CutShovels);

            int x, z;
            Assert.AreEqual(-Shovel, LevelOne(world, site, out x, out z).NetUnits);
            Assert.AreEqual(-1, LevelOne(world, site, out x, out z).NetUnits);
            Assert.IsTrue(world.PlanSite(site).Level);
        }

        // ---- where the shovel meets the mine -------------------------------------------------------

        [Test]
        public void OnlyTheRimOfAnOpeningIsProtected()
        {
            TerrainWorld world = World();
            Assert.IsTrue(world.Mine(CellCentre(30, 30, Ground), 1f, 1f, false, true).Applied);
            Assert.IsTrue(world.CellDugOpen(30, 30));

            // Cell 30 lies between grid points 30 and 31: four plots touch it.
            Assert.IsFalse(world.Shovel(30, 30, -1).Applied);
            Assert.IsFalse(world.Shovel(31, 31, +1).Applied);
            Assert.IsTrue(world.Shovel(29, 30, -1).Applied, "the next plot out is ordinary ground");
            Assert.IsTrue(world.Shovel(32, 31, +1).Applied);
        }

        [Test]
        public void LevellingSkipsAPlotItMayNotTouch()
        {
            TerrainWorld world = World();
            world.Mine(CellCentre(30, 30, Ground), 1f, 1f, false, true);
            LevelSite site = Site(30, 30, 5, Ground);
            world.Grid.SetRaw(33, 33, (ushort)(site.TargetRaw + Shovel));
            world.Grid.SetRaw(30, 30, (ushort)(site.TargetRaw + 5 * Shovel));

            int x, z;
            Assert.IsTrue(LevelOne(world, site, out x, out z).Applied);
            Assert.AreEqual(new Vector2Int(33, 33), new Vector2Int(x, z));
            StringAssert.Contains("opening", LevelOne(world, site, out x, out z).Refusal);
        }

        [Test]
        public void DiggingStopsBeforeTheRoofOfATunnelGetsTooThin()
        {
            TerrainWorld world = World();

            // A tunnel whose roof is a metre thick.
            for (int cx = 27; cx <= 33; cx++) world.Mine(CellCentre(cx, 30, Ground - 2f), 1f, 2f, false, false);

            SurfaceEdit edit = new SurfaceEdit { Applied = true };
            int digs = 0;
            for (; digs < 40 && edit.Applied; digs++) edit = world.Shovel(30, 30, -1);

            Assert.IsFalse(edit.Applied, "it never stopped");
            StringAssert.Contains("roof", edit.Refusal);
            Assert.Greater(digs, 5, "but there was soil to take first");
            Assert.IsFalse(world.CellDugOpen(30, 30));
            Assert.IsTrue(world.Shovel(30, 30, +1).Applied, "thickening it is always welcome");
        }

        [Test]
        public void UndoWillNotTakeTheRoofOffATunnelDugSince()
        {
            TerrainWorld world = World();
            // A wide mound, so the tunnel under it stays under it.
            for (int i = 0; i < 8; i++)
                for (int z = 27; z <= 34; z++)
                    for (int x = 27; x <= 34; x++) Assert.IsTrue(world.Shovel(x, z, +1).Applied);
            for (int i = 0; i < 8; i++) Assert.IsTrue(world.Shovel(30, 30, +1).Applied);

            // Within a hair of the least roof allowed at its lowest corner.
            float top = float.MaxValue;
            for (float z = 30f; z <= 31f; z += 0.125f)
                for (float x = 30f; x <= 31f; x += 0.125f) top = Mathf.Min(top, world.Hybrid.Ground.MetresAt(x, z));
            Assert.IsTrue(world.Mine(CellCentre(30, 30, top - 0.41f - 1f), 1f, 2f, false, false).Applied);
            Assert.IsFalse(world.CellDugOpen(30, 30), "a tunnel, not a pit");

            int before = world.Grid.GetRaw(30, 30);
            SurfaceEdit undo = new SurfaceEdit { Applied = true };
            for (int i = 0; i < 8 && undo.Applied; i++)
            {
                before = world.Grid.GetRaw(30, 30);
                undo = world.Undo();
            }

            Assert.IsFalse(undo.Applied);
            StringAssert.Contains("roof", undo.Refusal);
            Assert.AreEqual(before, world.Grid.GetRaw(30, 30), "a refused undo leaves the soil where it was");
        }

        [Test]
        public void UndoWillNotShovelTheEdgeOfAPitDugSince()
        {
            TerrainWorld world = World();
            world.Shovel(30, 30, +1);
            world.Mine(CellCentre(30, 30, Ground), 1f, 1f, false, true);
            int before = world.Grid.GetRaw(30, 30);

            SurfaceEdit undo = world.Undo();

            Assert.IsFalse(undo.Applied);
            StringAssert.Contains("opening", undo.Refusal);
            Assert.AreEqual(before, world.Grid.GetRaw(30, 30));
        }

        [Test]
        public void GroundBesideAPitFollowsTheShovel()
        {
            TerrainWorld world = World();
            world.Mine(CellCentre(30, 30, Ground), 1f, 1f, false, true);   // hands the brick to the spans
            Assert.IsTrue(world.Shovel(28, 29, +1).Applied);

            int column = 28 * world.Hybrid.ColumnsPerCell, row = 29 * world.Hybrid.ColumnsPerCell;
            var spans = world.Hybrid.Spans.Column(column, row);
            Assert.AreEqual(world.Hybrid.SurfaceMmAt(column, row), spans[spans.Count - 1].TopMm);
        }

        // ---- drawing -----------------------------------------------------------------------------

        [TestCase(2, 0.5f)]
        [TestCase(2, 0.25f)]
        [TestCase(4, 0.25f)]
        public void DugGroundMeetsTheSmoothSurfaceExactly(int detail, float column)
        {
            TerrainWorld world = World(detail, column);
            Roughen(world, 21, 6);
            world.Mine(CellCentre(30, 30, Ground), 1f, 1f, false, true);

            world.CheckSeam();

            Assert.Less(world.SeamError, 1e-4f);
        }

        [TestCase(1)]
        [TestCase(2)]
        [TestCase(4)]
        public void ARowOfSamplesMatchesTheSamplesOneByOne(int detail)
        {
            TerrainWorld world = World(detail);
            Roughen(world, 9, 8);
            var row = new float[64 * detail + 1];

            for (int z = 0; z < row.Length; z += 3)
            {
                world.Hybrid.Ground.SampleRow(0, row.Length, z, row);
                for (int x = 0; x < row.Length; x++)
                    Assert.AreEqual(world.Hybrid.Ground.SampleMetres(x, z), row[x], 1e-4f, x + ", " + z);
            }
        }
    }
}
