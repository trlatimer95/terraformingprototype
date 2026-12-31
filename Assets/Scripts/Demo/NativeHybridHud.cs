using UnityEngine;
using Terraform.Core;
using Terraform.Span;
using Terraform.Simulation;

namespace Terraform.Play
{
    /// <summary>
    /// Readout for the native-surface hybrid.
    ///
    /// Two figures matter here that did not in the other scene. The seam number is measured
    /// against the heightfield rather than against a mesh of our own, and pixel error is on
    /// the panel because it is the one setting that can break the seam without any edit at
    /// all -- raising it simplifies the terrain and leaves the ceded patches alone.
    /// </summary>
    public sealed class NativeHybridHud : MonoBehaviour
    {
        public DiggableTerrain Scene;

        GUIStyle _panel;
        GUIStyle _label;
        Texture2D _backing;
        float _fps;

        /// <summary>How far around the crosshair heights are written, in metres.</summary>
        const float LabelRange = 14f;

        const float PanelWidth = 540f;
        const float PanelHeight = 512f;
        const float Pad = 12f;

        static readonly Color LabelPlain = new Color(1f, 1f, 0.94f, 0.95f);

        void Update()
        {
            _fps = Mathf.Lerp(_fps, 1f / Mathf.Max(Time.unscaledDeltaTime, 0.0001f), 0.1f);
        }

