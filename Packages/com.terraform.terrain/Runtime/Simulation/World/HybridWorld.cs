using System.Collections.Generic;
using UnityEngine;
using Terraform.Core;
using Terraform.Span;

namespace Terraform.Simulation
{
    /// <summary>
    /// The two representations joined.
    ///
    /// The rule is that they never both describe the same ground. The cell grid owns the
    /// surface everywhere. The span grid owns nothing at all until something is dug, and
    /// from then on it owns whole bricks -- surface included -- for as long as a void
    /// exists inside them. A brick in that state is CEDED: the surface mesher skips its
    /// cells and the span mesher draws them instead.
    ///
    /// Ceding a whole brick rather than a column is deliberate. The boundary is then a
    /// straight line on a coarse grid instead of a ragged outline that moves with every
    /// swing of a pick, and because the seam is exact its position does not matter
    /// visually. Coarse and exact beats tight and approximate.
    ///
    /// What makes the seam exact is that a ceded brick does not invent its surface. Every
    /// cap sitting at ground level takes its corner heights from CellSurface -- the same
    /// eight-triangle fan the surface mesher draws -- so a ceded patch is the identical
    /// surface, subdivided sixteen ways. Not matched to a tolerance. The same function.
    ///
    /// Columns materialise on first need. Ground nobody has touched is a height and a
    /// depth rule, not stored spans, which is the same "compute the geology, store the
    /// deviations" principle the architecture rests on -- exercised here rather than
    /// asserted.
    /// </summary>
    public sealed class HybridWorld : ISurfaceCaps
    {
        public const float TopsoilDepth = 0.3f;
        public const float SubsoilDepth = 1.6f;

        /// <summary>
        /// Depth of topsoil and subsoil at one column, in metres. Null means the constants
        /// above apply everywhere.
        ///
        /// Uniform strata are what make a bare rock face turn to grass the moment it is dug
        /// into: the surface says one thing and the column underneath says another, because
        /// nothing ever told the column what the surface was. A host that knows -- from a
        /// splatmap, or from real geology later -- answers here instead.
        /// </summary>
        public System.Func<int, int, Vector2> SoilProfile;

        /// <summary>
        /// Thinnest roof a surface edit may leave over a void. Lowering ground until it
        /// meets a tunnel is a real event that needs real rules -- collapse, or a hole you
        /// can fall down. Until those exist the edit is refused, which is honest, whereas
        /// letting the surface pass through the roof is a representation error.
        /// </summary>
        public const float MinRoof = 0.4f;

        /// <summary>
        /// Cells whose drawn surface can move when one cell's height changes.
        ///
        /// Two, not one. A corner is derived from the four cells touching it and the tie
        /// breaker reads a four-by-four neighbourhood, so a single edit reaches two cells
        /// out. Getting this radius wrong is what made the cut/fill tally disagree with the
        /// mesh earlier; here it would show as a step at the edge of a ceded patch.
        /// </summary>
        public const int SurfaceInfluenceCells = 2;

        /// <summary>
        /// The surface this underground is joined to -- the cell model or the vertex model,
        /// behind one interface. Nothing below the surface knows or cares which.
        /// </summary>
        public readonly IGroundSurface Ground;
        public readonly SpanGrid Spans;

        public readonly int ColumnsPerCell;
        public readonly int CellsPerBrick;
        public readonly int ColumnsPerBrick;
        public readonly int BricksX;
        public readonly int BricksZ;

        /// <summary>
        /// What the SURFACE says this column's ground level is, in mm -- not necessarily
        /// where its topmost span actually ends.
        ///
        /// The two part company the moment somebody mines open ground: the pick cuts the
        /// span down, the cell grid still holds the old height, and the column stops being
        /// surface-capped. Keeping them as one number is a bug in slow motion -- an edit two
        /// cells away would find the column "lower than the surface" and quietly fill the
        /// pit back in.
        ///
        /// Separating them also gives the mesher its test for free: a cap is the surface
        /// exactly when its top equals this, so a mined cap declines the surface rule and
        /// smooths as dug ground instead.
        ///
        /// int.MinValue means the column has never been materialised.
        /// </summary>
        /// <summary>
        /// The recorded surface of every column that has been materialised, by index; absent reads
        /// as int.MinValue. Sparse for the same reason the spans are: a dense array was 64 MB at 4 km.
        /// </summary>
        readonly PagedGrid<int> _surfaceMm;

