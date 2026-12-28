using System.Collections.Generic;
using System.Diagnostics;
using UnityEngine;
using UnityEngine.LowLevel;
using Terraform.Core;
using Terraform.Simulation;
using Terraform.View;
using Debug = UnityEngine.Debug;

namespace Terraform.Play
{
    /// <summary>
    /// Stage 2 of Docs/server-test-plan.md: a server with a real body for every player. Miners dig mines
    /// they can walk in and out of, a group shovels one patch of ground together beside them, and everyone
    /// else walks about the map. No networking.
    ///
    ///   TerraformServer.exe -world gaia4k -heightWrite server -terraformPlay NAME [-loadPlayers 100]
    ///       [-loadBreak SECONDS] [-loadMines 3] [-loadMiners 2] [-loadGroup 20] [-loadRadius 12] [-loadMinutes 5] [-loadSeed 1] [-loadTick 30]
    ///
    /// Miners sink a ramp half a metre down for each metre along, then drive level galleries, and every so
    /// often walk all the way out and back. Everything they do goes through DigServer from where their body
    /// really is, so a mine nobody could stand in stops being dug.
    ///
    /// Every body is checked every update against what the rules say is solid. A body inside the ground for
    /// half a second counts as fallen through and is put back on the surface. -loadBreak takes away what one
    /// miner and one walker stand on, to prove that would be noticed.
    /// </summary>
    [DefaultExecutionOrder(10000)]
    public sealed class ServerPlay : MonoBehaviour
    {
        const float WarmUp = 5f;

        enum Role { Walker, Shoveller, Miner }

        sealed class Mine
        {
            public Vector3 Mouth;
            public Vector3 Heading;
            public readonly List<Vector3> Ramp = new List<Vector3>();
            public bool RampDone;
        }

        sealed class Bot
        {
            public int Id;
            public Role Role;
            public PlayerBody Body;
            public uint Number;

            // Walking.
            public Vector3 Home;
            public Vector3 To;
            public float Radius;
            public float Wait;
            public Vector3 Wish;
            public bool Jump;
            public float NextAct;
            public ushort Level;

            // Mining. Path runs from the mouth to the face; At is the place on it the body is making for.
            public Mine Mine;
            public bool Leads;
            public readonly List<Vector3> Path = new List<Vector3>();
            public int At;
            public Vector3 Heading;
            public int Straight;
            public int SwingsHere;
            public int Hauling;            // 0 digging, 1 on the way out, 2 on the way back
            public float NextHaul;

            // Being stuck, and being in the ground.
            public Vector3 LastSpot;
            public float LastMoved;
            public float InGround;
        }

        string _name = "play";
        int _players = 100, _mines = 3, _miners = 2, _group = 20, _seed = 1, _tick = 30;
        float _radius = 12f, _minutes = 5f, _break;

        NativeHybridBootstrap _scene;
        DigServer _server;
        ServerGround _ground;
        System.Random _random;
        readonly List<Bot> _bots = new List<Bot>();
        readonly List<Mine> _mineList = new List<Mine>();
        float _started = -1f, _nextReport;

        // One update, end to end: everything Unity does between waiting for the next tick and finishing this one.
        static readonly Stopwatch Whole = new Stopwatch();
        static ServerPlay _live;
        double _digMs, _groundMs, _moveMs, _checkMs;
        bool _measured;

        readonly ServerLoad.Histogram _whole = new ServerLoad.Histogram(), _dig = new ServerLoad.Histogram(), _collision = new ServerLoad.Histogram(),
                                      _move = new ServerLoad.Histogram(), _rest = new ServerLoad.Histogram(), _minuteWhole = new ServerLoad.Histogram(),
                                      _gap = new ServerLoad.Histogram();
        double _warmWorst;
        int _swings, _swingsMissed, _shovels, _refused, _denied, _metres, _trips, _jumps, _fell, _stuck, _jammed, _floating, _floatChecks, _touches, _spoiled;
        double _walked;
        int _check;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Install()
        {
            string[] args = System.Environment.GetCommandLineArgs();
            string name = ServerLoad.Arg(args, "-terraformPlay");
            if (name == null) return;

            var go = new GameObject("ServerPlay");
            DontDestroyOnLoad(go);
            ServerPlay play = go.AddComponent<ServerPlay>();
            play._name = name;
            play._players = ServerLoad.IntArg(args, "-loadPlayers", play._players);
            play._mines = ServerLoad.IntArg(args, "-loadMines", play._mines);
            play._miners = ServerLoad.IntArg(args, "-loadMiners", play._miners);
            play._group = ServerLoad.IntArg(args, "-loadGroup", play._group);
            play._radius = ServerLoad.FloatArg(args, "-loadRadius", play._radius);
            play._minutes = ServerLoad.FloatArg(args, "-loadMinutes", play._minutes);
            play._seed = ServerLoad.IntArg(args, "-loadSeed", play._seed);
            play._tick = ServerLoad.IntArg(args, "-loadTick", play._tick);
            play._break = ServerLoad.FloatArg(args, "-loadBreak", 0f);

            _live = play;
            WrapLoop();
        }

