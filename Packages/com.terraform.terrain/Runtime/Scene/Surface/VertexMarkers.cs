using System.Collections.Generic;
using UnityEngine;
using Terraform.Core;

namespace Terraform.View
{
    /// <summary>
    /// The cell grid drawn onto the ground itself, coloured by how far each point stands from the
    /// height in focus.
    ///
    /// Height numbers say what the ground is doing; they do not show it. Reading whether a patch is
    /// level from a scatter of decimals means comparing them pair by pair, and on textured ground
    /// the surface gives almost nothing away -- a tenth of a metre across a metre is invisible
    /// against grass.
    ///
    /// So the grid answers the question directly. Green is level with the focus, warm colours stand
    /// above it and cold ones below, deepening with the distance, and a patch that has arrived turns
    /// a solid green a player can read in one glance without counting anything. It follows the
    /// crosshair rather than the feet, because the focus is what someone is working on, and it stops
    /// a few metres out: past that it is clutter over ground nobody is levelling.
    ///
    /// The ribbons lie ON the surface rather than floating over it: a cell edge runs vertex to
    /// vertex, which is an edge of the heightfield's own triangulation, so the ribbon follows the
    /// ground exactly instead of cutting through hills and hovering over dips. Only a small vertical
    /// lift keeps it out of a z-fight.
    ///
    /// One combined mesh carrying vertex colours, rather than a material per shade or instanced
    /// draws, because both of those need something of the shader -- and this has to work with
    /// whatever the material library resolves, the same constraint that turns a player build
    /// magenta when it is ignored.
    /// </summary>
    public sealed class VertexMarkers : MonoBehaviour
    {
        public bool Show = true;

        /// <summary>Ribbon width in metres. Thin enough to read as a line, not a path.</summary>
        public float Size = 0.05f;

        /// <summary>How far around the crosshair the grid is drawn. Beyond this it is clutter.</summary>
        public float Range = 7f;

        /// <summary>Lift off the surface. Just enough to win the depth test.</summary>
        public float Lift = 0.02f;

        /// <summary>Within this of the focus counts as level: one height unit, 5 cm.</summary>
        public float FlatTolerance = HeightGrid.MetresPerUnit;

        /// <summary>
        /// A difference this far from the focus is drawn at full red or full blue.
        ///
        /// A metre rather than the half the Digger demo used, because this grid is always on, over
        /// natural ground as well as a building site. At half a metre a hillside saturates to a wall
        /// of solid red that says only "not level", where the point of the ramp is to show how far
        /// off, and which way, before any number is read.
        /// </summary>
        public float FullScale = 1f;

        // The Digger demo's ramp, which is the one players read well: level is unmistakable, and
        // which way a point is out is clear before you read any number.
        static readonly Color Flat = new Color(0.25f, 1f, 0.4f);
        static readonly Color SlightlyHigh = new Color(1f, 0.85f, 0.2f);
        static readonly Color VeryHigh = new Color(1f, 0.2f, 0.1f);
        static readonly Color SlightlyLow = new Color(0.35f, 0.9f, 1f);
        static readonly Color VeryLow = new Color(0.2f, 0.3f, 1f);

        HeightGrid _grid;
        IGroundSurface _ground;
        bool _plots;

        Mesh _mesh;
        MeshRenderer _renderer;

        int _version = -1;
        int _focusVx = int.MinValue;
        int _focusVz = int.MinValue;
        ushort _focusRaw;
        bool _dirty = true;

        int _footVx0 = int.MinValue, _footVz0, _footVxCount, _footVzCount;

        static readonly List<Vector3> Verts = new List<Vector3>();
        static readonly List<Color> Colours = new List<Color>();
        static readonly List<int> Tris = new List<int>();

        /// <summary>
        /// With <paramref name="plots"/>, outlines the square each stored height stands for instead of
        /// joining the points: a shovel works a patch of ground, and that is what should light up.
        /// </summary>
        public void Initialise(HeightGrid grid, IGroundSurface ground, bool plots, Material lines)
        {
            _grid = grid;
            _ground = ground;
            _plots = plots;

            _mesh = new Mesh { name = "Surface Grid" };
            _mesh.MarkDynamic();

            gameObject.AddComponent<MeshFilter>().sharedMesh = _mesh;

            _renderer = gameObject.AddComponent<MeshRenderer>();
            _renderer.sharedMaterial = lines;
            _renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            _renderer.receiveShadows = false;

            _dirty = true;
        }

