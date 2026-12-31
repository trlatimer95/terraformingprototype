using System.Collections;
using System.IO;
using UnityEngine;
using Terraform.Core;
using Terraform.Play;
using Terraform.Simulation;
using Terraform.Span;

namespace Terraform.Diagnostics
{
    /// <summary>
    /// Drives the shaping tools on real ground and photographs the result, so the brush, the level
    /// and the grid can be checked without anyone playing through it.
    ///
    ///   Terraform.exe -terraformShots [-shotsDir PATH] [-shotsSite x,z]
    ///
    /// Reports what the simulation says alongside each picture -- cut and fill still to go, corners
    /// at the level, units moved per click -- because a screenshot can only show that the ground
    /// looks flat, and the point of this model is that flat is a fact rather than an impression.
    /// </summary>
    public sealed class ShapingShots : MonoBehaviour
    {
        const string Flag = "-terraformShots";

        DiggableTerrain _scene;
        string _dir = "Shots";

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Install()
        {
            if (System.Array.IndexOf(System.Environment.GetCommandLineArgs(), Flag) < 0) return;

            var go = new GameObject("ShapingShots");
            DontDestroyOnLoad(go);
            go.AddComponent<ShapingShots>();
        }

        IEnumerator Start()
        {
            string[] args = System.Environment.GetCommandLineArgs();
            int at = System.Array.IndexOf(args, "-shotsDir");
            if (at >= 0 && at + 1 < args.Length) _dir = args[at + 1];
            Directory.CreateDirectory(_dir);

            for (int i = 0; i < 60 && _scene == null; i++)
            {
                _scene = FindFirstObjectByType<DiggableTerrain>();
                yield return null;
            }

            if (_scene == null || _scene.World == null)
            {
                Say("no scene to photograph");
                Application.Quit(1);
                yield break;
            }

            // Let the first frames settle: the terrain finishes its level-of-detail work and the
            // grid overlay builds on the frame after it is told what to highlight.
            for (int i = 0; i < 10; i++) yield return null;

            _scene.Rig.Hold = true;   // the controller would otherwise put the camera back

            if (_scene.World.Shovels)
            {
                bool swingsOnly = System.Array.IndexOf(args, "-swingsOnly") >= 0;
                if (CommandLine.Has("-flattenOnly"))
                {
                    yield return Flattening();
                    Application.Quit(0);
                    yield break;
                }
                if (!swingsOnly)
                {
                    yield return Shovelling();
                    yield return Veins();
                }
                yield return VeinJumps();
                yield return Swings();
            }
            else
            {
                yield return Levelling();
                yield return Brushing();
            }

            Say("done, pictures in {0}", Path.GetFullPath(_dir));
            Application.Quit(0);
        }

        // ---- the shovel ---------------------------------------------------------------------