        int Surface(int index)
        {
            return _surfaceMm[index];
        }

        void SetSurface(int index, int mm)
        {
            if (Spans.Touched != null) Spans.Touched.Add(index);
            _surfaceMm[index] = mm;
        }
        readonly bool[] _ceded;

        readonly HashSet<int> _dirty = new HashSet<int>();

        public int CededBricks { get; private set; }
        public int MaterialisedColumns { get; private set; }
        public HashSet<int> Dirty { get { return _dirty; } }

        /// <summary>Set when an edit was refused for leaving too little roof over a void.</summary>
        public bool LastEditHitRoof { get; private set; }

        /// <summary>How much roof the refused edit would have left, in metres.</summary>
        public float LastRoofMetres { get; private set; }

        public HybridWorld(IGroundSurface ground, float columnSize, int cellsPerBrick, float floorMetres)
        {
            Ground = ground;

            ColumnsPerCell = Mathf.RoundToInt(ground.CellSize / columnSize);
            CellsPerBrick = cellsPerBrick;
            ColumnsPerBrick = ColumnsPerCell * cellsPerBrick;

            Spans = new SpanGrid(
                ground.CellsX * ColumnsPerCell,
                ground.CellsZ * ColumnsPerCell,
                ground.CellSize / ColumnsPerCell,
                ground.Origin,
                SpanGrid.ToMm(floorMetres));

            BricksX = Mathf.CeilToInt(ground.CellsX / (float)cellsPerBrick);
            BricksZ = Mathf.CeilToInt(ground.CellsZ / (float)cellsPerBrick);



            _surfaceMm = new PagedGrid<int>(Spans.ColumnsX, Spans.ColumnsZ, int.MinValue);
            _rockHeadMm = new PagedGrid<int>(ground.CellsX, ground.CellsZ, int.MinValue);
            _ceded = new bool[BricksX * BricksZ];
            Blocks = new GroundBlocks(this);
        }

        /// <summary>What the ground is made of, block by block. The spans only say where it is.</summary>
        public readonly GroundBlocks Blocks;

        /// <summary>
        /// Rock head of each cell when its ground was first stored, by cell. Veins are measured from it,
        /// so it must not move when the surface above is dug away or built up.
        /// </summary>
        readonly PagedGrid<int> _rockHeadMm;

        public int RockHeadMm(int cx, int cz)
        {
            int mm = _rockHeadMm[cz * Ground.CellsX + cx];
            return mm != int.MinValue ? mm : NaturalRockHeadMm(cx, cz);
        }

        int NaturalRockHeadMm(int cx, int cz)
        {
            float soil = TopsoilDepth + SubsoilDepth;
            if (SoilProfile != null)
            {
                Vector2 profile = SoilProfile(cx * ColumnsPerCell + ColumnsPerCell / 2, cz * ColumnsPerCell + ColumnsPerCell / 2);
                soil = profile.x + profile.y;
            }
            return SpanGrid.ToMm(Ground.MetresAt(cx + 0.5f, cz + 0.5f) - soil);
        }

        public bool IsMaterialised(int colX, int colZ)
        {
            return !Spans.InBounds(colX, colZ) || Surface(ColIndex(colX, colZ)) != int.MinValue;
        }

        /// <summary>Store the ground of whole cells as it is now, before a surface edit moves it.</summary>
        public void MaterialiseCells(int cx0, int cz0, int cx1, int cz1)
        {
            for (int colZ = cz0 * ColumnsPerCell; colZ < (cz1 + 1) * ColumnsPerCell; colZ++)
                for (int colX = cx0 * ColumnsPerCell; colX < (cx1 + 1) * ColumnsPerCell; colX++)
                    Materialise(colX, colZ);
        }

        /// <summary>The layer newly raised ground is laid as. What was tipped out decides it.</summary>
        public byte FillMaterial = SpanMaterials.Topsoil;

        // ---- indexing ----------------------------------------------------------

        int ColIndex(int colX, int colZ) { return colZ * Spans.ColumnsX + colX; }
        public int BrickIndex(int bx, int bz) { return bz * BricksX + bx; }

        public int BrickOfColumn(int col) { return col / ColumnsPerBrick; }
        public int BrickOfCell(int cell) { return cell / CellsPerBrick; }

