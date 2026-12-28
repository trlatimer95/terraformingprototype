using System.Collections;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using UnityEngine.Rendering;
using Terraform.Core;
using Terraform.View;

namespace Terraform.Play
{
    /// <summary>
    /// The server's half of the terrain, run with no graphics device: raise ground, dig a pit,
    /// drive a tunnel, and check collision agrees with the data after each.
    ///
    /// A dedicated server has no GPU. Collision is all it has of the ground, so the question is
    /// whether Unity Terrain heights and holes, and the span bricks' mesh colliders, still update
    /// without one -- and whether anything on the startup path quietly depends on the GPU.
    ///
    /// Launch a player build with:
    ///
    ///   Terraform.exe -batchmode -nographics -terraformSmoke -logFile smoke.log
    ///
    /// Every check prints a [SMOKE] line; the process exits 0 when all pass and 1 otherwise. The
    /// same build run without -batchmode -nographics is the control: a check that fails both ways
    /// is a wrong check, not a headless problem.
    /// </summary>
    public sealed class HeadlessSmoke : MonoBehaviour
    {
        const string Flag = "-terraformSmoke";

        DiggableTerrain _scene;
        int _passed;
        int _failed;
        int _errors;
        readonly List<string> _errorSamples = new List<string>();

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Install()
        {
            if (System.Array.IndexOf(System.Environment.GetCommandLineArgs(), Flag) < 0) return;

            var go = new GameObject("HeadlessSmoke");
            DontDestroyOnLoad(go);
            go.AddComponent<HeadlessSmoke>();
        }

        void Awake()
        {
            // From before the scene loads, so errors on the startup path -- where the GPU texture
            // work happens -- are counted too.
            Application.logMessageReceived += OnLog;
        }

        void OnDestroy()
        {
            Application.logMessageReceived -= OnLog;
        }

        void OnLog(string message, string stack, LogType type)
        {
            if (type != LogType.Error && type != LogType.Exception && type != LogType.Assert) return;
            if (message.StartsWith("[SMOKE]")) return;

            _errors++;
            if (_errorSamples.Count < 12) _errorSamples.Add(type + ": " + message);
        }

        IEnumerator Start()
        {
            Say("graphics device {0}, batch mode {1}, Unity {2}",
                SystemInfo.graphicsDeviceType, Application.isBatchMode, Application.unityVersion);

            for (int i = 0; i < 30 && _scene == null; i++)
            {
                _scene = FindFirstObjectByType<DiggableTerrain>();
                yield return null;
            }

            Check("the scene bootstrap exists", _scene != null, "");
            if (_scene == null) { Finish(); yield break; }

            Check("the bootstrap stayed enabled", _scene.enabled, "it disables itself when Unity Terrain will not initialise");
            Check("Unity Terrain initialised", _scene.TerrainView != null && _scene.TerrainView.Valid, "");
            if (!_scene.enabled || _scene.TerrainView == null || !_scene.TerrainView.Valid) { Finish(); yield break; }

            Say("imported ground from the scene terrain: {0}", _scene.Imported);

            // Let a few frames run: physics must have stepped with the colliders the scene built.
            for (int i = 0; i < 10; i++) yield return new WaitForFixedUpdate();

            HeightGrid grid = _scene.Grid;
            float cell = _scene.CellSize;
            int centre = _scene.World.InteractionCells / 2;

            yield return RaiseVertex(grid, cell, centre - 6, centre);
            yield return DigPitAndTunnel(grid, cell, centre, centre);
            yield return SeamChecks(grid, cell, centre);

            Finish();
        }

        // ---- raise ---------------------------------------------------------------