        /// <summary>
        /// Dig a few shovels, drop a few, then level an area by clicking alone -- checking that what the
        /// player would stand on, the collision, ends up flat and not only the stored heights.
        /// </summary>
        IEnumerator Shovelling()
        {
            TerraformTool tool = _scene.Tool;
            HeightGrid grid = _scene.Grid;

            int px, pz;
            if (!FindSlope(grid, out px, out pz)) { Say("no slope found to level"); yield break; }

            Vector3 centre = _scene.World.PlotWorld(px, pz);
            Vector3 eye = centre + new Vector3(-1.6f, 3.4f, -1.6f);
            Vector3 forward = (centre - eye).normalized;
            Look(eye, centre);

            tool.SetSurfaceTool(TerraformTool.SurfaceTool.Sculpt);
            tool.ScriptedAim(eye, forward);
            yield return null;
            yield return null;
            if (!tool.HasTarget) { Check("the scripted eye reaches the ground", false); yield break; }
            yield return Shot("1-ground");

            // Down five and back up nine, always at the same plot, following it as it moves.
            int vx = tool.TargetVx, vz = tool.TargetVz;
            int start = grid.GetRaw(vx, vz), soil = tool.SoilUnits, shovel = _scene.World.Settings.ShovelUnits;
            for (int i = 0; i < 5; i++) { AimAt(tool, eye, vx, vz, -1); yield return null; }
            Check("five clicks dug exactly five shovels", grid.GetRaw(vx, vz) == start - 5 * shovel && tool.SoilUnits == soil + 5 * shovel);
            yield return Shot("2-dug-five");

            for (int i = 0; i < 9; i++) { AimAt(tool, eye, vx, vz, +1); yield return null; }
            Check("nine clicks dropped exactly nine", grid.GetRaw(vx, vz) == start + 4 * shovel && tool.SoilUnits == soil - 4 * shovel);
            yield return Shot("3-dropped-nine");

            // A 5 x 5 area, locked at the height of the ground beside the mound.
            tool.SetSurfaceTool(TerraformTool.SurfaceTool.Level);
            tool.BrushIndex = 2;
            Vector3 beside = _scene.World.PlotWorld(vx + 1, vz + 1);
            tool.ScriptedAim(eye, (beside - eye).normalized);
            tool.ToggleLevelLock();
            tool.ScriptedAim(eye, forward);
            yield return null;
            yield return null;

            LevelSite site = tool.CurrentSite;
            SitePlan before = tool.Site;
            int needed = before.CutShovels + before.FillShovels;
            Say("level {0} x {0} at {1:0.00} m: {2} of {3} plots level, dig {4} and fill {5} shovels to go",
                site.Size, tool.LevelMetres, before.AtLevel, before.Plots, before.CutShovels, before.FillShovels);
            yield return Shot("4-level-before");

            int clicks = 0;
            var watch = new System.Diagnostics.Stopwatch();
            double worst = 0;
            Vector3 middle = _scene.World.PlotWorld(site.X0 + 2, site.Z0 + 2);
            Vector3[] corners = { new Vector3(-1.5f, 3.4f, -1.5f), new Vector3(1.5f, 3.4f, 1.5f), new Vector3(1.5f, 3.4f, -1.5f), new Vector3(-1.5f, 3.4f, 1.5f) };
            int stand = 0, refusedInARow = 0;
            while (!tool.Site.Level && clicks < needed + 5 && refusedInARow < 5)
            {
                // Walk round to the next corner once nothing is left within reach, as a player would.
                Vector3 at = _scene.World.PlotWorld(site.X0 + 2, site.Z0 + 2);
                eye = middle + corners[stand];
                int soilBefore = tool.SoilUnits;
                watch.Restart();
                tool.ScriptedTerraform(eye, (at - eye).normalized, -1);
                worst = System.Math.Max(worst, watch.Elapsed.TotalMilliseconds);
                if (tool.SoilUnits == soilBefore) { refusedInARow++; stand = (stand + 1) % corners.Length; continue; }
                refusedInARow = 0;
                clicks++;
                if (clicks == needed / 2) yield return Shot("5-level-halfway");
                yield return null;
            }

            Say("levelled in {0} clicks of {1} needed, slowest click {2:0.00} ms", clicks, needed, worst);
            Check("levelling took exactly the shovels it said it would", tool.Site.Level && clicks == needed);

            yield return new WaitForFixedUpdate();
            float low = float.MaxValue, high = float.MinValue;
            int missed = 0;
            for (float z = site.Z0 + 0.5f; z <= site.Z0 + site.Size - 1.5f; z += 0.25f)
                for (float x = site.X0 + 0.5f; x <= site.X0 + site.Size - 1.5f; x += 0.25f)
                {
                    float wx = grid.Origin.x + x * grid.CellSize, wz = grid.Origin.z + z * grid.CellSize;
                    RaycastHit hit;
                    var down = new Ray(new Vector3(wx, 3000f, wz), Vector3.down);
                    if (!_scene.TerrainView.ColliderAt(wx, wz).Raycast(down, out hit, 6000f)) { missed++; continue; }
                    low = Mathf.Min(low, hit.point.y);
                    high = Mathf.Max(high, hit.point.y);
                }
            Say("collision inside the outer ring varies by {0:0.0000} m, {1} samples missed", high - low, missed);
            Check("the ground underfoot is flat inside the outer ring", missed == 0 && high - low < 0.02f);

            Look(middle + corners[0], middle);
            yield return null;
            yield return Shot("6-level-done");
            Demo.ShowHeights = _scene.ShowMarkers = Demo.ShowPanel = false;
            yield return null;
            yield return null;
            yield return Shot("7-level-done-no-overlay");

            // A pit beside the levelled ground: the edge where the terrain hands over to dug ground.
            Demo.ShowPanel = false;
            Vector3 pit = _scene.World.PlotWorld(site.X0 + 3, site.Z0 + 3) + new Vector3(0.5f, 0f, 0.5f);
            for (int i = 0; i < 2; i++)
            {
                Say("pit: {0}", tool.ScriptedMine(new Vector3(pit.x, pit.y + 1.6f, pit.z), Vector3.down));
                yield return new WaitForFixedUpdate();
            }
            tool.ScriptedAim(eye, (pit - eye).normalized);
            yield return null;
            yield return null;
            yield return Shot("8-pit-beside");
        }

