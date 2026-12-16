using System.Diagnostics;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;
// EDU: Aliases instead of "using Autodesk.Civil.DatabaseServices;". Both AutoCAD and
// Civil 3D define a class called Entity, so importing both namespaces whole makes
// "Entity" ambiguous. An alias imports just the one name we need.
using CivilPipe = Autodesk.Civil.DatabaseServices.Pipe;
using CivilStructure = Autodesk.Civil.DatabaseServices.Structure;
using PressurePipe = Autodesk.Civil.DatabaseServices.PressurePipe;
using PressureFitting = Autodesk.Civil.DatabaseServices.PressureFitting;
using PressureAppurtenance = Autodesk.Civil.DatabaseServices.PressureAppurtenance;

namespace AnalyzeCommands.PipeExport;

/// <summary>
/// Does the real work of PIPEBOUNDEXPORT: reads the boundaries and exclusion areas, finds
/// every pipe network part in model space, clips pipes to the boundaries, and fills an ExportResult.
/// Everything is opened ForRead; nothing in the drawing is changed.
/// </summary>
public static class PipeBoundaryCollector
{
    private const double ArcPieceFeet = 0.25;

    // Values written in calculated columns; the harvester must not also write them.
    private static readonly HashSet<string> HarvestSkip = new(StringComparer.Ordinal)
    {
        "Name", "NetworkName", "NetworkId",
        "Length2D", "Length3D", "Length2DCenterToCenter", "Length3DCenterToCenter",
        "StartStructureId", "EndStructureId", "StyleName",
    };

    /// <summary>A boundary with its exclusions applied, for the per-boundary breakdown.</summary>
    private sealed record NamedRegion(string Name, BoundaryRegion Region);

