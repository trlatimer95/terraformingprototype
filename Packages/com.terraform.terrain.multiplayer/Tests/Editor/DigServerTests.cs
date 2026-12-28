using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using UnityEngine;
using Terraform.Core;
using Terraform.Simulation;
using Terraform.Span;

namespace Terraform.Tests
{
    /// <summary>The server's side of digging: Docs/server-test-plan.md, stage 1.</summary>
    public class DigServerTests
    {
        const float Ground = 60f;
        const int Size = 160;

        static HeightGrid Hills()
        {
            var grid = new HeightGrid(Size, Size, 1f, Vector3.zero, Ground);
            for (int z = 0; z <= Size; z++)
                for (int x = 0; x <= Size; x++)
                    grid.SetRaw(x, z, HeightGrid.SnapRaw(Ground + 14f * Mathf.Sin(x * 0.045f) * Mathf.Cos(z * 0.037f), 2));
            return grid;
        }

        static TerrainWorld World(HeightGrid grid, OreField ore = null)
        {
            var world = new TerrainWorld(grid, new TerrainWorldSettings { ColumnSize = 0.5f, SurfaceDetail = 2, UndoSteps = 1 });
            if (ore != null) world.UseOre(ore); else world.BuildOreField();
            return world;
        }

        static DigServer Server(TerrainWorld world, out Vector3 feet)
        {
            var server = new DigServer(world);
            feet = world.PlotWorld(80, 80);
            server.Join(1, feet, 0.0);
            return server;
        }

        static List<string> Blocks(TerrainWorld world, int x0, int z0, int x1, int z1)
        {
            var all = new List<string>();
            for (int z = z0; z < z1; z++)
                for (int x = x0; x < x1; x++)
                {
                    int top = GroundBlocks.LevelOf(SpanGrid.ToMm(world.GroundMetresAt(x + 0.5f, z + 0.5f)));
                    for (int level = top - 16; level < top; level++) all.Add(world.Hybrid.Blocks.At(x, z, level).ToString());
                }
            return all;
        }

        static string Veins(TerrainWorld world)
        {
            world.FindDeposits();
            var text = new System.Text.StringBuilder();
            foreach (OreField.Found d in world.Deposits) text.AppendFormat("{0:R},{1:R},{2:R},{3},{4};", d.X, d.Z, d.Depth, d.Material, d.Outcrops);
            return text.ToString();
        }

        // ---- ore ------------------------------------------------------------------------------------

        [Test]
        public void OreNeverMovesOnceTheWorldIsMade()
        {
            HeightGrid grid = Hills();
            TerrainWorld world = World(grid);
            string before = Veins(world);
            Assert.Greater(world.Deposits.Count, 20);

            // Tear the ground about: the highest point gone, a new lowest one, and slopes everywhere.
            for (int z = 0; z <= Size; z++)
                for (int x = 0; x <= Size; x++) grid.SetRaw(x, z, (ushort)(grid.GetRaw(x, z) / 2 + (x * 7 + z * 3) % 40));

            Assert.AreEqual(before, Veins(world), "the same world, after its ground was reshaped");

            // The old way, for contrast: laying the veins again from the reshaped ground changes them.
            Assert.AreNotEqual(before, Veins(World(grid)), "this test would pass whatever happened");
        }

        [Test]
        public void SavedOreIsTheSameInEveryBlock()
        {
            TerrainWorld first = World(Hills());
            var file = new MemoryStream();
            first.Hybrid.Ore.Write(file, "hills", 77UL);
            file.Position = 0;

            string map;
            ulong fingerprint;
            OreField loaded = OreField.Read(file, out map, out fingerprint);
            Assert.AreEqual("hills", map);
            Assert.AreEqual(77UL, fingerprint);
            Assert.AreEqual(first.Hybrid.Ore.Seed, loaded.Seed);

            TerrainWorld second = World(Hills(), loaded);
            Assert.AreEqual(Veins(first), Veins(second));

            List<string> a = Blocks(first, 0, 0, Size, Size), b = Blocks(second, 0, 0, Size, Size);
            int ore = 0;
            foreach (string s in a) if (s.Contains("iron") || s.Contains("coal") || s.Contains("copper") || s.Contains("silver")) ore++;
            Assert.Greater(ore, 1000);
            CollectionAssert.AreEqual(a, b);
        }

