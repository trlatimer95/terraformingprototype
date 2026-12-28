using System.Collections.Generic;
using UnityEngine;
using Terraform.Core;
using Terraform.Span;

namespace Terraform.View
{
    /// <summary>
    /// How the ground looks, as distinct from what it is: the source terrain's layers painted onto
    /// our tiles, its textures on dug faces, ore surfaces made from its rock, and the skin on ground
    /// the spans draw only because a terrain hole had to be a whole cell.
    ///
    /// Client-only. Several steps copy textures through the GPU, which a dedicated server does not
    /// have; nothing the simulation needs comes from here except the painted-layer lookup, and that
    /// reads the CPU copy of the paint.
    /// </summary>
    public sealed class SurfaceDressing
    {
        public struct Options
        {
            public Vector2 SampleOrigin;
            public float SampleStride;
            public int DiffuseResolution;
            public Color GroundColour;
            public string TopsoilMatch, SubsoilMatch, RockMatch;
            public float DugTextureScale;
        }

        readonly TiledTerrainView _surface;
        readonly HeightGrid _grid;
        readonly Material[] _spanMaterials;
        readonly List<Texture2D> _oreTextures = new List<Texture2D>();
        readonly Dictionary<Terrain, float[,,]> _paintByTile = new Dictionary<Terrain, float[,,]>();
        Texture2D _surfaceTexture;

        public bool HasPaint { get { return _paintByTile.Count > 0; } }

        public SurfaceDressing(TiledTerrainView surface, HeightGrid grid, Material[] spanMaterials)
        {
            _surface = surface;
            _grid = grid;
            _spanMaterials = spanMaterials;
        }

        /// <summary>Paint and texture everything from an imported source terrain.</summary>
        public void Dress(TerrainImport.Source source, Options options)
        {
            float worldMetres = _grid.CellsX * _grid.CellSize;

            // Per tile, each sampling the source where that tile sits.
            bool splat = true;
            foreach (UnityTerrainView tile in _surface.Tiles)
            {
                Vector3 offset = tile.transform.position - _grid.Origin;
                splat &= TerrainImport.ApplyLayers(tile.Terrain, source,
                                                   options.SampleOrigin + new Vector2(offset.x, offset.z) * options.SampleStride,
                                                   options.SampleStride);
            }

            // The flattened texture is made through the GPU; a server has none and draws nothing.
            if (HasGraphics)
            {
                _surfaceTexture = TerrainImport.BakeDiffuse(source, options.SampleOrigin, options.SampleStride,
                                                            worldMetres, worldMetres, options.DiffuseResolution, options.GroundColour);
            }

            if (_surfaceTexture != null)
            {
                // Only as a fallback: assigning the bake over live layers throws the detail away.
                if (!splat) _surface.SetDiffuse(_surfaceTexture, worldMetres, worldMetres);

                TextureDugGround(TerrainImport.LayerTextures(source), options);
            }

            ReadPaint();
        }

        /// <summary>
        /// Paint and texture everything from a baked world: the same result as dressing from the live
        /// source, with the sampling already done. The paint is sliced out of the world-wide map for
        /// each tile, so how many tiles draw it is still a launch option.
        ///
        /// Nothing is read back: the world asks the bake which layer is where, not the terrain.
        /// </summary>
        public void Dress(WorldBake bake, WorldBakeData data, Options options)
        {
            float worldMetres = _grid.CellsX * _grid.CellSize;

            bool splat = data.Weights != null && bake.Layers != null && bake.Layers.Length == data.LayerCount && data.LayerCount > 0;
            if (splat)
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                TerrainLayer[] layers = TerrainImport.MatteCopies(bake.Layers);
                int direct = 0;
                foreach (UnityTerrainView tile in _surface.Tiles) if (PaintTile(tile, data, layers)) direct++;
                Debug.LogFormat("[SurfaceDressing] {0} baked layers painted in {1} ms, {2} texels per tile, {3}/{4} tiles written straight to the alphamap",
                                layers.Length, watch.ElapsedMilliseconds,
                                _surface.Tiles.Count > 0 ? _surface.Tiles[0].Terrain.terrainData.alphamapResolution : 0,
                                direct, _surface.Tiles.Count);
            }