    /// <param name="includeIds">Closed polylines to export inside.</param>
    /// <param name="excludeIds">Closed polylines whose insides are cut out (may be empty).</param>
    /// <param name="exportedIds">Filled with every exported part, so the command can highlight them.</param>
    public static ExportResult Collect(Database db, Transaction tr, IReadOnlyList<ObjectId> includeIds,
                                       IReadOnlyList<ObjectId> excludeIds, List<ObjectId> exportedIds)
    {
        var result = new ExportResult();
        var clock = Stopwatch.StartNew();

        // ---- 1. Boundaries and exclusion areas ------------------------------------
        double arcPiece = ArcPieceInDrawingUnits(db.Insunits, result.Warnings);
        var units = UnitInfo.From(db.Insunits);
        result.LengthUnit = units.Length;
        result.SizeUnit = units.Size;

        var areas = ReadBoundaries(includeIds, "Boundary", "Area", tr, arcPiece, result, out int arcPieces);
        var exclusions = ReadBoundaries(excludeIds, "Exclusion", "Exclusion", tr, arcPiece, result, out int exclArcPieces);
        if (areas.Count == 0)
        {
            result.Warnings.Add("No usable boundary: every selected polyline was rejected.");
            return result;
        }

        // EDU: One region for the totals (overlapping areas merge, so nothing counts twice),
        // plus one region per area for the per-boundary breakdown. Exclusions cut into all of them.
        var exclusionPolys = exclusions.Select(e => e.Poly).ToList();
        var region = new BoundaryRegion(areas.Select(a => a.Poly).ToList(), exclusionPolys);
        var perArea = areas.Select(a => new NamedRegion(a.Name, new BoundaryRegion([a.Poly], exclusionPolys))).ToList();
        double boundaryMs = clock.Elapsed.TotalMilliseconds;

        // ---- 2. Warn about xrefs (their networks live in another database) -----
        var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
        var xrefNames = new List<string>();
        foreach (ObjectId btrId in bt)
        {
            var btr = (BlockTableRecord)tr.GetObject(btrId, OpenMode.ForRead);
            if (btr.IsFromExternalReference) xrefNames.Add(btr.Name);
        }
        if (xrefNames.Count > 0)
            result.Warnings.Add($"Pipe networks inside xrefs are not included ({string.Join(", ", xrefNames)}). " +
                                "Open the source drawing, or copy the networks into this one, to include them.");

        // ---- 3. Sort model space ids by part type ------------------------------
        // EDU: id.ObjectClass reads the object's class WITHOUT opening it. Checking the
        // class first and opening only the matches is much faster than opening every
        // line, hatch and block in model space.
        var gravityPipeClass = RXObject.GetClass(typeof(CivilPipe));
        var structureClass = RXObject.GetClass(typeof(CivilStructure));
        var pressurePipeClass = RXObject.GetClass(typeof(PressurePipe));
        var fittingClass = RXObject.GetClass(typeof(PressureFitting));
        var appurtenanceClass = RXObject.GetClass(typeof(PressureAppurtenance));

        var gravityPipeIds = new List<ObjectId>();
        var structureIds = new List<ObjectId>();
        var pressurePipeIds = new List<ObjectId>();
        var fittingIds = new List<ObjectId>();
        var appurtenanceIds = new List<ObjectId>();

        var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
        foreach (ObjectId id in ms)
        {
            var cls = id.ObjectClass;
            if (cls.IsDerivedFrom(gravityPipeClass)) gravityPipeIds.Add(id);
            else if (cls.IsDerivedFrom(structureClass)) structureIds.Add(id);
            else if (cls.IsDerivedFrom(pressurePipeClass)) pressurePipeIds.Add(id);
            else if (cls.IsDerivedFrom(fittingClass)) fittingIds.Add(id);
            else if (cls.IsDerivedFrom(appurtenanceClass)) appurtenanceIds.Add(id);
        }

        // ---- 4. Gravity structures: which are inside? ---------------------------
        // Needed before the pipes, so each pipe row can say whether its structures are inside.
        var structureInside = new Dictionary<ObjectId, bool>();
        foreach (var id in structureIds)
        {
            var s = (CivilStructure)tr.GetObject(id, OpenMode.ForRead);
            structureInside[id] = region.Contains(Plan(s.Position));
        }

        // ---- 5. Gravity pipes ---------------------------------------------------
        var pipeSheet = new ExportSheet("Pipes");
        // For the structure sheet: every pipe attached to each structure, and whether that pipe was exported.
        var connections = new Dictionary<ObjectId, List<(string Pipe, bool Exported)>>();
        int clippedCount = 0;

        foreach (var id in gravityPipeIds)
        {
            var pipe = (CivilPipe)tr.GetObject(id, OpenMode.ForRead);
            var row = BuildGravityPipeRow(pipe, region, perArea, tr, structureInside, units, arcPiece, out bool clipped);
            if (row != null) { pipeSheet.Rows.Add(row); exportedIds.Add(id); }
            if (row != null && clipped) clippedCount++;

            Connect(connections, pipe.StartStructureId, pipe.Name, row != null);
            Connect(connections, pipe.EndStructureId, pipe.Name, row != null);
        }

        // ---- 6. Gravity structures (center inside = exported) -------------------
        var structureSheet = new ExportSheet("Structures");
        foreach (var id in structureIds)
        {
            if (!structureInside[id]) continue;
            var s = (CivilStructure)tr.GetObject(id, OpenMode.ForRead);
            var row = new ExportRow();
            AddKey(row, s, tr);
            row.Set(ColumnGroup.Computed, "Insertion Elevation", s.Position.Z);
            double? rim = PropertyHarvester.TryGetDouble(s, "RimElevation");
            double? sump = PropertyHarvester.TryGetDouble(s, "SumpElevation");
            if (rim != null && sump != null)
                row.Set(ColumnGroup.Computed, "Depth (Rim to Sump)", rim.Value - sump.Value);

            connections.TryGetValue(id, out var attached);
            attached ??= new();
            row.Set(ColumnGroup.Computed, "Connected Pipes", string.Join(", ", attached.Select(c => c.Pipe)));
            row.Set(ColumnGroup.Computed, "Connected Pipes Fully Outside",
                    string.Join(", ", attached.Where(c => !c.Exported).Select(c => c.Pipe)));

            AddPointShares(row, perArea, s.Position);
            PropertyHarvester.AddProperties(row, s, tr, HarvestSkip);
            PropertyHarvester.AddPartData(row, s);
            structureSheet.Rows.Add(row);
            exportedIds.Add(id);
        }

        // ---- 7. Pressure pipes --------------------------------------------------
        var pressurePipeSheet = new ExportSheet("Pressure Pipes");
        foreach (var id in pressurePipeIds)
        {
            var pp = (PressurePipe)tr.GetObject(id, OpenMode.ForRead);
            var row = BuildPressurePipeRow(pp, region, perArea, tr, arcPiece, out bool clipped);
            if (row != null) { pressurePipeSheet.Rows.Add(row); exportedIds.Add(id); }
            if (row != null && clipped) clippedCount++;
        }

        // ---- 8. Fittings and appurtenances (point parts, center inside = exported)
        var fittingSheet = BuildPointPartSheet("Fittings", fittingIds, region, perArea, tr, exportedIds);
        var appurtenanceSheet = BuildPointPartSheet("Appurtenances", appurtenanceIds, region, perArea, tr, exportedIds);

        result.Sheets.AddRange(new[] { pipeSheet, structureSheet, pressurePipeSheet, fittingSheet, appurtenanceSheet });

        // ---- 9. Summary ---------------------------------------------------------
        result.Summary.Add(("Drawing", Path.GetFileName(db.Filename)));
        result.Summary.Add(("Exported", DateTime.Now.ToString("yyyy-MM-dd HH:mm")));
        result.Summary.Add(("Drawing units (INSUNITS)", db.Insunits.ToString()));
        result.Summary.Add(("Boundaries", areas.Count));
        result.Summary.Add(("Exclusion areas", exclusions.Count));
        result.Summary.Add(("Arc split length", arcPiece));
        result.Summary.Add(("Arc pieces created", arcPieces + exclArcPieces));
        result.Summary.Add(("Gravity pipes exported", pipeSheet.Rows.Count));
        result.Summary.Add(("Structures exported", structureSheet.Rows.Count));
        result.Summary.Add(("Pressure pipes exported", pressurePipeSheet.Rows.Count));
        result.Summary.Add(("Fittings exported", fittingSheet.Rows.Count));
        result.Summary.Add(("Appurtenances exported", appurtenanceSheet.Rows.Count));
        result.Summary.Add(("Pipes clipped at boundary", clippedCount));
        result.Summary.Add(("Time: boundary build (ms)", Math.Round(boundaryMs, 1)));
        result.Summary.Add(("Time: total collection (ms)", Math.Round(clock.Elapsed.TotalMilliseconds, 1)));
        return result;
    }

