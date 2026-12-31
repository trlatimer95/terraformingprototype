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

        /// <summary>
        /// Samples drawn per cell for the smooth shovel surface, or 0 for the older surface that runs
        /// straight from grid point to grid point.
        /// </summary>
        public int SurfaceDetail;

        /// <summary>How far one shovel moves one plot, in height units. Two is 0.1 m.</summary>
        public int ShovelUnits = 2;

        /// <summary>Highest ground a shovel may build, in metres. Zero means no limit but the grid's own.</summary>
        public float CeilingMetres;

        public float BrickMetres = 4f;
        public float FloorMetres = 0f;

        /// <summary>Steepest ground allowed, as rise per run. 3.0 is about 72 degrees.</summary>
        public float MaxSlope = 3f;

        /// <summary>0 leaves a sharp point where you clicked; above that the ring around it relaxes.</summary>
        public float Rounding;

        /// <summary>Zero means roll a fresh seed.</summary>
        public uint OreSeed = 20260909u;

        /// <summary>Surface edits that can be taken back. A server shared by many players keeps one, for its own refusals.</summary>
        public int UndoSteps = 100;

        /// <summary>Words looked for in painted layer names, one per span material.</summary>
        public string TopsoilMatch = "grass";
        public string SubsoilMatch = "sand";
        public string RockMatch = "rock";
    }

    /// <summary>The outcome of a surface edit: whether it happened, and which vertices it could have moved.</summary>
    public struct SurfaceEdit
    {
        /// <summary>What a shovel took out of the ground or put into it, in whole units.</summary>
        public BlockMix Material;

        public bool Applied;
        public string Refusal;

        /// <summary>What was done, when the amounts alone do not say it.</summary>
        public string Note;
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

    /// <summary>A square of plots being brought to one height, a shovel at a time.</summary>
    public struct LevelSite
    {
        /// <summary>First plot, and how many across.</summary>
        public int X0, Z0, Size;
        public ushort TargetRaw;

        public bool Contains(int vx, int vz)
        {
            return vx >= X0 && vz >= Z0 && vx < X0 + Size && vz < Z0 + Size;
        }
    }

    /// <summary>What a level site still needs, counted in height units so it is exact.</summary>
    public struct SitePlan
    {
        public int Plots;
        public int AtLevel;
        public int CutUnits;
        public int FillUnits;

        /// <summary>Clicks left: a plot part of a shovel out still takes one.</summary>
        public int CutShovels;
        public int FillShovels;

        public bool Level { get { return Plots > 0 && AtLevel == Plots; } }
    }

    /// <summary>The outcome of a swing.</summary>
    public struct DigResult
    {
        /// <summary>What came out of the ground, in whole units: forty to the cubic metre.</summary>
        public BlockMix Yield;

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
            _log.Limit = settings.UndoSteps;

            Hybrid = new HybridWorld(GroundFor(grid, settings.SurfaceDetail), settings.ColumnSize,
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

        /// <summary>The surface a grid is drawn as. The renderer and the world must ask for the same one.</summary>
        public static IGroundSurface GroundFor(HeightGrid grid, int surfaceDetail)
        {
            return surfaceDetail > 0 ? (IGroundSurface)new SmoothGround(grid, surfaceDetail) : new VertexGround(grid);
        }

        /// <summary>Whether the surface is worked in plots, one shovel at a time.</summary>
        public bool Shovels { get { return Settings.SurfaceDetail > 0; } }

        /// <summary>Height of the drawn ground at a world point, in metres.</summary>
        public float GroundMetresAt(float worldX, float worldZ)
        {
            return Hybrid.Ground.MetresAt((worldX - Grid.Origin.x) / Grid.CellSize, (worldZ - Grid.Origin.z) / Grid.CellSize);
        }

        /// <summary>The drawn ground at the middle of a plot. Softer than the plot's own stored height.</summary>
        public Vector3 PlotWorld(int vx, int vz)
        {
            return new Vector3(Grid.Origin.x + vx * Grid.CellSize,
                               Grid.Origin.y + Hybrid.Ground.MetresAt(vx, vz),
                               Grid.Origin.z + vz * Grid.CellSize);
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
            return Hybrid.Ground.MetresAt(cx + 0.5f, cz + 0.5f);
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

        // ---- what a game connects to ----------------------------------------------------

        /// <summary>
        /// Asked before any ground moves. Return null to allow it, or the reason to show the player. For land
        /// claims, ground under buildings, tools worn out or bags too full. Keep it quick and change no ground
        /// in it: levelling can ask about many plots for one click.
        /// </summary>
        public System.Func<GroundWork, string> MayWork;

        /// <summary>
        /// Told of every change as it is made, before anything is redrawn. Change no ground in it. Most games
        /// want DiggableTerrain.GroundChanged instead, which comes once the new ground can be stood on.
        /// </summary>
        public event System.Action<GroundWork> Changed;

        /// <summary>Whose work is being done: a server's number for the player, or 0 when there is only one.</summary>
        public int Worker;

        string WhyNotWork(DigAction action, Bounds area)
        {
            return MayWork == null ? null : MayWork(new GroundWork { Player = Worker, Action = action, Area = area });
        }

        void Tell(DigAction action, Bounds area, BlockMix material)
        {
            if (Changed != null) Changed(new GroundWork { Player = Worker, Action = action, Area = area, Material = material });
        }

        /// <summary>The ground between two corners of the grid, from a shovel below its lowest point to a shovel above its highest.</summary>
        public Bounds AreaOf(int vx0, int vz0, int vx1, int vz1)
        {
            vx0 = Mathf.Clamp(vx0, 0, Grid.CellsX); vx1 = Mathf.Clamp(vx1, 0, Grid.CellsX);
            vz0 = Mathf.Clamp(vz0, 0, Grid.CellsZ); vz1 = Mathf.Clamp(vz1, 0, Grid.CellsZ);
            float low = float.MaxValue, high = float.MinValue;
            for (int vz = vz0; vz <= vz1; vz++)
                for (int vx = vx0; vx <= vx1; vx++)
                {
                    float h = Grid.GetMetres(vx, vz);
                    low = Mathf.Min(low, h);
                    high = Mathf.Max(high, h);
                }
            float shovel = Settings.ShovelUnits * HeightGrid.MetresPerUnit;
            low -= shovel;
            high += shovel;
            var area = new Bounds();
            area.SetMinMax(Grid.Origin + new Vector3(vx0 * Grid.CellSize, low, vz0 * Grid.CellSize), Grid.Origin + new Vector3(vx1 * Grid.CellSize, high, vz1 * Grid.CellSize));
            return area;
        }

        /// <summary>All the ground of one brick, from the bottom of the world to a shovel above its surface.</summary>
        public Bounds BrickArea(int brick)
        {
            int cells = Hybrid.CellsPerBrick, vx = brick % Hybrid.BricksX * cells, vz = brick / Hybrid.BricksX * cells;
            Bounds area = AreaOf(vx, vz, vx + cells, vz + cells);
            area.SetMinMax(new Vector3(area.min.x, Settings.FloorMetres, area.min.z), area.max);
            return area;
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

            return Work(DigAction.Level, command, vx - 2, vz - 2, vx + 1, vz + 1);
        }

        /// <summary>Level the 2 x 2 cells at (cx, cz) to the height at the middle of the first.</summary>
        public SurfaceEdit Flatten(int cx, int cz)
        {
            float target = InteractionHeight(cx, cz);
            var command = new FlattenAreaCommand(cx, cz, 2, 2, HeightGrid.ToRaw(target));
            return Work(DigAction.Level, command, cx - 2, cz - 2, cx + 2, cz + 2);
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
            return Work(deltaUnits < 0 ? DigAction.Dig : DigAction.Drop, command, x0 - 2, z0 - 2, x1 + 1, z1 + 1);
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
            return Work(DigAction.Level, command, cx0 - 2, cz0 - 2, cx0 + cellsW + 1, cz0 + cellsH + 1);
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

        // ---- the shovel ------------------------------------------------------------------

        /// <summary>Volume of one height unit over one plot, in cubic metres. Exact on the smooth surface.</summary>
        public float UnitVolume { get { return HeightGrid.MetresPerUnit * Grid.CellArea; } }

        /// <summary>Volume of one shovel, in cubic metres.</summary>
        public float ShovelVolume { get { return Settings.ShovelUnits * UnitVolume; } }

        /// <summary>
        /// Plots nearer the edge than this spill past it, where there is no ground to count.
        /// </summary>
        const int EdgePlots = 2;

        /// <summary>
        /// One shovel at one plot: dug for a negative direction, dropped for a positive one. The one
        /// action a click makes, and it either moves exactly one shovel or changes nothing and says why.
        ///
        /// The material goes to or comes from <paramref name="pack"/> in the same step, so a refused
        /// shovel moves neither and an applied one moves both.
        /// </summary>
        public SurfaceEdit Shovel(int vx, int vz, int direction, IMaterialStore pack = null)
        {
            return MovePlot(vx, vz, direction < 0 ? -Settings.ShovelUnits : Settings.ShovelUnits, pack);
        }

        const string Unsure = "only the server can say";
        bool _guessing;

        /// <summary>
        /// What a shovel will do, worked out on a player's own copy while the server's answer is on its
        /// way. Moves heights and nothing else, and only where there is no dug ground near enough for a
        /// tunnel or a rim to have a say; elsewhere it changes nothing and the player waits.
        /// </summary>
        public bool GuessShovel(DigRequest ask, Vector3 from, float reach, out int vx, out int vz)
        {
            vx = ask.Vx;
            vz = ask.Vz;
            _guessing = true;
            try
            {
                switch (ask.Action)
                {
                    case DigAction.Dig: return Shovel(vx, vz, -1).Applied;
                    case DigAction.Drop: return Shovel(vx, vz, +1).Applied;
                    case DigAction.Level: return LevelOne(ask.Site, from, reach, ask.Vx, ask.Vz, out vx, out vz).Applied;
                    case DigAction.Flatten: return FlattenPlot(vx, vz, ask.Site.TargetRaw).Applied;
                    default: return false;
                }
            }
            finally { _guessing = false; }
        }

        bool DugNear(int vx, int vz)
        {
            int per = Hybrid.ColumnsPerCell;
            for (int z = Mathf.Max(0, vz - 2) * per; z < Mathf.Min(Grid.CellsZ, vz + 2) * per; z++)
                for (int x = Mathf.Max(0, vx - 2) * per; x < Mathf.Min(Grid.CellsX, vx + 2) * per; x++)
                    if (Hybrid.IsMaterialised(x, z)) return true;
            return false;
        }

        SurfaceEdit MovePlot(int vx, int vz, int deltaUnits, IMaterialStore pack)
        {
            if (_guessing && DugNear(vx, vz)) return new SurfaceEdit { Refusal = Unsure };
            DigAction action = deltaUnits < 0 ? DigAction.Dig : DigAction.Drop;
            string refusal = WhyNotPlot(vx, vz, deltaUnits) ?? WhyNotWork(action, AreaOf(vx - 1, vz - 1, vx + 1, vz + 1));
            if (refusal != null) return new SurfaceEdit { Refusal = refusal };

            var command = new VertexAdjustCommand(vx, vz, 1, 1, vx, vz, deltaUnits, MaxStepUnits, 0f);
            if (_guessing)
            {
                bool may = command.Validate(Grid);
                if (may) command.Apply(Grid);
                return new SurfaceEdit { Applied = may };
            }
            SurfaceEdit edit = MoveGround(command, deltaUnits, pack);
            if (edit.Applied) Tell(action, AreaOf(edit.VertexMinX, edit.VertexMinZ, edit.VertexMaxX, edit.VertexMaxZ), edit.Material);
            return edit;
        }

        /// <summary>Make an edit that moves one plot by <paramref name="deltaUnits"/>, or only reshapes it, and its material with it.</summary>
        SurfaceEdit MoveGround(VertexRectCommand command, int deltaUnits, IMaterialStore pack, bool roofChecked = false)
        {
            int rx0 = command.Vx0 - 2, rz0 = command.Vz0 - 2, rx1 = command.Vx0 + command.W, rz1 = command.Vz0 + command.H;
            bool even = FlatNear(command.Vx0, command.Vz0) || roofChecked;
            command.Reach = Mathf.Max(command.Reach, Mathf.Abs(deltaUnits));
            WatchPlots(rx0, rz0, rx1, rz1, command.Reach);

            int units = Mathf.Abs(deltaUnits) * GroundBlocks.UnitsPerHeightUnit;
            BlockMix fill = deltaUnits <= 0 ? new BlockMix() : (pack ?? new MaterialPack()).ChooseFill(units);

            Hybrid.FillMaterial = fill.Bulk;
            SurfaceEdit edit = Apply(command, rx0, rz0, rx1, rz1, roofChecked);
            Hybrid.FillMaterial = SpanMaterials.Topsoil;
            if (!edit.Applied) return edit;

            GroundBlocks.Receipt receipt = Hybrid.Blocks.SettleShovel(deltaUnits < 0 ? units : 0, fill, even);
            command.Receipt = receipt;
            edit.Material = receipt.Moved;
            Carry(pack, receipt);
            return edit;
        }

        // ---- flattening one cell -----------------------------------------------------------

        /// <summary>
        /// Most a flatten may raise the ground. Anyone standing there is lifted with it, but only over
        /// PlayerBody.MaxStandUpStep, 1.5 m; more would bury them.
        /// </summary>
        const float FlattenRise = 1.4f;

        /// <summary>
        /// The height F flattens to with no level locked: that of a flat cell beside this one, the closest if
        /// there are several, so a pad grows level; otherwise the cell's own.
        /// </summary>
        public ushort FlattenLevel(int vx, int vz)
        {
            ushort own = Grid.GetRaw(vx, vz), best = own;
            if (Grid.IsFlat(vx, vz)) return own;
            int closest = int.MaxValue;
            for (int side = 0; side < 4; side++)
            {
                int x = vx + (side == 0 ? -1 : side == 1 ? 1 : 0), z = vz + (side == 2 ? -1 : side == 3 ? 1 : 0);
                if (!Grid.IsFlat(x, z)) continue;
                int off = Mathf.Abs(Grid.GetRaw(x, z) - own);
                if (off >= closest) continue;
                closest = off;
                best = Grid.GetRaw(x, z);
            }
            return best;
        }

        /// <summary>
        /// Make the cell drawn round one plot perfectly flat, to its edges and corners. No other plot changes
        /// height: the cells around it bend, in the half nearest it, to meet those edges. It stays flat
        /// whatever is done beside it, until it is itself dug or dropped on.
        ///
        /// Costs what the plot itself moves, which is nothing at its own height: what the high side loses
        /// fills the low side.
        /// </summary>
        public SurfaceEdit FlattenPlot(int vx, int vz, ushort targetRaw, IMaterialStore pack = null)
        {
            if (!Grid.InBounds(vx, vz)) return new SurfaceEdit { Refusal = "too close to the edge of the world" };
            if (_guessing && DugNear(vx, vz)) return new SurfaceEdit { Refusal = Unsure };

            int delta = targetRaw - Grid.GetRaw(vx, vz), units = Mathf.Abs(delta);
            if (delta == 0 && Grid.IsFlat(vx, vz)) return new SurfaceEdit { Refusal = "this cell is already flat" };

            string no = WhyNotPlot(vx, vz, delta);
            // A mix counts each material in a byte.
            if (no == null && units * GroundBlocks.UnitsPerHeightUnit > byte.MaxValue) no = "too far to move in one go - shovel it closer first";
            if (no == null && delta != 0 && !new VertexAdjustCommand(vx, vz, 1, 1, vx, vz, delta, MaxStepUnits, 0f).Validate(Grid))
                no = "too steep to flatten at that height - ease the slope around it first";
            DigAction action = delta < 0 ? DigAction.Dig : delta > 0 ? DigAction.Drop : DigAction.Level;
            no = no ?? WhyNotWork(action, AreaOf(vx - 1, vz - 1, vx + 1, vz + 1));
            if (no != null) return new SurfaceEdit { Refusal = no };

            // Tried first, to see what it does to the ground around it.
            var command = new FlattenPlotCommand(vx, vz, targetRaw);
            float[] before = Drawn(vx, vz);
            command.Apply(Grid);
            float[] after = Drawn(vx, vz);
            float rise = 0f, most = 0f;
            for (int i = 0; i < before.Length; i++)
            {
                rise = Mathf.Max(rise, after[i] - before[i]);
                most = Mathf.Max(most, Mathf.Abs(after[i] - before[i]));
            }
            if (rise > FlattenRise) no = "too deep to fill in one go - raise it with the shovel first";
            else if (_guessing) return new SurfaceEdit { Applied = true };
            else if (!Hybrid.RoofHolds(vx - 2, vz - 2, vx + 1, vz + 1)) no = RoofRefusal();
            command.Revert(Grid);
            if (no != null) return new SurfaceEdit { Refusal = no };

            command.Reach = Mathf.CeilToInt(most * HeightGrid.UnitsPerMetre) + 1;
            SurfaceEdit edit = MoveGround(command, delta, pack, true);
            float shovels = units / (float)Mathf.Max(1, Settings.ShovelUnits);
            edit.Note = string.Format("flat at {0:0.00} m", HeightGrid.ToMetres(targetRaw))
                      + (delta == 0 ? "" : string.Format(" - {0} {1:0.#} shovel{2}", delta < 0 ? "dug" : "dropped", shovels, shovels == 1f ? "" : "s"));
            Tell(action, AreaOf(edit.VertexMinX, edit.VertexMinZ, edit.VertexMaxX, edit.VertexMaxZ), edit.Material);
            return edit;
        }

        /// <summary>The drawn ground as far as flattening one plot can change it.</summary>
        float[] Drawn(int vx, int vz)
        {
            int detail = Hybrid.Ground.SamplesPerCell, reach = 2 * detail - 1, across = 2 * reach + 1;
            var heights = new float[across * across];
            for (int z = 0; z < across; z++)
                for (int x = 0; x < across; x++)
                    heights[z * across + x] = Hybrid.Ground.SampleMetres(Mathf.Clamp(vx * detail - reach + x, 0, Grid.CellsX * detail), Mathf.Clamp(vz * detail - reach + z, 0, Grid.CellsZ * detail));
            return heights;
        }

        bool FlatNear(int vx, int vz)
        {
            if (Grid.FlatPlots == 0) return false;
            for (int z = vz - 2; z <= vz + 2; z++)
                for (int x = vx - 2; x <= vx + 2; x++)
                    if (Grid.IsFlat(x, z)) return true;
            return false;
        }

        static void Carry(IMaterialStore pack, GroundBlocks.Receipt receipt)
        {
            if (pack == null) return;
            if (receipt.Taken) pack.Add(receipt.Moved);
            else pack.Remove(receipt.Moved);
        }

        /// <summary>
        /// Store the ground under a surface edit and note its blocks, before the edit moves it. Stored
        /// first, because layers are measured down from the surface: left until later, ground dug
        /// through its turf would grow a new one.
        /// </summary>
        void WatchPlots(int cx0, int cz0, int cx1, int cz1, int stepUnits)
        {
            cx0 = Mathf.Max(0, cx0); cz0 = Mathf.Max(0, cz0);
            cx1 = Mathf.Min(Grid.CellsX - 1, cx1); cz1 = Mathf.Min(Grid.CellsZ - 1, cz1);
            Hybrid.MaterialiseCells(cx0, cz0, cx1, cz1);

            int low = int.MaxValue, high = int.MinValue, per = Hybrid.ColumnsPerCell;
            for (int z = cz0 * per; z < (cz1 + 1) * per; z++)
            {
                for (int x = cx0 * per; x < (cx1 + 1) * per; x++)
                {
                    int top = Hybrid.TopMm(x, z);
                    low = Mathf.Min(low, top);
                    high = Mathf.Max(high, top);
                }
            }

            // One step either way, and a block below that in case the top ones are nearly empty.
            int reach = stepUnits * 50 + 1;
            Hybrid.Blocks.Watch(cx0, cz0, cx1, cz1, low - reach - GroundBlocks.BlockMm, high + reach);
        }

        const string RimRefusal = "the edge of a mine opening cannot be shovelled";

        /// <summary>The rules a plot can be judged on before anything moves. Null when it may.</summary>
        string WhyNotPlot(int vx, int vz, int deltaUnits)
        {
            if (vx < EdgePlots || vz < EdgePlots || vx > Grid.CellsX - EdgePlots || vz > Grid.CellsZ - EdgePlots)
                return "too close to the edge of the world";

            float after = HeightGrid.ToMetres(Grid.GetRaw(vx, vz) + deltaUnits);
            if (deltaUnits < 0 && after < Settings.FloorMetres + HybridWorld.MinRoof) return "that is as deep as the ground goes";
            if (deltaUnits > 0 && Settings.CeilingMetres > 0f && after > Settings.CeilingMetres) return "that is as high as the ground goes";

            // The rim only: a plot overlaps the four cells around its middle, and one of them being
            // open means part of this shovel would be working thin air.
            for (int j = -1; j <= 0; j++)
                for (int i = -1; i <= 0; i++)
                    if (CellDugOpen(vx + i, vz + j)) return RimRefusal;

            return null;
        }

        /// <summary>
        /// One shovel toward a level site's height, at whichever plot within reach is furthest from
        /// it: digging before filling on a tie, then the plot nearest the aim. Working the worst plot
        /// first keeps the site tidy at every stage, and never wastes a click.
        /// </summary>
        public SurfaceEdit LevelOne(LevelSite site, Vector3 from, float reach, int aimVx, int aimVz, out int movedVx, out int movedVz,
                                    IMaterialStore pack = null)
        {
            movedVx = aimVx;
            movedVz = aimVz;

            var candidates = new List<Candidate>();
            bool workLeft = false;

            for (int vz = Mathf.Max(0, site.Z0); vz <= Mathf.Min(Grid.CellsZ, site.Z0 + site.Size - 1); vz++)
            {
                for (int vx = Mathf.Max(0, site.X0); vx <= Mathf.Min(Grid.CellsX, site.X0 + site.Size - 1); vx++)
                {
                    int difference = site.TargetRaw - Grid.GetRaw(vx, vz);
                    if (difference == 0) continue;
                    workLeft = true;

                    float dx = Grid.Origin.x + vx * Grid.CellSize - from.x;
                    float dz = Grid.Origin.z + vz * Grid.CellSize - from.z;
                    if (dx * dx + dz * dz > reach * reach) continue;

                    int ax = vx - aimVx, az = vz - aimVz;
                    candidates.Add(new Candidate { Vx = vx, Vz = vz, Difference = difference, AimSq = ax * ax + az * az });
                }
            }

            if (!workLeft) return new SurfaceEdit { Refusal = "this area is level" };
            if (candidates.Count == 0) return new SurfaceEdit { Refusal = "nothing left within reach - walk to the plots still coloured" };

            candidates.Sort(Candidate.WorstFirst);

            // The worst plot may be held by a slope, a roof or a rim while others are free.
            var edit = new SurfaceEdit();
            string firstRefusal = null;
            for (int i = 0; i < candidates.Count; i++)
            {
                Candidate c = candidates[i];
                int step = Mathf.Clamp(c.Difference, -Settings.ShovelUnits, Settings.ShovelUnits);

                edit = MovePlot(c.Vx, c.Vz, step, pack);
                if (edit.Applied)
                {
                    movedVx = c.Vx;
                    movedVz = c.Vz;
                    return edit;
                }
                if (edit.Refusal == Unsure) return edit;     // the server might take this one: do not guess at another
                if (firstRefusal == null) firstRefusal = edit.Refusal;
            }

            edit.Refusal = firstRefusal;
            return edit;
        }

        struct Candidate
        {
            public int Vx, Vz, Difference, AimSq;

            public static int WorstFirst(Candidate a, Candidate b)
            {
                int c = Mathf.Abs(b.Difference).CompareTo(Mathf.Abs(a.Difference));
                if (c == 0) c = a.Difference.CompareTo(b.Difference);   // negative is a cut
                if (c == 0) c = a.AimSq.CompareTo(b.AimSq);
                if (c == 0) c = a.Vz.CompareTo(b.Vz);                   // so a server and a test agree
                return c != 0 ? c : a.Vx.CompareTo(b.Vx);
            }
        }

        /// <summary>What a site still needs, without touching anything.</summary>
        public SitePlan PlanSite(LevelSite site)
        {
            var plan = new SitePlan();
            int shovel = Mathf.Max(1, Settings.ShovelUnits);

            for (int vz = Mathf.Max(0, site.Z0); vz <= Mathf.Min(Grid.CellsZ, site.Z0 + site.Size - 1); vz++)
            {
                for (int vx = Mathf.Max(0, site.X0); vx <= Mathf.Min(Grid.CellsX, site.X0 + site.Size - 1); vx++)
                {
                    int over = Grid.GetRaw(vx, vz) - site.TargetRaw;
                    plan.Plots++;

                    if (over == 0) plan.AtLevel++;
                    else if (over > 0) { plan.CutUnits += over; plan.CutShovels += (over + shovel - 1) / shovel; }
                    else { plan.FillUnits -= over; plan.FillShovels += (shovel - 1 - over) / shovel; }
                }
            }

            return plan;
        }

        string RoofRefusal()
        {
            return string.Format("would leave {0:0.00} m of roof over a tunnel, minimum {1:0.00} m",
                                 Hybrid.LastRoofMetres, HybridWorld.MinRoof);
        }

        /// <summary>An edit that carries no material: permission, the edit, and the news of it.</summary>
        SurfaceEdit Work(DigAction action, VertexRectCommand command, int rx0, int rz0, int rx1, int rz1)
        {
            string no = WhyNotWork(action, AreaOf(command.Vx0, command.Vz0, command.Vx0 + command.W - 1, command.Vz0 + command.H - 1));
            if (no != null) return new SurfaceEdit { Refusal = no };
            SurfaceEdit edit = Apply(command, rx0, rz0, rx1, rz1);
            if (edit.Applied) Tell(action, AreaOf(edit.VertexMinX, edit.VertexMinZ, edit.VertexMaxX, edit.VertexMaxZ), edit.Material);
            return edit;
        }

        SurfaceEdit Apply(VertexRectCommand command, int rx0, int rz0, int rx1, int rz1, bool roofChecked = false)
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

            if (!(roofChecked ? Hybrid.Follow(rx0, rz0, rx1, rz1) : Hybrid.ResyncCells(rx0, rz0, rx1, rz1)))
            {
                _log.Undo(Grid);
                Hybrid.ResyncCells(rx0, rz0, rx1, rz1);
                Hybrid.ClearDirty();

                edit.Refusal = RoofRefusal();
                return edit;
            }

            // The command already measured what it moved, over the triangulation the old surface
            // uses; recomputing it here would be a second opinion that could disagree. The smooth
            // surface needs no measuring: a unit of one plot is always the same volume.
            edit.Applied = true;
            edit.Volume = Shovels ? command.NetUnits * UnitVolume : command.SignedVolume;
            edit.MovedUnits = command.MovedUnits;
            edit.NetUnits = command.NetUnits;

            // Cells rx..rx1 have corners rx..rx1+1: only those vertices can have moved.
            edit.VertexMinX = rx0;
            edit.VertexMinZ = rz0;
            edit.VertexMaxX = rx1 + 1;
            edit.VertexMaxZ = rz1 + 1;
            return edit;
        }

        /// <summary>Take back the last surface edit, unless that would break into a tunnel dug since.</summary>
        public SurfaceEdit Undo(IMaterialStore pack = null)
        {
            var edit = new SurfaceEdit();
            if (!_log.Undo(Grid)) { edit.Refusal = "nothing to undo"; return edit; }

            var command = (VertexRectCommand)_log.LastUndone;
            int rx0 = command.Vx0 - 2, rz0 = command.Vz0 - 2;
            int rx1 = command.Vx0 + command.W, rz1 = command.Vz0 + command.H;

            edit.Refusal = WhyNotWork(command.NetUnits < 0 ? DigAction.Drop : command.NetUnits > 0 ? DigAction.Dig : DigAction.Level, AreaOf(command.Vx0 - 1, command.Vz0 - 1, command.Vx0 + command.W, command.Vz0 + command.H));
            if (edit.Refusal != null) { _log.Redo(Grid); return edit; }

            // A mine opened here since: the same rim a shovel may not touch, undo may not either.
            for (int cz = command.Vz0 - 1; Shovels && cz < command.Vz0 + command.H; cz++)
            {
                for (int cx = command.Vx0 - 1; cx < command.Vx0 + command.W; cx++)
                {
                    if (!CellDugOpen(cx, cz)) continue;
                    _log.Redo(Grid);
                    edit.Refusal = RimRefusal;
                    return edit;
                }
            }

            // Columns under the ground that moved must follow it back, and taking back soil laid over
            // a tunnel is still a cut above one.
            var receipt = command.Receipt as GroundBlocks.Receipt;
            if (receipt != null)
            {
                WatchPlots(rx0, rz0, rx1, rz1, Mathf.Max(Settings.ShovelUnits, command.Reach));
                Hybrid.FillMaterial = receipt.Moved.Bulk;
            }

            bool roofHolds = Hybrid.ResyncCells(rx0, rz0, rx1, rz1);
            Hybrid.FillMaterial = SpanMaterials.Topsoil;
            if (!roofHolds)
            {
                _log.Redo(Grid);
                edit.Refusal = RoofRefusal();
                return edit;
            }

            if (receipt != null)
            {
                GroundBlocks.Receipt back = Hybrid.Blocks.Reverse(receipt);
                edit.Material = back.Moved;
                Carry(pack, back);
            }

            edit.Applied = true;
            edit.Note = command is FlattenPlotCommand ? "took back the flattening" : "took back the last shovel";
            edit.Volume = Shovels ? -command.NetUnits * UnitVolume : -command.SignedVolume;
            edit.MovedUnits = command.MovedUnits;
            edit.NetUnits = -command.NetUnits;
            edit.VertexMinX = rx0;
            edit.VertexMinZ = rz0;
            edit.VertexMaxX = rx1 + 1;
            edit.VertexMaxZ = rz1 + 1;
            Tell(edit.NetUnits < 0 ? DigAction.Dig : edit.NetUnits > 0 ? DigAction.Drop : DigAction.Level, AreaOf(edit.VertexMinX, edit.VertexMinZ, edit.VertexMaxX, edit.VertexMaxZ), edit.Material);
            return edit;
        }

        // ---- digging ----------------------------------------------------------------------

        /// <summary>
        /// One swing. <paramref name="fromSurface"/>: a swing that hit the terrain follows the
        /// surface; one that hit dug ground cuts a band around the point instead.
        /// <paramref name="aimed"/>: the ground under the crosshair, which decides the layer a
        /// selective swing takes. Without it the middle of the cut does.
        /// </summary>
        public DigResult Mine(Vector3 at, float footprint, float bite, bool selective, bool fromSurface,
                              IMaterialStore pack = null, Vector3? aimed = null)
        {
            var result = new DigResult();
            byte target = SpanMaterials.Rock;

            var area = new Bounds(at, new Vector3(footprint, bite, footprint));
            result.Note = WhyNotWork(DigAction.Mine, area);
            if (result.Note != null)
            {
                result.TouchedBricks = new List<int>(Hybrid.Dirty);
                return result;
            }

            if (selective)
            {
                int mx, mz;
                Vector3 sample = aimed ?? at;
                ColumnAt(sample.x, sample.z, out mx, out mz);

                Hybrid.Cede(Hybrid.BrickOfColumn(Mathf.Max(0, mx)), Hybrid.BrickOfColumn(Mathf.Max(0, mz)));

                target = Hybrid.Spans.MaterialAt(mx, mz, SpanGrid.ToMm(sample.y));
                if (target == 255)
                {
                    result.Note = "aimed at air";
                    result.TouchedBricks = new List<int>(Hybrid.Dirty);
                    return result;
                }
            }

            WatchSwing(at, footprint, bite, fromSurface);
            result.RemovedCubicMetres = Hybrid.Mine(at, footprint, bite, target, selective, fromSurface);
            result.Yield = Hybrid.Blocks.SettleDug();
            if (pack != null) pack.Add(result.Yield);
            result.Applied = true;
            result.Note = result.RemovedCubicMetres > 0f
                ? string.Format("got {0}   ({1:0.00} m^3)", result.Yield, result.RemovedCubicMetres)
                : "nothing there";

            // Before anything flushes and forgets them.
            result.TouchedBricks = new List<int>(Hybrid.Dirty);
            if (result.RemovedCubicMetres > 0f) Tell(DigAction.Mine, area, result.Yield);
            return result;
        }

        /// <summary>
        /// Where a pick's cut goes for the ground it was aimed at: a little into it, and squared onto
        /// the cell when asked. Shared by the player's tool and the server, so they cut the same rock.
        /// </summary>
        public void PlanSwing(Vector3 aimed, Vector3 direction, float bite, bool squareToCells, out Vector3 at, out float footprint)
        {
            at = aimed + direction * (bite * 0.35f);
            footprint = bite;

            int cx, cz;
            if (!squareToCells || !InteractionCellAt(aimed, out cx, out cz)) return;
            at.x = Grid.Origin.x + (cx + 0.5f) * CellSize;
            at.z = Grid.Origin.z + (cz + 0.5f) * CellSize;
            footprint = CellSize;
        }

        /// <summary>Note the blocks a swing can reach. Ground is stored first, as the swing itself would.</summary>
        void WatchSwing(Vector3 at, float footprint, float bite, bool fromSurface)
        {
            float half = footprint * 0.5f, cell = Grid.CellSize;
            int cx0 = Mathf.Max(0, Mathf.FloorToInt((at.x - half - Grid.Origin.x) / cell));
            int cz0 = Mathf.Max(0, Mathf.FloorToInt((at.z - half - Grid.Origin.z) / cell));
            int cx1 = Mathf.Min(Grid.CellsX - 1, Mathf.FloorToInt((at.x + half - Grid.Origin.x - 0.0001f) / cell));
            int cz1 = Mathf.Min(Grid.CellsZ - 1, Mathf.FloorToInt((at.z + half - Grid.Origin.z - 0.0001f) / cell));

            int spare = SpanGrid.ToMm(HybridWorld.MaxLeftover);
            int low = SpanGrid.ToMm(at.y - bite * 0.5f) - spare, high = SpanGrid.ToMm(at.y + bite * 0.5f) + spare;

            if (fromSurface)
            {
                // Each column is cut from its own top, so the reach is from the lowest top to the highest.
                Hybrid.MaterialiseCells(cx0, cz0, cx1, cz1);
                int per = Hybrid.ColumnsPerCell, lowest = int.MaxValue, highest = int.MinValue;
                for (int z = cz0 * per; z < (cz1 + 1) * per; z++)
                {
                    for (int x = cx0 * per; x < (cx1 + 1) * per; x++)
                    {
                        SpanColumn column = Hybrid.Spans.Column(x, z);
                        if (column.Count == 0) continue;
                        lowest = Mathf.Min(lowest, column[column.Count - 1].TopMm);
                        highest = Mathf.Max(highest, column[column.Count - 1].TopMm);
                    }
                }
                if (highest != int.MinValue) { low = lowest - SpanGrid.ToMm(bite) - 1; high = highest + 1; }
            }

            Hybrid.Blocks.Watch(cx0, cz0, cx1, cz1, low, high);
        }

        /// <summary>Whether there is ground at a point. Ground nobody has dug is solid to its surface.</summary>
        public bool SolidAt(Vector3 at)
        {
            int x, z;
            ColumnAt(at.x, at.z, out x, out z);
            if (!Hybrid.Spans.InBounds(x, z)) return false;

            int mm = SpanGrid.ToMm(at.y);
            return Hybrid.IsMaterialised(x, z) ? Hybrid.Spans.MaterialAt(x, z, mm) != 255
                                               : mm > Hybrid.Spans.FloorMm && mm < Hybrid.SurfaceMmAt(x, z);
        }

        /// <summary>The block at a world point, from what it holds now.</summary>
        public BlockMix BlockAt(Vector3 at)
        {
            int cx = Mathf.FloorToInt((at.x - Grid.Origin.x) / Grid.CellSize);
            int cz = Mathf.FloorToInt((at.z - Grid.Origin.z) / Grid.CellSize);
            return Hybrid.Blocks.At(cx, cz, GroundBlocks.LevelOf(SpanGrid.ToMm(at.y)));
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
        /// Lay every vein, once, when a world is created. Elevation is normalised across this world, so "high ground"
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
                    elevation = Mathf.Clamp01((GroundMetresAt(wx, wz) - lowest) / span);
                    rocky = SoilThicknessAt(wx, wz) < 0.05f;
                },
                seed);

            // Settled before anyone can dig, because the ground decides which ore each vein holds.
            Hybrid.Ore.Freeze(Grid.Origin.x, Grid.Origin.z,
                              Grid.Origin.x + Grid.CellsX * Grid.CellSize, Grid.Origin.z + Grid.CellsZ * Grid.CellSize);

            Debug.LogFormat("[TerrainWorld] ore field seed {0}, terrain {1:0.0} m to {2:0.0} m", seed, lowest, highest);
        }

        /// <summary>Use veins laid earlier: a saved world's, or this one's from before its underground was rebuilt.</summary>
        public void UseOre(OreField ore) { Hybrid.Ore = ore; }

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

            Debug.LogFormat("[TerrainWorld] {0} veins in this world: {1} coal, {2} iron, {3} copper, {4} silver.",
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

            return string.Format("{0}  {1}, dig {2:0.0} m, then runs {3}{4}",
                                 SpanMaterials.Names[d.Material], where, dig, HeadingName(d.Heading),
                                 d.Outcrops ? "  (outcrops)" : "");
        }

        public static string HeadingName(float degrees)
        {
            return Compass(Mathf.Sin(degrees * Mathf.Deg2Rad), Mathf.Cos(degrees * Mathf.Deg2Rad));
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

                float truth = Hybrid.Ground.MetresAt(u0 + u * k, v0 + v * k);
                worst = Mathf.Max(worst, Mathf.Abs(drawn - truth));
            }

            return worst;
        }
    }
}