        IEnumerator RaiseVertex(HeightGrid grid, float cell, int vx, int vz)
        {
            Vector3 vertex = new Vector3(grid.Origin.x + vx * cell, 0f, grid.Origin.z + vz * cell);
            float before = grid.GetMetres(vx, vz);
            float collisionBefore = TopHeight(vertex);

            // Looking down at the vertex from a standing eye a couple of metres away.
            Vector3 eye = new Vector3(vertex.x - 1.5f, Drawn(vx, vz) + 1.6f, vertex.z);

            string note = null;
            for (int i = 0; i < 5; i++)
            {
                Vector3 target = new Vector3(vertex.x, Drawn(vx, vz), vertex.z);
                note = _scene.Tool.ScriptedTerraform(eye, (target - eye).normalized, +1);
            }

            yield return new WaitForFixedUpdate();
            yield return null;

            float after = grid.GetMetres(vx, vz);
            float collisionAfter = TopHeight(vertex);

            Say("raise vertex ({0}, {1}): data {2:0.00} -> {3:0.00} m, terrain collision {4:0.00} -> {5:0.00} m ({6})",
                vx, vz, before, after, collisionBefore, collisionAfter, note ?? "ok");

            Check("the raise changed the data", after - before > 0.2f, "");
            float drawn = Drawn(vx, vz);
            Check("terrain collision follows a raised vertex", Mathf.Abs(collisionAfter - drawn) < 0.03f && collisionAfter > collisionBefore + 0.1f,
                  string.Format("collision {0:0.000} m, drawn ground {1:0.000} m", collisionAfter, drawn));
        }

        // ---- dig -----------------------------------------------------------------

        IEnumerator DigPitAndTunnel(HeightGrid grid, float cell, int cx, int cz)
        {
            Vector3 centre = new Vector3(grid.Origin.x + (cx + 0.5f) * cell, 0f, grid.Origin.z + (cz + 0.5f) * cell);
            float surface = _scene.World.GroundMetresAt(centre.x, centre.z);

            Say("pit at cell ({0}, {1}), surface {2:0.00} m; before digging: {3}", cx, cz, surface, Describe(centre));

            // Three bites straight down, each aimed at whatever is now the bottom.
            string note = null;
            for (int i = 0; i < 3; i++)
            {
                float bottom = TopHeight(centre);
                Vector3 eye = new Vector3(centre.x + 0.01f, bottom + 1.6f, centre.z);
                note = _scene.Tool.ScriptedMine(eye, Vector3.down);
                Say("  bite {0}: {1}", i + 1, note);
                yield return new WaitForFixedUpdate();
            }

            yield return null;

            List<RaycastHit> pit = HitsDown(centre);
            Say("pit after digging: {0}", Describe(centre));

            bool terrainOverPit = false;
            foreach (RaycastHit hit in pit)
                if (hit.collider is TerrainCollider && hit.point.y > surface - 0.5f) terrainOverPit = true;

            Check("terrain collision is holed over the pit", !terrainOverPit, "a terrain hit near the old surface");
            Check("the pit has a floor", pit.Count > 0 && pit[0].collider is MeshCollider,
                  pit.Count > 0 ? "first hit " + pit[0].collider.GetType().Name : "nothing under the pit at all");

            float floor = pit.Count > 0 ? pit[0].point.y : float.NaN;
            Check("the pit floor is two to three metres down", pit.Count > 0 && surface - floor > 1.8f && surface - floor < 3.6f,
                  string.Format("{0:0.00} m down", surface - floor));

            bool pitClear = !Physics.CheckCapsule(new Vector3(centre.x, floor + 0.45f, centre.z),
                                                  new Vector3(centre.x, floor + 1.6f, centre.z), 0.3f,
                                                  ~0, QueryTriggerInteraction.Ignore) || OnlyPlayer(centre, floor);
            Check("a person fits in the pit", pitClear, "something solid inside the dug space");

            // A tunnel two metres high driven east off the pit floor.
            Vector3 face = new Vector3(centre.x, floor + 1.0f, centre.z);
            for (int i = 0; i < 3; i++)
            {
                note = _scene.Tool.ScriptedMine(face, Vector3.right);
                Say("  tunnel swing {0}: {1}", i + 1, note);
                yield return new WaitForFixedUpdate();
            }

            yield return null;

            Vector3 above = new Vector3(centre.x + 2f * cell, 0f, centre.z);
            float surfaceAbove = _scene.World.GroundMetresAt(above.x, above.z);
            List<RaycastHit> column = HitsDown(above);
            Say("two columns along the tunnel, surface {0:0.00} m: {1}", surfaceAbove, Describe(above));

            Check("the ground over the tunnel still stands", column.Count > 0 && Mathf.Abs(column[0].point.y - surfaceAbove) < 0.3f,
                  column.Count > 0 ? string.Format("top hit {0:0.00} m", column[0].point.y) : "nothing");

            bool floorUnder = false;
            foreach (RaycastHit hit in column)
                if (hit.point.y < surfaceAbove - 1.5f && hit.collider is MeshCollider) floorUnder = true;
            Check("the tunnel has a floor under the ground", floorUnder, "no mesh hit below the surface");

            bool tunnelClear = !Physics.CheckSphere(new Vector3(above.x, floor + 1.0f, above.z), 0.3f, ~0, QueryTriggerInteraction.Ignore);
            Check("the tunnel is open inside", tunnelClear, "solid where the tunnel was dug");
        }

