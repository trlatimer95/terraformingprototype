using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using UnityEngine;
using Terraform.Core;

namespace Terraform.View
{
    /// <summary>
    /// The trees of a baked world: where each stands, which prototype, and its size, turn and tint.
    /// Heights are not stored -- a tree stands on whatever the ground is when it is planted.
    ///
    /// Client-only for now. Trees are scenery here: nothing in the simulation knows about them, digging
    /// under one does not fell it, and a server does not load them.
    /// </summary>
    public static class WorldTrees
    {
        const int Magic = 0x45525446;   // "FTRE"
        const int Version = 1;
        const int RecordBytes = 26;

        public struct Tree
        {
            public float X, Z;
            public float Width, Height, Rotation;
            public ushort Prototype;
            public Color32 Colour;
        }

        public static void Write(Stream output, IList<Tree> trees)
        {
            var header = new BinaryWriter(output);
            header.Write(Magic);
            header.Write(Version);
            header.Write(trees.Count);
            header.Flush();

            using (var deflate = new DeflateStream(output, System.IO.Compression.CompressionLevel.Optimal, true))
            {
                var record = new byte[RecordBytes];
                for (int i = 0; i < trees.Count; i++)
                {
                    Tree t = trees[i];
                    Put(record, 0, t.X);
                    Put(record, 4, t.Z);
                    Put(record, 8, t.Width);
                    Put(record, 12, t.Height);
                    Put(record, 16, t.Rotation);
                    record[20] = (byte)t.Prototype;
                    record[21] = (byte)(t.Prototype >> 8);
                    record[22] = t.Colour.r; record[23] = t.Colour.g; record[24] = t.Colour.b; record[25] = t.Colour.a;
                    deflate.Write(record, 0, RecordBytes);
                }
            }
        }

        public static Tree[] Read(Stream input)
        {
            var header = new BinaryReader(input);
            if (header.ReadInt32() != Magic) throw new InvalidDataException("not a baked tree file");
            int version = header.ReadInt32();
            if (version != Version) throw new InvalidDataException("baked tree file version " + version + ", expected " + Version);
            int count = header.ReadInt32();

            var bytes = new byte[count * RecordBytes];
            using (var deflate = new DeflateStream(input, CompressionMode.Decompress, true))
            {
                int read = 0;
                while (read < bytes.Length)
                {
                    int n = deflate.Read(bytes, read, bytes.Length - read);
                    if (n <= 0) throw new EndOfStreamException("baked tree file is truncated");
                    read += n;
                }
            }

            var trees = new Tree[count];
            for (int i = 0; i < count; i++)
            {
                int o = i * RecordBytes;
                trees[i] = new Tree
                {
                    X = BitConverter.ToSingle(bytes, o),
                    Z = BitConverter.ToSingle(bytes, o + 4),
                    Width = BitConverter.ToSingle(bytes, o + 8),
                    Height = BitConverter.ToSingle(bytes, o + 12),
                    Rotation = BitConverter.ToSingle(bytes, o + 16),
                    Prototype = (ushort)(bytes[o + 20] | (bytes[o + 21] << 8)),
                    Colour = new Color32(bytes[o + 22], bytes[o + 23], bytes[o + 24], bytes[o + 25]),
                };
            }
            return trees;
        }

        static void Put(byte[] b, int at, float v)
        {
            byte[] f = BitConverter.GetBytes(v);
            b[at] = f[0]; b[at + 1] = f[1]; b[at + 2] = f[2]; b[at + 3] = f[3];
        }

        // ---- planting --------------------------------------------------------------------------------

        /// <summary>
        /// Put a baked world's trees on the tiles that draw it, standing on the current ground. Unity's
        /// terrain then draws them the way it draws any terrain trees: instanced, through each prefab's
        /// LOD group, and not at all past the tree distance. Returns how many were planted.
        /// </summary>
        public static int Plant(TiledTerrainView surface, HeightGrid grid, WorldBake bake, float treeDistance)
        {
            if (bake.Trees == null || bake.TreePrefabs == null || bake.TreePrefabs.Length == 0) return 0;

            Tree[] trees;
            using (var stream = new MemoryStream(bake.Trees.bytes, false)) trees = Read(stream);

            var prototypes = new TreePrototype[bake.TreePrefabs.Length];
            for (int i = 0; i < prototypes.Length; i++)
            {
                prototypes[i] = new TreePrototype
                {
                    prefab = bake.TreePrefabs[i],
                    bendFactor = bake.TreeBendFactors != null && i < bake.TreeBendFactors.Length ? bake.TreeBendFactors[i] : 0f,
                };
            }

            var perTile = new Dictionary<UnityTerrainView, List<TreeInstance>>();
            foreach (UnityTerrainView tile in surface.Tiles) perTile[tile] = new List<TreeInstance>();

            int planted = 0;
            for (int i = 0; i < trees.Length; i++)
            {
                Tree t = trees[i];
                if (t.Prototype >= prototypes.Length || prototypes[t.Prototype].prefab == null) continue;

                UnityTerrainView tile = surface.TileAt(t.X, t.Z);
                Vector3 origin = tile.transform.position;
                Vector3 size = tile.Terrain.terrainData.size;

                float ground = surface.Ground.MetresAt((t.X - grid.Origin.x) / grid.CellSize, (t.Z - grid.Origin.z) / grid.CellSize);
                perTile[tile].Add(new TreeInstance
                {
                    position = new Vector3((t.X - origin.x) / size.x, (ground - origin.y) / size.y, (t.Z - origin.z) / size.z),
                    prototypeIndex = t.Prototype,
                    widthScale = t.Width,
                    heightScale = t.Height,
                    rotation = t.Rotation,
                    color = t.Colour,
                    lightmapColor = Color.white,
                });
                planted++;
            }

            foreach (var entry in perTile)
            {
                Terrain terrain = entry.Key.Terrain;
                terrain.terrainData.treePrototypes = prototypes;
                terrain.terrainData.RefreshPrototypes();
                terrain.terrainData.SetTreeInstances(entry.Value.ToArray(), true);

                terrain.treeDistance = treeDistance;
                terrain.treeBillboardDistance = 150f;
                terrain.treeCrossFadeLength = 30f;
                terrain.treeMaximumFullLODCount = 500;
            }

            return planted;
        }
    }
}
