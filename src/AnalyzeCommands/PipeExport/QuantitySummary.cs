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
        var structures = Rows(result, "Structures");
        var pressurePipes = Rows(result, "Pressure Pipes");
        var fittings = Rows(result, "Fittings");
        var appurtenances = Rows(result, "Appurtenances");

        var tables = new List<SummaryTable>
        {
            Totals(u, pipes, structures, pressurePipes, fittings, appurtenances),
            GravityPipesBySize(u, pipes),
            StructuresByType(u, structures),
        };
        if (pressurePipes.Count + fittings.Count + appurtenances.Count > 0)
            tables.Add(PressureParts(u, pressurePipes, fittings, appurtenances));

        // Styles that matched no keyword, so the keyword lists can be extended.
        var unclassified = pipes.Concat(structures).Concat(pressurePipes).Concat(fittings).Concat(appurtenances)
            .Where(r => Str(r, "Category") == StyleClassifier.Unclassified)
            .Select(r => Str(r, "Style") ?? "(no style)")
            .Distinct().OrderBy(s => s).ToList();
        if (unclassified.Count > 0)
            tables[0].Notes.Add($"Styles not recognized as Storm/Sanitary/Water: {string.Join(", ", unclassified)}. " +
                                "Keywords are set in StyleClassifier.cs.");
        return tables;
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
            t.Notes.Add($"Curved pipes crossing the boundary are counted but their length is left out: {string.Join(", ", excluded)}.");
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
            .GroupBy(r => new { Cat = Str(r, "Category"), Style = Str(r, "Style"), Type = Str(r, "PartFamilyName"), Size = Str(r, "PartSizeName") })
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
                Type = Str(x.Row, "PartFamilyName"), Size = Str(x.Row, "Size") ?? Str(x.Row, "PartSizeName"),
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
