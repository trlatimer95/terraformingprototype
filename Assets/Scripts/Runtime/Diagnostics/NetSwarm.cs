using System.Collections.Generic;
using System.Linq;
using Unity.Networking.Transport;
using UnityEngine;
using Terraform.Net;
using Terraform.Simulation;

namespace Terraform.Play
{
    /// <summary>
    /// Stage 4 of Docs/server-test-plan.md: up to a hundred players in one program, each with its own
    /// connection to a server in another program, its own predicted body and its own record of the ground
    /// it has been told of. What they do is what ServerPlay's do.
    ///
    ///   Terraform.exe -batchmode -nographics -world gaia4k -heightWrite server -connect 127.0.0.1 -netSwarm
    ///       [-loadLate 20 -loadLateAt 30] [-loadRejoinAt 45 [-loadRejoinEvery 5]]
    ///       [-loadPlayers 100] [-loadMines 3] [-loadMiners 2] [-loadGroup 20] [-loadRadius 12] [-netSeconds 60] [-loadSeed 1]
    ///
    /// -loadLate keeps that many back, joins them all in the same moment beside the first mine while everyone else
    /// digs on, and -loadRejoinAt disconnects the same ones and has them join again.
    ///
    /// The server needs -netTest, to put them where the case wants them, and -players 100. They share one
    /// world to look at and stand on, fed by the first bot's connection. Exits 0 when every bot stayed
    /// connected, had every click answered, and matched the server's ground at every check.
    /// </summary>
    [DefaultExecutionOrder(10000)]
    public sealed class NetSwarm : BotCrew
    {
        sealed class Link
        {
            public NetPeer Peer;
            public bool Greeted, Joined, Lost;
            public WalkHistory Walk;
            public GroundPicture Picture;
            public uint Number;
            public readonly Dictionary<uint, float> Asked = new Dictionary<uint, float>();
            public int Checks, Differences, Near;
            public long In0, Out0;
            public float Dialled, RedialAt = -1f;
            public bool Answered, Frozen;
            public uint Followed;
            public float FollowedAt, PlacedAt;
            public int[] Welcomed, Carrying;
        }

        readonly List<Link> _links = new List<Link>();
        readonly List<byte[]> _messages = new List<byte[]>();
        readonly ServerLoad.Histogram _click = new ServerLoad.Histogram(), _frame = new ServerLoad.Histogram();
        readonly int[] _pack = new int[Terraform.Span.SpanMaterials.Solids];
        NetworkDriver _driver;
        NetworkPipeline _sure, _quick;
        GroundReceiver _shared;
        bool _groundNew;
        float _begun, _joined = -1f, _nextSend, _seconds, _ended;
        int _applied, _refusedByServer, _late, _checksAtEnd;
        string _firstDifference;
        int _lateOnes, _lateDone, _oldChecks, _oldDifferences;
        float _lateAt, _rejoinAt, _rejoinEvery;
        int _redials, _putRight, _frozen;
        readonly List<float> _joinMs = new List<float>();
        readonly List<float> _joinKb = new List<float>();

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Install()
        {
            if (!NetMode.Swarm || !NetMode.Client) return;
            string[] args = System.Environment.GetCommandLineArgs();
            NetSwarm s = new GameObject("NetSwarm").AddComponent<NetSwarm>();
            s._players = ServerLoad.IntArg(args, "-loadPlayers", s._players);
            s._mines = ServerLoad.IntArg(args, "-loadMines", s._mines);
            s._miners = ServerLoad.IntArg(args, "-loadMiners", s._miners);
            s._group = ServerLoad.IntArg(args, "-loadGroup", s._group);
            s._radius = ServerLoad.FloatArg(args, "-loadRadius", s._radius);
            s._seed = ServerLoad.IntArg(args, "-loadSeed", s._seed);
            s._seconds = NetMode.Number("-netSeconds", 60);
            s._lateOnes = ServerLoad.IntArg(args, "-loadLate", 0);
            s._lateAt = ServerLoad.FloatArg(args, "-loadLateAt", 30f);
            s._rejoinAt = ServerLoad.FloatArg(args, "-loadRejoinAt", 0f);
            s._rejoinEvery = ServerLoad.FloatArg(args, "-loadRejoinEvery", 0f);
        }

