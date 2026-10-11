using System.Collections;
using System.IO;
using UnityEngine;
using Terraform.Core;
using Terraform.Play;
using Terraform.Simulation;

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

        NativeHybridBootstrap _scene;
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
                _scene = FindFirstObjectByType<NativeHybridBootstrap>();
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

            yield return Levelling();
            yield return Brushing();

            Say("done, pictures in {0}", Path.GetFullPath(_dir));
            Application.Quit(0);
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
