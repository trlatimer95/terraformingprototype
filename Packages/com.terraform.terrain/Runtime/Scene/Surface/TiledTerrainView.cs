using System.Collections.Generic;
using UnityEngine;
using Terraform.Core;

namespace Terraform.View
{
    /// <summary>
    /// The surface drawn by a square of Unity Terrain tiles instead of one terrain.
    ///
    /// A world of several kilometres cannot be one Unity Terrain -- the heightmap tops out at
    /// 4097 samples, and one terrain cannot be streamed in pieces -- so a large world is tiles,
    /// and everything that touches the surface has to work across the lines between them: a
    /// raised vertex on a seam, a pit dug across a corner, a tunnel under one, collision with no
    /// crack or step along it.
    ///
    /// One height grid still owns every height; each tile draws its own square of it, and a
    /// vertex on a seam is written into every tile that shares it. Holes go to the tile the cell
    /// is in. Tiles are linked as neighbours so their levels of detail stitch at the seams.
    ///
    /// Presents the same operations the scene used on a single terrain, so one tile or many is a
    /// launch option (-terrainTiles N), not a different scene.
    /// </summary>
    public sealed class TiledTerrainView : MonoBehaviour
    {
        readonly List<UnityTerrainView> _tiles = new List<UnityTerrainView>();
        HeightGrid _grid;

        /// <summary>The surface being drawn: where the ground is, wherever anything needs to stand on it.</summary>
        public IGroundSurface Ground { get; private set; }

        int _perSide = 1;
        int _tileCells;

        public bool Valid { get; private set; }
        public int TilesPerSide { get { return _perSide; } }
        public int TileCells { get { return _tileCells; } }
        public IReadOnlyList<UnityTerrainView> Tiles { get { return _tiles; } }

        /// <summary>The first tile's terrain, for callers that only ever had one.</summary>
        public Terrain Terrain { get { return _tiles.Count > 0 ? _tiles[0].Terrain : null; } }
        public TerrainCollider TerrainCollider { get { return _tiles.Count > 0 ? _tiles[0].TerrainCollider : null; } }

        public static bool SupportsGrid(HeightGrid g, int perSide)
        {
            if (g.CellsX != g.CellsZ || perSide < 1 || g.CellsX % perSide != 0) return false;
            int cells = g.CellsX / perSide;
            return cells >= 32 && (cells & (cells - 1)) == 0;
        }

        public bool Initialise(HeightGrid grid, float heightRange, Color surfaceColour, int perSide, IGroundSurface ground)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            _grid = grid;
            Ground = ground;
            _perSide = Mathf.Max(1, perSide);

            if (!SupportsGrid(grid, _perSide))
            {
                Debug.LogErrorFormat("[TiledTerrainView] {0} cells cannot be split into {1} x {1} power-of-two tiles of 32 cells or more.",
                                     grid.CellsX, _perSide);
                Valid = false;
                return false;
            }

            _tileCells = grid.CellsX / _perSide;
            Valid = true;

            for (int tz = 0; tz < _perSide; tz++)
            {
                for (int tx = 0; tx < _perSide; tx++)
                {
                    var go = new GameObject(string.Format("Terrain Tile {0},{1}", tx, tz));
                    go.transform.SetParent(transform, false);

                    UnityTerrainView tile = go.AddComponent<UnityTerrainView>();
                    Valid &= tile.Initialise(grid, heightRange, surfaceColour, tx * _tileCells, tz * _tileCells, _tileCells, true, ground);
                    _tiles.Add(tile);
                }
            }

            if (!Valid) return false;

            // Working out each tile's heights is arithmetic over plain arrays, and no tile reads
            // another's, so every tile's square is prepared at once across the machine's cores.
            long createdMs = watch.ElapsedMilliseconds;
            System.Threading.Tasks.Parallel.For(0, _tiles.Count, i => _tiles[i].PrepareHeights());
            long preparedMs = watch.ElapsedMilliseconds;

            // The handover to Unity, and the level-of-detail and collision rebuild each tile put off,
            // are main-thread work: done here, once, with every tile's heights already in place.
            for (int i = 0; i < _tiles.Count; i++) _tiles[i].UploadHeights(true);
            long uploadedMs = watch.ElapsedMilliseconds;
            for (int i = 0; i < _tiles.Count; i++) _tiles[i].FlushHeights();

            // Neighbours, so each terrain's level of detail matches along the edges it shares.
            // Without them a distant seam cracks open wherever the two sides simplify differently.
            for (int tz = 0; tz < _perSide; tz++)
            {
                for (int tx = 0; tx < _perSide; tx++)
                {
                    Terrain left = tx > 0 ? TileAtIndex(tx - 1, tz).Terrain : null;
                    Terrain right = tx < _perSide - 1 ? TileAtIndex(tx + 1, tz).Terrain : null;
                    Terrain bottom = tz > 0 ? TileAtIndex(tx, tz - 1).Terrain : null;
                    Terrain top = tz < _perSide - 1 ? TileAtIndex(tx, tz + 1).Terrain : null;
                    TileAtIndex(tx, tz).Terrain.SetNeighbors(left, top, right, bottom);
                }
            }

