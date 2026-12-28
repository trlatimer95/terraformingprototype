using System.Collections.Generic;
using Unity.Networking.Transport;
using UnityEngine;
using Terraform.Core;
using Terraform.Play;
using Terraform.Simulation;
using Terraform.Span;

namespace Terraform.Net
{
    /// <summary>
    /// A server people join. It owns the ground and every player's body; a player sends only keys, a
    /// heading and clicks. Each update: take in what arrived, walk and dig, bring collision up to date
    /// once, then tell everyone what changed.
    /// </summary>
    [DefaultExecutionOrder(-50)]
    public sealed class NetServer : MonoBehaviour
    {
        public NativeHybridBootstrap Scene;

        sealed class Player
        {
            public NetPeer Peer;
            public int Id;
            public PlayerBody Body;            // null until the player has said hello properly
            public uint Moved;                 // the last movement number walked
            public MoveCommand Last;
            public float Allowance = MostSaved;
            public byte Swings;
            public int Vein = -1;
            public int Rushed;
            public readonly List<DigReply> Replies = new List<DigReply>();
            public bool Joining, Joined;
            public string Leaving;
            public string Name;
            public byte[] Question;            // asked for the password, and not yet answered
            public float DropAt;               // when to hang up on someone who has not been let in
            public string From;
        }

        const int Tick = 30;
        static readonly int MostPlayers = NetMode.Number("-players", 16);

        /// <summary>Others this near are sent every update, further ones every third, and beyond that not at all.</summary>
        const float Near = 60f, Far = 250f;
        const int LargestState = 1100;

        /// <summary>
        /// Seconds of movement a player may be behind and make up at once. Time is handed out by the
        /// server's clock, so claiming longer frames than have passed gets nobody anywhere faster.
        /// </summary>
        const float MostSaved = 1f;

        const float CheckEvery = 5f;

        /// <summary>Seconds a stranger has to be let in, and that a refusal has to reach them.</summary>
        const float Patience = 15f, Farewell = 2f;

        /// <summary>Connections kept open beyond the players, so strangers cannot fill the server without a password.</summary>
        const int Strangers = 16;

        /// <summary>Wrong passwords allowed from one address in a minute.</summary>
        const int Guesses = 5;
        readonly Dictionary<string, List<float>> _wrong = new Dictionary<string, List<float>>();
        System.Diagnostics.Process _owner;
        float _nextOwner;

        NetworkDriver _driver;
        NetworkPipeline _sure, _quick;
        readonly List<Player> _players = new List<Player>();
        readonly List<byte[]> _messages = new List<byte[]>();
        DigServer _server;
        ServerGround _ground;
        GroundSender _sender;
        int _nextId = 1;
        float _nextCheck, _nextReport;
        int _digs, _groundBytes, _update, _lastLeft = -10;
        readonly NetMeter _meter = new NetMeter();

        void Start()
        {
            Application.runInBackground = true;
            _meter.Start();
            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = Tick;
            Time.fixedDeltaTime = 1f / Tick;
            Scene.HoldPlayer = true;

            // Players walk through each other, so nobody can block a mine. The aiming layer is the players' own.
            int layer = LayerMask.NameToLayer("Ignore Raycast");
            Physics.IgnoreLayerCollision(layer, layer);

            _server = new DigServer(Scene.World, new DigServer.Limits { EyeHeight = Scene.EyeHeight, Reach = Scene.Reach, ActionsPerSecond = 8f, Burst = 8f });
            _ground = new ServerGround(_server, Scene.TerrainView, Scene.DugGround);
            _sender = new GroundSender(Scene.World);

            if (NetMode.Public && string.IsNullOrEmpty(NetMode.Password))
            {
                Debug.LogError("[SERVER] a public server needs a password, in the environment variable TERRAFORM_PASSWORD");
                Application.Quit(4);
                enabled = false;
                return;
            }
            int owner = NetMode.Number("-ownedBy", 0);
            if (owner != 0)
            {
                try { _owner = System.Diagnostics.Process.GetProcessById(owner); }
                catch (System.ArgumentException) { Application.Quit(); enabled = false; return; }
            }

            _driver = NetMode.Open(out _sure, out _quick);
            NetworkEndpoint at = (NetMode.Public ? NetworkEndpoint.AnyIpv4 : NetworkEndpoint.LoopbackIpv4).WithPort(NetMode.Port);
            if (_driver.Bind(at) != 0 || _driver.Listen() != 0)
            {
                Debug.LogErrorFormat("[SERVER] cannot use port {0}. Is another server running?", NetMode.Port);
                Application.Quit(3);
                enabled = false;
                return;
            }
            Debug.LogFormat("[SERVER] ready on port {0}, for {1}; map {2} ({3:x16})", NetMode.Port,
                            NetMode.Public ? "anyone who can reach this computer" : "this computer only", Scene.MapName, Scene.MapFingerprint);
        }

