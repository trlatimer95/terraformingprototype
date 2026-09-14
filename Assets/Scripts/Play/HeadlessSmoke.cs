using System.Collections;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using UnityEngine.Rendering;
using Terraform.Core;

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

        NativeHybridBootstrap _scene;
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
                _scene = FindFirstObjectByType<NativeHybridBootstrap>();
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
            int centre = _scene.InteractionCells / 2;

            yield return RaiseVertex(grid, cell, centre - 6, centre);
            yield return DigPitAndTunnel(grid, cell, centre, centre);

            Finish();
        }

        // ---- raise ---------------------------------------------------------------

        IEnumerator RaiseVertex(HeightGrid grid, float cell, int vx, int vz)
        {
            Vector3 vertex = new Vector3(grid.Origin.x + vx * cell, 0f, grid.Origin.z + vz * cell);
            float before = grid.GetMetres(vx, vz);
            float collisionBefore = TopHeight(vertex);

            // Looking down at the vertex from a standing eye a couple of metres away.
            Vector3 eye = new Vector3(vertex.x - 1.5f, before + 1.6f, vertex.z);
            string note = null;
            for (int i = 0; i < 5; i++)
            {
                Vector3 target = new Vector3(vertex.x, grid.GetMetres(vx, vz), vertex.z);
                note = _scene.ScriptedTerraform(eye, (target - eye).normalized, +1);
            }

            yield return new WaitForFixedUpdate();
            yield return null;

            float after = grid.GetMetres(vx, vz);
            float collisionAfter = TopHeight(vertex);

            Say("raise vertex ({0}, {1}): data {2:0.00} -> {3:0.00} m, terrain collision {4:0.00} -> {5:0.00} m ({6})",
                vx, vz, before, after, collisionBefore, collisionAfter, note ?? "ok");

            Check("the raise changed the data", after - before > 0.2f, "");
            Check("terrain collision follows a raised vertex", Mathf.Abs(collisionAfter - after) < 0.03f,
                  string.Format("collision {0:0.000} m, data {1:0.000} m", collisionAfter, after));
        }

        // ---- dig -----------------------------------------------------------------

        IEnumerator DigPitAndTunnel(HeightGrid grid, float cell, int cx, int cz)
        {
            Vector3 centre = new Vector3(grid.Origin.x + (cx + 0.5f) * cell, 0f, grid.Origin.z + (cz + 0.5f) * cell);
            float surface = VertexSurface.MetresAtWorld(grid, centre.x, centre.z);

            Say("pit at cell ({0}, {1}), surface {2:0.00} m; before digging: {3}", cx, cz, surface, Describe(centre));

            // Three bites straight down, each aimed at whatever is now the bottom.
            string note = null;
            for (int i = 0; i < 3; i++)
            {
                float bottom = TopHeight(centre);
                Vector3 eye = new Vector3(centre.x + 0.01f, bottom + 1.6f, centre.z);
                note = _scene.ScriptedMine(eye, Vector3.down);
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
                note = _scene.ScriptedMine(face, Vector3.right);
                Say("  tunnel swing {0}: {1}", i + 1, note);
                yield return new WaitForFixedUpdate();
            }

            yield return null;

            Vector3 above = new Vector3(centre.x + 2f * cell, 0f, centre.z);
            float surfaceAbove = VertexSurface.MetresAtWorld(grid, above.x, above.z);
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
