using UnityEngine;
using Terraform.Core;

namespace Terraform.View
{
    /// <summary>
    /// Second view onto the same HeightGrid, rendered through Unity's Terrain instead of
    /// a generated mesh. Exists purely so the two can be compared under identical edits:
    /// same data, same commands, different renderer and different collider.
    ///
    /// The TerrainData is constructed at runtime and never saved. Mutating a TerrainData
    /// that came from a project asset writes through to disk and permanently alters the
    /// source world, which is the classic way to lose an afternoon.
    /// </summary>
    public sealed class UnityTerrainView : MonoBehaviour
    {
        public Terrain Terrain { get; private set; }
        public TerrainCollider TerrainCollider { get; private set; }

        public bool Valid { get; private set; }
        public float LastSyncMs { get; private set; }

        /// <summary>
        /// How an edit's heights reach Unity Terrain.
        ///
        /// Immediate: SetHeights, which also rebuilds the terrain's level-of-detail data for the
        /// region on the spot.
        /// DelayLod: SetHeightsDelayLOD, with the level-of-detail rebuild (SyncHeightmap) run once
        /// at the end of the frame, however many edits the frame made.
        /// Batched: the same, but the rebuild runs at most every BatchSeconds.
        /// Server: SetHeightsDelayLOD and never the rebuild. Level of detail only matters to drawing;
        /// collision takes the new heights without it, and a server draws nothing.
        ///
        /// Chosen with -heightWrite immediate|delay|batched|server. Immediate by default.
        /// </summary>
        public enum HeightWrite { Immediate, DelayLod, Batched, Server }

        public HeightWrite Mode = HeightWrite.Immediate;
        public float BatchSeconds = 0.25f;

        // The deferred rebuilds, for measuring: how many ran and what they cost.
        public int LodFlushes;
        public float LodFlushTotalMs;
        public float LodFlushMaxMs;

        bool _lodPending;
        float _lodPendingSince;
        public int HoleCount { get; private set; }
        public int HolesResolution { get { return _holesRes; } }

        /// <summary>Last failure from a hole write, surfaced in the HUD. Null when fine.</summary>
        public string LastHoleError { get; private set; }

        /// <summary>False when the terrain material cannot clip holes, so they only affect collision.</summary>
        public bool HolesRenderable { get; private set; }

        public string ShaderName { get; private set; }

        public float PixelError
        {
            get { return Terrain == null ? 0f : Terrain.heightmapPixelError; }
            set { if (Terrain != null) Terrain.heightmapPixelError = Mathf.Clamp(value, 0f, 200f); }
        }

        HeightGrid _grid;

        // The part of the grid this terrain draws: vertex (_ox, _oz) is its corner, _cells across.
        // The whole grid unless it is one tile of several.
        int _ox, _oz, _cells;

        public int OriginVertexX { get { return _ox; } }
        public int OriginVertexZ { get { return _oz; } }
        public int Cells { get { return _cells; } }

        TerrainData _data;
        TerrainLayer _layer;
        Texture2D _texture;
        Material _material;
        float[,] _heights;
        bool[,] _solid;
        int _holesRes;
        float _heightRange;
        bool _logged;

        /// <summary>
        /// Unity Terrain heightmaps must be square and 2^n+1 (33, 65, 129, ...). Our grid
        /// is vertex-based too, so a 32-cell chunk maps exactly onto a 33 heightmap.
        /// </summary>
        public static bool SupportsGrid(HeightGrid g)
        {
            if (g.VertsX != g.VertsZ) return false;
            int n = g.VertsX - 1;
            return n >= 32 && (n & (n - 1)) == 0;
        }

        public bool Initialise(HeightGrid grid, float heightRange, Color surfaceColour)
        {
            return Initialise(grid, heightRange, surfaceColour, 0, 0, grid.CellsX);
        }

        /// <summary>
        /// A square of the grid, <paramref name="cells"/> across from vertex (originVertexX,
        /// originVertexZ): one tile of a larger world. The terrain is placed where that square is,
        /// and every edit and hole is taken in whole-grid coordinates and mapped into it.
        /// </summary>
        public bool Initialise(HeightGrid grid, float heightRange, Color surfaceColour,
                               int originVertexX, int originVertexZ, int cells)
        {
            return Initialise(grid, heightRange, surfaceColour, originVertexX, originVertexZ, cells, false);
        }

