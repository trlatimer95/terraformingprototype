using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using Terraform.Core;
using Terraform.Simulation;
using Terraform.Span;

namespace Terraform.Tests
{
    /// <summary>What the ground holds: section 5 of Docs/terrain-spec.md.</summary>
    public class OreMixTests
    {
        const float Ground = 60f;
        const int Size = 160;

        static TerrainWorld World(uint seed = 20260909, float column = 0.25f, int detail = 4)
        {
            var grid = new HeightGrid(Size, Size, 1f, Vector3.zero, Ground);
            var world = new TerrainWorld(grid, new TerrainWorldSettings { OreSeed = seed, ColumnSize = column, SurfaceDetail = detail });
            world.BuildOreField();
            world.FindDeposits();
            return world;
        }

        static Vector3 Middle(int cx, int cz, int level)
        {
            return new Vector3(cx + 0.5f, SpanGrid.ToMetres(level * GroundBlocks.BlockMm + GroundBlocks.BlockMm / 2), cz + 0.5f);
        }

        static int CountUnits(TerrainWorld world, int x0, int z0, int x1, int z1, int bottom, int top)
        {
            int n = 0;
            for (int z = z0; z <= z1; z++)
                for (int x = x0; x <= x1; x++)
                    for (int level = bottom; level <= top; level++) n += world.Hybrid.Blocks.At(x, z, level).Total;
            return n;
        }

        [Test]
        public void EveryFullBlockHoldsTwentyUnitsOfAtMostFourMaterials()
        {
            TerrainWorld world = World();
            int top = GroundBlocks.LevelOf(SpanGrid.ToMm(Ground)), mixed = 0;

            for (int z = 20; z < 100; z++)
            {
                for (int x = 20; x < 100; x++)
                {
                    for (int level = top - 24; level < top; level++)
                    {
                        BlockMix mix = world.Hybrid.Blocks.At(x, z, level);
                        Assert.AreEqual(GroundBlocks.UnitsPerBlock, mix.Total, "block " + x + "," + z + "," + level);

                        int kinds = 0;
                        for (int m = 0; m < SpanMaterials.Solids; m++) if (mix[m] > 0) kinds++;
                        Assert.LessOrEqual(kinds, 4);
                        byte ore;
                        if (mix.RichestOre(out ore) > 0) mixed++;
                    }
                }
            }

            Assert.Greater(mixed, 500, "there is ore to find");
            Assert.AreEqual(0, world.Hybrid.Blocks.ChangedBlocks, "looking stores nothing");
        }

        [Test]
        public void TheSameSeedGivesTheSameGroundAndAnotherDoesNot()
        {
            TerrainWorld a = World(), b = World(), c = World(5);
            int top = GroundBlocks.LevelOf(SpanGrid.ToMm(Ground)), different = 0;

            for (int z = 20; z < 80; z++)
                for (int x = 20; x < 80; x++)
                    for (int level = top - 20; level < top; level += 2)
                    {
                        ulong bits = a.Hybrid.Blocks.At(x, z, level).Bits;
                        Assert.AreEqual(bits, b.Hybrid.Blocks.At(x, z, level).Bits);
                        if (bits != c.Hybrid.Blocks.At(x, z, level).Bits) different++;
                    }

            Assert.Greater(different, 100);
        }

