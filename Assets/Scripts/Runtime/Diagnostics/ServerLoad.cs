using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using UnityEngine;
using Terraform.Core;
using Terraform.Simulation;
using Terraform.View;
using Debug = UnityEngine.Debug;

namespace Terraform.Play
{
    /// <summary>
    /// The server under the load we expect: simulated players spread over the world (or crowded together),
    /// each reshaping the ground every couple of seconds and driving a tunnel about once a minute, so live
    /// mines accumulate the way they would on a running server.
    ///
    ///   TerraformServer.exe -world gaia4k -heightWrite server -terraformLoad NAME [-loadPlayers 10]
    ///       [-loadMinutes 10] [-loadLayout spread|cluster] [-loadSeed 1] [-loadTick 30] -logFile load.log
    ///
    ///       [-loadPace 2.5]
    ///
    /// Each player works a site: about every -loadPace seconds one shovel action near where they stand (dig,
    /// drop, or level a five-plot square), and every minute a tunnel -- a two-metre pit, then four metres
    /// driven sideways from its floor at head height, walking in as it goes. Everything goes through
    /// DigServer, the path a real request takes, so nothing here needs a camera or a click.
    ///
    /// The server ticks at a fixed rate (30 a second unless told otherwise), as a real one would; spinning
    /// uncapped makes millions of frames a minute and measures the loop, not the game.
    ///
    /// Reported every minute: tick time and how often a tick overran, the work done inside each tick, what
    /// each surface edit and each tunnel bite cost, how much dug ground is live, memory and garbage
    /// collections. Timings go into fixed-size histograms, so measuring costs nothing that grows.
    ///
    /// At the end, every fully dug tunnel is checked for what a player standing in it would stand on:
    /// a brick floor, intact terrain (collision missing), or nothing at all.
    /// </summary>
    [DefaultExecutionOrder(10000)]
    public sealed class ServerLoad : MonoBehaviour
    {
        const string Flag = "-terraformLoad";

        string _name = "load";
        int _players = 10;
        float _minutes = 10f;
        bool _cluster;
        int _seed = 1;
        float _apart = 300f;
        int _tick = 30;
        float _pace = 2.5f;

        /// <summary>Millisecond timings in 0.1 ms buckets up to 250 ms: percentiles without keeping every sample.</summary>
        internal sealed class Histogram
        {
            const float BucketMs = 0.1f;
            readonly int[] _buckets = new int[2500];
            public int Count;
            public double Sum;
            public double Max;

            public void Add(double ms)
            {
                _buckets[System.Math.Min(_buckets.Length - 1, (int)(ms / BucketMs))]++;
                Count++;
                Sum += ms;
                if (ms > Max) Max = ms;
            }

            public double Average { get { return Count == 0 ? 0 : Sum / Count; } }

            public double Percentile(float p)
            {
                if (Count == 0) return 0;
                int target = (int)(Count * p), seen = 0;
                for (int i = 0; i < _buckets.Length; i++)
                {
                    seen += _buckets[i];
                    if (seen > target) return (i + 1) * BucketMs;
                }
                return Max;
            }

            public int Over(double ms)
            {
                int n = 0;
                for (int i = System.Math.Min(_buckets.Length - 1, (int)(ms / BucketMs) + 1); i < _buckets.Length; i++) n += _buckets[i];
                return n;
            }

            public void Clear()
            {
                System.Array.Clear(_buckets, 0, _buckets.Length);
                Count = 0;
                Sum = 0;
                Max = 0;
            }
        }

        sealed class Tunnel
        {
            public int Dug;
            public Vector3 Origin;
            public Vector3 Direction;
            public int Step;
            public float NextStep;
            public float Floor = float.NaN;
            public int Failed;
        }

        sealed class SimPlayer
        {
            public Vector3 Site;
            public Vector3 Position;
            public Vector3 WanderTo;
            public float NextSurface;
            public float NextTunnel;
            public Tunnel Active;
            public uint Number;
            public ushort SiteLevel;
        }