        void OnDestroy()
        {
            foreach (Player p in _players) p.Peer.Dispose();
            if (_driver.IsCreated) _driver.Dispose();
        }

        void Update()
        {
            if (!_driver.IsCreated) return;
            _update++;
            _driver.ScheduleUpdate().Complete();
            _meter.Mark(NetMeter.Part.Receive);

            // Asked, not only heard: when someone else connects in the same moment they take over the slot, and
            // the news that this one left is lost. Before anyone new, so a place is free as soon as it is left.
            for (int i = _players.Count - 1; i >= 0; i--)
            {
                if (_driver.GetConnectionState(_players[i].Peer.Connection) != NetworkConnection.State.Disconnected) continue;
                _players[i].Leaving = _players[i].Leaving ?? "left";
                Remove(i);
            }

            for (NetworkConnection c = _driver.Accept(); c.IsCreated; c = _driver.Accept())
            {
                // The library hands a slot on at once, and can then give the newcomer the last words of whoever had it,
                // after which it takes everything the newcomer sends for old news. Their game calls again in a moment.
                if (_update - _lastLeft <= 1) { _driver.Disconnect(c); _lastLeft = _update; continue; }
                if (_players.Count >= MostPlayers + Strangers) { _driver.Disconnect(c); continue; }
                string from = _driver.GetRemoteEndpoint(c).ToString();
                int colon = from.LastIndexOf(':');
                _players.Add(new Player { Peer = new NetPeer(c, _sure, _quick, 1024), Id = _nextId++, DropAt = Time.realtimeSinceStartup + Patience,
                                          From = colon > 0 ? from.Substring(0, colon) : from });
            }

            foreach (Player p in _players)
            {
                p.Allowance = Mathf.Min(MostSaved, p.Allowance + Time.unscaledDeltaTime);
                Listen(p);
                if (p.Body == null && p.Leaving == null && Time.realtimeSinceStartup > p.DropAt)
                {
                    p.Leaving = "was never let in";
                    _driver.Disconnect(p.Peer.Connection);
                }
            }

            _meter.Mark(NetMeter.Part.Players);

            byte[] changes = _sender.Changes(_server);
            _meter.Mark(NetMeter.Part.Gather);
            _ground.CatchUp();
            _meter.Mark(NetMeter.Part.Collision);
            if (changes != null) _groundBytes += changes.Length;

            foreach (Player p in _players)
            {
                byte[] news = p.Joined ? changes : null;
                if (p.Joining) Join(p);
                if (p.Replies.Count > 0)
                {
                    var w = new NetWriter();
                    w.Byte((byte)NetMessage.Answers);
                    w.Count(p.Replies.Count);
                    foreach (DigReply reply in p.Replies) NetFormat.WriteReply(w, reply, _server.PackOf(p.Id));
                    if (news != null) w.Bytes(news);
                    p.Peer.Send(w);
                    p.Replies.Clear();
                }
                else if (news != null) p.Peer.Send(news);
            }

            float now = Time.realtimeSinceStartup;
            if (now >= _nextCheck)
            {
                _nextCheck = now + CheckEvery;
                var w = new NetWriter();
                w.Byte((byte)NetMessage.Digest);
                _sender.Digest().Write(w);
                foreach (Player p in _players) if (p.Joined) p.Peer.Send(w);
            }

            _meter.Mark(NetMeter.Part.Digest);
            foreach (Player p in _players) if (p.Joined && p.Leaving == null) SendState(p, now);
            foreach (Player p in _players) if (p.Leaving == null) p.Peer.Flush(_driver);
            _driver.ScheduleFlushSend().Complete();
            _meter.Mark(NetMeter.Part.Send);

            for (int i = _players.Count - 1; i >= 0; i--) if (_players[i].Leaving != null) Remove(i);

            Scene.DugGround.Viewers.Clear();
            foreach (Player p in _players) if (p.Body != null) Scene.DugGround.Viewers.Add(p.Body.Feet);

            if (_owner != null && now >= _nextOwner)
            {
                _nextOwner = now + 1f;
                if (_owner.HasExited) { Debug.Log("[SERVER] the host has closed their game, so this closes too"); _owner = null; Application.Quit(); }
            }

            if (now >= _nextReport)
            {
                _nextReport = now + 30f;
                if (_players.Count > 0)
                    Debug.LogFormat("[SERVER] {0} players | {1} digs, {2:0.0} KB of ground changes | {3} columns of dug ground",
                                    _players.Count, _digs, _groundBytes / 1024f, _sender.Columns);
                _meter.Report();
            }
        }