        /// <summary>One press on a slope makes a flat cell; pressing at its edge carries the same level on.</summary>
        IEnumerator Flattening()
        {
            TerraformTool tool = _scene.Tool;
            HeightGrid grid = _scene.Grid;
            int px, pz;
            if (!FindSlope(grid, out px, out pz)) { Say("no slope found to flatten"); yield break; }
            Vector3 centre = _scene.World.PlotWorld(px, pz), eye = centre + new Vector3(-1.6f, 3f, -1.6f);
            Look(eye, centre);
            Demo.ShowPanel = false;
            tool.ScriptedAim(eye, (centre - eye).normalized);
            yield return null;
            yield return null;
            yield return Shot("flat-1-before");
            Say("slope: this cell varies by {0:0.000} m underfoot", Varies(px, pz));

            int vx = tool.TargetVx, vz = tool.TargetVz, level = grid.GetRaw(vx, vz);
            var around = new int[9];
            for (int i = 0; i < 9; i++) around[i] = grid.GetRaw(vx - 1 + i % 3, vz - 1 + i / 3);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            string note = tool.ScriptedFlatten(eye, (centre - eye).normalized);
            Say("{0} ({1:0.0} ms)", note, watch.Elapsed.TotalMilliseconds);
            yield return new WaitForFixedUpdate();
            Check("the cell underfoot is flat after one press", Varies(vx, vz) < 0.01f);
            bool kept = true;
            for (int i = 0; i < 9; i++) kept &= around[i] == grid.GetRaw(vx - 1 + i % 3, vz - 1 + i / 3);
            Check("and no cell around it changed height", kept);
            tool.ScriptedAim(eye, (centre - eye).normalized);
            yield return null;
            yield return null;
            yield return Shot("flat-2-one-press");

            for (int i = 1; i <= 2; i++)
            {
                Vector3 next = _scene.World.PlotWorld(vx + i, vz);
                Vector3 from = next + new Vector3(-0.6f, 3f, -0.6f);
                Say("next cell: {0}", tool.ScriptedFlatten(from, (next - from).normalized));
                yield return new WaitForFixedUpdate();
                Check("the next cell is flat at the same height", Varies(vx + i, vz) < 0.01f && grid.GetRaw(vx + i, vz) == level);
            }
            Check("and the first still is", Varies(vx, vz) < 0.01f);
            Look(eye, _scene.World.PlotWorld(vx + 1, vz));
            _scene.ShowMarkers = false;
            yield return null;
            yield return null;
            yield return Shot("flat-3-three-cells");
        }

