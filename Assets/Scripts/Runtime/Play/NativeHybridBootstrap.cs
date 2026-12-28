using UnityEngine;
using Terraform.Core;
using Terraform.Net;
using Terraform.Save;
using Terraform.Simulation;
using Terraform.Span;
using Terraform.View;

namespace Terraform.Play
{
    /// <summary>
    /// Builds the scene: Unity Terrain drawing the surface, spans below it where anything is dug,
    /// and a player with a tool. This is the composition root and nothing more -- the ground and its
    /// rules live in <see cref="TerrainWorld"/>, and each part of the scene in its own component:
    ///
    ///   TiledTerrainView    the surface, as one or more Unity Terrain tiles
    ///   SurfaceDressing     how the surface and dug faces look
    ///   DugGroundRenderer   brick meshes, terrain holes, the detail range
    ///   TerraformTool       aiming and clicks, turned into edits
    ///   PlayerRig           the player, camera, headlamp and viewpoints
    ///   NativeHybridHud     the readout
    ///
    /// Settings stay on this component because the scene has them serialized here.
    /// </summary>
    public sealed class NativeHybridBootstrap : MonoBehaviour
    {
        [Header("World")]
        public float WorldMetres = 64f;

        /// <summary>
        /// Heightmap spacing, and the scale a click works at, in one number: on a heightfield the
        /// VERTEX is the unit of work. Finer sampling was tried and abandoned -- a vertex too small
        /// to aim at forces addressing cells, which do not own their vertices.
        /// </summary>
        public float CellSize = 1f;

        public float StartHeight = 4f;
        public float FloorMetres = 0f;
        public float TerrainHeightRange = 64f;

        /// <summary>
        /// Underground storage spacing, cycled with C. 1 m is the true-cube look; 0.25 m is sixteen
        /// columns per square metre.
        /// </summary>
        public static readonly float[] ColumnSizes = { 1f, 0.5f, 0.25f };

        /// <summary>
        /// How finely the smooth shovel surface is drawn, in samples per cell: 4, 2, or 0 for the
        /// older grid-point surface and tools, kept so the two can be compared. Below zero chooses
        /// by world size. -surfaceDetail N on the command line.
        /// </summary>
        [System.NonSerialized] public int SurfaceDetail = -1;

        /// <summary>
        /// Runtime toggles are NonSerialized on purpose: Unity writes a public field into the scene
        /// the moment a component is added, so a default changed in code would leave an existing
        /// scene running whatever it was first given. That has cost this project three debugging rounds.
        /// </summary>
        [System.NonSerialized] public int ColumnSizeIndex = 0;
        public float ColumnSize { get { return ColumnSizes[Mathf.Clamp(ColumnSizeIndex, 0, ColumnSizes.Length - 1)]; } }

        public float BrickMetres = 4f;

        /// <summary>Cut a demonstration adit and drift on load. In the way on real imported terrain.</summary>
        public bool CarveTestMine;

        /// <summary>Stands in for the seed a server rolls once per world. Zero picks a fresh one.</summary>
        public uint OreSeed = 20260909u;

        /// <summary>
        /// A world baked with Terraform > Bake World, by name, loaded instead of sampling the scene's
        /// terrain. Empty samples live. -world NAME overrides it; -world live forces sampling.
        /// </summary>
        [Header("Ground source")]
        public string BakedWorld = "";

        public Vector2 SampleOrigin = Vector2.zero;
        public float SampleStride = 1f;
        public float SampleFloorMetres = 4f;
        public int DiffuseResolution = 1024;

        /// <summary>Words looked for in the source terrain's layer names, one per span material. Names survive regeneration; positions do not.</summary>
        public string TopsoilMatch = "grass";
        public string SubsoilMatch = "sand";
        public string RockMatch = "rock";

        /// <summary>Metres per texture tile on dug faces.</summary>
        public float DugTextureScale = 2f;

        [Header("Tools")]
        public float Reach = 5f;
        public float EyeHeight = 1.62f;

        /// <summary>Steepest ground allowed, as rise per run -- a slope, not a height.</summary>
        public float MaxSlope = 3f;

        /// <summary>0 leaves a sharp point where you clicked.</summary>
        public float Rounding;

        public float LabelRange = 3.5f;

        /// <summary>How far around the crosshair the shaded grid is drawn, in metres.</summary>
        [System.NonSerialized] public float GridRange = 7f;

        /// <summary>How far the camera sees, in metres. Trees stop at half of it; terrain past the base map distance is drawn from a cheaper texture.</summary>
        [System.NonSerialized] public float ViewDistance = 6000f;

        /// <summary>How far grass is drawn, or 0 for no grass at all. Unity caps it at 250 m.</summary>
        [System.NonSerialized] public float GrassDistance = 0f;

        /// <summary>Sea level override in world metres; -seaLevel N on the command line, -seaLevel none for no sea. NaN uses the baked world's.</summary>
        [System.NonSerialized] public float SeaLevelOverride = float.NaN;
        [System.NonSerialized] public bool NoSea;

        public WaterView Water { get; private set; }

        [System.NonSerialized] public bool ShowPanel = true;
        [System.NonSerialized] public bool ShowHeights = true;
        [System.NonSerialized] public bool ShowMarkers = true;

        /// <summary>Unity Terrain tiles per side; -terrainTiles N.</summary>
        [System.NonSerialized] public int TerrainTilesPerSide = 1;