        /// <summary>
        /// Where the crosshair is and what height everything is measured against: the level a pad is
        /// working toward when one is locked, otherwise the ground under the crosshair itself. The
        /// grid is drawn around this point, so it is always about what the player is looking at.
        /// </summary>
        public void SetFocus(int vx, int vz, ushort focusRaw)
        {
            if (vx == _focusVx && vz == _focusVz && focusRaw == _focusRaw) return;

            _focusVx = vx;
            _focusVz = vz;
            _focusRaw = focusRaw;
            _dirty = true;
        }

        /// <summary>
        /// Exactly the vertices the next click will write, drawn at full strength while the rest of
        /// the grid is dimmer. The highlight is the footprint of the edit, not a decoration, so a
        /// player sizing a brush sees the ground it will take before committing to it.
        /// </summary>
        public void SetFootprint(int vx0, int vz0, int vxCount, int vzCount)
        {
            if (vx0 == _footVx0 && vz0 == _footVz0 && vxCount == _footVxCount && vzCount == _footVzCount) return;

            _footVx0 = vx0;
            _footVz0 = vz0;
            _footVxCount = vxCount;
            _footVzCount = vzCount;
            _dirty = true;
        }

        /// <summary>The colour a point that far above (+) or below (-) the focus is drawn in.</summary>
        public Color ColourFor(float difference, float alpha)
        {
            float size = Mathf.Abs(difference);

            Color c;
            if (size <= FlatTolerance)
            {
                c = Flat;
            }
            else
            {
                float t = Mathf.InverseLerp(FlatTolerance, FullScale, size);
                c = difference > 0f ? Color.Lerp(SlightlyHigh, VeryHigh, t) : Color.Lerp(SlightlyLow, VeryLow, t);
            }

            c.a = alpha;
            return c;
        }

        /// <summary>The height everything is being measured against, in metres.</summary>
        public float FocusMetres { get { return HeightGrid.ToMetres(_focusRaw); } }

        void LateUpdate()
        {
            if (_grid == null || _renderer == null) return;

            _renderer.enabled = Show;
            if (!Show) return;

            if (_grid.Version != _version) _dirty = true;
            if (!_dirty) return;

            _version = _grid.Version;
            _dirty = false;

            Rebuild();
        }

        void Rebuild()
        {
            Verts.Clear();
            Colours.Clear();
            Tris.Clear();

            if (_focusVx == int.MinValue)
            {
                _mesh.Clear();
                return;
            }

            int range = Mathf.CeilToInt(Range / _grid.CellSize);
            float rangeSq = Range * Range;
            Vector3 focus = _grid.VertexWorld(_focusVx, _focusVz);

            for (int vz = _focusVz - range; vz <= _focusVz + range; vz++)
            {
                for (int vx = _focusVx - range; vx <= _focusVx + range; vx++)
                {
                    if (!_grid.InBounds(vx, vz)) continue;

                    Vector3 at = _grid.VertexWorld(vx, vz);
                    float dx = at.x - focus.x, dz = at.z - focus.z;
                    if (dx * dx + dz * dz > rangeSq) continue;

                    if (_plots) { Plot(vx, vz); continue; }

                    // Each vertex contributes the two edges leaving it, so every edge is emitted
                    // once rather than once per cell that touches it.
                    Edge(vx, vz, vx + 1, vz);
                    Edge(vx, vz, vx, vz + 1);
                }
            }

            _mesh.Clear();
            _mesh.indexFormat = Verts.Count > 65000
                ? UnityEngine.Rendering.IndexFormat.UInt32
                : UnityEngine.Rendering.IndexFormat.UInt16;

            _mesh.SetVertices(Verts);
            _mesh.SetColors(Colours);
            _mesh.SetTriangles(Tris, 0);
            _mesh.RecalculateBounds();
        }