        void OnDestroy()
        {
            foreach (Link l in _links) l.Peer.Dispose();
            if (_driver.IsCreated) _driver.Dispose();
        }

        void Update()
        {
            if (_scene == null) { _scene = FindFirstObjectByType<NativeHybridBootstrap>(); return; }
            if (_scene.World == null || _scene.Tool == null || _scene.DugGround == null) return;
            if (!_driver.IsCreated) { Open(); return; }

            float now = Time.realtimeSinceStartup, dt = Mathf.Min(Time.unscaledDeltaTime, MoveCommand.Longest);
            if (_joined < 0f) Connect(now);
            else Latecomers(now);
            _part.Restart();
            _driver.ScheduleUpdate().Complete();
            Mark(0);
            for (int i = 0; i < _links.Count; i++) Listen(i, now);
            Mark(1);
            if (_ledger != null && _joined > 0f && _links.All(l => l.Lost)) { WriteLedger(); return; }
            ShowGround();
            Mark(2);

            if (_joined < 0f)
            {
                if (_links.Count == _players - _lateOnes && _links.All(l => l.Joined || l.Lost)) Begin(now);
                else if (now - _begun > 60f) { Say("only {0} of {1} players got in", _links.Count(l => l.Joined), _players); Application.Quit(2); enabled = false; return; }
            }
            else
            {
                bool going = now - _joined < _seconds;
                if (now - _joined > 5f) _frame.Add(Time.unscaledDeltaTime * 1000f);
                foreach (Bot b in _bots) Play(b, now, dt, going);
                if (!going && Settled(now)) { End(); return; }
            }

            Mark(3);
            bool send = now >= _nextSend;
            if (send) _nextSend = now + 1f / 30f;
            foreach (Link l in _links)
            {
                if (l.Lost || l.RedialAt >= 0f) continue;
                if (send && l.Joined && l.Walk != null && l.Walk.Any)
                {
                    var w = new NetWriter();
                    l.Walk.Write(w);
                    l.Peer.SendQuick(_driver, w);
                }
                l.Peer.Flush(_driver);
            }
            Mark(4);
            _driver.ScheduleFlushSend().Complete();
            Mark(5);
            _frames++;
        }

        // Where the bots' own time goes: a slow bot program plays badly and proves nothing about the server.
        readonly System.Diagnostics.Stopwatch _part = new System.Diagnostics.Stopwatch();
        readonly double[] _spent = new double[6];
        int _frames;

        void Mark(int i)
        {
            _spent[i] += _part.Elapsed.TotalMilliseconds;
            _part.Restart();
        }

        void Open()
        {
            Application.runInBackground = true;
            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = 60;
            _scene.HoldPlayer = true;
            int layer = LayerMask.NameToLayer("Ignore Raycast");
            Physics.IgnoreLayerCollision(layer, layer);
            _random = new System.Random(_seed);
            _shared = new GroundReceiver(_scene.World);
            _server = new DigServer(_scene.World);      // only to see with: nothing is ever dug through it
            _driver = NetMode.Open(out _sure, out _quick);
            _begun = Time.realtimeSinceStartup;
        }

        void Connect(float now)
        {
            for (int i = 0; i < 5 && _links.Count < _players - _lateOnes; i++) _links.Add(Dial(now));
        }

        Link Dial(float now)
        {
            NetworkEndpoint to = NetworkEndpoint.Parse(NetMode.Address, NetMode.Port);
            return new Link { Peer = new NetPeer(_driver.Connect(to), _sure, _quick, 1 << 20), Picture = new GroundPicture(_scene.World), Dialled = now };
        }

