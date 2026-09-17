using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using UnityEngine;
using Terraform.Core;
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
    /// Each player works a site: every 2 to 3 seconds a surface edit near where they stand (sculpt up or
    /// down, or flatten a cell), and every minute a tunnel -- a three-bite pit, then eight bites driven
    /// sideways from its floor. Edits go through the same path a click does, aimed from an eye above the
    /// ground, so they cost what a real edit costs: the rules, the height writes, the terrain holes and the
    /// brick meshes and colliders.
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
        int _tick = 30;

        /// <summary>Millisecond timings in 0.1 ms buckets up to 250 ms: percentiles without keeping every sample.</summary>
        sealed class Histogram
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
        }

        sealed class SimPlayer
        {
            public Vector3 Site;
            public Vector3 Position;
            public Vector3 WanderTo;
            public float NextSurface;
            public float NextTunnel;
            public Tunnel Active;
        }

        NativeHybridBootstrap _scene;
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

            var work = Stopwatch.StartNew();
            for (int i = 0; i < _sim.Count; i++)
            {
                SimPlayer p = _sim[i];
                Wander(p, Time.unscaledDeltaTime);
                _scene.DugGround.Viewers[i] = p.Position;

                if (now >= p.NextSurface)
                {
                    SurfaceEdit(p);
                    p.NextSurface = now + Range(2f, 3f);
                }

                if (p.Active == null && now >= p.NextTunnel)
                {
                    p.Active = StartTunnel(p, now);
                    p.NextTunnel = now + 60f;
                }

                if (p.Active != null && now >= p.Active.NextStep) TunnelStep(p, now);
            }
            double workMs = work.Elapsed.TotalMilliseconds;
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

            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = _tick;

            HeightGrid grid = _scene.Grid;
            float sea = _scene.Water != null ? _scene.Water.SeaLevel : float.MinValue;
            float worldMetres = grid.CellsX * grid.CellSize;

            Vector3 first = FindSite(grid, sea, worldMetres, null, 0f);
            for (int i = 0; i < _players; i++)
            {
                Vector3 site = _cluster
                    ? (i == 0 ? first : Near(grid, first, 20f))
                    : (i == 0 ? first : FindSite(grid, sea, worldMetres, _sim, 300f));

                var p = new SimPlayer { Site = site, Position = site, WanderTo = site };
                p.NextSurface = now + Range(0f, 3f);
                p.NextTunnel = now + Range(0f, 60f);   // staggered, so the tunnels do not all start together
                _sim.Add(p);
                _scene.DugGround.Viewers.Add(site);
            }

            var sites = new StringBuilder();
            foreach (SimPlayer p in _sim) sites.AppendFormat("({0:0}, {1:0}) ", p.Site.x, p.Site.z);

            Say("server load '{0}': {1} players, {2}, {3} minutes, seed {4}, {5} ticks a second; graphics {6}, height writes {7}, world {8:0} m, ready {9:0.0} s after launch, {10:0} MB",
                _name, _players, _cluster ? "clustered within 20 m" : "spread at least 300 m apart", _minutes, _seed, _tick,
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
                float h = VertexSurface.MetresAtWorld(grid, x, z);
                if (h < sea + 3f) continue;

                // Gentle enough to stand and work on.
                float steepest = 0f;
                foreach (var d in new[] { new Vector2(4f, 0f), new Vector2(-4f, 0f), new Vector2(0f, 4f), new Vector2(0f, -4f) })
                    steepest = Mathf.Max(steepest, Mathf.Abs(VertexSurface.MetresAtWorld(grid, x + d.x, z + d.y) - h));
                if (steepest > 2.5f) continue;

                bool crowded = false;
                if (others != null)
                    foreach (SimPlayer o in others)
                        if (new Vector2(o.Site.x - x, o.Site.z - z).magnitude < apart) { crowded = true; break; }
                if (crowded) continue;

                return new Vector3(x, h, z);
            }

            float cx = grid.Origin.x + worldMetres * 0.5f, cz = grid.Origin.z + worldMetres * 0.5f;
            return new Vector3(cx, VertexSurface.MetresAtWorld(grid, cx, cz), cz);
        }

        Vector3 Near(HeightGrid grid, Vector3 centre, float radius)
        {
            float x = centre.x + Range(-radius, radius), z = centre.z + Range(-radius, radius);
            return new Vector3(x, VertexSurface.MetresAtWorld(grid, x, z), z);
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
            p.Position.y = VertexSurface.MetresAtWorld(_scene.Grid, p.Position.x, p.Position.z);
        }

        // ---- edits ------------------------------------------------------------------------------

        /// <summary>Sculpt a vertex up or down, or flatten a cell, a few metres from where the player stands.</summary>
        void SurfaceEdit(SimPlayer p)
        {
            HeightGrid grid = _scene.Grid;
            float x = p.Position.x + Range(-4f, 4f), z = p.Position.z + Range(-4f, 4f);

            int vx, vz;
            if (!grid.WorldToNearestVertex(new Vector3(x, 0f, z), out vx, out vz)) return;
            var target = new Vector3(grid.Origin.x + vx * grid.CellSize, grid.GetMetres(vx, vz), grid.Origin.z + vz * grid.CellSize);

            float angle = Range(0f, Mathf.PI * 2f);
            Vector3 eye = target + new Vector3(Mathf.Cos(angle) * 1.5f, 1.6f, Mathf.Sin(angle) * 1.5f);

            bool flatten = _random.NextDouble() < 0.3;
            _scene.Tool.SetSurfaceTool(flatten ? TerraformTool.SurfaceTool.Flatten : TerraformTool.SurfaceTool.Sculpt);

            var watch = Stopwatch.StartNew();
            string note = _scene.ScriptedTerraform(eye, (target - eye).normalized, _random.NextDouble() < 0.5 ? 1 : -1);
            double ms = watch.Elapsed.TotalMilliseconds;

            Count(note, ms, _surfaceMs, _allSurfaceMs);
        }

        Tunnel StartTunnel(SimPlayer p, float now)
        {
            // A fresh spot near the site each time, so mines accumulate rather than deepen one hole.
            Vector3 at = Near(_scene.Grid, p.Site, 15f);
            float angle = Range(0f, Mathf.PI * 2f);
            return new Tunnel
            {
                Origin = at,
                Direction = new Vector3(Mathf.Cos(angle), 0f, Mathf.Sin(angle)),
                NextStep = now,
            };
        }

        /// <summary>Three bites straight down, then eight driven sideways from the pit floor, half a second apart.</summary>
        void TunnelStep(SimPlayer p, float now)
        {
            Tunnel t = p.Active;
            Vector3 eye, forward;

            if (t.Step < 3)
            {
                float bottom = TopHeight(t.Origin);
                eye = new Vector3(t.Origin.x + 0.01f, bottom + 1.6f, t.Origin.z);
                forward = Vector3.down;
            }
            else
            {
                if (float.IsNaN(t.Floor)) t.Floor = TopHeight(t.Origin);
                eye = new Vector3(t.Origin.x, t.Floor + 1f, t.Origin.z);
                forward = t.Direction;
            }

            var watch = Stopwatch.StartNew();
            string note = _scene.ScriptedMine(eye, forward);
            double ms = watch.Elapsed.TotalMilliseconds;

            if (Count(note, ms, _biteMs, _allBiteMs) && t.Step >= 3) t.Dug++;

            t.Step++;
            t.NextStep = now + 0.5f;
            if (t.Step >= 11)
            {
                _finished.Add(t);
                p.Active = null;
            }
        }

        /// <summary>Record an edit's cost and outcome. True when it changed the ground.</summary>
        bool Count(string note, double ms, Histogram minute, Histogram all)
        {
            minute.Add(ms);
            all.Add(ms);
            if (string.IsNullOrEmpty(note)) return true;

            if (note.Contains("within reach")) { _missed++; _totalMissed++; return false; }
            if (!note.Contains("m^3")) { _refused++; _totalRefused++; return false; }
            return !note.StartsWith("nothing");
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
            int complete = 0, floored = 0, builtNoFloor = 0, missing = 0;
            float worstMissingDistance = 0f;
            foreach (Tunnel t in _finished)
            {
                if (float.IsNaN(t.Floor) || t.Dug < 8) continue;
                complete++;

                Vector3 inside = t.Origin + t.Direction * 3f;
                Collider brick = _scene.DugGround.ColliderAt(inside);
                if (brick == null)
                {
                    missing++;
                    float nearest = float.MaxValue;
                    foreach (SimPlayer p in _sim) nearest = Mathf.Min(nearest, new Vector2(p.Position.x - inside.x, p.Position.z - inside.z).magnitude);
                    worstMissingDistance = Mathf.Max(worstMissingDistance, nearest);
                    continue;
                }

                bool floorFound = false;
                foreach (RaycastHit hit in Physics.RaycastAll(new Vector3(inside.x, t.Floor + 60f, inside.z), Vector3.down, 200f, ~0, QueryTriggerInteraction.Ignore))
                    if (hit.collider == brick && hit.point.y > t.Floor - 1.5f && hit.point.y < t.Floor + 2f) { floorFound = true; break; }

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

            enabled = false;
            Application.Quit(0);
        }

        // ---- helpers -------------------------------------------------------------------------------

        static float TopHeight(Vector3 at)
        {
            float best = float.MinValue;
            foreach (RaycastHit h in Physics.RaycastAll(new Vector3(at.x, at.y + 60f, at.z), Vector3.down, 200f, ~0, QueryTriggerInteraction.Ignore))
            {
                if (h.collider is CharacterController) continue;
                if (h.point.y > best) best = h.point.y;
            }
            return best == float.MinValue ? at.y : best;
        }

        float Range(float min, float max) { return min + (float)_random.NextDouble() * (max - min); }

        static string Arg(string[] args, string name)
        {
            int i = System.Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }

        static int IntArg(string[] args, string name, int fallback) { int v; return int.TryParse(Arg(args, name), out v) ? v : fallback; }

        static float FloatArg(string[] args, string name, float fallback)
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

        static float WorkingSetMb()
        {
            ProcessMemoryCounters counters;
            if (!GetProcessMemoryInfo(GetCurrentProcess(), out counters, (uint)Marshal.SizeOf(typeof(ProcessMemoryCounters)))) return 0f;
            return counters.WorkingSetSize.ToUInt64() / (1024f * 1024f);
        }
    }
}
