using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using UnityEngine;
using Terraform.Core;
using Terraform.Net;
using Terraform.Save;
using Terraform.Simulation;
using Terraform.Span;

namespace Terraform.Tests
{
    /// <summary>Whatever anyone was told happened is still so after the game stops, however it stops.</summary>
    public class WorldSaveTests
    {
        const int Size = 160;
        string _folder;

        [SetUp]
        public void SetUp()
        {
            _folder = Path.Combine(Path.GetTempPath(), "terraform-save-" + System.Guid.NewGuid().ToString("N"));
            WorldSave.SmallestMerge = 16 << 20;
        }

        [TearDown]
        public void TearDown()
        {
            WorldSave.SmallestMerge = 16 << 20;
            if (Directory.Exists(_folder)) Directory.Delete(_folder, true);
        }

        static TerrainWorld World(System.Action<HeightGrid> remodel = null, uint seed = 77)
        {
            var grid = new HeightGrid(Size, Size, 1f, Vector3.zero, 60f);
            for (int z = 0; z <= Size; z++)
                for (int x = 0; x <= Size; x++)
                    grid.SetRaw(x, z, HeightGrid.SnapRaw(60f + 14f * Mathf.Sin(x * 0.045f) * Mathf.Cos(z * 0.037f), 2));
            if (remodel != null) remodel(grid);
            var world = new TerrainWorld(grid, new TerrainWorldSettings { ColumnSize = 0.5f, SurfaceDetail = 2, UndoSteps = 16, OreSeed = seed });
            world.BuildOreField();
            return world;
        }

        /// <summary>Someone working away at one place, all sorts of tools mixed up.</summary>
        sealed class Worker
        {
            public readonly TerrainWorld World;
            public readonly DigServer Server;
            readonly System.Random _random;
            uint _number;
            public int Applied;

            public Worker(TerrainWorld world, int seed)
            {
                World = world;
                Server = new DigServer(world, new DigServer.Limits { ActionsPerSecond = 1000f, Burst = 1000f });
                Server.Join(1, world.PlotWorld(80, 80), 0.0);
                _random = new System.Random(seed);
            }

            public IMaterialStore Pack { get { return Server.PackOf(1); } }
            float Range(float a, float b) { return a + (float)_random.NextDouble() * (b - a); }

            public void Work(float x, float z, int actions)
            {
                for (int i = 0; i < actions; i++)
                {
                    var feet = new Vector3(x + Range(-5f, 5f), 0f, z + Range(-5f, 5f));
                    feet.y = World.GroundMetresAt(feet.x, feet.z);
                    for (int s = 0; s < 400 && !World.SolidAt(feet + Vector3.down * 0.05f); s++) feet.y -= 0.05f;
                    Server.Place(1, feet);
                    int vx = Mathf.RoundToInt(feet.x + Range(-3f, 3f)), vz = Mathf.RoundToInt(feet.z + Range(-3f, 3f));
                    var ask = new DigRequest { Number = ++_number, Vx = vx, Vz = vz, Bite = _random.Next(3) == 0 ? 0.5f : 1f };
                    int kind = _random.Next(6);
                    ask.Action = kind == 0 ? DigAction.Dig : kind == 1 ? DigAction.Drop : kind == 2 ? DigAction.Level : kind == 5 ? DigAction.Flatten : DigAction.Mine;
                    ask.Site = new LevelSite { X0 = vx - 2, Z0 = vz - 2, Size = 5, TargetRaw = World.Grid.GetRaw(vx, vz) };
                    if (ask.Action == DigAction.Mine)
                    {
                        ask.Direction = Quaternion.Euler(Range(-10f, 70f), Range(0f, 360f), 0f) * Vector3.forward;
                        if (!Server.FirstSolid(Server.EyeOf(1), ask.Direction, 5f, out ask.Aim)) continue;
                    }
                    if (Server.Handle(1, ask, _number).Applied) Applied++;
                }
                Server.ClearChanges();
            }
        }

        static readonly ulong Me = WorldSave.PlayerKey("secret", "Ann");

        WorldSave Open(TerrainWorld world, ulong map = 5) { return new WorldSave(_folder, world, "hills", map); }

        /// <summary>Everything that is saved, straight from memory, as bytes to compare.</summary>
        byte[] Whole(WorldSave save)
        {
            string path = Path.Combine(_folder, "whole.bin");
            save.WriteWhole(path);
            byte[] all = File.ReadAllBytes(path);
            File.Delete(path);
            return all;
        }

