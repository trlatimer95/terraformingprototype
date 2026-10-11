using System.Collections.Generic;
using UnityEngine;
using Terraform.Core;
using Terraform.Span;

namespace Terraform.Simulation
{
    /// <summary>What a world is built with. Plain values, so a server and a test can make one.</summary>
    public sealed class TerrainWorldSettings
    {
        /// <summary>Heightmap spacing, and the scale a click works at.</summary>
        public float CellSize = 1f;

        /// <summary>Underground storage spacing: 1 m is one column per square metre.</summary>
        public float ColumnSize = 1f;

        public float BrickMetres = 4f;
        public float FloorMetres = 0f;

        /// <summary>Steepest ground allowed, as rise per run. 3.0 is about 72 degrees.</summary>
        public float MaxSlope = 3f;

        /// <summary>0 leaves a sharp point where you clicked; above that the ring around it relaxes.</summary>
        public float Rounding;

        /// <summary>Zero means roll a fresh seed.</summary>
        public uint OreSeed = 20260909u;

        /// <summary>Words looked for in painted layer names, one per span material.</summary>
        public string TopsoilMatch = "grass";
        public string SubsoilMatch = "sand";
        public string RockMatch = "rock";
    }

    /// <summary>The outcome of a surface edit: whether it happened, and which vertices it could have moved.</summary>
    public struct SurfaceEdit
    {
        public bool Applied;
        public string Refusal;
        public float Volume;

        /// <summary>
        /// Height units the edit wrote: Moved counts every move, Net cancels rises against falls.
        /// What a player is charged, and exact -- see ITerrainCommand.MovedUnits.
        /// </summary>
        public int MovedUnits;
        public int NetUnits;

        public float MovedMetres { get { return MovedUnits * HeightGrid.MetresPerUnit; } }

        /// <summary>Vertices that may have moved, inclusive. The whole grid for an undo.</summary>
        public int VertexMinX, VertexMinZ, VertexMaxX, VertexMaxZ;
    }

    /// <summary>The outcome of a swing.</summary>
    public struct DigResult
    {
        public bool Applied;
        public string Note;
        public float RemovedCubicMetres;

        /// <summary>Bricks the swing reached, to rebuild and re-hole.</summary>
        public List<int> TouchedBricks;
    }

    /// <summary>
    /// The terrain as the simulation holds it: surface heights, what lies under them, where the
    /// ore is, and every edit rule -- with no camera, input, renderer or scene anywhere in it.
    ///
    /// This is the part a dedicated server runs and a test drives. Everything that draws the
    /// world or aims a tool at it asks this for an edit and is told what changed.
    /// </summary>
    public sealed class TerrainWorld
    {
        public readonly TerrainWorldSettings Settings;
        public readonly HeightGrid Grid;
        public readonly HybridWorld Hybrid;
        readonly CommandLog _log = new CommandLog();

        /// <summary>
        /// What the surface is painted with at a world position, as a lowercase layer name, or
        /// empty. Supplied by whatever knows the paint: the baked world, or the live terrain.
        /// Without it the strata are the same everywhere.
        /// </summary>
        public System.Func<float, float, string> DominantLayerAt;

        public float CellSize { get { return Settings.CellSize; } }
        public float ColumnSize { get { return Hybrid.Spans.ColumnSize; } }
        public float MaxSlope { get { return Settings.MaxSlope; } }
        public float WorldMetresX { get { return Grid.CellsX * Grid.CellSize; } }

        /// <summary>The slope limit as a step between two adjacent samples.</summary>
        public int MaxStepUnits
        {
            get { return Mathf.Max(1, Mathf.RoundToInt(Settings.MaxSlope * Settings.CellSize * HeightGrid.UnitsPerMetre)); }
        }

        public float SeamError { get; private set; }
        public string LastProfileName { get; private set; }
        public IReadOnlyList<OreField.Found> Deposits { get { return _deposits; } }

        List<OreField.Found> _deposits = new List<OreField.Found>();