        // ---- seams -------------------------------------------------------------------

        /// <summary>
        /// Where Unity Terrain tiles meet. The seam lines are the middle of the world, which is
        /// where tile edges fall with -terrainTiles 2; with one terrain the same checks run over
        /// ground with no seam, as the control.
        /// </summary>
        IEnumerator SeamChecks(HeightGrid grid, float cell, int seam)
        {
            TiledTerrainView view = _scene.TerrainView;
            Say("seams: {0} x {0} terrain tiles of {1} cells, seam lines at vertex {2}", view.TilesPerSide, view.TileCells, seam);

            if (view.TilesPerSide > 1)
            {
                int linked = 0;
                foreach (UnityTerrainView tile in view.Tiles)
                {
                    Terrain t = tile.Terrain;
                    int expected = (tile.OriginVertexX > 0 ? 1 : 0) + (tile.OriginVertexZ > 0 ? 1 : 0)
                                 + (tile.OriginVertexX + tile.Cells < grid.CellsX ? 1 : 0) + (tile.OriginVertexZ + tile.Cells < grid.CellsZ ? 1 : 0);
                    int actual = (t.leftNeighbor != null ? 1 : 0) + (t.bottomNeighbor != null ? 1 : 0)
                               + (t.rightNeighbor != null ? 1 : 0) + (t.topNeighbor != null ? 1 : 0);
                    if (actual == expected) linked++;
                }
                Check("every tile is linked to its neighbours", linked == view.Tiles.Count, string.Format("{0} of {1}", linked, view.Tiles.Count));
            }

            // A vertex on each seam line, raised half a metre: every tile sharing it must hold the
            // new height, and collision on either side of the line must agree.
            yield return RaiseOnSeam(grid, cell, seam, seam - 28, "the north-south seam");
            yield return RaiseOnSeam(grid, cell, seam - 28, seam, "the east-west seam");

            // A pit beside the seam and a tunnel driven across it.
            int pitX = seam - 3, pitZ = LevelRowAcrossSeam(grid, cell, seam, pitX);
            float floor = 0f;
            yield return DigDown(grid, cell, pitX, pitZ, 3, f => floor = f);

            Vector3 pitCentre = CellCentre(grid, cell, pitX, pitZ);
            Vector3 face = new Vector3(pitCentre.x, floor + 1.0f, pitCentre.z);
            for (int i = 0; i < 5; i++)
            {
                string note = _scene.Tool.ScriptedMine(face, Vector3.right);
                Say("  seam tunnel swing {0}: {1}", i + 1, note);
                yield return new WaitForFixedUpdate();
            }
            yield return null;

            int stood = 0, floored = 0;
            for (int cx = seam - 1; cx <= seam + 1; cx++)
            {
                Vector3 at = CellCentre(grid, cell, cx, pitZ);
                float surface = _scene.World.GroundMetresAt(at.x, at.z);
                List<RaycastHit> hits = HitsDown(at);
                Say("  tunnel column {0} ({1}), surface {2:0.00} m: {3}", cx, view.TileAt(at.x, at.z).name, surface, Describe(at));

                if (hits.Count > 0 && hits[0].collider is TerrainCollider && Mathf.Abs(hits[0].point.y - surface) < 0.3f) stood++;
                foreach (RaycastHit hit in hits)
                    if (hit.collider is MeshCollider && hit.point.y < surface - 1.5f) { floored++; break; }
            }
            Check("the ground stands over a tunnel crossing the seam", stood == 3, stood + " of 3 columns");
            Check("the tunnel has a floor on both sides of the seam", floored == 3, floored + " of 3 columns");

            Vector3 from = new Vector3(pitCentre.x + 0.6f, floor + 1.0f, pitCentre.z);
            RaycastHit blocked;
            bool clear = !Physics.SphereCast(from, 0.25f, Vector3.right, out blocked, 3.8f, ~0, QueryTriggerInteraction.Ignore);
            Check("nothing blocks the tunnel where it crosses the seam", clear,
                  clear ? "" : string.Format("hit {0} at x {1:0.00}", blocked.collider.GetType().Name, blocked.point.x));

            // A pit across the corner where four tiles meet: the centre pit already opened cell
            // (seam, seam); open the other three.
            yield return DigDown(grid, cell, seam - 1, seam - 1, 2, f => { });
            yield return DigDown(grid, cell, seam, seam - 1, 2, f => { });
            yield return DigDown(grid, cell, seam - 1, seam, 2, f => { });

            int holed = 0, holedInData = 0;
            int per = _scene.World.Hybrid.Ground.SamplesPerCell;
            foreach (Vector2Int c in new[] { new Vector2Int(seam - 1, seam - 1), new Vector2Int(seam, seam - 1),
                                              new Vector2Int(seam - 1, seam), new Vector2Int(seam, seam) })
            {
                Vector3 at = CellCentre(grid, cell, c.x, c.y);
                float surface = _scene.World.GroundMetresAt(at.x, at.z);
                List<RaycastHit> hits = HitsDown(at);

                bool terrainOver = false;
                foreach (RaycastHit hit in hits)
                    if (hit.collider is TerrainCollider && hit.point.y > surface - 0.5f) terrainOver = true;
                if (!terrainOver && hits.Count > 0 && hits[0].collider is MeshCollider) holed++;

                UnityTerrainView tile = view.TileAt(at.x, at.z);
                if (tile.Terrain.terrainData.IsHole((c.x - tile.OriginVertexX) * per, (c.y - tile.OriginVertexZ) * per)) holedInData++;
            }
            Check("all four corner cells are open, each in its own tile", holed == 4, holed + " of 4");
            Check("the hole mask of the tile each corner cell is in has it", holedInData == 4, holedInData + " of 4");

            Vector3 corner = new Vector3(grid.Origin.x + seam * cell, 0f, grid.Origin.z + seam * cell);
            float cornerSurface = Drawn(seam, seam);
            Collider[] lip = Physics.OverlapCapsule(corner + Vector3.up * (cornerSurface - 1.2f), corner + Vector3.up * (cornerSurface - 0.4f),
                                                    0.3f, ~0, QueryTriggerInteraction.Ignore);
            int terrainAtCorner = 0;
            foreach (Collider c in lip) if (c is TerrainCollider) terrainAtCorner++;
            Check("no terrain collision is left at the four-tile corner", terrainAtCorner == 0, terrainAtCorner + " terrain colliders overlap");

            // Collision along both seam lines, sampled on the line and just either side: a crack
            // is a sample that hits nothing, a step one that disagrees with the heights.
            ScanSeam(grid, cell, seam, true);
            ScanSeam(grid, cell, seam, false);

            if (!Application.isBatchMode) yield return Photographs(grid, cell, seam);
        }

