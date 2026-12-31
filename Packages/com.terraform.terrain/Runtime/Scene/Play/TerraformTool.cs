using System.Collections.Generic;
using UnityEngine;
using Terraform.Core;
using Terraform.Simulation;
using Terraform.View;

namespace Terraform.Play
{
    /// <summary>
    /// The player's tool: what they are aiming at, and turning a click into an edit.
    ///
    /// It holds no ground of its own. It asks the world for an edit and tells the surface and the
    /// dug-ground renderer what changed; the same edits can be scripted from a given eye for
    /// headless runs, where there is no one to aim.
    /// </summary>
    public sealed class TerraformTool : MonoBehaviour
    {
        public enum Job { Terraform, Mine }
        public enum SurfaceTool { Sculpt, Level }

        public static readonly float[] BiteSizes = { 1f, 0.5f, 0.25f };
        public static readonly int[] StepChoices = { 1, 2, 5, 10, 20 };

        /// <summary>
        /// How wide the surface tools work, in cells. Sculpt moves that square of vertices by one
        /// step each; level takes a pad of that many cells. One is the single vertex the sculpt tool
        /// has always moved, so the old behaviour is still the first notch.
        /// </summary>
        public static readonly int[] BrushSizes = { 1, 3, 5, 7, 9, 11 };

        public float Reach = 5f;

        /// <summary>One click is one shovel at one plot, on the smooth surface.</summary>
        public bool Shovels { get { return _world != null && _world.Shovels; } }

        /// <summary>
        /// Soil in hand, in height units of one plot: what digging gave less what dropping spent.
        /// Counted, not enforced, until there is an inventory for it to come from.
        /// </summary>
        public int SoilUnits { get; private set; }

        /// <summary>What digging and mining have brought in, less what has been dropped.</summary>
        public IMaterialStore Pack = new MaterialPack();

        /// <summary>The ground just inside the surface aimed at, for reading what is in it.</summary>
        public Vector3 TargetInside { get; private set; }

        /// <summary>Counts every edit that changed the ground, so a view of it knows when it is stale.</summary>
        public int Edits { get; private set; }

        /// <summary>What the level site still needs. Refreshed by Aim.</summary>
        public SitePlan Site { get; private set; }

        public Job Doing { get; private set; }
        public SurfaceTool Tool { get; private set; }

        [System.NonSerialized] public int BiteSizeIndex = 0;
        [System.NonSerialized] public int StepIndex = 1;
        [System.NonSerialized] public int BrushIndex = 0;

        /// <summary>Take only the material aimed at, rather than everything in the bite.</summary>
        [System.NonSerialized] public bool Selective;

        /// <summary>
        /// Take the whole cell across, however deep the bite. A terrain hole is a whole cell, so
        /// anything smaller leaves ground standing that something else has to draw.
        /// </summary>
        [System.NonSerialized] public bool SquareToCells = true;

        public float BiteSize { get { return BiteSizes[Mathf.Clamp(BiteSizeIndex, 0, BiteSizes.Length - 1)]; } }
        public int StepUnits { get { return StepChoices[Mathf.Clamp(StepIndex, 0, StepChoices.Length - 1)]; } }
        public int BrushCells { get { return BrushSizes[Mathf.Clamp(BrushIndex, 0, BrushSizes.Length - 1)]; } }

        /// <summary>Vertices either side of the one aimed at, for the sculpt brush.</summary>
        public int BrushRadius { get { return (BrushCells - 1) / 2; } }

        // ---- readouts ----
        public string Note { get; private set; }
        public float LastVolume { get; private set; }
        public float CutFill { get; private set; }
        public float SurfaceMs { get; private set; }

        /// <summary>What the last click actually moved, in height units. The exact figure a player is charged.</summary>
        public int LastMovedUnits { get; private set; }
        public int LastNetUnits { get; private set; }

        /// <summary>The level the pad is working toward, and whether it was locked rather than aimed at.</summary>
        public bool LevelLocked { get; private set; }
        public ushort LevelRaw { get; private set; }
        public float LevelMetres { get { return HeightGrid.ToMetres(LevelRaw); } }

        /// <summary>
        /// The height the grid and the numbers are measured against: a locked level if there is one,
        /// otherwise the ground under the crosshair. Differences from the spot in focus are what a
        /// player is actually judging, whichever tool is in hand.
        /// </summary>
        public ushort FocusRaw
        {
            get
            {
                if (LevelLocked) return LevelRaw;
                return _world != null && HasTarget ? _world.Grid.GetRaw(TargetVx, TargetVz) : (ushort)0;
            }
        }