        public TerrainWorld(HeightGrid grid, TerrainWorldSettings settings)
        {
            Grid = grid;
            Settings = settings;

            Hybrid = new HybridWorld(new VertexGround(grid), settings.ColumnSize,
                                     Mathf.Max(1, Mathf.RoundToInt(settings.BrickMetres / settings.CellSize)),
                                     settings.FloorMetres);

            // What the surface is painted with decides what lies under it. Without this the
            // strata are the same everywhere, so a rock face reads as rock from above and turns
            // to grass and sand as soon as anyone cuts into it.
            Hybrid.SoilProfile = SoilProfileAt;

            // The terrain keeps drawing every cell it has not been holed for, so the spans must
            // not draw ground on top of it.
            Hybrid.SurfaceCoveredElsewhere = (colX, colZ) =>
            {
                int per = Hybrid.ColumnsPerCell;
                return !CellDugOpen(colX / per, colZ / per);
            };
        }

        // ---- addressing ------------------------------------------------------------------

        public int InteractionCells { get { return Grid.CellsX; } }

        /// <summary>Interaction cell under a world point.</summary>
        public bool InteractionCellAt(Vector3 world, out int cx, out int cz)
        {
            cx = Mathf.FloorToInt((world.x - Grid.Origin.x) / Settings.CellSize);
            cz = Mathf.FloorToInt((world.z - Grid.Origin.z) / Settings.CellSize);
            return cx >= 0 && cz >= 0 && cx < Grid.CellsX && cz < Grid.CellsZ;
        }

        /// <summary>Height at the middle of an interaction cell.</summary>
        public float InteractionHeight(int cx, int cz)
        {
            return VertexSurface.MetresAt(Grid, cx + 0.5f, cz + 0.5f);
        }

        /// <summary>Whether the spans own the ground under an interaction cell.</summary>
        public bool InteractionCeded(int cx, int cz)
        {
            return Hybrid.CellCeded(cx, cz);
        }

        public void ColumnAt(float x, float z, out int cx, out int cz)
        {
            cx = Mathf.FloorToInt((x - Hybrid.Spans.Origin.x) / Hybrid.Spans.ColumnSize);
            cz = Mathf.FloorToInt((z - Hybrid.Spans.Origin.z) / Hybrid.Spans.ColumnSize);
        }

        /// <summary>
        /// Is any part of this cell actually dug through to the sky? A tunnel under an intact
        /// roof needs no hole at all; only this does.
        /// </summary>
        public bool CellDugOpen(int cx, int cz)
        {
            int per = Hybrid.ColumnsPerCell;

            // Strictly inside the cell. Columns are cells, not vertices, so index per is the
            // FIRST column of the next cell along.
            for (int j = 0; j < per; j++)
                for (int i = 0; i < per; i++)
                    if (Hybrid.ColumnOpen(cx * per + i, cz * per + j)) return true;

            return false;
        }

        // ---- surface edits ---------------------------------------------------------------

        /// <summary>
        /// Move one vertex by a number of height units. The rect in the result is the ring the
        /// rounding and the repose check can reach, one further than the vertex's own cells.
        /// </summary>
        public SurfaceEdit Sculpt(int vx, int vz, int deltaUnits)
        {
            int ox = Mathf.Max(0, vx - 1);
            int oz = Mathf.Max(0, vz - 1);
            int ex = Mathf.Min(Grid.CellsX, vx + 1);
            int ez = Mathf.Min(Grid.CellsZ, vz + 1);

            var command = new VertexAdjustCommand(ox, oz, ex - ox + 1, ez - oz + 1,
                                                  vx, vz, deltaUnits, MaxStepUnits, Settings.Rounding);

            return Apply(command, vx - 2, vz - 2, vx + 1, vz + 1);
        }

        /// <summary>Level the 2 x 2 cells at (cx, cz) to the height at the middle of the first.</summary>
        public SurfaceEdit Flatten(int cx, int cz)
        {
            float target = InteractionHeight(cx, cz);
            var command = new FlattenAreaCommand(cx, cz, 2, 2, HeightGrid.ToRaw(target));
            return Apply(command, cx - 2, cz - 2, cx + 2, cz + 2);
        }

