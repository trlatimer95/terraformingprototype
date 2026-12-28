using System.Collections.Generic;
using Unity.Networking.Transport;
using UnityEngine;
using Terraform.Core;
using Terraform.Play;
using Terraform.Save;
using Terraform.Simulation;
using Terraform.Span;

namespace Terraform.Net
{
    /// <summary>
    /// A player on someone's server. Walking happens here at once and is corrected if the server disagrees;
    /// digging happens there, and shows here when the server says so.
    /// </summary>
    [DefaultExecutionOrder(-50)]
    public sealed class NetClient : MonoBehaviour
    {
        public DiggableTerrain Scene;

        /// <summary>The connection of a terrain, or null when it is not on a server.</summary>
        public static NetClient Of(DiggableTerrain terrain) { return terrain != null ? terrain.GetComponent<NetClient>() : null; }

        /// <summary>Said under a problem, for whatever menu the game has.</summary>
        public static string HowToLeave = "Press Esc to quit";

        const float SendEvery = 1f / 30f;

        NetworkDriver _driver;
        NetworkPipeline _sure, _quick;
        NetPeer _peer;
        GroundReceiver _ground;
        readonly List<byte[]> _messages = new List<byte[]>();
        WalkHistory _walk;
        ShovelGuesses _guesses;
        Vector3 _eased;
        int _players = 1;

        /// <summary>A server may hang up before saying anything, meaning only: call again.</summary>
        const int MostRedials = 20;
        const float RedialAfter = 0.5f;
        NetworkEndpoint _to;
        bool _answered;
        int _redials;
        float _redialAt = -1f;
        readonly Dictionary<int, string> _names = new Dictionary<int, string>();
        readonly Dictionary<uint, float> _asked = new Dictionary<uint, float>();
        readonly Dictionary<int, OtherPlayer> _others = new Dictionary<int, OtherPlayer>();
        readonly int[] _pack = new int[SpanMaterials.Solids];
        uint _dig;
        float _nextSend, _rateAt;
        long _rateIn, _rateOut;
        double _clock = double.MinValue;
        string _problem;
        bool _groundNew;

        public int Id { get; private set; }
        public bool Joined { get; private set; }
        public string Problem { get { return _problem; } }
        public IEnumerable<OtherPlayer> Others { get { return _others.Values; } }

        // ---- for the readout and for tests ----
        public int Corrections { get { return _walk.Corrections; } }
        public float WorstCorrection { get { return _walk.WorstCorrection; } }
        public ShovelGuesses Guesses { get { return _guesses; } }
        public int Checks { get; private set; }
        public int Differences { get; private set; }
        public float DelayMs { get { return _walk.DelayMs; } }
        public float KBIn { get; private set; }
        public float KBOut { get; private set; }
        public long BytesIn { get { return _peer == null ? 0 : _peer.BytesIn; } }
        public long BytesOut { get { return _peer == null ? 0 : _peer.BytesOut; } }
        public int Applied { get; private set; }
        public int Refused { get; private set; }
        public readonly List<float> ClickMs = new List<float>();
        public int Unanswered { get { return _asked.Count; } }

        public string Status
        {
            get
            {
                if (_problem != null) return "<b>" + _problem + "</b>";
                if (!Joined) return "joining...";
                return string.Format("<b>player {0}</b> of {1}   {2:0} ms   {3:0.0} KB/s in, {4:0.0} out   ground {5}", Id, _players,
                                     DelayMs, KBIn, KBOut, Differences > 0 ? "<b>DIFFERS FROM THE SERVER</b>" : Checks > 0 ? "<b>matches</b>" : "not checked yet");
            }
        }

        void Start()
        {
            Application.runInBackground = true;     // or the window you are not using would drop off the server
            Scene.HoldPlayer = true;
            _ground = new GroundReceiver(Scene.World);

            Scene.Tool.Ask = AskDig;
            _guesses = new ShovelGuesses(Scene.World, Scene.Reach);
            _walk = new WalkHistory(Scene.Rig.Player.Body, Underfoot);
            Scene.Rig.Player.Moved = _walk.Took;
            Scene.Rig.Player.Underfoot = Underfoot;

            NetworkEndpoint to;
            if (!Resolve(NetMode.Address, out to)) { Fail("cannot find a server called " + NetMode.Address); return; }
            _driver = NetMode.Open(out _sure, out _quick);
            _to = to;
            Dial();
        }

