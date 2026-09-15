using System.Collections.Generic;
using System.Globalization;
using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Terraform.Core;
using Terraform.Play;
using Terraform.View;

namespace Terraform.EditorTools
{
    /// <summary>
    /// Reads the terrain in a scene once and saves it as a baked world: every vertex height, the
    /// paint, which layer is heaviest where, and the flattened surface texture. The game then loads
    /// that by name instead of sampling terrain every launch -- and a build no longer needs the
    /// source terrain in it at all.
    ///
    /// Any generator works as a source, because what is read is a Unity Terrain: Gaia, Gaea through a
    /// heightmap import, the built-in tools. Several tiles are read as one world.
    ///
    /// From the menu: open the scene holding the terrain and use Terraform > Bake World From Open
    /// Scene. The window it samples comes from the Native Hybrid component in that scene if there is
    /// one (world size, spacing, sample origin, stride, floor), otherwise defaults.
    ///
    /// From the command line:
    ///
    ///   Unity.exe -batchmode -quit -projectPath . -executeMethod Terraform.EditorTools.WorldBaker.BakeFromCommandLine
    ///             [-bakeScene Assets/Scenes/X.unity] [-bakeName NAME] [-worldMetres 4096] [-cellSize 1]
    ///             [-sampleOrigin X,Z] [-stride 1] [-floor 4] [-splatResolution 2048] [-diffuseResolution 2048]
    ///             [-assignTo Assets/Scenes/NativeHybrid.unity]
    ///
    /// Launch the game on it with -world NAME, or set Baked World on the component.
    /// </summary>
    public static class WorldBaker
    {
        const string OutputFolder = "Assets/Resources/" + WorldBake.Folder;

        public struct Settings
        {
            public string Name;
            public float WorldMetres;
            public float CellSize;
            public Vector2 SampleOrigin;
            public float Stride;
            public float FloorMetres;
            public int SplatResolution;     // 0 picks one
            public int DiffuseResolution;
        }

        [MenuItem("Terraform/Add Player Spawn")]
        static void AddSpawn()
        {
            PlayerSpawn spawn = PlayerSpawn.Find();
            if (spawn == null)
            {
                var go = new GameObject("Player Spawn");
                spawn = go.AddComponent<PlayerSpawn>();
                Undo.RegisterCreatedObjectUndo(go, "Add Player Spawn");

                SceneView view = SceneView.lastActiveSceneView;
                if (view != null) go.transform.position = view.pivot;
                spawn.DropToGround();
            }

            Selection.activeGameObject = spawn.gameObject;
            if (SceneView.lastActiveSceneView != null) SceneView.lastActiveSceneView.FrameSelected();
        }

        [MenuItem("Terraform/Bake World From Open Scene")]
        static void BakeFromMenu()
        {
            Settings settings = FromScene();
            WorldBake bake = Bake(settings);
            if (bake == null)
            {
                EditorUtility.DisplayDialog("Bake World", "Nothing baked -- see the console.", "OK");
                return;
            }

            Selection.activeObject = bake;
            EditorGUIUtility.PingObject(bake);
        }