        /// <summary>
        /// Raise or lower a square of vertices around (vx, vz) by one step each, the whole block
        /// keeping its shape as it moves. Radius 0 is the single vertex the sculpt tool has always
        /// moved; wider brushes shift more ground per click and cost proportionally more material.
        /// </summary>
        public SurfaceEdit SculptArea(int vx, int vz, int radius, int deltaUnits)
        {
            int r = Mathf.Max(0, radius);
            int x0 = Mathf.Max(0, vx - r), z0 = Mathf.Max(0, vz - r);
            int x1 = Mathf.Min(Grid.CellsX, vx + r), z1 = Mathf.Min(Grid.CellsZ, vz + r);

            var command = new AdjustCellCommand(x0, z0, x1 - x0 + 1, z1 - z0 + 1, deltaUnits, MaxStepUnits);
            return Apply(command, x0 - 2, z0 - 2, x1 + 1, z1 + 1);
        }

        /// <summary>
        /// Move a block of cells one step closer to a level. Repeat to finish the pad: deep ground
        /// takes more clicks than a shallow lip, and each click moves a countable amount.
        /// stepUnits of 0 levels it outright.
        /// </summary>
        public SurfaceEdit LevelArea(int cx0, int cz0, int cellsW, int cellsH, ushort targetRaw, int stepUnits)
        {
            if (!ClampPad(ref cx0, ref cz0, ref cellsW, ref cellsH)) return new SurfaceEdit { Refusal = "that pad is off the edge of the world" };

            var command = new LevelTowardCommand(cx0, cz0, cellsW + 1, cellsH + 1, targetRaw, stepUnits);
            return Apply(command, cx0 - 2, cz0 - 2, cx0 + cellsW + 1, cz0 + cellsH + 1);
        }

        /// <summary>How much more work a pad needs: what is already level, and the material either way.</summary>
        public struct LevelPlan
        {
            public int Cells;
            public int Vertices;
            public int AtLevel;
            public int CutUnits;    // units of ground standing above the level
            public int FillUnits;   // units of hollow below it

            public float CutMetres { get { return CutUnits * HeightGrid.MetresPerUnit; } }
            public float FillMetres { get { return FillUnits * HeightGrid.MetresPerUnit; } }
            public bool Level { get { return CutUnits == 0 && FillUnits == 0; } }
        }

        /// <summary>
        /// What LevelArea still has to do, without touching anything. The grid overlay and the
        /// tool read this to tell a player whether the ground under them is actually flat -- the
        /// question voxel digging cannot answer and this model can, exactly.
        /// </summary>
        public LevelPlan PlanLevel(int cx0, int cz0, int cellsW, int cellsH, ushort targetRaw)
        {
            var plan = new LevelPlan();
            if (!ClampPad(ref cx0, ref cz0, ref cellsW, ref cellsH)) return plan;

            plan.Cells = cellsW * cellsH;

            for (int vz = cz0; vz <= cz0 + cellsH; vz++)
            {
                for (int vx = cx0; vx <= cx0 + cellsW; vx++)
                {
                    int difference = Grid.GetRaw(vx, vz) - targetRaw;
                    plan.Vertices++;

                    if (difference > 0) plan.CutUnits += difference;
                    else if (difference < 0) plan.FillUnits += -difference;
                    else plan.AtLevel++;
                }
            }

            return plan;
        }

        /// <summary>Trim a pad to the grid. False when nothing of it is left.</summary>
        bool ClampPad(ref int cx0, ref int cz0, ref int cellsW, ref int cellsH)
        {
            int x1 = Mathf.Min(Grid.CellsX, cx0 + Mathf.Max(1, cellsW));
            int z1 = Mathf.Min(Grid.CellsZ, cz0 + Mathf.Max(1, cellsH));
            cx0 = Mathf.Max(0, cx0);
            cz0 = Mathf.Max(0, cz0);
            cellsW = x1 - cx0;
            cellsH = z1 - cz0;
            return cellsW > 0 && cellsH > 0;
        }

