using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using UnityEngine;
using Terraform.Core;
using Terraform.Net;
using Terraform.Play;
using Terraform.Simulation;
using Terraform.Span;

namespace Terraform.Tests
{
    /// <summary>Two copies of one world, one of them only ever told about the other.</summary>
    public class GroundSyncTests
    {
        const int Size = 160;

        static HeightGrid Hills()
        {
            var grid = new HeightGrid(Size, Size, 1f, Vector3.zero, 60f);
            for (int z = 0; z <= Size; z++)
                for (int x = 0; x <= Size; x++)
                    grid.SetRaw(x, z, HeightGrid.SnapRaw(60f + 14f * Mathf.Sin(x * 0.045f) * Mathf.Cos(z * 0.037f), 2));
            return grid;
        }

        static TerrainWorld World() { return new TerrainWorld(Hills(), new TerrainWorldSettings { ColumnSize = 0.5f, SurfaceDetail = 2, UndoSteps = 1 }); }

        sealed class Pair
        {
            public TerrainWorld Real = World(), Copy = World();
            public DigServer Server;
            public GroundSender Sender;
            public GroundReceiver Receiver;
            public int Bytes, Messages, Applied, Mined;
            readonly System.Random _random;
            uint _number;

            public Pair(int seed)
            {
                Real.BuildOreField();
                Real.FindDeposits();
                Server = new DigServer(Real, new DigServer.Limits { ActionsPerSecond = 1000f, Burst = 1000f });
                Sender = new GroundSender(Real);
                Receiver = new GroundReceiver(Copy);
                _random = new System.Random(seed);
                Server.Join(1, Real.PlotWorld(80, 80), 0.0);
            }

            float Range(float a, float b) { return a + (float)_random.NextDouble() * (b - a); }

            /// <summary>One update's worth of work at one place: shovels, levelling and swings mixed up.</summary>
            public void Work(Vector3 middle, int actions)
            {
                for (int i = 0; i < actions; i++)
                {
                    Vector3 feet = middle + new Vector3(Range(-4f, 4f), 0f, Range(-4f, 4f));
                    feet.y = Floor(feet);
                    Server.Place(1, feet);
                    int vx = Mathf.RoundToInt(feet.x + Range(-3f, 3f)), vz = Mathf.RoundToInt(feet.z + Range(-3f, 3f));
                    var ask = new DigRequest { Number = ++_number, Vx = vx, Vz = vz, Bite = _random.Next(3) == 0 ? 0.5f : 1f, Selective = _random.Next(6) == 0 };
                    int kind = _random.Next(7);
                    ask.Action = kind == 0 ? DigAction.Dig : kind == 1 ? DigAction.Drop : kind == 2 ? DigAction.Level : kind == 6 ? DigAction.Flatten : DigAction.Mine;
                    ask.Site = new LevelSite { X0 = vx - 2, Z0 = vz - 2, Size = 5, TargetRaw = Real.Grid.GetRaw(vx, vz) };
                    if (ask.Action == DigAction.Mine)
                    {
                        ask.Direction = Quaternion.Euler(Range(-10f, 70f), Range(0f, 360f), 0f) * Vector3.forward;
                        if (!Server.FirstSolid(Server.EyeOf(1), ask.Direction, 5f, out ask.Aim)) continue;
                    }
                    if (!Server.Handle(1, ask, _number).Applied) continue;
                    Applied++;
                    if (ask.Action == DigAction.Mine) Mined++;
                }
            }

            float Floor(Vector3 at)
            {
                float y = Real.GroundMetresAt(at.x, at.z);
                at.y = y - 0.05f;
                for (int i = 0; i < 400 && !Real.SolidAt(at); i++) at.y -= 0.05f;
                return at.y + 0.05f;
            }

            public void Send()
            {
                byte[] message = Sender.Changes(Server);
                Server.ClearChanges();
                if (message == null) return;
                Bytes += message.Length;
                Messages++;
                Give(Receiver, message);
            }

            public static void Give(GroundReceiver to, byte[] message)
            {
                var r = new ByteReader(message);
                Assert.AreEqual((byte)NetMessage.Ground, r.Byte());
                to.Apply(r);
                Assert.AreEqual(0, r.Left, "bytes left over");
            }
        }