        [Test]
        public void DamagedOreMapIsRefused()
        {
            var file = new MemoryStream();
            World(Hills()).Hybrid.Ore.Write(file, "hills", 1UL);
            byte[] half = new byte[file.Length / 2];
            System.Array.Copy(file.ToArray(), half, half.Length);

            string map;
            ulong fingerprint;
            Assert.That(() => OreField.Read(new MemoryStream(half), out map, out fingerprint), Throws.InstanceOf<System.Exception>());
        }

        // ---- the action path ----------------------------------------------------------------------------

        [Test]
        public void ServerDigsExactlyWhatThePlayersToolDoes()
        {
            TerrainWorld a = World(Hills()), b = World(Hills());
            Vector3 feet;
            DigServer server = Server(b, out feet);
            var pack = new MaterialPack();
            var random = new System.Random(5);
            uint number = 0;
            double now = 0;
            int applied = 0;

            int px = 80, pz = 80;
            for (int i = 0; i < 1500; i++)
            {
                now += 1.0;
                if (i % 50 == 0)
                {
                    // Fresh ground now and then, or most of the run is spent standing in one hole.
                    px = random.Next(20, 140);
                    pz = random.Next(20, 140);
                    server.Place(1, b.PlotWorld(px, pz));
                }
                int vx = px + random.Next(-3, 4), vz = pz + random.Next(-3, 4);
                var ask = new DigRequest { Number = ++number, Vx = vx, Vz = vz, Bite = 1f, Direction = Vector3.down };
                DigReply reply;

                if (random.Next(5) == 0)
                {
                    // Straight down on open ground, from beside it.
                    Vector3 top = b.PlotWorld(vx, vz) + new Vector3(0.3f, 0f, 0.3f);
                    Vector3 aim;
                    if (!server.FirstSolid(new Vector3(top.x, Ground + 40f, top.z), Vector3.down, 80f, out aim)) continue;
                    ask.Action = DigAction.Mine;
                    ask.Aim = aim;
                    reply = server.Handle(1, ask, now);
                    if (reply.Outcome != DigOutcome.Applied && reply.Outcome != DigOutcome.Refused) continue;
                    if (reply.Reason == "nothing there") continue;

                    int cx, cz;
                    a.InteractionCellAt(aim, out cx, out cz);
                    bool surface = !a.CellDugOpen(cx, cz) && aim.y >= a.GroundMetresAt(aim.x, aim.z) - 0.12f;
                    Vector3 at;
                    float footprint;
                    a.PlanSwing(aim, Vector3.down, 1f, true, out at, out footprint);
                    DigResult dig = a.Mine(at, footprint, 1f, false, surface, pack, aim);
                    Assert.AreEqual(dig.Yield.ToString(), reply.Material.ToString(), "swing " + i);
                }
                else
                {
                    int direction = random.Next(2) == 0 ? -1 : 1;
                    ask.Action = direction < 0 ? DigAction.Dig : DigAction.Drop;
                    reply = server.Handle(1, ask, now);
                    if (reply.Outcome != DigOutcome.Applied && reply.Outcome != DigOutcome.Refused) continue;

                    SurfaceEdit edit = a.Shovel(vx, vz, direction, pack);
                    Assert.AreEqual(edit.Applied, reply.Applied, "shovel " + i + ": " + edit.Refusal + " / " + reply.Reason);
                    Assert.AreEqual(edit.Material.ToString(), reply.Material.ToString(), "shovel " + i);
                }
                if (reply.Applied) applied++;
            }

            Assert.Greater(applied, 700);
            Assert.AreEqual(pack.ToString(), server.PackOf(1).ToString());
            for (int z = 0; z <= Size; z++)
                for (int x = 0; x <= Size; x++) Assert.AreEqual(a.Grid.GetRaw(x, z), b.Grid.GetRaw(x, z));
            CollectionAssert.AreEqual(Blocks(a, 0, 0, Size, Size), Blocks(b, 0, 0, Size, Size));
        }

        [Test]
        public void RepeatedRequestIsAnsweredTwiceAndDoneOnce()
        {
            TerrainWorld world = World(Hills());
            Vector3 feet;
            DigServer server = Server(world, out feet);
            var ask = new DigRequest { Number = 1, Action = DigAction.Dig, Vx = 81, Vz = 80 };

            ushort before = world.Grid.GetRaw(81, 80);
            DigReply first = server.Handle(1, ask, 1.0), again = server.Handle(1, ask, 2.0);

            Assert.IsTrue(first.Applied, first.Reason);
            Assert.IsTrue(again.Applied);
            Assert.AreEqual(first.Material.ToString(), again.Material.ToString());
            Assert.AreEqual(before - world.Settings.ShovelUnits, world.Grid.GetRaw(81, 80));
            Assert.AreEqual(first.Material.Total, server.PackOf(1).Total());
        }