        /// <summary>
        /// With <paramref name="deferHeightSync"/>, the heights go in without rebuilding the terrain's
        /// level of detail and collision; the caller must call <see cref="FlushHeights"/> afterwards.
        /// A world of tiles pays that rebuild once at the end rather than once per tile.
        /// </summary>
        public bool Initialise(HeightGrid grid, float heightRange, Color surfaceColour,
                               int originVertexX, int originVertexZ, int cells, bool deferHeightSync)
        {
            _grid = grid;
            _heightRange = heightRange;
            _ox = originVertexX;
            _oz = originVertexZ;
            _cells = cells;

            string[] args = System.Environment.GetCommandLineArgs();
            int at = System.Array.IndexOf(args, "-heightWrite");
            if (at >= 0 && at + 1 < args.Length)
            {
                Mode = args[at + 1] == "delay" ? HeightWrite.DelayLod
                     : args[at + 1] == "batched" ? HeightWrite.Batched
                     : args[at + 1] == "server" ? HeightWrite.Server
                     : HeightWrite.Immediate;
            }
            Debug.Log("[UnityTerrainView] height writes: " + Mode);

            bool squareOfGrid = cells >= 32 && (cells & (cells - 1)) == 0 && originVertexX >= 0 && originVertexZ >= 0
                                && originVertexX + cells <= grid.CellsX && originVertexZ + cells <= grid.CellsZ;
            if (!squareOfGrid)
            {
                Debug.LogError(string.Format(
                    "UnityTerrainView needs a square 2^n+1 vertex grid; got {0}x{1}. " +
                    "Set CellsX = CellsZ = 32, 64, 128, ... to enable the comparison view.",
                    grid.VertsX, grid.VertsZ));
                Valid = false;
                return false;
            }

            _data = new TerrainData();
            _data.name = "P0 TerrainData (runtime, unsaved)";

            // Order matters: assigning heightmapResolution resets size back to default.
            _data.heightmapResolution = _cells + 1;
            _data.size = new Vector3(_cells * grid.CellSize, heightRange, _cells * grid.CellSize);

            // A terrain with no layers falls back to a render path that ignores the holes
            // texture, so holes silently do nothing. One flat layer puts it on the real
            // terrain shader and, incidentally, matches the mesh view's colour.
            BuildSurfaceLayer(surfaceColour);

            Terrain = gameObject.AddComponent<Terrain>();
            Terrain.terrainData = _data;
            Terrain.allowAutoConnect = false;
            Terrain.heightmapPixelError = 5f;   // Unity's default; the thing worth tuning

            BuildTerrainMaterial();

            TerrainCollider = gameObject.AddComponent<TerrainCollider>();
            TerrainCollider.terrainData = _data;

            transform.position = grid.Origin + new Vector3(_ox * grid.CellSize, 0f, _oz * grid.CellSize);

            _heights = new float[_cells + 1, _cells + 1];

            // Size the holes map from Unity rather than assuming it matches the cell grid.
            // It is normally heightmapResolution-1, but assuming that and being wrong makes
            // SetHoles throw, which looks identical to "holes do nothing".
            _holesRes = _data.holesResolution;
            _solid = new bool[_holesRes, _holesRes];
            for (int z = 0; z < _holesRes; z++)
                for (int x = 0; x < _holesRes; x++) _solid[z, x] = true;

            Valid = true;
            if (!deferHeightSync) Sync();

            Debug.Log(string.Format(
                "[UnityTerrainView] ready\n" +
                "  cells {0}x{1}   heightmapResolution {2}   holesResolution {3}\n" +
                "  shader = {4}   holes renderable = {5}",
                _cells, _cells, _data.heightmapResolution, _holesRes,
                ShaderName ?? "null", HolesRenderable));

            return true;
        }

        /// <summary>
        /// With materialTemplate left null, Unity renders through an internal default that
        /// does not sample the holes texture: a punched cell loses collision but keeps
        /// drawing. The built-in terrain shaders do clip, so assign one explicitly.
        /// </summary>
        void BuildTerrainMaterial()
        {
            // Through the library, not Shader.Find: the terrain shader is exactly the one
            // that cannot be forced into Always Included Shaders without crashing the build.
            _material = MaterialLibrary.Build("terrain", MaterialLibrary.TerrainSurface,
                                              MaterialLibrary.TerrainShaders);

            if (_material == null)
            {
                ShaderName = "none found";
                HolesRenderable = false;
                Debug.LogWarning("[UnityTerrainView] No terrain shader resolved. Holes will " +
                                 "remove collision but stay visible.");
                return;
            }

            _material.name = "P0 Terrain Material";
            Terrain.materialTemplate = _material;

            ShaderName = _material.shader.name;
            HolesRenderable = _material.HasProperty("_TerrainHolesTexture");

            if (!HolesRenderable)
                Debug.LogWarning("[UnityTerrainView] Shader '" + _material.shader.name +
                                 "' has no _TerrainHolesTexture; holes will not render.");
        }