        /// <summary>Compared piece by piece, not by digest, so the digest is tested too.</summary>
        static void AssertSame(TerrainWorld real, TerrainWorld copy)
        {
            for (int z = 0; z <= Size; z++)
                for (int x = 0; x <= Size; x++) Assert.AreEqual(real.Grid.GetRaw(x, z), copy.Grid.GetRaw(x, z), "height " + x + "," + z);

            for (int b = 0; b < real.Hybrid.BricksX * real.Hybrid.BricksZ; b++)
            {
                int bx = b % real.Hybrid.BricksX, bz = b / real.Hybrid.BricksX, per = real.Hybrid.ColumnsPerBrick;
                Assert.AreEqual(real.Hybrid.BrickCeded(bx, bz), copy.Hybrid.BrickCeded(bx, bz), "dug brick " + bx + "," + bz);
                if (!real.Hybrid.BrickCeded(bx, bz)) continue;

                for (int z = bz * per - 1; z <= (bz + 1) * per; z++)
                    for (int x = bx * per - 1; x <= (bx + 1) * per; x++)
                    {
                        if (!real.Hybrid.Spans.InBounds(x, z)) continue;
                        Assert.AreEqual(real.Hybrid.TopMm(x, z), copy.Hybrid.TopMm(x, z), "surface " + x + "," + z);
                        CollectionAssert.AreEqual(real.Hybrid.Spans.Column(x, z), copy.Hybrid.Spans.Column(x, z), "column " + x + "," + z);
                    }
            }
        }

        /// <summary>Draws with one world's walls while noting every look the other would have given.</summary>
        sealed class Both : IBlockSkin
        {
            public IBlockSkin A, B;
            public int Asked, Different, Ore;
            public int StepMm { get { return A.StepMm; } }
            public byte SlotAt(int x, int z, int mm, byte material)
            {
                byte a = A.SlotAt(x, z, mm, material);
                Asked++;
                if (a != B.SlotAt(x, z, mm, material)) Different++;
                if (material == SpanMaterials.Rock && a != SpanMaterials.Rock) Ore++;
                return a;
            }
        }

        static Both DrawEverything(TerrainWorld real, TerrainWorld copy)
        {
            var both = new Both { A = real.Hybrid.Blocks, B = copy.Hybrid.Blocks };
            var surface = SpanMeshBuilder.Surface; var skin = SpanMeshBuilder.Skin; bool only = SpanMeshBuilder.CollisionOnly;
            var mesh = new Mesh();
            try
            {
                SpanMeshBuilder.CollisionOnly = false;
                SpanMeshBuilder.Surface = real.Hybrid;
                SpanMeshBuilder.Skin = both;
                int per = real.Hybrid.ColumnsPerBrick;
                for (int bz = 0; bz < real.Hybrid.BricksZ; bz++)
                    for (int bx = 0; bx < real.Hybrid.BricksX; bx++)
                        if (real.Hybrid.BrickCeded(bx, bz)) SpanMeshBuilder.Build(real.Hybrid.Spans, bx * per, bz * per, per, per, mesh, Vector3.zero);
            }
            finally
            {
                SpanMeshBuilder.Surface = surface; SpanMeshBuilder.Skin = skin; SpanMeshBuilder.CollisionOnly = only;
                Object.DestroyImmediate(mesh);
            }
            return both;
        }