    // ========================================================================
    // Gravity pipe
    // ========================================================================
    private static ExportRow? BuildGravityPipeRow(CivilPipe pipe, BoundaryRegion boundary, List<NamedRegion> perArea, Transaction tr,
                                                  Dictionary<ObjectId, bool> structureInside, UnitInfo units,
                                                  double arcPiece, out bool clipped)
    {
        clipped = false;
        var start = pipe.StartPoint;
        var end = pipe.EndPoint;
        var shape = ShapeOf(pipe, start, end, arcPiece);
        var drawn = shape.Clip(boundary);

        // Center-to-center line: structure center to structure center when both exist.
        // Straight pipes only; a curved pipe's center-to-center path isn't a straight line.
        ClipResult cc = drawn;
        if (!shape.Curved &&
            TryStructurePosition(pipe.StartStructureId, tr, out var sPos) &&
            TryStructurePosition(pipe.EndStructureId, tr, out var ePos))
        {
            cc = boundary.Clip(Plan(sPos), Plan(ePos));
        }

        if (drawn.IsFullyOutside && cc.IsFullyOutside) return null;

        bool curved = shape.Unresolved; // only curves we couldn't place stay unclipped
        clipped = !curved && !drawn.IsFullyInside;

        var row = new ExportRow();
        AddKey(row, pipe, tr);
        SetStatus(row, drawn, shape);
        row.Set(ColumnGroup.Key, "Inside Spans", drawn.Spans.Count);
        row.Set(ColumnGroup.Computed, "Size", GravityPipeSize(pipe, units));

        // Connections (names only, no coordinates).
        row.Set(ColumnGroup.Computed, "Start Structure", PropertyHarvester.NameOf(pipe.StartStructureId, tr));
        row.Set(ColumnGroup.Computed, "Start Structure Inside", InsideFlag(pipe.StartStructureId, structureInside));
        row.Set(ColumnGroup.Computed, "End Structure", PropertyHarvester.NameOf(pipe.EndStructureId, tr));
        row.Set(ColumnGroup.Computed, "End Structure Inside", InsideFlag(pipe.EndStructureId, structureInside));

        // Lengths. EDU: For a straight pipe, the fraction of the plan line inside the boundary
        // is also the fraction of the 3D length inside, because the pipe's grade is constant.
        AddLengthPair(row, "Length2D", PropertyHarvester.TryGetDouble(pipe, "Length2D"), drawn, curved);
        AddLengthPair(row, "Length3D", PropertyHarvester.TryGetDouble(pipe, "Length3D"), drawn, curved);
        AddLengthPair(row, "Length2DCenterToCenter", PropertyHarvester.TryGetDouble(pipe, "Length2DCenterToCenter"), cc, curved);
        AddLengthPair(row, "Length3DCenterToCenter", PropertyHarvester.TryGetDouble(pipe, "Length3DCenterToCenter"), cc, curved);

        // Elevations: original and at the boundary cut.
        // VERIFY on first test: assumes StartPoint/EndPoint Z is the pipe centerline, so
        // invert = center - inner height / 2. Compare "Start Invert (calc)" with Civil 3D's value.
        double? innerHeight = PropertyHarvester.TryGetDouble(pipe, "InnerHeight")
                              ?? PropertyHarvester.TryGetDouble(pipe, "InnerDiameterOrWidth");
        AddElevations(row, start.Z, end.Z, innerHeight, drawn, curved);
        AddPipeShares(row, perArea, shape, PropertyHarvester.TryGetDouble(pipe, "Length2D"),
                      PropertyHarvester.TryGetDouble(pipe, "Length3D"));

        PropertyHarvester.AddProperties(row, pipe, tr, HarvestSkip);
        PropertyHarvester.AddPartData(row, pipe);
        return row;
    }