        void Dial()
        {
            if (_peer != null) _peer.Dispose();
            _answered = false;
            _redialAt = -1f;
            _peer = new NetPeer(_driver.Connect(_to), _sure, _quick, 1 << 20);
        }

        static bool Resolve(string name, out NetworkEndpoint to)
        {
            if (NetworkEndpoint.TryParse(name, NetMode.Port, out to)) return true;
            try
            {
                foreach (System.Net.IPAddress a in System.Net.Dns.GetHostAddresses(name))
                    if (a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && NetworkEndpoint.TryParse(a.ToString(), NetMode.Port, out to)) return true;
            }
            catch (System.Net.Sockets.SocketException) { }
            return false;
        }

        void OnDestroy()
        {
            if (_driver.IsCreated)
            {
                if (_peer != null && _problem == null)
                {
                    _driver.Disconnect(_peer.Connection);      // so the server need not wait to notice
                    _driver.ScheduleUpdate().Complete();
                }
                _driver.Dispose();
            }
            if (_peer != null) _peer.Dispose();
        }

        void Fail(string why)
        {
            _problem = why;
            Joined = false;
            Scene.HoldPlayer = true;
            Debug.LogWarning("[CLIENT] " + why);
        }

        // ---- each frame: hear first, then move and click, then send -------------------------------------

        void Update()
        {
            if (_peer == null || _problem != null) return;
            if (NetMode.Hosted != null && NetMode.Hosted.HasExited)
            {
                int code = NetMode.Hosted.ExitCode;
                string log = " See server.log in " + Application.persistentDataPath;
                Fail(code == NetMode.CannotOpen && Id == 0 ? "this world could not be opened. It may be damaged, or already open. Nothing in it was changed." + log
                     : code == NetMode.CannotSave ? "your server stopped because the world could not be saved. Is the disk full?" + log
                     : Id == 0 ? "your server could not start." + log : "your server has stopped");
                return;
            }
            if (_redialAt >= 0f && Time.realtimeSinceStartup >= _redialAt) Dial();
            _driver.ScheduleUpdate().Complete();

            Unity.Collections.DataStreamReader reader;
            NetworkPipeline pipe;
            for (NetworkEvent.Type e = _peer.Connection.PopEvent(_driver, out reader, out pipe); e != NetworkEvent.Type.Empty && _problem == null;
                 e = _peer.Connection.PopEvent(_driver, out reader, out pipe))
            {
                if (e == NetworkEvent.Type.Connect) { _answered = true; SayHello(); }
                else if (e == NetworkEvent.Type.Disconnect && _answered && Id == 0 && _redials++ < MostRedials) { _redialAt = Time.realtimeSinceStartup + RedialAfter; break; }
                else if (e == NetworkEvent.Type.Disconnect) Fail(Id == 0 ? "no server answered at " + NetMode.Address : "lost the connection to the server");
                else if (e == NetworkEvent.Type.Data)
                {
                    try
                    {
                        _messages.Clear();
                        _peer.Receive(reader, pipe, _messages);
                        foreach (byte[] m in _messages) if (_problem == null) Read(new ByteReader(m));
                    }
                    catch (System.Exception problem) when (problem is System.IO.InvalidDataException || problem is System.OverflowException)
                    {
                        Fail("the server sent something unreadable: " + problem.Message);
                    }
                }
            }

            _guesses.Lay(_ground.SurfaceChanges);
            ShowGround();
            foreach (OtherPlayer o in _others.Values) o.Show(Now - 0.1);
            Rates();
        }

        void LateUpdate()
        {
            if (_peer == null || _problem != null) return;
            if (Joined && Time.unscaledTime >= _nextSend && _walk.Any)
            {
                _nextSend = Time.unscaledTime + SendEvery;
                SendMoves();
            }
            _peer.Flush(_driver);
            _driver.ScheduleFlushSend().Complete();

            // A small correction moves the body at once and lets the eyes catch up.
            _eased *= Mathf.Exp(-Time.deltaTime * 14f);
            Scene.Rig.Head.localPosition = new Vector3(0f, Scene.EyeHeight, 0f) + Scene.Rig.Head.parent.InverseTransformVector(_eased);
        }