        /// <summary>Time from the first stage after Unity's wait for the next tick to the last stage of the update.</summary>
        static void WrapLoop()
        {
            PlayerLoopSystem loop = PlayerLoop.GetCurrentPlayerLoop();
            var stages = new List<PlayerLoopSystem>(loop.subSystemList);

            // TimeUpdate holds the wait, and comes first.
            int start = stages.FindIndex(s => s.type == typeof(UnityEngine.PlayerLoop.TimeUpdate)) + 1;
            stages.Insert(start, new PlayerLoopSystem { type = typeof(ServerPlay), updateDelegate = () => Whole.Restart() });
            stages.Add(new PlayerLoopSystem { type = typeof(ServerPlay), updateDelegate = () => _live.Finish() });
            loop.subSystemList = stages.ToArray();
            PlayerLoop.SetPlayerLoop(loop);
        }

        // ---- the run ------------------------------------------------------------------------------

        void Update()
        {
            if (_scene == null)
            {
                _scene = FindFirstObjectByType<NativeHybridBootstrap>();
                return;
            }
            if (_scene.World == null || _scene.Tool == null || _scene.DugGround == null) return;

            float now = Time.realtimeSinceStartup;
            if (_started < 0f)
            {
                Begin(now);
                return;
            }

            float dt = Mathf.Min(Time.unscaledDeltaTime, 0.1f);
            var watch = Stopwatch.StartNew();

            if (_break > 0f && now - _started > _break)
            {
                _break = 0f;
                foreach (Bot b in new[] { _bots[0], _bots[_bots.Count - 1] })
                {
                    Collider c = Underfoot(b.Body.Feet);
                    Say("  BREAKING {0} under {1} {2}", c.name, b.Role, b.Id);
                    c.enabled = false;
                }
            }

            foreach (Bot b in _bots) Think(b, now, dt);
            _digMs = watch.Elapsed.TotalMilliseconds;

            _ground.CatchUp();
            _groundMs = watch.Elapsed.TotalMilliseconds - _digMs;

            // After the ground, so nobody steps onto rock that went a moment ago.
            foreach (Bot b in _bots)
            {
                Vector3 before = b.Body.Feet;
                b.Body.Step(b.Wish, b.Jump, Underfoot(before), dt);
                Vector3 after = b.Body.Feet;
                if (b.Jump) _jumps++;
                b.Jump = false;
                _walked += new Vector2(after.x - before.x, after.z - before.z).magnitude;
                _server.Place(b.Id, after);
                _scene.DugGround.Viewers[b.Id] = after;
            }
            _moveMs = watch.Elapsed.TotalMilliseconds - _digMs - _groundMs;

            foreach (Bot b in _bots) Check(b, now, dt);
            _checkMs = watch.Elapsed.TotalMilliseconds - _digMs - _groundMs - _moveMs;
            _measured = true;

            if (now >= _nextReport)
            {
                Report(now);
                _nextReport += 60f;
            }
            if (now - _started >= _minutes * 60f) End();
        }

