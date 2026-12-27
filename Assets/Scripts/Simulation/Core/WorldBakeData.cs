using System;
using System.IO;
using System.IO.Compression;
using UnityEngine;

namespace Terraform.Core
{
    /// <summary>
    /// A world read out of authored terrain once, offline, and saved: every vertex height, which
    /// painted layer is heaviest at each paint texel, and optionally the paint itself.
    ///
    /// Loading this replaces sampling live terrain at startup. The heights and the heaviest layer are
    /// all the simulation needs of the source -- the strata under a column come from that name -- so
    /// a server reads those and stops; the paint is last in the file, for clients only, and a server
    /// never decompresses it.
    ///
    /// No engine objects in here on purpose: a server can load a world with no scene, no terrain and
    /// no textures.
    ///
    /// Format: a small header, then everything else through one deflate stream. Heights are stored as
    /// the difference from the previous vertex in the row, which on terrain is mostly small numbers
    /// and compresses several times over.
    /// </summary>
    public sealed class WorldBakeData
    {
        const int Magic = 0x42574654;   // "TFWB"
        const int Version = 1;

        /// <summary>No layer painted here, or the layer has no texture to name it by.</summary>
        public const byte NoLayer = 255;

        public int CellsX;
        public int CellsZ;
        public float CellSize;
        public Vector3 Origin;

        /// <summary>Lowest height in metres the terrain must be able to draw up to.</summary>
        public float HeightRange;

        /// <summary>Lower-case name per layer, as the soil rules match against. Empty where unnamed.</summary>
        public string[] LayerNames = new string[0];

        /// <summary>Paint texels per side across the whole world. Zero when nothing is painted.</summary>
        public int SplatResolution;

        /// <summary>Raw heights, one per vertex, row by row.</summary>
        public ushort[] Heights;

        /// <summary>Heaviest layer per paint texel, row by row, or <see cref="NoLayer"/>.</summary>
        public byte[] Dominant;

        /// <summary>Paint weights, 0..255, [texel * layers + layer]. Null unless read with paint.</summary>
        public byte[] Weights;

        public int VertsX { get { return CellsX + 1; } }
        public int VertsZ { get { return CellsZ + 1; } }
        public int LayerCount { get { return LayerNames.Length; } }
        public float SpanX { get { return CellsX * CellSize; } }
        public float SpanZ { get { return CellsZ * CellSize; } }

        // ---- use ---------------------------------------------------------------------------------

        /// <summary>A fresh grid holding the baked heights.</summary>
        public HeightGrid BuildGrid()
        {
            var grid = new HeightGrid(CellsX, CellsZ, CellSize, Origin, 0f);
            for (int vz = 0; vz < VertsZ; vz++)
            {
                int row = vz * VertsX;
                for (int vx = 0; vx < VertsX; vx++) grid.SetRaw(vx, vz, Heights[row + vx]);
            }
            return grid;
        }

        /// <summary>Paint texel under a world position, clamped to the world.</summary>
        public int SplatIndex(float worldX, float worldZ)
        {
            int n = SplatResolution;
            int sx = Mathf.Clamp(Mathf.FloorToInt((worldX - Origin.x) / SpanX * n), 0, n - 1);
            int sz = Mathf.Clamp(Mathf.FloorToInt((worldZ - Origin.z) / SpanZ * n), 0, n - 1);
            return sz * n + sx;
        }

        /// <summary>The heaviest painted layer at a world position, lower-case; empty if none.</summary>
        public string DominantLayerAt(float worldX, float worldZ)
        {
            if (Dominant == null || SplatResolution <= 0) return string.Empty;
            byte layer = Dominant[SplatIndex(worldX, worldZ)];
            return layer < LayerNames.Length ? LayerNames[layer] : string.Empty;
        }

        /// <summary>Drop the paint once it has been handed to the terrain. The simulation never needs it.</summary>
        public void ReleasePaint() { Weights = null; }

        /// <summary>
        /// The heaviest of a texel's weights, first wins a tie -- the same rule the live reading of a
        /// painted terrain uses, so a baked world and a live one name the same ground the same way.
        /// </summary>
        public static byte PickDominant(byte[] weights, int offset, int layers)
        {
            int best = -1;
            int bestWeight = 0;
            for (int i = 0; i < layers; i++)
            {
                if (weights[offset + i] <= bestWeight) continue;
                bestWeight = weights[offset + i];
                best = i;
            }
            return best < 0 ? NoLayer : (byte)best;
        }