        SurfaceEdit Apply(VertexRectCommand command, int rx0, int rz0, int rx1, int rz1)
        {
            var edit = new SurfaceEdit();

            if (!_log.Execute(command, Grid))
            {
                float step = Settings.MaxSlope * Settings.CellSize;
                edit.Refusal = string.Format(
                    "step limit - at most {0:0.##} m to a neighbour, {1:0.##} m diagonally. Raise the ring first.",
                    step, step * 1.41421356f);
                return edit;
            }

            if (!Hybrid.ResyncCells(rx0, rz0, rx1, rz1))
            {
                _log.Undo(Grid);
                Hybrid.ResyncCells(rx0, rz0, rx1, rz1);
                Hybrid.ClearDirty();

                edit.Refusal = string.Format("would leave {0:0.00} m of roof over a tunnel, minimum {1:0.00} m",
                                             Hybrid.LastRoofMetres, HybridWorld.MinRoof);
                return edit;
            }

            // The command already measured what it moved, over the triangulation the terrain
            // uses; recomputing it here would be a second opinion that could disagree.
            edit.Applied = true;
            edit.Volume = command.SignedVolume;
            edit.MovedUnits = command.MovedUnits;
            edit.NetUnits = command.NetUnits;

            // Cells rx..rx1 have corners rx..rx1+1: only those vertices can have moved.
            edit.VertexMinX = rx0;
            edit.VertexMinZ = rz0;
            edit.VertexMaxX = rx1 + 1;
            edit.VertexMaxZ = rz1 + 1;
            return edit;
        }

        /// <summary>Take back the last surface edit. Moves anything, so reports the whole grid.</summary>
        public SurfaceEdit Undo()
        {
            var edit = new SurfaceEdit();
            if (!_log.Undo(Grid)) return edit;

            edit.Applied = true;
            edit.VertexMaxX = Grid.CellsX;
            edit.VertexMaxZ = Grid.CellsZ;
            return edit;
        }

        // ---- digging ----------------------------------------------------------------------

        /// <summary>
        /// One swing. <paramref name="fromSurface"/>: a swing that hit the terrain follows the
        /// surface; one that hit dug ground cuts a band around the point instead.
        /// </summary>
        public DigResult Mine(Vector3 at, float footprint, float bite, bool selective, bool fromSurface)
        {
            var result = new DigResult();
            byte target = SpanMaterials.Rock;

            if (selective)
            {
                int mx, mz;
                ColumnAt(at.x, at.z, out mx, out mz);

                Hybrid.Cede(Hybrid.BrickOfColumn(Mathf.Max(0, mx)), Hybrid.BrickOfColumn(Mathf.Max(0, mz)));

                target = Hybrid.Spans.MaterialAt(mx, mz, SpanGrid.ToMm(at.y));
                if (target == 255)
                {
                    result.Note = "aimed at air";
                    result.TouchedBricks = new List<int>(Hybrid.Dirty);
                    return result;
                }
            }

            result.RemovedCubicMetres = Hybrid.Mine(at, footprint, bite, target, selective, fromSurface);
            result.Applied = true;
            result.Note = string.Format("{0} {1:0.000} m^3",
                selective ? SpanMaterials.Names[target < SpanMaterials.Count ? target : 0] : "everything",
                result.RemovedCubicMetres);

            // Before anything flushes and forgets them.
            result.TouchedBricks = new List<int>(Hybrid.Dirty);
            return result;
        }

        // ---- soil and ore ----------------------------------------------------------------

        /// <summary>
        /// Topsoil and subsoil depth for one column, from what the surface is painted with there.
        /// Bare rock gets neither; sand gets no turf; anything else is ordinary ground.
        /// </summary>
        public Vector2 SoilProfileAt(int colX, int colZ)
        {
            var normal = new Vector2(HybridWorld.TopsoilDepth, HybridWorld.SubsoilDepth);
            if (DominantLayerAt == null) return normal;

            float wx = Hybrid.Spans.WorldX(colX) + Hybrid.Spans.ColumnSize * 0.5f;
            float wz = Hybrid.Spans.WorldZ(colZ) + Hybrid.Spans.ColumnSize * 0.5f;

            string dominant = DominantLayerAt(wx, wz);
            if (string.IsNullOrEmpty(dominant)) return normal;

            LastProfileName = dominant;

            if (!string.IsNullOrEmpty(Settings.RockMatch) && dominant.Contains(Settings.RockMatch.ToLowerInvariant()))
                return Vector2.zero;                                   // rock all the way up

            if (!string.IsNullOrEmpty(Settings.SubsoilMatch) && dominant.Contains(Settings.SubsoilMatch.ToLowerInvariant()))
                return new Vector2(0f, HybridWorld.SubsoilDepth);      // no turf over sand

            return normal;
        }