            _surfaceTexture = bake.SurfaceDiffuse;
            if (_surfaceTexture == null) return;

            if (!splat) _surface.SetDiffuse(_surfaceTexture, worldMetres, worldMetres);

            var textures = new List<Texture2D>();
            if (bake.Layers != null)
            {
                foreach (TerrainLayer layer in bake.Layers)
                    if (layer != null && layer.diffuseTexture != null && !textures.Contains(layer.diffuseTexture)) textures.Add(layer.diffuseTexture);
            }

            TextureDugGround(textures.Count > 0 ? textures.ToArray() : null, options);
        }

        /// <summary>
        /// One tile's square of the world paint, nearest texel, at the matching resolution.
        /// Returns true when it went straight into the alphamap texture rather than through
        /// SetAlphamaps; both paint the same thing.
        /// </summary>
        static bool PaintTile(UnityTerrainView tile, WorldBakeData data, TerrainLayer[] layers)
        {
            TerrainData terrain = tile.Terrain.terrainData;

            // A texel per world texel where that divides evenly; Unity will not go below 16.
            int res = Mathf.Clamp(Mathf.ClosestPowerOfTwo(Mathf.Max(1, data.SplatResolution * tile.Cells / data.CellsX)), 16, 4096);
            terrain.alphamapResolution = res;
            terrain.terrainLayers = layers;

            if (PaintTileDirect(tile, terrain, data, res)) return true;

            int count = data.LayerCount;
            int n = data.SplatResolution;
            var weights = new float[res, res, count];
            const float toWeight = 1f / 255f;

            for (int z = 0; z < res; z++)
            {
                float vz = tile.OriginVertexZ + (z + 0.5f) * tile.Cells / res;
                int sz = Mathf.Clamp(Mathf.FloorToInt(vz / data.CellsZ * n), 0, n - 1);

                for (int x = 0; x < res; x++)
                {
                    float vx = tile.OriginVertexX + (x + 0.5f) * tile.Cells / res;
                    int sx = Mathf.Clamp(Mathf.FloorToInt(vx / data.CellsX * n), 0, n - 1);

                    int at = (sz * n + sx) * count;
                    for (int c = 0; c < count; c++) weights[z, x, c] = data.Weights[at + c] * toWeight;
                }
            }

            terrain.SetAlphamaps(0, 0, weights);
            return false;
        }

