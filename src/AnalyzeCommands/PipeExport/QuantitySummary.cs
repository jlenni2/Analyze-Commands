using System.Globalization;

namespace AnalyzeCommands.PipeExport;

/// <summary>A small table for the Summary sheet.</summary>
public sealed class SummaryTable(string title)
{
    public string Title { get; } = title;
    public List<string> Headers { get; } = new();
    public List<object?[]> Rows { get; } = new();
    /// <summary>Row indexes (into Rows) drawn bold: totals.</summary>
    public HashSet<int> BoldRows { get; } = new();
    /// <summary>Lines printed under the table.</summary>
    public List<string> Notes { get; } = new();
}

/// <summary>
/// Quantity takeoff tables, grouped by utility category and style, built from the
/// "All Data" rows. No AutoCAD code.
/// </summary>
public static class QuantitySummary
{
    public static List<SummaryTable> Build(ExportResult result)
    {
        string u = result.LengthUnit;
        var pipes = Rows(result, "Pipes");
        // Null structures are placeholders (pipe bends and junctions), not things that get
        // built, so they stay on the sheets but are left out of the structure counts.
        var allStructures = Rows(result, "Structures");
        var structures = allStructures.Where(r => Str(r, "PartType") != "StructNull").ToList();
        int nullCount = allStructures.Count - structures.Count;
        var pressurePipes = Rows(result, "Pressure Pipes");
        var fittings = Rows(result, "Fittings");
        var appurtenances = Rows(result, "Appurtenances");

        var totals = Totals(u, pipes, structures, pressurePipes, fittings, appurtenances);
        var tables = new List<SummaryTable>
        {
            Boundaries(u, result.Boundaries),
            totals,
            GravityPipesBySize(u, pipes),
            StructuresByType(u, structures),
        };
        if (pressurePipes.Count + fittings.Count + appurtenances.Count > 0)
            tables.Add(PressureParts(u, pressurePipes, fittings, appurtenances));

        // Per-boundary breakdown only adds anything when there is more than one boundary.
        var areaNames = result.Boundaries.Where(b => b.Kind == "Boundary").Select(b => b.Name).ToList();
        if (areaNames.Count > 1)
        {
            tables.Add(PipesByBoundary(u, areaNames, pipes.Concat(pressurePipes).ToList()));
            tables.Add(StructuresByBoundary(u, areaNames, structures));
        }

        var everything = pipes.Concat(allStructures).Concat(pressurePipes).Concat(fittings).Concat(appurtenances).ToList();

        // Parts no field could classify, so the keyword lists can be extended.
        var unclassified = everything
            .Where(r => Str(r, "Category") == StyleClassifier.Unclassified)
            .Select(r => $"{Str(r, "Style") ?? "(no style)"} / {Str(r, "PartDescription") ?? "(no part description)"}")
            .Distinct().OrderBy(s => s).ToList();
        if (unclassified.Count > 0)
            totals.Notes.Add($"Not recognized as Storm/Sanitary/Water (style / part description): {string.Join("; ", unclassified)}. " +
                             "Keywords are set in StyleClassifier.cs.");

        // Parts whose style and part description point to different utilities.
        var conflicts = everything.Where(r => r.Cells.TryGetValue("Category", out var c) && c.Note != null).ToList();
        if (conflicts.Count > 0)
            totals.Notes.Add($"{conflicts.Count} part(s) have a part description from a different utility than their style " +
                             "(category taken from the style; hover the Category cell on the report sheets for details).");

        if (nullCount > 0)
            totals.Notes.Add($"{nullCount} null structure(s) (placeholders) are listed on the Structures sheet but not counted.");

        // Curved pipes placed from the bounding box with low confidence.
        var uncertain = pipes.Concat(pressurePipes)
            .Where(r => (Str(r, "Curve Direction From") ?? "").Contains("uncertain"))
            .Select(r => Str(r, "Name")).ToList();
        if (uncertain.Count > 0)
            totals.Notes.Add($"Curved pipes whose bend direction is uncertain (check their clipped lengths): {string.Join(", ", uncertain)}.");
        return tables;
    }