        [Test]
        public void ACopyStaysTheSameThroughRandomWork([Values(1, 2, 4)] int seed)
        {
            var pair = new Pair(seed);
            var places = new List<Vector3> { new Vector3(40, 0, 40), new Vector3(46, 0, 42) };
            for (int i = 0; i < 3; i++) places.Add(new Vector3(Mathf.Clamp(pair.Real.Deposits[i].X, 12, 148), 0, Mathf.Clamp(pair.Real.Deposits[i].Z, 12, 148)));

            for (int update = 0; update < 300; update++)
            {
                pair.Work(places[update % places.Count], 3);
                pair.Send();
                if (update % 50 == 0) Assert.IsTrue(pair.Sender.Digest().Equals(pair.Sender.Told()), "kept up, update " + update);
                if (update % 50 == 0) Assert.IsTrue(pair.Sender.Digest().Equals(pair.Receiver.Digest()), "update " + update + ": " + pair.Sender.Digest().Difference(pair.Receiver.Digest()));
            }

            Assert.Greater(pair.Mined, 150);
            AssertSame(pair.Real, pair.Copy);
            Both looks = DrawEverything(pair.Real, pair.Copy);
            TestContext.WriteLine("{0} actions, {1} of them swings: {2} bytes each | {3} looks, {4} of them ore, {5} different",
                                  pair.Applied, pair.Mined, pair.Bytes / pair.Applied, looks.Asked, looks.Ore, looks.Different);
            Assert.Greater(looks.Ore, 0, "no ore was ever uncovered, so this proves nothing about it");
            Assert.AreEqual(0, looks.Different, "a wall would show different ore");

            // Someone joining now gets the same ground from one delivery, and keeps up from there.
            TerrainWorld late = World();
            var joined = new GroundReceiver(late);
            foreach (byte[] message in pair.Sender.Everything()) Pair.Give(joined, message);
            Assert.IsTrue(pair.Sender.Digest().Equals(pair.Sender.Told()), "kept up: " + pair.Sender.Digest().Difference(pair.Sender.Told()));
            Assert.IsTrue(pair.Sender.Digest().Equals(joined.Digest()), "late: " + pair.Sender.Digest().Difference(joined.Digest()));
            AssertSame(pair.Real, late);
            Assert.AreEqual(0, DrawEverything(pair.Real, late).Different);

            pair.Receiver = joined;
            for (int update = 0; update < 40; update++) { pair.Work(places[update % places.Count], 3); pair.Send(); }
            AssertSame(pair.Real, late);
        }

        [Test]
        public void TheDigestNoticesOneSmallDifference()
        {
            var pair = new Pair(4);
            for (int i = 0; i < 30; i++) { pair.Work(new Vector3(40, 0, 40), 3); pair.Send(); }
            Assert.IsTrue(pair.Sender.Digest().Equals(pair.Receiver.Digest()));

            pair.Copy.Grid.SetRaw(100, 100, (ushort)(pair.Copy.Grid.GetRaw(100, 100) + 1));
            Assert.AreEqual("heights", pair.Sender.Digest().Difference(pair.Receiver.Digest()));
            pair.Copy.Grid.SetRaw(100, 100, (ushort)(pair.Copy.Grid.GetRaw(100, 100) - 1));

            foreach (int column in pair.Copy.Hybrid.StoredColumns)
            {
                int x = column % pair.Copy.Hybrid.Spans.ColumnsX, z = column / pair.Copy.Hybrid.Spans.ColumnsX;
                if (pair.Copy.Hybrid.Spans.Column(x, z).Count == 0) continue;
                pair.Copy.Hybrid.Spans.Subtract(x, z, 1000, 1001);
                break;
            }
            Assert.AreEqual("underground", pair.Sender.Digest().Difference(pair.Receiver.Digest()));
        }

        [Test]
        public void ThePlayersCopyHoldsNoVeins()
        {
            var pair = new Pair(5);
            Assert.IsNull(pair.Copy.Hybrid.Ore);
            for (int i = 0; i < 30; i++) { pair.Work(new Vector3(pair.Real.Deposits[0].X, 0, pair.Real.Deposits[0].Z), 3); pair.Send(); }

            // Everything it was told of is beside air somewhere.
            foreach (KeyValuePair<long, byte> look in pair.Copy.Hybrid.Blocks.Told)
            {
                int cx, cz, level;
                pair.Copy.Hybrid.Blocks.FromKey(look.Key, out cx, out cz, out level);
                bool open = false;
                for (int j = -1; j <= 1 && !open; j++)
                    for (int i = -1; i <= 1 && !open; i++)
                        for (float y = level * 0.5f - 0.49f; y < level * 0.5f + 1f && !open; y += 0.05f)
                            for (int c = 0; c < 4 && !open; c++)
                                open = !pair.Real.SolidAt(new Vector3(cx + i + 0.25f + c % 2 * 0.5f, y, cz + j + 0.25f + c / 2 * 0.5f));
                Assert.IsTrue(open, "told of a buried block at " + cx + "," + cz + " level " + level);
            }
        }