        /// <summary>How uneven the drawn cell round a plot is, by what a foot would land on.</summary>
        float Varies(int vx, int vz)
        {
            float low = float.MaxValue, high = float.MinValue;
            for (int j = -4; j <= 4; j++)
                for (int i = -4; i <= 4; i++)
                {
                    Vector3 p = _scene.World.PlotWorld(vx, vz) + new Vector3(i, 0f, j) * (0.12f * _scene.Grid.CellSize);
                    RaycastHit hit;
                    if (!_scene.TerrainView.ColliderAt(p.x, p.z).Raycast(new Ray(new Vector3(p.x, 3000f, p.z), Vector3.down), out hit, 6000f)) return float.MaxValue;
                    low = Mathf.Min(low, hit.point.y);
                    high = Mathf.Max(high, hit.point.y);
                }
            return high - low;
        }

        /// <summary>Hold the camera where the scripted player looks from, so the picture shows the work.</summary>
        void Look(Vector3 eye, Vector3 at)
        {
            _scene.HoldPlayer = true;
            if (_scene.Cam == null) return;
            _scene.Cam.transform.position = eye;
            _scene.Cam.transform.LookAt(at);
            _scene.Cam.fieldOfView = 75f;
        }

        void AimAt(TerraformTool tool, Vector3 eye, int vx, int vz, int direction)
        {
            tool.ScriptedTerraform(eye, (_scene.World.PlotWorld(vx, vz) - eye).normalized, direction);
        }

        // ---- veins --------------------------------------------------------------------------

        /// <summary>
        /// Open a short gallery along one vein of each ore, look at its walls with and without the
        /// ore view, then take one swing with the real pick and check it yields what the block held.
        /// </summary>
        IEnumerator Veins()
        {
            TerrainWorld world = _scene.World;
            TerraformTool tool = _scene.Tool;
            Demo.ShowPanel = true;
            tool.SetJob(TerraformTool.Job.Mine);

            var lamp = new GameObject("Shots Lamp").AddComponent<Light>();
            lamp.type = LightType.Point;
            lamp.range = 14f;
            lamp.intensity = 2f;

            for (byte ore = SpanMaterials.FirstOre; ore <= SpanMaterials.LastOre; ore++)
            {
                string name = SpanMaterials.Names[ore].ToLowerInvariant();
                int pick = -1;
                for (int i = 0; i < world.Deposits.Count && pick < 0; i++)
                    if (world.Deposits[i].Material == ore && world.Deposits[i].Depth > 1f) pick = i;
                if (pick < 0) { Say("no {0} vein deep enough to walk into", name); continue; }

                OreField.Found d = world.Deposits[pick];
                float sin = Mathf.Sin(d.Heading * Mathf.Deg2Rad), cos = Mathf.Cos(d.Heading * Mathf.Deg2Rad);
                Vector3 along = Mathf.Abs(sin) > Mathf.Abs(cos) ? new Vector3(Mathf.Sign(sin), 0f, 0f) : new Vector3(0f, 0f, Mathf.Sign(cos));
                Vector3 side = new Vector3(along.z, 0f, along.x);

                int cx = Mathf.FloorToInt((d.X - _scene.Grid.Origin.x) / world.CellSize), cz = Mathf.FloorToInt((d.Z - _scene.Grid.Origin.z) / world.CellSize);
                float floor = Mathf.Round(SpanGrid.ToMetres(world.Hybrid.RockHeadMm(cx, cz)) - d.Depth - 1f);
                var mouth = new Vector3(_scene.Grid.Origin.x + cx + 0.5f, floor, _scene.Grid.Origin.z + cz + 0.5f);

                // Two wide and two high, from the edge of the vein to four metres into it.
                for (int step = -4; step < 4; step++)
                    for (int wide = 0; wide < 2; wide++)
                        for (int high = 0; high < 2; high++)
                        {
                            DigResult dug = world.Mine(mouth + along * step + side * wide + Vector3.up * (high + 0.5f), 1f, 1f, false, false);
                            _scene.DugGround.SyncHoles(dug.TouchedBricks);
                        }
                _scene.DugGround.Flush();

                Vector3 eye = mouth - along * 3.8f + side * 0.5f + Vector3.up * 1.4f, face = mouth + along * 5f + side * 0.5f + Vector3.up * 0.8f;
                Look(eye, face);
                lamp.transform.position = eye + along;
                tool.ScriptedAim(eye, (face - eye).normalized);
                for (int i = 0; i < 3; i++) yield return null;
                Demo.ShowPanel = false;
                yield return Shot("v-" + name + "-walls");
                Demo.ShowPanel = true;

                _scene.ShowHeatmap = true;
                for (int i = 0; i < 3; i++) yield return null;
                Say("{0}: {1} ore blocks shown", name, _scene.Heatmap.Shown);
                Check("the ore view shows the vein", _scene.Heatmap.Shown > 10 && _scene.Heatmap.GetComponent<Renderer>().isVisible);
                yield return Shot("v-" + name + "-view");

                // One real swing at the end of the gallery, on a whole metre: two whole blocks.
                Vector3 stand = mouth + along * 2f + Vector3.up * 0.5f;
                int[] ground = Held(world, mouth + along * 4f), had = new int[SpanMaterials.Solids];
                for (int m = 0; m < had.Length; m++) had[m] = tool.Pack[m];
                yield return new WaitForFixedUpdate();
                var watch = System.Diagnostics.Stopwatch.StartNew();
                string note = tool.ScriptedMine(stand, along);
                Say("{0}: {1} in {2:0.0} ms", name, note, watch.Elapsed.TotalMilliseconds);

                int[] left = Held(world, mouth + along * 4f);
                bool same = true;
                int gained = 0;
                for (int m = 0; m < had.Length; m++) { same &= ground[m] - left[m] == tool.Pack[m] - had[m]; gained += tool.Pack[m] - had[m]; }
                Check("a swing gave the pack exactly what the ground lost", same && gained > 0);

                _scene.ShowHeatmap = false;
                yield return null;
            }
            Destroy(lamp.gameObject);
        }