    // ---- Boundaries used -----------------------------------------------------------
    private static SummaryTable Boundaries(string u, List<BoundaryInfo> boundaries)
    {
        var t = new SummaryTable("Boundaries");
        t.Headers.AddRange(["Name", "Use", "Layer", "Handle", $"Area (sq {u})", "Acres", $"Perimeter ({u})"]);
        foreach (var b in boundaries)
        {
            // EDU: 43,560 sq ft per acre. Only meaningful for foot drawings, so metric leaves it blank.
            object? acres = u == "ft" ? b.Area / 43560.0 : null;
            t.Rows.Add([b.Name, b.Kind == "Boundary" ? "Include" : "Exclude", b.Layer, b.Handle, b.Area, acres, b.Perimeter]);
        }
        if (boundaries.Any(b => b.Kind == "Exclusion"))
            t.Notes.Add("Parts inside an exclusion area are left out, and pipes are clipped at its edge.");
        if (boundaries.Count(b => b.Kind == "Boundary") > 1)
            t.Notes.Add("Where boundaries overlap, the totals count each part once.");
        return t;
    }

    // ---- Table 1: totals per category ------------------------------------------
    private static SummaryTable Totals(string u, List<ExportRow> pipes, List<ExportRow> structures,
                                       List<ExportRow> pressurePipes, List<ExportRow> fittings, List<ExportRow> appurtenances)
    {
        var t = new SummaryTable("Totals by utility");
        t.Headers.AddRange(["Category", "Gravity Pipes", $"Gravity LF 2D ({u})", $"Gravity Length 3D ({u})",
                            "Structures", "Pressure Pipes", $"Pressure LF 2D ({u})", $"Pressure Length 3D ({u})",
                            "Fittings", "Appurtenances"]);

        object?[] RowFor(Func<ExportRow, bool> keep) =>
        [
            null,
            pipes.Count(keep), pipes.Where(keep).Sum(r => Lengths(r).L2), pipes.Where(keep).Sum(r => Lengths(r).L3),
            structures.Count(keep),
            pressurePipes.Count(keep), pressurePipes.Where(keep).Sum(r => Lengths(r).L2), pressurePipes.Where(keep).Sum(r => Lengths(r).L3),
            fittings.Count(keep), appurtenances.Count(keep),
        ];

        var all = pipes.Concat(structures).Concat(pressurePipes).Concat(fittings).Concat(appurtenances).ToList();
        foreach (var cat in StyleClassifier.DisplayOrder)
        {
            if (!all.Any(r => Str(r, "Category") == cat)) continue;
            var row = RowFor(r => Str(r, "Category") == cat);
            row[0] = cat;
            t.Rows.Add(row);
        }
        var total = RowFor(_ => true);
        total[0] = "Total";
        t.BoldRows.Add(t.Rows.Count);
        t.Rows.Add(total);

        t.Notes.Add("LF = linear feet in plan (2D), clipped at the boundary. Length 3D follows the pipe slope.");
        t.Notes.Add("Pipe counts include pipes that are only partly inside the boundary.");
        var excluded = pipes.Concat(pressurePipes).Where(r => Lengths(r).Excluded).Select(r => Str(r, "Name")).ToList();
        if (excluded.Count > 0)
            t.Notes.Add($"Curved pipes crossing the boundary whose bend direction could not be found are counted, but their length is left out: {string.Join(", ", excluded)}.");
        return t;
    }

    // ---- Table 2: gravity pipe LF by style and size -------------------------------
    private static SummaryTable GravityPipesBySize(string u, List<ExportRow> pipes)
    {
        var t = new SummaryTable("Gravity pipes by style and size");
        t.Headers.AddRange(["Category", "Style", "Size", "Material", "Count",
                            $"LF 2D ({u})", $"Length 3D ({u})", "Min Slope", "Max Slope"]);

        // EDU: GroupBy collects rows sharing the same key into one group. An anonymous type
        // "new { A, B }" makes a key from several values; two keys are equal when every value is.
        var groups = pipes
            .GroupBy(r => new { Cat = Str(r, "Category"), Style = Str(r, "Style"), Size = Str(r, "Size"), Mat = Str(r, "Material") })
            .OrderBy(g => CategoryOrder(g.Key.Cat)).ThenBy(g => g.Key.Style).ThenBy(g => SizeOrder(g.Key.Size)).ThenBy(g => g.Key.Mat);

        foreach (var g in groups)
        {
            var slopes = g.Select(r => Num(r, "Slope")).Where(s => s != null).Select(s => s!.Value).ToList();
            t.Rows.Add([g.Key.Cat, g.Key.Style, g.Key.Size, g.Key.Mat, g.Count(),
                        g.Sum(r => Lengths(r).L2), g.Sum(r => Lengths(r).L3),
                        slopes.Count > 0 ? slopes.Min() : null, slopes.Count > 0 ? slopes.Max() : null]);
        }
        t.BoldRows.Add(t.Rows.Count);
        t.Rows.Add(["Total", null, null, null, pipes.Count, pipes.Sum(r => Lengths(r).L2), pipes.Sum(r => Lengths(r).L3), null, null]);
        return t;
    }