        NativeHybridBootstrap _scene;
        DigServer _server;
        ServerGround _ground;
        double _worstAction;
        string _worstWhat;
        readonly int[] _outcomes = new int[8];
        double _sumRules, _sumTerrain, _sumBuild, _sumCook, _sumBricks, _sumHoles;
        long _brickBuilds;
        readonly Dictionary<string, int> _reasons = new Dictionary<string, int>();

        /// <summary>Script time in one update, first script to last. Physics and the engine's own work are on top.</summary>
        internal static readonly Stopwatch Scripts = new Stopwatch();
        readonly Histogram _allScriptMs = new Histogram();
        readonly List<SimPlayer> _sim = new List<SimPlayer>();
        readonly List<Tunnel> _finished = new List<Tunnel>();
        System.Random _random;
        float _started = -1f;
        float _nextReport;
        int _minute;

        // This minute's measurements.
        readonly Histogram _frameMs = new Histogram();
        readonly Histogram _workMs = new Histogram();
        readonly Histogram _surfaceMs = new Histogram();
        readonly Histogram _biteMs = new Histogram();
        int _refused, _missed;
        int _gcAtMinuteStart;

        // Whole-run totals.
        readonly Histogram _allFrameMs = new Histogram();
        readonly Histogram _allWorkMs = new Histogram();
        readonly Histogram _allSurfaceMs = new Histogram();
        readonly Histogram _allBiteMs = new Histogram();
        int _totalRefused, _totalMissed;
        int _gcAtStart;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Install()
        {
            string[] args = System.Environment.GetCommandLineArgs();
            int at = System.Array.IndexOf(args, Flag);
            if (at < 0) return;

            var go = new GameObject("ServerLoad");
            DontDestroyOnLoad(go);
            ServerLoad load = go.AddComponent<ServerLoad>();

            if (at + 1 < args.Length && !args[at + 1].StartsWith("-")) load._name = args[at + 1];
            load._players = IntArg(args, "-loadPlayers", load._players);
            load._minutes = FloatArg(args, "-loadMinutes", load._minutes);
            load._seed = IntArg(args, "-loadSeed", load._seed);
            load._cluster = Arg(args, "-loadLayout") == "cluster";
            load._tick = IntArg(args, "-loadTick", load._tick);
            load._pace = Mathf.Max(0.2f, FloatArg(args, "-loadPace", load._pace));
            go.AddComponent<ServerLoadClock>();
        }

        // ---- the run -------------------------------------------------------------------------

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

            float frame = Time.unscaledDeltaTime * 1000f;
            _frameMs.Add(frame);
            _allFrameMs.Add(frame);

            int gcBefore = System.GC.CollectionCount(0);
            _worstAction = 0;
            var work = Stopwatch.StartNew();
            for (int i = 0; i < _sim.Count; i++)
            {
                SimPlayer p = _sim[i];
                if (p.Active == null) Wander(p, Time.unscaledDeltaTime);
                _server.Place(i, p.Position);
                _scene.DugGround.Viewers[i] = p.Position;

                if (now >= p.NextSurface)
                {
                    if (p.Active == null) WorkSurface(i, p, now);
                    p.NextSurface = now + Range(_pace * 0.8f, _pace * 1.2f);
                }

                if (p.Active == null && now >= p.NextTunnel)
                {
                    p.Active = StartTunnel(p, now);
                    p.NextTunnel = now + 60f;
                }

                if (p.Active != null && now >= p.Active.NextStep) TunnelStep(i, p, now);
            }
            double rulesMs = work.Elapsed.TotalMilliseconds;
            _ground.CatchUp();
            double workMs = work.Elapsed.TotalMilliseconds;
            _allScriptMs.Add(Scripts.Elapsed.TotalMilliseconds);