        void Latecomers(float now)
        {
            if (_lateOnes == 0) return;
            int first = _players - _lateOnes;
            if (_lateDone == 0 && now - _joined > _lateAt)
            {
                _lateDone = 1;
                Say("{0} joining at once, after {1} digs", _lateOnes, _applied);
                for (int i = 0; i < _lateOnes; i++) _links.Add(Dial(now));
            }
            if (_lateDone >= 1 && _rejoinAt > 0f && now - _joined > _rejoinAt && now - _joined < _seconds - 3f)
            {
                _lateDone++;
                _rejoinAt = _rejoinEvery > 0f ? _rejoinAt + _rejoinEvery : 0f;
                Say("the same {0} cut off and joining again, after {1} digs", _lateOnes, _applied);
                // Walking to the last moment: their final moves, the goodbye and the new call all reach the server together.
                for (int i = first; i < _players; i++)
                {
                    if (_links[i].Lost || _links[i].Walk == null || !_links[i].Walk.Any) continue;
                    var last = new NetWriter();
                    _links[i].Walk.Write(last);
                    _links[i].Peer.SendQuick(_driver, last);
                }
                _driver.ScheduleFlushSend().Complete();
                for (int i = first; i < _players; i++)
                {
                    Link old = _links[i];
                    _oldChecks += old.Checks;
                    _oldDifferences += old.Differences;
                    _driver.Disconnect(old.Peer.Connection);
                    old.Peer.Dispose();
                    Bot b = _bots.Find(o => o.Id == i);
                    if (b != null) { _bots.Remove(b); Destroy(b.Body.Capsule.gameObject); }
                    _links[i] = Dial(now);
                }
            }
            for (int i = first; i < _links.Count; i++)
            {
                if (!_links[i].Joined || _links[i].Walk != null) continue;
                Mine m = _mineList[0];
                Vector3 at = m.Mouth - m.Heading * 5f + new Vector3(Range(-3f, 3f), 0f, Range(-3f, 3f));
                Bot b = Add(i, Role.Shoveller, at, 4f, now);
                b.Home = m.Mouth - m.Heading * 5f;
            }
        }

        // ---- hearing ----------------------------------------------------------------------------------------

        void Listen(int i, float now)
        {
            Link l = _links[i];
            if (l.Lost) return;
            if (l.RedialAt >= 0f)
            {
                if (now < l.RedialAt) return;
                float first = l.Dialled;
                l.Peer.Dispose();
                _links[i] = l = Dial(now);
                l.Dialled = first;
                _redials++;
            }
            Unity.Collections.DataStreamReader reader;
            NetworkPipeline pipe;
            for (NetworkEvent.Type e = l.Peer.Connection.PopEvent(_driver, out reader, out pipe); e != NetworkEvent.Type.Empty;
                 e = l.Peer.Connection.PopEvent(_driver, out reader, out pipe))
            {
                if (e == NetworkEvent.Type.Connect)
                {
                    l.Answered = true;
                    var w = new NetWriter();
                    w.Byte((byte)NetMessage.Hello);
                    w.Count(NetFormat.Version);
                    w.Text(_scene.MapName);
                    w.Count(_scene.MapFingerprint);
                    w.Text("Bot " + i);
                    w.Text("bot secret " + i);
                    l.Peer.Send(w);
                }
                else if (e == NetworkEvent.Type.Disconnect && l.Answered && !l.Joined)
                {
                    l.RedialAt = now + 0.5f;          // as NetClient does
                    return;
                }
                else if (e == NetworkEvent.Type.Disconnect)
                {
                    l.Lost = true;
                    Say("bot {0} lost its connection at {1:0.0} s", i, now - _begun);
                    return;
                }
                else if (e == NetworkEvent.Type.Data)
                {
                    _messages.Clear();
                    l.Peer.Receive(reader, pipe, _messages);
                    foreach (byte[] m in _messages) Read(i, l, new NetReader(m), now);
                }
            }
        }