        public bool BrickInBounds(int bx, int bz)
        {
            return bx >= 0 && bz >= 0 && bx < BricksX && bz < BricksZ;
        }

        public bool BrickCeded(int bx, int bz)
        {
            return BrickInBounds(bx, bz) && _ceded[BrickIndex(bx, bz)];
        }

        /// <summary>Whether the surface mesher should leave this cell to the span mesher.</summary>
        public bool CellCeded(int cx, int cz)
        {
            return BrickCeded(BrickOfCell(cx), BrickOfCell(cz));
        }

        // ---- the surface, as the span mesher sees it ---------------------------

        public int TopMm(int colX, int colZ)
        {
            if (!Spans.InBounds(colX, colZ)) return int.MinValue;
            return Surface(ColIndex(colX, colZ));
        }

        public float CornerMetres(int colX, int colZ, int dx, int dz)
        {
            return Ground.MetresAt((colX + dx) / (float)ColumnsPerCell,
                                   (colZ + dz) / (float)ColumnsPerCell);
        }

        /// <summary>
        /// Which way a surface cap folds.
        ///
        /// The cell's surface is eight triangles fanned from its centre, so it creases along
        /// BOTH of its diagonals -- centre to south-west and centre to south-east. At four
        /// columns per cell those creases run exactly along column diagonals, so a column
        /// sitting on either one has to fold the same way the cell does or it flattens a
        /// crease that is really there.
        ///
        /// The main diagonal (ix == iz) already matches the mesher's default. The
        /// anti-diagonal (ix + iz == n - 1) is the one that needs the other fold. With an
        /// even number of columns per cell the two sets never overlap.
        /// </summary>
        public bool SwapCapDiagonal(int colX, int colZ)
        {
            return Ground.SwapCapDiagonal(colX / ColumnsPerCell, colZ / ColumnsPerCell,
                                          colX % ColumnsPerCell, colZ % ColumnsPerCell,
                                          ColumnsPerCell);
        }

        /// <summary>
        /// Set by a host that draws the intact surface some other way -- a Unity Terrain with
        /// holes, say. Null means the spans draw all of it, which is the custom-mesh case.
        /// </summary>
        public System.Func<int, int, bool> SurfaceCoveredElsewhere;

        public bool DrawSurfaceCap(int colX, int colZ)
        {
            return SurfaceCoveredElsewhere == null || !SurfaceCoveredElsewhere(colX, colZ);
        }

        /// <summary>
        /// Has this column been dug open from above? True when its topmost solid no longer
        /// reaches the height the surface says it should -- which is exactly the condition
        /// for needing a hole in whatever draws that surface.
        /// </summary>
        public bool ColumnOpen(int colX, int colZ)
        {
            if (!Spans.InBounds(colX, colZ)) return false;

            int i = ColIndex(colX, colZ);
            if (Surface(i) == int.MinValue) return false;

            SpanColumn column = Spans.Column(colX, colZ);
            return column.Count == 0 || column[column.Count - 1].TopMm < Surface(i);
        }

        public Vector3 CornerNormal(int colX, int colZ, int dx, int dz)
        {
            return Ground.NormalAt((colX + dx) / (float)ColumnsPerCell,
                                   (colZ + dz) / (float)ColumnsPerCell);
        }

        /// <summary>Surface at a column's centre, which is the height its spans stop at.</summary>
        public int SurfaceMmAt(int colX, int colZ)
        {
            float metres = Ground.MetresAt((colX + 0.5f) / ColumnsPerCell,
                                           (colZ + 0.5f) / ColumnsPerCell);

            return SpanGrid.ToMm(metres);
        }

        // ---- materialising -----------------------------------------------------

        /// <summary>
        /// Where a column's layers would lie if it were stored now: its top, the bottom of the topsoil
        /// and the bottom of the subsoil. Never below the floor.
        /// </summary>
        public void NaturalLayers(int colX, int colZ, out int top, out int soil, out int sub)
        {
            float topsoil = TopsoilDepth;
            float subsoil = SubsoilDepth;

            if (SoilProfile != null)
            {
                Vector2 profile = SoilProfile(colX, colZ);
                topsoil = profile.x;
                subsoil = profile.y;
            }

            top = Mathf.Max(Spans.FloorMm, SurfaceMmAt(colX, colZ));
            soil = Mathf.Max(Spans.FloorMm, top - SpanGrid.ToMm(topsoil));
            sub = Mathf.Max(Spans.FloorMm, soil - SpanGrid.ToMm(subsoil));
        }