        void Finish()
        {
            if (!_measured) return;
            _measured = false;

            double whole = Whole.Elapsed.TotalMilliseconds - _checkMs;   // the checking is the test's, not the server's
            float at = Time.realtimeSinceStartup - _started;
            if (at < WarmUp)
            {
                _warmWorst = System.Math.Max(_warmWorst, whole);
                return;
            }

            _whole.Add(whole);
            _minuteWhole.Add(whole);
            _dig.Add(_digMs);
            _collision.Add(_groundMs);
            _move.Add(_moveMs);
            _rest.Add(whole - _digMs - _groundMs - _moveMs);
            _gap.Add(Time.unscaledDeltaTime * 1000f);

            if (whole > 12.0)
                Say("SLOW update at {0:0.0} s: {1:0.0} ms | dig rules {2:0.0} | collision {3:0.0} (terrain {4:0.0}, bricks {5:0.0}, {6} rebuilt) | bodies {7:0.0} | everything else {8:0.0}",
                    at, whole, _digMs, _groundMs, _ground.TerrainMs, _ground.BricksMs, _ground.Bricks, _moveMs, whole - _digMs - _groundMs - _moveMs);
        }

        Collider Underfoot(Vector3 p)
        {
            Collider brick = _scene.DugGround.ColliderAt(p);
            return brick != null ? brick : _scene.TerrainView.ColliderAt(p.x, p.z);
        }

        // ---- setting out ----------------------------------------------------------------------------

        void Begin(float now)
        {
            _started = now;
            _nextReport = now + 60f;
            _random = new System.Random(_seed);
            _scene.HoldPlayer = true;
            _server = new DigServer(_scene.World);
            _ground = new ServerGround(_server, _scene.TerrainView, _scene.DugGround);
            _scene.Grid.TrackChanges();
            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = _tick;
            Time.fixedDeltaTime = 1f / _tick;   // physics once an update, not at its own rate

            // Somewhere with room for the mines and the group.
            Vector3 centre = Vector3.zero, group = Vector3.zero;
            for (int attempt = 0; attempt < 500; attempt++)
            {
                centre = Land(null, 0f);
                _mineList.Clear();
                for (int t = 0; t < 400 && _mineList.Count < _mines; t++)
                {
                    Vector3 at = Cell(centre + new Vector3(Range(-48f, 48f), 0f, Range(-48f, 48f)));
                    if (!Good(at, 2.5f) || _mineList.Exists(m => Flat(m.Mouth - at) < 45f || Flat(m.Mouth - at) > 98f)) continue;
                    _mineList.Add(new Mine { Mouth = at, Heading = Uphill(at) });
                }
                bool placed = false;
                for (int t = 0; t < 200 && !placed; t++)
                {
                    group = centre + new Vector3(Range(-110f, 110f), 0f, Range(-110f, 110f));
                    group.y = _scene.World.GroundMetresAt(group.x, group.z);
                    placed = Good(group, 2.5f) && !_mineList.Exists(m => Flat(m.Mouth - group) < 50f + _radius);
                }
                if (_mineList.Count == _mines && placed) break;
            }

            int id = 0;
            foreach (Mine m in _mineList)
                for (int i = 0; i < _miners && id < _players; i++)
                {
                    Bot b = Add(id++, Role.Miner, m.Mouth - m.Heading * (1 + i * 2), 3f, now);
                    b.Mine = m;
                    b.Leads = i == 0;
                    b.Heading = m.Heading;
                    b.NextHaul = now + Range(60f, 90f);
                    b.Path.Add(Stand(m.Mouth - m.Heading));
                    b.NextAct = now + 1f;
                }

            ushort level = 0;
            int gx, gz;
            if (_scene.Grid.WorldToNearestVertex(group, out gx, out gz)) level = _scene.Grid.GetRaw(gx, gz);
            for (int i = 0; i < _group && id < _players; i++)
            {
                Bot b = Add(id++, Role.Shoveller, group + new Vector3(Range(-_radius, _radius), 0f, Range(-_radius, _radius)), _radius, now);
                b.Home = group;
                b.Level = level;
            }

            while (id < _players) Add(id++, Role.Walker, Land(_bots, 100f), 60f, now);

            Say("server play '{0}': {1} players | {2} mines, {3} mining in each | {4} shovelling within {5:0} m | {6} walking | {7} minutes, seed {8}, {9} updates a second, ready {10:0.0} s after launch, {11:0} MB",
                _name, _players, _mineList.Count, _miners, _group, _radius, Mathf.Max(0, _players - _mines * _miners - _group), _minutes, _seed, _tick, now, ServerLoad.WorkingSetMb());
            foreach (Mine m in _mineList) Say("  mine at ({0:0.0}, {1:0.0}, {2:0.0}), {3:0} m from the group", m.Mouth.x, m.Mouth.y, m.Mouth.z, Flat(m.Mouth - group));
        }

