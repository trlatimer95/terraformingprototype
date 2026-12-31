using UnityEngine;

namespace Terraform.Core
{
    /// <summary>
    /// The shovel surface as a function. Every stored height is the height of a PLOT, one cell
    /// across and centred on a grid point, and the ground is the smooth blend of each plot with the
    /// eight around it: a quadratic B-spline.
    ///
    /// Two properties of that blend carry the whole tool. Moving one plot by a step changes the
    /// volume of the ground by exactly step x plot area, so a shovel is a count rather than a
    /// measurement. And plots sharing a height draw exactly flat wherever all nine agree, so a
    /// levelled pad is level and not merely close.
    ///
    /// A flattened plot is the exception: it is level right to its edges, and its neighbours keep their own
    /// heights and bend to meet it. See <see cref="WithFlats"/>.
    ///
    /// The blend is sampled <c>detail</c> times per cell and is straight between samples, because
    /// that is what a terrain heightmap draws. Everything that asks for a height -- the terrain, the
    /// span caps beside a pit, aiming -- goes through the same samples, so they meet exactly.
    /// </summary>
    public static class SmoothSurface
    {
        /// <summary>How far one plot's height reaches, in cells.</summary>
        public const float Influence = 1.5f;

        /// <summary>
        /// The three plots a coordinate blends, starting at <paramref name="first"/>, and their
        /// weights. The coordinate is in samples; plot p sits at sample p * detail.
        /// </summary>
        public static void Weights(int sample, int detail, out int first, out float w0, out float w1, out float w2)
        {
            // Nearest plot. A sample halfway between two gives the same blend from either side.
            int plot = FloorDiv(2 * sample + detail, 2 * detail);
            float t = (sample - plot * detail) / (float)detail;

            first = plot - 1;
            w0 = 0.5f * (0.5f - t) * (0.5f - t);
            w1 = 0.75f - t * t;
            w2 = 0.5f * (0.5f + t) * (0.5f + t);
        }

        static int FloorDiv(int a, int b)
        {
            int q = a / b;
            return a % b != 0 && a < 0 ? q - 1 : q;
        }

        static float Raw(HeightGrid g, int vx, int vz)
        {
            return g.GetRaw(Mathf.Clamp(vx, 0, g.CellsX), Mathf.Clamp(vz, 0, g.CellsZ));
        }

        /// <summary>
        /// How much a flattened plot decides the height this far from its middle, in cells: all of it to its
        /// edge, then less, and nothing by the middle of the next plot.
        /// </summary>
        static float Hold(float d)
        {
            if (d <= 0.5f) return 1f;
            if (d >= 1f) return 0f;
            float t = 2f - 2f * d;
            return t * t * (3f - 2f * t);
        }

        /// <summary>
        /// The blended height of a sample, given any flattened plots beside it. Inside one it is that plot's
        /// height exactly. Where two at different heights share an edge, the edge is half way between.
        /// </summary>
        static float WithFlats(HeightGrid g, int sx, int sz, int detail, float raw)
        {
            int px = FloorDiv(sx, detail), pz = FloorDiv(sz, detail);
            float fx = (sx - px * detail) / (float)detail, fz = (sz - pz * detail) / (float)detail;
            float rest = 1f, sum = 0f, weight = 0f, held = 0f;
            int holding = 0;

            for (int j = 0; j <= 1; j++)
            {
                for (int i = 0; i <= 1; i++)
                {
                    if (!g.IsFlat(px + i, pz + j)) continue;
                    float w = Hold(i == 0 ? fx : 1f - fx) * Hold(j == 0 ? fz : 1f - fz);
                    if (w <= 0f) continue;
                    float height = g.GetRaw(px + i, pz + j);
                    if (w >= 1f) { held += height; holding++; continue; }
                    // Weighted so that the nearer one is approaches its own edge, the less any other counts.
                    float share = w / (1f - w);
                    sum += share * height;
                    weight += share;
                    rest *= 1f - w;
                }
            }

            if (holding > 0) return held / holding;
            return weight > 0f ? raw * rest + sum / weight * (1f - rest) : raw;
        }

        /// <summary>Height of one sample, in metres.</summary>
        public static float SampleMetres(HeightGrid g, int sx, int sz, int detail)
        {
            int x, z;
            float a0, a1, a2, b0, b1, b2;
            Weights(sx, detail, out x, out a0, out a1, out a2);
            Weights(sz, detail, out z, out b0, out b1, out b2);

            float raw = b0 * (a0 * Raw(g, x, z)     + a1 * Raw(g, x + 1, z)     + a2 * Raw(g, x + 2, z))
                      + b1 * (a0 * Raw(g, x, z + 1) + a1 * Raw(g, x + 1, z + 1) + a2 * Raw(g, x + 2, z + 1))
                      + b2 * (a0 * Raw(g, x, z + 2) + a1 * Raw(g, x + 1, z + 2) + a2 * Raw(g, x + 2, z + 2));

            if (g.FlatPlots > 0) raw = WithFlats(g, sx, sz, detail, raw);
            return raw * HeightGrid.MetresPerUnit;
        }