        void Read(int i, Link l, NetReader r, float now)
        {
            var kind = (NetMessage)r.Byte();
            switch (kind)
            {
                case NetMessage.Refused: Say("bot {0} turned away: {1}", i, r.Text()); l.Lost = true; break;
                case NetMessage.Welcome:
                    l.Greeted = true;
                    r.Int(); r.Vector(); r.Float();
                    for (int m = 0; m < _pack.Length; m++) _pack[m] = r.Signed();
                    l.Welcomed = (int[])_pack.Clone();
                    l.Carrying = (int[])_pack.Clone();
                    break;
                case NetMessage.Ground: Ground(i, l, r); break;
                case NetMessage.Joined: Check(i, l, GroundDigest.Read(r)); l.Joined = true;
                    if (_joined > 0f) { _joinMs.Add((now - l.Dialled) * 1000f); _joinKb.Add(l.Peer.BytesIn / 1024f); }
                    break;
                case NetMessage.Digest: Check(i, l, GroundDigest.Read(r)); break;

                case NetMessage.Answers:
                    for (int n = r.Items(3); n > 0; n--)
                    {
                        DigReply reply = NetFormat.ReadReply(r, _pack);
                        float asked;
                        if (l.Asked.TryGetValue(reply.Number, out asked))
                        {
                            float ms = (now - asked) * 1000f;
                            _click.Add(ms);
                            if (ms > 200f) _late++;
                        }
                        l.Asked.Remove(reply.Number);
                        if (reply.Applied) _applied++; else { _refusedByServer++; if (_refusedByServer <= 40) Say("refused at {0:0.0} s: bot {1} dig {2}: {3}", now - _joined, i, reply.Number, reply.Reason); }
                    }
                    l.Carrying = (int[])_pack.Clone();
                    if (r.Left > 0 && r.Byte() == (byte)NetMessage.Ground) Ground(i, l, r);
                    break;

                case NetMessage.State:
                    r.Double();
                    uint walked = r.UInt();
                    var theirs = new BodyState { Feet = r.Vector(), Fall = r.Float(), Grounded = r.Bool() };
                    if (l.Walk != null)
                    {
                        // The server must keep up with our walking, or it has us standing somewhere we are not.
                        if (walked != l.Followed || l.FollowedAt == 0f) { l.Followed = walked; l.FollowedAt = now; }
                        else if (now - l.FollowedAt > 2f && !l.Frozen) { l.Frozen = true; _frozen++; }
                        // A bot's first steps can overtake the message that puts it in place. Nobody real moves themselves.
                        if (now - l.PlacedAt < 2f) { l.Walk.Settle(walked, theirs); l.Walk.Corrections = 0; l.Walk.WorstCorrection = 0f; break; }
                        float worst = l.Walk.WorstCorrection;
                        l.Walk.Settle(walked, theirs);
                        if (l.Walk.WorstCorrection > worst && l.Walk.WorstCorrection > 0.5f)
                        {
                            _putRight++;
                            Say("bot {0} put right by {1:0.00} m at {2:0.0} s, to {3}, walked {4}", i, l.Walk.WorstCorrection, now - _joined, theirs.Feet.ToString("0.00"), walked);
                        }
                    }
                    r.Int();
                    int others = 0;
                    StateFormat.ReadOthers(r, theirs.Feet, (id, feet, yaw, pitch, swings) => others++);
                    l.Near = Mathf.Max(l.Near, others);
                    break;
            }
        }

        void Ground(int i, Link l, NetReader r)
        {
            if (i == 0)
            {
                _shared.Apply(r.Again());
                _groundNew = true;
            }
            l.Picture.Apply(r);
        }

        void Check(int i, Link l, GroundDigest theirs)
        {
            l.Checks++;
            GroundDigest ours = l.Picture.Digest();
            if (ours.Equals(theirs)) return;
            l.Differences++;
            if (_firstDifference == null) Say("bot {0} differs from the server: {1}", i, _firstDifference = ours.Difference(theirs));
        }

        void ShowGround()
        {
            if (!_groundNew) return;
            _groundNew = false;
            foreach (RectInt c in _shared.SurfaceChanges) _scene.TerrainView.Sync(c.xMin, c.yMin, c.xMax, c.yMax);
            _shared.SurfaceChanges.Clear();
            var bricks = new List<int>(_scene.World.Hybrid.Dirty);
            _scene.DugGround.Flush();
            _scene.DugGround.SyncHoles(bricks);
        }

