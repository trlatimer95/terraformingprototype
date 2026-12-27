using System.Collections.Generic;
using UnityEngine;
using Terraform.Core;
using Terraform.Simulation;
using Terraform.Span;

namespace Terraform.View
{
    /// <summary>
    /// Draws dug ground: one mesh and collider per ceded brick, and the terrain holed over it where
    /// it is dug open to the sky.
    ///
    /// Only near the viewer. Per 32 m tile, dug ground within DetailRangeMetres is built in full;
    /// farther away the bricks are let go and the holes filled, so the terrain draws intact over it
    /// and what the world costs follows where people are, not everything ever dug. The same rule,
    /// range and tile size as the Unreal prototype, so the two measure alike.
    /// </summary>
    public sealed class DugGroundRenderer : MonoBehaviour
    {
        public float DetailRangeMetres = 120f;
        public float DetailHysteresisMetres = 20f;
        const float DetailTileMetres = 32f;

        /// <summary>Where the range is measured from: set each frame, before anything re-aims the camera.</summary>
        public Vector3 Viewer;

        /// <summary>
        /// Every place the range is measured from, when there is more than one -- on a server, every player.
        /// A tile is detailed when any of them is in range. When this holds anything, Viewer is ignored.
        ///
        /// A server that measured from one point would build collision for tunnels near that point only:
        /// a player digging a kilometre away would be standing inside intact terrain collision in their
        /// own tunnel.
        /// </summary>
        public readonly List<Vector3> Viewers = new List<Vector3>();

        public float BuildMs { get; private set; }
        public float CookMs { get; private set; }
        public int EditBricks { get; private set; }
        public int Triangles { get; private set; }
        public int DetailSwitches { get; private set; }
        public int BrickCount { get { return _bricks.Count; } }
        public int HoledCells { get { return _holed.Count; } }

        public int DetailedTiles
        {
            get
            {
                int n = 0;
                foreach (KeyValuePair<int, bool> pair in _tileDetail)
                    if (pair.Value && _tileBricks.ContainsKey(pair.Key)) n++;
                return n;
            }
        }

        sealed class Brick
        {
            public GameObject Go;
            public Mesh Mesh;
            public MeshCollider Collider;
            public MeshRenderer Renderer;
            public int Triangles;
        }

        TerrainWorld _world;
        TiledTerrainView _surface;
        Material[] _materials;

        readonly Dictionary<int, Brick> _bricks = new Dictionary<int, Brick>();
        readonly HashSet<int> _holed = new HashSet<int>();
        readonly Dictionary<int, bool> _tileDetail = new Dictionary<int, bool>();
        readonly Dictionary<int, HashSet<int>> _tileBricks = new Dictionary<int, HashSet<int>>();

        HybridWorld Hybrid { get { return _world.Hybrid; } }

        public void Initialise(TerrainWorld world, TiledTerrainView surface, Material[] materials)
        {
            _world = world;
            _surface = surface;
            _materials = materials;
            SpanMeshBuilder.Surface = world.Hybrid;
            SpanMeshBuilder.Skin = world.Hybrid.Blocks;

            // Nothing here is ever drawn without a graphics card, only stood on.
            SpanMeshBuilder.CollisionOnly = SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null;
        }

        void OnDestroy()
        {
            if (_world == null || SpanMeshBuilder.Surface != _world.Hybrid) return;
            SpanMeshBuilder.Surface = null;
            SpanMeshBuilder.Skin = null;
            SpanMeshBuilder.CollisionOnly = false;
        }

        // ---- building ------------------------------------------------------------------------

        /// <summary>Rebuild every brick the world has marked dirty, in detailed tiles; register the rest.</summary>
        public void Flush()
        {
            Flush(Hybrid.Dirty);
            Hybrid.ClearDirty();
        }

        /// <summary>Rebuild these bricks, for a server that gathers a whole update's changes first.</summary>
        public void Flush(IEnumerable<int> bricks)
        {
            BuildMs = CookMs = 0f;
            EditBricks = 0;

            foreach (int index in bricks)
            {
                int bx = index % Hybrid.BricksX;
                int bz = index / Hybrid.BricksX;
                if (!Hybrid.BrickCeded(bx, bz)) continue;

                int tile = TileOfBrick(index);
                HashSet<int> inTile;
                if (!_tileBricks.TryGetValue(tile, out inTile)) _tileBricks[tile] = inTile = new HashSet<int>();
                inTile.Add(index);

                if (!IsDetailed(tile)) continue;

                float build, cook;
                BuildBrick(bx, bz, out build, out cook);

                BuildMs += build;
                CookMs += cook;
                EditBricks++;
            }

            Triangles = 0;
            foreach (Brick brick in _bricks.Values) Triangles += brick.Triangles;
        }