        void Dig(WorldSave save, Worker w, int updates, System.Action<int> after = null)
        {
            for (int u = 0; u < updates; u++)
            {
                w.Work(50f + 20f * (u % 4), 60f + 15f * (u % 3), 6);
                save.Note(Me, "Ann", w.Pack, new Vector3(u, 2f, 3f), 45f);
                save.Commit();
                if (after != null) after(u);
            }
        }

        [Test]
        public void AWorldComesBackExactlyAsItWas()
        {
            byte[] before;
            var w = new Worker(World(), 1);
            using (WorldSave save = Open(w.World))
            {
                Assert.IsFalse(save.Restored);
                Dig(save, w, 60);
                before = Whole(save);
            }
            Assert.Greater(w.Applied, 100);

            TerrainWorld again = World();
            using (WorldSave save = Open(again))
            {
                Assert.IsTrue(save.Restored);
                Assert.IsFalse(save.MapChanged);
                CollectionAssert.AreEqual(before, Whole(save));
                for (int m = 0; m < SpanMaterials.Solids; m++) Assert.AreEqual(w.Pack[m], save.PlayerOf(Me).Units[m]);
                Assert.AreEqual(new Vector3(59f, 2f, 3f), save.PlayerOf(Me).Feet);
            }

            // Independently of what a save writes: heights, columns and what every block holds.
            HybridWorld a = w.World.Hybrid, b = again.Hybrid;
            for (int z = 0; z <= Size; z++) for (int x = 0; x <= Size; x++) Assert.AreEqual(w.World.Grid.GetRaw(x, z), again.Grid.GetRaw(x, z));
            Assert.AreEqual(a.MaterialisedColumns, b.MaterialisedColumns);
            Assert.AreEqual(a.CededBricks, b.CededBricks);
            foreach (int c in a.StoredColumns)
                CollectionAssert.AreEqual(a.Spans.Column(c % a.Spans.ColumnsX, c / a.Spans.ColumnsX), b.Spans.Column(c % a.Spans.ColumnsX, c / a.Spans.ColumnsX));
            for (int cz = 40; cz < 110; cz++)
                for (int cx = 40; cx < 125; cx++)
                    for (int level = 60; level < 150; level++) Assert.AreEqual(a.Blocks.At(cx, cz, level).Bits, b.Blocks.At(cx, cz, level).Bits, cx + "," + cz + "," + level);
        }

        [Test]
        public void DiggingGoesOnTheSameAfterARestart()
        {
            var through = new Worker(World(), 3);
            var first = new Worker(World(), 3);
            through.Work(60f, 60f, 200);
            using (WorldSave save = Open(first.World)) { first.Work(60f, 60f, 200); save.Commit(); }

            TerrainWorld again = World();
            using (WorldSave save = Open(again))
            {
                var a = new Worker(through.World, 9);
                var b = new Worker(again, 9);
                a.Work(62f, 61f, 200);
                b.Work(62f, 61f, 200);
                Assert.AreEqual(a.Applied, b.Applied);
                Assert.AreEqual(a.Pack.ToString(), b.Pack.ToString());
            }
        }

        [Test]
        public void ACrashAtAnyByteLosesOnlyWhatNobodyWasTold()
        {
            var lengths = new List<long>();
            var states = new List<byte[]>();
            string log = Path.Combine(_folder, "changes.000001.log");
            byte[] full;
            var w = new Worker(World(), 4);
            using (WorldSave save = Open(w.World))
            {
                lengths.Add(new FileInfo(log).Length);
                states.Add(Whole(save));
                Dig(save, w, 40, u => { lengths.Add(new FileInfo(log).Length); states.Add(Whole(save)); });
                using (var file = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    full = new byte[file.Length];
                    Assert.AreEqual(full.Length, file.Read(full, 0, full.Length));
                }
            }

            var random = new System.Random(5);
            for (int n = 0; n < 30; n++)
            {
                int cut = n == 0 ? (int)lengths[7] : n == 1 ? (int)lengths[7] - 1 : n == 2 ? (int)lengths[7] + 5 : random.Next((int)lengths[0], full.Length);
                foreach (string f in Directory.GetFiles(_folder)) File.Delete(f);
                // Every other time, the space was set aside and never filled in, as after a power cut.
                byte[] left = full.Take(cut).ToArray();
                int done = lengths.FindLastIndex(l => l <= cut);
                if (n % 2 == 1) left = full.Take((int)lengths[done]).Concat(new byte[4096]).ToArray();
                File.WriteAllBytes(log, left);

                using (WorldSave save = Open(World())) CollectionAssert.AreEqual(states[done], Whole(save), "cut at " + cut);
                // And again: the torn end must not look like damage the second time.
                using (WorldSave save = Open(World())) CollectionAssert.AreEqual(states[done], Whole(save), "second start, cut at " + cut);
            }
        }

