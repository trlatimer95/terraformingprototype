using NUnit.Framework;
using UnityEngine;
using Terraform.Core;
using Terraform.Simulation;

namespace Terraform.Tests
{
    /// <summary>
    /// The shaping tools players preferred in the Digger demo, on this model: a brush that moves a
    /// square of ground by one step a click, and a level that converges on a pad over several.
    ///
    /// Checked as a ledger as much as a shape: every click must move a countable number of whole
    /// steps, because that is what a player is charged for the material.
    /// </summary>
    public sealed class LevelAndBrushTests
    {
        const float Ground = 10f;
        const int Step = 2;   // two units: 0.1 m, the tools' step

        static TerrainWorld FlatWorld()
        {
            var grid = new HeightGrid(64, 64, 1f, new Vector3(-32f, 0f, -32f), Ground);
            return new TerrainWorld(grid, new TerrainWorldSettings());
        }

        // ---- the area brush --------------------------------------------------------------------

        [Test]
        public void BrushMovesEveryVertexInItsSquareByOneStep()
        {
            TerrainWorld world = FlatWorld();

            SurfaceEdit edit = world.SculptArea(20, 20, 2, Step);

            Assert.IsTrue(edit.Applied, edit.Refusal);
            Assert.AreEqual(Ground + 0.1f, world.Grid.GetMetres(20, 20), 1e-4f, "the centre");
            Assert.AreEqual(Ground + 0.1f, world.Grid.GetMetres(18, 22), 1e-4f, "a corner of the brush");
            Assert.AreEqual(Ground, world.Grid.GetMetres(17, 20), 1e-4f, "just outside it stays put");
        }

        [Test]
        public void BrushChargesOneStepPerVertexItMoved()
        {
            TerrainWorld world = FlatWorld();

            SurfaceEdit edit = world.SculptArea(20, 20, 2, Step);

            // Radius 2 is a 5 x 5 block of vertices, each moved one step, and all the same way.
            Assert.IsTrue(edit.Applied, edit.Refusal);
            Assert.AreEqual(25 * Step, edit.MovedUnits, "a definite amount of material, not an estimate");
            Assert.AreEqual(25 * Step, edit.NetUnits, "all of it went the same way");
        }

        [Test]
        public void WiderBrushCostsProportionallyMore()
        {
            SurfaceEdit one = FlatWorld().SculptArea(20, 20, 0, Step);
            SurfaceEdit wide = FlatWorld().SculptArea(20, 20, 1, Step);

            Assert.AreEqual(1 * Step, one.MovedUnits);
            Assert.AreEqual(9 * Step, wide.MovedUnits, "3 x 3 vertices for radius 1");
        }

        [Test]
        public void BrushKeepsTheBlockFlatSoItCanStandOnASlope()
        {
            TerrainWorld world = FlatWorld();

            // A step in the ground inside the brush: raising the block must preserve it, because
            // the block moves as one rather than being levelled.
            world.Grid.SetRaw(21, 20, (ushort)(world.Grid.GetRaw(21, 20) + 4));
            int before = world.Grid.GetRaw(21, 20) - world.Grid.GetRaw(20, 20);

            SurfaceEdit edit = world.SculptArea(20, 20, 1, Step);

            Assert.IsTrue(edit.Applied, edit.Refusal);
            Assert.AreEqual(before, world.Grid.GetRaw(21, 20) - world.Grid.GetRaw(20, 20),
                            "the shape inside the brush is unchanged");
        }

        // ---- levelling -------------------------------------------------------------------------

        [Test]
        public void LevelMovesAtMostOneStepPerClick()
        {
            TerrainWorld world = FlatWorld();
            ushort target = HeightGrid.ToRaw(Ground + 1f);   // a metre up: ten clicks away

            SurfaceEdit edit = world.LevelArea(20, 20, 4, 4, target, Step);

            Assert.IsTrue(edit.Applied, edit.Refusal);
            Assert.AreEqual(Ground + 0.1f, world.Grid.GetMetres(20, 20), 1e-4f, "one step, not the whole metre");
        }

        [Test]
        public void LevelConvergesAndThenStops()
        {
            TerrainWorld world = FlatWorld();
            ushort target = HeightGrid.ToRaw(Ground + 0.5f);

            for (int click = 0; click < 20; click++) world.LevelArea(20, 20, 4, 4, target, Step);

            Assert.AreEqual(Ground + 0.5f, world.Grid.GetMetres(22, 22), 1e-4f, "it arrived");

            SurfaceEdit idle = world.LevelArea(20, 20, 4, 4, target, Step);
            Assert.AreEqual(0, idle.MovedUnits, "and never overshoots or keeps charging");
        }