        IEnumerator RaiseOnSeam(HeightGrid grid, float cell, int vx, int vz, string label)
        {
            Vector3 vertex = new Vector3(grid.Origin.x + vx * cell, Drawn(vx, vz), grid.Origin.z + vz * cell);
            float before = grid.GetMetres(vx, vz);

            Vector3 eye = vertex + new Vector3(-1.1f, 1.6f, -1.1f);
            for (int i = 0; i < 5; i++)
            {
                Vector3 target = new Vector3(vertex.x, Drawn(vx, vz), vertex.z);
                _scene.Tool.ScriptedTerraform(eye, (target - eye).normalized, +1);
            }

            yield return new WaitForFixedUpdate();
            yield return null;

            float after = grid.GetMetres(vx, vz);
            float drawn = Drawn(vx, vz);
            int detail = _scene.World.Hybrid.Ground.SamplesPerCell;
            int sharing = 0, agreeing = 0, collisionAgreeing = 0;

            foreach (UnityTerrainView tile in _scene.TerrainView.Tiles)
            {
                int lx = vx - tile.OriginVertexX, lz = vz - tile.OriginVertexZ;
                if (lx < 0 || lz < 0 || lx > tile.Cells || lz > tile.Cells) continue;
                sharing++;

                float held = tile.Terrain.terrainData.GetHeight(lx * detail, lz * detail) + tile.transform.position.y;
                if (Mathf.Abs(held - drawn) < 0.01f) agreeing++;

                // This tile's own collider, a hair inside the tile, straight down onto the vertex.
                Vector3 inside = new Vector3(vertex.x + (lx == 0 ? 0.002f : lx == tile.Cells ? -0.002f : 0f), 1000f,
                                             vertex.z + (lz == 0 ? 0.002f : lz == tile.Cells ? -0.002f : 0f));
                RaycastHit hit;
                if (tile.TerrainCollider.Raycast(new Ray(inside, Vector3.down), out hit, 3000f) && Mathf.Abs(hit.point.y - drawn) < 0.03f)
                    collisionAgreeing++;
            }

            Say("raise on {0}, vertex ({1}, {2}): {3:0.00} -> {4:0.00} m, shared by {5} tile(s), {6} hold it, {7} collide at it",
                label, vx, vz, before, after, sharing, agreeing, collisionAgreeing);

            Check("a raise on " + label + " changed the data", after - before > 0.2f, "");
            Check("every tile sharing a raised vertex on " + label + " holds its height", agreeing == sharing && sharing > 0,
                  string.Format("{0} of {1}", agreeing, sharing));
            Check("collision agrees on both sides of " + label, collisionAgreeing == sharing && sharing > 0,
                  string.Format("{0} of {1}", collisionAgreeing, sharing));
        }