        public static void BakeFromCommandLine()
        {
            string[] args = System.Environment.GetCommandLineArgs();

            string scene = Arg(args, "-bakeScene");
            if (!string.IsNullOrEmpty(scene)) EditorSceneManager.OpenScene(scene, OpenSceneMode.Single);

            Settings settings = FromScene();
            settings.Name = Arg(args, "-bakeName") ?? settings.Name;
            settings.WorldMetres = Float(args, "-worldMetres", settings.WorldMetres);
            settings.CellSize = Float(args, "-cellSize", settings.CellSize);
            settings.Stride = Float(args, "-stride", settings.Stride);
            settings.FloorMetres = Float(args, "-floor", settings.FloorMetres);
            settings.SplatResolution = (int)Float(args, "-splatResolution", settings.SplatResolution);
            settings.DiffuseResolution = (int)Float(args, "-diffuseResolution", settings.DiffuseResolution);

            string origin = Arg(args, "-sampleOrigin");
            if (!string.IsNullOrEmpty(origin))
            {
                string[] xz = origin.Split(',');
                settings.SampleOrigin = new Vector2(float.Parse(xz[0], CultureInfo.InvariantCulture), float.Parse(xz[1], CultureInfo.InvariantCulture));
            }

            WorldBake bake = Bake(settings);

            string assignTo = Arg(args, "-assignTo");
            if (bake != null && !string.IsNullOrEmpty(assignTo))
            {
                EditorSceneManager.OpenScene(assignTo, OpenSceneMode.Single);
                var scene2 = Object.FindFirstObjectByType<NativeHybridBootstrap>();
                if (scene2 != null)
                {
                    scene2.BakedWorld = bake.name;
                    EditorUtility.SetDirty(scene2);
                    EditorSceneManager.SaveOpenScenes();
                    Debug.LogFormat("[WorldBaker] {0} now loads baked world '{1}'", assignTo, bake.name);
                }
            }

            EditorApplication.Exit(bake != null ? 0 : 1);
        }

        /// <summary>Settings from the Native Hybrid component in the open scene, or defaults.</summary>
        static Settings FromScene()
        {
            var s = new Settings
            {
                Name = EditorSceneManager.GetActiveScene().name,
                WorldMetres = 1024f,
                CellSize = 1f,
                SampleOrigin = Vector2.zero,
                Stride = 1f,
                FloorMetres = 4f,
                DiffuseResolution = 2048,
            };

            var scene = Object.FindFirstObjectByType<NativeHybridBootstrap>();
            if (scene != null)
            {
                s.WorldMetres = scene.WorldMetres;
                s.CellSize = scene.CellSize;
                s.SampleOrigin = scene.SampleOrigin;
                s.Stride = scene.SampleStride;
                s.FloorMetres = scene.SampleFloorMetres;
                s.DiffuseResolution = scene.DiffuseResolution;

                // A scene already pointed at a baked world bakes that world again, the way it was baked,
                // rather than a window the size of the component's live-sampling defaults.
                WorldBake existing = string.IsNullOrEmpty(scene.BakedWorld) ? null : WorldBake.Find(scene.BakedWorld);
                if (existing != null)
                {
                    s.Name = existing.name;
                    s.WorldMetres = existing.WorldMetres;
                    s.CellSize = existing.CellSize;
                    s.SplatResolution = existing.SplatResolution;
                    s.SampleOrigin = existing.SampleOrigin;
                    if (existing.SampleStride > 0f) s.Stride = existing.SampleStride;
                    if (existing.SampleFloorMetres > 0f) s.FloorMetres = existing.SampleFloorMetres;
                    if (existing.SurfaceDiffuse != null) s.DiffuseResolution = existing.SurfaceDiffuse.width;
                }
            }

            return s;
        }

        // ---- the bake ----------------------------------------------------------------------------

        public static WorldBake Bake(Settings settings)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();

            TerrainImport.Source src = TerrainImport.Capture();
            if (!src.Valid)
            {
                Debug.LogError("[WorldBaker] no terrain in the open scene to bake.");
                return null;
            }

            int cells = Mathf.RoundToInt(settings.WorldMetres / settings.CellSize);
            if (cells < 32 || (cells & (cells - 1)) != 0)
            {
                Debug.LogErrorFormat("[WorldBaker] {0} m at {1} m spacing is {2} cells; it must be a power of two of 32 or more.",
                                     settings.WorldMetres, settings.CellSize, cells);
                return null;
            }

            float stride = Mathf.Max(0.01f, settings.Stride);
            // Where the source's window starts, so the baked world has the same coordinates as the terrain it
            // came from: anything placed on the source (a spawn, later objects) lands in the same place.
            var origin = new Vector3(settings.SampleOrigin.x, 0f, settings.SampleOrigin.y);
            float span = cells * settings.CellSize;