        public float FocusMetres { get { return HeightGrid.ToMetres(FocusRaw); } }

        /// <summary>How much of the pad under the crosshair is already level. Refreshed by Aim.</summary>
        public TerrainWorld.LevelPlan Plan { get; private set; }

        /// <summary>
        /// Set when a server owns the ground: a click becomes a request, and nothing changes here until
        /// the server says it has. The number is filled in by whoever sends it.
        /// </summary>
        public System.Action<DigRequest> Ask;
        public bool Online { get { return Ask != null; } }

        /// <summary>The server's answer to a click.</summary>
        public void Answered(DigReply reply, int[] pack)
        {
            int before = Pack.Total();
            Pack.Set(pack);
            Note = !string.IsNullOrEmpty(reply.Reason) ? reply.Reason
                 : (Pack.Total() >= before ? "got " : "dropped ") + reply.Material;
        }

        /// <summary>The ground was changed by the server, so anything counted from it is stale.</summary>
        public void GroundChanged() { Edits++; }

        /// <summary>A click, for scripted runs that aim by turning the player.</summary>
        public void Click(int direction)
        {
            Aim();
            if (Doing == Job.Terraform) Terraform(direction); else Mine();
        }

        public bool HasTarget { get; private set; }
        public int TargetCx { get; private set; }
        public int TargetCz { get; private set; }
        public int TargetVx { get; private set; }
        public int TargetVz { get; private set; }

        public float TargetVertexHeight { get { return _world == null ? 0f : _world.Grid.GetMetres(TargetVx, TargetVz); } }

        TerrainWorld _world;
        TiledTerrainView _surface;
        DugGroundRenderer _dug;
        Camera _cam;

        /// <summary>Choose sculpt or flatten without a key press, for scripted runs.</summary>
        public void SetSurfaceTool(SurfaceTool tool) { Tool = tool; }

        /// <summary>Show a message on the readout, for things done outside the tool.</summary>
        public void SetNote(string note) { Note = note; }

        public void Initialise(TerrainWorld world, TiledTerrainView surface, DugGroundRenderer dug, Camera cam)
        {
            _world = world;
            _surface = surface;
            _dug = dug;
            _cam = cam;
        }

        /// <summary>This frame's tool keys and clicks. Called by the scene, which decides when input applies.</summary>
        public void HandleInput()
        {
            if (InputCompat.ToggleModelPressed) Doing = Doing == Job.Terraform ? Job.Mine : Job.Terraform;
            if (InputCompat.ToggleSurfacePressed) Selective = !Selective;
            if (InputCompat.Tool1Pressed) Tool = SurfaceTool.Sculpt;
            if (InputCompat.Tool2Pressed) Tool = SurfaceTool.Level;
            if (InputCompat.LevelLockPressed) ToggleLevelLock();

            // One size control, meaning whatever the current job works in: how wide the surface
            // tools reach, or how big a bite the pick takes.
            int sizeStep = (InputCompat.BrushUpPressed ? 1 : 0) - (InputCompat.BrushDownPressed ? 1 : 0)
                         + (int)Mathf.Sign(InputCompat.Scroll) * (Mathf.Abs(InputCompat.Scroll) > 0.01f ? 1 : 0);

            if (sizeStep != 0)
            {
                if (Doing == Job.Terraform) BrushIndex = Mathf.Clamp(BrushIndex + sizeStep, 0, BrushSizes.Length - 1);
                else BiteSizeIndex = Mathf.Clamp(BiteSizeIndex + sizeStep, 0, BiteSizes.Length - 1);
            }
            if (InputCompat.SquarePressed && !Online) SquareToCells = !SquareToCells;

            if (InputCompat.UndoPressed) Undo();

            Aim();

            if (Doing == Job.Terraform)
            {
                // A shovel digs with the button that hits things and drops with the other, as the
                // Digger demo had it. The older tool raised with the left button and still does.
                int left = Shovels ? -1 : +1;
                if (InputCompat.LeftPressed) Terraform(left);
                if (InputCompat.RightPressed) Terraform(-left);
                if (InputCompat.FlattenPressed) Flatten();
            }
            else if (InputCompat.LeftPressed) Mine();
        }

        // ---- scripted actions ---------------------------------------------------------------