        /// <summary>Soil above the rock at a world point, in metres.</summary>
        public float SoilThicknessAt(float worldX, float worldZ)
        {
            int colX = Mathf.Clamp(Mathf.FloorToInt((worldX - Hybrid.Spans.Origin.x) / Hybrid.Spans.ColumnSize), 0, Hybrid.Spans.ColumnsX - 1);
            int colZ = Mathf.Clamp(Mathf.FloorToInt((worldZ - Hybrid.Spans.Origin.z) / Hybrid.Spans.ColumnSize), 0, Hybrid.Spans.ColumnsZ - 1);

            Vector2 profile = SoilProfileAt(colX, colZ);
            return profile.x + profile.y;
        }

        /// <summary>
        /// Build the deposit field. Elevation is normalised across this world, so "high ground"
        /// means high for here whether the terrain sits at four metres or four hundred.
        /// </summary>
        public void BuildOreField()
        {
            float lowest = float.MaxValue;
            float highest = float.MinValue;

            for (int vz = 0; vz <= Grid.CellsZ; vz++)
            {
                for (int vx = 0; vx <= Grid.CellsX; vx++)
                {
                    float m = Grid.GetMetres(vx, vz);
                    if (m < lowest) lowest = m;
                    if (m > highest) highest = m;
                }
            }

            float span = Mathf.Max(0.001f, highest - lowest);
            uint seed = Settings.OreSeed != 0u ? Settings.OreSeed : (uint)Random.Range(1, int.MaxValue);

            Hybrid.Ore = new OreField(
                (float wx, float wz, out float elevation, out bool rocky) =>
                {
                    elevation = Mathf.Clamp01((VertexSurface.MetresAtWorld(Grid, wx, wz) - lowest) / span);
                    rocky = SoilThicknessAt(wx, wz) < 0.05f;
                },
                seed);

            Debug.LogFormat("[TerrainWorld] ore field seed {0}, terrain {1:0.0} m to {2:0.0} m", seed, lowest, highest);
        }

        /// <summary>Every deposit inside this world, nearest the middle first.</summary>
        public void FindDeposits()
        {
            float minX = Grid.Origin.x, minZ = Grid.Origin.z;
            float maxX = minX + Grid.CellsX * Grid.CellSize, maxZ = minZ + Grid.CellsZ * Grid.CellSize;
            var middle = new Vector2((minX + maxX) * 0.5f, (minZ + maxZ) * 0.5f);

            _deposits = Hybrid.Ore == null
                ? new List<OreField.Found>()
                : Hybrid.Ore.Enumerate(minX, minZ, maxX, maxZ, middle);

            var counts = new int[SpanMaterials.Count];
            for (int i = 0; i < _deposits.Count; i++) counts[_deposits[i].Material]++;

            Debug.LogFormat("[TerrainWorld] {0} deposits in this world: {1} coal, {2} iron, {3} copper, {4} silver.",
                            _deposits.Count, counts[SpanMaterials.Coal], counts[SpanMaterials.Iron],
                            counts[SpanMaterials.Copper], counts[SpanMaterials.Silver]);
        }

        /// <summary>The deposit nearest a point, as a bearing and a depth -- a direction, not a map.</summary>
        public string NearestOreReport(Vector3 from)
        {
            if (_deposits.Count == 0) return "none in this world";

            int best = -1;
            float bestSq = float.MaxValue;

            for (int i = 0; i < _deposits.Count; i++)
            {
                float dx = _deposits[i].X - from.x;
                float dz = _deposits[i].Z - from.z;
                float sq = dx * dx + dz * dz;
                if (sq >= bestSq) continue;
                bestSq = sq;
                best = i;
            }

            OreField.Found d = _deposits[best];
            float distance = Mathf.Sqrt(bestSq);
            float dig = SoilThicknessAt(d.X, d.Z) + d.Depth;

            string where = distance <= d.Radius
                ? "underfoot"
                : string.Format("{0:0} m {1}", distance, Compass(d.X - from.x, d.Z - from.z));

            return string.Format("{0}  {1}, dig {2:0.0} m{3}",
                                 SpanMaterials.Names[d.Material], where, dig, d.Outcrops ? "  (outcrops)" : "");
        }