        void SayHello()
        {
            var w = new ByteWriter();
            w.Byte((byte)NetMessage.Hello);
            w.Count(NetFormat.Version);
            w.Text(Scene.MapName);
            w.Count(Scene.MapFingerprint);
            w.Text(NetMode.PlayerName);
            w.Text(ThisComputer.Secret);
            _peer.Send(w);
        }

        void Read(ByteReader r)
        {
            var kind = (NetMessage)r.Byte();
            switch (kind)
            {
                case NetMessage.Refused: Fail(r.Text()); break;

                case NetMessage.Challenge:
                    var question = new byte[JoinCheck.QuestionBytes];
                    for (int i = 0; i < question.Length; i++) question[i] = r.Byte();
                    var answer = new ByteWriter();
                    answer.Byte((byte)NetMessage.Proof);
                    answer.Bytes(JoinCheck.Answer(NetMode.Password, question));
                    _peer.Send(answer);
                    break;

                case NetMessage.Names:
                    for (int n = r.Items(2); n > 0; n--) { int id = r.Int(); _names[id] = r.Text(); }
                    break;

                case NetMessage.Welcome:
                    Id = r.Int();
                    Vector3 at = r.Vector();
                    Scene.Rig.Player.Body.Teleport(at);
                    Scene.Rig.Player.LookAt(Scene.Rig.Head.position + Quaternion.Euler(0f, r.Float(), 0f) * Vector3.forward);
                    for (int m = 0; m < _pack.Length; m++) _pack[m] = r.Signed();
                    Scene.Tool.Pack.Set(_pack);
                    break;

                case NetMessage.Ground:
                    TakeGround(r);
                    break;

                case NetMessage.Joined:
                    Check(GroundDigest.Read(r));
                    Joined = true;
                    Scene.HoldPlayer = false;
                    Debug.LogFormat("[CLIENT] joined as player {0}, {1:0.0} KB received", Id, _peer.BytesIn / 1024f);
                    break;

                case NetMessage.Digest: Check(GroundDigest.Read(r)); break;

                case NetMessage.Answers:
                    // In one message with the ground they changed, so a guess comes off exactly as the truth goes on.
                    _guesses.Lift();
                    for (int n = r.Items(3); n > 0; n--)
                    {
                        DigReply reply = NetFormat.ReadReply(r, _pack);
                        float asked;
                        if (_asked.TryGetValue(reply.Number, out asked)) ClickMs.Add((Time.realtimeSinceStartup - asked) * 1000f);
                        _asked.Remove(reply.Number);
                        if (reply.Applied) Applied++; else Refused++;
                        _guesses.Answer(reply);
                        Scene.Tool.Answered(reply, _pack);
                    }
                    if (r.Left > 0 && r.Byte() == (byte)NetMessage.Ground) TakeGround(r);
                    break;

                case NetMessage.Note: Scene.Tool.SetNote(r.Text()); break;
                case NetMessage.State: ReadState(r); break;
                default: throw new System.IO.InvalidDataException("unknown message " + kind);
            }
        }

        /// <summary>Messages arrive in order, so when this one is read our ground should be the very ground it was counted from.</summary>
        void Check(GroundDigest theirs)
        {
            Checks++;
            _guesses.Lift();
            GroundDigest ours = _ground.Digest();
            if (ours.Equals(theirs)) return;
            Differences++;
            Debug.LogErrorFormat("[CLIENT] our ground is not the server's: {0}", ours.Difference(theirs));
        }

        void TakeGround(ByteReader r)
        {
            _guesses.Lift();
            _ground.Apply(r);
            _groundNew = true;
        }

        /// <summary>Redraw once a frame however many messages came.</summary>
        void ShowGround()
        {
            if (!_groundNew && _ground.SurfaceChanges.Count == 0) return;
            _groundNew = false;
            foreach (RectInt r in _ground.SurfaceChanges)
            {
                Scene.TerrainView.Sync(r.xMin, r.yMin, r.xMax, r.yMax);
                Scene.Announce(Scene.World.AreaOf(r.xMin, r.yMin, r.xMax, r.yMax));
            }
            _ground.SurfaceChanges.Clear();

            var bricks = new List<int>(Scene.World.Hybrid.Dirty);
            Scene.DugGround.Flush();
            Scene.DugGround.SyncHoles(bricks);
            foreach (int brick in bricks) Scene.Announce(Scene.World.BrickArea(brick));
            Scene.Tool.GroundChanged();
        }