        /// <summary>
        /// A row south of the seam corner where the ground is level from the pit to past the seam.
        ///
        /// The tunnel is driven straight across at a fixed height, a metre or two down. On a hillside
        /// that height comes out of the ground on the downhill side, and the check would be testing the
        /// slope rather than the seam. Generated terrain is rarely level for long, so look along the
        /// seam for somewhere that is.
        /// </summary>
        int LevelRowAcrossSeam(HeightGrid grid, float cell, int seam, int pitX)
        {
            const int preferred = 60;
            const float tolerance = 0.4f;

            for (int back = preferred; back < preferred + 400 && seam - back > 1; back++)
            {
                int cz = seam - back;
                float low = float.MaxValue, high = float.MinValue;
                for (int cx = pitX - 1; cx <= seam + 2; cx++)
                {
                    Vector3 at = CellCentre(grid, cell, cx, cz);
                    float h = _scene.World.GroundMetresAt(at.x, at.z);
                    low = Mathf.Min(low, h);
                    high = Mathf.Max(high, h);
                }

                if (high - low > tolerance) continue;
                if (back != preferred) Say("  seam tunnel moved to row {0}, where the ground across the seam is level to {1:0.00} m", cz, high - low);
                return cz;
            }

            Say("  no level row across the seam; the tunnel check runs on a slope");
            return seam - preferred;
        }