        void OnGUI()
        {
            if (Scene == null || Scene.World == null || Scene.TerrainView == null) return;

            if (_panel == null)
            {
                _panel = new GUIStyle(GUI.skin.label) { fontSize = 14, richText = true };
                _panel.normal.textColor = new Color(0.94f, 0.95f, 0.97f);
            }

            if (_backing == null)
            {
                _backing = new Texture2D(1, 1);
                _backing.SetPixel(0, 0, new Color(0.07f, 0.09f, 0.12f, 0.96f));
                _backing.Apply();
                _backing.hideFlags = HideFlags.HideAndDontSave;
            }

            if (Scene.SaveTrouble != null)
            {
                var line = new Rect(0f, Screen.height * 0.3f, Screen.width, 60f);
                GUI.color = new Color(1f, 0.45f, 0.35f);
                GUI.Label(line, "<b>" + Scene.SaveTrouble + "</b>", new GUIStyle(_panel) { alignment = TextAnchor.MiddleCenter, fontSize = 18, wordWrap = true });
                GUI.color = Color.white;
            }

            if (!Demo.ShowPanel)
            {
                // The overlays are separate toggles: hiding the readout should not also hide
                // the grid somebody is using to judge whether ground is level.
                DrawControls();
                DrawHeights();
                DrawCrosshair();
                return;
            }

            GUI.DrawTexture(new Rect(10, 10, PanelWidth, PanelHeight), _backing);
            GUILayout.BeginArea(new Rect(10 + Pad, 10 + Pad,
                                         PanelWidth - Pad * 2f, PanelHeight - Pad * 2f));

            GUILayout.Label(string.Format("<b>Native hybrid</b>   Unity Terrain + tunnels   {0:0} fps", _fps), _panel);

            if (Demo.Online != null) GUILayout.Label("Online      " + Demo.Online.Status, _panel);

            GUILayout.Label(Scene.Tool.Doing == TerraformTool.Job.Terraform
                ? "Doing       <b>" + (Scene.World.Shovels ? "shovelling</b> - one click, one shovel" : "terraforming</b> - vertex heightfield, no vertical faces") + "   [M]"
                : "Doing       <b>mining</b> - spans underneath   [M]", _panel);

            GUILayout.Space(4);

            if (Scene.Tool.Doing == TerraformTool.Job.Terraform && Scene.World.Shovels)
            {
                DrawShovel();
            }
            else if (Scene.Tool.Doing == TerraformTool.Job.Terraform)
            {
                bool levelling = Scene.Tool.Tool == TerraformTool.SurfaceTool.Level;

                GUILayout.Label(levelling
                    ? "Tool        <b>level</b> - takes the pad a step toward one height   [1 sculpt  2 level]"
                    : "Tool        <b>sculpt</b> - moves the brush by one step, keeping its shape   [1 sculpt  2 level]", _panel);

                GUILayout.Label(string.Format(
                    levelling ? "Pad         <b>{0} x {0} m</b>   [wheel]       step <b>{1:0.##} m</b> per click       <b>LMB</b> level"
                              : "Brush       <b>{0} x {0} m</b>   [wheel]       step <b>{1:0.##} m</b> per click       <b>LMB</b> raise  <b>RMB</b> lower",
                    Scene.Tool.BrushCells, Scene.Tool.StepUnits * HeightGrid.MetresPerUnit), _panel);

                if (levelling)
                {
                    TerrainWorld.LevelPlan plan = Scene.Tool.Plan;

                    GUILayout.Label(string.Format("Level       <b>{0:0.00} m</b>   {1}   [R {2}]",
                        Scene.Tool.LevelMetres,
                        Scene.Tool.LevelLocked ? "<b>locked</b> - every pad aims here" : "follows your aim",
                        Scene.Tool.LevelLocked ? "release" : "lock"), _panel);

                    GUILayout.Label(plan.Level
                        ? string.Format("Flat        <b>all {0} corners</b> of this pad are level", plan.Vertices)
                        : string.Format("Flat        <b>{0} of {1}</b> corners level   cut <b>{2:0.00} m</b>   fill <b>{3:0.00} m</b> to go",
                                        plan.AtLevel, plan.Vertices, plan.CutMetres, plan.FillMetres), _panel);
                }

                GUILayout.Label(string.Format(
                    "Moved       <b>{0:0.00} m</b> of height last click ({1} steps)   <b>{2:0.000} m^3</b> net   max step {3:0.#} m",
                    Scene.Tool.LastMovedUnits * HeightGrid.MetresPerUnit, Scene.Tool.LastMovedUnits,
                    Scene.Tool.CutFill, Scene.World.MaxStepUnits * HeightGrid.MetresPerUnit), _panel);

                GUILayout.Label(string.Format(
                    "Aiming at   vertex <b>{0}, {1}</b> at <b>{2:0.###} m</b>   max slope {3:0.#} : 1",
                    Scene.Tool.TargetVx, Scene.Tool.TargetVz, Scene.Tool.TargetVertexHeight, Scene.World.MaxSlope), _panel);
            }
            else
            {
                GUILayout.Label(string.Format("Bite        <b>{0:0.###} m</b> cube   [- / =]        <b>LMB</b> to mine",
                    Scene.Tool.BiteSize), _panel);

                GUILayout.Label(Scene.Tool.Selective
                    ? "Mining      <b>selective</b> - only the layer aimed at   [T]"
                    : "Mining      <b>everything</b> in the bite   [T]", _panel);

                GUILayout.Label(string.Format(
                    "Column      <b>{0:0.###} m</b>   [C]        rock {1}   [V]",
                    Scene.ColumnSize,
                    SpanMeshBuilder.Smooth ? "<b>smoothed</b>" : "<b>exact</b> - true cubes"), _panel);

                if (Demo.Online == null) GUILayout.Label("This block  " + (Scene.Tool.HasTarget
                    ? "<b>" + Scene.World.BlockAt(Scene.Tool.TargetInside).Describe(true) + "</b>"
                    : "<i>nothing within reach</i>") + (Scene.ShowHeatmap ? "   [B hide ore]" : "   [B show ore]"), _panel);

                GUILayout.Label("Carrying    <b>" + Scene.Tool.Pack + "</b>", _panel);

                string nearest = Scene.World.NearestOreReport(Scene.Rig.Player.transform.position);
                if (!string.IsNullOrEmpty(nearest) && Demo.Online == null)
                    GUILayout.Label("Nearest     <b>" + nearest + "</b>", _panel);

                string ground = Scene.Tool.GroundReport();
                if (!string.IsNullOrEmpty(ground))
                    GUILayout.Label("Ground      <b>" + ground + "</b>", _panel);

                GUILayout.Label(Scene.Tool.SquareToCells
                    ? string.Format("Footprint   <b>{0:0.#} m cell</b> across, {1:0.###} m deep   [K]",
                                    Scene.CellSize, Scene.Tool.BiteSize)
                    : string.Format("Footprint   <b>{0:0.###} m</b> cube - can leave part of a cell standing   [K]",
                                    Scene.Tool.BiteSize), _panel);
            }

            GUILayout.Label(Scene.Tool.HasTarget
                ? string.Format("Cell        <b>{0}, {1}</b> at {2:0.0} m{3}",
                    Scene.Tool.TargetCx, Scene.Tool.TargetCz,
                    Scene.World.InteractionHeight(Scene.Tool.TargetCx, Scene.Tool.TargetCz),
                    Scene.World.InteractionCeded(Scene.Tool.TargetCx, Scene.Tool.TargetCz) ? "   <b>ceded to spans</b>" : "")
                : "Cell        <i>nothing within reach</i>", _panel);

            GUILayout.Space(6);

            GUILayout.Label(string.Format(
                "Terrain     holes <b>{0}</b>   pixel error <b>{1:0}</b>   [ / ]   holes render {2}",
                Scene.TerrainView.HoleCount, Scene.TerrainView.PixelError,
                Scene.TerrainView.HolesRenderable ? "yes" : "<b>NO - collision only</b>"), _panel);

            GUILayout.Label(string.Format(
                "Ceded       <b>{0}</b> bricks    columns stored <b>{1:n0}</b> of {2:n0}",
                Scene.World.Hybrid.CededBricks, Scene.World.Hybrid.MaterialisedColumns,
                Scene.World.Hybrid.Spans.ColumnsX * Scene.World.Hybrid.Spans.ColumnsZ), _panel);

            GUILayout.Label(string.Format(
                "Seam        worst departure <b>{0:0.000000} m</b> from the heightfield",
                Scene.World.SeamError), _panel);

            GUILayout.Space(6);

            GUILayout.Label(string.Format(
                "Last edit   spans <b>{0:0.00} ms</b> + cook <b>{1:0.00} ms</b> over {2} brick{3}",
                Scene.DugGround.BuildMs, Scene.DugGround.CookMs, Scene.DugGround.EditBricks, Scene.DugGround.EditBricks == 1 ? "" : "s"), _panel);

            GUILayout.Label(string.Format(
                "            terrain sync <b>{0:0.00} ms</b>   {1:n0} tris underground",
                Scene.Tool.SurfaceMs, Scene.DugGround.Triangles), _panel);

            if (!string.IsNullOrEmpty(Scene.Tool.Note))
                GUILayout.Label("            <b>" + Scene.Tool.Note + "</b>", _panel);

            GUILayout.Space(4);

            GUILayout.Label(string.Format("Heights     <b>{0}</b>   [Tab]        markers <b>{1}</b>   [G]",
                Demo.ShowHeights ? "shown" : "hidden",
                Scene.ShowMarkers ? "shown" : "hidden"), _panel);

            if (Demo.Online == null) GUILayout.Label(string.Format("View        <b>{0}</b>   [H] next   [L] sky   [Z] undo",
                Scene.Rig.ViewName), _panel);

            GUILayout.EndArea();

            DrawControls();
            DrawHeights();
            DrawCrosshair();
        }