            _sumRules += rulesMs; _sumTerrain += _ground.TerrainMs; _sumBricks += _ground.BricksMs; _sumHoles += _ground.HolesMs;
            if (_ground.BricksMs > 0) { _sumBuild += _ground.BuildMs; _sumCook += _ground.CookMs; _brickBuilds += _ground.Bricks; }

            if (workMs > 8.0)
                Say("SLOW update at {0:0.0} s: {1:0.0} ms | rules {2:0.0} (worst action {3:0.0}, {4}) | terrain {5:0.0} | bricks {6:0.0} ({9}: build {10:0.0}, cook {11:0.0}) | holes {7:0.0} | collections {8}",
                    now - _started, workMs, rulesMs, _worstAction, _worstWhat, _ground.TerrainMs, _ground.BricksMs, _ground.HolesMs, System.GC.CollectionCount(0) - gcBefore,
                    _ground.Bricks, _ground.BuildMs, _ground.CookMs);
            _workMs.Add(workMs);
            _allWorkMs.Add(workMs);

            if (now >= _nextReport)
            {
                Report();
                _nextReport += 60f;
            }

            if (now - _started >= _minutes * 60f) End();
        }

        void Begin(float now)
        {
            _started = now;
            _nextReport = now + 60f;
            _random = new System.Random(_seed);
            _scene.HoldPlayer = true;
            _gcAtMinuteStart = _gcAtStart = System.GC.CollectionCount(0);

            _server = new DigServer(_scene.World);
            _ground = new ServerGround(_server, _scene.TerrainView, _scene.DugGround);
            _scene.Grid.TrackChanges();

            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = _tick;

            HeightGrid grid = _scene.Grid;
            float sea = _scene.Water != null ? _scene.Water.SeaLevel : float.MinValue;
            float worldMetres = grid.CellsX * grid.CellSize;

            // As far apart as this many fit on the land there is.
            _apart = _players > 40 ? 120f : 300f;
            Vector3 first = FindSite(grid, sea, worldMetres, null, 0f);
            for (int i = 0; i < _players; i++)
            {
                Vector3 site = _cluster
                    ? (i == 0 ? first : Near(grid, first, 20f))
                    : (i == 0 ? first : FindSite(grid, sea, worldMetres, _sim, _apart));

                var p = new SimPlayer { Site = site, Position = site, WanderTo = site };
                p.NextSurface = now + Range(0f, 3f);
                p.NextTunnel = now + Range(0f, 60f);   // staggered, so the tunnels do not all start together
                int sx, sz;
                if (grid.WorldToNearestVertex(site, out sx, out sz)) p.SiteLevel = grid.GetRaw(sx, sz);
                _server.Join(i, site, now);
                _sim.Add(p);
                _scene.DugGround.Viewers.Add(site);
            }

            var sites = new StringBuilder();
            foreach (SimPlayer p in _sim) sites.AppendFormat("({0:0}, {1:0}) ", p.Site.x, p.Site.z);

            Say("server load '{0}': {1} players, {2}, {3} minutes, seed {4}, {5} ticks a second; graphics {6}, height writes {7}, world {8:0} m, ready {9:0.0} s after launch, {10:0} MB",
                _name, _players, _cluster ? "clustered within 20 m" : "spread at least " + _apart + " m apart", _minutes, _seed, _tick,
                SystemInfo.graphicsDeviceType, _scene.TerrainView.Mode, worldMetres, now, WorkingSetMb());
            Say("sites: {0}", sites);
        }

        // ---- sites and wandering --------------------------------------------------------------