        [Test]
        public void NonsenseIsRefusedNotBelieved()
        {
            var pair = new Pair(6);
            pair.Work(new Vector3(40, 0, 40), 20);
            byte[] good = pair.Sender.Changes(pair.Server);
            var random = new System.Random(1);
            int refused = 0;
            for (int i = 0; i < 3000; i++)
            {
                var bad = (byte[])good.Clone();
                int length = random.Next(1, bad.Length + 1);
                for (int k = random.Next(1, 6); k > 0; k--) bad[random.Next(1, bad.Length)] = (byte)random.Next(256);
                var r = new ByteReader(bad, length);
                r.Byte();
                try { pair.Receiver.Apply(r); }
                catch (InvalidDataException) { refused++; }
                catch (System.OverflowException) { refused++; }

                var q = new ByteReader(bad, Mathf.Min(length, 40));
                try { NetFormat.ReadDig(q); } catch (InvalidDataException) { }
            }
            Assert.Greater(refused, 1000);
        }

        [Test]
        public void MessagesSurviveBeingCutUp()
        {
            var random = new System.Random(3);
            NetStream a = new NetStream(1 << 20), b = new NetStream(1 << 20);
            var sent = new List<byte[]>();
            var got = new List<byte[]>();
            var piece = new byte[1100];
            for (int i = 0; i < 200; i++)
            {
                var message = new byte[random.Next(4) == 0 ? random.Next(9000) : random.Next(60)];
                random.NextBytes(message);
                sent.Add(message);
                a.Send(message);
                for (int n = random.Next(3); n > 0 && a.Waiting > 0; n--)
                {
                    int size = a.Peek(piece, random.Next(1, piece.Length));
                    if (random.Next(5) == 0) continue;      // the connection had no room: the same piece goes later
                    a.Sent(size);
                    b.Received(piece, size, got);
                }
            }
            while (a.Waiting > 0) { int size = a.Peek(piece, piece.Length); a.Sent(size); b.Received(piece, size, got); }

            Assert.AreEqual(sent.Count, got.Count);
            for (int i = 0; i < sent.Count; i++) CollectionAssert.AreEqual(sent[i], got[i]);

            var small = new NetStream(100);
            a.Send(new byte[500]);
            int all = a.Peek(piece, piece.Length);
            Assert.Throws<InvalidDataException>(() => small.Received(piece, all, got));
        }

        [Test]
        public void RequestsAndMovesArriveAsTheyWereSent()
        {
            var ask = new DigRequest { Number = 900, Action = DigAction.Level, Vx = 12, Vz = 3000, Site = new LevelSite { X0 = -2, Z0 = 2998, Size = 5, TargetRaw = 1234 } };
            var w = new ByteWriter();
            NetFormat.WriteDig(w, ask);
            var r = new ByteReader(w.ToArray());
            r.Byte();
            Assert.AreEqual(ask, NetFormat.ReadDig(r));

            ask = new DigRequest { Number = 8, Action = DigAction.Flatten, Vx = 12, Vz = 3000, Site = new LevelSite { TargetRaw = 4321 } };
            w = new ByteWriter();
            NetFormat.WriteDig(w, ask);
            r = new ByteReader(w.ToArray());
            r.Byte();
            Assert.AreEqual(ask, NetFormat.ReadDig(r));

            ask = new DigRequest { Number = 7, Action = DigAction.Mine, Aim = new Vector3(1.5f, -2f, 3f), Direction = Vector3.down, Bite = 0.5f, Selective = true };
            w = new ByteWriter();
            NetFormat.WriteDig(w, ask);
            r = new ByteReader(w.ToArray());
            r.Byte();
            Assert.AreEqual(ask, NetFormat.ReadDig(r));

            var reply = new DigReply { Number = 7, Outcome = DigOutcome.Refused, Reason = "no", Vx = 3000, Vz = 12, Material = new BlockMix { Bits = 77 } };
            w = new ByteWriter();
            NetFormat.WriteReply(w, reply, new MaterialPack());
            Assert.AreEqual(reply, NetFormat.ReadReply(new ByteReader(w.ToArray()), new int[SpanMaterials.Solids]));

            for (int i = 0; i < 9; i++)
            {
                MoveCommand move = MoveCommand.From(0.0166f, -37.3f + i * 91f, i * 20 - 80, i % 3 - 1, i / 3 - 1, i % 2 == 0, i % 4 == 0);
                w = new ByteWriter();
                move.Write(w);
                Assert.AreEqual(6, w.Length);
                Assert.AreEqual(move, MoveCommand.Read(new ByteReader(w.ToArray()), 0));
            }
        }