            Debug.LogFormat("[WorldBaker] baking '{0}': {1} source tile(s) spanning {2} to {3}, into {4} m at {5} m spacing, sample origin {6}, stride {7}",
                            settings.Name, src.Tiles.Length, src.Min, src.Max, span, settings.CellSize, settings.SampleOrigin, stride);

            // ---- heights: exactly what live sampling would have produced
            Progress("heights", 0.05f);
            var grid = new HeightGrid(cells, cells, settings.CellSize, origin, 0f);
            float offset = TerrainImport.FitOffset(src, settings.SampleOrigin, stride, cells, cells, settings.CellSize, settings.FloorMetres);
            TerrainImport.Apply(grid, src, settings.SampleOrigin, stride, offset);

            var data = new WorldBakeData
            {
                CellsX = cells,
                CellsZ = cells,
                CellSize = settings.CellSize,
                Origin = origin,
                Heights = new ushort[grid.VertsX * grid.VertsZ],
            };

            ushort highest = 0;
            for (int vz = 0; vz < grid.VertsZ; vz++)
                for (int vx = 0; vx < grid.VertsX; vx++)
                {
                    ushort raw = grid.GetRaw(vx, vz);
                    data.Heights[vz * grid.VertsX + vx] = raw;
                    if (raw > highest) highest = raw;
                }

            data.HeightRange = Mathf.Ceil(highest * HeightGrid.MetresPerUnit / 8f + 1f) * 8f;
            long heightMs = watch.ElapsedMilliseconds;

            // ---- paint
            Progress("paint", 0.5f);
            Dictionary<TerrainLayer, int> channel;
            List<TerrainLayer> layers = TerrainImport.CombinedLayers(src, out channel);

            if (layers.Count > 0)
            {
                int n = settings.SplatResolution > 0 ? settings.SplatResolution : cells / 2;
                n = Mathf.Clamp(Mathf.ClosestPowerOfTwo(n), 16, Mathf.Min(cells, 4096));

                data.SplatResolution = n;
                data.LayerNames = new string[layers.Count];
                for (int i = 0; i < layers.Count; i++)
                    data.LayerNames[i] = layers[i].diffuseTexture != null ? layers[i].diffuseTexture.name.ToLowerInvariant() : string.Empty;

                int count = layers.Count;
                data.Weights = new byte[n * n * count];
                data.Dominant = new byte[n * n];

                var texel = new float[count];
                var cache = new Dictionary<Terrain, float[,,]>();

                for (int z = 0; z < n; z++)
                {
                    float wz = settings.SampleOrigin.y + (z + 0.5f) / n * span * stride;
                    for (int x = 0; x < n; x++)
                    {
                        float wx = settings.SampleOrigin.x + (x + 0.5f) / n * span * stride;
                        int at = z * n + x;

                        if (TerrainImport.SampleWeights(src, channel, cache, wx, wz, texel))
                        {
                            for (int c = 0; c < count; c++) data.Weights[at * count + c] = (byte)Mathf.RoundToInt(Mathf.Clamp01(texel[c]) * 255f);
                        }

                        data.Dominant[at] = WorldBakeData.PickDominant(data.Weights, at * count, count);
                    }
                }
            }
            else
            {
                Debug.LogWarning("[WorldBaker] the source has no terrain layers: strata will be uniform and the surface flat colour.");
            }
            long paintMs = watch.ElapsedMilliseconds;

            // ---- trees: prototypes combined by prefab across tiles, positions moved into the world
            Progress("trees", 0.7f);
            var treePrefabs = new List<GameObject>();
            var treeBends = new List<float>();
            var trees = new List<WorldTrees.Tree>();