        /// <summary>Look from a given eye without clicking, so a scripted run can frame a shot.</summary>
        public void ScriptedAim(Vector3 eye, Vector3 forward)
        {
            AimFrom(eye, forward);
        }

        /// <summary>Take up the shovel or the pick, as M does.</summary>
        public void SetJob(Job job) { Doing = job; }

        /// <summary>Terraform as a click would, aimed from a given eye. Returns the note the HUD would show.</summary>
        public string ScriptedTerraform(Vector3 eye, Vector3 forward, int direction)
        {
            From(eye, forward, () => Terraform(direction));
            return Note;
        }

        /// <summary>Flatten as the key would, aimed from a given eye. Returns the note the HUD would show.</summary>
        public string ScriptedFlatten(Vector3 eye, Vector3 forward)
        {
            From(eye, forward, Flatten);
            return Note;
        }

        /// <summary>Mine as a click would, aimed from a given eye. Returns the HUD note.</summary>
        public string ScriptedMine(Vector3 eye, Vector3 forward)
        {
            From(eye, forward, Mine);
            return Note;
        }

        /// <summary>The camera is only borrowed: a game's own player would not put it back.</summary>
        void From(Vector3 eye, Vector3 forward, System.Action act)
        {
            if (_cam == null) return;
            Vector3 at = _cam.transform.position;
            Quaternion facing = _cam.transform.rotation;
            AimFrom(eye, forward);
            act();
            _cam.transform.SetPositionAndRotation(at, facing);
        }

        void AimFrom(Vector3 eye, Vector3 forward)
        {
            if (_cam == null) return;
            _cam.transform.SetPositionAndRotation(eye, Quaternion.LookRotation(forward));
            Aim();
        }

        // ---- aiming ---------------------------------------------------------------------------

        public void Aim()
        {
            HasTarget = false;
            if (_cam == null) return;

            RaycastHit hit;
            var ray = new Ray(_cam.transform.position, _cam.transform.forward);
            if (!CastWithinReach(ray, out hit)) return;

            int cx, cz;
            if (!_world.InteractionCellAt(hit.point, out cx, out cz)) return;

            int vx, vz;
            if (!_world.Grid.WorldToNearestVertex(hit.point, out vx, out vz)) return;

            HasTarget = true;
            TargetInside = SolidAt(hit, ray.direction);
            TargetCx = cx;
            TargetCz = cz;
            TargetVx = vx;
            TargetVz = vz;

            // What the pad under the crosshair still needs, for the readout and the grid overlay.
            // Unlocked the level follows the aim, so this answers "is the ground I am looking at
            // flat?" rather than "has it reached some other height?".
            if (Tool == SurfaceTool.Level)
            {
                if (!LevelLocked) LevelRaw = _world.Grid.GetRaw(vx, vz);

                if (Shovels)
                {
                    Site = _world.PlanSite(CurrentSite);
                    return;
                }

                int cx0, cz0, cells;
                LevelPad(out cx0, out cz0, out cells);
                Plan = _world.PlanLevel(cx0, cz0, cells, cells, LevelRaw);
            }
        }

        /// <summary>
        /// Reach is how far across the ground from where you stand, not how far along the line of sight.
        /// Measured along the ray, the eye's own height used up most of it: ground falling away downhill
        /// was out of reach a vertex or two out, while a slope rising in front could be reached four away.
        /// Up and down are limited separately, so a cliff edge does not reach the valley floor.
        ///
        /// A hair-thin sphere backs the ray up, because a ray running exactly along the line where two
        /// terrain tiles meet passes between them and hits neither -- which is what a player standing on
        /// a seam and looking along it aims with. The ray is tried first, so ordinary aim is exact.
        /// </summary>
        bool CastWithinReach(Ray ray, out RaycastHit hit)
        {
            // The player's own capsule is on the Ignore Raycast layer, which these leave out by default.
            float range = Reach * 3f;
            if (!Physics.Raycast(ray, out hit, range) && !Physics.SphereCast(ray, SeamTolerance, out hit, range)) return false;

            Vector3 offset = hit.point - ray.origin;
            float across = new Vector2(offset.x, offset.z).magnitude;
            return across <= Reach && offset.y >= -(Reach + 2f) && offset.y <= Reach;
        }