        /// <summary>The shovel's readout: everything in whole shovels, which is what a click costs.</summary>
        void DrawShovel()
        {
            TerraformTool tool = Scene.Tool;
            float shovel = Mathf.Max(1, Scene.World.Settings.ShovelUnits);
            bool levelling = tool.Tool == TerraformTool.SurfaceTool.Level;

            GUILayout.Label(levelling
                ? "Tool        <b>level</b> - one shovel a click, worst plot first   [1 dig  2 level]"
                : "Tool        <b>dig</b>   <b>LMB</b> dig   <b>RMB</b> drop   [1 dig  2 level]", _panel);

            if (levelling)
            {
                SitePlan plan = tool.Site;
                GUILayout.Label(string.Format("Area        <b>{0} x {0}</b> plots   [wheel]        level <b>{1:0.00} m</b>   {2}   [R {3}]",
                    tool.BrushCells, tool.LevelMetres,
                    tool.LevelLocked ? "<b>locked here</b>" : "follows your aim",
                    tool.LevelLocked ? "release" : "lock"), _panel);

                GUILayout.Label(plan.Level
                    ? string.Format("Level       <b>all {0} plots</b> are level", plan.Plots)
                    : string.Format("Level       <b>{0} of {1}</b> plots   dig <b>{2}</b> and fill <b>{3}</b> shovels to go",
                                    plan.AtLevel, plan.Plots, plan.CutShovels, plan.FillShovels), _panel);
            }

            GUILayout.Label(string.Format("Carrying    <b>{0}</b>   a shovel is {1} units, {2:0.##} m^3",
                tool.Pack, shovel * GroundBlocks.UnitsPerHeightUnit, Scene.World.ShovelVolume), _panel);

            GUILayout.Label(tool.HasTarget
                ? string.Format("Aiming at   plot <b>{0}, {1}</b> at <b>{2:0.00} m</b>", tool.TargetVx, tool.TargetVz, tool.TargetVertexHeight)
                : "Aiming at   <i>nothing within reach</i>", _panel);
        }