        Bot Add(int id, Role role, Vector3 at, float radius, float now)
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
            _scene.DugGround.Viewers.Add(at);
            return b;
        }

        Vector3 Land(List<Bot> others, float apart)
        {
            HeightGrid grid = _scene.Grid;
            float across = grid.CellsX * grid.CellSize;
            for (int attempt = 0; attempt < 5000; attempt++)
            {
                var at = new Vector3(grid.Origin.x + Range(200f, across - 200f), 0f, grid.Origin.z + Range(200f, across - 200f));
                at.y = _scene.World.GroundMetresAt(at.x, at.z);
                if (Good(at, 3f) && (others == null || !others.Exists(o => Flat(o.Home - at) < apart))) return at;
            }
            return new Vector3(grid.Origin.x + across * 0.5f, 0f, grid.Origin.z + across * 0.5f);
        }

        bool Good(Vector3 at, float rise)
        {
            float sea = _scene.Water != null ? _scene.Water.SeaLevel : float.MinValue, h = _scene.World.GroundMetresAt(at.x, at.z);
            if (h < sea + 4f) return false;
            for (int i = 0; i < 4; i++)
                if (Mathf.Abs(_scene.World.GroundMetresAt(at.x + (i < 2 ? (i * 2 - 1) * 4f : 0f), at.z + (i < 2 ? 0f : (i * 2 - 5) * 4f)) - h) > rise) return false;
            return true;
        }

        Vector3 Uphill(Vector3 at)
        {
            Vector3 best = Vector3.right;
            float highest = float.MinValue;
            foreach (Vector3 d in Ways)
            {
                float h = _scene.World.GroundMetresAt(at.x + d.x * 12f, at.z + d.z * 12f);
                if (h > highest) { highest = h; best = d; }
            }
            return best;
        }

        static readonly Vector3[] Ways = { Vector3.right, Vector3.forward, Vector3.left, Vector3.back };

        Vector3 Cell(Vector3 at)
        {
            HeightGrid g = _scene.Grid;
            at.x = g.Origin.x + (Mathf.Floor((at.x - g.Origin.x) / g.CellSize) + 0.5f) * g.CellSize;
            at.z = g.Origin.z + (Mathf.Floor((at.z - g.Origin.z) / g.CellSize) + 0.5f) * g.CellSize;
            return Stand(at);
        }

        Vector3 Stand(Vector3 at) { at.y = _scene.World.GroundMetresAt(at.x, at.z); return at; }

        static float Flat(Vector3 v) { return Mathf.Sqrt(v.x * v.x + v.z * v.z); }

        float Range(float min, float max) { return min + (float)_random.NextDouble() * (max - min); }

        // ---- what each does -----------------------------------------------------------------------------

        void Think(Bot b, float now, float dt)
        {
            b.Wish = Vector3.zero;
            b.Body.Speed = 4.5f;

            if (b.Role == Role.Miner) { ThinkMiner(b, now); return; }

            if (now >= b.NextAct)
            {
                Shovel(b, now);
                b.NextAct = now + (b.Role == Role.Shoveller ? Range(0.8f, 1.6f) : Range(6f, 14f));
            }

            Vector3 to = b.To - b.Body.Feet;
            to.y = 0f;
            if (to.magnitude < 0.6f || Blocked(b, now, 4f))
            {
                b.Wait = b.Role == Role.Shoveller ? now + Range(1f, 4f) : now + Range(0f, 1f);
                b.To = b.Home + new Vector3(Range(-b.Radius, b.Radius), 0f, Range(-b.Radius, b.Radius));
                b.LastMoved = Mathf.Max(b.LastMoved, b.Wait);
                return;
            }
            if (now < b.Wait) return;

            b.Wish = to.normalized;
            if (b.Role == Role.Walker && b.Id % 3 == 0) b.Body.Speed = 8.5f;
            if (_random.NextDouble() < dt * 0.1) b.Jump = true;
            if (Blocked(b, now, 0.7f) && b.Body.Grounded) b.Jump = true;
        }

        /// <summary>Whether a body that wants to move has hardly done so for a while.</summary>
        static bool Blocked(Bot b, float now, float seconds)
        {
            if (Flat(b.Body.Feet - b.LastSpot) > 0.35f)
            {
                b.LastSpot = b.Body.Feet;
                b.LastMoved = Mathf.Max(b.LastMoved, now);
            }
            return now - b.LastMoved > seconds;
        }