        /// <summary>
        /// One row of samples, sx0 onward, into <paramref name="row"/>. The blend separates, so
        /// a whole map costs six multiplies a sample rather than nine. Safe on any thread.
        /// </summary>
        public static void SampleRow(HeightGrid g, int sx0, int count, int sz, int detail, float[] row)
        {
            int z;
            float b0, b1, b2;
            Weights(sz, detail, out z, out b0, out b1, out b2);

            int previous = int.MinValue;
            float c0 = 0f, c1 = 0f, c2 = 0f;
            bool anyFlat = g.FlatPlots > 0, flat = false;
            int beside = int.MinValue, pz = FloorDiv(sz, detail);

            for (int i = 0; i < count; i++)
            {
                int x;
                float a0, a1, a2;
                Weights(sx0 + i, detail, out x, out a0, out a1, out a2);

                if (x != previous)
                {
                    c0 = b0 * Raw(g, x, z)     + b1 * Raw(g, x, z + 1)     + b2 * Raw(g, x, z + 2);
                    c1 = b0 * Raw(g, x + 1, z) + b1 * Raw(g, x + 1, z + 1) + b2 * Raw(g, x + 1, z + 2);
                    c2 = b0 * Raw(g, x + 2, z) + b1 * Raw(g, x + 2, z + 1) + b2 * Raw(g, x + 2, z + 2);
                    previous = x;
                }

                float raw = a0 * c0 + a1 * c1 + a2 * c2;
                if (anyFlat)
                {
                    int px = FloorDiv(sx0 + i, detail);
                    if (px != beside)
                    {
                        beside = px;
                        flat = g.IsFlat(px, pz) || g.IsFlat(px + 1, pz) || g.IsFlat(px, pz + 1) || g.IsFlat(px + 1, pz + 1);
                    }
                    if (flat) raw = WithFlats(g, sx0 + i, sz, detail, raw);
                }
                row[i] = raw * HeightGrid.MetresPerUnit;
            }
        }

        /// <summary>
        /// Whether the square between four samples folds south-east to north-west. The flatter
        /// diagonal, the same rule <see cref="VertexSurface"/> uses for whole cells.
        /// </summary>
        public static bool AntiDiagonal(HeightGrid g, int sx, int sz, int detail)
        {
            float a = SampleMetres(g, sx, sz, detail);
            float b = SampleMetres(g, sx + 1, sz, detail);
            float c = SampleMetres(g, sx + 1, sz + 1, detail);
            float d = SampleMetres(g, sx, sz + 1, detail);
            return Mathf.Abs(a - c) > Mathf.Abs(b - d);
        }

        /// <summary>Height at a point in cell units, straight across the triangle it falls in.</summary>
        public static float MetresAt(HeightGrid g, float gx, float gz, int detail)
        {
            float fx = Mathf.Clamp(gx, 0f, g.CellsX) * detail;
            float fz = Mathf.Clamp(gz, 0f, g.CellsZ) * detail;

            int sx = Mathf.Min(Mathf.FloorToInt(fx), g.CellsX * detail - 1);
            int sz = Mathf.Min(Mathf.FloorToInt(fz), g.CellsZ * detail - 1);
            float u = fx - sx, v = fz - sz;

            float a = SampleMetres(g, sx, sz, detail);
            if (u == 0f && v == 0f) return a;   // on a sample, as every wall corner is

            float b = SampleMetres(g, sx + 1, sz, detail);
            float c = SampleMetres(g, sx + 1, sz + 1, detail);
            float d = SampleMetres(g, sx, sz + 1, detail);

            if (Mathf.Abs(a - c) <= Mathf.Abs(b - d))
            {
                return v <= u
                    ? a * (1f - u) + b * (u - v) + c * v
                    : a * (1f - v) + c * u + d * (v - u);
            }

            return u + v <= 1f
                ? a * (1f - u - v) + b * u + d * v
                : c * (u + v - 1f) + b * (1f - v) + d * (1f - u);
        }

        /// <summary>
        /// Shading normal at a point in cell units, from the samples either side, which is how a
        /// terrain shades its heightmap. Local, so an edit never costs a pass over the world.
        /// </summary>
        public static Vector3 NormalAt(HeightGrid g, float gx, float gz, int detail)
        {
            float step = 1f / detail;
            float dx = MetresAt(g, gx + step, gz, detail) - MetresAt(g, gx - step, gz, detail);
            float dz = MetresAt(g, gx, gz + step, detail) - MetresAt(g, gx, gz - step, detail);
            float across = 2f * step * g.CellSize;
            return new Vector3(-dx / across, 1f, -dz / across).normalized;
        }
    }

    /// <summary>The shovel surface, for everything that only needs to know where the ground is.</summary>
    public sealed class SmoothGround : IGroundSurface
    {
        public readonly HeightGrid Grid;
        readonly int _detail;

        public SmoothGround(HeightGrid grid, int samplesPerCell)
        {
            Grid = grid;
            _detail = Mathf.Max(1, samplesPerCell);
        }

        public int CellsX { get { return Grid.CellsX; } }
        public int CellsZ { get { return Grid.CellsZ; } }
        public float CellSize { get { return Grid.CellSize; } }
        public Vector3 Origin { get { return Grid.Origin; } }
        public int Version { get { return Grid.Version; } }
        public int SamplesPerCell { get { return _detail; } }

        public float SampleMetres(int sx, int sz) { return SmoothSurface.SampleMetres(Grid, sx, sz, _detail); }
        public void SampleRow(int sx0, int count, int sz, float[] row) { SmoothSurface.SampleRow(Grid, sx0, count, sz, _detail, row); }
        public float MetresAt(float gx, float gz) { return SmoothSurface.MetresAt(Grid, gx, gz, _detail); }
        public Vector3 NormalAt(float gx, float gz) { return SmoothSurface.NormalAt(Grid, gx, gz, _detail); }

        /// <summary>A column folds the way the sample square it lies in does.</summary>
        public bool SwapCapDiagonal(int cx, int cz, int ix, int iz, int columnsPerCell)
        {
            return SmoothSurface.AntiDiagonal(Grid, cx * _detail + ix * _detail / columnsPerCell,
                                              cz * _detail + iz * _detail / columnsPerCell, _detail);
        }
    }
}