        GUIStyle _bar;

        /// <summary>
        /// One line of keys along the bottom.
        ///
        /// Shown in both states, and deliberately not a copy of the panel: it lists what can
        /// be PRESSED, where the panel reports what is true. Mixing the two is how a readout
        /// grows until nobody reads it.
        ///
        /// Context-sensitive, because half these keys do nothing in the other mode and a list
        /// of inapplicable controls is worse than a shorter one.
        /// </summary>
        void DrawControls()
        {
            if (_bar == null)
            {
                _bar = new GUIStyle(GUI.skin.label)
                {
                    fontSize = 12,
                    richText = true,
                    alignment = TextAnchor.MiddleCenter
                };

                _bar.normal.textColor = new Color(0.86f, 0.89f, 0.93f);
            }

            string keys = Scene.Tool.Doing == TerraformTool.Job.Terraform && Scene.World.Shovels
                ? (Scene.Tool.Tool == TerraformTool.SurfaceTool.Level
                    ? "<b>LMB</b> level one shovel   <b>1</b> dig   <b>2</b> level   <b>wheel</b> area   <b>R</b> lock area   "
                    : "<b>LMB</b> dig   <b>RMB</b> drop   <b>1</b> dig   <b>2</b> level   ") +
                  "<b>F</b> flatten cell   " + (Demo.Online == null ? "<b>Z</b> undo   " : "") + "<b>Tab</b> heights   <b>G</b> grid   <b>M</b> mine"
                : Demo.Online != null
                ? "<b>LMB</b> dig   <b>T</b> selective   <b>-/=</b> bite   <b>O</b> next vein   <b>M</b> shovel"
                : Scene.Tool.Doing == TerraformTool.Job.Terraform
                ? "<b>LMB</b> raise   <b>RMB</b> lower   <b>1</b> sculpt   <b>2</b> level   <b>wheel</b> size   <b>R</b> lock level   <b>F</b> flatten   " +
                  "<b>Z</b> undo   <b>Tab</b> heights   <b>G</b> grid   <b>M</b> mine"
                : "<b>LMB</b> dig   <b>T</b> selective   <b>-/=</b> bite   <b>C</b> column   " +
                  "<b>V</b> rock   <b>K</b> footprint   <b>B</b> show ore   <b>O</b> next vein   <b>M</b> terraform";

            keys += (Demo.Online == null ? "   <b>H</b> view" : "") + "   <b>L</b> sky   <b>[ ]</b> LOD   <b>F1</b> panel";

            const float height = 26f;
            var strip = new Rect(0f, Screen.height - height, Screen.width, height);

            GUI.DrawTexture(strip, _backing);
            GUI.Label(strip, keys, _bar);
        }