        DigReply Ask(Bot b, DigRequest ask, float now)
        {
            ask.Number = ++b.Number;
            DigReply reply = _server.Handle(b.Id, ask, now);
            if (reply.Outcome == DigOutcome.Refused) _refused++;
            else if (!reply.Applied) _denied++;
            return reply;
        }

        void Shovel(Bot b, float now)
        {
            var ask = new DigRequest();
            Vector3 feet = b.Body.Feet;
            if (!_scene.Grid.WorldToNearestVertex(feet + new Vector3(Range(-3f, 3f), 0f, Range(-3f, 3f)), out ask.Vx, out ask.Vz)) return;

            double kind = _random.NextDouble();
            ask.Action = kind < 0.35 ? DigAction.Dig : kind < 0.7 ? DigAction.Drop : DigAction.Level;
            ask.Site = new LevelSite { X0 = ask.Vx - 2, Z0 = ask.Vz - 2, Size = 5, TargetRaw = b.Level };
            if (Ask(b, ask, now).Applied) _shovels++;
        }

        // ---- mining -----------------------------------------------------------------------------------------

        const int RampMetres = 11;

        void ThinkMiner(Bot b, float now)
        {
            Mine m = b.Mine;

            // The second miner waits outside until there is a way down, then takes a gallery of their own.
            if (!b.Leads && b.Path.Count == 1)
            {
                if (!m.RampDone) { b.LastMoved = now; return; }
                b.Path.AddRange(m.Ramp);
            }

            int end = b.Path.Count - 1;
            if (b.Hauling == 0 && now >= b.NextHaul && b.Path.Count > 4) b.Hauling = 1;

            Vector3 to = b.Path[b.At] - b.Body.Feet;
            to.y = 0f;
            if (to.magnitude < 0.2f)
            {
                if (b.Hauling == 1)
                {
                    if (b.At > 0) b.At--;
                    else { b.Hauling = 2; _touches++; }
                }
                else if (b.At < end) b.At++;
                else
                {
                    if (b.Hauling == 2) { b.Hauling = 0; b.NextHaul = now + Range(60f, 90f); _trips++; }
                    b.LastMoved = now;
                    if (now >= b.NextAct) Dig(b, now);
                    return;
                }
                to = b.Path[b.At] - b.Body.Feet;
                to.y = 0f;
            }

            b.Wish = Vector3.ClampMagnitude(to / 0.15f, 1f);   // slows into each spot rather than orbiting it
            if (Blocked(b, now, 0.7f) && b.Body.Grounded) b.Jump = true;
            if (Blocked(b, now, 6f)) Unstick(b, now, "in its mine, place " + b.At + " of " + end + (b.Hauling == 0 ? "" : ", walking " + (b.Hauling == 1 ? "out" : "back")));
        }

        void Unstick(Bot b, float now, string where)
        {
            _stuck++;
            Vector3 f = b.Body.Feet, want = b.Path[b.At];
            float other = float.MaxValue;
            foreach (Bot o in _bots) if (o != b) other = Mathf.Min(other, (o.Body.Feet - f).magnitude);
            if (other < 0.9f) _jammed++;
            if (_stuck <= 15) Say("  STUCK: miner {0} {1}, nearest body {8:0.00} m, at ({2:0.00}, {3:0.00}, {4:0.00}), wants ({5:0.00}, {6:0.00}, {7:0.00})", b.Id, where, f.x, f.y, f.z, want.x, want.y, want.z, other);
            b.Body.Teleport(want + Vector3.up * 0.3f);
            b.LastMoved = now;
            b.LastSpot = b.Body.Feet;
        }