        void Listen(Player p)
        {
            Unity.Collections.DataStreamReader reader;
            NetworkPipeline pipe;
            for (NetworkEvent.Type e = _driver.PopEventForConnection(p.Peer.Connection, out reader, out pipe); e != NetworkEvent.Type.Empty;
                 e = _driver.PopEventForConnection(p.Peer.Connection, out reader, out pipe))
            {
                if (e == NetworkEvent.Type.Disconnect) { p.Leaving = "left"; return; }
                if (e != NetworkEvent.Type.Data || p.Leaving != null) continue;
                try
                {
                    _messages.Clear();
                    p.Peer.Receive(reader, pipe, _messages);
                    foreach (byte[] m in _messages) Read(p, new NetReader(m));
                }
                catch (System.IO.InvalidDataException problem)
                {
                    p.Leaving = "sent something no honest copy of the game would: " + problem.Message;
                    _driver.Disconnect(p.Peer.Connection);
                    return;
                }
            }
        }

        void Read(Player p, NetReader r)
        {
            var kind = (NetMessage)r.Byte();
            if (kind == NetMessage.Hello) { Hello(p, r); return; }
            if (kind == NetMessage.Proof) { Proof(p, r); return; }
            if (p.Body == null) return;                       // turned away, or has not said hello

            switch (kind)
            {
                case NetMessage.Moves: Walk(p, r); break;

                case NetMessage.Dig:
                    DigRequest ask = NetFormat.ReadDig(r);
                    _server.Place(p.Id, p.Body.Feet);
                    DigReply reply = _server.Handle(p.Id, ask, Time.realtimeSinceStartupAsDouble);
                    p.Replies.Add(reply);
                    if (reply.Applied) { p.Swings++; _digs++; }
                    break;

                case NetMessage.NextVein: NextVein(p); break;

                case NetMessage.Place:
                    if (!NetMode.Testing) throw new System.IO.InvalidDataException("asked to be moved");
                    p.Body.Teleport(r.Vector());
                    break;

                default: throw new System.IO.InvalidDataException("unknown message " + kind);
            }
        }

        void Hello(Player p, NetReader r)
        {
            if (p.Body != null || p.Name != null) return;      // said once, and only once
            int version = r.Int();
            string map = r.Text();
            ulong fingerprint = r.Long();
            p.Name = JoinCheck.CleanName(version == NetFormat.Version ? r.Text() : "", p.Id);

            string no = version != NetFormat.Version ? "this server runs a different version of the game"
                      : map != Scene.MapName || fingerprint != Scene.MapFingerprint ? "this server uses a different map: " + Scene.MapName
                      : Full ? "this server is full"
                      : WrongLately(p.From) >= Guesses ? "too many wrong passwords. Try again in a minute" : null;
            if (no != null) { Refuse(p, no); return; }
            if (string.IsNullOrEmpty(NetMode.Password)) { Admit(p); return; }

            p.Question = JoinCheck.Question();
            var w = new NetWriter();
            w.Byte((byte)NetMessage.Challenge);
            w.Bytes(p.Question);
            p.Peer.Send(w);
        }