        /// <summary>
        /// The first real ground behind what was hit, which is what a swing takes.
        ///
        /// Not the hit point itself: dug floors and ceilings are drawn smoothed, so what is hit can be
        /// a hand's width off the ground it stands for. And not a fixed distance past it: near a
        /// corner that lands in the next cell over, which may already be dug.
        /// </summary>
        Vector3 SolidAt(RaycastHit hit, Vector3 direction)
        {
            const float step = 0.02f, furthest = 1f;
            Vector3 first = hit.point + direction * step;
            // Collision is stored a little coarser than the ground, and a server is asked about the ground.
            if (_surface.OwnsCollider(hit.collider) && (!Online || _world.SolidAt(first))) return first;

            for (float t = step; t <= furthest; t += step)
            {
                Vector3 p = hit.point + direction * t;
                if (_world.SolidAt(p)) return p;
            }
            return first;
        }

        /// <summary>Two centimetres: wide enough to catch a seam, too thin to shift where anyone is aiming.</summary>
        const float SeamTolerance = 0.02f;

        public string GroundReport()
        {
            return HasTarget ? _world.GroundReport(TargetCx, TargetCz) : null;
        }

        // ---- edits ------------------------------------------------------------------------------

        /// <summary>
        /// Lock the level the pad works toward, or let go of it. Locked, every pad aims at the same
        /// height however the ground under the crosshair rises and falls, which is how a player
        /// levels a site larger than one pad without it stepping down the slope.
        /// </summary>
        public void ToggleLevelLock()
        {
            if (LevelLocked) { LevelLocked = false; return; }
            if (!HasTarget) { Note = "aim at the ground to lock a level"; return; }

            LevelRaw = _world.Grid.GetRaw(TargetVx, TargetVz);
            LevelLocked = true;
            _siteVx = TargetVx;
            _siteVz = TargetVz;
            Note = string.Format(Shovels ? "area and level locked at {0:0.00} m" : "level locked at {0:0.00} m", LevelMetres);
        }

        int _siteVx, _siteVz;

        /// <summary>
        /// The square of plots being levelled. Locked, it stays where it was locked, so a player can
        /// walk around a site larger than their reach; otherwise it follows the aim.
        /// </summary>
        public LevelSite CurrentSite
        {
            get
            {
                int half = BrushRadius;
                return new LevelSite
                {
                    X0 = (LevelLocked ? _siteVx : TargetVx) - half,
                    Z0 = (LevelLocked ? _siteVz : TargetVz) - half,
                    Size = BrushCells,
                    TargetRaw = LevelLocked ? LevelRaw : _world.Grid.GetRaw(TargetVx, TargetVz),
                };
            }
        }

        void Undo()
        {
            if (Online) { Note = "undo is not available online"; return; }

            SurfaceEdit edit = _world.Undo(Pack);
            Note = edit.Applied ? edit.Note : edit.Refusal;
            if (!edit.Applied) return;

            SoilUnits -= edit.NetUnits;
            CutFill += edit.Volume;
            Show(edit);
        }

        /// <summary>One click with a shovel: one plot, one shovel.</summary>
        SurfaceEdit UseShovel(int direction)
        {
            if (Tool == SurfaceTool.Sculpt) return _world.Shovel(TargetVx, TargetVz, direction, Pack);

            int vx, vz;
            return _world.LevelOne(CurrentSite, _cam.transform.position, Reach, TargetVx, TargetVz, out vx, out vz, Pack);
        }

        /// <summary>The pad the level tool would work on: the brush, squared onto the cell aimed at.</summary>
        public void LevelPad(out int cx0, out int cz0, out int cells)
        {
            cells = BrushCells;
            cx0 = TargetCx - (cells - 1) / 2;
            cz0 = TargetCz - (cells - 1) / 2;
        }

        /// <summary>
        /// Sculpt moves the brush's square of vertices by one step each, keeping its shape. Level
        /// takes the pad one step closer to its level, so a deep cut costs more clicks than a lip
        /// and every click moves a countable amount.
        /// </summary>
        void Terraform(int direction)
        {
            Note = null;
            if (!HasTarget) { Note = "nothing within reach"; return; }

            if (Online)
            {
                Ask(new DigRequest
                {
                    Action = Tool == SurfaceTool.Level ? DigAction.Level : direction < 0 ? DigAction.Dig : DigAction.Drop,
                    Vx = TargetVx, Vz = TargetVz, Site = CurrentSite,
                });
                return;
            }

            SurfaceEdit edit;
            if (Shovels)
            {
                edit = UseShovel(direction);
            }
            else if (Tool == SurfaceTool.Sculpt)
            {
                edit = _world.SculptArea(TargetVx, TargetVz, BrushRadius, direction * StepUnits);
            }
            else
            {
                int cx0, cz0, cells;
                LevelPad(out cx0, out cz0, out cells);

                // Unlocked, the pad levels to the ground under the crosshair, as flatten always has.
                ushort target = LevelLocked ? LevelRaw : _world.Grid.GetRaw(TargetVx, TargetVz);
                edit = _world.LevelArea(cx0, cz0, cells, cells, target, StepUnits);
            }

            Finish(edit);
        }

