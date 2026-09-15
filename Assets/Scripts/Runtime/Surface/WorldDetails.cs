using System;
using System.IO;
using System.IO.Compression;
using UnityEngine;

namespace Terraform.View
{
    /// <summary>
    /// A baked world's grass and other terrain details: the kinds, and how much of each grows where.
    ///
    /// Decoration only, drawn by each client and never networked. Unity's terrain places the blades
    /// itself from the density maps, on whatever the heights are when it builds a patch, so raised or
    /// lowered ground regrows correctly, and each prototype's hole edge padding keeps it out of dug cells.
    /// </summary>
    public static class WorldDetails
    {
        const int Magic = 0x4C544446;   // "FDTL"
        const int Version = 1;

        /// <summary>A detail prototype in a form a ScriptableObject can keep.</summary>
        [Serializable]
        public sealed class Kind
        {
            public GameObject Prefab;
            public Texture2D Texture;
            public bool UsePrototypeMesh;
            public bool UseInstancing;
            public DetailRenderMode RenderMode;
            public float MinWidth, MaxWidth, MinHeight, MaxHeight;
            public int NoiseSeed;
            public float NoiseSpread;
            public float HoleEdgePadding;
            public Color HealthyColor, DryColor;
            public float Density;
            public float AlignToGround;
            public float PositionJitter;
            public bool UseDensityScaling;
            public float TargetCoverage;

            public static Kind From(DetailPrototype p)
            {
                return new Kind
                {
                    Prefab = p.prototype,
                    Texture = p.prototypeTexture,
                    UsePrototypeMesh = p.usePrototypeMesh,
                    UseInstancing = p.useInstancing,
                    RenderMode = p.renderMode,
                    MinWidth = p.minWidth, MaxWidth = p.maxWidth, MinHeight = p.minHeight, MaxHeight = p.maxHeight,
                    NoiseSeed = p.noiseSeed,
                    NoiseSpread = p.noiseSpread,
                    HoleEdgePadding = p.holeEdgePadding,
                    HealthyColor = p.healthyColor,
                    DryColor = p.dryColor,
                    Density = p.density,
                    AlignToGround = p.alignToGround,
                    PositionJitter = p.positionJitter,
                    UseDensityScaling = p.useDensityScaling,
                    TargetCoverage = p.targetCoverage,
                };
            }

            public DetailPrototype ToPrototype()
            {
                return new DetailPrototype
                {
                    prototype = Prefab,
                    prototypeTexture = Texture,
                    usePrototypeMesh = UsePrototypeMesh,
                    useInstancing = UseInstancing,
                    renderMode = RenderMode,
                    minWidth = MinWidth, maxWidth = MaxWidth, minHeight = MinHeight, maxHeight = MaxHeight,
                    noiseSeed = NoiseSeed,
                    noiseSpread = NoiseSpread,
                    holeEdgePadding = HoleEdgePadding,
                    healthyColor = HealthyColor,
                    dryColor = DryColor,
                    density = Density,
                    alignToGround = AlignToGround,
                    positionJitter = PositionJitter,
                    useDensityScaling = UseDensityScaling,
                    targetCoverage = TargetCoverage,
                };
            }

            /// <summary>Same look, so two tiles that list the same grass share one layer.</summary>
            public bool SameAs(Kind o)
            {
                return Prefab == o.Prefab && Texture == o.Texture && UsePrototypeMesh == o.UsePrototypeMesh && RenderMode == o.RenderMode
                    && MinWidth == o.MinWidth && MaxWidth == o.MaxWidth && MinHeight == o.MinHeight && MaxHeight == o.MaxHeight
                    && HealthyColor == o.HealthyColor && DryColor == o.DryColor && Density == o.Density;
            }
        }

        /// <summary>Density maps: one byte per texel per layer, world-wide, row by row.</summary>
        public sealed class Maps
        {
            public int Resolution;
            public int Layers;
            public byte[] Values;   // [layer * res * res + z * res + x]

            public int Index(int layer, int x, int z) { return (layer * Resolution + z) * Resolution + x; }
        }