        void Proof(Player p, NetReader r)
        {
            if (p.Question == null || p.Body != null) return;
            var answer = new byte[JoinCheck.AnswerBytes];
            for (int i = 0; i < answer.Length; i++) answer[i] = r.Byte();
            bool right = JoinCheck.Right(NetMode.Password, p.Question, answer);
            p.Question = null;                       // one try for each question

            // Checked again: many connections may have been asked before any of them answered.
            if (WrongLately(p.From) >= Guesses) { Refuse(p, "too many wrong passwords. Try again in a minute"); return; }
            if (!right)
            {
                _wrong[p.From].Add(Time.realtimeSinceStartup);
                Refuse(p, "that is not the password");
                return;
            }
            if (Full) { Refuse(p, "this server is full"); return; }
            Admit(p);
        }

        /// <summary>Only people actually playing take up a place: not those turned away, still knocking or on their way out.</summary>
        bool Full
        {
            get
            {
                int n = 0;
                foreach (Player p in _players) if (p.Body != null && p.Leaving == null) n++;
                return n >= MostPlayers;
            }
        }

        int WrongLately(string from)
        {
            List<float> times;
            if (_wrong.Count > 1000) _wrong.Clear();
            if (!_wrong.TryGetValue(from, out times)) _wrong[from] = times = new List<float>();
            times.RemoveAll(t => Time.realtimeSinceStartup - t > 60f);
            return times.Count;
        }

        void Refuse(Player p, string why)
        {
            var w = new NetWriter();
            w.Byte((byte)NetMessage.Refused);
            w.Text(why);
            p.Peer.Send(w);
            p.DropAt = Time.realtimeSinceStartup + Farewell;
            Debug.LogFormat("[SERVER] turned player {0} away: {1}", p.Id, why);
        }

        void Admit(Player p)
        {
            var w = new NetWriter();

            // In a row, so two people arriving do not stand inside each other.
            Vector3 aside = Quaternion.Euler(0f, Scene.JoinYaw, 0f) * Vector3.right * ((p.Id - 1) % 5 * 1.5f);
            Vector3 at = Stand(Scene.JoinAt + aside);

            var go = new GameObject("Player " + p.Id);
            go.layer = LayerMask.NameToLayer("Ignore Raycast");
            go.transform.position = at;
            p.Body = new PlayerBody(PlayerBody.AddCapsule(go));
            _server.Join(p.Id, at, Time.realtimeSinceStartupAsDouble);

            w.Byte((byte)NetMessage.Welcome);
            w.Count(p.Id);
            w.Vector(at);
            w.Float(Scene.JoinYaw);
            p.Peer.Send(w);
            p.Joining = true;

            var all = new List<Player>();
            foreach (Player o in _players) if (o.Body != null && o.Leaving == null) all.Add(o);
            p.Peer.Send(Names(all));
            NetWriter arrival = Names(new List<Player> { p });
            foreach (Player o in all) if (o != p) o.Peer.Send(arrival);
        }

        static NetWriter Names(List<Player> who)
        {
            var w = new NetWriter();
            w.Byte((byte)NetMessage.Names);
            w.Count(who.Count);
            foreach (Player p in who) { w.Count(p.Id); w.Text(p.Name); }
            return w;
        }

        /// <summary>After this update's changes were gathered, so everything later is news to them and nothing is missed.</summary>
        void Join(Player p)
        {
            int bytes = 0;
            foreach (byte[] m in _sender.Everything()) { p.Peer.Send(m); bytes += m.Length; }
            var w = new NetWriter();
            w.Byte((byte)NetMessage.Joined);
            _sender.Digest().Write(w);
            p.Peer.Send(w);
            p.Joining = false;
            p.Joined = true;
            Debug.LogFormat("[SERVER] player {0} ({2}) joined, sent {1:0.0} KB of dug ground", p.Id, bytes / 1024f, p.Name);
        }