        /// <summary>
        /// Jump from vein to vein as O does, let the player land, and dig at their feet from wherever
        /// they are really standing: the one path the other scripts skip, because they place the eye.
        /// </summary>
        IEnumerator VeinJumps()
        {
            TerraformTool tool = _scene.Tool;
            tool.SetJob(TerraformTool.Job.Mine);
            tool.BiteSizeIndex = 0;
            _scene.Rig.Hold = false;
            _scene.HoldPlayer = false;
            _scene.Cam.transform.localPosition = Vector3.zero;   // earlier scenes carried it off the player's head

            int swings = 0, none = 0;
            for (int jump = -1; jump < 8; jump++)
            {
                string where = jump < 0 ? "spawn" : _scene.Rig.GoToNextDeposit();
                for (int i = 0; i < 90; i++) yield return null;

                Transform player = _scene.Rig.Player.transform;
                int hits = 0;
                string first = null;
                for (int n = 0; n < 12; n++)
                {
                    Vector3 eye = _scene.Cam.transform.position;
                    Vector3 look = Quaternion.Euler(35f + (n % 4) * 12f, n * 30f, 0f) * Vector3.forward;
                    RaycastHit hit;
                    string struck = Physics.Raycast(new Ray(eye, look), out hit, 30f)
                        ? string.Format("{0} at {1:0.00} m, y {2:0.00}", hit.collider.name, hit.distance, hit.point.y) : "nothing";

                    int before = tool.Pack.Total();
                    string note = tool.ScriptedMine(eye, look);
                    swings++;
                    if (tool.Pack.Total() > before) hits++;
                    else { none++; if (first == null) first = note + "; ray struck " + struck; }
                    for (int i = 0; i < 5; i++) yield return null;
                }
                Vector3 p = player.position;
                Say("jump {0}: {1}/12 swings took ground; player {2} eye y {3:0.00} ground {4:0.00}; {5}{6}", jump, hits, p, _scene.Cam.transform.position.y,
                    _scene.World.GroundMetresAt(p.x, p.z), where, first == null ? "" : "\n     first miss: " + first);
            }
            Check("every swing after a jump takes ground", none == 0);
            _scene.Rig.Hold = true;
        }