        /// <summary>One swing at the next metre, or, when it is clear, the next metre becomes part of the way.</summary>
        void Dig(Bot b, float now)
        {
            Vector3 last = b.Path[b.Path.Count - 1];
            bool ramp = b.Leads && !b.Mine.RampDone;
            Vector3 next = last + b.Heading;
            next.y = last.y - (ramp ? 0.5f : 0f);

            float surface = _scene.World.GroundMetresAt(next.x, next.z);
            // Near the surface, open to the sky: a skin of turf overhead would only be left hanging.
            // On a ramp, headroom is for someone still standing on the step above.
            float room = ramp ? 3f : 2.2f;
            float top = surface - next.y < room + 1.2f ? surface - next.y : room;

            for (float middle = Mathf.Max(1.5f, Mathf.Ceil(top) - 0.5f); middle > 0f; middle -= 1f)
            {
                bool solid = false;
                var scrap = Vector3.zero;
                for (float up = middle + 0.45f; up > middle - 0.5f && !solid; up -= 0.15f)
                    for (int j = 0; j < 9 && !solid; j++)
                    {
                        if (up < 0.2f || up > top) continue;   // a lip that low is stepped over
                        scrap = new Vector3(next.x + (j % 3 - 1) * 0.4f, next.y + up, next.z + (j / 3 - 1) * 0.4f);
                        solid = _scene.World.SolidAt(scrap);
                    }
                if (!solid) continue;
                if (b.SwingsHere >= 14) break;   // not coming out: turn away from it

                Swing(b, next, middle, scrap, now);
                b.SwingsHere++;
                b.NextAct = now + Range(0.7f, 1f);
                return;
            }

            if (b.SwingsHere >= 14)
            {
                _spoiled++;
                b.SwingsHere = 0;
                Turn(b);
                return;
            }

            b.SwingsHere = 0;
            b.Path.Add(next);
            b.At = b.Path.Count - 1;
            _metres++;

            if (ramp)
            {
                b.Mine.Ramp.Add(next);
                if (b.Mine.Ramp.Count >= RampMetres) { b.Mine.RampDone = true; b.Straight = 3; }
                return;
            }
            if (--b.Straight <= 0) Turn(b);
        }

        void Swing(Bot b, Vector3 next, float middle, Vector3 scrap, float now)
        {
            // Aim so that the cut, which goes in past what was struck, is centred where it is wanted.
            Vector3 eye = _server.EyeOf(b.Id), face = next - b.Heading * 0.45f, dir = Vector3.down;
            float want = next.y + middle, y = want;
            for (int i = 0; i < 4; i++)
            {
                dir = (new Vector3(face.x, y, face.z) - eye).normalized;
                y = want - dir.y * 0.35f;
            }

            var ask = new DigRequest { Action = DigAction.Mine, Bite = 1f, Direction = dir };
            bool full = _server.FirstSolid(eye, dir, 3f, out ask.Aim) && Mathf.Abs(ask.Aim.x - next.x) < 0.5f && Mathf.Abs(ask.Aim.z - next.z) < 0.5f
                        && Mathf.Abs(ask.Aim.y + dir.y * 0.35f - want) < 0.3f;
            if (!full)
            {
                // Something left in a corner, or a high floor in the way: chip at that instead.
                ask.Direction = (scrap - eye).normalized;
                ask.Bite = 0.5f;
                if (!_server.FirstSolid(eye, ask.Direction, 3.5f, out ask.Aim)) { _swingsMissed++; return; }
            }
            if (Ask(b, ask, now).Applied) _swings++;
        }

        /// <summary>A new heading for a level gallery, never back under the ramp and never far away.</summary>
        void Turn(Bot b)
        {
            Vector3 foot = b.Mine.Ramp[b.Mine.Ramp.Count - 1], here = b.Path[b.Path.Count - 1];
            for (int attempt = 0; attempt < 30; attempt++)
            {
                Vector3 way = Ways[_random.Next(4)];
                int length = _random.Next(4, 10);
                Vector3 there = here + way * length - foot;
                if (Vector3.Dot(way, b.Heading) < -0.5f || Vector3.Dot(there, b.Mine.Heading) < -0.5f || Flat(there) > 22f) continue;
                b.Heading = way;
                b.Straight = length;
                return;
            }
            b.Heading = -b.Heading;   // boxed in: go back over its own way
            b.Straight = 5;
        }

        // ---- is everyone where they should be? -----------------------------------------------------------------

