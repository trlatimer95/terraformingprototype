using System.Collections.Generic;
using UnityEngine;
using Terraform.Core;
using Terraform.Simulation;
using Terraform.Span;

namespace Terraform.View
{
    /// <summary>
    /// The ore around the viewer as small cubes seen through the ground: colour for which ore, size
    /// for how much of the block it is. For judging whether a vein can be followed, by comparing what
    /// the walls show with what is really there.
    ///
    /// Development only. It reads the server's blocks directly.
    /// </summary>
    public sealed class OreHeatmap : MonoBehaviour
    {
        /// <summary>How far it reaches, in blocks: sideways and up and down.</summary>
        public int Across = 9, UpDown = 16;

        public int Shown { get; private set; }

        // Brighter than the rock textures, because these are read against rock.
        static readonly Color[] Colours =
        {
            new Color(0.15f, 0.15f, 0.18f), new Color(1f, 0.35f, 0.12f), new Color(0.1f, 0.9f, 0.6f), new Color(0.85f, 0.92f, 1f)
        };

        static readonly List<Vector3> Verts = new List<Vector3>();
        static readonly List<Color> Tints = new List<Color>();
        static readonly List<int> Tris = new List<int>();

        TerrainWorld _world;
        Mesh _mesh;
        MeshRenderer _renderer;
        Vector3Int _built;
        int _builtEdits = -1;

        public void Initialise(TerrainWorld world)
        {
            _world = world;
            _builtEdits = -1;
            if (_mesh != null) return;

            _mesh = new Mesh { name = "Ore Heatmap", indexFormat = UnityEngine.Rendering.IndexFormat.UInt32 };
            _mesh.MarkDynamic();
            gameObject.AddComponent<MeshFilter>().sharedMesh = _mesh;
            _renderer = gameObject.AddComponent<MeshRenderer>();
            _renderer.sharedMaterial = MaterialLibrary.Build("ore heatmap", MaterialLibrary.Heatmap, MaterialLibrary.HeatmapShaders);
            _renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            _renderer.enabled = false;
        }

        void OnDestroy()
        {
            if (_mesh != null) Destroy(_mesh);
            if (_renderer != null && _renderer.sharedMaterial != null) Destroy(_renderer.sharedMaterial);
        }

        /// <summary>Rebuilt only when the viewer changes block or the ground changes.</summary>
        public void Tick(Vector3 viewer, bool show, int edits)
        {
            if (_renderer == null) return;
            _renderer.enabled = show && _renderer.sharedMaterial != null;
            if (!show) return;

            Vector3 local = viewer - _world.Grid.Origin;
            var at = new Vector3Int(Mathf.FloorToInt(local.x / _world.CellSize),
                                    GroundBlocks.LevelOf(SpanGrid.ToMm(viewer.y)),
                                    Mathf.FloorToInt(local.z / _world.CellSize));
            if (at == _built && edits == _builtEdits) return;

            _built = at;
            _builtEdits = edits;
            Rebuild(at);
        }

        void Rebuild(Vector3Int centre)
        {
            Verts.Clear(); Tints.Clear(); Tris.Clear();
            Shown = 0;

            float cell = _world.CellSize, tall = SpanGrid.ToMetres(GroundBlocks.BlockMm);
            GroundBlocks blocks = _world.Hybrid.Blocks;

            for (int cz = centre.z - Across; cz <= centre.z + Across; cz++)
            {
                for (int cx = centre.x - Across; cx <= centre.x + Across; cx++)
                {
                    if (cx < 0 || cz < 0 || cx >= _world.Grid.CellsX || cz >= _world.Grid.CellsZ) continue;
                    int top = GroundBlocks.LevelOf(SpanGrid.ToMm(_world.Hybrid.Ground.MetresAt(cx + 0.5f, cz + 0.5f)));

                    for (int level = centre.y - UpDown; level <= Mathf.Min(centre.y + UpDown, top); level++)
                    {
                        byte ore;
                        float share = blocks.OreShare(cx, cz, level, out ore);
                        if (GroundBlocks.Band(share) == 0) continue;

                        // The full contents only for blocks a vein reaches: it may be soil, or dug away.
                        BlockMix mix = blocks.At(cx, cz, level);
                        int units = mix.RichestOre(out ore);
                        if (units == 0) continue;
                        share = units / (float)mix.Total;

                        Color colour = Colours[ore - SpanMaterials.FirstOre];
                        colour.a = Mathf.Lerp(0.35f, 0.95f, share / 0.6f);
                        Cube(_world.Grid.Origin + new Vector3((cx + 0.5f) * cell, 0f, (cz + 0.5f) * cell) +
                             Vector3.up * ((level + 0.5f) * tall - _world.Grid.Origin.y),
                             Mathf.Lerp(0.05f, 0.21f, share / 0.6f), colour);
                        Shown++;
                    }
                }
            }

            _mesh.Clear();
            _mesh.SetVertices(Verts);
            _mesh.SetColors(Tints);
            _mesh.SetTriangles(Tris, 0);
            _mesh.RecalculateBounds();
        }

        static readonly int[] Faces =
        {
            0, 2, 1, 1, 2, 3,  4, 5, 6, 5, 7, 6,  0, 1, 4, 1, 5, 4,  2, 6, 3, 3, 6, 7,  0, 4, 2, 2, 4, 6,  1, 3, 5, 3, 7, 5
        };

        static void Cube(Vector3 centre, float half, Color colour)
        {
            int at = Verts.Count;
            for (int i = 0; i < 8; i++)
            {
                Verts.Add(centre + new Vector3((i & 1) == 0 ? -half : half, (i & 2) == 0 ? -half : half, (i & 4) == 0 ? -half : half));

                // Lit from above by hand, or a cube of one colour reads as a flat hexagon.
                Color c = colour * ((i & 2) == 0 ? 0.6f : 1f);
                c.a = colour.a;
                Tints.Add(c);
            }
            for (int i = 0; i < Faces.Length; i++) Tris.Add(at + Faces[i]);
        }
    }
}