        /// <summary>Repeats of moves already walked are skipped: each packet carries recent ones again in case some were lost.</summary>
        void Walk(Player p, NetReader r)
        {
            uint number = r.UInt();
            for (int n = r.Items(6); n > 0; n--, number++)
            {
                MoveCommand move = MoveCommand.Read(r, number);
                if (number <= p.Moved) continue;
                p.Moved = number;
                p.Last = move;
                if (move.Seconds > MoveCommand.Longest + 0.001f || move.Seconds > p.Allowance) { p.Rushed++; continue; }
                p.Allowance -= move.Seconds;
                p.Body.Run(move, Underfoot(p.Body.Feet));
            }
        }

        Collider Underfoot(Vector3 at)
        {
            Collider brick = Scene.DugGround.ColliderAt(at);
            return brick != null ? brick : Scene.TerrainView.ColliderAt(at.x, at.z);
        }

        Vector3 Stand(Vector3 at)
        {
            at.y = Scene.World.GroundMetresAt(at.x, at.z);
            while (at.y > Scene.World.Settings.FloorMetres + 0.1f && !Scene.World.SolidAt(at + Vector3.down * 0.1f)) at.y -= 0.1f;
            at.y += 0.3f;
            return at;
        }

        /// <summary>A help for trying things out, as O is when playing alone. A real server would not offer it.</summary>
        void NextVein(Player p)
        {
            IReadOnlyList<OreField.Found> all = Scene.World.Deposits;
            if (all.Count == 0) return;
            p.Vein = (p.Vein + 1) % all.Count;
            OreField.Found d = all[p.Vein];
            p.Body.Teleport(Stand(new Vector3(d.X, 0f, d.Z)));

            float soil = Scene.World.SoilThicknessAt(d.X, d.Z);
            var w = new NetWriter();
            w.Byte((byte)NetMessage.Note);
            w.Text(string.Format("{0}: dig {1:0.0} m, then it runs {2} for {3:0} m", SpanMaterials.Names[d.Material], soil + d.Depth,
                                 TerrainWorld.HeadingName(d.Heading), d.Length));
            p.Peer.Send(w);
        }

        void SendState(Player to, float now)
        {
            var w = new NetWriter();
            w.Byte((byte)NetMessage.State);
            w.Double(now);
            BodyState own = to.Body.State;
            w.Count(to.Moved);
            w.Vector(own.Feet);
            w.Float(own.Fall);
            w.Bool(own.Grounded);

            w.Count(_players.Count);

            // Whoever does not fit goes first next time, so in a crowd everyone is still heard of.
            int n = _players.Count, start = _update * 37 % n;
            for (int i = 0; i < n && w.Length < LargestState; i++)
            {
                Player p = _players[(start + i) % n];
                if (p == to || !p.Joined) continue;
                float far = (p.Body.Feet - own.Feet).sqrMagnitude;
                if (far > Far * Far || far > Near * Near && (_update + p.Id) % 3 != 0) continue;
                StateFormat.WriteOther(w, own.Feet, p.Id, p.Body.Feet, p.Last, p.Swings);
            }
            to.Peer.SendQuick(_driver, w);
        }

        void Remove(int i)
        {
            Player p = _players[i];
            _lastLeft = _update;
            Debug.LogFormat("[SERVER] player {0} {1} at {3}{2}", p.Id, p.Leaving, p.Rushed > 0 ? " (" + p.Rushed + " moves ignored as too fast)" : "",
                            p.Body != null ? p.Body.Feet.ToString("0.000") : "nowhere");
            if (p.Body != null)
            {
                _server.Leave(p.Id);
                Destroy(p.Body.Capsule.gameObject);
            }
            p.Peer.Dispose();
            _players.RemoveAt(i);
        }
    }
}
