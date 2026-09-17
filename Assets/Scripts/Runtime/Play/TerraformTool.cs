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
        public enum SurfaceTool { Sculpt, Flatten }

        public static readonly float[] BiteSizes = { 1f, 0.5f, 0.25f };
        public static readonly int[] StepChoices = { 1, 2, 5, 10, 20 };

        public float Reach = 5f;

        public Job Doing { get; private set; }
        public SurfaceTool Tool { get; private set; }

        [System.NonSerialized] public int BiteSizeIndex = 0;
        [System.NonSerialized] public int StepIndex = 1;

        /// <summary>Take only the material aimed at, rather than everything in the bite.</summary>
        [System.NonSerialized] public bool Selective;

        /// <summary>
        /// Take the whole cell across, however deep the bite. A terrain hole is a whole cell, so
        /// anything smaller leaves ground standing that something else has to draw.
        /// </summary>
        [System.NonSerialized] public bool SquareToCells = true;

        public float BiteSize { get { return BiteSizes[Mathf.Clamp(BiteSizeIndex, 0, BiteSizes.Length - 1)]; } }
        public int StepUnits { get { return StepChoices[Mathf.Clamp(StepIndex, 0, StepChoices.Length - 1)]; } }

        // ---- readouts ----
        public string Note { get; private set; }
        public float LastVolume { get; private set; }
        public float CutFill { get; private set; }
        public float SurfaceMs { get; private set; }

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
            if (InputCompat.Tool2Pressed) Tool = SurfaceTool.Flatten;
            if (InputCompat.BrushUpPressed) BiteSizeIndex = Mathf.Min(BiteSizeIndex + 1, BiteSizes.Length - 1);
            if (InputCompat.BrushDownPressed) BiteSizeIndex = Mathf.Max(BiteSizeIndex - 1, 0);
            if (InputCompat.SquarePressed) SquareToCells = !SquareToCells;

            if (InputCompat.UndoPressed) ApplySurfaceEdit(_world.Undo());

            Aim();

            if (Doing == Job.Terraform)
            {
                if (InputCompat.LeftPressed) Terraform(+1);
                if (InputCompat.RightPressed) Terraform(-1);
            }
            else if (InputCompat.LeftPressed) Mine();
        }

        // ---- scripted actions ---------------------------------------------------------------

        /// <summary>Terraform as a click would, aimed from a given eye. Returns the note the HUD would show.</summary>
        public string ScriptedTerraform(Vector3 eye, Vector3 forward, int direction)
        {
            AimFrom(eye, forward);
            Terraform(direction);
            return Note;
        }

        /// <summary>Mine as a click would, aimed from a given eye. Returns the HUD note.</summary>
        public string ScriptedMine(Vector3 eye, Vector3 forward)
        {
            AimFrom(eye, forward);
            Mine();
            return Note;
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
            TargetCx = cx;
            TargetCz = cz;
            TargetVx = vx;
            TargetVz = vz;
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
            float range = Reach * 3f;
            if (!Physics.Raycast(ray, out hit, range) && !Physics.SphereCast(ray, SeamTolerance, out hit, range)) return false;

            Vector3 offset = hit.point - ray.origin;
            float across = new Vector2(offset.x, offset.z).magnitude;
            return across <= Reach && offset.y >= -(Reach + 2f) && offset.y <= Reach;
        }

        /// <summary>Two centimetres: wide enough to catch a seam, too thin to shift where anyone is aiming.</summary>
        const float SeamTolerance = 0.02f;

        public string GroundReport()
        {
            return HasTarget ? _world.GroundReport(TargetCx, TargetCz) : null;
        }

        // ---- edits ------------------------------------------------------------------------------

        /// <summary>
        /// Sculpt moves the one vertex aimed at, by the step. Flatten levels the cell aimed at: the
        /// only operation that works on an area, because levelling is inherently about one.
        /// </summary>
        void Terraform(int direction)
        {
            Note = null;
            if (!HasTarget) { Note = "nothing within reach"; return; }

            SurfaceEdit edit = Tool == SurfaceTool.Sculpt
                ? _world.Sculpt(TargetVx, TargetVz, direction * StepUnits)
                : _world.Flatten(TargetCx, TargetCz);

            if (!edit.Applied)
            {
                Note = edit.Refusal;
                return;
            }

            LastVolume = edit.Volume;
            CutFill += edit.Volume;
            ApplySurfaceEdit(edit);
        }

        void ApplySurfaceEdit(SurfaceEdit edit)
        {
            if (!edit.Applied) return;

            var watch = System.Diagnostics.Stopwatch.StartNew();
            _surface.Sync(edit.VertexMinX, edit.VertexMinZ, edit.VertexMaxX, edit.VertexMaxZ);
            SurfaceMs = (float)watch.Elapsed.TotalMilliseconds;

            _dug.Flush();
        }

        void Mine()
        {
            Note = null;
            if (_cam == null) return;

            RaycastHit hit;
            var ray = new Ray(_cam.transform.position, _cam.transform.forward);
            if (!CastWithinReach(ray, out hit)) { Note = "nothing within reach"; return; }

            float bite = BiteSize;
            Vector3 at = hit.point + ray.direction * (bite * 0.35f);
            float footprint = bite;

            if (SquareToCells)
            {
                int scx, scz;
                if (_world.InteractionCellAt(at, out scx, out scz))
                {
                    at.x = _world.Grid.Origin.x + (scx + 0.5f) * _world.CellSize;
                    at.z = _world.Grid.Origin.z + (scz + 0.5f) * _world.CellSize;
                    footprint = _world.CellSize;
                }
            }

            // A swing that hit the terrain came from above; one that hit a brick is already underground.
            bool fromSurface = _surface.OwnsCollider(hit.collider);

            DigResult dig = _world.Mine(at, footprint, bite, Selective, fromSurface);
            Note = dig.Note;

            _dug.Flush();

            // Always, not only when the ceded count moved: breaking through to the sky inside a
            // brick the spans already owned changes no count. Only uploads what changed.
            _dug.SyncHoles(dig.TouchedBricks);
        }
    }
}
