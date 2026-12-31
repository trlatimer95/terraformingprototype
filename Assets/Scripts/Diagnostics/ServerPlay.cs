using System.Collections.Generic;
using System.Diagnostics;
using UnityEngine;
using Terraform.Net;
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
    public sealed class ServerPlay : BotCrew
    {
        const float WarmUp = 5f;

        string _name = "play";
        ServerGround _ground;
        float _nextReport;

        // One update, end to end: everything Unity does between waiting for the next tick and finishing this one.
        static ServerPlay _live;
        double _digMs, _groundMs, _moveMs, _checkMs;
        bool _measured;

        readonly Histogram _whole = new Histogram(), _dig = new Histogram(), _collision = new Histogram(),
                                      _move = new Histogram(), _rest = new Histogram(), _minuteWhole = new Histogram(),
                                      _gap = new Histogram();
        double _warmWorst;
        int _jumps, _fell, _floating, _floatChecks;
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
            LoopClock.Wrap(() => _live.Finish());
        }

        // ---- the run ------------------------------------------------------------------------------

        void Update()
        {
            if (_scene == null)
            {
                _scene = FindFirstObjectByType<DiggableTerrain>();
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

            double whole = LoopClock.Watch.Elapsed.TotalMilliseconds - _checkMs;   // the checking is the test's, not the server's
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

            Lay(now);

            Say("server play '{0}': {1} players | {2} mines, {3} mining in each | {4} shovelling within {5:0} m | {6} walking | {7} minutes, seed {8}, {9} updates a second, ready {10:0.0} s after launch, {11:0} MB",
                _name, _players, _mineList.Count, _miners, _group, _radius, Mathf.Max(0, _players - _mines * _miners - _group), _minutes, _seed, _tick, now, ThisProgram.MemoryMb());
            foreach (Mine m in _mineList) Say("  mine at ({0:0.0}, {1:0.0}, {2:0.0}), {3:0} m from the group", m.Mouth.x, m.Mouth.y, m.Mouth.z, Flat(m.Mouth - _groupAt));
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
            _scene.DugGround.Viewers.Add(at);
            return b;
        }

        protected override DigReply Ask(Bot b, DigRequest ask, float now)
        {
            ask.Number = ++b.Number;
            DigReply reply = _server.Handle(b.Id, ask, now);
            if (reply.Outcome == DigOutcome.Refused) _refused++;
            else if (!reply.Applied) _denied++;
            return reply;
        }

        protected override void Move(Bot b, Vector3 to) { b.Body.Teleport(to); }

        // ---- is everyone where they should be? -----------------------------------------------------------------

        void Check(Bot b, float now, float dt)
        {
            Vector3 feet = b.Body.Feet;
            bool inside = _scene.World.SolidAt(feet + Vector3.up * 0.35f) || _scene.World.SolidAt(feet + Vector3.up * 1f);
            // Stored ground is level blocks, which stand proud of a steep drawn slope; above the drawn ground is outside.
            inside &= feet.y + 0.35f < _scene.World.GroundMetresAt(feet.x, feet.z);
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
                _scene.DugGround.BrickCount, ThisProgram.MemoryMb());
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
                _scene.DugGround.BrickCount, ThisProgram.MemoryMb());
            enabled = false;
            Application.Quit(0);
        }

    }
}