            foreach (Terrain tile in src.Tiles)
            {
                TerrainData td = tile.terrainData;
                TreePrototype[] protos = td.treePrototypes;
                var map = new int[protos.Length];
                for (int i = 0; i < protos.Length; i++)
                {
                    map[i] = protos[i].prefab == null ? -1 : treePrefabs.IndexOf(protos[i].prefab);
                    if (protos[i].prefab != null && map[i] < 0)
                    {
                        map[i] = treePrefabs.Count;
                        treePrefabs.Add(protos[i].prefab);
                        treeBends.Add(protos[i].bendFactor);
                    }
                }

                Vector3 tileOrigin = tile.transform.position;
                Vector3 tileSize = td.size;
                foreach (TreeInstance ti in td.treeInstances)
                {
                    if (ti.prototypeIndex < 0 || ti.prototypeIndex >= map.Length || map[ti.prototypeIndex] < 0) continue;

                    float x = origin.x + (tileOrigin.x + ti.position.x * tileSize.x - settings.SampleOrigin.x) / stride;
                    float z = origin.z + (tileOrigin.z + ti.position.z * tileSize.z - settings.SampleOrigin.y) / stride;
                    if (x < origin.x || z < origin.z || x >= origin.x + span || z >= origin.z + span) continue;

                    trees.Add(new WorldTrees.Tree
                    {
                        X = x, Z = z,
                        Width = ti.widthScale, Height = ti.heightScale, Rotation = ti.rotation,
                        Prototype = (ushort)map[ti.prototypeIndex],
                        Colour = ti.color,
                    });
                }
            }

            // ---- details: kinds combined across tiles, density resampled to one world-wide map per kind
            Progress("grass", 0.75f);
            var kinds = new List<WorldDetails.Kind>();
            var kindMaps = new Dictionary<Terrain, int[]>();
            int detailTexelsPerTile = 0;
            TerrainData firstDetails = null;

            foreach (Terrain tile in src.Tiles)
            {
                TerrainData td = tile.terrainData;
                DetailPrototype[] protos = td.detailPrototypes;
                var map = new int[protos.Length];
                for (int i = 0; i < protos.Length; i++)
                {
                    WorldDetails.Kind kind = WorldDetails.Kind.From(protos[i]);
                    map[i] = kinds.FindIndex(k => k.SameAs(kind));
                    if (map[i] < 0)
                    {
                        map[i] = kinds.Count;
                        kinds.Add(kind);
                    }
                }
                kindMaps[tile] = map;

                if (protos.Length > 0 && firstDetails == null)
                {
                    firstDetails = td;
                    detailTexelsPerTile = td.detailResolution;
                }
            }

            WorldDetails.Maps details = null;
            int clamped = 0;
            if (kinds.Count > 0)
            {
                // As fine as the source: its texels per metre, across the whole world.
                float texelsPerMetre = detailTexelsPerTile / firstDetails.size.x * stride;
                int d = Mathf.Clamp(Mathf.ClosestPowerOfTwo(Mathf.RoundToInt(texelsPerMetre * span)), 16, 8192);
                details = new WorldDetails.Maps { Resolution = d, Layers = kinds.Count, Values = new byte[kinds.Count * d * d] };

                var cache = new Dictionary<Terrain, int[][,]>();
                for (int z = 0; z < d; z++)
                {
                    float wz = settings.SampleOrigin.y + (z + 0.5f) / d * span * stride;
                    for (int x = 0; x < d; x++)
                    {
                        float wx = settings.SampleOrigin.x + (x + 0.5f) / d * span * stride;
                        Terrain tile = SourceTileAt(src, wx, wz);
                        if (tile == null) continue;

                        TerrainData td = tile.terrainData;
                        int[] map = kindMaps[tile];
                        if (map.Length == 0) continue;

                        int[][,] densities;
                        if (!cache.TryGetValue(tile, out densities))
                        {
                            densities = new int[map.Length][,];
                            for (int k = 0; k < map.Length; k++) densities[k] = td.GetDetailLayer(0, 0, td.detailResolution, td.detailResolution, k);
                            cache[tile] = densities;
                        }

                        int res = td.detailResolution;
                        Vector3 o = tile.transform.position;
                        int sx = Mathf.Clamp(Mathf.FloorToInt((wx - o.x) / td.size.x * res), 0, res - 1);
                        int sz = Mathf.Clamp(Mathf.FloorToInt((wz - o.z) / td.size.z * res), 0, res - 1);

                        for (int k = 0; k < map.Length; k++)
                        {
                            int v = densities[k][sz, sx];
                            if (v > 255) { v = 255; clamped++; }
                            int at = details.Index(map[k], x, z);
                            details.Values[at] = (byte)Mathf.Max(details.Values[at], v);
                        }
                    }
                }
            }