        void BuildSurfaceLayer(Color colour)
        {
            _texture = new Texture2D(8, 8);
            _texture.name = "P0 Terrain Surface";
            var pixels = new Color[8 * 8];
            for (int i = 0; i < pixels.Length; i++) pixels[i] = colour;
            _texture.SetPixels(pixels);
            _texture.Apply();

            _layer = new TerrainLayer();
            _layer.name = "P0 Surface Layer";
            _layer.diffuseTexture = _texture;
            _layer.tileSize = new Vector2(4f, 4f);

            _data.terrainLayers = new[] { _layer };

            // Assigning layers leaves the alphamap zeroed, which renders as unpainted.
            // Weight the single layer fully so the surface is actually visible.
            _data.alphamapResolution = 32;
            var weights = new float[_data.alphamapResolution, _data.alphamapResolution, 1];
            for (int y = 0; y < _data.alphamapResolution; y++)
                for (int x = 0; x < _data.alphamapResolution; x++)
                    weights[y, x, 0] = 1f;

            _data.SetAlphamaps(0, 0, weights);
        }

        /// <summary>Push the grid's heights into the terrain. Called after every edit.</summary>
        public void Sync()
        {
            FillHeights(false);
        }

        void FillHeights(bool delayLod)
        {
            if (!Valid) return;

            var sw = System.Diagnostics.Stopwatch.StartNew();
            PrepareHeights();
            UploadHeights(delayLod);
            LastSyncMs = (float)sw.Elapsed.TotalMilliseconds;
        }

        /// <summary>
        /// This tile's square of the grid, in the 0..1 form the terrain wants, into our own array.
        ///
        /// Touches nothing but plain arrays and arithmetic, so a world of tiles can prepare all of
        /// them at once on several threads and upload them one after another afterwards.
        /// </summary>
        public void PrepareHeights()
        {
            if (!Valid) return;

            // Terrain stores normalised 0..1 heights scaled by size.y, so precision is
            // heightRange/65535 rather than a fixed step. Our own units survive the trip
            // only because heightRange is small; at 600 m the quantisation would be ~9 mm.
            float inv = 1f / _heightRange;

            for (int vz = 0; vz <= _cells; vz++)
            {
                for (int vx = 0; vx <= _cells; vx++)
                {
                    // Terrain's array is indexed [z, x], not [x, z].
                    _heights[vz, vx] = Mathf.Clamp01(_grid.GetMetres(_ox + vx, _oz + vz) * inv);
                }
            }
        }

        /// <summary>Hand what PrepareHeights worked out to the terrain. Main thread only.</summary>
        public void UploadHeights(bool delayLod)
        {
            if (!Valid) return;

            if (delayLod) _data.SetHeightsDelayLOD(0, 0, _heights);
            else _data.SetHeights(0, 0, _heights);
        }

        /// <summary>
        /// Rebuild what SetHeightsDelayLOD left out: the drawn level of detail and the collision
        /// under it. Paired with Initialise's deferHeightSync, for the one rebuild a world of tiles
        /// needs rather than one per tile.
        /// </summary>
        public void FlushHeights()
        {
            if (Valid) _data.SyncHeightmap();
        }