    // ========================================================================
    // Pressure pipe
    // ========================================================================
    private static ExportRow? BuildPressurePipeRow(PressurePipe pp, BoundaryRegion boundary, List<NamedRegion> perArea,
                                                   Transaction tr, double arcPiece, out bool clipped)
    {
        clipped = false;
        // Read by name so this compiles regardless of which pressure class declares them.
        var start = TryGetPoint(pp, "StartPoint");
        var end = TryGetPoint(pp, "EndPoint");
        if (start == null || end == null) return null;

        var shape = ShapeOf(pp, start.Value, end.Value, arcPiece);
        var drawn = shape.Clip(boundary);
        if (drawn.IsFullyOutside) return null;

        bool curved = shape.Unresolved;
        clipped = !curved && !drawn.IsFullyInside;

        var row = new ExportRow();
        AddKey(row, pp, tr);
        SetStatus(row, drawn, shape);
        row.Set(ColumnGroup.Key, "Inside Spans", drawn.Spans.Count);
        row.Set(ColumnGroup.Computed, "Size", PropertyHarvester.TryGet<string>(pp, "PartSizeName"));

        AddLengthPair(row, "Length2D", PropertyHarvester.TryGetDouble(pp, "Length2D"), drawn, curved);
        AddLengthPair(row, "Length3D", PropertyHarvester.TryGetDouble(pp, "Length3D"), drawn, curved);
        AddElevations(row, start.Value.Z, end.Value.Z, PropertyHarvester.TryGetDouble(pp, "InnerDiameter"), drawn, curved);
        AddPipeShares(row, perArea, shape, PropertyHarvester.TryGetDouble(pp, "Length2D"),
                      PropertyHarvester.TryGetDouble(pp, "Length3D"));

        PropertyHarvester.AddProperties(row, pp, tr, HarvestSkip);
        PropertyHarvester.AddPartData(row, pp);
        return row;
    }