        /// <summary>
        /// A miner who sees only the six blocks around the one just dug, and always digs the richest.
        /// Started at the faint edge of each vein, nearly all must reach ore close to core grade.
        /// </summary>
        [Test]
        public void AVeinCanBeFollowedFromItsEdgeToItsCore()
        {
            TerrainWorld world = World();
            GroundBlocks blocks = world.Hybrid.Blocks;
            int tried = 0, reached = 0;
            long steps = 0;

            foreach (OreField.Found d in world.Deposits)
            {
                int cx = Mathf.FloorToInt(d.X), cz = Mathf.FloorToInt(d.Z);
                float rock = SpanGrid.ToMetres(world.Hybrid.RockHeadMm(Mathf.Clamp(cx, 0, Size - 1), Mathf.Clamp(cz, 0, Size - 1)));
                int level = GroundBlocks.LevelOf(SpanGrid.ToMm(rock - d.Depth - 0.75f));

                // Walk away from the mouth until the ore is only a trace: that is where it is found.
                Vector3Int at = new Vector3Int(cx, level, cz), start = at;
                bool edge = false;
                for (int away = 0; away < 9; away++)
                {
                    at = new Vector3Int(cx - Mathf.RoundToInt(Mathf.Sin(d.Heading * Mathf.Deg2Rad) * away), level,
                                        cz - Mathf.RoundToInt(Mathf.Cos(d.Heading * Mathf.Deg2Rad) * away));
                    byte found;
                    float share = blocks.OreShare(at.x, at.z, at.y, out found);
                    if (found == d.Material && GroundBlocks.Band(share) == 1) { start = at; edge = true; }
                }
                if (!edge) continue;

                tried++;
                at = start;
                var seen = new HashSet<Vector3Int> { at };
                float enough = OreField.PeakOf(d.Material) * 0.8f;

                for (int swing = 0; swing < 40; swing++)
                {
                    byte ore;
                    if (blocks.OreShare(at.x, at.z, at.y, out ore) >= enough) { reached++; steps += swing; break; }

                    float best = -1f;
                    Vector3Int next = at;
                    foreach (Vector3Int way in new[] { Vector3Int.right, Vector3Int.left, Vector3Int.up, Vector3Int.down,
                                                       new Vector3Int(0, 0, 1), new Vector3Int(0, 0, -1) })
                    {
                        Vector3Int n = at + way;
                        if (seen.Contains(n)) continue;
                        float share = blocks.OreShare(n.x, n.z, n.y, out ore);
                        if (share > best) { best = share; next = n; }
                    }
                    if (best <= 0f) break;
                    at = next;
                    seen.Add(at);
                }
            }

            TestContext.WriteLine("followed {0} of {1} veins to the core, {2:0.0} blocks on average", reached, tried, steps / (float)Mathf.Max(1, reached));
            Assert.Greater(tried, 5);
            Assert.GreaterOrEqual(reached, tried * 0.9f);
        }

        [Test]
        public void ABlockYieldsExactlyWhatItHeldHoweverItIsDug([Values(1f, 0.5f, 0.25f)] float bite)
        {
            TerrainWorld world = World();
            int top = GroundBlocks.LevelOf(SpanGrid.ToMm(Ground)), cx = 0, cz = 0, lower = 0, best = 0;

            // The richest metre cube of rock, two blocks tall, on a whole metre.
            for (int z = 20; z < 100; z++)
                for (int x = 20; x < 100; x++)
                    for (int level = top - 20; level < top - 6; level += 2)
                    {
                        byte ore;
                        int units = world.Hybrid.Blocks.At(x, z, level).RichestOre(out ore) + world.Hybrid.Blocks.At(x, z, level + 1).RichestOre(out ore);
                        if (units > best) { best = units; cx = x; cz = z; lower = level; }
                    }

            BlockMix held = world.Hybrid.Blocks.At(cx, cz, lower), above = world.Hybrid.Blocks.At(cx, cz, lower + 1);
            var pack = new MaterialPack();
            float floor = SpanGrid.ToMetres(lower * GroundBlocks.BlockMm);

            for (float y = bite * 0.5f; y < 1f; y += bite)
                for (float z = bite * 0.5f; z < 1f; z += bite)
                    for (float x = bite * 0.5f; x < 1f; x += bite)
                        world.Mine(new Vector3(cx + x, floor + y, cz + z), bite, bite, false, false, pack);

            for (int m = 0; m < SpanMaterials.Solids; m++)
                Assert.AreEqual(held[m] + above[m], pack[m], SpanMaterials.Names[m]);

            Assert.AreEqual(0, world.Hybrid.Blocks.At(cx, cz, lower).Total);
            Assert.AreEqual(2, world.Hybrid.Blocks.ChangedBlocks, "only the two blocks dug are remembered");
        }

        [Test]
        public void AShovelMovesFourUnitsIntoThePackAndBack()
        {
            TerrainWorld world = World();
            var pack = new MaterialPack();

            SurfaceEdit dug = world.Shovel(50, 50, -1, pack);
            Assert.IsTrue(dug.Applied, dug.Refusal);
            Assert.AreEqual(4, dug.Material.Total);
            Assert.AreEqual(4, pack.Total);

            SurfaceEdit dropped = world.Shovel(60, 60, 1, pack);
            Assert.IsTrue(dropped.Applied, dropped.Refusal);
            Assert.AreEqual(dug.Material.Bits, dropped.Material.Bits, "what was dug is what is dropped");
            Assert.AreEqual(0, pack.Total);
        }

