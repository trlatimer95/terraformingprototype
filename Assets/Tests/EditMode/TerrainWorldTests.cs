using NUnit.Framework;
using UnityEngine;
using Terraform.Core;
using Terraform.Simulation;
using Terraform.Span;

namespace Terraform.Tests
{
    /// <summary>
    /// The simulation on its own: no scene, no terrain, no renderer. What a dedicated server runs,
    /// checked the way it would have to be -- by what the data says, not by what anything draws.
    /// </summary>
    public sealed class TerrainWorldTests
    {
        const float Ground = 10f;

        /// <summary>A flat 64 m world at ten metres, centred on the origin.</summary>
        static TerrainWorld FlatWorld()
        {
            var grid = new HeightGrid(64, 64, 1f, new Vector3(-32f, 0f, -32f), Ground);
            return new TerrainWorld(grid, new TerrainWorldSettings());
        }

        static Vector3 CellCentre(TerrainWorld world, int cx, int cz, float y)
        {
            return new Vector3(world.Grid.Origin.x + cx + 0.5f, y, world.Grid.Origin.z + cz + 0.5f);
        }

        // ---- surface ---------------------------------------------------------------------------

        [Test]
        public void SculptRaisesOneVertexByTheStep()
        {
            TerrainWorld world = FlatWorld();

            SurfaceEdit edit = world.Sculpt(20, 20, 2);   // two units: a tenth of a metre

            Assert.IsTrue(edit.Applied, edit.Refusal);
            Assert.AreEqual(Ground + 0.1f, world.Grid.GetMetres(20, 20), 1e-4f);
            Assert.AreEqual(Ground, world.Grid.GetMetres(21, 20), 1e-4f, "the neighbour stays");
            Assert.That(edit.VertexMinX <= 20 && edit.VertexMaxX >= 20 && edit.VertexMinZ <= 20 && edit.VertexMaxZ >= 20,
                        "the reported rect covers the vertex");
            Assert.Greater(edit.Volume, 0f);
        }

        [Test]
        public void UndoPutsTheGroundBack()
        {
            TerrainWorld world = FlatWorld();
            world.Sculpt(20, 20, 2);

            SurfaceEdit undo = world.Undo();

            Assert.IsTrue(undo.Applied);
            Assert.AreEqual(Ground, world.Grid.GetMetres(20, 20), 1e-4f);
        }

        [Test]
        public void TheSlopeLimitRefusesACliff()
        {
            TerrainWorld world = FlatWorld();
            int limit = world.MaxStepUnits;

            SurfaceEdit edit = world.Sculpt(20, 20, limit + 20);

            Assert.IsFalse(edit.Applied);
            Assert.IsNotNull(edit.Refusal);
            Assert.AreEqual(Ground, world.Grid.GetMetres(20, 20), 1e-4f, "a refused edit changes nothing");
        }

        [Test]
        public void FlattenLevelsTheCells()
        {
            TerrainWorld world = FlatWorld();
            world.Sculpt(21, 21, 4);

            SurfaceEdit edit = world.Flatten(20, 20);

            Assert.IsTrue(edit.Applied, edit.Refusal);
            float level = world.Grid.GetMetres(20, 20);
            for (int z = 20; z <= 22; z++)
                for (int x = 20; x <= 22; x++)
                    Assert.AreEqual(level, world.Grid.GetMetres(x, z), 1e-4f, "vertex " + x + "," + z);
        }

        // ---- digging ------------------------------------------------------------------------------

        [Test]
        public void DiggingFromTheSurfaceOpensTheCell()
        {
            TerrainWorld world = FlatWorld();
            Vector3 at = CellCentre(world, 30, 30, Ground);

            DigResult dig = world.Mine(at, 1f, 1f, false, true);

            Assert.IsTrue(dig.Applied);
            Assert.AreEqual(1f, dig.RemovedCubicMetres, 0.01f);
            Assert.IsTrue(world.CellDugOpen(30, 30), "open to the sky");
            Assert.IsFalse(world.CellDugOpen(31, 30), "the neighbour is not");
            Assert.IsTrue(world.InteractionCeded(30, 30), "the spans own it now");
            Assert.IsNotEmpty(dig.TouchedBricks);
        }

        [Test]
        public void ATunnelUnderAnIntactRoofIsNotOpen()
        {
            TerrainWorld world = FlatWorld();

            // A band two metres below the surface, cut from inside the ground.
            Vector3 at = CellCentre(world, 30, 30, Ground - 2.5f);
            DigResult dig = world.Mine(at, 1f, 1f, false, false);

            Assert.IsTrue(dig.Applied);
            Assert.Greater(dig.RemovedCubicMetres, 0.5f);
            Assert.IsFalse(world.CellDugOpen(30, 30), "a tunnel needs no hole in the terrain");

            int colX, colZ;
            world.ColumnAt(at.x, at.z, out colX, out colZ);
            Assert.IsTrue(world.Hybrid.Spans.SolidAbove(colX, colZ, SpanGrid.ToMm(at.y + 0.6f)), "the roof stands");
        }

        [Test]
        public void TheRoofRuleRefusesLoweringGroundOntoATunnel()
        {
            TerrainWorld world = FlatWorld();

            // A tunnel just under the surface...
            Vector3 tunnel = CellCentre(world, 30, 30, Ground - 1.2f);
            world.Mine(tunnel, 1f, 1f, false, false);

            // ...and the ground above it lowered a tenth at a time, corner by corner, until refused.
            string refusal = null;
            int[,] corners = { { 30, 30 }, { 31, 30 }, { 30, 31 }, { 31, 31 } };
            for (int round = 0; round < 12 && refusal == null; round++)
            {
                for (int i = 0; i < 4 && refusal == null; i++)
                {
                    SurfaceEdit edit = world.Sculpt(corners[i, 0], corners[i, 1], -2);
                    if (!edit.Applied) refusal = edit.Refusal;
                }
            }

            Assert.IsNotNull(refusal, "lowering onto a tunnel must be refused at some point");
            StringAssert.Contains("roof", refusal);

            int colX, colZ;
            world.ColumnAt(tunnel.x, tunnel.z, out colX, out colZ);
            var column = world.Hybrid.Spans.Column(colX, colZ);
            int roof = world.Hybrid.SurfaceMmAt(colX, colZ) - column[column.Count - 1].BottomMm;
            Assert.GreaterOrEqual(roof, SpanGrid.ToMm(HybridWorld.MinRoof) - 1, "the roof never got thinner than the rule");
        }

        // ---- storage ----------------------------------------------------------------------------------

        [Test]
        public void UndugGroundStoresNothing()
        {
            var grid = new HeightGrid(4096, 4096, 1f, Vector3.zero, Ground);
            var world = new TerrainWorld(grid, new TerrainWorldSettings());

            Assert.AreEqual(0, world.Hybrid.Spans.StoredColumns, "a 4 km world with nothing dug holds no columns");

            world.Mine(CellCentre(world, 2000, 2000, Ground), 1f, 1f, false, true);

            Assert.Greater(world.Hybrid.Spans.StoredColumns, 0);
            Assert.Less(world.Hybrid.Spans.StoredColumns, 1000, "only the brick around the dig");
        }
    }
}
