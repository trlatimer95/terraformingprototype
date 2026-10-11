using UnityEngine;
using Terraform.Core;
using Terraform.Span;

namespace Terraform.Simulation
{
    /// <summary>
    /// A demonstration adit: where one would go on this ground, and cutting it.
    ///
    /// The site also anchors the viewpoints and the fallback ore body, so it is chosen whether or
    /// not the mine is cut. Cutting it is worth having on generated ground with nothing else to
    /// look at, and in the way on real terrain, which should start as authored.
    /// </summary>
    public static class DemoMine
    {
        public struct Site
        {
            public float X, Z, Floor;
            public bool Found;
        }

        /// <summary>
        /// The flat-ish shelf with the steepest monotonic rise east of it.
        ///
        /// Every column in the world is a candidate, which at four kilometres is sixteen million of
        /// them -- five seconds of a player's launch, most of the wait before they can move. Each row
        /// is searched on its own across the machine's cores instead, and the winners compared
        /// afterwards in row order, so the site is the same one the single-threaded search chose:
        /// a server and a client have to agree about where the demo mine is.
        /// </summary>
        public static Site ChooseSite(TerrainWorld world)
        {
            HeightGrid grid = world.Grid;
            float cell = world.CellSize;

            int run = Mathf.Max(1, Mathf.RoundToInt(8f / cell));
            int width = Mathf.Max(1, Mathf.RoundToInt(2f / cell));

            // One entry per row: the best rise found in it and where, or -1 for no candidate.
            var rowRise = new float[grid.CellsZ];
            var rowCx = new int[grid.CellsZ];
            for (int i = 0; i < rowCx.Length; i++) rowCx[i] = -1;

            System.Threading.Tasks.Parallel.For(width, grid.CellsZ - width, cz =>
            {
                float bestInRow = 0f;
                int bestAt = -1;

                for (int cx = width; cx < grid.CellsX - run - 1; cx++)
                {
                    float baseHeight = grid.GetMetres(cx, cz);

                    float flatness = 0f;
                    for (int d = -width; d <= width; d++)
                        flatness = Mathf.Max(flatness, Mathf.Abs(grid.GetMetres(cx, cz + d) - baseHeight));

                    if (flatness > 1.5f) continue;

                    float rise = 0f;
                    bool climbs = true;

                    for (int d = 1; d <= run; d++)
                    {
                        float h = grid.GetMetres(cx + d, cz);
                        if (h < baseHeight + rise - 0.5f) { climbs = false; break; }
                        rise = Mathf.Max(rise, h - baseHeight);
                    }

                    if (!climbs || rise < 4f) continue;
                    if (rise > bestInRow) { bestInRow = rise; bestAt = cx; }
                }

                rowRise[cz] = bestInRow;
                rowCx[cz] = bestAt;
            });

            // Strictly greater, walking the rows in order: the earliest row holding the highest rise
            // wins, which is the one the sequential search kept.
            float best = 0f;
            int bestCx = -1, bestCz = -1;

            for (int cz = width; cz < grid.CellsZ - width; cz++)
            {
                if (rowCx[cz] < 0 || rowRise[cz] <= best) continue;

                best = rowRise[cz];
                bestCx = rowCx[cz];
                bestCz = cz;
            }

            var site = new Site();

            if (bestCx < 0)
            {
                Debug.LogWarning("[DemoMine] no slope steep enough for an adit.");
                site.X = grid.Origin.x + grid.CellsX * cell * 0.5f;
                site.Z = grid.Origin.z + grid.CellsZ * cell * 0.5f;
                site.Floor = VertexSurface.MetresAtWorld(grid, site.X, site.Z) + 0.2f;
                return site;
            }

            site.Found = true;
            site.X = grid.Origin.x + bestCx * cell;
            site.Z = grid.Origin.z + bestCz * cell;
            site.Floor = grid.GetMetres(bestCx, bestCz) + 0.2f;

            Debug.LogFormat("[DemoMine] adit sited at ({0:0.#}, {1:0.#}), floor {2:0.##} m, rise {3:0.#} m",
                            site.X, site.Z, site.Floor, best);
            return site;
        }

        /// <summary>The fallback ore body, where the adit would go, for when the field is off.</summary>
        public static void PlaceOreBody(TerrainWorld world, Site site)
        {
            world.Hybrid.OreFootprint = new Rect(site.X + 3.5f, site.Z - 2f, 5f, 8f);
            world.Hybrid.OreTopMetres = site.Floor + 0.4f;
            world.Hybrid.OreBottomMetres = site.Floor - 2.6f;
        }

        /// <summary>
        /// Cut the bench and two corridors. Surface heights change, so the caller must redraw the
        /// whole surface afterwards; spans mark their own bricks dirty.
        /// </summary>
        public static void Carve(TerrainWorld world, Site site)
        {
            CutPortal(world, site);

            Corridor(world, new Vector3(site.X, site.Floor, site.Z), new Vector3(site.X + 7f, site.Floor, site.Z), 2.2f);
            Corridor(world, new Vector3(site.X + 5.5f, site.Floor, site.Z),
                     new Vector3(site.X + 5.5f, site.Floor - 1.8f, site.Z + 8f), 2.2f);
        }

        /// <summary>The bench the adit starts from. Levelled vertices leave the ring sloping up to it.</summary>
        static void CutPortal(TerrainWorld world, Site site)
        {
            HeightGrid grid = world.Grid;

            int cx0, cz0, cx1, cz1;
            grid.WorldToCell(new Vector3(site.X - 6f, 0f, site.Z - 2f), out cx0, out cz0);
            grid.WorldToCell(new Vector3(site.X, 0f, site.Z + 2f), out cx1, out cz1);

            cx0 = Mathf.Clamp(cx0, 0, grid.CellsX - 1);
            cz0 = Mathf.Clamp(cz0, 0, grid.CellsZ - 1);
            cx1 = Mathf.Clamp(cx1, cx0, grid.CellsX - 1);
            cz1 = Mathf.Clamp(cz1, cz0, grid.CellsZ - 1);

            ushort target = HeightGrid.ToRaw(site.Floor);

            for (int vz = cz0; vz <= cz1 + 1; vz++)
                for (int vx = cx0; vx <= cx1 + 1; vx++)
                    if (grid.InBounds(vx, vz) && grid.GetRaw(vx, vz) > target)   // only ever cut down
                        grid.SetRaw(vx, vz, target);
        }

        static void Corridor(TerrainWorld world, Vector3 from, Vector3 to, float size)
        {
            float length = Vector3.Distance(from, to);
            int steps = Mathf.CeilToInt(length / (world.ColumnSize * 0.5f));

            for (int i = 0; i <= steps; i++)
            {
                Vector3 at = Vector3.Lerp(from, to, i / (float)steps);

                int cx, cz;
                world.ColumnAt(at.x, at.z, out cx, out cz);
                if (!world.Hybrid.Spans.InBounds(cx, cz)) continue;

                float ceiling = at.y + size * 0.5f;
                if (SpanGrid.ToMetres(world.Hybrid.SurfaceMmAt(cx, cz)) < ceiling + 0.5f) continue;

                world.Hybrid.Mine(new Vector3(at.x, at.y + size * 0.5f - 0.001f, at.z), size, 0, false);
            }
        }
    }
}