        /// <summary>
        /// Give a column real spans, layered down from the surface. Idempotent: a column
        /// already carrying stored state is left alone, because that state is the whole
        /// point of storing it.
        /// </summary>
        public void Materialise(int colX, int colZ)
        {
            if (!Spans.InBounds(colX, colZ)) return;

            int i = ColIndex(colX, colZ);
            if (Surface(i) != int.MinValue) return;

            int cell = colZ / ColumnsPerCell * Ground.CellsX + colX / ColumnsPerCell;
            if (_rockHeadMm[cell] == int.MinValue)
            {
                _rockHeadMm[cell] = NaturalRockHeadMm(colX / ColumnsPerCell, colZ / ColumnsPerCell);
                if (TouchedCells != null) TouchedCells.Add(cell);
            }

            int floor = Spans.FloorMm;
            int top, soil, sub;
            NaturalLayers(colX, colZ, out top, out soil, out sub);

            if (top <= floor)
            {
                SetSurface(i, floor);
                MaterialisedColumns++;
                return;
            }

            if (sub > floor) AppendRock(colX, colZ, floor, sub);
            if (soil > sub) Spans.Append(colX, colZ, sub, soil, SpanMaterials.Subsoil);
            if (top > soil) Spans.Append(colX, colZ, soil, top, SpanMaterials.Topsoil);

            SetSurface(i, top);
            MaterialisedColumns++;
        }

        /// <summary>
        /// Whether ore is scattered across the whole world, or confined to one demonstration
        /// body. The field version is a pure function of position, so nothing is stored and
        /// every machine computes the same answer.
        /// </summary>
        public bool UseOreField = true;

        /// <summary>
        /// The deposit field. Server-side: it carries the seed that decides where everything
        /// is, and a client that had it would not need to prospect.
        /// </summary>
        public OreField Ore;

        /// <summary>The single body, used when UseOreField is off.</summary>
        public Rect OreFootprint = new Rect(4f, -14f, 9f, 8f);
        public float OreTopMetres = 3.6f;
        public float OreBottomMetres = 0.8f;

        /// <summary>
        /// Fill the rock part of a column: one span, whatever ore is in it. A vein fades through the
        /// rock rather than sitting in it as a layer, so what the rock holds is the blocks' business.
        /// </summary>
        void AppendRock(int colX, int colZ, int floorMm, int rockHeadMm)
        {
            float wx = Spans.WorldX(colX) + Spans.ColumnSize * 0.5f;
            float wz = Spans.WorldZ(colZ) + Spans.ColumnSize * 0.5f;

            Spans.Append(colX, colZ, floorMm, rockHeadMm,
                         UseOreField ? SpanMaterials.Rock : LegacyBody(wx, wz, floorMm, rockHeadMm));
        }

        /// <summary>The single demonstration body, for when the field is switched off.</summary>
        byte LegacyBody(float wx, float wz, int bottomMm, int topMm)
        {
            if (!OreFootprint.Contains(new Vector2(wx, wz))) return SpanMaterials.Rock;

            float mid = SpanGrid.ToMetres((bottomMm + topMm) / 2);

            return mid >= OreBottomMetres && mid <= OreTopMetres
                ? SpanMaterials.Iron
                : SpanMaterials.Rock;
        }

        // ---- ceding ------------------------------------------------------------

        /// <summary>
        /// Hand a brick to the span mesher. Materialises the brick and a one-column halo:
        /// the mesher reads one column past its range to decide which walls are hidden, and
        /// an unmaterialised neighbour reads as open air, which would draw a wall the full
        /// height of the hill along the boundary.
        /// </summary>
        public void Cede(int bx, int bz)
        {
            if (!BrickInBounds(bx, bz)) return;

            int x0 = bx * ColumnsPerBrick - 1;
            int z0 = bz * ColumnsPerBrick - 1;
            int x1 = (bx + 1) * ColumnsPerBrick;
            int z1 = (bz + 1) * ColumnsPerBrick;

            for (int cz = z0; cz <= z1; cz++)
                for (int cx = x0; cx <= x1; cx++)
                    Materialise(cx, cz);

            int b = BrickIndex(bx, bz);
            if (_ceded[b]) return;

            _ceded[b] = true;
            CededBricks++;
            if (TouchedBricks != null) TouchedBricks.Add(b);
            MarkDirty(bx, bz);
        }