        [Test]
        public void UndoPutsBackExactlyWhatWasTaken()
        {
            TerrainWorld world = World();
            var pack = new MaterialPack();
            var before = new List<ulong>();
            int top = GroundBlocks.LevelOf(SpanGrid.ToMm(Ground));

            for (int z = 46; z < 54; z++)
                for (int x = 46; x < 54; x++)
                    for (int level = top - 4; level <= top; level++) before.Add(world.Hybrid.Blocks.At(x, z, level).Bits);

            for (int i = 0; i < 6; i++) Assert.IsTrue(world.Shovel(50, 50, -1, pack).Applied);
            for (int i = 0; i < 6; i++) Assert.IsTrue(world.Undo(pack).Applied);

            Assert.AreEqual(0, pack.Total);
            int n = 0;
            for (int z = 46; z < 54; z++)
                for (int x = 46; x < 54; x++)
                    for (int level = top - 4; level <= top; level++) Assert.AreEqual(before[n++], world.Hybrid.Blocks.At(x, z, level).Bits);
        }

        [Test]
        public void DiggingThroughTheTurfReachesWhatLiesUnderIt()
        {
            TerrainWorld world = World();
            var pack = new MaterialPack();
            for (int i = 0; i < 30; i++)
                for (int z = 50; z < 54; z++)
                    for (int x = 50; x < 54; x++) world.Shovel(x, z, -1, pack);

            Assert.Greater(pack[SpanMaterials.Topsoil], 0);
            Assert.Greater(pack[SpanMaterials.Subsoil], 0);
            Assert.Greater(pack[SpanMaterials.Rock], 0, "three metres down is past the soil");
        }

        /// <summary>A lined-up swing once spilled into the next column once it was far enough from the origin.</summary>
        [Test]
        public void AMetreSwingTakesAMetreFarFromTheOrigin([Values(-2048f, 0f)] float origin)
        {
            var grid = new HeightGrid(4096, 4096, 1f, new Vector3(origin, 0f, origin), Ground);
            var world = new TerrainWorld(grid, new TerrainWorldSettings { ColumnSize = 0.5f, SurfaceDetail = 2 });
            foreach (int cell in new[] { 5, 1023, 2047, 2791, 4080 })
            {
                DigResult dig = world.Mine(new Vector3(origin + cell + 0.5f, Ground - 4.5f, origin + cell + 0.5f), 1f, 1f, false, false);
                Assert.AreEqual(1f, dig.RemovedCubicMetres, 0.01f, "cell " + cell);
                Assert.AreEqual(40, dig.Yield.Total, "cell " + cell);
            }
        }

        /// <summary>A level cut into sloping ground once left the tops of the taller columns in mid-air.</summary>
        [Test]
        public void ASwingLeavesNoThinScrapHanging()
        {
            TerrainWorld world = World();
            for (int x = 46; x < 60; x++)
                for (int z = 44; z < 58; z++)
                    for (int n = 0; n < (x - 45) * 2; n++) world.Shovel(x, z, -1);

            int cx = 52, cz = 50, per = world.Hybrid.ColumnsPerCell;
            var at = new Vector3(cx + 0.5f, world.Hybrid.Ground.MetresAt(cx + 0.5f, cz + 0.5f), cz + 0.5f);
            var pack = new MaterialPack();
            int before = CountUnits(world, 45, 43, 60, 58, 60, 125);
            world.Mine(at, 1f, 1f, false, true, pack);
            world.Mine(at + Vector3.down * 1.35f, 1f, 1f, false, false, pack);

            Assert.AreEqual(before, CountUnits(world, 45, 43, 60, 58, 60, 125) + pack.Total);
            for (int z = 0; z < per; z++)
                for (int x = 0; x < per; x++)
                {
                    var column = world.Hybrid.Spans.Column(cx * per + x, cz * per + z);
                    for (int i = 1; i < column.Count; i++)
                        Assert.AreEqual(column[i - 1].TopMm, column[i].BottomMm, "nothing hangs over the pit");
                }
        }

        /// <summary>The roof rule once took the underside of the turf for the roof of a tunnel.</summary>
        [Test]
        public void GroundBesideAMineCanBeShovelledPastItsTurf()
        {
            TerrainWorld world = World();
            world.Mine(new Vector3(56.5f, Ground - 3.5f, 50.5f), 1f, 1f, false, false);
            Assert.IsTrue(world.InteractionCeded(53, 50), "stored ground, beside the tunnel but not over it");

            for (int i = 0; i < 12; i++)
            {
                SurfaceEdit edit = world.Shovel(53, 50, -1);
                Assert.IsTrue(edit.Applied, "shovel " + i + ": " + edit.Refusal);
            }
        }