        [Test]
        public void CheatsAreRefusedAndChangeNothing()
        {
            TerrainWorld world = World(Hills());
            world.Grid.TrackChanges();
            Vector3 feet;
            DigServer server = Server(world, out feet);
            uint n = 0;

            System.Func<DigRequest, double, DigOutcome> ask = (r, now) => { r.Number = ++n; return server.Handle(1, r, now).Outcome; };
            Vector3 below = feet + Vector3.down * 4f;

            Assert.AreEqual(DigOutcome.OutOfReach, ask(new DigRequest { Action = DigAction.Dig, Vx = 100, Vz = 80 }, 10));
            Assert.AreEqual(DigOutcome.Invalid, ask(new DigRequest { Action = DigAction.Dig, Vx = -5, Vz = 80 }, 20));
            Assert.AreEqual(DigOutcome.Invalid, ask(new DigRequest { Action = (DigAction)9 }, 30));
            Assert.AreEqual(DigOutcome.NotInSight, ask(new DigRequest { Action = DigAction.Mine, Aim = below, Direction = Vector3.down, Bite = 1f }, 40), "through the floor");
            Assert.AreEqual(DigOutcome.Invalid, ask(new DigRequest { Action = DigAction.Mine, Aim = feet, Direction = Vector3.down, Bite = 50f }, 50));
            Assert.AreEqual(DigOutcome.Invalid, ask(new DigRequest { Action = DigAction.Mine, Aim = new Vector3(float.NaN, 0f, 0f), Direction = Vector3.down, Bite = 1f }, 60));
            Assert.AreEqual(DigOutcome.Invalid, ask(new DigRequest { Action = DigAction.Level, Vx = 80, Vz = 80, Site = new LevelSite { X0 = 0, Z0 = 0, Size = 5000 } }, 70));
            Assert.AreEqual(DigOutcome.Invalid, server.Handle(2, new DigRequest { Number = 1 }, 80).Outcome, "never joined");

            Assert.AreEqual(0, world.Grid.ChangedVertices);
            Assert.AreEqual(0, server.PackOf(1).Total());
            Assert.AreEqual(0, server.SurfaceChanges.Count + server.BrickChanges.Count);

            int fast = 0;
            for (int i = 0; i < 40; i++)
                if (ask(new DigRequest { Action = i % 2 == 0 ? DigAction.Dig : DigAction.Drop, Vx = 81, Vz = 80 }, 100) == DigOutcome.TooFast) fast++;
            Assert.AreEqual(35, fast, "forty clicks in one instant");
        }

        [Test]
        public void ManyPlayersCreateAndLoseNothing()
        {
            TerrainWorld world = World(Hills());
            var server = new DigServer(world);
            var random = new System.Random(11);
            var numbers = new uint[20];
            for (int p = 0; p < 20; p++) server.Join(p, world.PlotWorld(76 + p % 5 * 2, 76 + p / 5 * 2), 0.0);

            // Deep and wide enough to hold everything these players can touch.
            System.Func<long> held = () =>
            {
                long units = 0;
                for (int z = 66; z < 96; z++)
                    for (int x = 66; x < 96; x++)
                        for (int level = 60; level < 200; level++) units += world.Hybrid.Blocks.At(x, z, level).Total;
                for (int p = 0; p < 20; p++) units += server.PackOf(p).Total();
                return units;
            };

            long before = held();
            int applied = 0;
            for (int i = 0; i < 3000; i++)
            {
                int p = random.Next(20);
                Vector3 eye = server.EyeOf(p);
                var ask = new DigRequest { Number = ++numbers[p], Action = (DigAction)random.Next(4), Bite = 1f };
                ask.Vx = Mathf.RoundToInt(eye.x) + random.Next(-3, 4);
                ask.Vz = Mathf.RoundToInt(eye.z) + random.Next(-3, 4);
                ask.Site = new LevelSite { X0 = ask.Vx - 2, Z0 = ask.Vz - 2, Size = 5, TargetRaw = world.Grid.GetRaw(ask.Vx, ask.Vz) };
                ask.Direction = (new Vector3((float)random.NextDouble() - 0.5f, -0.6f, (float)random.NextDouble() - 0.5f)).normalized;
                if (ask.Action == DigAction.Mine && !server.FirstSolid(eye, ask.Direction, 6f, out ask.Aim)) continue;
                if (server.Handle(p, ask, i).Applied) applied++;
            }

            Assert.Greater(applied, 800);
            Assert.AreEqual(before, held());
        }