            // ---- files
            Progress("saving", 0.8f);
            Directory.CreateDirectory(OutputFolder);

            string dataPath = OutputFolder + "/" + settings.Name + "_data.bytes";
            using (var file = File.Create(dataPath)) data.Write(file);
            AssetDatabase.ImportAsset(dataPath);

            Texture2D surface = null;
            if (layers.Count > 0)
            {
                Texture2D baked = TerrainImport.BakeDiffuse(src, settings.SampleOrigin, stride, span, span,
                                                            settings.DiffuseResolution, NativeHybridBootstrap.GroundColour);
                if (baked != null)
                {
                    // A PNG, not a texture asset: a 2048 texture serialized as text is 44 MB in the
                    // repository and uncompressed in a build. Imported, it compresses like any image.
                    string surfacePath = OutputFolder + "/" + settings.Name + "_surface.png";
                    File.WriteAllBytes(surfacePath, Png.Encode(baked));
                    Object.DestroyImmediate(baked);

                    AssetDatabase.ImportAsset(surfacePath);
                    var importer = (TextureImporter)AssetImporter.GetAtPath(surfacePath);
                    importer.sRGBTexture = true;
                    importer.wrapMode = TextureWrapMode.Clamp;
                    importer.mipmapEnabled = true;
                    importer.maxTextureSize = 4096;
                    importer.alphaIsTransparency = false;
                    importer.SaveAndReimport();

                    surface = AssetDatabase.LoadAssetAtPath<Texture2D>(surfacePath);
                }
            }

            TextAsset treeAsset = null;
            string treePath = OutputFolder + "/" + settings.Name + "_trees.bytes";
            if (trees.Count > 0)
            {
                using (var file = File.Create(treePath)) WorldTrees.Write(file, trees);
                AssetDatabase.ImportAsset(treePath);
                treeAsset = AssetDatabase.LoadAssetAtPath<TextAsset>(treePath);
            }
            else
            {
                AssetDatabase.DeleteAsset(treePath);
            }

            TextAsset detailAsset = null;
            string detailPath = OutputFolder + "/" + settings.Name + "_details.bytes";
            if (details != null)
            {
                using (var file = File.Create(detailPath)) WorldDetails.Write(file, details);
                AssetDatabase.ImportAsset(detailPath);
                detailAsset = AssetDatabase.LoadAssetAtPath<TextAsset>(detailPath);
            }
            else
            {
                AssetDatabase.DeleteAsset(detailPath);
            }

            string bakePath = OutputFolder + "/" + settings.Name + ".asset";
            var bake = AssetDatabase.LoadAssetAtPath<WorldBake>(bakePath);
            if (bake == null)
            {
                bake = ScriptableObject.CreateInstance<WorldBake>();
                AssetDatabase.CreateAsset(bake, bakePath);
            }

            foreach (TerrainLayer layer in layers)
            {
                if (!EditorUtility.IsPersistent(layer))
                    Debug.LogWarningFormat("[WorldBaker] layer '{0}' is not a saved asset, so a build cannot draw it. Save the terrain's layers as assets.", layer.name);
            }

            bake.Data = AssetDatabase.LoadAssetAtPath<TextAsset>(dataPath);
            bake.Layers = layers.ToArray();
            bake.SurfaceDiffuse = surface;
            bake.Trees = treeAsset;
            bake.TreePrefabs = treePrefabs.ToArray();
            bake.TreeBendFactors = treeBends.ToArray();
            bake.TreeCount = trees.Count;
            bake.Details = detailAsset;
            bake.DetailKinds = kinds.ToArray();
            bake.DetailResolution = details != null ? details.Resolution : 0;
            if (firstDetails != null)
            {
                bake.DetailScatterMode = firstDetails.detailScatterMode;
                bake.DetailPatchResolution = firstDetails.detailResolutionPerPatch;
                bake.WavingGrassStrength = firstDetails.wavingGrassStrength;
                bake.WavingGrassAmount = firstDetails.wavingGrassAmount;
                bake.WavingGrassSpeed = firstDetails.wavingGrassSpeed;
                bake.WavingGrassTint = firstDetails.wavingGrassTint;
            }
            bake.SampleOrigin = settings.SampleOrigin;