        // ---- walking -------------------------------------------------------------------------------------

        Collider Underfoot(Vector3 at)
        {
            Collider brick = Scene.DugGround.ColliderAt(at);
            return brick != null ? brick : Scene.TerrainView.ColliderAt(at.x, at.z);
        }

        void SendMoves()
        {
            var w = new ByteWriter();
            _walk.Write(w);
            _peer.SendQuick(_driver, w);
        }

        double Now { get { return Time.realtimeSinceStartupAsDouble + _clock; } }

        void ReadState(ByteReader r)
        {
            double sent = r.Double();
            // The server's clock against ours, by whichever message came quickest; it eases back in case that one was a fluke.
            _clock = System.Math.Max(_clock - 0.0005, sent - Time.realtimeSinceStartupAsDouble);

            uint walked = r.UInt();
            var theirs = new BodyState { Feet = r.Vector(), Fall = r.Float(), Grounded = r.Bool() };
            if (Joined)
            {
                Vector3 shift = _walk.Settle(walked, theirs);
                if (shift.sqrMagnitude < 1f) _eased -= shift; else _eased = Vector3.zero;
            }
            _players = r.Int();

            StateFormat.ReadOthers(r, theirs.Feet, (id, feet, yaw, pitch, swings) =>
            {
                OtherPlayer o;
                if (!_others.TryGetValue(id, out o)) _others[id] = o = new OtherPlayer(id, Scene);
                o.Heard(sent, feet, yaw, pitch, swings);
            });

            // Far players are mentioned less often, and those out of sight not at all.
            foreach (int id in new List<int>(_others.Keys))
                if (sent - _others[id].LastHeard > 1.0) { _others[id].Remove(); _others.Remove(id); }
        }

        // ---- asking ----------------------------------------------------------------------------------------

        void AskDig(DigRequest ask)
        {
            if (!Joined) return;
            ask.Number = ++_dig;
            _asked[ask.Number] = Time.realtimeSinceStartup;
            if (ask.Action != DigAction.Mine && _guesses.Add(ask, Scene.Rig.Head.position, _ground.SurfaceChanges)) ShowGround();
            var w = new ByteWriter();
            NetFormat.WriteDig(w, ask);
            _peer.Send(w);
        }

        /// <summary>For tests: say anything at all to the server.</summary>
        internal void SendRaw(byte[] message) { _peer.Send(message); }

        public void AskNextVein()
        {
            if (!Joined) return;
            var w = new ByteWriter();
            w.Byte((byte)NetMessage.NextVein);
            _peer.Send(w);
        }

        void Rates()
        {
            float passed = Time.realtimeSinceStartup - _rateAt;
            if (passed < 1f) return;
            KBIn = (_peer.BytesIn - _rateIn) / 1024f / passed;
            KBOut = (_peer.BytesOut - _rateOut) / 1024f / passed;
            _rateIn = _peer.BytesIn;
            _rateOut = _peer.BytesOut;
            _rateAt = Time.realtimeSinceStartup;
        }

        public string NameOf(int id)
        {
            string name;
            return _names.TryGetValue(id, out name) ? name : "Player " + id;
        }

        GUIStyle _big;

        void OnGUI()
        {
            foreach (OtherPlayer o in _others.Values) o.Label(Scene.Cam, NameOf(o.Id));
            if (Joined) return;
            if (_big == null) _big = new GUIStyle(GUI.skin.box) { fontSize = 20, alignment = TextAnchor.MiddleCenter, wordWrap = true };
            string text = _problem != null ? _problem + "\n\n" + HowToLeave : Id == 0 ? (NetMode.Hosted != null ? "Starting your server..." : "Connecting to " + NetMode.Address + "...") : "Loading the ground...";
            GUI.Box(new Rect(Screen.width * 0.5f - 260f, Screen.height * 0.5f - 60f, 520f, 120f), text, _big);
        }
    }
}