        /// <summary>
        /// Push only the vertices in a rectangle, inclusive. What every edit should call: the
        /// whole-map Sync above rewrote all 1025 x 1025 heights -- and re-cooked all of the
        /// terrain's collision -- for a change of a handful, which at a kilometre was 60 ms a raise.
        /// </summary>
        public void Sync(int vx0, int vz0, int vx1, int vz1)
        {
            if (!Valid) return;

            // Only the part of the rectangle this terrain draws. A seam vertex belongs to both tiles
            // either side of it, so each writes it.
            vx0 = Mathf.Max(_ox, vx0);
            vz0 = Mathf.Max(_oz, vz0);
            vx1 = Mathf.Min(_ox + _cells, vx1);
            vz1 = Mathf.Min(_oz + _cells, vz1);
            if (vx1 < vx0 || vz1 < vz0) return;

            var sw = System.Diagnostics.Stopwatch.StartNew();

            float inv = 1f / _heightRange;
            var region = new float[vz1 - vz0 + 1, vx1 - vx0 + 1];

            for (int vz = vz0; vz <= vz1; vz++)
                for (int vx = vx0; vx <= vx1; vx++)
                    region[vz - vz0, vx - vx0] = Mathf.Clamp01(_grid.GetMetres(vx, vz) * inv);

            if (Mode == HeightWrite.Immediate)
            {
                _data.SetHeights(vx0 - _ox, vz0 - _oz, region);
            }
            else
            {
                _data.SetHeightsDelayLOD(vx0 - _ox, vz0 - _oz, region);
                if (!_lodPending) _lodPendingSince = Time.unscaledTime;
                _lodPending = true;
            }

            LastSyncMs = (float)sw.Elapsed.TotalMilliseconds;
        }

        /// <summary>
        /// Punch or restore one cell -- the quad between four vertices, which is exactly
        /// what a terrain hole sample covers. This is the basis of the hybrid posture:
        /// heightmap surface, hole at the shaft mouth, generated geometry below.
        /// </summary>
        /// <summary>
        /// Set one cell solid or holed without pushing the change. Pair with CommitHoles:
        /// an excavation opens many cells at once, and calling SetHoles per cell uploads the
        /// whole mask every time.
        /// </summary>
        public void SetHole(int cx, int cz, bool solid)
        {
            if (!Valid) return;
            cx -= _ox;
            cz -= _oz;
            if (cx < 0 || cz < 0 || cx >= _cells || cz >= _cells) return;

            int hx = Mathf.Clamp(cx * _holesRes / _cells, 0, _holesRes - 1);
            int hz = Mathf.Clamp(cz * _holesRes / _cells, 0, _holesRes - 1);

            if (_solid[hz, hx] == solid) return;

            _solid[hz, hx] = solid;
            HoleCount += solid ? -1 : 1;

            _pendingMinX = Mathf.Min(_pendingMinX, hx);
            _pendingMinZ = Mathf.Min(_pendingMinZ, hz);
            _pendingMaxX = Mathf.Max(_pendingMaxX, hx);
            _pendingMaxZ = Mathf.Max(_pendingMaxZ, hz);
        }

        // The rectangle of hole samples changed since the last commit; empty when max < min.
        int _pendingMinX = int.MaxValue, _pendingMinZ = int.MaxValue, _pendingMaxX = -1, _pendingMaxZ = -1;

        /// <summary>
        /// Upload what SetHole changed, once: only the rectangle around the changed samples. The
        /// whole mask went up every time before -- a million samples, and the collision rebuilt
        /// across the whole terrain, for each dig -- plus a recount of every hole. Returns false
        /// if Unity rejected it.
        /// </summary>
        public bool CommitHoles()
        {
            if (!Valid) return false;
            if (_pendingMaxX < _pendingMinX) return true;

            int w = _pendingMaxX - _pendingMinX + 1;
            int h = _pendingMaxZ - _pendingMinZ + 1;
            var region = new bool[h, w];
            for (int z = 0; z < h; z++)
                for (int x = 0; x < w; x++)
                    region[z, x] = _solid[_pendingMinZ + z, _pendingMinX + x];

            int baseX = _pendingMinX, baseZ = _pendingMinZ;
            _pendingMinX = _pendingMinZ = int.MaxValue;
            _pendingMaxX = _pendingMaxZ = -1;

            try
            {
                _data.SetHoles(baseX, baseZ, region);   // false means hole
                LastHoleError = null;
            }
            catch (System.Exception e)
            {
                LastHoleError = e.GetType().Name;
                Debug.LogError(string.Format(
                    "[UnityTerrainView] SetHoles failed. holesResolution={0}, array={1}x{2}. {3}",
                    _holesRes, _solid.GetLength(0), _solid.GetLength(1), e));
                return false;
            }

            return true;
        }