    // ========================================================================
    // Fittings / appurtenances
    // ========================================================================
    private static ExportSheet BuildPointPartSheet(string name, List<ObjectId> ids, BoundaryRegion boundary,
                                                   List<NamedRegion> perArea, Transaction tr, List<ObjectId> exportedIds)
    {
        var sheet = new ExportSheet(name);
        foreach (var id in ids)
        {
            var part = tr.GetObject(id, OpenMode.ForRead);
            var pos = TryGetPoint(part, "Position");
            if (pos == null || !boundary.Contains(Plan(pos.Value))) continue;

            var row = new ExportRow();
            AddKey(row, part, tr);
            row.Set(ColumnGroup.Computed, "Insertion Elevation", pos.Value.Z);
            AddPointShares(row, perArea, pos.Value);
            PropertyHarvester.AddProperties(row, part, tr, HarvestSkip);
            PropertyHarvester.AddPartData(row, part);
            sheet.Rows.Add(row);
            exportedIds.Add(id);
        }
        return sheet;
    }

    // ========================================================================
    // Helpers
    // ========================================================================

    /// <summary>
    /// Read closed polylines into boundary polygons. Rejected ones (not closed, too few
    /// vertices) become warnings instead of stopping the command.
    /// </summary>
    private static List<(string Name, BoundaryPolygon Poly)> ReadBoundaries(
        IReadOnlyList<ObjectId> ids, string kind, string prefix, Transaction tr, double arcPiece,
        ExportResult result, out int arcPieces)
    {
        arcPieces = 0;
        var list = new List<(string Name, BoundaryPolygon Poly)>();
        foreach (var id in ids)
        {
            if (tr.GetObject(id, OpenMode.ForRead) is not Polyline pl) continue;
            var poly = PolylineBoundaryBuilder.Build(pl, arcPiece, out int pieces, out string? error);
            if (poly == null)
            {
                result.Warnings.Add($"{kind} polyline (handle {pl.Handle}) skipped: {error}");
                continue;
            }
            arcPieces += pieces;
            // "Area 1 (C-BNDY)": pick order plus layer, so each area can be found in the drawing.
            string name = $"{prefix} {list.Count + 1} ({pl.Layer})";
            result.Boundaries.Add(new BoundaryInfo(name, kind, pl.Layer, pl.Handle.ToString(),
                                                   pl.Area, pl.Length, poly.VertexCount));
            list.Add((name, poly));
        }
        return list;
    }

    /// <summary>
    /// Record how much of a pipe lies in each boundary on its own, and list those
    /// boundaries in the row's Boundary column.
    /// </summary>
    private static void AddPipeShares(ExportRow row, List<NamedRegion> perArea, PipeShape shape,
                                      double? length2D, double? length3D)
    {
        foreach (var area in perArea)
        {
            var clip = shape.Clip(area.Region);
            if (clip.IsFullyOutside) continue;
            // A curve we couldn't place isn't clipped: full length when fully inside, otherwise left out.
            double f = shape.Unresolved ? (clip.IsFullyInside ? 1 : 0) : clip.InsideFraction;
            row.BoundaryShares[area.Name] = ((length2D ?? 0) * f, (length3D ?? 0) * f);
        }
        row.Set(ColumnGroup.Key, "Boundary", string.Join(", ", row.BoundaryShares.Keys));
    }

    /// <summary>Point parts (structures, fittings) belong to every boundary containing their center.</summary>
    private static void AddPointShares(ExportRow row, List<NamedRegion> perArea, Point3d position)
    {
        foreach (var area in perArea)
            if (area.Region.Contains(Plan(position))) row.BoundaryShares[area.Name] = (0, 0);
        row.Set(ColumnGroup.Key, "Boundary", string.Join(", ", row.BoundaryShares.Keys));
    }