    // ---- Table 3: structures by style and type ------------------------------------
    private static SummaryTable StructuresByType(string u, List<ExportRow> structures)
    {
        var t = new SummaryTable("Structures by style and type");
        t.Headers.AddRange(["Category", "Style", "Type", "Size", "Count", $"Total Depth ({u})", $"Max Depth ({u})"]);

        var groups = structures
            .GroupBy(r => new { Cat = Str(r, "Category"), Style = Str(r, "Style"), Type = TypeOf(r), Size = Str(r, "PartSizeName") })
            .OrderBy(g => CategoryOrder(g.Key.Cat)).ThenBy(g => g.Key.Style).ThenBy(g => g.Key.Type).ThenBy(g => g.Key.Size);

        foreach (var g in groups)
        {
            var depths = g.Select(r => Num(r, "Depth (Rim to Sump)")).Where(d => d != null).Select(d => d!.Value).ToList();
            t.Rows.Add([g.Key.Cat, g.Key.Style, g.Key.Type, g.Key.Size, g.Count(),
                        depths.Sum(), depths.Count > 0 ? depths.Max() : null]);
        }
        t.BoldRows.Add(t.Rows.Count);
        t.Rows.Add(["Total", null, null, null, structures.Count,
                    structures.Sum(r => Num(r, "Depth (Rim to Sump)") ?? 0), null]);
        t.Notes.Add("Depth = rim elevation minus sump elevation (vertical feet, for per-VF pricing).");
        return t;
    }

    // ---- Table 4: pressure network parts ------------------------------------------
    private static SummaryTable PressureParts(string u, List<ExportRow> pipes, List<ExportRow> fittings, List<ExportRow> appurtenances)
    {
        var t = new SummaryTable("Pressure network parts by style and size");
        t.Headers.AddRange(["Category", "Style", "Part", "Type", "Size", "Count", $"LF 2D ({u})", $"Length 3D ({u})"]);

        var tagged = pipes.Select(r => (Part: "Pipe", Row: r))
            .Concat(fittings.Select(r => (Part: "Fitting", Row: r)))
            .Concat(appurtenances.Select(r => (Part: "Appurtenance", Row: r)));

        var groups = tagged
            .GroupBy(x => new
            {
                Cat = Str(x.Row, "Category"), Style = Str(x.Row, "Style"), x.Part,
                Type = TypeOf(x.Row), Size = Str(x.Row, "Size") ?? Str(x.Row, "PartSizeName"),
            })
            .OrderBy(g => CategoryOrder(g.Key.Cat)).ThenBy(g => g.Key.Style).ThenBy(g => g.Key.Part).ThenBy(g => g.Key.Size);

        foreach (var g in groups)
        {
            bool isPipe = g.Key.Part == "Pipe";
            t.Rows.Add([g.Key.Cat, g.Key.Style, g.Key.Part, g.Key.Type, g.Key.Size, g.Count(),
                        isPipe ? g.Sum(x => Lengths(x.Row).L2) : null, isPipe ? g.Sum(x => Lengths(x.Row).L3) : null]);
        }
        return t;
    }

