using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using UnityEngine;
using Terraform.Core;
using Terraform.View;
using Debug = UnityEngine.Debug;

namespace Terraform.Play
{
    /// <summary>
    /// How the terrain holds up as more of the world is edited -- the same measurement as the
    /// Unreal prototype's Terraform.Scale, so the two can be read side by side.
    ///
    /// Edits 32 m tile after tile across the map, scattered, one per frame: in each a vertex
    /// raised, a bite dug from the surface, or both. At each stage (50, 200, 800 tiles) it records
    /// edit cost and the frames around it, how long collision takes to agree with a raise, and --
    /// once settled -- frame, main thread, render thread and GPU time and memory from above the
    /// whole map, from the ground in the middle of it, and on a 30 s walk across it.
    ///
    ///   Terraform.exe -worldMetres 1024 -terraformScale name [50/200/800] [both|raise|dig]
    ///
    /// Results are logged with a [SCALE] prefix and written to Scale/name.csv beside the build.
    /// </summary>
    [DefaultExecutionOrder(10000)]   // last, so its camera placement is what renders
    public sealed class ScaleRun : MonoBehaviour
    {
        [StructLayout(LayoutKind.Sequential)]
        struct ProcessMemoryCounters
        {
            public uint cb;
            public uint PageFaultCount;
            public System.UIntPtr PeakWorkingSetSize;
            public System.UIntPtr WorkingSetSize;
            public System.UIntPtr QuotaPeakPagedPoolUsage;
            public System.UIntPtr QuotaPagedPoolUsage;
            public System.UIntPtr QuotaPeakNonPagedPoolUsage;
            public System.UIntPtr QuotaNonPagedPoolUsage;
            public System.UIntPtr PagefileUsage;
            public System.UIntPtr PeakPagefileUsage;
        }

        [DllImport("psapi.dll")]
        static extern bool GetProcessMemoryInfo(System.IntPtr process, out ProcessMemoryCounters counters, uint size);

        [DllImport("kernel32.dll")]
        static extern System.IntPtr GetCurrentProcess();

        /// <summary>Working set, from Windows itself: Mono's process APIs read zero in a player.</summary>
        static float WorkingSetMb()
        {
            ProcessMemoryCounters counters;
            if (!GetProcessMemoryInfo(GetCurrentProcess(), out counters, (uint)Marshal.SizeOf(typeof(ProcessMemoryCounters)))) return 0f;
            return counters.WorkingSetSize.ToUInt64() / (1024f * 1024f);
        }

        const string Flag = "-terraformScale";

        const int TileMetres = 32;
        const float WarmSeconds = 1f;
        const float MeasureSeconds = 8f;
        const float WalkMetresPerSecond = 25f;
        const float WalkSeconds = 30f;
        const float LatencyTimeout = 10f;

        enum Work { Both, Raise, Dig }
        enum Phase { Loading, WarmUp, Editing, Settle, Overview, Ground, Walk }

        sealed class Frames
        {
            public readonly List<float> Frame = new List<float>();
            public readonly List<float> Main = new List<float>();
            public readonly List<float> Render = new List<float>();
            public readonly List<float> Gpu = new List<float>();
        }

        sealed class Edits
        {
            public readonly List<float> RaiseMs = new List<float>();
            public readonly List<float> DigMs = new List<float>();
            public readonly List<float> LatencyMs = new List<float>();
            public readonly List<float> LatencyFrames = new List<float>();
            public int Refused;
            public int TimedOut;
        }

        struct Probe
        {
            public int Vx, Vz;
            public Vector3 At;
            public float Expected;
            public float Start;
            public int StartFrame;
        }

        string _name = "unity";
        readonly List<int> _stages = new List<int>();
        Work _work = Work.Both;

        NativeHybridBootstrap _scene;
        Phase _phase = Phase.Loading;
        float _phaseStart;
        int _loadedFrames;
        int _stageIndex = -1;

        readonly List<Vector2Int> _order = new List<Vector2Int>();
        int _edited;