        [Test]
        public void ShovelsFarApartAreRedrawnApart()
        {
            var pair = new Pair(8);
            uint number = 0;
            foreach (int at in new[] { 20, 140, 22 })
            {
                pair.Server.Place(1, pair.Real.PlotWorld(at, at));
                Assert.IsTrue(pair.Server.Handle(1, new DigRequest { Number = ++number, Vx = at, Vz = at }, at).Applied);
            }
            pair.Send();

            int area = 0;
            foreach (RectInt r in pair.Receiver.SurfaceChanges) area += r.width * r.height;
            Assert.AreEqual(2, pair.Receiver.SurfaceChanges.Count);
            Assert.Less(area, 100);
            foreach (int at in new[] { 20, 22, 140 })
                Assert.IsTrue(pair.Receiver.SurfaceChanges.Exists(r => r.xMin <= at - 2 && r.xMax >= at + 2 && r.yMin <= at - 2 && r.yMax >= at + 2), "plot " + at);
        }

        [Test]
        public void ABotsPictureAgreesWithTheServer()
        {
            var pair = new Pair(7);
            var picture = new GroundPicture(World());
            for (int i = 0; i < 60; i++)
            {
                pair.Work(new Vector3(40 + i % 2 * 6, 0, 40), 3);
                byte[] message = pair.Sender.Changes(pair.Server);
                pair.Server.ClearChanges();
                if (message == null) continue;
                var r = new ByteReader(message);
                r.Byte();
                picture.Apply(r);
                Assert.IsTrue(pair.Sender.Digest().Equals(picture.Digest()), pair.Sender.Digest().Difference(picture.Digest()));
            }
            Assert.Greater(pair.Mined, 20);
        }

        /// <summary>
        /// Two people on one patch, one of them guessing ahead of a slow server. However their shovels
        /// cross, the guesser's ground without its guesses is the server's as last heard, and once
        /// everything is answered nothing of a wrong guess is left.
        /// </summary>
        [Test]
        public void WrongGuessesLeaveNothingBehind([Values(1, 2, 3)] int seed)
        {
            TerrainWorld real = World(), copy = World(), heard = World();
            var server = new DigServer(real, new DigServer.Limits { ActionsPerSecond = 1000f, Burst = 1000f });
            var sender = new GroundSender(real);
            GroundReceiver mine = new GroundReceiver(copy), plain = new GroundReceiver(heard);
            var guesses = new ShovelGuesses(copy, 5f);
            var random = new System.Random(seed);
            Vector3 feet = real.PlotWorld(60, 60);
            server.Join(1, feet, 0);
            server.Join(2, feet, 0);
            Vector3 eye = server.EyeOf(1);

            var toServer = new Queue<KeyValuePair<int, DigRequest>>();
            var toPlayer = new Queue<KeyValuePair<int, KeyValuePair<List<DigReply>, byte[]>>>();
            uint a = 0, b = 0;
            int shown = 0;
            for (int tick = 0; tick < 1500; tick++)
            {
                bool quiet = tick > 1400;
                if (!quiet && random.Next(2) == 0)
                {
                    DigRequest ask = Shovelling(random, copy, ++a);
                    if (guesses.Add(ask, eye, mine.SurfaceChanges)) shown++;
                    toServer.Enqueue(new KeyValuePair<int, DigRequest>(tick + 5, ask));
                }

                var replies = new List<DigReply>();
                if (!quiet && random.Next(4) == 0) server.Handle(2, Shovelling(random, real, ++b), tick);
                if (!quiet && tick > 1000 && random.Next(40) == 0)     // somebody opens the ground beside them
                {
                    var swing = new DigRequest { Number = ++b, Action = DigAction.Mine, Direction = new Vector3(random.Next(-2, 3) * 0.3f, -1f, random.Next(-2, 3) * 0.3f).normalized, Bite = 1f };
                    if (server.FirstSolid(eye, swing.Direction, 5f, out swing.Aim)) server.Handle(2, swing, tick);
                }
                while (toServer.Count > 0 && toServer.Peek().Key <= tick) replies.Add(server.Handle(1, toServer.Dequeue().Value, tick));
                byte[] changes = sender.Changes(server);
                server.ClearChanges();
                if (replies.Count > 0 || changes != null)
                    toPlayer.Enqueue(new KeyValuePair<int, KeyValuePair<List<DigReply>, byte[]>>(tick + 5, new KeyValuePair<List<DigReply>, byte[]>(replies, changes)));

                bool any = false;
                while (toPlayer.Count > 0 && toPlayer.Peek().Key <= tick)
                {
                    var got = toPlayer.Dequeue().Value;
                    any = true;
                    guesses.Lift();
                    foreach (DigReply reply in got.Key) guesses.Answer(reply);
                    if (got.Value == null) continue;
                    Pair.Give(mine, got.Value);
                    Pair.Give(plain, got.Value);
                }
                if (any)
                {
                    Assert.IsTrue(plain.Digest().Equals(mine.Digest()), "tick " + tick + ": guesses mixed with the truth: " + plain.Digest().Difference(mine.Digest()));
                    guesses.Lay(mine.SurfaceChanges);
                }
            }

            Assert.AreEqual(0, guesses.Waiting);
            AssertSame(real, copy);
            TestContext.WriteLine("{0} asked, {1} shown at once: {2} right, {3} wrong, {4} waited", a, shown, guesses.Right, guesses.Wrong, guesses.NotGuessed);
            Assert.Greater(guesses.Right, 100);
            Assert.Greater(guesses.Wrong, 0, "never wrong, so this proves nothing about being wrong");
        }