        /// <summary>Rebuild every brick that exists, after a change to how bricks are meshed.</summary>
        public void RebuildAll()
        {
            var keys = new List<int>(_bricks.Keys);
            foreach (int index in keys)
            {
                float build, cook;
                BuildBrick(index % Hybrid.BricksX, index / Hybrid.BricksX, out build, out cook);
            }

            Triangles = 0;
            foreach (Brick brick in _bricks.Values) Triangles += brick.Triangles;
        }

        void BuildBrick(int bx, int bz, out float buildMs, out float cookMs)
        {
            int index = Hybrid.BrickIndex(bx, bz);

            int x0 = bx * Hybrid.ColumnsPerBrick;
            int z0 = bz * Hybrid.ColumnsPerBrick;
            int w = Mathf.Min(Hybrid.ColumnsPerBrick, Hybrid.Spans.ColumnsX - x0);
            int h = Mathf.Min(Hybrid.ColumnsPerBrick, Hybrid.Spans.ColumnsZ - z0);

            Brick brick;
            if (!_bricks.TryGetValue(index, out brick))
            {
                brick = new Brick();
                brick.Go = new GameObject("Brick " + bx + "," + bz);
                brick.Go.transform.SetParent(transform, false);
                brick.Go.transform.position = new Vector3(Hybrid.Spans.WorldX(x0), 0f, Hybrid.Spans.WorldZ(z0));

                brick.Mesh = new Mesh();
                brick.Mesh.name = brick.Go.name;

                brick.Go.AddComponent<MeshFilter>().sharedMesh = brick.Mesh;
                brick.Renderer = brick.Go.AddComponent<MeshRenderer>();
                brick.Renderer.sharedMaterials = _materials;
                brick.Collider = brick.Go.AddComponent<MeshCollider>();

                _bricks[index] = brick;
            }

            var watch = System.Diagnostics.Stopwatch.StartNew();
            SpanMeshBuilder.Build(Hybrid.Spans, x0, z0, w, h, brick.Mesh, brick.Go.transform.position);
            buildMs = (float)watch.Elapsed.TotalMilliseconds;

            brick.Triangles = brick.Mesh.vertexCount / 3;
            bool solid = brick.Mesh.vertexCount > 0;

            watch.Reset();
            watch.Start();
            brick.Collider.sharedMesh = null;
            if (solid) brick.Collider.sharedMesh = brick.Mesh;
            cookMs = (float)watch.Elapsed.TotalMilliseconds;

            brick.Renderer.enabled = solid;
        }

        /// <summary>The brick collider at a point when it is dug ground and drawn, otherwise null.</summary>
        public Collider ColliderAt(Vector3 position)
        {
            int cx, cz;
            _world.ColumnAt(position.x, position.z, out cx, out cz);

            int bx = Hybrid.BrickOfColumn(Mathf.Clamp(cx, 0, Hybrid.Spans.ColumnsX - 1));
            int bz = Hybrid.BrickOfColumn(Mathf.Clamp(cz, 0, Hybrid.Spans.ColumnsZ - 1));

            Brick brick;
            return Hybrid.BrickCeded(bx, bz) && _bricks.TryGetValue(Hybrid.BrickIndex(bx, bz), out brick) ? brick.Collider : null;
        }

        // ---- holes ----------------------------------------------------------------------------

        /// <summary>Punch the terrain wherever any ceded brick is dug open.</summary>
        public void SyncAllHoles()
        {
            var all = new List<int>();
            for (int bz = 0; bz < Hybrid.BricksZ; bz++)
                for (int bx = 0; bx < Hybrid.BricksX; bx++)
                    if (Hybrid.BrickCeded(bx, bz)) all.Add(Hybrid.BrickIndex(bx, bz));

            SyncHoles(all);
        }

        /// <summary>
        /// Punch the terrain over these bricks wherever they are dug open, in detailed tiles only.
        /// Per brick: a swing reaches a few, and checking every ceded brick on each swing grew with
        /// everything ever dug.
        /// </summary>
        public void SyncHoles(IEnumerable<int> bricks)
        {
            bool changed = false;

            foreach (int index in bricks)
            {
                int bx = index % Hybrid.BricksX;
                int bz = index / Hybrid.BricksX;
                if (!Hybrid.BrickCeded(bx, bz)) continue;
                if (!IsDetailed(TileOfBrick(index))) continue;

                int c0 = bx * Hybrid.CellsPerBrick;
                int r0 = bz * Hybrid.CellsPerBrick;

                for (int j = 0; j < Hybrid.CellsPerBrick; j++)
                {
                    for (int i = 0; i < Hybrid.CellsPerBrick; i++)
                    {
                        int cx = c0 + i, cz = r0 + j;
                        if (!_world.CellDugOpen(cx, cz)) continue;
                        if (!_holed.Add(cz * Hybrid.Ground.CellsX + cx)) continue;

                        _surface.SetHole(cx, cz, false);
                        changed = true;
                    }
                }
            }

            if (changed) _surface.CommitHoles();
        }