    /// <summary>Category, Network, Name, Style and Handle: the first columns of every sheet.</summary>
    private static void AddKey(ExportRow row, DBObject part, Transaction tr)
    {
        string? style = PropertyHarvester.TryGet<string>(part, "StyleName");
        string? network = PropertyHarvester.TryGet<string>(part, "NetworkName")
                          ?? PropertyHarvester.NameOf(PropertyHarvester.TryGet<ObjectId>(part, "NetworkId"), tr);
        var cls = StyleClassifier.ClassifyPart(style,
            PropertyHarvester.TryGet<string>(part, "PartDescription"),
            PropertyHarvester.TryGet<string>(part, "Description"),
            network);
        row.Set(ColumnGroup.Key, "Category", cls.Category, cls.Conflict);
        row.Set(ColumnGroup.Key, "Network", network);
        row.Set(ColumnGroup.Key, "Name", PropertyHarvester.TryGet<string>(part, "Name"));
        row.Set(ColumnGroup.Key, "Style", style);
        row.Set(ColumnGroup.Computed, "Category From", cls.Source);
        // EDU: A handle is the object's permanent ID inside the DWG (it survives save/reopen,
        // unlike ObjectId). Type it into the command line after SELECT to find the object.
        row.Set(ColumnGroup.Key, "Handle", part.Handle.ToString());
    }

    /// <summary>Original value plus its clipped value. The clipped cell carries a note
    /// with the original whenever the two differ.</summary>
    private static void AddLengthPair(ExportRow row, string column, double? original, ClipResult clip, bool curved)
    {
        if (original == null) return;
        row.Set(ColumnGroup.Computed, column, original.Value);

        string clippedColumn = column + " (Clipped)";
        if (curved)
        {
            row.Set(ColumnGroup.Computed, clippedColumn, null, "Curved pipe: not clipped in this version.");
            return;
        }
        double value = original.Value * clip.InsideFraction;
        string? note = clip.IsFullyInside ? null
            : $"Calculated: {clip.InsideFraction:P1} of the pipe is inside the boundary.\nOriginal {column}: {original.Value:0.###}";
        row.Set(ColumnGroup.Computed, clippedColumn, value, note);
    }

    private static void AddElevations(ExportRow row, double startZ, double endZ, double? innerHeight,
                                      ClipResult clip, bool curved)
    {
        double half = (innerHeight ?? 0) / 2;
        row.Set(ColumnGroup.Computed, "Start Centerline Elev", startZ);
        row.Set(ColumnGroup.Computed, "End Centerline Elev", endZ);
        if (innerHeight != null)
        {
            row.Set(ColumnGroup.Computed, "Start Invert (calc)", startZ - half);
            row.Set(ColumnGroup.Computed, "End Invert (calc)", endZ - half);
        }
        if (curved || clip.IsFullyOutside) return;

        // EDU: Linear interpolation: the elevation a fraction t of the way along is
        // start + (end - start) * t. Valid because a straight pipe has one constant slope.
        double t0 = clip.Spans[0].T0;
        double t1 = clip.Spans[^1].T1;
        double z0 = startZ + (endZ - startZ) * t0;
        double z1 = startZ + (endZ - startZ) * t1;

        string? n0 = clip.StartInside ? null : $"Interpolated where the pipe crosses the boundary.\nOriginal start centerline: {startZ:0.###}";
        string? n1 = clip.EndInside ? null : $"Interpolated where the pipe crosses the boundary.\nOriginal end centerline: {endZ:0.###}";

        row.Set(ColumnGroup.Computed, "Clipped Start Centerline Elev", z0, n0);
        row.Set(ColumnGroup.Computed, "Clipped End Centerline Elev", z1, n1);
        if (innerHeight != null)
        {
            row.Set(ColumnGroup.Computed, "Clipped Start Invert", z0 - half, n0);
            row.Set(ColumnGroup.Computed, "Clipped Start Crown", z0 + half, n0);
            row.Set(ColumnGroup.Computed, "Clipped End Invert", z1 - half, n1);
            row.Set(ColumnGroup.Computed, "Clipped End Crown", z1 + half, n1);
        }
    }