        Vector3 FindSite(HeightGrid grid, float sea, float worldMetres, List<SimPlayer> others, float apart)
        {
            for (int attempt = 0; attempt < 5000; attempt++)
            {
                float x = grid.Origin.x + Range(150f, worldMetres - 150f);
                float z = grid.Origin.z + Range(150f, worldMetres - 150f);
                float h = _scene.World.GroundMetresAt(x, z);
                if (h < sea + 3f) continue;

                // Gentle enough to stand and work on.
                float steepest = 0f;
                foreach (var d in new[] { new Vector2(4f, 0f), new Vector2(-4f, 0f), new Vector2(0f, 4f), new Vector2(0f, -4f) })
                    steepest = Mathf.Max(steepest, Mathf.Abs(_scene.World.GroundMetresAt(x + d.x, z + d.y) - h));
                if (steepest > 2.5f) continue;

                bool crowded = false;
                if (others != null)
                    foreach (SimPlayer o in others)
                        if (new Vector2(o.Site.x - x, o.Site.z - z).magnitude < apart) { crowded = true; break; }
                if (crowded) continue;

                return new Vector3(x, h, z);
            }

            float cx = grid.Origin.x + worldMetres * 0.5f, cz = grid.Origin.z + worldMetres * 0.5f;
            return new Vector3(cx, _scene.World.GroundMetresAt(cx, cz), cz);
        }

        Vector3 Near(HeightGrid grid, Vector3 centre, float radius)
        {
            float x = centre.x + Range(-radius, radius), z = centre.z + Range(-radius, radius);
            return new Vector3(x, _scene.World.GroundMetresAt(x, z), z);
        }

        void Wander(SimPlayer p, float dt)
        {
            Vector3 to = p.WanderTo - p.Position;
            to.y = 0f;
            if (to.magnitude < 0.5f)
            {
                p.WanderTo = Near(_scene.Grid, p.Site, 10f);
                return;
            }
            p.Position += to.normalized * Mathf.Min(1.4f * dt, to.magnitude);
            p.Position.y = _scene.World.GroundMetresAt(p.Position.x, p.Position.z);
        }

        // ---- edits ------------------------------------------------------------------------------

        DigReply Ask(int player, SimPlayer p, DigRequest ask, float now, string what, Histogram minute, Histogram all)
        {
            ask.Number = ++p.Number;
            var watch = Stopwatch.StartNew();
            DigReply reply = _server.Handle(player, ask, now);
            double ms = watch.Elapsed.TotalMilliseconds;
            if (ms > _worstAction) { _worstAction = ms; _worstWhat = what; }

            // What the rules cost. Collision is counted by the update, because edits share it.
            minute.Add(ms);
            all.Add(ms);
            _outcomes[(int)reply.Outcome]++;
            if (!reply.Applied)
            {
                string why = what + ": " + (reply.Reason ?? "").Split('-')[0].Trim();
                int n;
                _reasons.TryGetValue(why, out n);
                _reasons[why] = n + 1;
                _refused++;
                _totalRefused++;
            }
            return reply;
        }

        /// <summary>One shovel a few metres from where the player stands: dug, dropped, or toward the site's level.</summary>
        void WorkSurface(int player, SimPlayer p, float now)
        {
            var ask = new DigRequest();
            if (!_scene.Grid.WorldToNearestVertex(p.Position + new Vector3(Range(-3.5f, 3.5f), 0f, Range(-3.5f, 3.5f)), out ask.Vx, out ask.Vz)) return;

            double kind = _random.NextDouble();
            ask.Action = kind < 0.35 ? DigAction.Dig : kind < 0.7 ? DigAction.Drop : DigAction.Level;
            ask.Site = new LevelSite { X0 = ask.Vx - 2, Z0 = ask.Vz - 2, Size = 5, TargetRaw = p.SiteLevel };
            Ask(player, p, ask, now, ask.Action.ToString(), _surfaceMs, _allSurfaceMs);
        }