        // ---- the parts --------------------------------------------------------------------------

        public TerrainWorld World { get; private set; }
        public TiledTerrainView TerrainView { get; private set; }
        public DugGroundRenderer DugGround { get; private set; }
        public TerraformTool Tool { get; private set; }
        public PlayerRig Rig { get; private set; }
        public bool Imported { get; private set; }

        /// <summary>The connection to a server, or null when playing alone.</summary>
        public NetClient Online { get; private set; }

        public HeightGrid Grid { get { return World != null ? World.Grid : null; } }
        public Camera Cam { get { return Rig != null ? Rig.Cam : null; } }

        // ---- for scripted runs (smoke test, scale test) ---------------------------------------

        public int InteractionCells { get { return World.InteractionCells; } }
        public bool InteractionCeded(int cx, int cz) { return World.InteractionCeded(cx, cz); }
        public string ScriptedTerraform(Vector3 eye, Vector3 forward, int direction) { return Tool.ScriptedTerraform(eye, forward, direction); }
        public string ScriptedMine(Vector3 eye, Vector3 forward) { return Tool.ScriptedMine(eye, forward); }
        public bool HoldPlayer { get { return Rig.Hold; } set { Rig.Hold = value; } }

        public string NearestOreReport()
        {
            return World != null && Rig != null && Rig.Player != null ? World.NearestOreReport(Rig.Player.transform.position) : null;
        }

        public static readonly Color GroundColour = new Color(0.36f, 0.44f, 0.28f);

        HeightGrid _grid;
        TerrainImport.Source _source;
        WorldBake _bake;
        bool _tilesChosen;
        WorldBakeData _bakeData;
        SurfaceDressing _dressing;
        Material[] _spanMaterials;
        Light _sun;
        SkyController _sky;
        PauseMenu _menu;
        VertexMarkers _markers;

        /// <summary>The shaded grid, which the readout borrows its colours from.</summary>
        public VertexMarkers Markers { get { return _markers; } }

        System.Diagnostics.Stopwatch _buildWatch;

        void Awake()
        {
            if (StartScreen.Needed)
            {
                gameObject.AddComponent<StartScreen>();
                enabled = false;
                return;
            }

            _buildWatch = System.Diagnostics.Stopwatch.StartNew();
            ReadCommandLine();

            SpanMeshBuilder.Surface = null;
            SpanMeshBuilder.Smooth = true;

            EnsureLight();
            BuildMaterials();
            long materialsMs = _buildWatch.ElapsedMilliseconds;

            BuildSurface();
            long surfaceMs = _buildWatch.ElapsedMilliseconds;

            if (TerrainView == null || !TerrainView.Valid)
            {
                Debug.LogError("[NativeHybrid] Unity Terrain would not initialise for this grid. Nothing else in this scene can work without it.");
                enabled = false;
                return;
            }

            Rig = new GameObject("PlayerRig").AddComponent<PlayerRig>();
            Tool = gameObject.AddComponent<TerraformTool>();
            Tool.Reach = Reach;

            BuildUnderground();
            long undergroundMs = _buildWatch.ElapsedMilliseconds;

            _sky = gameObject.AddComponent<SkyController>();
            _sky.Initialise(_sun, Cam);

            var markerGo = new GameObject("VertexMarkers");
            markerGo.transform.SetParent(transform, false);
            _markers = markerGo.AddComponent<VertexMarkers>();
            _markers.Range = GridRange;
            // Muted: the grid is there to be read past, not looked at.
            // One material carrying vertex colours: the grid shades itself by how far each point
            // stands from the height in focus, so a glance says what is level and what is not.
            _markers.Initialise(_grid, World.Hybrid.Ground, World.Shovels, MaterialLibrary.Build("grid", MaterialLibrary.GridLines, MaterialLibrary.GridLineShaders));

            gameObject.AddComponent<NativeHybridHud>().Scene = this;
            _menu = gameObject.AddComponent<PauseMenu>();
            if (NetMode.Server) gameObject.AddComponent<NetServer>().Scene = this;
            if (NetMode.Client && !NetMode.Swarm) Online = gameObject.AddComponent<NetClient>();
            if (Online != null) Online.Scene = this;

            Rig.GoTo(0);
            PutPlayerBack();

            Cursor.lockState = CursorLockMode.Locked;
            Cursor.visible = false;

            // What a player actually waits through. This scene's own share is the one we can tune;
            // the rest is Unity itself -- engine start, the scene, shaders, assets. In the editor the
            // clock runs from when the editor opened, so only a build can report the whole wait.
            if (Application.isEditor)
            {
                Debug.LogFormat("[NativeHybrid] ready to play, {0:0.00} s of it this scene's own work", _buildWatch.Elapsed.TotalSeconds);
            }
            else
            {
                Debug.LogFormat("[NativeHybrid] ready to play {0:0.00} s after launch; this scene took {1:0.00} s of that, Unity the other {2:0.00} s",
                                Time.realtimeSinceStartup, _buildWatch.Elapsed.TotalSeconds,
                                Time.realtimeSinceStartup - _buildWatch.Elapsed.TotalSeconds);
            }

            Debug.LogFormat("[NativeHybrid] startup: materials {0} ms, surface {1} ms, underground {2} ms, the rest {3} ms",
                            materialsMs, surfaceMs - materialsMs, undergroundMs - surfaceMs,
                            _buildWatch.ElapsedMilliseconds - undergroundMs);
        }