        /// <summary>
        /// One plot's outline, laid on the drawn ground and coloured by the plot's own height. Set in
        /// from its edge so neighbours at different heights each keep their own colour.
        /// </summary>
        void Plot(int vx, int vz)
        {
            const float half = 0.46f;
            bool working = InFootprint(vx, vz);
            Color colour = ColourFor(Difference(vx, vz), working ? 0.95f : 0.35f);
            float width = working ? Size * 0.8f : Size * 0.4f;

            Side(vx - half, vz - half, vx + half, vz - half, width, colour);
            Side(vx + half, vz - half, vx + half, vz + half, width, colour);
            Side(vx + half, vz + half, vx - half, vz + half, width, colour);
            Side(vx - half, vz + half, vx - half, vz - half, width, colour);
        }

        void Side(float ax, float az, float bx, float bz, float width, Color colour)
        {
            // The ground bends between samples, so the line bends with it.
            int pieces = Mathf.Max(2, _ground.SamplesPerCell);
            Vector3 from = OnGround(ax, az);

            for (int i = 1; i <= pieces; i++)
            {
                float t = i / (float)pieces;
                Vector3 to = OnGround(Mathf.Lerp(ax, bx, t), Mathf.Lerp(az, bz, t));
                Ribbon(from, to, width, colour, colour);
                from = to;
            }
        }

        Vector3 OnGround(float gx, float gz)
        {
            gx = Mathf.Clamp(gx, 0f, _grid.CellsX);
            gz = Mathf.Clamp(gz, 0f, _grid.CellsZ);
            return _grid.Origin + new Vector3(gx * _grid.CellSize, _ground.MetresAt(gx, gz) + Lift, gz * _grid.CellSize) - transform.position;
        }

        void Edge(int ax, int az, int bx, int bz)
        {
            if (!_grid.InBounds(ax, az) || !_grid.InBounds(bx, bz)) return;

            Vector3 a = _grid.VertexWorld(ax, az) - transform.position;
            Vector3 b = _grid.VertexWorld(bx, bz) - transform.position;

            a.y += Lift;
            b.y += Lift;

            // The footprint reads at full strength; everything else is there to be read past.
            float alpha = InFootprint(ax, az) && InFootprint(bx, bz) ? 0.95f : 0.5f;

            Color ca = ColourFor(Difference(ax, az), alpha);
            Color cb = ColourFor(Difference(bx, bz), alpha);
            Ribbon(a, b, Size, ca, cb);
        }

        static void Ribbon(Vector3 a, Vector3 b, float width, Color ca, Color cb)
        {
            // Across the edge, flat on the ground.
            Vector3 along = b - a;
            along.y = 0f;
            Vector3 across = Vector3.Cross(Vector3.up, along.normalized) * (width * 0.5f);

            int i = Verts.Count;

            Verts.Add(a - across); Colours.Add(ca);
            Verts.Add(a + across); Colours.Add(ca);
            Verts.Add(b + across); Colours.Add(cb);
            Verts.Add(b - across); Colours.Add(cb);

            Tris.Add(i); Tris.Add(i + 1); Tris.Add(i + 2);
            Tris.Add(i); Tris.Add(i + 2); Tris.Add(i + 3);

            // Both windings: the ribbon is a flat sliver with no inside, and on a slope you can
            // easily end up looking at the face that would have been culled.
            Tris.Add(i); Tris.Add(i + 2); Tris.Add(i + 1);
            Tris.Add(i); Tris.Add(i + 3); Tris.Add(i + 2);
        }

        float Difference(int vx, int vz)
        {
            return (_grid.GetRaw(vx, vz) - _focusRaw) * HeightGrid.MetresPerUnit;
        }

        bool InFootprint(int vx, int vz)
        {
            if (_footVx0 == int.MinValue) return false;

            return vx >= _footVx0 && vx < _footVx0 + _footVxCount
                && vz >= _footVz0 && vz < _footVz0 + _footVzCount;
        }

        void OnDestroy()
        {
            if (_mesh != null) Destroy(_mesh);
        }
    }
}