        /// <summary>
        /// A number that changes whenever anything the simulation reads from this map does, so saved
        /// ground can tell which version of the map it was made on.
        /// </summary>
        public ulong Fingerprint()
        {
            const ulong prime = 1099511628211UL;
            ulong h = 14695981039346656037UL;
            unchecked
            {
                h = (h ^ (ulong)CellsX) * prime;
                h = (h ^ (ulong)CellsZ) * prime;
                h = (h ^ (uint)BitConverter.SingleToInt32Bits(CellSize)) * prime;
                for (int i = 0; i < Heights.Length; i++) h = (h ^ Heights[i]) * prime;
                foreach (string name in LayerNames)
                {
                    foreach (char c in name) h = (h ^ c) * prime;
                    h = (h ^ 0xFFFF) * prime;
                }
                if (Dominant != null) for (int i = 0; i < Dominant.Length; i++) h = (h ^ Dominant[i]) * prime;
            }
            return h;
        }

        // ---- file ----------------------------------------------------------------------------------

        public void Write(Stream output)
        {
            if (Heights == null || Heights.Length != VertsX * VertsZ) throw new InvalidOperationException("heights do not match the grid");
            if (SplatResolution > 0 && (Dominant == null || Weights == null)) throw new InvalidOperationException("paint resolution set without paint");

            var header = new BinaryWriter(output);
            header.Write(Magic);
            header.Write(Version);
            header.Flush();

            using (var deflate = new DeflateStream(output, System.IO.Compression.CompressionLevel.Optimal, true))
            using (var w = new BinaryWriter(deflate))
            {
                w.Write(CellsX);
                w.Write(CellsZ);
                w.Write(CellSize);
                w.Write(Origin.x); w.Write(Origin.y); w.Write(Origin.z);
                w.Write(HeightRange);
                w.Write(LayerNames.Length);
                for (int i = 0; i < LayerNames.Length; i++) w.Write(LayerNames[i] ?? string.Empty);
                w.Write(SplatResolution);
                w.Flush();

                var row = new byte[VertsX * 2];
                for (int vz = 0; vz < VertsZ; vz++)
                {
                    int start = vz * VertsX;
                    ushort previous = 0;
                    for (int vx = 0; vx < VertsX; vx++)
                    {
                        ushort h = Heights[start + vx];
                        ushort delta = unchecked((ushort)(h - previous));
                        row[vx * 2] = (byte)delta;
                        row[vx * 2 + 1] = (byte)(delta >> 8);
                        previous = h;
                    }
                    deflate.Write(row, 0, row.Length);
                }

                if (SplatResolution > 0)
                {
                    deflate.Write(Dominant, 0, Dominant.Length);
                    deflate.Write(Weights, 0, Weights.Length);
                }
            }
        }

        /// <summary>Read a world. Without paint, stops after the heaviest-layer map.</summary>
        public static WorldBakeData Read(Stream input, bool withPaint)
        {
            var header = new BinaryReader(input);
            if (header.ReadInt32() != Magic) throw new InvalidDataException("not a baked world");
            int version = header.ReadInt32();
            if (version != Version) throw new InvalidDataException("baked world version " + version + ", expected " + Version);

            var d = new WorldBakeData();

            using (var deflate = new DeflateStream(input, CompressionMode.Decompress, true))
            using (var r = new BinaryReader(deflate))
            {
                d.CellsX = r.ReadInt32();
                d.CellsZ = r.ReadInt32();
                d.CellSize = r.ReadSingle();
                d.Origin = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                d.HeightRange = r.ReadSingle();
                d.LayerNames = new string[r.ReadInt32()];
                for (int i = 0; i < d.LayerNames.Length; i++) d.LayerNames[i] = r.ReadString();
                d.SplatResolution = r.ReadInt32();

                // BinaryReader buffers nothing beyond what it was asked for, so the raw stream
                // carries on exactly where the header ended.
                d.Heights = new ushort[d.VertsX * d.VertsZ];
                var row = new byte[d.VertsX * 2];
                for (int vz = 0; vz < d.VertsZ; vz++)
                {
                    ReadExactly(deflate, row);
                    int start = vz * d.VertsX;
                    ushort previous = 0;
                    for (int vx = 0; vx < d.VertsX; vx++)
                    {
                        ushort delta = (ushort)(row[vx * 2] | (row[vx * 2 + 1] << 8));
                        previous = unchecked((ushort)(previous + delta));
                        d.Heights[start + vx] = previous;
                    }
                }

                if (d.SplatResolution > 0)
                {
                    d.Dominant = new byte[d.SplatResolution * d.SplatResolution];
                    ReadExactly(deflate, d.Dominant);

                    if (withPaint)
                    {
                        d.Weights = new byte[d.Dominant.Length * d.LayerCount];
                        ReadExactly(deflate, d.Weights);
                    }
                }
            }

            return d;
        }

        static void ReadExactly(Stream s, byte[] buffer)
        {
            int read = 0;
            while (read < buffer.Length)
            {
                int n = s.Read(buffer, read, buffer.Length - read);
                if (n <= 0) throw new EndOfStreamException("baked world is truncated");
                read += n;
            }
        }
    }
}