        /// <summary>
        /// Make the cell under the crosshair flat in one press: at a locked level, at that of a flat cell
        /// beside it, or at its own height. The cells around it keep theirs and bend to meet it.
        /// </summary>
        public void Flatten()
        {
            Note = null;
            if (!HasTarget) { Note = "nothing within reach"; return; }

            ushort level = LevelLocked ? LevelRaw : _world.FlattenLevel(TargetVx, TargetVz);
            if (Online)
            {
                Ask(new DigRequest { Action = DigAction.Flatten, Vx = TargetVx, Vz = TargetVz, Site = new LevelSite { TargetRaw = level } });
                return;
            }

            Finish(Shovels ? _world.FlattenPlot(TargetVx, TargetVz, level, Pack)
                           : _world.LevelArea(TargetCx, TargetCz, 1, 1, FocusRaw, 0));
        }

        void Finish(SurfaceEdit edit)
        {
            if (!edit.Applied)
            {
                Note = edit.Refusal;
                return;
            }

            LastVolume = edit.Volume;
            LastMovedUnits = edit.MovedUnits;
            LastNetUnits = edit.NetUnits;
            CutFill += edit.Volume;
            SoilUnits -= edit.NetUnits;

            if (edit.Note != null) Note = edit.Note;
            else if (edit.MovedUnits == 0) Note = "already level here";
            else if (Shovels) Note = (edit.NetUnits < 0 ? "dug " : "dropped ") + edit.Material;

            Show(edit);
            Aim();   // the readout counts what is left after this click, not before it
        }

        /// <summary>
        /// Redraw what an edit changed. The tool does this for its own clicks; anything else that digs by
        /// calling World.Shovel, an animal or the weather say, must do it too.
        /// </summary>
        public void Show(SurfaceEdit edit)
        {
            if (!edit.Applied) return;

            Edits++;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            _surface.Sync(edit.VertexMinX, edit.VertexMinZ, edit.VertexMaxX, edit.VertexMaxZ);
            SurfaceMs = (float)watch.Elapsed.TotalMilliseconds;

            // A cut can take the last of a thin roof with it, so the bricks it reached are checked for
            // new openings. Listed before the flush forgets them.
            List<int> reached = _world.Hybrid.Dirty.Count > 0 ? new List<int>(_world.Hybrid.Dirty) : null;
            _dug.Flush();
            if (reached != null) _dug.SyncHoles(reached);
        }

        void Mine()
        {
            Note = null;
            if (_cam == null) return;

            RaycastHit hit;
            var ray = new Ray(_cam.transform.position, _cam.transform.forward);
            if (!CastWithinReach(ray, out hit)) { Note = "nothing within reach"; return; }

            float bite = BiteSize;
            Vector3 aimed = SolidAt(hit, ray.direction);
            if (Online)
            {
                Ask(new DigRequest { Action = DigAction.Mine, Aim = aimed, Direction = ray.direction, Bite = bite, Selective = Selective });
                return;
            }

            Vector3 at;
            float footprint;
            _world.PlanSwing(aimed, ray.direction, bite, SquareToCells, out at, out footprint);

            // A swing that hit the terrain came from above; one that hit a brick is already underground.
            bool fromSurface = _surface.OwnsCollider(hit.collider);

            DigResult dig = _world.Mine(at, footprint, bite, Selective, fromSurface, Pack, aimed);
            Note = dig.Note;
            Show(dig);
        }

        /// <summary>The same for World.Mine.</summary>
        public void Show(DigResult dig)
        {
            Edits++;
            _dug.Flush();

            // Always, not only when the ceded count moved: breaking through to the sky inside a
            // brick the spans already owned changes no count. Only uploads what changed.
            _dug.SyncHoles(dig.TouchedBricks);
        }
    }
}