    private static string StatusOf(ClipResult clip, bool curved)
    {
        if (curved) return clip.IsFullyInside ? "Inside (curved)" : "Curved - crosses boundary, not clipped";
        if (clip.IsFullyOutside) return "Only center-to-center line inside";
        if (clip.IsFullyInside) return "Inside";
        if (clip.Spans.Count > 1) return "Clipped - multiple crossings";
        if (clip.StartInside) return "Clipped at end";
        if (clip.EndInside) return "Clipped at start";
        return "Clipped - passes through";
    }

    /// <summary>
    /// How a pipe is clipped: along its straight line, or along its arc.
    /// </summary>
    /// <param name="Clip">Clips this pipe against any boundary region.</param>
    /// <param name="Curved">The pipe is curved in plan.</param>
    /// <param name="Unresolved">Curved, but the bend direction couldn't be found, so it is not clipped.</param>
    /// <param name="DirectionFrom">How the bend direction was found (for the curve column).</param>
    private sealed record PipeShape(Func<BoundaryRegion, ClipResult> Clip, bool Curved, bool Unresolved, string? DirectionFrom);

    private static PipeShape ShapeOf(Entity pipe, Point3d start, Point3d end, double arcPiece)
    {
        var s = Plan(start);
        var e = Plan(end);
        // EDU: A lambda ("r => ...") is a small inline function. Storing one in the record
        // lets every caller clip the pipe the same way without knowing if it's straight or curved.
        if (!IsCurved(pipe, start, end))
            return new PipeShape(r => r.Clip(s, e), false, false, null);

        var resolved = CurveResolver.Resolve(pipe, start, end);
        if (resolved == null)
            return new PipeShape(r => r.Clip(s, e), true, true, "Not found");

        var arc = resolved.Arc;
        string from = resolved.Source + (resolved.Uncertain ? " (uncertain - check)" : "");
        return new PipeShape(r => arc.Clip(r.Clip, arcPiece), true, false, from);
    }

    /// <summary>Status column, plus the curve column for curved pipes.</summary>
    private static void SetStatus(ExportRow row, ClipResult drawn, PipeShape shape)
    {
        string status = StatusOf(drawn, shape.Unresolved);
        if (shape.Curved && !shape.Unresolved) status += " (curved)";
        string? note = shape.Unresolved
            ? "Curved pipe: its bend direction could not be determined, so it was not clipped."
            : shape.Curved ? $"Curved pipe, clipped along its arc. Bend direction from: {shape.DirectionFrom}." : null;
        row.Set(ColumnGroup.Key, "Status", status, note);
        if (shape.Curved) row.Set(ColumnGroup.Computed, "Curve Direction From", shape.DirectionFrom);
    }

    /// <summary>
    /// True for curved pipes. Gravity pipes report SubEntityType = "Curved" (confirmed in
    /// the first test export). Parts without that property fall back to comparing plan
    /// length with the straight distance between the ends: a curve is longer than its chord.
    /// </summary>
    private static bool IsCurved(DBObject pipe, Point3d start, Point3d end)
    {
        object? subType = PropertyHarvester.TryGet<object>(pipe, "SubEntityType");
        if (subType != null) return subType.ToString() == "Curved";

        double chord = Plan(start).DistanceTo(Plan(end));
        double? len = PropertyHarvester.TryGetDouble(pipe, "Length2D");
        if (len == null) return false;
        return len.Value - chord > Math.Max(0.01, chord * 0.001);
    }

    private static bool TryStructurePosition(ObjectId id, Transaction tr, out Point3d position)
    {
        position = default;
        if (id.IsNull || !id.IsValid || id.IsErased) return false;
        if (tr.GetObject(id, OpenMode.ForRead) is not CivilStructure s) return false;
        position = s.Position;
        return true;
    }

    private static string InsideFlag(ObjectId structureId, Dictionary<ObjectId, bool> inside) =>
        structureId.IsNull ? "No structure"
        : inside.TryGetValue(structureId, out bool b) ? (b ? "Yes" : "No") : "Unknown";