        public bool ToggleHole(int cx, int cz)
        {
            if (!Valid) return false;
            cx -= _ox;
            cz -= _oz;
            if (cx < 0 || cz < 0 || cx >= _cells || cz >= _cells) return false;

            // Identity when holesResolution == cell count, which is the expected case.
            int hx = Mathf.Clamp(cx * _holesRes / _cells, 0, _holesRes - 1);
            int hz = Mathf.Clamp(cz * _holesRes / _cells, 0, _holesRes - 1);

            _solid[hz, hx] = !_solid[hz, hx];

            try
            {
                _data.SetHoles(0, 0, _solid);   // false means hole
                LastHoleError = null;
            }
            catch (System.Exception e)
            {
                _solid[hz, hx] = !_solid[hz, hx];   // roll back so state stays truthful
                LastHoleError = e.GetType().Name;
                Debug.LogError(string.Format(
                    "[UnityTerrainView] SetHoles failed. holesResolution={0}, array={1}x{2}. {3}",
                    _holesRes, _solid.GetLength(0), _solid.GetLength(1), e));
                return false;
            }

            if (!_logged) { _logged = true; LogDiagnostics(hx, hz); }

            RecountHoles();
            return true;
        }

        /// <summary>
        /// Printed once on the first hole. Distinguishes "the data never got set" from
        /// "the data is set but the material is not drawing it", which look the same.
        /// </summary>
        void LogDiagnostics(int hx, int hz)
        {
            Material m = Terrain.materialTemplate;

            Debug.Log(string.Format(
                "[UnityTerrainView] first hole punched\n" +
                "  cells {0}x{1}   heightmapResolution {2}   holesResolution {3}\n" +
                "  wrote sample [{4},{5}] -> IsHole readback = {6}\n" +
                "  materialTemplate = {7}   shader = {8}\n" +
                "  Terrain.enabled = {9}   TerrainCollider.enabled = {10}",
                _cells, _cells, _data.heightmapResolution, _holesRes,
                hx, hz, _data.IsHole(hx, hz),
                m == null ? "null (Unity built-in default)" : m.name,
                m == null || m.shader == null ? "-" : m.shader.name,
                Terrain.enabled, TerrainCollider.enabled));
        }

        void RecountHoles()
        {
            HoleCount = 0;
            for (int z = 0; z < _holesRes; z++)
                for (int x = 0; x < _holesRes; x++)
                    if (!_solid[z, x]) HoleCount++;
        }

        public void ClearHoles()
        {
            if (!Valid || HoleCount == 0) return;

            for (int z = 0; z < _holesRes; z++)
                for (int x = 0; x < _holesRes; x++) _solid[z, x] = true;

            _data.SetHoles(0, 0, _solid);
            HoleCount = 0;
            LastHoleError = null;
        }


        /// <summary>
        /// Show an imported surface instead of the flat colour, stretched once across the
        /// whole terrain so it lines up with the mesh view. Null restores the flat colour,
        /// otherwise pressing T would look like the texture had been lost.
        /// </summary>
        public void SetDiffuse(Texture2D diffuse, float spanX, float spanZ)
        {
            if (_layer == null) return;

            bool imported = diffuse != null;

            _layer.diffuseTexture = imported ? diffuse : _texture;
            _layer.tileSize = imported ? new Vector2(spanX, spanZ) : new Vector2(4f, 4f);
            // One texture across the whole world: a tile shows the part of it where the tile is.
            _layer.tileOffset = imported ? new Vector2(_ox * _grid.CellSize, _oz * _grid.CellSize) : Vector2.zero;

            // Reassigning the array is what makes the terrain pick the change up.
            if (_data != null) _data.terrainLayers = new[] { _layer };
        }

        void LateUpdate()
        {
            if (!_lodPending || Mode == HeightWrite.Server) return;
            if (Mode == HeightWrite.Batched && Time.unscaledTime - _lodPendingSince < BatchSeconds) return;

            FlushLod();
        }

        /// <summary>Run the level-of-detail rebuild the deferred writes have been saving up.</summary>
        public void FlushLod()
        {
            if (!_lodPending || !Valid) return;

            var sw = System.Diagnostics.Stopwatch.StartNew();
            _data.SyncHeightmap();
            float ms = (float)sw.Elapsed.TotalMilliseconds;

            _lodPending = false;
            LodFlushes++;
            LodFlushTotalMs += ms;
            LodFlushMaxMs = Mathf.Max(LodFlushMaxMs, ms);
        }

        void OnDestroy()
        {
            // All runtime-created, so nothing owns them but us.
            if (_data != null) Destroy(_data);
            if (_layer != null) Destroy(_layer);
            if (_texture != null) Destroy(_texture);
            if (_material != null) Destroy(_material);
        }
    }
}