        Tunnel StartTunnel(SimPlayer p, float now)
        {
            // A fresh spot near the site each time, so mines accumulate rather than deepen one hole.
            HeightGrid grid = _scene.Grid;
            Vector3 at = Near(grid, p.Site, 15f);
            at.x = grid.Origin.x + (Mathf.Floor((at.x - grid.Origin.x) / grid.CellSize) + 0.5f) * grid.CellSize;
            at.z = grid.Origin.z + (Mathf.Floor((at.z - grid.Origin.z) / grid.CellSize) + 0.5f) * grid.CellSize;
            at.y = Floor(at);
            return new Tunnel { Origin = at, Direction = new[] { Vector3.right, Vector3.left, Vector3.forward, Vector3.back }[_random.Next(4)], NextStep = now };
        }

        const int PitSwings = 3, DriftSwings = 8;

        /// <summary>Straight down, then two swings a metre sideways, high and low, half a second apart.</summary>
        void TunnelStep(int player, SimPlayer p, float now)
        {
            Tunnel t = p.Active;
            var ask = new DigRequest { Action = DigAction.Mine, Bite = 1f };

            if (t.Step < PitSwings)
            {
                p.Position = new Vector3(t.Origin.x, Floor(t.Origin), t.Origin.z);
                ask.Direction = Vector3.down;
            }
            else
            {
                if (float.IsNaN(t.Floor)) t.Floor = Floor(t.Origin);
                int metre = (t.Step - PitSwings) / 2;
                bool high = (t.Step - PitSwings) % 2 == 0;
                p.Position = t.Origin + t.Direction * metre;
                p.Position.y = t.Floor;

                Vector3 to = t.Origin + t.Direction * (metre + 0.6f);
                to.y = t.Floor + (high ? 1.5f : 0.5f);
                ask.Direction = (to - (p.Position + Vector3.up * _server.Rules.EyeHeight)).normalized;
            }

            _server.Place(player, p.Position);
            bool did = false;
            if (_server.FirstSolid(_server.EyeOf(player), ask.Direction, 5f, out ask.Aim))
                did = Ask(player, p, ask, now, "Mine", _biteMs, _allBiteMs).Applied;
            else { _missed++; _totalMissed++; }

            if (t.Step >= PitSwings)
            {
                if (did) t.Dug++; else t.Failed++;
            }

            t.Step++;
            t.NextStep = now + 0.5f;
            if (t.Step < PitSwings + DriftSwings) return;

            _finished.Add(t);
            p.Active = null;
            p.Position = p.Site;
            p.Position.y = _scene.World.GroundMetresAt(p.Site.x, p.Site.z);
        }

        // ---- reporting ---------------------------------------------------------------------------

        void Report()
        {
            _minute++;
            DugGroundRenderer dug = _scene.DugGround;
            int gc = System.GC.CollectionCount(0) - _gcAtMinuteStart;
            double overrun = 1500.0 / _tick;   // a tick taking half as long again as it should

            Say("[min {0,2}] ticks {1} | tick avg {2:0.0} p99 {3:0.0} max {4:0.0} ms, overran {5} | work per tick avg {6:0.00} p99 {7:0.00} max {8:0.0} ms | " +
                "surface {9} edits avg {10:0.00} p95 {11:0.0} max {12:0.0} ms | bites {13} avg {14:0.00} p95 {15:0.0} max {16:0.0} ms | refused {17} missed {18} | " +
                "tunnels {19} | bricks {20} holed {21} detailed tiles {22} columns {23} | {24:0} MB, heap {25:0} MB, gc {26}",
                _minute, _frameMs.Count, _frameMs.Average, _frameMs.Percentile(0.99f), _frameMs.Max, _frameMs.Over(overrun),
                _workMs.Average, _workMs.Percentile(0.99f), _workMs.Max,
                _surfaceMs.Count, _surfaceMs.Average, _surfaceMs.Percentile(0.95f), _surfaceMs.Max,
                _biteMs.Count, _biteMs.Average, _biteMs.Percentile(0.95f), _biteMs.Max, _refused, _missed,
                _finished.Count, dug.BrickCount, dug.HoledCells, dug.DetailedTiles, _scene.World.Hybrid.Spans.StoredColumns,
                WorkingSetMb(), System.GC.GetTotalMemory(false) / 1048576f, gc);

            _frameMs.Clear();
            _workMs.Clear();
            _surfaceMs.Clear();
            _biteMs.Clear();
            _refused = _missed = 0;
            _gcAtMinuteStart = System.GC.CollectionCount(0);
        }