        static string Compass(float dx, float dz)
        {
            float bearing = Mathf.Atan2(dx, dz) * Mathf.Rad2Deg;
            if (bearing < 0f) bearing += 360f;
            string[] points = { "N", "NE", "E", "SE", "S", "SW", "W", "NW" };
            return points[Mathf.RoundToInt(bearing / 45f) % 8];
        }

        /// <summary>What the surface is painted with at a cell, and what that implies underneath.</summary>
        public string GroundReport(int cx, int cz)
        {
            if (DominantLayerAt == null) return "no paint - strata are uniform";

            float wx = Grid.Origin.x + (cx + 0.5f) * Settings.CellSize;
            float wz = Grid.Origin.z + (cz + 0.5f) * Settings.CellSize;

            string dominant = DominantLayerAt(wx, wz);
            if (string.IsNullOrEmpty(dominant)) return "surface unpainted here";

            int colX = Mathf.Clamp(cx * Hybrid.ColumnsPerCell, 0, Hybrid.Spans.ColumnsX - 1);
            int colZ = Mathf.Clamp(cz * Hybrid.ColumnsPerCell, 0, Hybrid.Spans.ColumnsZ - 1);
            Vector2 profile = SoilProfileAt(colX, colZ);

            string shortName = dominant.Contains("rock") ? "rock" : dominant.Contains("grass") ? "grass"
                             : dominant.Contains("sand") ? "sand" : dominant;

            return string.Format("{0} -> topsoil {1:0.##} m, subsoil {2:0.##} m", shortName, profile.x, profile.y);
        }

        // ---- diagnostics -------------------------------------------------------------------

        /// <summary>
        /// How far a ceded patch departs from the surface the terrain would have drawn. Measured
        /// inside columns, because the corners agree by construction.
        /// </summary>
        public void CheckSeam()
        {
            float worst = 0f;

            for (int bz = 0; bz < Hybrid.BricksZ; bz++)
            {
                for (int bx = 0; bx < Hybrid.BricksX; bx++)
                {
                    if (!Hybrid.BrickCeded(bx, bz)) continue;

                    int x0 = bx * Hybrid.ColumnsPerBrick;
                    int z0 = bz * Hybrid.ColumnsPerBrick;

                    for (int j = 0; j < Hybrid.ColumnsPerBrick; j++)
                        for (int i = 0; i < Hybrid.ColumnsPerBrick; i++)
                            worst = Mathf.Max(worst, Departure(x0 + i, z0 + j));
                }
            }

            SeamError = worst;
        }

        static readonly Vector2[] Samples =
        {
            new Vector2(0.5f, 0.5f),
            new Vector2(0.25f, 0.25f), new Vector2(0.75f, 0.25f),
            new Vector2(0.25f, 0.75f), new Vector2(0.75f, 0.75f),
        };

        float Departure(int colX, int colZ)
        {
            if (!Hybrid.Spans.InBounds(colX, colZ)) return 0f;

            float c00 = Hybrid.CornerMetres(colX, colZ, 0, 0);
            float c10 = Hybrid.CornerMetres(colX, colZ, 1, 0);
            float c11 = Hybrid.CornerMetres(colX, colZ, 1, 1);
            float c01 = Hybrid.CornerMetres(colX, colZ, 0, 1);

            bool swap = Hybrid.SwapCapDiagonal(colX, colZ);

            float k = 1f / Hybrid.ColumnsPerCell;
            float u0 = colX / (float)Hybrid.ColumnsPerCell;
            float v0 = colZ / (float)Hybrid.ColumnsPerCell;

            float worst = 0f;

            for (int i = 0; i < Samples.Length; i++)
            {
                float u = Samples[i].x, v = Samples[i].y;

                float drawn = swap
                    ? (u + v <= 1f ? c00 * (1f - u - v) + c10 * u + c01 * v
                                   : c11 * (u + v - 1f) + c10 * (1f - v) + c01 * (1f - u))
                    : (v <= u ? c00 * (1f - u) + c10 * (u - v) + c11 * v
                              : c00 * (1f - v) + c11 * u + c01 * (v - u));

                float truth = VertexSurface.MetresAt(Grid, u0 + u * k, v0 + v * k);
                worst = Mathf.Max(worst, Mathf.Abs(drawn - truth));
            }

            return worst;
        }
    }
}