        /// <summary>
        /// Mine as a player does, from inside a tunnel and from the grass, at whatever happens to be
        /// under the crosshair, and count the swings that did not take the ground being looked at.
        /// </summary>
        IEnumerator Swings()
        {
            TerrainWorld world = _scene.World;
            TerraformTool tool = _scene.Tool;
            tool.SetJob(TerraformTool.Job.Mine);
            var random = new System.Random(11);
            int px, pz;
            if (!FindSlope(_scene.Grid, out px, out pz)) yield break;

            int total = 0, missed = 0, slivers = 0;
            for (int bite = 0; bite < TerraformTool.BiteSizes.Length; bite++)
            {
                tool.BiteSizeIndex = bite;
                float size = TerraformTool.BiteSizes[bite];

                for (int round = 0; round < 2; round++)
                {
                    bool inside = round == 0;
                    Vector3 stand = world.PlotWorld(px + 12 + bite * 14, pz + round * 14) + new Vector3(0.5f, 0f, 0.5f);
                    if (inside)
                    {
                        // A room two metres square and high, well under the grass.
                        stand.y -= 6f;
                        for (int k = 0; k < 2; k++) for (int j = 0; j < 2; j++) for (int i = 0; i < 2; i++)
                            _scene.DugGround.SyncHoles(world.Mine(stand + new Vector3(i, k + 0.5f, j), 1f, 1f, false, false).TouchedBricks);
                        _scene.DugGround.Flush();
                        yield return new WaitForFixedUpdate();
                    }

                    Vector3 eye = stand + new Vector3(0.5f, 1.6f, 0.5f);
                    int swings = 0, none = 0, thin = 0, far = 0;
                    for (int n = 0; n < 60; n++)
                    {
                        float yaw = (float)random.NextDouble() * 360f, pitch = inside ? -30f + (float)random.NextDouble() * 90f : 25f + (float)random.NextDouble() * 60f;
                        Vector3 look = Quaternion.Euler(pitch, yaw, 0f) * Vector3.forward;

                        tool.ScriptedAim(eye, look);
                        if (!tool.HasTarget) { far++; continue; }
                        Vector3 aimed = tool.TargetInside;

                        int before = tool.Pack.Total();
                        string note = tool.ScriptedMine(eye, look);
                        int got = tool.Pack.Total() - before;
                        swings++;

                        float whole = (tool.SquareToCells ? 1f : size * size) * size * 40f;
                        if (got == 0) { none++; if (none <= 3) Say("  missed: bite {0} {1} yaw {2:0} pitch {3:0} aimed {4} [{5}]", size, inside ? "tunnel" : "grass", yaw, pitch, aimed, note); }
                        else if (got < whole * 0.25f) thin++;
                        yield return null;
                    }
                    Say("swings: bite {0} from the {1}: {2} swung, {3} got nothing, {4} got under a quarter, {5} out of reach", size, inside ? "tunnel" : "grass", swings, none, thin, far);
                    total += swings; missed += none; slivers += thin;
                }
            }
            tool.BiteSizeIndex = 0;
            Say("swings: {0} in all, {1} got nothing, {2} got under a quarter", total, missed, slivers);
            Check("every swing at ground within reach takes some", missed == 0);
        }

        /// <summary>Everything in the ground for a few metres around a point, by material.</summary>
        static int[] Held(TerrainWorld world, Vector3 at)
        {
            var units = new int[SpanMaterials.Solids];
            for (int z = -3; z <= 3; z++)
                for (int x = -3; x <= 3; x++)
                    for (int y = -8; y <= 8; y++)
                    {
                        BlockMix mix = world.BlockAt(at + new Vector3(x, y * 0.5f + 0.25f, z));
                        for (int m = 0; m < units.Length; m++) units[m] += mix[m];
                    }
            return units;
        }

        // ---- the level tool ---------------------------------------------------------------