        [Test]
        public void LevelCutsAndFillsTowardTheSameLevel()
        {
            TerrainWorld world = FlatWorld();
            ushort target = world.Grid.GetRaw(20, 20);

            // A bump on one side, a hollow on the other, both deeper than one step.
            world.Grid.SetRaw(21, 21, (ushort)(target + 10));
            world.Grid.SetRaw(23, 23, (ushort)(target - 10));

            SurfaceEdit edit = world.LevelArea(20, 20, 4, 4, target, Step);

            Assert.IsTrue(edit.Applied, edit.Refusal);
            Assert.AreEqual(target + 10 - Step, world.Grid.GetRaw(21, 21), "the bump came down a step");
            Assert.AreEqual(target - 10 + Step, world.Grid.GetRaw(23, 23), "the hollow came up a step");
            Assert.AreEqual(2 * Step, edit.MovedUnits, "both moves are charged");
            Assert.AreEqual(0, edit.NetUnits, "one up, one down: nothing left the site");
        }

        [Test]
        public void LevelAtZeroStepIsTheOldFlattenInOneClick()
        {
            TerrainWorld world = FlatWorld();
            ushort target = HeightGrid.ToRaw(Ground + 1f);

            SurfaceEdit edit = world.LevelArea(20, 20, 3, 3, target, 0);

            Assert.IsTrue(edit.Applied, edit.Refusal);
            Assert.AreEqual(Ground + 1f, world.Grid.GetMetres(20, 20), 1e-4f);
            Assert.AreEqual(Ground + 1f, world.Grid.GetMetres(23, 23), 1e-4f, "the far corner too");
        }

        [Test]
        public void LevelPadIsExactlyTheCellsAsked()
        {
            TerrainWorld world = FlatWorld();
            ushort target = HeightGrid.ToRaw(Ground + 1f);

            world.LevelArea(20, 20, 5, 10, target, 0);

            Assert.AreEqual(Ground + 1f, world.Grid.GetMetres(25, 30), 1e-4f, "the last corner of a 5 x 10 pad");
            Assert.AreEqual(Ground, world.Grid.GetMetres(26, 30), 1e-4f, "one cell past it is untouched");
            Assert.AreEqual(Ground, world.Grid.GetMetres(25, 31), 1e-4f);
        }

        // ---- the readout the grid overlay uses -------------------------------------------------

        [Test]
        public void PlanCountsWhatIsLeftToDo()
        {
            TerrainWorld world = FlatWorld();
            ushort target = world.Grid.GetRaw(20, 20);
            world.Grid.SetRaw(21, 21, (ushort)(target + 6));
            world.Grid.SetRaw(22, 22, (ushort)(target - 4));

            TerrainWorld.LevelPlan plan = world.PlanLevel(20, 20, 4, 4, target);

            Assert.AreEqual(16, plan.Cells);
            Assert.AreEqual(25, plan.Vertices, "a 4 x 4 pad has 5 x 5 corners");
            Assert.AreEqual(23, plan.AtLevel);
            Assert.AreEqual(6, plan.CutUnits);
            Assert.AreEqual(4, plan.FillUnits);
            Assert.IsFalse(plan.Level);
        }

        [Test]
        public void PlanReportsLevelOnlyWhenItTrulyIs()
        {
            TerrainWorld world = FlatWorld();
            ushort target = world.Grid.GetRaw(20, 20);

            Assert.IsTrue(world.PlanLevel(20, 20, 4, 4, target).Level);

            // One vertex a single unit out -- 5 cm, invisible on screen, and not flat.
            world.Grid.SetRaw(22, 22, (ushort)(target + 1));
            Assert.IsFalse(world.PlanLevel(20, 20, 4, 4, target).Level, "flat means flat, to the unit");
        }

        [Test]
        public void LevellingAPadMakesThePlanAgree()
        {
            TerrainWorld world = FlatWorld();
            ushort target = HeightGrid.ToRaw(Ground + 0.4f);

            for (int click = 0; click < 10; click++) world.LevelArea(20, 20, 5, 10, target, Step);

            TerrainWorld.LevelPlan plan = world.PlanLevel(20, 20, 5, 10, target);
            Assert.IsTrue(plan.Level, "the tool and the readout cannot disagree about flatness");
            Assert.AreEqual(plan.Vertices, plan.AtLevel);
        }

        [Test]
        public void PlanOffTheEdgeOfTheWorldIsEmptyRatherThanThrowing()
        {
            TerrainWorld world = FlatWorld();

            TerrainWorld.LevelPlan plan = world.PlanLevel(-20, -20, 4, 4, 0);
            Assert.AreEqual(0, plan.Cells);

            SurfaceEdit edit = world.LevelArea(-20, -20, 4, 4, 0, Step);
            Assert.IsFalse(edit.Applied);
            Assert.IsNotEmpty(edit.Refusal);
        }
    }
}