        // ---- detail range -------------------------------------------------------------------------

        int TileBricksAcross { get { return Mathf.Max(1, Mathf.RoundToInt(DetailTileMetres / (Hybrid.CellsPerBrick * _world.CellSize))); } }

        int TilesAcross { get { return Mathf.CeilToInt(Hybrid.BricksX / (float)TileBricksAcross); } }

        int TileOfBrick(int brickIndex)
        {
            int per = TileBricksAcross;
            return (brickIndex / Hybrid.BricksX / per) * TilesAcross + (brickIndex % Hybrid.BricksX) / per;
        }

        float DistanceToTile(int tile)
        {
            float tileMetres = TileBricksAcross * Hybrid.CellsPerBrick * _world.CellSize;
            int tx = tile % TilesAcross, tz = tile / TilesAcross;

            HeightGrid grid = _world.Grid;
            float x = grid.Origin.x + (tx + 0.5f) * tileMetres;
            float z = grid.Origin.z + (tz + 0.5f) * tileMetres;
            var centre = new Vector3(x, _world.GroundMetresAt(x, z), z);

            float nearest;
            if (Viewers.Count == 0)
            {
                nearest = Vector3.Distance(Viewer, centre);
            }
            else
            {
                nearest = float.MaxValue;
                for (int i = 0; i < Viewers.Count; i++) nearest = Mathf.Min(nearest, Vector3.Distance(Viewers[i], centre));
            }

            return nearest - tileMetres * 0.70710678f;
        }

        /// <summary>Decided on first asking, so ground dug beside the viewer shows at once.</summary>
        bool IsDetailed(int tile)
        {
            bool known;
            if (_tileDetail.TryGetValue(tile, out known)) return known;

            bool detailed = DistanceToTile(tile) < DetailRangeMetres;
            _tileDetail[tile] = detailed;
            return detailed;
        }

        /// <summary>
        /// Bring tiles near the viewer into detail and let farther ones go. Called by the scene at
        /// the start of its frame, with Viewer already set, so nothing aimed later can move it.
        /// </summary>
        public void UpdateDetailRange()
        {
            if (_world == null || _tileBricks.Count == 0) return;

            var tiles = new List<int>(_tileBricks.Keys);
            foreach (int tile in tiles)
            {
                bool was = IsDetailed(tile);
                float distance = DistanceToTile(tile);
                bool now = was ? distance <= DetailRangeMetres + DetailHysteresisMetres : distance < DetailRangeMetres;
                if (now != was) SetDetailed(tile, now);
            }
        }

        void SetDetailed(int tile, bool detailed)
        {
            _tileDetail[tile] = detailed;
            DetailSwitches++;

            HashSet<int> bricks;
            if (!_tileBricks.TryGetValue(tile, out bricks)) return;

            if (detailed)
            {
                foreach (int index in bricks)
                {
                    float build, cook;
                    BuildBrick(index % Hybrid.BricksX, index / Hybrid.BricksX, out build, out cook);
                }
                SyncHoles(bricks);
                return;
            }

            // Let go: meshes and colliders destroyed, the terrain made whole over them again.
            foreach (int index in bricks)
            {
                Brick brick;
                if (_bricks.TryGetValue(index, out brick))
                {
                    if (brick.Go != null) Destroy(brick.Go);
                    if (brick.Mesh != null) Destroy(brick.Mesh);
                    _bricks.Remove(index);
                }

                int c0 = (index % Hybrid.BricksX) * Hybrid.CellsPerBrick;
                int r0 = (index / Hybrid.BricksX) * Hybrid.CellsPerBrick;
                for (int j = 0; j < Hybrid.CellsPerBrick; j++)
                    for (int i = 0; i < Hybrid.CellsPerBrick; i++)
                    {
                        int cx = c0 + i, cz = r0 + j;
                        if (_holed.Remove(cz * Hybrid.Ground.CellsX + cx)) _surface.SetHole(cx, cz, true);
                    }
            }
            _surface.CommitHoles();
        }
    }
}