        public static void Write(Stream output, Maps maps)
        {
            var header = new BinaryWriter(output);
            header.Write(Magic);
            header.Write(Version);
            header.Write(maps.Resolution);
            header.Write(maps.Layers);
            header.Flush();

            using (var deflate = new DeflateStream(output, System.IO.Compression.CompressionLevel.Optimal, true))
                deflate.Write(maps.Values, 0, maps.Values.Length);
        }

        public static Maps Read(Stream input)
        {
            var header = new BinaryReader(input);
            if (header.ReadInt32() != Magic) throw new InvalidDataException("not a baked detail file");
            int version = header.ReadInt32();
            if (version != Version) throw new InvalidDataException("baked detail file version " + version + ", expected " + Version);

            var maps = new Maps { Resolution = header.ReadInt32(), Layers = header.ReadInt32() };
            maps.Values = new byte[maps.Layers * maps.Resolution * maps.Resolution];

            using (var deflate = new DeflateStream(input, CompressionMode.Decompress, true))
            {
                int read = 0;
                while (read < maps.Values.Length)
                {
                    int n = deflate.Read(maps.Values, read, maps.Values.Length - read);
                    if (n <= 0) throw new EndOfStreamException("baked detail file is truncated");
                    read += n;
                }
            }
            return maps;
        }

        // ---- planting --------------------------------------------------------------------------------

        /// <summary>
        /// Give each tile the world's detail kinds and its square of the density maps. Returns the total
        /// density written, as a rough measure of how much grass there is.
        /// </summary>
        public static long Plant(TiledTerrainView surface, WorldBake bake, float distance)
        {
            if (bake.Details == null || bake.DetailKinds == null || bake.DetailKinds.Length == 0) return 0;

            Maps maps;
            using (var stream = new MemoryStream(bake.Details.bytes, false)) maps = Read(stream);

            var prototypes = new DetailPrototype[bake.DetailKinds.Length];
            for (int i = 0; i < prototypes.Length; i++) prototypes[i] = bake.DetailKinds[i].ToPrototype();

            int cellsX = surface.TilesPerSide * surface.TileCells;
            int n = maps.Resolution;
            long total = 0;

            foreach (UnityTerrainView tile in surface.Tiles)
            {
                TerrainData data = tile.Terrain.terrainData;

                // As many texels per metre as the bake, where the tile count divides it evenly.
                int res = Mathf.Clamp(Mathf.ClosestPowerOfTwo(Mathf.Max(1, n * tile.Cells / cellsX)), 16, 4096);
                int perPatch = Mathf.Clamp(bake.DetailPatchResolution > 0 ? bake.DetailPatchResolution : 32, 8, res);

                data.SetDetailResolution(res, perPatch);
                data.SetDetailScatterMode(bake.DetailScatterMode);
                data.detailPrototypes = prototypes;
                data.wavingGrassStrength = bake.WavingGrassStrength;
                data.wavingGrassAmount = bake.WavingGrassAmount;
                data.wavingGrassSpeed = bake.WavingGrassSpeed;
                data.wavingGrassTint = bake.WavingGrassTint;
                data.RefreshPrototypes();

                var layer = new int[res, res];
                for (int k = 0; k < maps.Layers && k < prototypes.Length; k++)
                {
                    for (int z = 0; z < res; z++)
                    {
                        int sz = Mathf.Clamp(Mathf.FloorToInt((tile.OriginVertexZ + (z + 0.5f) * tile.Cells / res) / cellsX * n), 0, n - 1);
                        for (int x = 0; x < res; x++)
                        {
                            int sx = Mathf.Clamp(Mathf.FloorToInt((tile.OriginVertexX + (x + 0.5f) * tile.Cells / res) / cellsX * n), 0, n - 1);
                            int v = maps.Values[maps.Index(k, sx, sz)];
                            layer[z, x] = v;
                            total += v;
                        }
                    }
                    data.SetDetailLayer(0, 0, k, layer);
                }

                tile.Terrain.detailObjectDistance = distance;
                tile.Terrain.detailObjectDensity = 1f;
            }

            return total;
        }
    }
}