        IEnumerator Levelling()
        {
            TerraformTool tool = _scene.Tool;
            HeightGrid grid = _scene.Grid;

            int cx, cz;
            if (!FindSlope(grid, out cx, out cz))
            {
                Say("no slope found to level");
                yield break;
            }

            tool.SetSurfaceTool(TerraformTool.SurfaceTool.Level);
            tool.BrushIndex = 3;   // a 7 x 7 m pad
            tool.StepIndex = 1;    // 0.1 m a click

            Vector3 centre = Ground(grid, cx, cz);

            // Within arm's length: the tool reaches five metres across the ground, so a scripted eye
            // further out than that aims at nothing.
            Vector3 eye = centre + new Vector3(-1.8f, 1.7f, -1.8f);
            Vector3 forward = (centre - eye).normalized;

            // Aim, lock the level, then aim again so the readout is against the locked height.
            Stand(eye);
            tool.ScriptedAim(eye, forward);
            tool.ToggleLevelLock();
            tool.ScriptedAim(eye, forward);
            yield return null;
            yield return null;

            if (!tool.HasTarget)
            {
                Say("nothing in reach from the scripted eye at {0}", eye);
                yield break;
            }

            TerrainWorld.LevelPlan before = tool.Plan;
            Say("level at {0:0.00} m, pad {1} x {1} m on a slope at cell ({2}, {3}): {4} of {5} corners level, cut {6:0.00} m, fill {7:0.00} m",
                tool.LevelMetres, tool.BrushCells, cx, cz, before.AtLevel, before.Vertices, before.CutMetres, before.FillMetres);

            yield return Shot("1-level-before");

            int clicks = 0, moved = 0;
            for (int i = 0; i < 120 && !tool.Plan.Level; i++)
            {
                tool.ScriptedTerraform(eye, forward, +1);
                moved += tool.LastMovedUnits;
                clicks++;

                if (i == 7) yield return Shot("2-level-partway");
                yield return null;
            }

            TerrainWorld.LevelPlan after = tool.Plan;
            Say("after {0} clicks: {1} of {2} corners level, cut {3:0.00} m, fill {4:0.00} m, {5} units of height moved in total",
                clicks, after.AtLevel, after.Vertices, after.CutMetres, after.FillMetres, moved);

            yield return Shot("3-level-done");

            Check("the pad reports itself level", after.Level);
            Check("every corner of it is at the level", after.AtLevel == after.Vertices);
            Check("it took several clicks rather than one", clicks > 3);
        }

        // ---- the sculpt brush -------------------------------------------------------------

        IEnumerator Brushing()
        {
            TerraformTool tool = _scene.Tool;
            HeightGrid grid = _scene.Grid;

            int cx, cz;
            if (!FindSlope(grid, out cx, out cz)) yield break;
            cx += 10;   // clear of the pad just levelled, but still inside the grid overlay's range

            tool.SetSurfaceTool(TerraformTool.SurfaceTool.Sculpt);
            tool.BrushIndex = 2;   // 5 x 5 m
            tool.StepIndex = 1;

            Vector3 centre = Ground(grid, cx, cz);
            Vector3 eye = centre + new Vector3(-1.8f, 1.7f, -1.8f);
            Vector3 forward = (centre - eye).normalized;

            Stand(eye);
            tool.ScriptedAim(eye, forward);
            yield return null;

            if (!tool.HasTarget) { Say("nothing in reach for the brush"); yield break; }

            int vx = tool.TargetVx, vz = tool.TargetVz;
            float before = grid.GetMetres(vx, vz);
            float neighbourBefore = grid.GetMetres(vx + 4, vz);

            int moved = 0;
            for (int i = 0; i < 5; i++)
            {
                tool.ScriptedTerraform(eye, forward, +1);
                moved += tool.LastMovedUnits;
                yield return null;
            }

            float after = grid.GetMetres(vx, vz);
            Say("brush {0} x {0} m, five clicks: centre {1:0.00} -> {2:0.00} m, {3} units moved, last click moved {4} units over {5} vertices",
                tool.BrushCells, before, after, moved, tool.LastMovedUnits, tool.BrushCells * tool.BrushCells);

            yield return Shot("4-brush");

            Check("five clicks of 0.1 m raised the centre half a metre", Mathf.Abs((after - before) - 0.5f) < 0.02f);
            Check("a click costs one step per vertex in the brush",
                  tool.LastMovedUnits == tool.BrushCells * tool.BrushCells * tool.StepUnits);
            Check("ground outside the brush is untouched", Mathf.Abs(grid.GetMetres(vx + 4, vz) - neighbourBefore) < 0.001f);
        }