        void Check(Bot b, float now, float dt)
        {
            Vector3 feet = b.Body.Feet;
            bool inside = _scene.World.SolidAt(feet + Vector3.up * 0.35f) || _scene.World.SolidAt(feet + Vector3.up * 1f);
            b.InGround = inside ? b.InGround + dt : 0f;

            if (b.InGround > 0.5f || feet.y < _scene.World.GroundMetresAt(feet.x, feet.z) - 40f)
            {
                _fell++;
                if (_fell <= 15)
                    Say("  FELL: {0} {1} at ({2:0.00}, {3:0.00}, {4:0.00}), surface {5:0.00}, on {6}, at {7:0.0} s", b.Role, b.Id, feet.x, feet.y, feet.z,
                        _scene.World.GroundMetresAt(feet.x, feet.z), Underfoot(feet).name, now - _started);
                b.InGround = 0f;
                b.Body.Teleport(b.Role == Role.Miner ? b.Path[b.At] + Vector3.up * 0.3f : Stand(feet) + Vector3.up * 0.3f);
            }

            // A few each update: is there really ground under someone who is standing?
            if ((b.Id + _check) % 20 == 0)
            {
                if (b.Body.Grounded)
                {
                    _floatChecks++;
                    bool held = _bots.Exists(o => o != b && Flat(o.Body.Feet - feet) < 0.7f);
                    for (int i = 0; i < 9 && !held; i++)
                    {
                        Vector3 rim = i == 8 ? feet : feet + new Vector3(Mathf.Cos(i * 0.785f), 0f, Mathf.Sin(i * 0.785f)) * 0.3f;
                        for (float down = -0.4f; down <= 0.4f && !held; down += 0.1f) held = _scene.World.SolidAt(rim + Vector3.down * down);
                    }
                    if (!held && ++_floating <= 10)
                        Say("  FLOATING: {0} {1} at ({2:0.00}, {3:0.00}, {4:0.00}), surface {5:0.00}", b.Role, b.Id, feet.x, feet.y, feet.z, _scene.World.GroundMetresAt(feet.x, feet.z));
                }
            }
            if (b.Id == _bots.Count - 1) _check++;
        }

        // ---- reporting ---------------------------------------------------------------------------------------------

        void Report(float now)
        {
            Say("[min {0}] whole update avg {1:0.00} p99 {2:0.0} max {3:0.0} ms | mined {4} m, {5} round trips | {6} shovels | fell {7} stuck {8} | bricks {9} | {10:0} MB",
                Mathf.RoundToInt((now - _started) / 60f), _minuteWhole.Average, _minuteWhole.Percentile(0.99f), _minuteWhole.Max, _metres, _trips, _shovels, _fell, _stuck,
                _scene.DugGround.BrickCount, ServerLoad.WorkingSetMb());
            _minuteWhole.Clear();
        }

        void End()
        {
            Say("WHOLE '{0}': avg {1:0.00} p99 {2:0.0} p99.9 {3:0.0} max {4:0.0} ms over {5} updates, {6} over 16 ms, {7} over 33 ms | first {8:0} s kept out, worst there {9:0.0} | time between updates p99 {10:0.0} max {11:0.0} ms",
                _name, _whole.Average, _whole.Percentile(0.99f), _whole.Percentile(0.999f), _whole.Max, _whole.Count, _whole.Over(16), _whole.Over(33), WarmUp, _warmWorst, _gap.Percentile(0.99f), _gap.Max);
            Say("PARTS '{0}': dig rules avg {1:0.00} p99 {2:0.0} | collision avg {3:0.00} p99 {4:0.0} max {5:0.0} | bodies avg {6:0.00} p99 {7:0.0} max {8:0.0} | everything else avg {9:0.00} p99 {10:0.0} max {11:0.0}",
                _name, _dig.Average, _dig.Percentile(0.99f), _collision.Average, _collision.Percentile(0.99f), _collision.Max,
                _move.Average, _move.Percentile(0.99f), _move.Max, _rest.Average, _rest.Percentile(0.99f), _rest.Max);
            Say("DONE '{0}': mined {1} m in {2} swings ({3} missed, {4} metres given up), {5} times out of the mine and {6} back to the face | {7} shovels | refused {8}, denied {9} | walked {10:0.0} km, {11} jumps",
                _name, _metres, _swings, _swingsMissed, _spoiled, _touches, _trips, _shovels, _refused, _denied, _walked / 1000.0, _jumps);
            Say("BODIES '{0}': fell through {1}, stuck {2} ({3} of them against another body), floating {4} of {5} looks | {6} bricks, {7:0} MB", _name, _fell, _stuck, _jammed, _floating, _floatChecks,
                _scene.DugGround.BrickCount, ServerLoad.WorkingSetMb());
            enabled = false;
            Application.Quit(0);
        }

        static void Say(string format, params object[] args) { Debug.Log("[PLAY] " + string.Format(format, args)); }
    }
}