        /// <summary>-loadLedger FILE: the server is going to be killed. Write down everything it had told anyone by then.</summary>
        readonly string _ledger = NetMode.Text("-loadLedger", null);

        void WriteLedger()
        {
            using (var to = new System.IO.StreamWriter(_ledger))
            {
                for (int i = 0; i < _links.Count; i++)
                {
                    to.WriteLine("W " + i + " " + string.Join(" ", _links[i].Welcomed));
                    to.WriteLine("P " + i + " " + string.Join(" ", _links[i].Carrying));
                }
                _links[0].Picture.Dump(to);
            }
            int different = _links.Sum(l => l.Differences);
            Say("LEDGER: the server went away {0:0.0} s in, after {1} digs; {2} ground checks, {3} different", Time.realtimeSinceStartup - _joined, _applied, _links.Sum(l => l.Checks), different);
            enabled = false;
            Application.Quit(different == 0 ? 0 : 1);
        }

        // ---- playing ------------------------------------------------------------------------------------------

        void Begin(float now)
        {
            _joined = _started = now;
            Say("{0} of {1} players in after {2:0.0} s", _links.Count(l => l.Joined), _players, now - _begun);
            int all = _players;
            _players -= _lateOnes;
            Lay(now + 2f);      // time to be put where they belong before anyone acts
            _players = all;
            while (_scene.DugGround.Viewers.Count < _players) _scene.DugGround.Viewers.Add(_mineList[0].Mouth);
            foreach (Link l in _links) { l.In0 = l.Peer.BytesIn; l.Out0 = l.Peer.BytesOut; }
        }

        protected override Bot Add(int id, Role role, Vector3 at, float radius, float now)
        {
            var go = new GameObject("Body " + id);
            go.layer = LayerMask.NameToLayer("Ignore Raycast");
            at = Stand(at) + Vector3.up * 0.3f;
            go.transform.position = at;

            var b = new Bot { Id = id, Role = role, Body = new PlayerBody(PlayerBody.AddCapsule(go)), Home = at, To = at, Radius = radius, LastSpot = at, LastMoved = now, NextAct = now + Range(1f, 3f) };
            int vx, vz;
            if (_scene.Grid.WorldToNearestVertex(at, out vx, out vz)) b.Level = _scene.Grid.GetRaw(vx, vz);
            _server.Join(id, at, now);
            _bots.Add(b);
            if (_scene.DugGround.Viewers.Count <= id) _scene.DugGround.Viewers.Add(at);
            _links[id].Walk = new WalkHistory(b.Body, Underfoot);
            Move(b, at);
            return b;
        }

        Collider Underfoot(Vector3 p)
        {
            Collider brick = _scene.DugGround.ColliderAt(p);
            return brick != null ? brick : _scene.TerrainView.ColliderAt(p.x, p.z);
        }

        protected override void Move(Bot b, Vector3 to)
        {
            b.Body.Teleport(to);
            var w = new NetWriter();
            w.Byte((byte)NetMessage.Place);
            w.Vector(to);
            _links[b.Id].Peer.Send(w);
            _links[b.Id].PlacedAt = Time.realtimeSinceStartup;
        }

        protected override DigReply Ask(Bot b, DigRequest ask, float now)
        {
            Link l = _links[b.Id];
            ask.Number = ++l.Number;
            l.Asked[ask.Number] = now;
            var w = new NetWriter();
            NetFormat.WriteDig(w, ask);
            l.Peer.Send(w);
            return new DigReply { Number = ask.Number };      // how it went is counted when the server says
        }