            Debug.LogFormat("[TiledTerrainView] {0} x {0} terrain tiles of {1} cells built in {2} ms " +
                            "({3} ms creating, {4} ms working out heights on {5} cores, {6} ms handing them over, {7} ms rebuilding detail and collision)",
                            _perSide, _tileCells, watch.ElapsedMilliseconds,
                            createdMs, preparedMs - createdMs, System.Environment.ProcessorCount,
                            uploadedMs - preparedMs, watch.ElapsedMilliseconds - uploadedMs);
            return true;
        }

        UnityTerrainView TileAtIndex(int tx, int tz)
        {
            return _tiles[tz * _perSide + tx];
        }

        // ---- addressing ------------------------------------------------------------

        public UnityTerrainView TileAt(float worldX, float worldZ)
        {
            float tileMetres = _tileCells * _grid.CellSize;
            int tx = Mathf.Clamp(Mathf.FloorToInt((worldX - _grid.Origin.x) / tileMetres), 0, _perSide - 1);
            int tz = Mathf.Clamp(Mathf.FloorToInt((worldZ - _grid.Origin.z) / tileMetres), 0, _perSide - 1);
            return TileAtIndex(tx, tz);
        }

        public Terrain TerrainAt(float worldX, float worldZ) { return TileAt(worldX, worldZ).Terrain; }

        public TerrainCollider ColliderAt(float worldX, float worldZ) { return TileAt(worldX, worldZ).TerrainCollider; }

        public bool OwnsCollider(Collider collider)
        {
            for (int i = 0; i < _tiles.Count; i++)
                if (collider == (Collider)_tiles[i].TerrainCollider) return true;
            return false;
        }

        // ---- heights ----------------------------------------------------------------

        public void Sync()
        {
            for (int i = 0; i < _tiles.Count; i++) _tiles[i].Sync();
        }

        /// <summary>Every tile the rectangle reaches writes its part; a seam vertex goes to both sides.</summary>
        public void Sync(int vx0, int vz0, int vx1, int vz1)
        {
            for (int i = 0; i < _tiles.Count; i++) _tiles[i].Sync(vx0, vz0, vx1, vz1);
        }

        // ---- holes ------------------------------------------------------------------

        public void SetHole(int cx, int cz, bool solid)
        {
            int tx = Mathf.Clamp(cx / _tileCells, 0, _perSide - 1);
            int tz = Mathf.Clamp(cz / _tileCells, 0, _perSide - 1);
            TileAtIndex(tx, tz).SetHole(cx, cz, solid);
        }

        public bool CommitHoles()
        {
            bool ok = true;
            for (int i = 0; i < _tiles.Count; i++) ok &= _tiles[i].CommitHoles();
            return ok;
        }

        public void ClearHoles()
        {
            for (int i = 0; i < _tiles.Count; i++) _tiles[i].ClearHoles();
        }

        public int HoleCount
        {
            get
            {
                int n = 0;
                for (int i = 0; i < _tiles.Count; i++) n += _tiles[i].HoleCount;
                return n;
            }
        }

        public bool HolesRenderable
        {
            get
            {
                for (int i = 0; i < _tiles.Count; i++) if (!_tiles[i].HolesRenderable) return false;
                return _tiles.Count > 0;
            }
        }

        // ---- appearance and settings --------------------------------------------------

        public float PixelError
        {
            get { return _tiles.Count > 0 ? _tiles[0].PixelError : 0f; }
            set { for (int i = 0; i < _tiles.Count; i++) _tiles[i].PixelError = value; }
        }

        public void SetDiffuse(Texture2D diffuse, float spanX, float spanZ)
        {
            for (int i = 0; i < _tiles.Count; i++) _tiles[i].SetDiffuse(diffuse, spanX, spanZ);
        }

        public UnityTerrainView.HeightWrite Mode { get { return _tiles.Count > 0 ? _tiles[0].Mode : UnityTerrainView.HeightWrite.Immediate; } }

        public int LodFlushes
        {
            get { int n = 0; for (int i = 0; i < _tiles.Count; i++) n += _tiles[i].LodFlushes; return n; }
        }

        public float LodFlushTotalMs
        {
            get { float n = 0f; for (int i = 0; i < _tiles.Count; i++) n += _tiles[i].LodFlushTotalMs; return n; }
        }

        public float LodFlushMaxMs
        {
            get { float n = 0f; for (int i = 0; i < _tiles.Count; i++) n = Mathf.Max(n, _tiles[i].LodFlushMaxMs); return n; }
        }

        public void ResetLodStats()
        {
            for (int i = 0; i < _tiles.Count; i++)
            {
                _tiles[i].LodFlushes = 0;
                _tiles[i].LodFlushTotalMs = 0f;
                _tiles[i].LodFlushMaxMs = 0f;
            }
        }
    }
}