        void ReadCommandLine()
        {
            WorldFolder = NetMode.Client ? null : NetMode.SaveFolder ?? Argument("-worldSave");
            // Play in the editor keeps a world of its own, as a built game does. Terraform > Saved Worlds starts another.
            if (WorldFolder == null && Application.isEditor && !Application.isBatchMode && !NetMode.On) WorldFolder = Worlds.Folder("Editor");

            string[] args = System.Environment.GetCommandLineArgs();
            if (NetMode.On) CarveTestMine = false;   // a server's ground starts as the map, and so must a player's

            int sizeArg = System.Array.IndexOf(args, "-worldMetres");
            float size;
            if (sizeArg >= 0 && sizeArg + 1 < args.Length &&
                float.TryParse(args[sizeArg + 1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out size))
            {
                WorldMetres = size;
            }

            int worldArg = System.Array.IndexOf(args, "-world");
            if (worldArg >= 0 && worldArg + 1 < args.Length)
            {
                BakedWorld = args[worldArg + 1] == "live" ? "" : args[worldArg + 1];
            }

            if (NetMode.World != null) BakedWorld = NetMode.World;

            int seaArg = System.Array.IndexOf(args, "-seaLevel");
            float sea;
            if (seaArg >= 0 && seaArg + 1 < args.Length)
            {
                if (args[seaArg + 1] == "none") NoSea = true;
                else if (float.TryParse(args[seaArg + 1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out sea)) SeaLevelOverride = sea;
            }

            int detailArg = System.Array.IndexOf(args, "-surfaceDetail");
            int detail;
            if (detailArg >= 0 && detailArg + 1 < args.Length && int.TryParse(args[detailArg + 1], out detail)) SurfaceDetail = Mathf.Max(0, detail);

            int tilesArg = System.Array.IndexOf(args, "-terrainTiles");
            int tiles;
            if (tilesArg >= 0 && tilesArg + 1 < args.Length && int.TryParse(args[tilesArg + 1], out tiles) && tiles > 0)
            {
                TerrainTilesPerSide = tiles;
                _tilesChosen = true;
            }
        }

        // ---- construction ------------------------------------------------------------------------

        /// <summary>The height grid, filled from the source terrain, and the tiles that draw it.</summary>
        void BuildSurface()
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            _ore = null;   // new ground, new veins
            MapFingerprint = 0UL;

            if (!LoadBake())
            {
                int cells = Mathf.RoundToInt(WorldMetres / CellSize);
                var origin = new Vector3(-WorldMetres * 0.5f, 0f, -WorldMetres * 0.5f);
                _grid = new HeightGrid(cells, cells, CellSize, origin, StartHeight);
            }

            ChooseSurfaceDetail();

            if (!TiledTerrainView.SupportsGrid(_grid, TerrainTilesPerSide))
            {
                Debug.LogErrorFormat("[NativeHybrid] {0} cells cannot make {1} x {1} terrain tiles: each must be a power of two of 32 or more.",
                                     _grid.CellsX, TerrainTilesPerSide);
            }

            // Printed every run on purpose: a serialized value outliving its default shows up here as
            // a number, not as the tool quietly behaving as it did last week.
            Debug.LogFormat("[NativeHybrid] {0} m across at {1} m spacing, {2} vertices, {3} x {3} terrain tiles",
                            WorldMetres, CellSize, _grid.VertsX, TerrainTilesPerSide);

            if (_bake == null) ImportSource();
            if (_bake == null && WorldFolder != null) MapFingerprint = _grid.Fingerprint();
            long groundMs = watch.ElapsedMilliseconds;

            var root = new GameObject("NativeTerrain");
            root.transform.SetParent(transform, false);

            TerrainView = root.AddComponent<TiledTerrainView>();
            TerrainView.Initialise(_grid, TerrainHeightRange, GroundColour, TerrainTilesPerSide, TerrainWorld.GroundFor(_grid, SurfaceDetail));

            _dressing = new SurfaceDressing(TerrainView, _grid, _spanMaterials);
            if (Imported && TerrainView.Valid)
            {
                var options = new SurfaceDressing.Options
                {
                    SampleOrigin = SampleOrigin,
                    SampleStride = SampleStride,
                    DiffuseResolution = DiffuseResolution,
                    GroundColour = GroundColour,
                    TopsoilMatch = TopsoilMatch,
                    SubsoilMatch = SubsoilMatch,
                    RockMatch = RockMatch,
                    DugTextureScale = DugTextureScale,
                };

                if (_bake != null)
                {
                    _dressing.Dress(_bake, _bakeData, options);
                    _bakeData.ReleasePaint();

                    if (SurfaceDressing.HasGraphics)
                    {
                        var trees = System.Diagnostics.Stopwatch.StartNew();
                        int planted = WorldTrees.Plant(TerrainView, _grid, _bake, Mathf.Min(ViewDistance * 0.5f, Look.TreeDistance));
                        Debug.LogFormat("[NativeHybrid] {0} trees planted in {1} ms", planted, trees.ElapsedMilliseconds);

                        if (GrassDistance > 0f)
                        {
                            var grass = System.Diagnostics.Stopwatch.StartNew();
                            long density = WorldDetails.Plant(TerrainView, _bake, GrassDistance);
                            Debug.LogFormat("[NativeHybrid] grass laid in {0} ms (total density {1}, drawn to {2} m)", grass.ElapsedMilliseconds, density, GrassDistance);
                        }
                    }
                }
                else
                {
                    _dressing.Dress(_source, options);
                }
            }

            Debug.LogFormat("[NativeHybrid] ground from {0}: heights {1} ms, surface total {2} ms",
                            _bake != null ? "baked world '" + _bake.name + "'" : "live sampling", groundMs, watch.ElapsedMilliseconds);
        }

        /// <summary>
        /// Settle how finely the surface is drawn, and never store underground columns coarser than
        /// that: a column's edge is straight, so one spanning two samples would leave a crack where
        /// the ground between them bends.
        /// </summary>
        void ChooseSurfaceDetail()
        {
            if (SurfaceDetail < 0) SurfaceDetail = WorldMetres <= 1024f ? 4 : 2;
            if (SurfaceDetail > 0) SurfaceDetail = SurfaceDetail >= 4 ? 4 : SurfaceDetail >= 2 ? 2 : 1;

            // Unity Terrain stops at 4097 samples across.
            while (SurfaceDetail > 1 && _grid.CellsX / TerrainTilesPerSide * SurfaceDetail > 4096) SurfaceDetail /= 2;

            ColumnSizeIndex = Mathf.Max(ColumnSizeIndex, CoarsestColumnIndex);
        }

        /// <summary>The coarsest entry of ColumnSizes that still meets the surface exactly.</summary>
        int CoarsestColumnIndex { get { return SurfaceDetail >= 4 ? 2 : SurfaceDetail == 2 ? 1 : 0; } }

        /// <summary>
        /// The baked world named in BakedWorld, if there is one: heights straight into the grid, and the
        /// world's size and spacing taken from the bake, not from this component.
        /// </summary>
        bool LoadBake()
        {
            _bake = null;
            _bakeData = null;
            if (string.IsNullOrEmpty(BakedWorld)) return false;

            WorldBake bake = WorldBake.Find(BakedWorld);
            if (bake == null || bake.Data == null)
            {
                Debug.LogErrorFormat("[NativeHybrid] no baked world '{0}' under Resources/{1}; sampling the scene instead.", BakedWorld, WorldBake.Folder);
                return false;
            }

            _bake = bake;
            _bakeData = bake.Load(SurfaceDressing.HasGraphics);
            _grid = _bakeData.BuildGrid();
            MapFingerprint = NetMode.On || WorldFolder != null ? _bakeData.Fingerprint() : 0UL;

            WorldMetres = _bakeData.SpanX;
            CellSize = _bakeData.CellSize;

            // A kilometre-scale world as one terrain rebuilds all of it on every edit; tiles of 1024
            // cells are what the scale tests settled on. -terrainTiles still wins.
            if (!_tilesChosen) TerrainTilesPerSide = Mathf.Max(1, _bakeData.CellsX / 1024);
            if (_bakeData.HeightRange > TerrainHeightRange)
            {
                Debug.LogFormat("[NativeHybrid] terrain height range raised from {0} to {1} m to hold the baked world", TerrainHeightRange, _bakeData.HeightRange);
                TerrainHeightRange = _bakeData.HeightRange;
            }

            // Anything authored in this scene would sit inside the world and collide with the player.
            TerrainImport.Hide(TerrainImport.Capture());

            Imported = true;
            return true;
        }

        /// <summary>Sample any Unity Terrain already in the scene into the grid, or fall back to the demo hill.</summary>
        void ImportSource()
        {
            _source = TerrainImport.Capture();

            if (_source == null || !_source.Valid)
            {
                DemoTerrain.Apply(_grid, StartHeight);
                return;
            }

            SampleStride = Mathf.Max(0.01f, SampleStride);

            float offset = TerrainImport.FitOffset(_source, SampleOrigin, SampleStride, _grid.CellsX, _grid.CellsZ, CellSize, SampleFloorMetres);
            TerrainImport.Apply(_grid, _source, SampleOrigin, SampleStride, offset);

            TerrainImport.Splat splat = TerrainImport.Splat.Build(_source);
            if (splat == null)
                Debug.LogWarning("[NativeHybrid] no splatmap read, so the strata under every column will be identical.");

            TerrainImport.Hide(_source);
            Imported = true;
        }

        /// <summary>
        /// Everything below the surface: the world's spans and rules, and what draws them. Built again
        /// when the column size changes -- spacing is fixed when the span store is made -- which loses
        /// anything dug, the honest cost of comparing the two looks on the same ground.
        /// </summary>
        void BuildUnderground()
        {
            if (DugGround != null) Destroy(DugGround.gameObject);
            TerrainView.ClearHoles();

            World = new TerrainWorld(_grid, new TerrainWorldSettings
            {
                CellSize = CellSize,
                ColumnSize = ColumnSize,
                SurfaceDetail = SurfaceDetail,
                CeilingMetres = TerrainHeightRange,
                BrickMetres = BrickMetres,
                FloorMetres = FloorMetres,
                MaxSlope = MaxSlope,
                Rounding = Rounding,
                OreSeed = OreSeed,
                TopsoilMatch = TopsoilMatch,
                SubsoilMatch = SubsoilMatch,
                RockMatch = RockMatch,
            });

            if (_bakeData != null && _bakeData.SplatResolution > 0) World.DominantLayerAt = _bakeData.DominantLayerAt;
            else if (_dressing.HasPaint) World.DominantLayerAt = _dressing.DominantLayerAt;

            var dugGo = new GameObject("DugGround");
            dugGo.transform.SetParent(transform, false);
            DugGround = dugGo.AddComponent<DugGroundRenderer>();
            DugGround.Initialise(World, TerrainView, _spanMaterials);

            if (Heatmap == null)
            {
                var heatGo = new GameObject("Ore Heatmap");
                heatGo.transform.SetParent(transform, true);   // its cubes are placed in the world, and this object may not be at its origin
                Heatmap = heatGo.AddComponent<OreHeatmap>();
            }
            Heatmap.Initialise(World);

            // Sited either way: the viewpoints need somewhere to stand, and the fallback ore body
            // is placed relative to it.
            var watch = System.Diagnostics.Stopwatch.StartNew();
            DemoMine.Site site = DemoMine.ChooseSite(World);
            long siteMs = watch.ElapsedMilliseconds;

            DemoMine.PlaceOreBody(World, site);
            long bodyMs = watch.ElapsedMilliseconds;

            SettleOre();
            long fieldMs = watch.ElapsedMilliseconds;

            World.FindDeposits();
            Debug.LogFormat("[NativeHybrid] underground: site {0} ms, ore body {1} ms, ore field {2} ms, finding deposits {3} ms",
                            siteMs, bodyMs - siteMs, fieldMs - bodyMs, watch.ElapsedMilliseconds - fieldMs);

            OpenSave();
            if (CarveTestMine && (Save == null || !Save.Restored))
            {
                DemoMine.Carve(World, site);
                TerrainView.Sync();
            }

            Rig.Build(World, TerrainView, DugGround, EyeHeight);
            Rig.Cam.farClipPlane = ViewDistance;
            BuildWater();
            bool hasSpawn;
            Vector3 spawn;
            float spawnYaw;
            ChooseSpawn(out hasSpawn, out spawn, out spawnYaw);
            Rig.SetViews(site, hasSpawn, spawn, spawnYaw);
            JoinAt = hasSpawn ? spawn : new Vector3(site.X - 2.5f, 0f, site.Z);
            JoinYaw = hasSpawn ? spawnYaw : 90f;

            Tool.Initialise(World, TerrainView, DugGround, Rig.Cam);
            RedrawRestored();

            if (Save == null || !Save.Restored) World.CheckSeam();      // a look at how the world was built; in an old one it takes half a minute
            DugGround.Flush();
            DugGround.SyncAllHoles();
        }

        /// <summary>Where a server puts people who join.</summary>
        public Vector3 JoinAt { get; private set; }
        public float JoinYaw { get; private set; }

        /// <summary>This world's veins, laid once. Kept across a rebuild of the underground.</summary>
        OreField _ore;

        /// <summary>
        /// Lay the veins the first time this world is made, and use those same ones ever after.
        ///
        /// With -worldSave FOLDER they are kept there: a new folder gets a private random seed (or
        /// -oreSeed N) and a file, and every later start reads the file and never lays them again.
        /// </summary>
        void SettleOre()
        {
            // A player's machine is never given the veins, only what shows on walls that are open.
            if (NetMode.Client) return;

            string folder = WorldFolder;
            string path = folder == null ? null : System.IO.Path.Combine(folder, "ore.map");

            if (_ore == null && path != null && System.IO.File.Exists(path))
            {
                // A damaged file stops the server. Laying new veins over a world in play would be worse.
                string map;
                ulong fingerprint;
                try
                {
                    using (var file = System.IO.File.OpenRead(path)) _ore = OreField.Read(file, out map, out fingerprint);
                }
                catch (System.Exception e)
                {
                    throw CannotOpen("its ore map cannot be read: " + e.Message);
                }
                Debug.LogFormat("[NativeHybrid] ore: {0} veins read from {1}", _ore.Veins, path);

                if (map != MapName || fingerprint != MapFingerprint)
                    Debug.LogWarningFormat("[NativeHybrid] the ore was laid in map '{0}' ({1:x16}) and this is '{2}' ({3:x16}). The veins stay as they were.",
                                           map, fingerprint, MapName, MapFingerprint);
            }

            if (_ore != null)
            {
                World.UseOre(_ore);
                return;
            }

            if (path != null && WorldSave.Exists(folder)) throw CannotOpen("its ore map is missing, and laying new veins would change a world already dug");

            if (path != null || NetMode.Server)
            {
                uint chosen;
                World.Settings.OreSeed = uint.TryParse(Argument("-oreSeed"), out chosen) && chosen != 0u ? chosen : PrivateSeed();
            }

            World.BuildOreField();
            _ore = World.Hybrid.Ore;
            if (path == null) return;

            // Written beside, then moved into place, so a crash cannot leave half a file under the real name.
            System.IO.Directory.CreateDirectory(folder);
            string part = path + ".part";
            using (var file = System.IO.File.Create(part)) _ore.Write(file, MapName, MapFingerprint);
            System.IO.File.Move(part, path);
            Debug.LogFormat("[NativeHybrid] ore: {0} veins laid and saved to {1}", _ore.Veins, path);
        }

        // ---- saving -----------------------------------------------------------------------------------

        /// <summary>Where this world is kept, or null when it is not.</summary>
        public string WorldFolder { get; private set; }

        /// <summary>The world on disk, or null when it is not kept. A server writes to it itself, before it answers anyone.</summary>
        public WorldSave Save { get; private set; }

        ulong _me;
        int _savedEdits;
        float _nextPlace;
        Vector3 _savedAt;
        bool _saveFailed;

        void OpenSave()
        {
            if (WorldFolder == null) return;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            WorldSave.SmallestMerge = NetMode.Number("-saveMergeKb", (int)(WorldSave.SmallestMerge >> 10)) * 1024L;     // small, to test merging
            try { Save = new WorldSave(WorldFolder, World, MapName, MapFingerprint); }
            catch (System.Exception e) when (e is System.IO.IOException || e is System.UnauthorizedAccessException || e is System.IO.InvalidDataException)
            {
                throw CannotOpen(e.Message);
            }

            if (Save.Restored)
                Debug.LogFormat("[NativeHybrid] world put back from {0} in {1} ms: {2} plots, {3} columns, {4} blocks", WorldFolder, watch.ElapsedMilliseconds,
                                Save.RestoredPlots.Count, World.Hybrid.MaterialisedColumns, World.Hybrid.Blocks.ChangedBlocks);
            else Debug.LogFormat("[NativeHybrid] new world, kept in {0}", WorldFolder);
            if (Save.MapChanged)
                Debug.LogWarningFormat("[NativeHybrid] the map has changed since this world was saved. {0} worked place(s) differ from it and kept their shape; they are listed in '{1}'.",
                                       Save.Clashes.Count, System.IO.Path.Combine(WorldFolder, "map changes to check.txt"));
        }

        /// <summary>
        /// A save that cannot be read stops the world from opening. Starting it anyway would bury what is in it
        /// under new ground.
        /// </summary>
        System.Exception CannotOpen(string why)
        {
            string said = "The world in " + WorldFolder + " was not opened: " + why;
            Debug.LogError("[NativeHybrid] " + said);
            enabled = false;
            if (StartScreen.Used) StartScreen.Back(said);
            else Application.Quit(2);
            return new System.InvalidOperationException(said);
        }

        /// <summary>Bring the drawn surface up to date with what was put back, a patch at a time: a whole 4 km of it takes seconds.</summary>
        void RedrawRestored()
        {
            if (Save == null || Save.RestoredPlots.Count == 0) return;
            const int patch = 64;
            var patches = new System.Collections.Generic.Dictionary<int, RectInt>();
            foreach (int i in Save.RestoredPlots)
            {
                int vx = i % _grid.VertsX, vz = i / _grid.VertsX, key = vz / patch * _grid.VertsX + vx / patch;
                RectInt r;
                if (!patches.TryGetValue(key, out r)) r = new RectInt(vx, vz, 0, 0);
                r.SetMinMax(Vector2Int.Min(r.min, new Vector2Int(vx, vz)), Vector2Int.Max(r.max, new Vector2Int(vx, vz)));
                patches[key] = r;
            }
            foreach (RectInt r in patches.Values)
                TerrainView.Sync(Mathf.Max(0, r.xMin - 2), Mathf.Max(0, r.yMin - 2), Mathf.Min(_grid.CellsX, r.xMax + 2), Mathf.Min(_grid.CellsZ, r.yMax + 2));
        }

        /// <summary>Playing alone: back where they were, with what they had.</summary>
        void PutPlayerBack()
        {
            if (Save == null || NetMode.On) return;
            _me = WorldSave.PlayerKey(NetMode.Secret, NetMode.PlayerName);
            _savedAt = Rig.Player.transform.position;
            SavedPlayer p = Save.PlayerOf(_me);
            if (p == null) return;
            Tool.Pack.Set(p.Units);
            _savedAt = StandAgain(p.Feet);
            Rig.Place(_savedAt, p.Yaw);
        }

        /// <summary>Playing alone, every frame that changed something. A server does its own.</summary>
        void LateUpdate()
        {
            if (Save == null || NetMode.On || _saveFailed) return;
            bool dug = Tool.Edits != _savedEdits, place = Time.unscaledTime >= _nextPlace;
            if (place) _nextPlace = Time.unscaledTime + 5f;
            if (dug || place && (Rig.Player.transform.position - _savedAt).sqrMagnitude > 0.25f) NoteMe();
            _savedEdits = Tool.Edits;

            try { Save.Commit(); }
            catch (System.Exception e) when (e is System.IO.IOException || e is System.UnauthorizedAccessException)
            {
                _saveFailed = true;
                Debug.LogError("[NativeHybrid] this world can no longer be saved: " + e.Message);
            }
        }

        /// <summary>Something the player must be told while they play, or null.</summary>
        public string SaveTrouble { get { return _saveFailed ? "THIS WORLD IS NO LONGER BEING SAVED. The disk may be full. Nothing from now on will be kept." : null; } }

        void NoteMe()
        {
            _savedAt = Rig.Player.transform.position;
            Save.Note(_me, NetMode.PlayerName, Tool.Pack, _savedAt, Rig.Player.Yaw);
        }

        void OnApplicationQuit()
        {
            if (Save != null && !NetMode.On && !_saveFailed && Rig != null && Rig.Player != null) NoteMe();
        }

        void OnDestroy()
        {
            SpanMeshBuilder.Surface = null;
            if (_dressing != null) _dressing.Dispose();
            CloseSave();
        }

        void CloseSave()
        {
            if (Save == null) return;
            if (!NetMode.On && !_saveFailed && Rig != null && Rig.Player != null) NoteMe();
            try { Save.Dispose(); }
            catch (System.Exception e) when (e is System.IO.IOException || e is System.UnauthorizedAccessException)
            {
                Debug.LogError("[NativeHybrid] the last few moments could not be saved: " + e.Message);
            }
            Save = null;
        }

        /// <summary>On the ground above a point, or down the shaft if it has been dug open.</summary>
        public Vector3 Stand(Vector3 at)
        {
            at.y = World.GroundMetresAt(at.x, at.z);
            while (at.y > World.Settings.FloorMetres + 0.1f && !World.SolidAt(at + Vector3.down * 0.1f)) at.y -= 0.1f;
            at.y += 0.3f;
            return at;
        }

        /// <summary>Where someone last stood, unless there is ground there now: the map may have changed, or a roof been filled.</summary>
        public Vector3 StandAgain(Vector3 feet)
        {
            for (float up = 0.2f; up < 1.8f; up += 0.2f) if (World.SolidAt(feet + Vector3.up * up)) return Stand(feet);
            return feet + Vector3.up * 0.05f;
        }

        /// <summary>Which map the ground came from, and which version of it.</summary>
        public string MapName { get { return _bake != null ? _bake.name : "live"; } }
        public ulong MapFingerprint { get; private set; }

        static uint PrivateSeed()
        {
            var bytes = new byte[4];
            using (var random = System.Security.Cryptography.RandomNumberGenerator.Create()) random.GetBytes(bytes);
            uint seed = System.BitConverter.ToUInt32(bytes, 0);
            return seed == 0u ? 1u : seed;
        }

        static string Argument(string name)
        {
            string[] args = System.Environment.GetCommandLineArgs();
            int i = System.Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }

        /// <summary>A Player Spawn in this scene, else the baked world's, else none (the demo mine views).</summary>
        void ChooseSpawn(out bool has, out Vector3 at, out float yaw)
        {
            PlayerSpawn marker = PlayerSpawn.Find();
            if (marker != null)
            {
                has = true;
                at = marker.transform.position;
                yaw = marker.Yaw;
            }
            else if (_bake != null && _bake.HasSpawn)
            {
                has = true;
                at = _bake.Spawn;
                yaw = _bake.SpawnYaw;
            }
            else
            {
                has = false;
                at = Vector3.zero;
                yaw = 0f;
                return;
            }

            bool inside = at.x >= _grid.Origin.x && at.z >= _grid.Origin.z
                       && at.x <= _grid.Origin.x + _grid.CellsX * _grid.CellSize && at.z <= _grid.Origin.z + _grid.CellsZ * _grid.CellSize;
            if (!inside)
            {
                Debug.LogWarningFormat("[NativeHybrid] player spawn at ({0:0}, {1:0}) is outside the world ({2:0}..{3:0}); ignoring it",
                                       at.x, at.z, _grid.Origin.x, _grid.Origin.x + _grid.CellsX * _grid.CellSize);
                has = false;
                return;
            }

            Debug.LogFormat("[NativeHybrid] player spawns at ({0:0.0}, {1:0.0}) facing {2:0} degrees, from {3}",
                            at.x, at.z, yaw, marker != null ? "the Player Spawn in this scene" : "the baked world");
        }

        /// <summary>The sea, if the baked world has one or a level was given. Built once; the level does not move.</summary>
        void BuildWater()
        {
            if (Water != null || NoSea || Rig.Cam == null) return;

            float level = float.NaN;
            if (!float.IsNaN(SeaLevelOverride)) level = SeaLevelOverride;
            else if (_bake != null && _bake.HasSea) level = _bake.SeaLevel;
            if (float.IsNaN(level)) return;

            var go = new GameObject("Sea");
            go.transform.SetParent(transform, false);
            Water = go.AddComponent<WaterView>();

            Vector3 centre = _grid.Origin + new Vector3(_grid.CellsX * _grid.CellSize * 0.5f, 0f, _grid.CellsZ * _grid.CellSize * 0.5f);
            if (!Water.Initialise(level, centre, _grid.CellsX * _grid.CellSize, Rig.Cam))
            {
                Destroy(go);
                Water = null;
            }
        }

        // ---- per frame ------------------------------------------------------------------------------

        void Update()
        {
            // Where the view is, before anything this frame aims the camera somewhere else.
            if (Cam != null) DugGround.Viewer = Cam.transform.position;
            DugGround.UpdateDetailRange();

            if (InputCompat.EscapePressed && _menu != null) _menu.Toggle();

            if (_menu != null && _menu.IsOpen)
            {
                Rig.Tick(true);
                return;
            }

            if (InputCompat.ToggleGridPressed) ShowHeights = !ShowHeights;
            if (InputCompat.MarkersPressed) ShowMarkers = !ShowMarkers;
            if (InputCompat.PanelPressed) ShowPanel = !ShowPanel;

            if (InputCompat.SpanResolutionPressed && Save != null) Tool.SetNote("block size is fixed in a saved world");
            else if (InputCompat.SpanResolutionPressed && !NetMode.On)
            {
                ColumnSizeIndex = ColumnSizeIndex + 1 < ColumnSizes.Length ? ColumnSizeIndex + 1 : CoarsestColumnIndex;
                BuildUnderground();
                Rig.GoTo(0);
            }

            if (InputCompat.SmoothPressed)
            {
                SpanMeshBuilder.Smooth = !SpanMeshBuilder.Smooth;
                DugGround.RebuildAll();
            }

            if (InputCompat.HeatmapPressed && Online == null) ShowHeatmap = !ShowHeatmap;
            if (InputCompat.DepositPressed)
            {
                if (Online != null) Online.AskNextVein();
                else Tool.SetNote(Rig.GoToNextDeposit());
            }

            if (_markers != null)
            {
                _markers.Show = ShowMarkers && Tool.Doing == TerraformTool.Job.Terraform;

                if (Tool.HasTarget)
                {
                    // Everything is measured from the spot in focus: the level a pad is working
                    // toward when one is locked, otherwise the ground under the crosshair.
                    _markers.SetFocus(Tool.TargetVx, Tool.TargetVz, Tool.FocusRaw);

                    // The highlight is whatever this click would write: the brush's square of
                    // vertices, or the pad's corners.
                    if (World.Shovels)
                    {
                        // The one plot a click works, or every plot of the area being levelled.
                        LevelSite site = Tool.CurrentSite;
                        if (Tool.Tool == TerraformTool.SurfaceTool.Level) _markers.SetFootprint(site.X0, site.Z0, site.Size, site.Size);
                        else _markers.SetFootprint(Tool.TargetVx, Tool.TargetVz, 1, 1);
                    }
                    else if (Tool.Tool == TerraformTool.SurfaceTool.Level)
                    {
                        int cx0, cz0, cells;
                        Tool.LevelPad(out cx0, out cz0, out cells);
                        _markers.SetFootprint(cx0, cz0, cells + 1, cells + 1);
                    }
                    else
                    {
                        int radius = Tool.BrushRadius;
                        _markers.SetFootprint(Tool.TargetVx - radius, Tool.TargetVz - radius, radius * 2 + 1, radius * 2 + 1);
                    }
                }
            }

            if (InputCompat.SkyPressed && _sky != null) _sky.Next();
            if (InputCompat.HolePressed && Online == null) Rig.NextView();

            // The LOD test: raising pixel error simplifies the terrain but not the ceded patches, so
            // if the seam is going to open it opens here, and only at a distance.
            if (InputCompat.PixelErrorUpPressed) TerrainView.PixelError = Mathf.Min(TerrainView.PixelError + 5f, 200f);
            if (InputCompat.PixelErrorDownPressed) TerrainView.PixelError = Mathf.Max(TerrainView.PixelError - 5f, 1f);

            Tool.HandleInput();
            Rig.Tick(false);
            Heatmap.Tick(Cam.transform.position, ShowHeatmap, Tool.Edits);
        }

        /// <summary>
        /// Every ore block nearby, drawn through the ground. A development view: it shows what a player
        /// is meant to find out by digging, so it must not reach a real client.
        /// </summary>
        [System.NonSerialized] public bool ShowHeatmap;

        public OreHeatmap Heatmap { get; private set; }

        // ---- scene furniture ----------------------------------------------------------------------

        void BuildMaterials()
        {
            // Its own material per span material: these only ever appear on cut faces, which want
            // dug earth, not lawn.
            _spanMaterials = new Material[SpanMaterials.Slots];
            for (int i = 0; i < SpanMaterials.Count; i++) _spanMaterials[i] = Lit(SpanMaterials.Colours[i]);

            // Rock with some ore in it: flat colours part way between the two, until the textures arrive.
            for (byte ore = SpanMaterials.FirstOre; ore <= SpanMaterials.LastOre; ore++)
                for (int band = 1; band <= 2; band++)
                    _spanMaterials[SpanMaterials.OreSlot(band, ore)] =
                        Lit(Color.Lerp(SpanMaterials.Colours[SpanMaterials.Rock], SpanMaterials.Colours[ore], band * 0.3f));
        }

        static Material Unlit(Color colour)
        {
            Material m = MaterialLibrary.Build("marker", MaterialLibrary.Unlit, MaterialLibrary.UnlitShaders);
            if (m == null) return null;

            if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", colour);
            if (m.HasProperty("_Color")) m.SetColor("_Color", colour);
            return m;
        }

        internal static Material Lit(Color colour)
        {
            Material m = MaterialLibrary.Build("native hybrid", MaterialLibrary.Lit, MaterialLibrary.LitShaders);
            if (m == null) return null;

            if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", colour);
            if (m.HasProperty("_Color")) m.SetColor("_Color", colour);
            if (m.HasProperty("_Glossiness")) m.SetFloat("_Glossiness", 0.03f);
            if (m.HasProperty("_Smoothness")) m.SetFloat("_Smoothness", 0.03f);   // URP's name for the same thing
            if (m.HasProperty("_Metallic")) m.SetFloat("_Metallic", 0f);
            return m;
        }

        void EnsureLight()
        {
            foreach (Light existing in FindObjectsByType<Light>(FindObjectsSortMode.None))
            {
                if (existing.type != LightType.Directional) continue;
                _sun = existing;
                return;
            }

            var go = new GameObject("Sun");
            _sun = go.AddComponent<Light>();
            _sun.type = LightType.Directional;
            _sun.shadows = LightShadows.Soft;
        }
    }
}