        public void MarkDirty(int bx, int bz)
        {
            if (BrickInBounds(bx, bz)) _dirty.Add(BrickIndex(bx, bz));
        }

        public void ClearDirty() { _dirty.Clear(); }

        // ---- saving --------------------------------------------------------------

        /// <summary>Cells first stored, and bricks first dug, since a save last looked. Null when nothing is saving.</summary>
        public HashSet<int> TouchedCells, TouchedBricks;

        /// <summary>Every cell with stored ground, and where its rock began when it was first stored.</summary>
        public IEnumerable<KeyValuePair<int, int>> StoredRockHeads
        {
            get { foreach (KeyValuePair<int, int> c in _rockHeadMm.Pages) if (c.Value != int.MinValue) yield return c; }
        }

        public void RestoreRockHead(int cell, int mm) { _rockHeadMm[cell] = mm; }

        /// <summary>Put a saved column back. Mark what is drawn afterwards, once, with ReceiveCeded.</summary>
        public void RestoreColumn(int index, int surfaceMm, List<MaterialSpan> spans)
        {
            if (Surface(index) == int.MinValue) MaterialisedColumns++;
            SetSurface(index, surfaceMm);
            Spans.Set(index % Spans.ColumnsX, index / Spans.ColumnsX, spans);
        }

        // ---- a player's copy -----------------------------------------------------

        /// <summary>Every column with stored ground, by index.</summary>
        public IEnumerable<int> StoredColumns
        {
            get { foreach (KeyValuePair<int, int> c in _surfaceMm.Pages) if (c.Value != int.MinValue) yield return c.Key; }
        }

        /// <summary>The server says this brick is dug ground. Its columns follow; nothing is worked out here.</summary>
        public void ReceiveCeded(int brick)
        {
            if (_ceded[brick]) return;
            _ceded[brick] = true;
            CededBricks++;
            _dirty.Add(brick);
        }

        /// <summary>The server says this is what a column holds.</summary>
        public void ReceiveColumn(int colX, int colZ, int surfaceMm, List<MaterialSpan> spans)
        {
            int i = ColIndex(colX, colZ);
            if (Surface(i) == int.MinValue) MaterialisedColumns++;
            SetSurface(i, surfaceMm);
            Spans.Set(colX, colZ, spans);
            RedrawColumn(colX, colZ);
        }

        /// <summary>Mark every dug brick a column is drawn in or drawn against.</summary>
        public void RedrawColumn(int colX, int colZ)
        {
            for (int bz = BrickOfColumn(Mathf.Max(0, colZ - 1)); bz <= BrickOfColumn(colZ + 1); bz++)
                for (int bx = BrickOfColumn(Mathf.Max(0, colX - 1)); bx <= BrickOfColumn(colX + 1); bx++)
                    if (BrickCeded(bx, bz)) MarkDirty(bx, bz);
        }

        // ---- surface edits -----------------------------------------------------

        /// <summary>
        /// Bring materialised columns back in line with the surface after a terraform edit.
        ///
        /// Only the TOP moves. Raising appends topsoil above what was there; lowering cuts
        /// down into whatever the column already holds and exposes it. That is not a
        /// convenience -- it is the layered-material behaviour the design calls for, and it
        /// falls out of trimming rather than needing rules of its own.
        ///
        /// Returns false if the edit would leave less than MinRoof over a void, in which
        /// case nothing has been changed and the caller should undo.
        /// </summary>
        public bool ResyncCells(int cx0, int cz0, int cx1, int cz1)
        {
            return RoofHolds(cx0, cz0, cx1, cz1) && Follow(cx0, cz0, cx1, cz1);
        }