        /// <summary>
        /// Heights on the vertices, which is where the work happens.
        ///
        /// No yellow: a flattened cell is not a distinct state in a heightfield -- shared
        /// vertices make level ground just ground that happens to be level -- so there is
        /// nothing to colour differently.
        /// </summary>
        void DrawHeights()
        {
            if (!Demo.ShowHeights || Event.current.type != EventType.Repaint) return;
            if (Scene.Tool.Doing != TerraformTool.Job.Terraform) return;

            Camera cam = Scene.Cam;
            HeightGrid g = Scene.Grid;
            if (cam == null || g == null) return;

            if (_label == null) _label = HudLabels.MakeStyle();

            // Around the crosshair, not the feet: the numbers belong to the spot being worked on,
            // and a tight radius keeps them readable instead of papering the hillside.
            if (!Scene.Tool.HasTarget) return;

            Vector3 eye = g.VertexWorld(Scene.Tool.TargetVx, Scene.Tool.TargetVz);
            int px = Scene.Tool.TargetVx, pz = Scene.Tool.TargetVz;

            int range = Mathf.CeilToInt(LabelRange / g.CellSize);
            float rangeSq = LabelRange * LabelRange;

            Color previous = GUI.color;

            for (int vz = pz - range; vz <= pz + range; vz++)
            {
                for (int vx = px - range; vx <= px + range; vx++)
                {
                    if (!g.InBounds(vx, vz)) continue;

                    Vector3 world = Scene.World.PlotWorld(vx, vz);
                    float dx = world.x - eye.x, dz = world.z - eye.z;
                    if (dx * dx + dz * dz > rangeSq) continue;

                    Vector3 screen = cam.WorldToScreenPoint(world);
                    if (screen.z <= 0.5f) continue;

                    if (!InSight(cam.transform.position, world)) continue;

                    // The same ramp the grid is shaded with, so a number and the line under it
                    // never disagree about whether that point is level.
                    Color tint = Scene.Markers != null
                        ? Scene.Markers.ColourFor((g.GetRaw(vx, vz) - Scene.Tool.FocusRaw) * HeightGrid.MetresPerUnit, 1f)
                        : LabelPlain;

                    var where = new Rect(screen.x - 26f, Screen.height - screen.y - 9f, 52f, 18f);

                    // Not through the panel: a number sitting on top of the readout makes both
                    // unreadable, and the panel is the thing being read.
                    if (Demo.ShowPanel && where.Overlaps(new Rect(10f, 10f, PanelWidth, PanelHeight))) continue;

                    HudLabels.Draw(where, VertexLabel(g, vx, vz), tint, _label);
                }
            }

            GUI.color = previous;
        }

        /// <summary>
        /// Whether nothing stands between the eye and a number. They are painted over the finished picture, so
        /// unlike the grid lines they would otherwise show through a hill. Looked for a little above the ground,
        /// or the ground a number lies on would hide it.
        /// </summary>
        static bool InSight(Vector3 eye, Vector3 ground)
        {
            return !Physics.Linecast(eye, ground + Vector3.up * 0.15f, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);
        }

        /// <summary>
        /// How far this point stands from the spot in focus, in centimetres: the question a player
        /// is actually asking of the ground, and one that reads at a glance where comparing two
        /// absolute heights does not. A point level with the focus says "0".
        /// </summary>
        string VertexLabel(HeightGrid g, int vx, int vz)
        {
            int units = g.GetRaw(vx, vz) - Scene.Tool.FocusRaw;
            if (units == 0) return "0";

            int centimetres = Mathf.RoundToInt(units * HeightGrid.MetresPerUnit * 100f);
            return centimetres > 0 ? "+" + centimetres : centimetres.ToString();
        }

        void OnDestroy()
        {
            if (_backing != null) DestroyImmediate(_backing);
        }

        static void DrawCrosshair()
        {
            float cx = Screen.width * 0.5f;
            float cy = Screen.height * 0.5f;

            GUI.color = new Color(1f, 1f, 1f, 0.75f);
            GUI.DrawTexture(new Rect(cx - 6f, cy - 1f, 12f, 2f), Texture2D.whiteTexture);
            GUI.DrawTexture(new Rect(cx - 1f, cy - 6f, 2f, 12f), Texture2D.whiteTexture);
            GUI.color = Color.white;
        }
    }
}