        static DigRequest Shovelling(System.Random random, TerrainWorld world, uint number)
        {
            int vx = 60 + random.Next(-3, 4), vz = 60 + random.Next(-3, 4), kind = random.Next(6);
            return new DigRequest
            {
                Number = number, Vx = vx, Vz = vz, Action = kind == 0 ? DigAction.Drop : kind < 3 ? DigAction.Dig : kind == 5 ? DigAction.Flatten : DigAction.Level,
                Site = new LevelSite { X0 = 58, Z0 = 58, Size = 5, TargetRaw = world.Grid.GetRaw(60, 60) },
            };
        }

        [Test]
        public void OnlyThePasswordAnswersTheQuestion()
        {
            byte[] question = JoinCheck.Question(), another = JoinCheck.Question();
            byte[] answer = JoinCheck.Answer("spade and pick", question);
            Assert.AreEqual(JoinCheck.AnswerBytes, answer.Length);
            Assert.IsTrue(JoinCheck.Right("spade and pick", question, answer));
            Assert.IsFalse(JoinCheck.Right("spade and pic", question, answer));
            Assert.IsFalse(JoinCheck.Right("spade and pick", another, answer), "an answer overheard must not work again");
            Assert.IsFalse(JoinCheck.Right("spade and pick", null, answer));
            Assert.AreNotEqual(JoinCheck.NewPassword(), JoinCheck.NewPassword());
            Assert.AreEqual(10, JoinCheck.NewPassword().Length);
        }

        [Test]
        public void NamesAreShortAndPlain()
        {
            Assert.AreEqual("Ann-Marie O'Neil", JoinCheck.CleanName("Ann-Marie O'Neil", 1));
            Assert.AreEqual("bbigb", JoinCheck.CleanName("<b>big</b>", 1));
            Assert.AreEqual("Player 7", JoinCheck.CleanName(" \n<>", 7));
            Assert.AreEqual("Player 7", JoinCheck.CleanName(null, 7));
            Assert.AreEqual(16, JoinCheck.CleanName(new string('x', 900), 1).Length);
        }

        [Test]
        public void AGuessNeverTouchesGroundNearAMine()
        {
            TerrainWorld world = World();
            var receiver = new GroundReceiver(world);
            var guesses = new ShovelGuesses(world, 5f);
            world.Hybrid.MaterialiseCells(60, 60, 60, 60);
            ushort before = world.Grid.GetRaw(61, 61);
            Assert.IsFalse(guesses.Add(new DigRequest { Number = 1, Vx = 61, Vz = 61 }, world.PlotWorld(61, 61), receiver.SurfaceChanges));
            Assert.AreEqual(before, world.Grid.GetRaw(61, 61));
            Assert.IsTrue(guesses.Add(new DigRequest { Number = 2, Vx = 70, Vz = 70 }, world.PlotWorld(70, 70), receiver.SurfaceChanges));
        }
    }
}