        /// <summary>Whether the heights as they now stand leave enough roof over every tunnel here. Changes nothing.</summary>
        public bool RoofHolds(int cx0, int cz0, int cx1, int cz1)
        {
            LastEditHitRoof = false;

            int colX0 = Mathf.Max(0, cx0 * ColumnsPerCell);
            int colZ0 = Mathf.Max(0, cz0 * ColumnsPerCell);
            int colX1 = Mathf.Min(Spans.ColumnsX - 1, (cx1 + 1) * ColumnsPerCell - 1);
            int colZ1 = Mathf.Min(Spans.ColumnsZ - 1, (cz1 + 1) * ColumnsPerCell - 1);

            int minRoofMm = SpanGrid.ToMm(MinRoof);

            // Check before touching anything, so a refusal leaves the store untouched
            // rather than half applied.
            //
            // Only a cut that makes a roof WORSE is refused. Testing the resulting thickness
            // on its own locked out far more ground than it protected: a resync reaches two
            // cells out in every direction, so one thin roof anywhere in that window vetoed
            // every edit near it -- including raising ground, which thickens the roof, and
            // including cells whose surface the edit never moved at all.
            //
            // Improve-or-leave-alone is the same rule the step limits already use, and it
            // needs no radius: an edit that does not lower this column cannot break it, and
            // one that does is judged on what it actually leaves behind.
            for (int cz = colZ0; cz <= colZ1; cz++)
            {
                for (int cx = colX0; cx <= colX1; cx++)
                {
                    int i = ColIndex(cx, cz);
                    if (Surface(i) == int.MinValue) continue;

                    SpanColumn column = Spans.Column(cx, cz);
                    if (column.Count < 2) continue;      // no void: nothing to break into
                    if (column[column.Count - 1].TopMm != Surface(i)) continue;   // not capped

                    int newSurface = SurfaceMmAt(cx, cz);
                    if (newSurface >= Surface(i)) continue;      // not being lowered

                    // Each run of solid ground the cut reaches, from the top. A run ends at a gap, not at a
                    // change of layer: turf lying on subsoil is not a roof over it, and solid ground all
                    // the way down is not one at all. A deep cut can go through a lip and into the roof
                    // below it, so every run is judged and not only the first.
                    for (int top = column.Count - 1; top >= 0 && newSurface < column[top].TopMm;)
                    {
                        int under = top;
                        while (under > 0 && column[under - 1].TopMm == column[under].BottomMm) under--;
                        if (under == 0) break;

                        // A roof this thin is not a roof, it is the lip of a pit, and protecting
                        // it locks ground for no reason. Cutting a cube down from open ground
                        // leaves exactly this all round the rim: a few centimetres of solid over
                        // the air beside it, wherever the ground was higher than the top of the
                        // cube. Every surface dig made a ring of them, and each one vetoed
                        // lowering two cells out in every direction.
                        //
                        // So only a roof already worth keeping is defended, and it is defended
                        // against being cut below the same threshold. A lip is left unprotected,
                        // which also lets it be shovelled away -- the hole tidies up instead of
                        // freezing the ground around it.
                        int roofBottom = column[under].BottomMm;
                        if (column[top].TopMm - roofBottom >= minRoofMm && newSurface - roofBottom < minRoofMm)
                        {
                            LastEditHitRoof = true;
                            LastRoofMetres = Mathf.Max(0f, SpanGrid.ToMetres(newSurface - roofBottom));
                            return false;
                        }
                        top = under - 1;
                    }
                }
            }

            return true;
        }

        /// <summary>Move the stored ground under these cells to the heights as they now stand, RoofHolds having been asked.</summary>
        public bool Follow(int cx0, int cz0, int cx1, int cz1)
        {
            int colX0 = Mathf.Max(0, cx0 * ColumnsPerCell);
            int colZ0 = Mathf.Max(0, cz0 * ColumnsPerCell);
            int colX1 = Mathf.Min(Spans.ColumnsX - 1, (cx1 + 1) * ColumnsPerCell - 1);
            int colZ1 = Mathf.Min(Spans.ColumnsZ - 1, (cz1 + 1) * ColumnsPerCell - 1);

            for (int cz = colZ0; cz <= colZ1; cz++)
            {
                for (int cx = colX0; cx <= colX1; cx++)
                {
                    int i = ColIndex(cx, cz);
                    if (Surface(i) == int.MinValue) continue;

                    int oldSurface = Surface(i);
                    int newSurface = SurfaceMmAt(cx, cz);
                    if (newSurface == oldSurface) continue;

                    SpanColumn column = Spans.Column(cx, cz);
                    bool capped = column.Count > 0 && column[column.Count - 1].TopMm == oldSurface;

                    // A column mined open from above is no longer the surface's to move.
                    // Its recorded surface still updates -- neighbouring walls are drawn
                    // against it -- but its spans stay where the pick left them.
                    if (capped)
                    {
                        if (newSurface > oldSurface)
                            Spans.Append(cx, cz, oldSurface, newSurface, FillMaterial);
                        else
                            Spans.Subtract(cx, cz, newSurface, oldSurface);
                    }

                    SetSurface(i, newSurface);
                    MarkDirty(BrickOfColumn(cx), BrickOfColumn(cz));
                }
            }

            return true;
        }