        [Test]
        public void NothingIsEverMadeOrLost([Values(0.25f, 0.5f)] float column)
        {
            TerrainWorld world = World(20260909, column, column < 0.4f ? 4 : 2);
            var pack = new MaterialPack();
            var random = new System.Random(7);
            const int lo = 40, hi = 60;
            int top = GroundBlocks.LevelOf(SpanGrid.ToMm(Ground));

            int start = CountUnits(world, lo, lo, hi, hi, top - 20, top + 20);
            int shovels = 0, swings = 0, undone = 0;

            for (int i = 0; i < 1500; i++)
            {
                int what = random.Next(10), x = random.Next(lo + 4, hi - 4), z = random.Next(lo + 4, hi - 4);
                if (what < 4) { if (world.Shovel(x, z, -1, pack).Applied) shovels++; }
                else if (what < 7) { if (world.Shovel(x, z, 1, pack).Applied) shovels++; }
                else if (what < 8) { if (world.Undo(pack).Applied) undone++; }
                else
                {
                    float bite = new[] { 1f, 0.5f, 0.25f }[random.Next(3)];
                    bool surface = random.Next(4) == 0;
                    float y = surface ? world.Hybrid.Ground.MetresAt(x + 0.5f, z + 0.5f) : Ground - 2f - (float)random.NextDouble() * 5f;
                    if (world.Mine(new Vector3(x + (float)random.NextDouble(), y, z + (float)random.NextDouble()), bite, bite, false, surface, pack).Applied) swings++;
                }

                if (i % 50 == 0)
                    Assert.AreEqual(start, CountUnits(world, lo, lo, hi, hi, top - 20, top + 20) + pack.Total, "after " + i + " actions");
            }

            Assert.AreEqual(start, CountUnits(world, lo, lo, hi, hi, top - 20, top + 20) + pack.Total);
            TestContext.WriteLine("{0} shovels, {1} swings, {2} undone; {3} blocks remembered", shovels, swings, undone, world.Hybrid.Blocks.ChangedBlocks);
            Assert.Greater(shovels, 200);
            Assert.Greater(swings, 100);
        }

        [Test]
        public void WallsKeepTheirShapeWhenTheyShowTheOre()
        {
            TerrainWorld world = World();
            OreField.Found d = world.Deposits[world.Deposits.Count / 2];
            int cx = Mathf.Clamp(Mathf.FloorToInt(d.X), 8, Size - 9), cz = Mathf.Clamp(Mathf.FloorToInt(d.Z), 8, Size - 9);
            for (int level = 0; level < 8; level++)
                world.Mine(new Vector3(cx + 0.5f, Ground - level - 0.5f, cz + 0.5f), 1f, 1f, false, level == 0);

            var plain = new Mesh();
            var skinned = new Mesh();
            int per = world.Hybrid.ColumnsPerCell;
            SpanMeshBuilder.Surface = world.Hybrid;
            try
            {
                SpanMeshBuilder.Skin = null;
                SpanMeshBuilder.Build(world.Hybrid.Spans, (cx - 2) * per, (cz - 2) * per, 5 * per, 5 * per, plain, Vector3.zero);
                SpanMeshBuilder.Skin = world.Hybrid.Blocks;
                SpanMeshBuilder.Build(world.Hybrid.Spans, (cx - 2) * per, (cz - 2) * per, 5 * per, 5 * per, skinned, Vector3.zero);

                Assert.Greater(Area(plain), 10f);
                Assert.AreEqual(Area(plain), Area(skinned), 0.01f);

                int looks = 0;
                for (int i = SpanMaterials.FirstOre; i < skinned.subMeshCount; i++)
                    if (i != SpanMaterials.SurfaceSkin && skinned.GetIndexCount(i) > 0) looks++;
                Assert.Greater(looks, 0, "a shaft down a vein shows ore");
            }
            finally
            {
                SpanMeshBuilder.Surface = null;
                SpanMeshBuilder.Skin = null;
                Object.DestroyImmediate(plain);
                Object.DestroyImmediate(skinned);
            }
        }

        static float Area(Mesh mesh)
        {
            Vector3[] v = mesh.vertices;
            int[] t = mesh.triangles;
            float area = 0f;
            for (int i = 0; i < t.Length; i += 3) area += Vector3.Cross(v[t[i + 1]] - v[t[i]], v[t[i + 2]] - v[t[i]]).magnitude * 0.5f;
            return area;
        }
    }
}
