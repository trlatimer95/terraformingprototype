using System.IO;
using UnityEngine;
using Terraform.Core;

namespace Terraform.View
{
    /// <summary>
    /// A baked world as the project sees it: the file the simulation loads, plus the engine objects
    /// only a client draws with -- the source's terrain layers and the flattened surface texture.
    ///
    /// Made by Terraform > Bake World in the editor, from whatever terrain is in the open scene, and
    /// kept under Resources/Worlds so a build can load one by name (-world NAME) without the source
    /// terrain being in the build at all.
    /// </summary>
    public sealed class WorldBake : ScriptableObject
    {
        public const string Folder = "Worlds";

        public TextAsset Data;

        /// <summary>The source's own layers, in paint channel order.</summary>
        public TerrainLayer[] Layers;

        /// <summary>The paint flattened to one texture: skin for intact ground the spans draw.</summary>
        public Texture2D SurfaceDiffuse;

        /// <summary>Where the source's trees stand; see <see cref="WorldTrees"/>. Null when it had none.</summary>
        public TextAsset Trees;
        public GameObject[] TreePrefabs;
        public float[] TreeBendFactors;

        /// <summary>Grass and other details; see <see cref="WorldDetails"/>. Null when the source had none.</summary>
        public TextAsset Details;
        public WorldDetails.Kind[] DetailKinds;
        public DetailScatterMode DetailScatterMode;
        public int DetailPatchResolution;
        public float WavingGrassStrength = 0.5f;
        public float WavingGrassAmount = 0.5f;
        public float WavingGrassSpeed = 0.5f;
        public Color WavingGrassTint = Color.white;

        /// <summary>Whether the world has a sea, and its level in this world's metres (after the height offset).</summary>
        /// <summary>Where the player starts, if the source scene had a Player Spawn when this was baked.</summary>
        [Header("Spawn")]
        public bool HasSpawn;
        public Vector3 Spawn;
        public float SpawnYaw;

        [Header("Water")]
        public bool HasSea;
        public float SeaLevel;

        [Header("Baked from (for reading)")]
        public string SourceScene;
        public float WorldMetres;
        public float CellSize;
        public int SplatResolution;
        public float HeightOffset;
        public float HeightRange;
        public Vector2 SampleOrigin;
        public float SampleStride;
        public float SampleFloorMetres;
        public int TreeCount;
        public int DetailResolution;
        public string BakedAt;

        public static WorldBake Find(string name)
        {
            return Resources.Load<WorldBake>(Folder + "/" + name);
        }

        public WorldBakeData Load(bool withPaint)
        {
            using (var stream = new MemoryStream(Data.bytes, false))
                return WorldBakeData.Read(stream, withPaint);
        }
    }
}