        // ---- mining ------------------------------------------------------------

        /// <summary>Thickest scrap a swing clears along with its cut, in metres.</summary>
        public const float MaxLeftover = 0.25f;

        /// <summary>
        /// Stretch a cut over any scrap it would leave hanging: ground above it or below it that is
        /// thin and already open on the far side. The columns of a sloping floor end at different
        /// heights, so a level cut took most of it and left a few centimetres of the taller ones in
        /// mid-air, which looked as though the swing had done nothing.
        /// </summary>
        void TakeLeftovers(int cx, int cz, int most, ref int lo, ref int hi)
        {
            SpanColumn column = Spans.Column(cx, cz);
            for (int i = 0; i < column.Count; )
            {
                int bottom = column[i].BottomMm, top = column[i].TopMm;
                for (i++; i < column.Count && column[i].BottomMm == top; i++) top = column[i].TopMm;

                // Only ground this cut goes into. A scrap it does not touch is not its business.
                if (bottom >= hi || top <= lo) continue;
                if (top > hi && top - hi <= most) hi = top;
                if (bottom < lo && bottom > Spans.FloorMm && lo - bottom <= most) lo = bottom;
            }
        }

        /// <summary>
        /// Cut a cube out of the world. Returns the volume removed, or zero if the swing
        /// found nothing.
        /// </summary>
        public float Mine(Vector3 point, float bite, byte material, bool selective)
        {
            return Mine(point, bite, bite, material, selective);
        }

        /// <summary>
        /// Cut a box out of the world, with its footprint and its depth given separately.
        ///
        /// They are separate because they answer different questions. Depth is how much one
        /// swing takes. Footprint decides whether an opening can leave part of a surface cell
        /// still standing -- and if it can, whatever draws that surface has to hole the whole
        /// cell anyway and something else must redraw the remainder, which is how the ground
        /// around a small shaft ends up looking different from the ground beside it.
        ///
        /// Squaring the footprint to a whole cell removes the case rather than papering over
        /// it: what is opened is exactly what stops being drawn.
        /// </summary>
        public float Mine(Vector3 point, float footprint, float depth, byte material, bool selective)
        {
            return Mine(point, footprint, depth, material, selective, false);
        }