            PlayerSpawn spawn = PlayerSpawn.Find();
            bake.HasSpawn = spawn != null;
            if (spawn != null)
            {
                Vector3 p = spawn.transform.position;
                bake.Spawn = new Vector3(origin.x + (p.x - settings.SampleOrigin.x) / stride, p.y, origin.z + (p.z - settings.SampleOrigin.y) / stride);
                bake.SpawnYaw = spawn.Yaw;
                Debug.LogFormat("[WorldBaker] player spawn recorded at ({0:0.0}, {1:0.0}) facing {2:0}", bake.Spawn.x, bake.Spawn.z, bake.SpawnYaw);
            }
            bake.SampleStride = stride;
            bake.SampleFloorMetres = settings.FloorMetres;
            bake.SourceScene = EditorSceneManager.GetActiveScene().path;
            bake.WorldMetres = span;
            bake.CellSize = settings.CellSize;
            bake.SplatResolution = data.SplatResolution;
            bake.HeightOffset = offset;
            bake.HeightRange = data.HeightRange;
            bake.BakedAt = System.DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            EditorUtility.SetDirty(bake);
            AssetDatabase.SaveAssets();
            EditorUtility.ClearProgressBar();

            long bytes = new FileInfo(dataPath).Length;
            Debug.LogFormat("[WorldBaker] baked '{0}' in {1:0.0} s (heights {2:0.0} s, paint {3:0.0} s): {4} vertices, highest {5:0.0} m, height range {6} m, " +
                            "{7} layers at {8} texels per side, data {9:0.0} MB, surface texture {10}",
                            settings.Name, watch.ElapsedMilliseconds / 1000f, heightMs / 1000f, (paintMs - heightMs) / 1000f,
                            data.Heights.Length, highest * HeightGrid.MetresPerUnit, data.HeightRange,
                            layers.Count, data.SplatResolution, bytes / (1024f * 1024f), surface != null ? surface.width + " px" : "none");
            Debug.LogFormat("[WorldBaker] {0} trees of {1} kinds ({2})", trees.Count, treePrefabs.Count,
                            string.Join(", ", treePrefabs.ConvertAll(p => p.name).ToArray()));
            if (details != null)
            {
                Debug.LogFormat("[WorldBaker] {0} detail kinds ({1}) at {2} texels per side, {3} per source tile, scatter mode {4}, file {5:0.0} MB{6}",
                                kinds.Count,
                                string.Join(", ", kinds.ConvertAll(k => k.Prefab != null ? k.Prefab.name : k.Texture != null ? k.Texture.name : "?").ToArray()),
                                details.Resolution, detailTexelsPerTile, bake.DetailScatterMode,
                                new FileInfo(detailPath).Length / (1024f * 1024f),
                                clamped > 0 ? ", " + clamped + " texels over 255 clamped" : "");
            }

            return bake;
        }