        [Test]
        public void MergingWhileDiggingChangesNothing()
        {
            WorldSave.SmallestMerge = 20000;
            var w = new Worker(World(), 6);
            byte[] before;
            using (WorldSave save = Open(w.World))
            {
                Dig(save, w, 150, u => System.Threading.Thread.Sleep(5));
                Assert.IsNull(save.Trouble);
                Assert.Greater(save.Merges, 2);
                before = Whole(save);
            }
            Assert.LessOrEqual(Directory.GetFiles(_folder, "ground.*.snap").Length, 1);
            using (WorldSave save = Open(World())) CollectionAssert.AreEqual(before, Whole(save));
        }

        [Test]
        public void ACrashBetweenMergingAndTidyingIsHarmless()
        {
            WorldSave.SmallestMerge = 20000;
            var w = new Worker(World(), 7);
            byte[] before;
            var kept = new Dictionary<string, byte[]>();
            using (WorldSave save = Open(w.World))
            {
                Dig(save, w, 60, u =>
                {
                    if (save.Merges == 0) kept["changes.000001.log"] = Read(Path.Combine(_folder, "changes.000001.log"));
                    System.Threading.Thread.Sleep(5);
                });
                before = Whole(save);
            }
            Assert.IsFalse(File.Exists(Path.Combine(_folder, "changes.000001.log")));
            File.WriteAllBytes(Path.Combine(_folder, "changes.000001.log"), kept["changes.000001.log"]);
            File.WriteAllBytes(Path.Combine(_folder, "ground.000099.snap.part"), new byte[100]);
            using (WorldSave save = Open(World())) CollectionAssert.AreEqual(before, Whole(save));
            Assert.IsFalse(File.Exists(Path.Combine(_folder, "changes.000001.log")));
        }

        static byte[] Read(string path)
        {
            using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                var all = new byte[f.Length];
                f.Read(all, 0, all.Length);
                return all;
            }
        }

        [Test]
        public void DamageIsRefusedAndLeftAlone()
        {
            var w = new Worker(World(), 8);
            using (WorldSave save = Open(w.World)) Dig(save, w, 20);
            string log = Path.Combine(_folder, "changes.000001.log");
            byte[] good = File.ReadAllBytes(log);
            var random = new System.Random(2);
            for (int n = 0; n < 20; n++)
            {
                byte[] bad = (byte[])good.Clone();
                bad[random.Next(0, good.Length * 3 / 4)] ^= (byte)(1 + random.Next(255));
                File.WriteAllBytes(log, bad);
                Assert.Throws<InvalidDataException>(() => Open(World()).Dispose());
                CollectionAssert.AreEqual(bad, File.ReadAllBytes(log));
            }
        }

        [Test]
        public void AnotherWorldsSaveIsRefused()
        {
            var w = new Worker(World(), 8);
            using (WorldSave save = Open(w.World)) Dig(save, w, 3);
            Assert.Throws<InvalidDataException>(() => Open(World(null, 78)).Dispose(), "other veins");
            Assert.Throws<InvalidDataException>(() => new WorldSave(_folder, World(), "dales", 5).Dispose(), "other map");
        }

        [Test]
        public void OneWorldCannotBeOpenTwice()
        {
            using (WorldSave save = Open(World()))
                Assert.Throws<IOException>(() => Open(World()).Dispose());
        }

        [Test]
        public void UndoIsSavedToo()
        {
            TerrainWorld world = World();
            var pack = new MaterialPack();
            byte[] before;
            using (WorldSave save = Open(world))
            {
                Assert.IsTrue(world.Shovel(50, 50, -1, pack).Applied);
                Assert.IsTrue(world.Shovel(51, 50, -1, pack).Applied);
                save.Commit();
                Assert.IsTrue(world.Undo(pack).Applied);
                save.Commit();
                before = Whole(save);
            }
            TerrainWorld again = World();
            using (WorldSave save = Open(again)) CollectionAssert.AreEqual(before, Whole(save));
            Assert.AreEqual(world.Grid.OriginalRaw(51, 50), again.Grid.GetRaw(51, 50));
        }