        IEnumerator DigDown(HeightGrid grid, float cell, int cx, int cz, int bites, System.Action<float> floor)
        {
            Vector3 at = CellCentre(grid, cell, cx, cz);
            for (int i = 0; i < bites; i++)
            {
                float bottom = TopHeight(at);
                _scene.Tool.ScriptedMine(new Vector3(at.x + 0.01f, bottom + 1.6f, at.z), Vector3.down);
                yield return new WaitForFixedUpdate();
            }
            yield return null;
            floor(TopHeight(at));
        }

        void ScanSeam(HeightGrid grid, float cell, int seam, bool alongZ)
        {
            int cracks = 0, steps = 0, samples = 0;
            float worst = 0f;
            float line = (alongZ ? grid.Origin.x : grid.Origin.z) + seam * cell;

            for (float d = 1f; d < grid.CellsX * cell - 1f; d += 0.37f)
            {
                float along = (alongZ ? grid.Origin.z : grid.Origin.x) + d;

                // Not over dug ground, where the surface is supposed to be open.
                int alongCell = Mathf.FloorToInt(d / cell);
                bool dug = false;
                for (int k = -2; k <= 2 && !dug; k++)
                    for (int side = -2; side <= 1 && !dug; side++)
                    {
                        int a = Mathf.Clamp(alongCell + k, 0, grid.CellsX - 1), b = Mathf.Clamp(seam + side, 0, grid.CellsX - 1);
                        dug = alongZ ? _scene.World.InteractionCeded(b, a) : _scene.World.InteractionCeded(a, b);
                    }
                if (dug) continue;

                foreach (float offset in new[] { -0.002f, 0f, 0.002f })
                {
                    float x = alongZ ? line + offset : along;
                    float z = alongZ ? along : line + offset;
                    float expected = _scene.World.GroundMetresAt(x, z);

                    samples++;
                    List<RaycastHit> hits = HitsDown(new Vector3(x, 0f, z));
                    if (hits.Count == 0 || !(hits[0].collider is TerrainCollider)) { cracks++; continue; }

                    float error = Mathf.Abs(hits[0].point.y - expected);
                    worst = Mathf.Max(worst, error);
                    if (error > 0.03f) steps++;
                }
            }

            string name = alongZ ? "the north-south seam line" : "the east-west seam line";
            Say("scan along {0}: {1} samples, {2} with no terrain under them, {3} off the heights by more than 3 cm, worst {4:0.000} m",
                name, samples, cracks, steps, worst);
            Check("no cracks along " + name, cracks == 0, cracks + " samples fell through");
            Check("no steps along " + name, steps == 0, steps + " samples off");
        }

        /// <summary>The ground as drawn at a grid point, which the smooth surface keeps softer than the stored height.</summary>
        float Drawn(int vx, int vz) { return _scene.World.PlotWorld(vx, vz).y; }

        static Vector3 CellCentre(HeightGrid grid, float cell, int cx, int cz)
        {
            return new Vector3(grid.Origin.x + (cx + 0.5f) * cell, 0f, grid.Origin.z + (cz + 0.5f) * cell);
        }

        // ---- pictures (with graphics only) --------------------------------------------------

        IEnumerator Photographs(HeightGrid grid, float cell, int seam)
        {
            _scene.HoldPlayer = true;
            Demo.ShowPanel = false;
            _scene.ShowMarkers = false;
            Demo.ShowHeights = false;
            if (_scene.Cam != null) _scene.Cam.farClipPlane = 2000f;

            Vector3 corner = new Vector3(grid.Origin.x + seam * cell, grid.GetMetres(seam, seam), grid.Origin.z + seam * cell);
            string tiles = _scene.TerrainView.TilesPerSide + "x";

            yield return Photograph(corner + new Vector3(-5f, 6f, -5f), corner, "seam_" + tiles + "_corner_pit");

            Vector3 tunnel = new Vector3(grid.Origin.x + seam * cell, grid.GetMetres(seam, seam - 60), grid.Origin.z + (seam - 60 + 0.5f) * cell);
            yield return Photograph(tunnel + new Vector3(-6f, 5f, -6f), tunnel, "seam_" + tiles + "_tunnel_crossing");

            // Far along a seam with detail forced down, where unstitched tiles would show cracks.
            _scene.TerrainView.PixelError = 60f;
            Vector3 start = new Vector3(grid.Origin.x + seam * cell, grid.GetMetres(seam, 0) + 25f, grid.Origin.z - 30f);
            yield return Photograph(start, start + new Vector3(0f, -12f, 120f), "seam_" + tiles + "_far_seam_low_detail");
            _scene.TerrainView.PixelError = 5f;
        }