        /// <summary>
        /// Enough of a PNG writer for one RGBA image. The project does not carry the image conversion
        /// module, and a baked world should not be what makes it add one.
        /// </summary>
        static class Png
        {
            public static byte[] Encode(Texture2D texture)
            {
                int w = texture.width, h = texture.height;
                Color32[] pixels = texture.GetPixels32();

                // Rows top to bottom, each led by filter byte 0; Unity's pixels run bottom to top.
                var raw = new byte[(w * 4 + 1) * h];
                int o = 0;
                for (int y = h - 1; y >= 0; y--)
                {
                    raw[o++] = 0;
                    for (int x = 0; x < w; x++)
                    {
                        Color32 c = pixels[y * w + x];
                        raw[o++] = c.r; raw[o++] = c.g; raw[o++] = c.b; raw[o++] = c.a;
                    }
                }

                byte[] zlib;
                using (var ms = new MemoryStream())
                {
                    ms.WriteByte(0x78); ms.WriteByte(0x9C);
                    using (var deflate = new System.IO.Compression.DeflateStream(ms, System.IO.Compression.CompressionLevel.Optimal, true))
                        deflate.Write(raw, 0, raw.Length);
                    WriteBigEndian(ms, Adler32(raw));
                    zlib = ms.ToArray();
                }

                using (var png = new MemoryStream())
                {
                    png.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, 0, 8);

                    var header = new byte[13];
                    PutBigEndian(header, 0, (uint)w);
                    PutBigEndian(header, 4, (uint)h);
                    header[8] = 8;    // bits per channel
                    header[9] = 6;    // RGBA
                    Chunk(png, "IHDR", header);
                    Chunk(png, "IDAT", zlib);
                    Chunk(png, "IEND", new byte[0]);
                    return png.ToArray();
                }
            }

            static void Chunk(Stream s, string type, byte[] data)
            {
                WriteBigEndian(s, (uint)data.Length);
                byte[] name = System.Text.Encoding.ASCII.GetBytes(type);
                s.Write(name, 0, 4);
                s.Write(data, 0, data.Length);

                uint crc = Crc(0xFFFFFFFFu, name);
                crc = Crc(crc, data) ^ 0xFFFFFFFFu;
                WriteBigEndian(s, crc);
            }

            static uint[] _table;

            static uint Crc(uint crc, byte[] bytes)
            {
                if (_table == null)
                {
                    _table = new uint[256];
                    for (uint n = 0; n < 256; n++)
                    {
                        uint c = n;
                        for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                        _table[n] = c;
                    }
                }

                for (int i = 0; i < bytes.Length; i++) crc = _table[(crc ^ bytes[i]) & 0xFF] ^ (crc >> 8);
                return crc;
            }

            static uint Adler32(byte[] bytes)
            {
                uint a = 1, b = 0;
                for (int i = 0; i < bytes.Length; i++)
                {
                    a = (a + bytes[i]) % 65521u;
                    b = (b + a) % 65521u;
                }
                return (b << 16) | a;
            }

            static void WriteBigEndian(Stream s, uint v)
            {
                var b = new byte[4];
                PutBigEndian(b, 0, v);
                s.Write(b, 0, 4);
            }

            static void PutBigEndian(byte[] b, int at, uint v)
            {
                b[at] = (byte)(v >> 24); b[at + 1] = (byte)(v >> 16); b[at + 2] = (byte)(v >> 8); b[at + 3] = (byte)v;
            }
        }

        /// <summary>An RGBA texture as PNG bytes, without the image conversion module.</summary>
        public static byte[] EncodePng(Texture2D texture) { return Png.Encode(texture); }

        /// <summary>The source tile over a point, clamped to the nearest one off the edge.</summary>
        static Terrain SourceTileAt(TerrainImport.Source src, float x, float z)
        {
            Terrain nearest = null;
            float best = float.MaxValue;
            foreach (Terrain t in src.Tiles)
            {
                Vector3 o = t.transform.position;
                Vector3 s = t.terrainData.size;
                if (x >= o.x && x < o.x + s.x && z >= o.z && z < o.z + s.z) return t;

                float dx = Mathf.Max(o.x - x, 0f, x - (o.x + s.x));
                float dz = Mathf.Max(o.z - z, 0f, z - (o.z + s.z));
                if (dx + dz < best) { best = dx + dz; nearest = t; }
            }
            return nearest;
        }

        static void Progress(string step, float amount)
        {
            if (!Application.isBatchMode) EditorUtility.DisplayProgressBar("Bake World", step, amount);
        }

        static string Arg(string[] args, string name)
        {
            int i = System.Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }

        static float Float(string[] args, string name, float fallback)
        {
            string value = Arg(args, name);
            float parsed;
            return value != null && float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out parsed) ? parsed : fallback;
        }
    }
}