        // ---- helpers ----------------------------------------------------------------------

        /// <summary>
        /// Stand the player where the scripted eye is looking from. The grid overlay is drawn around
        /// the player's head, not the camera, so a scripted run that moved only the camera would
        /// photograph ground with no grid on it -- which is the harness lying, not the tool.
        /// </summary>
        void Stand(Vector3 eye)
        {
            if (_scene.Rig != null && _scene.Rig.Player != null)
                _scene.Rig.Player.transform.position = new Vector3(eye.x, eye.y - 1.65f, eye.z);
        }

        /// <summary>
        /// A cell near the player's spawn with real fall across a pad's width: levelling flat ground
        /// would prove nothing, since every corner is already at the level.
        /// </summary>
        bool FindSlope(HeightGrid grid, out int cx, out int cz)
        {
            Vector3 spawn = _scene.Cam != null ? _scene.Cam.transform.position : _scene.Rig.transform.position;
            int sx = Mathf.Clamp(Mathf.RoundToInt((spawn.x - grid.Origin.x) / grid.CellSize), 8, grid.CellsX - 40);
            int sz = Mathf.Clamp(Mathf.RoundToInt((spawn.z - grid.Origin.z) / grid.CellSize), 8, grid.CellsZ - 40);

            for (int radius = 4; radius < 120; radius += 4)
            {
                for (int side = 0; side < 4; side++)
                {
                    int tx = sx + (side == 0 ? radius : side == 1 ? -radius : 0);
                    int tz = sz + (side == 2 ? radius : side == 3 ? -radius : 0);
                    if (tx < 8 || tz < 8 || tx > grid.CellsX - 40 || tz > grid.CellsZ - 40) continue;

                    float low = float.MaxValue, high = float.MinValue;
                    for (int j = -3; j <= 3; j++)
                        for (int i = -3; i <= 3; i++)
                        {
                            float h = grid.GetMetres(tx + i, tz + j);
                            low = Mathf.Min(low, h);
                            high = Mathf.Max(high, h);
                        }

                    float fall = high - low;
                    if (fall > 0.8f && fall < 4f) { cx = tx; cz = tz; return true; }
                }
            }

            cx = sx;
            cz = sz;
            return false;
        }

        static Vector3 Ground(HeightGrid grid, int cx, int cz)
        {
            return new Vector3(grid.Origin.x + cx * grid.CellSize,
                               grid.GetMetres(cx, cz),
                               grid.Origin.z + cz * grid.CellSize);
        }

        /// <summary>
        /// The frame as a player sees it, read back off the screen at the end of a frame so the
        /// panel and the on-ground numbers are in the picture -- both are drawn by IMGUI, which a
        /// camera rendered into a texture would miss. Written with our own encoder, because the
        /// project does not carry Unity's image conversion module.
        /// </summary>
        IEnumerator Shot(string name)
        {
            yield return new WaitForEndOfFrame();

            var shot = new Texture2D(Screen.width, Screen.height, TextureFormat.RGBA32, false);
            shot.ReadPixels(new Rect(0f, 0f, Screen.width, Screen.height), 0, 0);
            shot.Apply();

            string path = Path.Combine(_dir, name + ".png");
            File.WriteAllBytes(path, Terraform.View.Png.Encode(shot));
            Destroy(shot);

            Say("shot {0} ({1} x {2})", path, Screen.width, Screen.height);
        }

        void Check(string what, bool ok)
        {
            Say("{0} {1}", ok ? "PASS" : "FAIL", what);
        }

        static void Say(string format, params object[] args)
        {
            Debug.LogFormat("[SHOTS] " + format, args);
        }
    }
}