    // ---- Per-boundary breakdown ---------------------------------------------------
    private static SummaryTable PipesByBoundary(string u, List<string> areas, List<ExportRow> pipes)
    {
        var t = new SummaryTable("Pipes by boundary, style and size");
        t.Headers.AddRange(["Boundary", "Category", "Style", "Size", "Count", $"LF 2D ({u})", $"Length 3D ({u})"]);
        foreach (var area in areas)
        {
            var inArea = pipes.Where(r => r.BoundaryShares.ContainsKey(area)).ToList();
            var groups = inArea
                .GroupBy(r => new { Cat = Str(r, "Category"), Style = Str(r, "Style"), Size = Str(r, "Size") })
                .OrderBy(g => CategoryOrder(g.Key.Cat)).ThenBy(g => g.Key.Style).ThenBy(g => SizeOrder(g.Key.Size));
            foreach (var g in groups)
                t.Rows.Add([area, g.Key.Cat, g.Key.Style, g.Key.Size, g.Count(),
                            g.Sum(r => r.BoundaryShares[area].L2), g.Sum(r => r.BoundaryShares[area].L3)]);
            t.BoldRows.Add(t.Rows.Count);
            t.Rows.Add([area + " total", null, null, null, inArea.Count,
                        inArea.Sum(r => r.BoundaryShares[area].L2), inArea.Sum(r => r.BoundaryShares[area].L3)]);
        }
        t.Notes.Add("Each boundary counts its own share. Where boundaries overlap, these add up to more than the totals above.");
        return t;
    }

    private static SummaryTable StructuresByBoundary(string u, List<string> areas, List<ExportRow> structures)
    {
        var t = new SummaryTable("Structures by boundary, style and type");
        t.Headers.AddRange(["Boundary", "Category", "Style", "Type", "Count", $"Total Depth ({u})"]);
        foreach (var area in areas)
        {
            var inArea = structures.Where(r => r.BoundaryShares.ContainsKey(area)).ToList();
            var groups = inArea
                .GroupBy(r => new { Cat = Str(r, "Category"), Style = Str(r, "Style"), Type = TypeOf(r) })
                .OrderBy(g => CategoryOrder(g.Key.Cat)).ThenBy(g => g.Key.Style).ThenBy(g => g.Key.Type);
            foreach (var g in groups)
                t.Rows.Add([area, g.Key.Cat, g.Key.Style, g.Key.Type, g.Count(),
                            g.Sum(r => Num(r, "Depth (Rim to Sump)") ?? 0)]);
            t.BoldRows.Add(t.Rows.Count);
            t.Rows.Add([area + " total", null, null, null, inArea.Count, inArea.Sum(r => Num(r, "Depth (Rim to Sump)") ?? 0)]);
        }
        return t;
    }

    // ---- Helpers ------------------------------------------------------------------

    /// <summary>
    /// The pipe's length inside the boundary. Clipped values when there are any;
    /// full length for curved pipes fully inside; nothing for curved pipes that cross.
    /// </summary>
    private static (double L2, double L3, bool Excluded) Lengths(ExportRow r)
    {
        string status = Str(r, "Status") ?? "";
        if (status.StartsWith("Curved", StringComparison.Ordinal)) return (0, 0, true);
        bool curvedInside = status == "Inside (curved)";
        double l2 = (curvedInside ? Num(r, "Length2D") : Num(r, "Length2D (Clipped)")) ?? 0;
        double l3 = (curvedInside ? Num(r, "Length3D") : Num(r, "Length3D (Clipped)")) ?? 0;
        return (l2, l3, false);
    }

    /// <summary>Part type label: the part description (e.g. "STRM - CURB INLET"), else the family name.</summary>
    private static string? TypeOf(ExportRow r)
    {
        string? d = Str(r, "PartDescription");
        return string.IsNullOrWhiteSpace(d) ? Str(r, "PartFamilyName") : d;
    }

    private static List<ExportRow> Rows(ExportResult r, string sheet) =>
        r.Sheets.FirstOrDefault(s => s.Name == sheet)?.Rows ?? new List<ExportRow>();

    private static string? Str(ExportRow r, string col) =>
        r.Cells.TryGetValue(col, out var c) ? c.Value?.ToString() : null;

    private static double? Num(ExportRow r, string col) =>
        r.Cells.TryGetValue(col, out var c) && c.Value is double d ? d : null;

    private static int CategoryOrder(string? cat)
    {
        int i = Array.IndexOf(StyleClassifier.DisplayOrder, cat);
        return i < 0 ? int.MaxValue : i;
    }

    /// <summary>Sort "8"", "12"", "48" x 24"" by their leading number, not as text (text puts 12 before 8).</summary>
    private static double SizeOrder(string? size)
    {
        if (string.IsNullOrEmpty(size)) return double.MaxValue;
        string digits = new(size.TakeWhile(ch => char.IsDigit(ch) || ch == '.').ToArray());
        return double.TryParse(digits, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : double.MaxValue;
    }
}