        Frames _frames = new Frames();
        Edits _edits = new Edits();
        readonly List<Probe> _probes = new List<Probe>();
        readonly StringBuilder _csv = new StringBuilder();

        bool _walkShot;
        bool _viewShot;

        int _skipRecord;

        /// <summary>
        /// One picture per view per stage, so a fast frame can be told from an empty one. Written as
        /// a raw PPM: the screen capture and PNG modules are not part of this project, and adding
        /// packages to measure it would change what is being measured.
        /// </summary>
        void Shot(string view)
        {
            string dir = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "Scale"));
            Directory.CreateDirectory(dir);
            StartCoroutine(Capture(Path.Combine(dir, string.Format("{0}_{1}_{2}.ppm", _name, CurrentStage(), view))));
            _skipRecord = 2;   // the capture frame and the one after it are not the terrain's cost
        }

        System.Collections.IEnumerator Capture(string path)
        {
            yield return new WaitForEndOfFrame();

            int w = Screen.width, h = Screen.height;
            var tex = new Texture2D(w, h, TextureFormat.RGB24, false);
            tex.ReadPixels(new Rect(0, 0, w, h), 0, 0);
            tex.Apply(false);
            Color32[] pixels = tex.GetPixels32();
            Destroy(tex);

            using (var stream = new FileStream(path, FileMode.Create))
            {
                byte[] header = Encoding.ASCII.GetBytes("P6\n" + w + " " + h + "\n255\n");
                stream.Write(header, 0, header.Length);
                var row = new byte[w * 3];
                for (int y = h - 1; y >= 0; y--)
                {
                    for (int x = 0; x < w; x++)
                    {
                        Color32 c = pixels[y * w + x];
                        row[x * 3] = c.r; row[x * 3 + 1] = c.g; row[x * 3 + 2] = c.b;
                    }
                    stream.Write(row, 0, row.Length);
                }
            }
        }

        Vector3 _eye;
        Vector3 _look;
        readonly FrameTiming[] _timing = new FrameTiming[1];

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Install()
        {
            string[] args = System.Environment.GetCommandLineArgs();
            int at = System.Array.IndexOf(args, Flag);
            if (at < 0) return;

            var go = new GameObject("ScaleRun");
            DontDestroyOnLoad(go);
            ScaleRun run = go.AddComponent<ScaleRun>();

            if (at + 1 < args.Length && !args[at + 1].StartsWith("-")) run._name = args[at + 1];

            string stages = at + 2 < args.Length && !args[at + 2].StartsWith("-") ? args[at + 2] : "50/200/800";
            foreach (string part in stages.Split('/'))
            {
                int n;
                if (int.TryParse(part, out n) && n > 0) run._stages.Add(n);
            }
            run._stages.Sort();

            string work = at + 3 < args.Length ? args[at + 3] : "both";
            run._work = work == "raise" ? Work.Raise : work == "dig" ? Work.Dig : Work.Both;
        }

        // ---- the run ---------------------------------------------------------------

        void Update()
        {
            float now = Time.realtimeSinceStartup;

            if (_scene == null)
            {
                _scene = FindFirstObjectByType<NativeHybridBootstrap>();
                return;
            }

            switch (_phase)
            {
                case Phase.Loading:
                    if (++_loadedFrames < 60) return;
                    Prepare();
                    BuildOrder();
                    ViewOverview();
                    EditTile(_order[_edited], now);   // pipelines and first-use costs, outside the numbers
                    Enter(Phase.WarmUp, now);
                    return;

                case Phase.WarmUp:
                    UpdateProbes(now);
                    if (now - _phaseStart < 5f) return;
                    _edits = new Edits();
                    _stageIndex = -1;
                    ViewOverview();
                    _frames = new Frames();
                    Enter(Phase.Overview, now);
                    return;

                case Phase.Editing:
                    UpdateProbes(now);
                    Record();
                    if (_edited < CurrentStage()) EditTile(_order[_edited], now);
                    if (_edited >= CurrentStage() && _probes.Count == 0) Enter(Phase.Settle, now);
                    return;

                case Phase.Settle:
                    if (now - _phaseStart < 3f) return;
                    Report("edits", _frames, _edits);
                    ViewOverview();
                    _frames = new Frames();
                    Enter(Phase.Overview, now);
                    return;

                case Phase.Overview:
                case Phase.Ground:
                    if (now - _phaseStart > WarmSeconds && !_viewShot) { _viewShot = true; Shot(_phase == Phase.Overview ? "overview" : "ground"); }
                    if (now - _phaseStart > WarmSeconds) Record();
                    if (now - _phaseStart < WarmSeconds + MeasureSeconds) return;

                    Report(_phase == Phase.Overview ? "overview" : "ground", _frames, null);
                    _frames = new Frames();

                    if (_phase == Phase.Overview)
                    {
                        ViewGround();
                        Enter(Phase.Ground, now);
                    }
                    else
                    {
                        ViewWalk(0f);
                        Enter(Phase.Walk, now);
                    }
                    return;

                case Phase.Walk:
                {
                    float elapsed = now - _phaseStart;
                    ViewWalk(Mathf.Max(0f, elapsed - WarmSeconds));
                    if (elapsed > WarmSeconds + WalkSeconds * 0.5f && !_walkShot) { _walkShot = true; Shot("walk"); }
                    if (elapsed > WarmSeconds) Record();
                    if (elapsed < WarmSeconds + WalkSeconds) return;
                    _walkShot = false;

                    Report("walk", _frames, null);
                    _frames = new Frames();

                    if (++_stageIndex >= _stages.Count)
                    {
                        Finish();
                        return;
                    }

                    ViewOverview();
                    _edits = new Edits();
                    if (_scene.TerrainView != null) _scene.TerrainView.ResetLodStats();
                    Enter(Phase.Editing, now);
                    return;
                }
            }
        }

        /// <summary>Put the camera back where the view wants it after anything that aimed it.</summary>
        void LateUpdate()
        {
            if (_scene == null || _scene.Cam == null || _phase == Phase.Loading) return;
            _scene.Cam.transform.SetPositionAndRotation(_eye, Quaternion.LookRotation(_look - _eye));
        }

        void Enter(Phase next, float now)
        {
            _viewShot = false;
            _phase = next;
            _phaseStart = now;
        }

        int CurrentStage()
        {
            return _stageIndex >= 0 && _stageIndex < _stages.Count ? _stages[_stageIndex] : 0;
        }

        void Prepare()
        {
            // Measuring work, not the display or the overlays.
            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = -1;

            _scene.HoldPlayer = true;
            _scene.ShowPanel = false;
            _scene.ShowMarkers = false;
            _scene.ShowHeights = false;
            _scene.Tool.StepIndex = 2;        // 0.25 m, near the 0.3 m the Unreal run raises
            _scene.Tool.BiteSizeIndex = 0;    // 1 m bites, as the Unreal run digs
            _scene.Tool.Selective = false;

            // The prototype's own 400 m suits walking; the overview needs to see the whole map.
            if (_scene.Cam != null) _scene.Cam.farClipPlane = 3000f;

            FrameTimingManager.CaptureFrameTimings();

            Say("world {0} m, {1} cells, {2} x {2} terrain tiles, stages {3}, {4}; frame timing stats {5}; ready {6:0.0} s after launch, {7:0} MB, {8} span columns stored",
                _scene.WorldMetres, _scene.Grid.CellsX, _scene.TerrainView.TilesPerSide, string.Join("/", _stages), _work,
                FrameTimingManager.IsFeatureEnabled(), Time.realtimeSinceStartup, WorkingSetMb(), _scene.World.Hybrid.Spans.StoredColumns);
        }

        // ---- tiles and edits ------------------------------------------------------------

        void BuildOrder()
        {
            int tiles = _scene.Grid.CellsX / TileMetres;

            // Not the edge tiles, as in the Unreal run.
            for (int z = 1; z < tiles - 1; z++)
                for (int x = 1; x < tiles - 1; x++)
                    _order.Add(new Vector2Int(x, z));

            var random = new System.Random(20260914);
            for (int i = _order.Count - 1; i > 0; i--)
            {
                int j = random.Next(i + 1);
                Vector2Int t = _order[i]; _order[i] = _order[j]; _order[j] = t;
            }

            _stages.RemoveAll(s => s > _order.Count);
            Say("{0} tiles available", _order.Count);
        }

        void EditTile(Vector2Int tile, float now)
        {
            HeightGrid grid = _scene.Grid;
            float cell = grid.CellSize;

            if (_work != Work.Dig)
            {
                // The highest vertex in the tile, away from where the pit goes -- as in Unreal.
                int bestX = tile.x * TileMetres + 8, bestZ = tile.y * TileMetres + 8;
                float best = float.MinValue;
                for (int dz = 2; dz <= TileMetres - 2; dz++)
                {
                    for (int dx = 2; dx <= TileMetres - 2; dx++)
                    {
                        if (Mathf.Abs(dx - TileMetres / 2) <= 3 && Mathf.Abs(dz - TileMetres / 2) <= 3) continue;
                        float h = grid.GetMetres(tile.x * TileMetres + dx, tile.y * TileMetres + dz);
                        if (h > best) { best = h; bestX = tile.x * TileMetres + dx; bestZ = tile.y * TileMetres + dz; }
                    }
                }

                Vector3 vertex = new Vector3(grid.Origin.x + bestX * cell, best, grid.Origin.z + bestZ * cell);
                Vector3 eye = vertex + new Vector3(-1.5f, 1.6f, 0f);

                var watch = Stopwatch.StartNew();
                _scene.ScriptedTerraform(eye, (vertex - eye).normalized, +1);
                bool raised = grid.GetMetres(bestX, bestZ) > best + 0.01f;
                if (!raised)
                {
                    _scene.ScriptedTerraform(eye, (vertex - eye).normalized, -1);
                    raised = grid.GetMetres(bestX, bestZ) < best - 0.01f;
                }
                _edits.RaiseMs.Add((float)watch.Elapsed.TotalMilliseconds);

                if (!raised) _edits.Refused++;
                else
                {
                    _probes.Add(new Probe
                    {
                        Vx = bestX, Vz = bestZ, At = vertex, Expected = grid.GetMetres(bestX, bestZ),
                        Start = now, StartFrame = Time.frameCount,
                    });
                }
            }

            if (_work != Work.Raise)
            {
                int cx = tile.x * TileMetres + TileMetres / 2;
                int cz = tile.y * TileMetres + TileMetres / 2;
                Vector3 centre = new Vector3(grid.Origin.x + (cx + 0.5f) * cell, 0f, grid.Origin.z + (cz + 0.5f) * cell);
                float surface = VertexSurface.MetresAtWorld(grid, centre.x, centre.z);

                var watch = Stopwatch.StartNew();
                string note = _scene.ScriptedMine(new Vector3(centre.x + 0.01f, surface + 1.6f, centre.z), Vector3.down);
                _edits.DigMs.Add((float)watch.Elapsed.TotalMilliseconds);

                if (note == null || note.StartsWith("nothing")) _edits.Refused++;
            }

            _edited++;
        }

        void UpdateProbes(float now)
        {
            for (int i = _probes.Count - 1; i >= 0; i--)
            {
                Probe p = _probes[i];
                float y;
                if (TerrainHeight(p.At, out y) && Mathf.Abs(y - p.Expected) < 0.03f)
                {
                    _edits.LatencyMs.Add((now - p.Start) * 1000f);
                    _edits.LatencyFrames.Add(Time.frameCount - p.StartFrame);
                    _probes.RemoveAt(i);
                }
                else if (now - p.Start > LatencyTimeout)
                {
                    _edits.TimedOut++;
                    _probes.RemoveAt(i);
                }
            }
        }

        bool TerrainHeight(Vector3 at, out float y)
        {
            y = 0f;
            RaycastHit hit;
            if (_scene.TerrainView == null) return false;
            var ray = new Ray(new Vector3(at.x, 1000f, at.z), Vector3.down);
            if (!_scene.TerrainView.ColliderAt(at.x, at.z).Raycast(ray, out hit, 3000f)) return false;
            y = hit.point.y;
            return true;
        }

        // ---- views --------------------------------------------------------------------

        Vector3 MapCentre()
        {
            HeightGrid grid = _scene.Grid;
            float half = grid.CellsX * grid.CellSize * 0.5f;
            float x = grid.Origin.x + half, z = grid.Origin.z + half;
            return new Vector3(x, VertexSurface.MetresAtWorld(grid, x, z), z);
        }

        void ViewOverview()
        {
            Vector3 c = MapCentre();
            _eye = c + new Vector3(-300f, 350f, -300f);
            _look = c;
        }

        void ViewGround()
        {
            Vector3 c = MapCentre();
            _eye = c + new Vector3(0f, 1.8f, 0f);
            _look = _eye + new Vector3(100f, -9f, 0f);
        }

        void ViewWalk(float elapsed)
        {
            Vector3 c = MapCentre();
            float x = c.x - WalkMetresPerSecond * WalkSeconds * 0.5f + elapsed * WalkMetresPerSecond;
            float z = c.z + 16f;
            _eye = new Vector3(x, VertexSurface.MetresAtWorld(_scene.Grid, x, z) + 1.8f, z);
            _look = _eye + new Vector3(100f, -6f, 0f);
        }

        // ---- measurement ------------------------------------------------------------------

        void Record()
        {
            if (_skipRecord > 0) { _skipRecord--; return; }

            float frameMs = Time.unscaledDeltaTime * 1000f;
            if (frameMs > 250f)
            {
                Say("long frame {0:0} ms during {1} at stage {2}, camera ({3:0}, {4:0}, {5:0}), {6} tiles edited",
                    frameMs, _phase, CurrentStage(), _eye.x, _eye.y, _eye.z, _edited);
            }

            _frames.Frame.Add(frameMs);

            FrameTimingManager.CaptureFrameTimings();
            if (FrameTimingManager.GetLatestTimings(1, _timing) > 0)
            {
                _frames.Main.Add((float)_timing[0].cpuMainThreadFrameTime);
                _frames.Render.Add((float)_timing[0].cpuRenderThreadFrameTime);
                _frames.Gpu.Add((float)_timing[0].gpuFrameTime);
            }
        }

        static float Mean(List<float> v)
        {
            if (v.Count == 0) return 0f;
            double sum = 0;
            foreach (float x in v) sum += x;
            return (float)(sum / v.Count);
        }

        static float Pct(List<float> v, float fraction)
        {
            if (v.Count == 0) return 0f;
            var sorted = new List<float>(v);
            sorted.Sort();
            return sorted[Mathf.Clamp(Mathf.CeilToInt(fraction * sorted.Count) - 1, 0, sorted.Count - 1)];
        }

        static float Max(List<float> v)
        {
            float m = 0f;
            foreach (float x in v) m = Mathf.Max(m, x);
            return m;
        }

        static int Over(List<float> v, float ms)
        {
            int n = 0;
            foreach (float x in v) if (x > ms) n++;
            return n;
        }

        void Report(string view, Frames f, Edits e)
        {
            float memoryMb = WorkingSetMb();

            if (_csv.Length == 0)
            {
                _csv.AppendLine("stage,view,tiles,bricks,holed_cells,frames,avg_ms,p50_ms,p95_ms,p99_ms,max_ms,over_33ms," +
                                "main_ms,render_ms,gpu_ms,memory_mb,raise_ms,raise_max_ms,dig_ms,dig_max_ms,refused," +
                                "latency_avg_ms,latency_max_ms,latency_avg_frames,latency_max_frames,latency_timeouts");
            }

            _csv.AppendFormat(System.Globalization.CultureInfo.InvariantCulture,
                "{0},{1},{2},{3},{4},{5},{6:0.00},{7:0.00},{8:0.00},{9:0.00},{10:0.00},{11},{12:0.00},{13:0.00},{14:0.00},{15:0}",
                CurrentStage(), view, _edited, _scene.DugGround.BrickCount, _scene.DugGround.HoledCells, f.Frame.Count,
                Mean(f.Frame), Pct(f.Frame, 0.5f), Pct(f.Frame, 0.95f), Pct(f.Frame, 0.99f), Max(f.Frame), Over(f.Frame, 33.3f),
                Mean(f.Main), Mean(f.Render), Mean(f.Gpu), memoryMb);

            Say("[{0,4} tiles, {1}] {13} detailed tiles, {14} switches | {2} bricks, {3} holed cells | frame avg {4:0.00} p95 {5:0.00} p99 {6:0.00} max {7:0.00} ms, {8} over 33 ms | main {9:0.00} render {10:0.00} gpu {11:0.00} ms | {12:0} MB",
                _edited, view, _scene.DugGround.BrickCount, _scene.DugGround.HoledCells, Mean(f.Frame), Pct(f.Frame, 0.95f), Pct(f.Frame, 0.99f),
                Max(f.Frame), Over(f.Frame, 33.3f), Mean(f.Main), Mean(f.Render), Mean(f.Gpu), memoryMb,
                _scene.DugGround.DetailedTiles, _scene.DugGround.DetailSwitches);

            if (e != null)
            {
                _csv.AppendFormat(System.Globalization.CultureInfo.InvariantCulture,
                    ",{0:0.000},{1:0.000},{2:0.000},{3:0.000},{4},{5:0.0},{6:0.0},{7:0.0},{8:0},{9}",
                    Mean(e.RaiseMs), Max(e.RaiseMs), Mean(e.DigMs), Max(e.DigMs), e.Refused,
                    Mean(e.LatencyMs), Max(e.LatencyMs), Mean(e.LatencyFrames), Max(e.LatencyFrames), e.TimedOut);
                _csv.AppendLine();

                Say("[{0,4} tiles, edits] raise avg {1:0.000} max {2:0.000} ms, dig avg {3:0.000} max {4:0.000} ms, {5} refused | collision caught up in avg {6:0} ms / {7:0.0} frames, worst {8:0} ms / {9:0} frames, {10} never (of {11} watched)",
                    _edited, Mean(e.RaiseMs), Max(e.RaiseMs), Mean(e.DigMs), Max(e.DigMs), e.Refused,
                    Mean(e.LatencyMs), Mean(e.LatencyFrames), Max(e.LatencyMs), Max(e.LatencyFrames), e.TimedOut,
                    e.LatencyMs.Count + e.TimedOut);

                TiledTerrainView terrainView = _scene.TerrainView;
                if (terrainView != null)
                {
                    Say("[{0,4} tiles, edits] height writes {1}: {2} deferred LOD rebuilds, avg {3:0.000} max {4:0.000} ms",
                        _edited, terrainView.Mode, terrainView.LodFlushes,
                        terrainView.LodFlushes > 0 ? terrainView.LodFlushTotalMs / terrainView.LodFlushes : 0f, terrainView.LodFlushMaxMs);
                }
            }
            else
            {
                _csv.AppendLine(",,,,,,,,,,");
            }
        }

        void Finish()
        {
            string dir = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "Scale"));
            Directory.CreateDirectory(dir);
            string file = Path.Combine(dir, _name + ".csv");
            File.WriteAllText(file, _csv.ToString());
            Say("done; results in {0}", file);
            Application.Quit(0);
        }

        static void Say(string format, params object[] args)
        {
            Debug.Log("[SCALE] " + string.Format(System.Globalization.CultureInfo.InvariantCulture, format, args));
        }
    }
}