        /// <summary>
        /// The same paint, written into the terrain's alphamap texture as bytes.
        ///
        /// SetAlphamaps wants a float per layer per texel, so a 1024-texel tile of four layers costs a
        /// 17 MB temporary array and four million float writes, and the bake holds those same values as
        /// bytes already. Unity keeps one RGBA texture per four layers, one channel each, laid out
        /// exactly as the bake's rows, so most worlds are a row-by-row copy instead.
        ///
        /// Only for the shapes that map cleanly: up to four layers in a single RGBA32 texture. Anything
        /// else (more layers, another format) falls back to SetAlphamaps, which is always correct.
        /// </summary>
        static bool PaintTileDirect(UnityTerrainView tile, TerrainData terrain, WorldBakeData data, int res)
        {
            int count = data.LayerCount;

            // A server has no GPU to upload a texture to, and paints only so the simulation can ask
            // what a column is made of; SetAlphamaps keeps that CPU-side path exactly as it was.
            if (!HasGraphics || count > 4 || terrain.alphamapTextureCount != 1) return false;

            Texture2D map = terrain.alphamapTextures[0];
            if (map == null || map.format != TextureFormat.RGBA32 || map.width != res || map.height != res) return false;

            int n = data.SplatResolution;
            var pixels = new byte[res * res * 4];

            // One tile texel per world texel, four layers packed as the texture already wants them:
            // then a row of paint is the same bytes in the same order, and copies in one go.
            bool aligned = n == data.CellsX && res == tile.Cells && count == 4;

            for (int z = 0; z < res; z++)
            {
                float vz = tile.OriginVertexZ + (z + 0.5f) * tile.Cells / res;
                int sz = Mathf.Clamp(Mathf.FloorToInt(vz / data.CellsZ * n), 0, n - 1);
                int row = z * res * 4;

                if (aligned)
                {
                    int sx0 = Mathf.Clamp(Mathf.FloorToInt((tile.OriginVertexX + 0.5f) / data.CellsX * n), 0, n - 1);
                    System.Buffer.BlockCopy(data.Weights, (sz * n + sx0) * count, pixels, row, res * 4);
                    continue;
                }

                for (int x = 0; x < res; x++)
                {
                    float vx = tile.OriginVertexX + (x + 0.5f) * tile.Cells / res;
                    int sx = Mathf.Clamp(Mathf.FloorToInt(vx / data.CellsX * n), 0, n - 1);

                    int at = (sz * n + sx) * count;
                    int to = row + x * 4;
                    for (int c = 0; c < count; c++) pixels[to + c] = data.Weights[at + c];
                }
            }

            map.SetPixelData(pixels, 0);
            map.Apply(map.mipmapCount > 1, false);

            // Unity caches the alphamap on the CPU as well; without this the terrain keeps drawing the
            // old paint and GetAlphamaps returns it too. The CPU copy can catch up when Unity likes:
            // we wrote it ourselves, and nothing reads it back on this path.
            terrain.DirtyTextureRegion(TerrainData.AlphamapTextureName, new RectInt(0, 0, res, res), true);
            return true;
        }

        /// <summary>A server, or anything run with -nographics: GPU texture work would only log errors.</summary>
        public static bool HasGraphics
        {
            get { return SystemInfo.graphicsDeviceType != UnityEngine.Rendering.GraphicsDeviceType.Null; }
        }

        /// <summary>Read back what actually ended up painted on our terrain. What is drawn is what the ground is made of.</summary>
        void ReadPaint()
        {
            _paintByTile.Clear();
            foreach (UnityTerrainView tile in _surface.Tiles)
            {
                TerrainData d = tile.Terrain.terrainData;
                if (d == null || d.terrainLayers == null || d.terrainLayers.Length == 0) continue;
                _paintByTile[tile.Terrain] = d.GetAlphamaps(0, 0, d.alphamapWidth, d.alphamapHeight);
            }
        }

        /// <summary>The dominant painted layer at a world position, lowercase, from whichever tile is there.</summary>
        public string DominantLayerAt(float wx, float wz)
        {
            Terrain tile = _surface.TerrainAt(wx, wz);
            float[,,] paint;
            return _paintByTile.TryGetValue(tile, out paint) ? TerrainImport.DominantOn(tile, paint, wx, wz) : string.Empty;
        }

        public void Dispose()
        {
            for (int i = 0; i < _oreTextures.Count; i++)
                if (_oreTextures[i] != null) Object.Destroy(_oreTextures[i]);
            _oreTextures.Clear();
        }

        // ---- dug faces ---------------------------------------------------------------------

        /// <summary>
        /// Dress the span materials in the terrain's own layer textures, tiled by world position,
        /// then the ores from its rock and the skin for intact ground.
        /// </summary>
        void TextureDugGround(Texture2D[] textures, Options options)
        {
            if (textures == null || _spanMaterials == null) return;

            string[] wanted = { options.TopsoilMatch, options.SubsoilMatch, options.RockMatch };
            Vector2 scale = Vector2.one / Mathf.Max(0.01f, options.DugTextureScale);

            for (int i = 0; i < _spanMaterials.Length && i < wanted.Length; i++)
            {
                Material m = _spanMaterials[i];
                if (m == null) continue;

                Texture2D tex = PickTexture(textures, wanted[i], i);

                // Tinted rather than white, so layers still read as different when two borrow one image.
                SetTexture(m, tex, scale, Vector2.zero, Color.Lerp(Color.white, SpanMaterials.Colours[i], 0.45f));
                Debug.LogFormat("[SurfaceDressing] {0} <- '{1}'", SpanMaterials.Names[i], tex.name);
            }

            BuildOreTextures(PickTexture(textures, options.RockMatch, 2), scale);
            SkinIntactGround();
        }