        /// <summary>
        /// As above, but when followSurface is set each column is cut from its OWN top rather
        /// than over one shared height band.
        ///
        /// Ground is rarely level. A cell-wide cut at a fixed height opens the low corner and
        /// leaves the high one still capped, so the cell counts as dug -- it has an opening --
        /// while part of its surface is left standing for the spans to draw. That leftover lid
        /// is intact ground rendered by the wrong system, which is what the stray patches of
        /// blurry turf hanging over a hole were.
        ///
        /// Following each column takes a layer off the cell instead of a slab out of it, which
        /// is what a spade does anyway.
        /// </summary>
        public float Mine(Vector3 point, float footprint, float depth, byte material,
                          bool selective, bool followSurface)
        {
            float half = footprint * 0.5f;
            float halfDepth = depth * 0.5f;

            // A centimetre in from each side. Less is not enough: two kilometres from the origin a
            // float steps by a quarter of a millimetre, a cut lined up with the columns spilled into
            // the next one over, and a one metre swing took a metre and a half of ground.
            const float inset = 0.01f;
            int x0 = Mathf.FloorToInt((point.x - half - Spans.Origin.x + inset) / Spans.ColumnSize);
            int x1 = Mathf.FloorToInt((point.x + half - Spans.Origin.x - inset) / Spans.ColumnSize);
            int z0 = Mathf.FloorToInt((point.z - half - Spans.Origin.z + inset) / Spans.ColumnSize);
            int z1 = Mathf.FloorToInt((point.z + half - Spans.Origin.z - inset) / Spans.ColumnSize);

            int bottomMm = SpanGrid.ToMm(point.y - halfDepth);
            int topMm = SpanGrid.ToMm(point.y + halfDepth);

            // Cede first: the columns have to exist before anything can be taken out of them,
            // and ceding is what materialises them.
            //
            // One column wider than the cut, because a wall belongs to the TALLER of the two
            // columns it stands between. Dig against a brick boundary and that taller column
            // lives in the brick next door -- which, if it was never ceded, is never drawn at
            // all. The result is a wall with no mesh and no collider: you see through the
            // world and cannot touch what is missing, and only ever where the ground above it
            // was left untouched.
            CedeColumnRange(x0 - 1, z0 - 1, x1 + 1, z1 + 1);

            float before = SolidVolume(x0, z0, x1, z1);

            int depthMm = SpanGrid.ToMm(depth);

            for (int cz = z0; cz <= z1; cz++)
            {
                for (int cx = x0; cx <= x1; cx++)
                {
                    if (!Spans.InBounds(cx, cz)) continue;

                    int lo = bottomMm;
                    int hi = topMm;

                    if (followSurface)
                    {
                        SpanColumn column = Spans.Column(cx, cz);
                        if (column.Count == 0) continue;

                        // A little above the top, so nothing survives as a paper-thin skin
                        // where the cut lands exactly on a span boundary.
                        hi = column[column.Count - 1].TopMm + 1;
                        lo = hi - depthMm;
                    }
                    else if (!selective)
                    {
                        TakeLeftovers(cx, cz, Mathf.Min(SpanGrid.ToMm(MaxLeftover), depthMm / 2), ref lo, ref hi);
                    }

                    if (selective) Spans.SubtractMaterial(cx, cz, lo, hi, material);
                    else Spans.Subtract(cx, cz, lo, hi);
                }
            }

            float removed = before - SolidVolume(x0, z0, x1, z1);

            // The recorded surface is deliberately NOT touched here. A cut that reaches open
            // ground leaves the column below the surface, and that mismatch is the signal --
            // it is what tells the mesher this cap is dug rather than natural, and what stops
            // a later terraform edit nearby from filling the hole back in.
            //
            // It is also the one place the two representations genuinely disagree about the
            // world rather than about how to draw it. See the note in Docs/decisions.md.

            MarkColumnRange(x0 - 1, z0 - 1, x1 + 1, z1 + 1);
            return removed;
        }

        void CedeColumnRange(int colX0, int colZ0, int colX1, int colZ1)
        {
            int bx0 = BrickOfColumn(Mathf.Clamp(colX0, 0, Spans.ColumnsX - 1));
            int bz0 = BrickOfColumn(Mathf.Clamp(colZ0, 0, Spans.ColumnsZ - 1));
            int bx1 = BrickOfColumn(Mathf.Clamp(colX1, 0, Spans.ColumnsX - 1));
            int bz1 = BrickOfColumn(Mathf.Clamp(colZ1, 0, Spans.ColumnsZ - 1));

            for (int bz = bz0; bz <= bz1; bz++)
                for (int bx = bx0; bx <= bx1; bx++)
                    Cede(bx, bz);
        }

        void MarkColumnRange(int colX0, int colZ0, int colX1, int colZ1)
        {
            int bx0 = BrickOfColumn(Mathf.Clamp(colX0, 0, Spans.ColumnsX - 1));
            int bz0 = BrickOfColumn(Mathf.Clamp(colZ0, 0, Spans.ColumnsZ - 1));
            int bx1 = BrickOfColumn(Mathf.Clamp(colX1, 0, Spans.ColumnsX - 1));
            int bz1 = BrickOfColumn(Mathf.Clamp(colZ1, 0, Spans.ColumnsZ - 1));

            for (int bz = bz0; bz <= bz1; bz++)
                for (int bx = bx0; bx <= bx1; bx++)
                    MarkDirty(bx, bz);
        }

        float SolidVolume(int colX0, int colZ0, int colX1, int colZ1)
        {
            float area = Spans.ColumnSize * Spans.ColumnSize;
            float total = 0f;

            for (int cz = colZ0; cz <= colZ1; cz++)
            {
                for (int cx = colX0; cx <= colX1; cx++)
                {
                    if (!Spans.InBounds(cx, cz)) continue;

                    SpanColumn column = Spans.Column(cx, cz);
                    for (int i = 0; i < column.Count; i++)
                        total += SpanGrid.ToMetres(column[i].HeightMm) * area;
                }
            }

            return total;
        }
    }
}