        void End()
        {
            // Ask the dug ground itself whether each fully dug tunnel has collision, rather than inferring it
            // from a ray that can start exactly on a tunnel ceiling or outside a hillside. Then look for that
            // brick's floor under the drift, casting from high above so no start point sits inside anything.
            // Tunnels whose drift could not be dug all the way -- it ran out of the hillside, or the rules
            // refused -- are counted separately: they are not missing collision, they are missing a tunnel.
            _scene.DugGround.UpdateDetailRange();
            int complete = 0, floored = 0, builtNoFloor = 0, missing = 0;
            float worstMissingDistance = 0f;
            foreach (Tunnel t in _finished)
            {
                if (float.IsNaN(t.Floor) || t.Dug < 6) continue;
                complete++;

                Vector3 inside = t.Origin + t.Direction * 2f;
                Collider brick = _scene.DugGround.ColliderAt(inside);
                if (brick == null)
                {
                    missing++;
                    float nearest = float.MaxValue;
                    foreach (SimPlayer p in _sim) nearest = Mathf.Min(nearest, new Vector2(p.Position.x - inside.x, p.Position.z - inside.z).magnitude);
                    worstMissingDistance = Mathf.Max(worstMissingDistance, nearest);
                    continue;
                }

                // Straight down from chest height in the drift: what someone standing there would land on.
                var chest = new Vector3(inside.x, t.Floor + 1f, inside.z);
                RaycastHit hit;
                bool any = Physics.Raycast(chest, Vector3.down, out hit, 20f);
                // Against the rules, not the depth it was dug at: someone else may have dug deeper since.
                Vector3 rule;
                bool solid = _server.FirstSolid(chest, Vector3.down, 20f, out rule);
                bool floorFound = any && solid && Mathf.Abs(hit.point.y - rule.y) < 0.15f;
                if (!floorFound)
                {
                    Say("  floor at ({0:0.0}, {1:0.0}): pit floor {2:0.00}, ground above {3:0.00}, the rules say {4:0.00}, collision says {5}",
                        inside.x, inside.z, t.Floor, _scene.World.GroundMetresAt(inside.x, inside.z), solid ? rule.y : float.NaN,
                        any ? hit.point.y.ToString("0.00") + " on " + hit.collider.name : "nothing");
                }

                if (floorFound) floored++;
                else builtNoFloor++;
            }

            double overrun = 1500.0 / _tick;
            Say("TOTAL '{0}': {1} players, {2:0.0} min at {3} ticks/s | ticks {4} | tick avg {5:0.0} p99 {6:0.0} max {7:0.0} ms, overran {8} | " +
                "work per tick avg {9:0.00} p99 {10:0.00} max {11:0.0} ms | surface edits {12} avg {13:0.00} p95 {14:0.0} max {15:0.0} ms | " +
                "bites {16} avg {17:0.00} p95 {18:0.0} max {19:0.0} ms | refused {20} missed {21} | gc {22} | {23:0} MB",
                _name, _players, (Time.realtimeSinceStartup - _started) / 60f, _tick, _allFrameMs.Count,
                _allFrameMs.Average, _allFrameMs.Percentile(0.99f), _allFrameMs.Max, _allFrameMs.Over(overrun),
                _allWorkMs.Average, _allWorkMs.Percentile(0.99f), _allWorkMs.Max,
                _allSurfaceMs.Count, _allSurfaceMs.Average, _allSurfaceMs.Percentile(0.95f), _allSurfaceMs.Max,
                _allBiteMs.Count, _allBiteMs.Average, _allBiteMs.Percentile(0.95f), _allBiteMs.Max, _totalRefused, _totalMissed,
                System.GC.CollectionCount(0) - _gcAtStart, WorkingSetMb());
            Say("TUNNELS '{0}': {1} started, {2} dug all the way; of those, {3} have brick collision with its floor under the drift, " +
                "{4} have brick collision but no floor found where expected, {5} have NO brick collision (nearest player up to {6:0} m away)",
                _name, _finished.Count, complete, floored, builtNoFloor, missing, worstMissingDistance);

            Say("UPDATE '{0}': all scripts avg {1:0.00} p99 {2:0.0} max {3:0.0} ms | outcomes: applied {4}, refused {5}, out of reach {6}, not in sight {7}, too fast {8}, invalid {9} | changed plots {10}, changed blocks {11}",
                _name, _allScriptMs.Average, _allScriptMs.Percentile(0.99f), _allScriptMs.Max, _outcomes[0], _outcomes[1], _outcomes[2], _outcomes[3], _outcomes[4], _outcomes[5],
                _scene.Grid.ChangedVertices, _scene.World.Hybrid.Blocks.ChangedBlocks);
            Say("WHERE '{0}': whole run, ms: rules {1:0} | terrain {2:0} | bricks {3:0} (build {4:0}, cook {5:0}, {6} rebuilt) | holes {7:0}",
                _name, _sumRules, _sumTerrain, _sumBricks, _sumBuild, _sumCook, _brickBuilds, _sumHoles);
            foreach (KeyValuePair<string, int> why in _reasons) Say("  {0} x {1}", why.Value, why.Key);

            enabled = false;
            Application.Quit(0);
        }