        /// <summary>Generate the ore surfaces from the rock in use, so grain and lighting match the ground.</summary>
        void BuildOreTextures(Texture2D rock, Vector2 scale)
        {
            if (rock == null || !HasGraphics) return;

            // Flecks, plenty, and a seam: about what a wall should show at 5, 25 and 60 per cent.
            float[] amounts = { 0.10f, 0.38f, 1f };

            for (byte m = SpanMaterials.FirstOre; m <= SpanMaterials.LastOre; m++)
            {
                for (int band = 1; band <= amounts.Length; band++)
                {
                    int slot = SpanMaterials.OreSlot(band, m);
                    if (slot >= _spanMaterials.Length || _spanMaterials[slot] == null) continue;

                    Texture2D tex = OreTextures.Build(rock, m, amounts[band - 1]);
                    if (tex == null) continue;

                    _oreTextures.Add(tex);

                    // Lightly tinted as the rock around it is, or a vein's edge would show as a change
                    // of rock rather than as ore appearing in it. A seam keeps its own colour.
                    Color tint = Color.Lerp(Color.white, SpanMaterials.Colours[SpanMaterials.Rock], band == 3 ? 0f : 0.45f);
                    SetTexture(_spanMaterials[slot], tex, scale, Vector2.zero, tint);
                }
            }

            Debug.LogFormat("[SurfaceDressing] generated {0} ore textures from '{1}'", _oreTextures.Count, rock.name);
        }

        /// <summary>
        /// Skin the ground the spans draw only because a hole is a whole cell. It is not dug earth
        /// and must not look like it: it gets the baked surface, from the same paint as the terrain.
        /// </summary>
        void SkinIntactGround()
        {
            if (_surfaceTexture == null || _spanMaterials.Length <= SpanMaterials.SurfaceSkin) return;

            Material m = _spanMaterials[SpanMaterials.SurfaceSkin];
            if (m == null) return;

            float worldMetres = _grid.CellsX * _grid.CellSize;
            var scale = new Vector2(1f / worldMetres, 1f / worldMetres);
            var offset = new Vector2(-_grid.Origin.x / worldMetres, -_grid.Origin.z / worldMetres);

            SetTexture(m, _surfaceTexture, scale, offset, Color.white);
        }

        static void SetTexture(Material m, Texture2D tex, Vector2 scale, Vector2 offset, Color tint)
        {
            foreach (string property in new[] { "_BaseMap", "_MainTex" })
            {
                if (!m.HasProperty(property)) continue;
                m.SetTexture(property, tex);
                m.SetTextureScale(property, scale);
                m.SetTextureOffset(property, offset);
            }

            if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", tint);
            if (m.HasProperty("_Color")) m.SetColor("_Color", tint);
            if (m.HasProperty("_Smoothness")) m.SetFloat("_Smoothness", 0.03f);
        }

        /// <summary>First texture whose name contains the word, or the nth as a fallback.</summary>
        static Texture2D PickTexture(Texture2D[] textures, string wanted, int fallback)
        {
            if (!string.IsNullOrEmpty(wanted))
            {
                for (int i = 0; i < textures.Length; i++)
                {
                    if (textures[i] == null) continue;
                    if (textures[i].name.ToLowerInvariant().Contains(wanted.ToLowerInvariant())) return textures[i];
                }
            }

            return textures[Mathf.Clamp(fallback, 0, textures.Length - 1)];
        }
    }
}