        IEnumerator Photograph(Vector3 eye, Vector3 look, string name)
        {
            for (int i = 0; i < 20; i++)
            {
                _scene.Cam.transform.SetPositionAndRotation(eye, Quaternion.LookRotation(look - eye));
                yield return null;
            }

            yield return new WaitForEndOfFrame();

            int w = Screen.width, h = Screen.height;
            var tex = new Texture2D(w, h, TextureFormat.RGB24, false);
            tex.ReadPixels(new Rect(0, 0, w, h), 0, 0);
            tex.Apply(false);
            Color32[] pixels = tex.GetPixels32();
            Destroy(tex);

            string dir = System.IO.Path.GetFullPath(System.IO.Path.Combine(Application.dataPath, "..", "Smoke"));
            System.IO.Directory.CreateDirectory(dir);
            string path = System.IO.Path.Combine(dir, name + ".ppm");

            using (var stream = new System.IO.FileStream(path, System.IO.FileMode.Create))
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
            Say("photograph {0}", path);
        }

        // ---- probes --------------------------------------------------------------

        /// <summary>Every ground surface straight down a column, top first -- terrain and bricks only.</summary>
        static List<RaycastHit> HitsDown(Vector3 at)
        {
            var hits = new List<RaycastHit>();
            Vector3 start = new Vector3(at.x, 1000f, at.z);

            for (int i = 0; i < 8; i++)
            {
                RaycastHit hit;
                if (!Physics.Raycast(start, Vector3.down, out hit, 3000f, ~0, QueryTriggerInteraction.Ignore)) break;

                if (hit.collider is TerrainCollider || hit.collider is MeshCollider) hits.Add(hit);
                start = hit.point + Vector3.down * 0.01f;
            }

            return hits;
        }

        static float TopHeight(Vector3 at)
        {
            List<RaycastHit> hits = HitsDown(at);
            return hits.Count > 0 ? hits[0].point.y : float.NaN;
        }

        static string Describe(Vector3 at)
        {
            List<RaycastHit> hits = HitsDown(at);
            if (hits.Count == 0) return "no hits";

            var sb = new StringBuilder();
            foreach (RaycastHit hit in hits)
                sb.AppendFormat("{0:0.00} m ({1})  ", hit.point.y, hit.collider.GetType().Name);
            return sb.ToString();
        }

        /// <summary>The only thing overlapping the space is the player's own character controller.</summary>
        static bool OnlyPlayer(Vector3 centre, float floor)
        {
            Collider[] overlaps = Physics.OverlapCapsule(new Vector3(centre.x, floor + 0.45f, centre.z),
                                                         new Vector3(centre.x, floor + 1.6f, centre.z), 0.3f,
                                                         ~0, QueryTriggerInteraction.Ignore);
            foreach (Collider c in overlaps)
                if (!(c is CharacterController)) return false;
            return true;
        }

        // ---- reporting -------------------------------------------------------------

        void Check(string what, bool ok, string detail)
        {
            if (ok) _passed++; else _failed++;
            Say("{0} {1}{2}", ok ? "PASS" : "FAIL", what, ok || string.IsNullOrEmpty(detail) ? "" : " -- " + detail);
        }

        static void Say(string format, params object[] args)
        {
            Debug.Log("[SMOKE] " + string.Format(format, args));
        }

        void Finish()
        {
            Say("errors and exceptions logged during the run: {0}", _errors);
            foreach (string sample in _errorSamples) Say("  {0}", sample);

            Say("{0} passed, {1} failed", _passed, _failed);
            Application.Quit(_failed == 0 ? 0 : 1);
        }
    }
}