        [Test]
        public void ANewMapReachesUntouchedGroundAndLeavesWorkedGroundAlone()
        {
            var w = new Worker(World(), 11);
            w.World.Hybrid.ClearDirty();
            using (WorldSave save = Open(w.World)) Dig(save, w, 40);

            // Raised by two metres under some of the digging, and by one somewhere nobody has been.
            System.Action<HeightGrid> remodel = g =>
            {
                for (int z = 55; z <= 65; z++) for (int x = 45; x <= 60; x++) g.SetRaw(x, z, (ushort)(g.GetRaw(x, z) + 40));
                for (int z = 130; z <= 140; z++) for (int x = 20; x <= 30; x++) g.SetRaw(x, z, (ushort)(g.GetRaw(x, z) + 20));
            };
            TerrainWorld fresh = World(remodel), updated = World(remodel);
            byte[] after;
            using (WorldSave save = Open(updated, 6))
            {
                Assert.IsTrue(save.MapChanged);
                Assert.Greater(save.Clashes.Count, 0);
                Assert.AreEqual(2f, save.Clashes[0].LargestDifference, 1.5f);
                StringAssert.Contains("kept their old shape", File.ReadAllText(Path.Combine(_folder, "map changes to check.txt")));
                after = Whole(save);
            }

            HybridWorld a = w.World.Hybrid, b = updated.Hybrid;
            int held = 0, followed = 0;
            foreach (int c in a.StoredColumns)
            {
                int x = c % a.Spans.ColumnsX, z = c / a.Spans.ColumnsX;
                CollectionAssert.AreEqual(a.Spans.Column(x, z), b.Spans.Column(x, z));
                Assert.AreEqual(a.SurfaceMmAt(x, z), b.SurfaceMmAt(x, z), "the surface over worked ground must not move");
                held++;
            }
            for (int z = 0; z < a.Spans.ColumnsZ; z++)
                for (int x = 0; x < a.Spans.ColumnsX; x++)
                {
                    bool near = false;
                    for (int j = -8; j <= 8 && !near; j += 2) for (int i = -8; i <= 8 && !near; i += 2) near = a.IsMaterialised(x + i, z + j) && a.Spans.InBounds(x + i, z + j);
                    if (near) continue;
                    Assert.AreEqual(fresh.Hybrid.SurfaceMmAt(x, z), b.SurfaceMmAt(x, z), "untouched ground follows the new map");
                    followed++;
                }
            Assert.Greater(held, 1000);
            Assert.Greater(followed, 1000);

            using (WorldSave save = Open(World(remodel), 6))
            {
                Assert.IsFalse(save.MapChanged);
                CollectionAssert.AreEqual(after, Whole(save));
            }
        }

        [Test]
        public void ARestoredServerTellsNewPlayersEverything()
        {
            var w = new Worker(World(), 12);
            using (WorldSave save = Open(w.World)) Dig(save, w, 30);

            TerrainWorld server = World(), player = World();
            using (WorldSave save = Open(server))
            {
                var sender = new GroundSender(server);
                var receiver = new GroundReceiver(player);
                foreach (byte[] m in sender.Everything())
                {
                    var r = new ByteReader(m);
                    r.Byte();
                    receiver.Apply(r);
                }
                Assert.AreEqual(server.Hybrid.CededBricks, player.Hybrid.CededBricks);
                for (int z = 0; z <= Size; z++) for (int x = 0; x <= Size; x++) Assert.AreEqual(server.Grid.GetRaw(x, z), player.Grid.GetRaw(x, z));
                for (int b = 0; b < server.Hybrid.BricksX * server.Hybrid.BricksZ; b++)
                {
                    int per = server.Hybrid.ColumnsPerBrick, bx = b % server.Hybrid.BricksX, bz = b / server.Hybrid.BricksX;
                    if (!server.Hybrid.BrickCeded(bx, bz)) continue;
                    for (int z = bz * per; z < (bz + 1) * per; z++)
                        for (int x = bx * per; x < (bx + 1) * per; x++)
                            CollectionAssert.AreEqual(server.Hybrid.Spans.Column(x, z), player.Hybrid.Spans.Column(x, z));
                }
            }
        }
    }
}