        [Test]
        public void ServerWallsAreTheSameShapeAsDrawnOnes()
        {
            TerrainWorld world = World(Hills());
            Vector3 feet;
            DigServer server = Server(world, out feet);
            uint n = 0;
            for (int i = 0; i < 24; i++)
            {
                Vector3 to = new Vector3(Mathf.Cos(i), -1.2f, Mathf.Sin(i)).normalized, aim;
                if (server.FirstSolid(server.EyeOf(1), to, 6f, out aim))
                    server.Handle(1, new DigRequest { Number = ++n, Action = DigAction.Mine, Aim = aim, Direction = to, Bite = 1f }, i);
            }

            var drawn = new Mesh();
            var solid = new Mesh();
            SpanMeshBuilder.Surface = world.Hybrid;
            SpanMeshBuilder.Skin = world.Hybrid.Blocks;
            try
            {
                SpanMeshBuilder.Build(world.Hybrid.Spans, 140, 140, 40, 40, drawn, Vector3.zero);
                SpanMeshBuilder.CollisionOnly = true;
                SpanMeshBuilder.Build(world.Hybrid.Spans, 140, 140, 40, 40, solid, Vector3.zero);
            }
            finally
            {
                SpanMeshBuilder.CollisionOnly = false;
                SpanMeshBuilder.Surface = null;
                SpanMeshBuilder.Skin = null;
            }

            uint hash = 2166136261u;
            foreach (Vector3 v in drawn.vertices)
                unchecked { hash = (((hash ^ (uint)v.x.GetHashCode()) * 16777619u ^ (uint)v.y.GetHashCode()) * 16777619u ^ (uint)v.z.GetHashCode()) * 16777619u; }
            Debug.LogFormat("wall fingerprint {0:x8}, {1} corners", hash, drawn.vertexCount);

            Assert.Greater(solid.vertexCount, 300);
            Assert.LessOrEqual(solid.vertexCount, drawn.vertexCount);
            Assert.AreEqual(Area(drawn), Area(solid), 0.01f);
            Assert.AreEqual(0f, (drawn.bounds.min - solid.bounds.min).magnitude + (drawn.bounds.max - solid.bounds.max).magnitude, 0.001f);
        }

        static float Area(Mesh mesh)
        {
            Vector3[] v = mesh.vertices;
            float sum = 0f;
            for (int s = 0; s < mesh.subMeshCount; s++)
            {
                int[] t = mesh.GetTriangles(s);
                for (int i = 0; i < t.Length; i += 3) sum += Vector3.Cross(v[t[i + 1]] - v[t[i]], v[t[i + 2]] - v[t[i]]).magnitude * 0.5f;
            }
            return sum;
        }

        // ---- saving's groundwork ------------------------------------------------------------------------------

        [Test]
        public void OnlyChangedPlotsAreTracked()
        {
            HeightGrid grid = Hills();
            TerrainWorld world = World(grid);
            grid.TrackChanges();
            ushort before = grid.GetRaw(80, 80);

            world.Shovel(80, 80, -1);
            Assert.AreEqual(1, grid.ChangedVertices);
            foreach (KeyValuePair<int, ushort> c in grid.Changed)
            {
                Assert.AreEqual(80 * grid.VertsX + 80, c.Key);
                Assert.AreEqual(before, c.Value);
            }

            world.Shovel(80, 80, +1);
            Assert.AreEqual(0, grid.ChangedVertices, "back where it started");
        }

        [Test]
        public void MapFingerprintNoticesOneChangedHeight()
        {
            var map = new WorldBakeData { CellsX = 4, CellsZ = 4, CellSize = 1f, Heights = new ushort[25], LayerNames = new[] { "grass" }, Dominant = new byte[4] };
            ulong before = map.Fingerprint();
            Assert.AreEqual(before, map.Fingerprint());
            map.Heights[7]++;
            Assert.AreNotEqual(before, map.Fingerprint());
        }
    }
}