    private static void Connect(Dictionary<ObjectId, List<(string, bool)>> map, ObjectId structureId, string pipeName, bool exported)
    {
        if (structureId.IsNull) return;
        if (!map.TryGetValue(structureId, out var list)) map[structureId] = list = new();
        list.Add((pipeName, exported));
    }

    private static Point3d? TryGetPoint(object obj, string propertyName)
    {
        try { return obj.GetType().GetProperty(propertyName)?.GetValue(obj) is Point3d p ? p : null; }
        catch { return null; }
    }

    private static PlanPoint Plan(Point3d p) => new(p.X, p.Y);

    /// <summary>
    /// Size label for a gravity pipe: 12" for round pipe, 48" x 24" for box or elliptical.
    /// Converted from drawing units (feet) to inches, or meters to millimeters.
    /// </summary>
    private static string? GravityPipeSize(CivilPipe pipe, UnitInfo units)
    {
        double? width = PropertyHarvester.TryGetDouble(pipe, "InnerDiameterOrWidth");
        double? height = PropertyHarvester.TryGetDouble(pipe, "InnerHeight");
        if (width == null) return PropertyHarvester.TryGet<string>(pipe, "PartSizeName");

        string shape = PropertyHarvester.TryGet<object>(pipe, "CrossSectionalShape")?.ToString() ?? "";
        string w = units.FormatSize(width.Value);
        bool round = shape.Contains("Circular", StringComparison.OrdinalIgnoreCase) || height == null
                     || Math.Abs(height.Value - width.Value) < 1e-6;
        return round ? w : $"{w} x {units.FormatSize(height!.Value)}";
    }

    /// <summary>0.25 ft expressed in the drawing's units.</summary>
    private static double ArcPieceInDrawingUnits(UnitsValue units, List<string> warnings)
    {
        // EDU: A switch statement jumps to the case matching the value; "default" catches
        // every value not listed.
        switch (units)
        {
            case UnitsValue.Feet: return ArcPieceFeet;
            case UnitsValue.Inches: return ArcPieceFeet * 12;
            case UnitsValue.Meters: return ArcPieceFeet * 0.3048;
            case UnitsValue.Centimeters: return ArcPieceFeet * 30.48;
            case UnitsValue.Millimeters: return ArcPieceFeet * 304.8;
        }

        // US survey feet: matched by name because the enum member's exact spelling differs
        // from what was expected. Survey and international feet differ by 2 parts per
        // million, which doesn't matter here.
        string name = units.ToString();
        if (name.Contains("Survey", StringComparison.OrdinalIgnoreCase) &&
            (name.Contains("Feet", StringComparison.OrdinalIgnoreCase) || name.Contains("Foot", StringComparison.OrdinalIgnoreCase)))
            return ArcPieceFeet;

        warnings.Add($"Drawing units are '{units}'; arc pieces assume feet (0.25).");
        return ArcPieceFeet;
    }
}

internal static class PlanPointExtensions
{
    // EDU: An extension method: "this PlanPoint a" lets you call a.DistanceTo(b) as if
    // DistanceTo were written inside PlanPoint itself.
    public static double DistanceTo(this PlanPoint a, PlanPoint b) =>
        Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
}

/// <summary>Unit labels and the conversion from drawing units to pipe-size units.</summary>
internal sealed record UnitInfo(string Length, string Size, double ToSize)
{
    public static UnitInfo From(UnitsValue units) => units switch
    {
        // EDU: A switch EXPRESSION returns a value from the first matching arm.
        // "_" is the catch-all arm: unknown or undefined units are treated as feet.
        UnitsValue.Meters => new("m", "mm", 1000),
        UnitsValue.Centimeters => new("cm", "mm", 10),
        UnitsValue.Millimeters => new("mm", "mm", 1),
        UnitsValue.Inches => new("in", "in", 1),
        _ => new("ft", "in", 12),
    };

    /// <summary>12" or 300 mm, from a value in drawing units.</summary>
    public string FormatSize(double drawingValue)
    {
        double v = Math.Round(drawingValue * ToSize, 1);
        return Size == "in" ? $"{v:0.#}\"" : $"{v:0.#} mm";
    }
}