        // ---- helpers -------------------------------------------------------------------------------

        /// <summary>The ground, or the bottom of the pit dug in it, straight down from above.</summary>
        float Floor(Vector3 at)
        {
            Vector3 hit;
            float top = _scene.World.GroundMetresAt(at.x, at.z);
            return _server.FirstSolid(new Vector3(at.x, top + 1f, at.z), Vector3.down, 12f, out hit) ? hit.y : top;
        }

        float Range(float min, float max) { return min + (float)_random.NextDouble() * (max - min); }

        internal static string Arg(string[] args, string name)
        {
            int i = System.Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }

        internal static int IntArg(string[] args, string name, int fallback) { int v; return int.TryParse(Arg(args, name), out v) ? v : fallback; }

        internal static float FloatArg(string[] args, string name, float fallback)
        {
            float v;
            return float.TryParse(Arg(args, name), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v) ? v : fallback;
        }

        static void Say(string format, params object[] args)
        {
            Debug.Log("[LOAD] " + string.Format(format, args));
        }

        [StructLayout(LayoutKind.Sequential)]
        struct ProcessMemoryCounters
        {
            public uint cb, PageFaultCount;
            public System.UIntPtr PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage,
                                  QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage;
        }

        [DllImport("psapi.dll")]
        static extern bool GetProcessMemoryInfo(System.IntPtr process, out ProcessMemoryCounters counters, uint size);

        [DllImport("kernel32.dll")]
        static extern System.IntPtr GetCurrentProcess();

        internal static float WorkingSetMb()
        {
            ProcessMemoryCounters counters;
            if (!GetProcessMemoryInfo(GetCurrentProcess(), out counters, (uint)Marshal.SizeOf(typeof(ProcessMemoryCounters)))) return 0f;
            return counters.WorkingSetSize.ToUInt64() / (1024f * 1024f);
        }
    }

    /// <summary>Marks where an update's scripts begin, for ServerLoad to measure from.</summary>
    [DefaultExecutionOrder(-10000)]
    public sealed class ServerLoadClock : MonoBehaviour
    {
        void Update() { ServerLoad.Scripts.Restart(); }
    }
}