        void Play(Bot b, float now, float dt, bool going)
        {
            Link l = _links[b.Id];
            if (l.Lost) return;
            b.Wish = Vector3.zero;
            if (going && now > _joined + 2f) Think(b, now, dt);
            if (now < _joined + 3f) { l.Walk.Corrections = 0; l.Walk.WorstCorrection = 0f; }

            // Someone slowing into a spot walks for less of the frame: keys have no half way.
            float how = Mathf.Min(1f, b.Wish.magnitude);
            float yaw = how > 0.01f ? Mathf.Atan2(b.Wish.x, b.Wish.z) * Mathf.Rad2Deg : 0f;
            MoveCommand move = MoveCommand.From(how > 0.01f ? dt * how : dt, yaw, 0f, 0f, how > 0.01f ? 1f : 0f, b.Jump, b.Body.Speed > 5f);
            b.Jump = false;
            b.Body.Run(move, Underfoot(b.Body.Feet));
            l.Walk.Took(move);
            _server.Place(b.Id, b.Body.Feet);
            _scene.DugGround.Viewers[b.Id] = b.Body.Feet;
        }

        // ---- the end --------------------------------------------------------------------------------------------

        bool Settled(float now)
        {
            if (_ended == 0f)
            {
                _ended = now;
                _checksAtEnd = _links[0].Checks;
                foreach (Link l in _links) { l.In0 = l.Peer.BytesIn - l.In0; l.Out0 = l.Peer.BytesOut - l.Out0; }
            }
            return now - _ended > 20f || _links.All(l => l.Lost || l.Asked.Count == 0 && l.Checks >= _checksAtEnd + 3);
        }

        void End()
        {
            int lost = _links.Count(l => l.Lost), checks = _oldChecks + _links.Sum(l => l.Checks), different = _oldDifferences + _links.Sum(l => l.Differences), open = _links.Sum(l => l.Asked.Count);
            var rates = _links.Select(l => l.In0 / 1024.0 / _seconds).OrderBy(v => v).ToList();
            Say("NETWORK: {0} connections, {1} lost | {2} ground checks, {3} different | {4} clicks answered, {5} applied, {6} refused, {7} never answered",
                _links.Count, lost, checks, different, _applied + _refusedByServer, _applied, _refusedByServer, open);
            Say("CLICKS: typical {0:0} ms, 95 in 100 within {1:0} ms, slowest {2:0} ms, {3} over 200 ms | the bots' own frame avg {4:0.0} p99 {5:0.0} ms",
                _click.Percentile(0.5f), _click.Percentile(0.95f), _click.Max, _late, _frame.Average, _frame.Percentile(0.99f));
            Say("BOTS: a frame spends network in {0:0.0}, reading {1:0.0}, ground {2:0.0}, playing {3:0.0}, writing {4:0.0}, network out {5:0.0} ms",
                _spent[0] / _frames, _spent[1] / _frames, _spent[2] / _frames, _spent[3] / _frames, _spent[4] / _frames, _spent[5] / _frames);
            Say("DATA: each received {0:0.0} KB/s on average, busiest {1:0.0} | sent {2:0.0} KB/s | most others seen in one message {3}",
                rates.Average(), rates[rates.Count - 1], _links.Average(l => l.Out0 / 1024.0 / _seconds), _links.Max(l => l.Near));
            if (_lateOnes > 0)
                Say("LATE: {4} calls had to be made again, {6} players the server stopped following, {5} put right by over half a metre | {0} joins, slowest ready after {1:0} ms, typical {2:0} ms, {3:0} KB each",
                    _joinMs.Count, _joinMs.DefaultIfEmpty().Max(), _joinMs.OrderBy(v => v).ElementAtOrDefault(_joinMs.Count / 2), _joinKb.DefaultIfEmpty().Max(), _redials, _putRight, _frozen);
            Say("BODIES: {0} corrections in {1:0} player-minutes, worst {2:0.00} m | mined {3} m, stuck {4} | {5} dug bricks | {6:0} MB",
                _links.Sum(l => l.Walk == null ? 0 : l.Walk.Corrections), _players * _seconds / 60f, _links.Max(l => l.Walk == null ? 0f : l.Walk.WorstCorrection), _metres, _stuck, _scene.DugGround.BrickCount, ServerLoad.WorkingSetMb());
            enabled = false;
            Application.Quit(lost == 0 && different == 0 && open == 0 && checks > _players && _putRight == 0 && _frozen == 0 && _joinMs.Count == _lateOnes * _lateDone ? 0 : 1);
        }
    }
}
