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

            _surfaceTexture = TerrainImport.BakeDiffuse(source, options.SampleOrigin, options.SampleStride,
                                                        worldMetres, worldMetres, options.DiffuseResolution, options.GroundColour);

            if (_surfaceTexture != null)
            {
                // Only as a fallback: assigning the bake over live layers throws the detail away.
                if (!splat) _surface.SetDiffuse(_surfaceTexture, worldMetres, worldMetres);

                TextureDugGround(source, options);
            }

            ReadPaint();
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
        void TextureDugGround(TerrainImport.Source source, Options options)
        {
            Texture2D[] textures = TerrainImport.LayerTextures(source);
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
            if (rock == null) return;

            for (byte m = SpanMaterials.FirstOre; m <= SpanMaterials.LastOre; m++)
            {
                if (m >= _spanMaterials.Length || _spanMaterials[m] == null) continue;

                Texture2D tex = OreTextures.Build(rock, m);
                if (tex == null) continue;

                _oreTextures.Add(tex);

                // White: the mineral is in the texture now, and tinting would wash it out.
                SetTexture(_spanMaterials[m], tex, scale, Vector2.zero, Color.white);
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
